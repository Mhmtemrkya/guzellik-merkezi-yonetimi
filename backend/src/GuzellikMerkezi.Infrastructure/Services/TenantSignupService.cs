using System.Security.Cryptography;
using GuzellikMerkezi.Application.Abstractions;
using GuzellikMerkezi.Application.Common;
using GuzellikMerkezi.Application.Features.Auth;
using GuzellikMerkezi.Application.Features.PlatformMessaging;
using GuzellikMerkezi.Application.Features.TenantSignup;
using GuzellikMerkezi.Application.Features.Tenants;
using GuzellikMerkezi.Domain.Entities;
using GuzellikMerkezi.Domain.Enums;
using GuzellikMerkezi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GuzellikMerkezi.Infrastructure.Services;

/// <summary>
/// SELF-SERVİS KURUM KAYDI — kurum sahibi kendi kaydolur, 14 gün deneme başlar.
///
/// <para>
/// <b>İki faktör:</b> e-posta sahipliği + telefon sahipliği. İkisi de doğrulanmadan kurum
/// OLUŞMAZ. Tek faktör yeterli olsaydı, başkasının e-postasıyla kurum açıp o kişiye ait bir
/// işletme adını rezerve etmek mümkün olurdu.
/// </para>
///
/// <para>
/// <b>Kurum en son adımda oluşur.</b> Yarım kalan denemeler veritabanına hiç yazılmaz: kurum kodu
/// tüketilmez, ad/slug kilitlenmez, platform listesi çöplenmez. Taslak bellekte tutulur ve
/// <see cref="DraftLifetime"/> sonunda kendiliğinden kaybolur.
/// </para>
///
/// <para>
/// SINIR: taslak deposu process belleğidir (CustomerOtpService ile aynı tercih). Birden çok
/// backend örneğine geçilirse Redis/DB'ye taşınmalı — aksi hâlde 2. adım isteği başka örneğe
/// düşerse taslak bulunamaz.
/// </para>
/// </summary>
public sealed partial class TenantSignupService : ITenantSignupService
{
    private static readonly TimeSpan DraftLifetime = TimeSpan.FromMinutes(30);
    private const int MaxAttempts = 5;

    /// <summary>Aynı e-postaya bu pencerede en çok bu kadar kayıt denemesi (spam + enumerasyon freni).</summary>
    private static readonly TimeSpan ThrottleWindow = TimeSpan.FromMinutes(30);
    private const int MaxStartsPerWindow = 3;

    /// <summary>Kurum kodu UNIQUE ihlalinde kaç kez yeniden denenecek (bkz. TenantCodeAllocator).</summary>
    private const int MaxCodeAttempts = 5;

    /// <summary>Deneme süresi — landing sayfasındaki "14 gün ücretsiz" vaadi.</summary>
    private const int TrialDays = 14;

    /// <summary>
    /// Mükerrer kayıtta dönen TEK mesaj.
    /// </summary>
    /// <remarks>
    /// E-posta / telefon / işletme adı için AYRI mesajlar dönmek, anonim bir uçtan "bu kişi ya da
    /// işletme sistemde kayıtlı mı?" sorusunu cevaplanabilir hâle getiriyordu. Hangi alanın
    /// çakıştığı SÖYLENMEZ; kullanıcı zaten kendi bilgilerini biliyor, saldırgan bilmiyor.
    /// </remarks>
    private const string DuplicateMessage =
        "Bu bilgilerle kayıtlı bir hesap görünüyor. Giriş yapmayı deneyin ya da farklı bilgilerle kaydolun.";

    /// <summary>Aynı taslakta iki kod isteği arasındaki en kısa süre (maliyet freni).</summary>
    private static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);

    /// <summary>Bir taslak ömrü boyunca en çok bu kadar kod yeniden gönderilebilir.</summary>
    private const int MaxResendsPerDraft = 3;

    private readonly GuzellikDbContext _db;
    private readonly IOtpStateStore _store;
    private readonly IPlatformMessagingService _messaging;
    private readonly IPasswordHasher _passwordHasher;
    private readonly ITokenService _tokenService;
    private readonly ISearchIndexService _search;
    private readonly IDateTimeProvider _clock;
    private readonly IAppEnvironment _env;
    private readonly IAuditLogger _audit;
    private readonly ILogger<TenantSignupService> _logger;

    /// <summary>Denemede atanacak paket anahtarı (<c>TenantSignup:TrialPlanKey</c>).</summary>
    private readonly string? _trialPlanKey;

    /// <summary>
    /// TELEFON DOĞRULAMA ADIMI AÇIK MI? (<c>TenantSignup:RequirePhoneVerification</c>, varsayılan <c>false</c>)
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Neden bayrak, neden silme?</b> SMS sağlayıcısı (Verimor) henüz canlıda çalışmıyor;
    /// telefon adımı açık kaldığı sürece HİÇBİR kayıt tamamlanamaz. Adımı koddan sökmek yerine
    /// bayrağa bağlamak, sağlayıcı kurulduğunda tek bir ayarla geri açılmasını sağlar — akışın
    /// kendisi, kilitleri ve idempotens kapısı hiç değişmeden yerinde durur.
    /// </para>
    /// <para>
    /// Kapalıyken kayıt e-posta kodu doğrulanır doğrulanmaz TAMAMLANIR: telefon yine ALINIR
    /// (kurum iletişim bilgisidir ve rezervasyon anahtarı ondan türer) ama SAHİPLİĞİ kanıtlanmaz.
    /// </para>
    /// <para>Açmak için: <c>TenantSignup__RequirePhoneVerification=true</c>.</para>
    /// </remarks>
    private readonly bool _requirePhoneVerification;

    /// <summary>Doğrulama e-postasındaki "Doğrulama Bağlantısı" satırının taban adresi için.</summary>
    private readonly Microsoft.Extensions.Configuration.IConfiguration _config;

    public TenantSignupService(
        GuzellikDbContext db,
        IOtpStateStore store,
        IPlatformMessagingService messaging,
        IPasswordHasher passwordHasher,
        ITokenService tokenService,
        ISearchIndexService search,
        IDateTimeProvider clock,
        IAppEnvironment env,
        IAuditLogger audit,
        Microsoft.Extensions.Configuration.IConfiguration configuration,
        ILogger<TenantSignupService> logger)
    {
        _trialPlanKey = configuration["TenantSignup:TrialPlanKey"];
        // Varsayılan KAPALI: sağlayıcı kurulana kadar açık bırakmak her kaydı bloke ederdi.
        _requirePhoneVerification =
            bool.TryParse(configuration["TenantSignup:RequirePhoneVerification"], out var requirePhone) && requirePhone;
        _config = configuration;
        _db = db;
        _store = store;
        _messaging = messaging;
        _passwordHasher = passwordHasher;
        _tokenService = tokenService;
        _search = search;
        _clock = clock;
        _env = env;
        _audit = audit;
        _logger = logger;
    }

    // ----------------------------------------------------------------- taslak

    internal enum SignupStage
    {
        AwaitingEmail = 0,
        AwaitingPhone = 1,
    }

    /// <summary>
    /// Kayıt taslağı. <b>Alanlar değil PROPERTY, <c>required</c>/<c>init</c> değil <c>set</c>:</b>
    /// <see cref="System.Text.Json"/> alanları serileştirmez ve parametresiz kurucu ister —
    /// aksi hâlde Redis'e yazılan taslak geri okunamaz ve hiçbir kayıt tamamlanamazdı.
    /// <c>internal</c>: serileştirici erişebilmeli.
    /// </summary>
    internal sealed class SignupDraft
    {
        public TenantSignupStartRequest Form { get; set; } = null!;
        public string Slug { get; set; } = string.Empty;
        public SignupStage Stage { get; set; } = SignupStage.AwaitingEmail;
        public string Code { get; set; } = string.Empty;
        public int Attempts { get; set; }

        /// <summary>Telefon kodunun gittiği kanal ("whatsapp"/"sms") — 2. adım yanıtında gösterilir.</summary>
        public string PhoneChannel { get; set; } = "sms";

        /// <summary>Kullanıcının SEÇTİĞİ kanal ("sms"/"whatsapp"); boşsa sunucu karar verir.</summary>
        public string? PreferredPhoneChannel { get; set; }

        /// <summary>Kurum oluşturuldu mu? Aynı taslakla İKİNCİ kurum açılmasını engeller.</summary>
        public bool Completed { get; set; }

        /// <summary>
        /// Maydanoz başvurusunun doğrulaması (bağlayıcıdan): doğrulama sonunda kurum AÇILMAZ, hesabı
        /// Maydanoz onayı açar. Herkese açık uçlar bu taslağı tanımaz — onaysız kurum açılamaz.
        /// </summary>
        public bool ApplicationOnly { get; set; }

        /// <summary>
        /// Yetkili e-postası BAŞKA bir hesapta kayıtlı mı? 1. adımda ölçülür ama SÖYLENMEZ.
        /// </summary>
        /// <remarks>
        /// Enumerasyon freni burada da geçerlidir: e-posta kayıtlıysa akış aynen sürer ve koda
        /// aynı yanıt döner, çünkü aksi hâlde "kayıt reddedildi" gözlemi tek başına o adresin
        /// sistemde olduğunu ele verirdi. Gerçek durum yalnız kullanıcı KODU DOĞRULADIKTAN
        /// sonra açıklanır — o noktada adresin sahibi olduğu kanıtlanmıştır ve kendi bilgisini
        /// öğrenmesinde sakınca yoktur.
        /// </remarks>
        public bool EmailAlreadyRegistered { get; set; }

        /// <summary>
        /// Kaç kez kod YENİDEN gönderildi + son gönderim anı.
        /// </summary>
        /// <remarks>
        /// Her gönderim e-posta/SMS demek, yani PARA. Frensiz bir "tekrar gönder" ucu, taslak
        /// elinde olan birinin sınırsız gönderim tetiklemesine izin verirdi; IP/e-posta kovaları
        /// saldırganın değiştirebildiği değerlere bağlı olduğu için tek başına yetmiyor.
        /// </remarks>
        public int Resends { get; set; }
        public DateTime LastSentAtUtc { get; set; }

        /// <summary>
        /// Tamamlanmış kaydın SONUCU — aynı istek tekrar gelirse aynı yanıt döner.
        /// </summary>
        /// <remarks>
        /// Kurum oluşturulup HTTP yanıtı yolda kaybolduğunda (ağ koptu, sekme kapandı) kullanıcı
        /// tekrar denerdi ve "zaten tamamlandı" hatası alırdı: hesabı açılmış ama geçici parolasını
        /// ve oturumunu HİÇ ÖĞRENEMEMİŞ olurdu — kurtarılamaz bir durum. Sonuç taslak ömrü boyunca
        /// saklanır; tekrar gelen istek onu aynen alır.
        /// </remarks>
        public TenantSignupCompletedResponse? Result { get; set; }
    }

    private static string DraftKey(string id) => $"tenant-signup:{id}";
    private static string ThrottleKey(string email) => $"tenant-signup-throttle:{email}";

    // ----------------------------------------------------------------- hazırlık

    public async Task<Result<TenantSignupReadinessDto>> GetReadinessAsync(CancellationToken ct = default)
    {
        var (email, phone) = await GetChannelsAsync(ct);
        var (sms, whatsApp) = await GetPhoneChannelsAsync(ct);

        // HANGİ KANAL ZORUNLU? E-posta HER ZAMAN; telefon yalnız adım AÇIKKEN.
        //
        // Telefon doğrulaması kapalıyken telefon kanalının kurulu olmasını şart koşmak, kaydı
        // HİÇ KULLANILMAYACAK bir sağlayıcıya bağlar: form "kayıt alınamıyor" der ve kimse
        // kaydolamaz — bayrağı kapatmanın tek amacı tam olarak bunu önlemekti.
        var canSignup = email && (!_requirePhoneVerification || phone);

        return Result<TenantSignupReadinessDto>.Success(
            new TenantSignupReadinessDto(email, phone, canSignup, sms, whatsApp, _requirePhoneVerification));
    }

    /// <summary>Telefon kanalları ayrı ayrı — istemci yalnız kurulu olanı seçenek göstersin.</summary>
    private async Task<(bool Sms, bool WhatsApp)> GetPhoneChannelsAsync(CancellationToken ct)
    {
        var settings = await _messaging.GetSettingsAsync(ct);
        var s = settings.Value;
        if (s is null) return _env.IsDevelopment ? (true, true) : (false, false);
        var sms = s.SmsEnabled && s.SmsConfigured;
        var whatsApp = s.WhatsAppEnabled && s.WhatsAppConfigured;
        // Geliştirmede sağlayıcı kurulu olmaz; simülasyon yerine geçer (bkz. GetChannelsAsync).
        return sms || whatsApp || !_env.IsDevelopment ? (sms, whatsApp) : (true, true);
    }

    /// <summary>Platformda e-posta ve telefon (WhatsApp ya da SMS) kanalları kurulu mu?</summary>
    private async Task<(bool Email, bool Phone)> GetChannelsAsync(CancellationToken ct)
    {
        var settings = await _messaging.GetSettingsAsync(ct);
        if (!settings.IsSuccess || settings.Value is null) return (false, false);
        var s = settings.Value;
        var email = s.EmailEnabled && s.EmailConfigured;
        // İKİNCİ FAKTÖR = TELEFON SAHİPLİĞİ, "WhatsApp" değil. WhatsApp kuruluysa oradan, değilse
        // SMS'ten gider. WhatsApp'a mahkûm etmek App Store 3.2.2(v) reddinin ta kendisiydi.
        var phone = (s.WhatsAppEnabled && s.WhatsAppConfigured) || (s.SmsEnabled && s.SmsConfigured);

        // Geliştirmede hiçbir sağlayıcı kurulu olmaz; simülasyon gerçek gönderimin yerine geçer ve
        // kod yanıtta döner. Aksi hâlde yerel geliştirmede kayıt akışı hiç denenemezdi.
        return email || phone || !_env.IsDevelopment ? (email, phone) : (true, true);
    }

    // ----------------------------------------------------------------- adım 1

    public Task<Result<TenantSignupStartResponse>> StartAsync(TenantSignupStartRequest request, CancellationToken ct = default) =>
        StartCoreAsync(request, applicationOnly: false, ct);

    private async Task<Result<TenantSignupStartResponse>> StartCoreAsync(TenantSignupStartRequest request, bool applicationOnly, CancellationToken ct)
    {
        var form = new TenantSignupStartRequest(
            TenantName: TenantTextHelper.NormalizeText(request.TenantName),
            OwnerName: TenantTextHelper.NormalizeText(request.OwnerName),
            Email: TenantTextHelper.NormalizeEmail(request.Email),
            Phone: TenantTextHelper.NormalizeText(request.Phone),
            BranchName: TenantTextHelper.NormalizeText(request.BranchName),
            City: TenantTextHelper.NormalizeText(request.City),
            PhoneChannel: request.PhoneChannel);

        // TÜM ALANLAR ZORUNLU (kullanıcı isteği). Boş bırakılan alan sonradan platform ekibinin
        // telefonla tamamlaması gereken bir eksik kayıt üretiyordu.
        var missing = Validate(form);
        if (missing is not null) return Result<TenantSignupStartResponse>.Failure(Error.Validation(missing));

        // Telefon kanalı yalnız doğrulama adımı AÇIKKEN zorunludur (bkz. _requirePhoneVerification).
        var (emailReady, phoneReady) = await GetChannelsAsync(ct);
        if (!emailReady || (_requirePhoneVerification && !phoneReady))
        {
            _logger.LogError(
                "Kurum kaydı denendi ama kanallar eksik (e-posta:{Email}, telefon:{Phone}, telefon adımı:{Required}). " +
                "Platform → Sistem Ayarları → Mesajlaşma'dan SMTP ve SMS/WhatsApp kurun.",
                emailReady, phoneReady, _requirePhoneVerification);
            return Result<TenantSignupStartResponse>.Failure(Error.Unauthorized(
                "Kayıt şu anda alınamıyor. Lütfen daha sonra tekrar deneyin ya da bizimle iletişime geçin."));
        }

        // E-posta bazlı fren: aynı adrese sınırsız kod isteme kapısını kapatır. Artırım
        // ATOMİKTİR — oku-artır-yaz üç ayrı adım olsaydı eşzamanlı istekler aynı değeri okuyup
        // sınırı delerdi.
        var startCount = await _store.IncrementAsync(ThrottleKey(form.Email), ThrottleWindow, ct);
        if (startCount > MaxStartsPerWindow)
        {
            return Result<TenantSignupStartResponse>.Failure(Error.Unauthorized(
                "Bu e-posta için çok fazla kayıt denemesi yapıldı. Lütfen birkaç dakika sonra tekrar deneyin."));
        }

        // MÜKERRER KAYIT KAPISI — kurum oluşturmadan ÖNCE. Burada geçse bile son adımda tekrar
        // kontrol edilir: iki kişi aynı anda başlarsa ikisi de bu noktayı geçebilir.
        //
        // ENUMERASYON FRENİ: "e-posta kayıtlı" / "telefon kayıtlı" / "işletme adı alınmış" diye
        // AYRI mesajlar dönmek, anonim bir uçtan "bu kişi/işletme sistemde var mı?" sorusunu
        // cevaplanabilir hâle getiriyordu. Hangi alanın çakıştığı burada SÖYLENMEZ.
        //
        // E-POSTA ÇAKIŞMASI AYRI ELE ALINIR ama yine sızdırılmaz: akış hiç durmadan devam eder,
        // koda aynı yanıt döner ve kod yine ADRESİN KENDİSİNE gider. Saldırgan için gözlenebilir
        // hiçbir fark yoktur — kodu yalnız kutunun sahibi görür. Durum, kullanıcı kodu
        // doğruladıktan sonra (VerifyEmailAsync) net biçimde söylenir; oraya kadar bekletmek,
        // "hesabınız zaten var" bilgisini yalnız adresin gerçek sahibine vermenin tek yoludur.
        var emailTaken = await IsEmailRegisteredAsync(form.Email, ct);
        if (!emailTaken && await IsDuplicateAsync(form, ct))
        {
            return Result<TenantSignupStartResponse>.Failure(Error.Conflict(DuplicateMessage));
        }

        var slug = await AllocateSlugAsync(form.TenantName, ct);
        var draft = new SignupDraft
        {
            Form = form,
            Slug = slug,
            PreferredPhoneChannel = NormalizeChannel(form.PhoneChannel),
            EmailAlreadyRegistered = emailTaken,
            ApplicationOnly = applicationOnly,
        };
        var code = NewCode();
        draft.Code = code;

        var signupId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        draft.LastSentAtUtc = _clock.UtcNow; // ilk gönderim de cooldown saatini başlatır
        await _store.SetAsync(DraftKey(signupId), draft, DraftLifetime, ct);

        var sent = await SendEmailCodeAsync(form, code, applicationOnly, ct);
        if (!sent)
        {
            // Gönderilemediyse taslağı bırakmanın anlamı yok: kullanıcı asla kod alamayacak.
            await _store.RemoveAsync(DraftKey(signupId), ct);
            return Result<TenantSignupStartResponse>.Failure(Error.Unauthorized(
                "Doğrulama e-postası gönderilemedi. E-posta adresinizi kontrol edip tekrar deneyin."));
        }

        return Result<TenantSignupStartResponse>.Success(new TenantSignupStartResponse(
            signupId,
            TenantTextHelper.MaskEmail(form.Email),
            _env.IsDevelopment ? code : null));
    }

    private static string? Validate(TenantSignupStartRequest f)
    {
        if (f.TenantName.Length < 2) return "İşletme adı zorunludur.";
        if (f.OwnerName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 2)
            return "Yetkili adı ve soyadı birlikte yazılmalıdır.";
        if (!f.Email.Contains('@') || !f.Email.Contains('.')) return "Geçerli bir e-posta adresi girin.";
        if (!CustomerIdentityLookup.IsUsablePhone(f.Phone)) return "Geçerli bir telefon numarası girin (örn. 0555 123 45 67).";
        if (f.BranchName.Length < 2) return "Şube adı zorunludur.";
        if (f.City.Length < 2) return "Şehir zorunludur.";
        return null;
    }

    /// <summary>
    /// Mükerrer kayıt kontrolü — e-posta, telefon ve işletme adı.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Neden e-posta ve telefon farklı yollardan aranıyor?</b> <c>TenantUser.Email</c> düz metin
    /// saklanır, SQL'de eşitlikle aranabilir. <c>Tenant.Phone</c> ve <c>Tenant.Name</c> ise AES-GCM
    /// (rastgele nonce) ile şifrelidir: aynı düz metin her satırda farklı ciphertext ürettiği için
    /// <c>WHERE Phone = @p</c> HİÇBİR ZAMAN eşleşmez. Telefon bu yüzden blind index (HMAC)
    /// üzerinden aranır, işletme adı ise çözülmüş değerler üzerinde bellekte karşılaştırılır.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Yetkili e-postası başka bir aktif hesapta kayıtlı mı?
    /// </summary>
    /// <remarks>
    /// <c>TenantUser.Email</c> düz metin saklandığı için SQL eşitliği güvenilirdir (telefon ve
    /// işletme adı şifreli olduğundan öyle aranamaz — bkz. <see cref="IsDuplicateAsync"/>).
    /// Bu ayrı yardımcı, e-posta çakışmasının doğrulama SONRASINA ertelenebilmesi için gerekir.
    /// </remarks>
    private Task<bool> IsEmailRegisteredAsync(string email, CancellationToken ct)
        => _db.TenantUsers.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(u => u.IsActive && u.Email == email, ct);

    private async Task<bool> IsDuplicateAsync(TenantSignupStartRequest form, CancellationToken ct)
    {
        // 1) Yetkili e-postası — düz kolon, SQL eşitliği güvenilir.
        if (await _db.TenantUsers.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(u => u.IsActive && u.Email == form.Email, ct))
        {
            return true;
        }

        // 2) Kurum telefonu — blind index ile aday, kesin eşitlik bellekte.
        var phoneKey = _search.BuildPhoneKey(form.Phone);
        if (phoneKey is not null)
        {
            var candidates = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
                .Where(t => t.PhoneIndex == phoneKey)
                .Select(t => new { t.Phone, t.Status })
                .ToListAsync(ct);
            var wanted = PhoneMask.LoginKey(form.Phone);
            if (candidates.Any(c => c.Status != TenantStatus.Cancelled && PhoneMask.LoginKey(c.Phone) == wanted))
                return true;
        }

        // 3) İşletme adı — ŞİFRELİ olduğu için bellekte karşılaştırılır.
        //
        // ÖLÇEK NOTU: iptal edilmemiş kurum adları belleğe çekilir. Kurum sayısı binler
        // mertebesinde kaldığı sürece kabul edilebilir; on binleri geçerse ada da blind index
        // eklenmeli (telefonda yapıldığı gibi).
        var nameKey = NameKey(form.TenantName);
        var names = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Status != TenantStatus.Cancelled)
            .Select(t => t.Name)
            .ToListAsync(ct);
        return names.Any(n => NameKey(n) == nameKey);
    }

    /// <summary>İşletme adı karşılaştırma anahtarı: Türkçe harfler çevrilir, boşluk/simge atılır.</summary>
    private static string NameKey(string? name) =>
        TenantTextHelper.NormalizeSlug(name);

    /// <summary>Boş slug bulur: "guzel-salon", çakışırsa "guzel-salon-2", "-3", …</summary>
    private async Task<string> AllocateSlugAsync(string tenantName, CancellationToken ct)
    {
        var basis = TenantTextHelper.NormalizeSlug(tenantName);
        var taken = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Slug == basis || t.Slug.StartsWith(basis + "-"))
            .Select(t => t.Slug)
            .ToListAsync(ct);
        if (!taken.Contains(basis, StringComparer.OrdinalIgnoreCase)) return basis;

        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{basis}-{i}";
            if (!taken.Contains(candidate, StringComparer.OrdinalIgnoreCase)) return candidate;
        }
        // Pratikte ulaşılmaz; yine de çakışmayan bir değer döndür (UNIQUE indeks son kapı).
        return $"{basis}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
    }

    // ----------------------------------------------------------------- adım 2

    public async Task<Result<TenantSignupVerifyEmailResponse>> VerifyEmailAsync(TenantSignupVerifyEmailRequest request, CancellationToken ct = default)
    {
        var (draft, failure) = await TakeDraftAsync(request.SignupId, SignupStage.AwaitingEmail, ct);
        if (failure is not null) return Result<TenantSignupVerifyEmailResponse>.Failure(failure);

        var check = await CheckCodeAsync(request.Code, request.SignupId, ct);
        if (check is not null) return Result<TenantSignupVerifyEmailResponse>.Failure(check);

        // ADRESİN SAHİBİ OLDUĞU KANITLANDI — artık gerçek durumu söyleyebiliriz.
        //
        // Kodu doğru giren kişi o posta kutusuna erişebiliyor demektir; ona "bu adresle zaten
        // hesabınız var" demek kendi bilgisini vermektir, sızıntı değil. Aynı bilgiyi 1. adımda
        // vermek ise anonim bir enumerasyon ucu açardı (bkz. StartAsync).
        //
        // Taslak burada bilinçli olarak SİLİNİR: kayıt bu noktada bitmiştir, telefon kodu
        // gönderilmez ve boşuna SMS/WhatsApp maliyeti doğmaz.
        if (draft!.EmailAlreadyRegistered)
        {
            await _store.RemoveAsync(DraftKey(request.SignupId), ct);
            return Result<TenantSignupVerifyEmailResponse>.Failure(Error.Conflict(
                "Bu e-posta adresiyle zaten bir hesabınız var. Giriş yapın ya da parolanızı sıfırlayın."));
        }

        // ═══ TELEFON ADIMI KAPALI → KAYIT BURADA BİTER ═══════════════════════════════════
        //
        // SMS sağlayıcısı canlıda hazır olmadığı için telefon sahipliği kanıtlanmıyor (bkz.
        // _requirePhoneVerification). Tek faktör e-postadır ve o az önce doğrulandı; akışı
        // kanıtlanamayacak bir adımda bekletmek kaydı tamamen imkânsız kılardı.
        //
        // Kurum oluşturma YOLU AYNI: iki dal da CompleteSignupAsync'e girer — kilit, idempotens
        // kapısı, rezervasyon ve kod ayırma tek yerde kalır. İkinci bir kopya, sistemin en
        // hassas yazma işleminde iki ayrı davranış demek olurdu.
        if (!_requirePhoneVerification)
        {
            var completed = await CompleteSignupAsync(draft, request.SignupId, ct);
            return completed.IsSuccess
                ? Result<TenantSignupVerifyEmailResponse>.Success(
                    TenantSignupVerifyEmailResponse.Done(completed.Value!))
                : Result<TenantSignupVerifyEmailResponse>.Failure(completed.Error);
        }

        // E-posta doğrulandı → telefon adımına geç ve yeni kod üret.
        var code = NewCode();
        var (channel, sent) = await SendPhoneCodeAsync(draft!.Form, code, draft.PreferredPhoneChannel, ct);
        if (!sent)
        {
            return Result<TenantSignupVerifyEmailResponse>.Failure(Error.Unauthorized(
                "Telefonunuza doğrulama kodu gönderilemedi. Numaranızı kontrol edip tekrar deneyin."));
        }

        draft.Stage = SignupStage.AwaitingPhone;
        draft.Code = code;
        draft.Attempts = 0;
        draft.PhoneChannel = channel;
        // Süreyi tazele: 2. adım için baştan 30 dakika.
        await _store.SetAsync(DraftKey(request.SignupId), draft, DraftLifetime, ct);

        return Result<TenantSignupVerifyEmailResponse>.Success(TenantSignupVerifyEmailResponse.Phone(
            PhoneMask.Mask(draft.Form.Phone),
            channel,
            _env.IsDevelopment ? code : null));
    }

    // ----------------------------------------------------------------- adım 3

    public async Task<Result<TenantSignupCompletedResponse>> VerifyPhoneAsync(TenantSignupVerifyPhoneRequest request, CancellationToken ct = default)
    {
        var (draft, failure) = await TakeDraftAsync(request.SignupId, SignupStage.AwaitingPhone, ct);
        if (failure is not null) return Result<TenantSignupCompletedResponse>.Failure(failure);

        var check = await CheckCodeAsync(request.Code, request.SignupId, ct);
        if (check is not null) return Result<TenantSignupCompletedResponse>.Failure(check);

        return await CompleteSignupAsync(draft!, request.SignupId, ct);
    }

    /// <summary>
    /// SON ADIM — kurumu açar. <b>Kayıt akışının TEK tamamlanma kapısı.</b>
    /// </summary>
    /// <remarks>
    /// <para>
    /// Buraya İKİ yoldan gelinir: telefon kodu doğrulandığında (telefon adımı açıkken) ya da
    /// e-posta kodu doğrulandığında (kapalıyken). İkisi de AYNI kapıdan geçer — tek kullanım
    /// kilidi, idempotens yanıtı, hata hâlinde kilidi açma ve taslağı saklama burada, tek
    /// nüshada durur. Çağıran taraf kodu DOĞRULAMIŞ olarak gelir; burada kod kontrolü yoktur.
    /// </para>
    /// <para>
    /// Ayrım bilinçlidir: kurum oluşturma sistemdeki en hassas yazma işlemidir (kurum kodu
    /// tüketilir, rezervasyon satırı yazılır, geçici parola üretilir). İki çağıranın kendi
    /// kopyasını taşıması, ikisinin zamanla ayrışması demekti.
    /// </para>
    /// </remarks>
    private async Task<Result<TenantSignupCompletedResponse>> CompleteSignupAsync(
        SignupDraft draft, string signupId, CancellationToken ct)
    {
        // TEK KULLANIM: aynı taslakla ikinci kurum açılamaz. Kod doğrulandıktan sonra kilitle;
        // eşzamanlı iki istek aynı taslağı görüp İKİ kurum oluşturabilirdi.
        lock (draft)
        {
            if (draft.Completed)
            {
                // İDEMPOTENS: kurum zaten açıldı. Hata dönmek yerine AYNI yanıtı veririz —
                // yanıtı kaybolan kullanıcı geçici parolasını ve oturumunu böyle geri alır.
                return draft.Result is not null
                    ? Result<TenantSignupCompletedResponse>.Success(draft.Result)
                    : Result<TenantSignupCompletedResponse>.Failure(
                        Error.Conflict("Bu kayıt zaten tamamlandı. Giriş yapabilirsiniz."));
            }
            draft.Completed = true;
        }

        try
        {
            var result = await CreateTenantAsync(draft, ct);
            if (result.IsFailure)
            {
                // Oluşturma başarısızsa kilidi aç: kullanıcı düzeltip tekrar deneyebilsin.
                draft.Completed = false;
                await _store.SetAsync(DraftKey(signupId), draft, DraftLifetime, ct);
                return result;
            }
            // Taslak SİLİNMEZ: tamamlanmış sonucu taşır (bkz. SignupDraft.Result). Aynı istek
            // tekrar gelirse yukarıdaki idempotens kapısı bu sonucu döndürür.
            draft.Result = result.Value;
            await _store.SetAsync(DraftKey(signupId), draft, DraftLifetime, ct);
            return result;
        }
        catch
        {
            draft.Completed = false;
            await _store.SetAsync(DraftKey(signupId), draft, DraftLifetime, ct);
            throw;
        }
    }

    /// <summary>
    /// Kurumu, şubesini, yöneticisini ve 14 günlük denemeyi oluşturur.
    /// </summary>
    /// <remarks>
    /// <para>
    /// DENEME SAYACI HEMEN BAŞLAR: kurum sahibi zaten bu akışın sonunda giriş yapıyor, dolayısıyla
    /// "ilk girişte başlat" (platform panelinden açılan kurumların davranışı) burada bir gün
    /// kaybettirmekten başka işe yaramaz.
    /// </para>
    /// <para>
    /// Kurum kodu UNIQUE ihlali alırsa bir sonraki numarayla yeniden denenir (bkz.
    /// <see cref="TenantCodeAllocator"/>).
    /// </para>
    /// </remarks>
    private async Task<Result<TenantSignupCompletedResponse>> CreateTenantAsync(SignupDraft draft, CancellationToken ct)
    {
        var form = draft.Form;

        // MÜKERRER KONTROLÜ TEKRAR: 1. adımdan bu yana (30 dk'ya kadar) başkası aynı e-posta ya da
        // telefonla kurum açmış olabilir. Tek kontrol 1. adımda kalırsa yarış açık kalır.
        if (await IsDuplicateAsync(form, ct))
        {
            return Result<TenantSignupCompletedResponse>.Failure(Error.Conflict(DuplicateMessage));
        }

        var plan = await ResolveTrialPlanAsync(ct);
        if (plan is null)
        {
            _logger.LogError("Kurum kaydı: atanacak abonelik paketi bulunamadı. Varsayılan planları oluşturun.");
            return Result<TenantSignupCompletedResponse>.Failure(Error.Unauthorized(
                "Kayıt şu anda tamamlanamıyor. Lütfen bizimle iletişime geçin."));
        }

        var now = _clock.UtcNow;
        var tempPassword = TenantTextHelper.GenerateTempPassword();

        for (var attempt = 0; attempt < MaxCodeAttempts; attempt++)
        {
            var code = await TenantCodeAllocator.NextAsync(_db, form.City, attempt, ct);
            var tenant = new Tenant(form.TenantName, draft.Slug, plan.Name, TenantStatus.Trial);
            tenant.AssignCode(code);
            tenant.MarkSelfSignup();
            tenant.SetProfile(null, form.OwnerName);
            tenant.SetContact(form.Phone, null);
            tenant.SetProfileExtras(null, null, form.Email);
            tenant.SetPhoneIndex(_search.BuildPhoneKey(form.Phone));
            tenant.AssignSubscriptionPlan(plan);
            // Sayaç ŞİMDİ başlar (yukarıdaki nota bakın).
            tenant.StartTrial(now, TrialDays);

            var branch = tenant.AddBranch(form.BranchName, form.City, isDefault: true);
            var owner = tenant.GrantAccess(form.Email, UserRole.InstitutionOwner, null, form.OwnerName);
            // Geçici parola + ilk girişte zorunlu değiştirme: parola PDF'e basılıp saklanıyor.
            owner.SetTemporaryPassword(_passwordHasher.Hash(tempPassword));

            _db.Tenants.Add(tenant);

            // TEKİLLİĞİN DB GARANTİSİ: uygulama içindeki mükerrer kontrolü eşzamanlı iki isteği
            // birlikte geçirebilir (ikisi de "kayıtlı değil" görür). Rezervasyon satırı kurumla
            // AYNI işlemde yazılır; yarışı kaybeden taraf UNIQUE ihlali alır ve temiz reddedilir.
            _db.TenantSignupReservations.Add(new TenantSignupReservation(
                tenant.Id, form.Email, _search.BuildPhoneKey(form.Phone) ?? PhoneMask.LoginKey(form.Phone)));

            // TEK YAZMA: kurum, şube, yönetici, oturum jetonu ve denetim kaydı AYNI SaveChanges'te
            // gider. Ayrı ayrı kaydedilseydi araya giren bir hata "kurumu var ama yöneticisi yok"
            // ya da "oturumu var ama kurumu yok" gibi girilemez bir durum bırakabilirdi.
            var session = BuildSession(tenant, owner, branch, now);
            await _audit.LogAsync(tenant.Id, branch.Id, "SelfSignup", "Tenant", tenant.Id,
                $"Kurum self-servis kayıtla oluşturuldu ({code}); {TrialDays} günlük deneme başladı.", null, ct);

            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (TenantCodeAllocator.IsDuplicateCodeError(ex) && attempt < MaxCodeAttempts - 1)
            {
                // Eşzamanlı bir kayıt aynı numarayı aldı. Takılan varlıkları bırak ve sıradaki
                // numarayla baştan kur — aksi hâlde EF aynı Added grafiği yeniden göndermeye çalışır.
                _db.ChangeTracker.Clear();
                continue;
            }
            catch (Exception ex) when (IsReservationConflict(ex))
            {
                // Yarışı KAYBETTİK: aynı e-posta/telefonla başka bir kayıt milisaniyeler önce
                // tamamlandı. Kod çakışmasından farklı olarak yeniden denemenin anlamı yok —
                // ikinci deneme de aynı UNIQUE kısıtına takılır.
                _db.ChangeTracker.Clear();
                return Result<TenantSignupCompletedResponse>.Failure(Error.Conflict(DuplicateMessage));
            }

            var credentials = new TenantCredentialsDto(
                tenant.Id,
                form.OwnerName,
                form.Email,
                tempPassword,
                form.TenantName,
                form.BranchName,
                MustChangePassword: true,
                CreatedAtUtc: now);

            // Hoş geldin e-postası BEST-EFFORT: gönderilemezse kayıt geri alınmaz — kullanıcı
            // zaten ekranda parolasını ve PDF'ini görüyor.
            await SendWelcomeAsync(form, code, ct);

            _logger.LogInformation("Yeni kurum self-servis kayıtla oluşturuldu: {Code} ({Slug}).", code, draft.Slug);

            return Result<TenantSignupCompletedResponse>.Success(new TenantSignupCompletedResponse(
                code, tenant.ToDto(), credentials, session));
        }

        return Result<TenantSignupCompletedResponse>.Failure(Error.Conflict(
            "Kayıt şu anda tamamlanamadı (kurum kodu ayrılamadı). Lütfen tekrar deneyin."));
    }

    /// <summary>
    /// Bu hata rezervasyon (e-posta/telefon) UNIQUE ihlali mi?
    /// </summary>
    /// <remarks>
    /// Sağlayıcıya özel istisna tipine bağlanmak yerine mesaj taranır (bkz.
    /// <see cref="TenantCodeAllocator.IsDuplicateCodeError"/> ile aynı gerekçe). Kurum kodu
    /// çakışmasından AYRIŞTIRILIR: kod çakışması yeniden denenir, bu denenmez.
    /// </remarks>
    private static bool IsReservationConflict(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e.Message.Contains("Duplicate entry", StringComparison.OrdinalIgnoreCase)
                && (e.Message.Contains("EmailKey", StringComparison.OrdinalIgnoreCase)
                    || e.Message.Contains("PhoneKey", StringComparison.OrdinalIgnoreCase)))
                return true;
            if (e.InnerException is null) break;
        }
        return false;
    }

    /// <summary>
    /// Denemeye atanacak paket.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>EN ZAYIF PAKET DEĞİL.</b> Deneme sürümünün amacı ürünü göstermektir; en düşük
    /// <c>DisplayOrder</c>'lı paket (Başlangıç) seçilirse kullanıcı 14 gün boyunca raporları,
    /// WhatsApp'ı, adisyonu ve çok şubeyi göremez — yani denemenin satın alma kararına etkisi
    /// olacak her özelliği kapalı bulur.
    /// </para>
    /// <para>
    /// Varsayılan: <c>TenantSignup:TrialPlanKey</c> (yoksa TEK PAKET "BeautyAsist"). Bulunamazsa en
    /// YÜKSEK sıradaki aktif pakete düşer. Paket hiç atanmazsa canlıda her özellik kapanır (feature
    /// gating plansız kurumda fail-closed çalışır) — o yüzden null dönmek kayıt akışını durdurur.
    /// </para>
    /// </remarks>
    private async Task<SubscriptionPlan?> ResolveTrialPlanAsync(CancellationToken ct)
    {
        var preferred = string.IsNullOrWhiteSpace(_trialPlanKey) ? Persistence.DatabaseBootstrap.SinglePlanKey : _trialPlanKey!.Trim();
        var byKey = await _db.SubscriptionPlans
            .FirstOrDefaultAsync(p => p.IsActive && p.PlanKey == preferred, ct);
        if (byKey is not null) return byKey;

        return await _db.SubscriptionPlans
            .Where(p => p.IsActive)
            .OrderByDescending(p => p.DisplayOrder)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Kurum sahibi için oturum üretir (kayıt sonunda doğrudan panele girebilsin).
    /// </summary>
    /// <remarks>
    /// Refresh token satırı çağıranın SaveChanges'iyle birlikte yazılır; burada ayrıca kaydetmez.
    /// Kendi başına kaydetseydi, sonrasında bir hata olsa bile ortada geçerli bir oturum kalırdı.
    /// </remarks>
    private LoginResponse BuildSession(Tenant tenant, TenantUser owner, Branch branch, DateTime now)
    {
        var profile = new UserProfileDto(
            owner.Id, owner.Email, owner.FullName, UserRole.InstitutionOwner,
            tenant.Id, branch.Id, Array.Empty<string>(), owner.MustChangePassword);

        var refreshToken = _tokenService.CreateRefreshToken();
        _db.RefreshTokens.Add(new RefreshToken(owner.Id, _tokenService.HashRefreshToken(refreshToken), now.AddDays(14)));

        var expiresAt = now.AddMinutes(60);
        return new LoginResponse(_tokenService.CreateAccessToken(profile, expiresAt), refreshToken, expiresAt, profile);
    }

    // ----------------------------------------------------------------- yeniden gönder

    public Task<Result<object>> ResendAsync(string signupId, CancellationToken ct = default) =>
        ResendCoreAsync(signupId, applicationOnly: false, ct);

    private async Task<Result<object>> ResendCoreAsync(string signupId, bool applicationOnly, CancellationToken ct)
    {
        // MALİYET FRENİ. Her gönderim e-posta/SMS, yani para. İki kapı birden:
        //   1) iki istek arasında en az ResendCooldown,
        //   2) taslak başına en çok MaxResendsPerDraft.
        // IP ve e-posta kovaları saldırganın DEĞİŞTİREBİLDİĞİ değerlere bağlı; taslak kimliği
        // sunucu tarafından üretildiği için bu fren atlatılamaz.
        //
        // FRENİN TAMAMI DEPO KİLİDİ ALTINDA. Eskiden `lock (draft)` kullanılıyordu; durum depoya
        // taşındığında her istek KENDİ nesnesini okuyacağı için o kilit hiçbir şey korumazdı ve
        // eşzamanlı istekler sayacı aynı değerden artırıp freni delebilirdi.
        //
        // Sayaç ve zaman GÖNDERİMDEN ÖNCE işlenir: gönderim yavaşsa aradaki pencerede gelen
        // ikinci istek de aynı frene takılsın.
        var now = _clock.UtcNow;
        var reservation = await _store.MutateAsync<SignupDraft, (SignupDraft? Draft, Error? Failure)>(
            DraftKey(signupId), DraftLifetime, draft =>
            {
                if (draft is null || draft.ApplicationOnly != applicationOnly)
                    return (draft, (null, Error.Unauthorized("Kayıt oturumunuz sona ermiş. Lütfen baştan başlayın.")));
                if (draft.Completed)
                    return (draft, (null, Error.Conflict("Bu kayıt zaten tamamlandı.")));
                if (draft.Resends >= MaxResendsPerDraft)
                    return (draft, (null, Error.Unauthorized("Kod tekrar gönderme sınırına ulaşıldı. Lütfen baştan başlayın.")));

                var elapsed = now - draft.LastSentAtUtc;
                if (draft.LastSentAtUtc != default && elapsed < ResendCooldown)
                {
                    var wait = (int)Math.Ceiling((ResendCooldown - elapsed).TotalSeconds);
                    return (draft, (null, Error.Unauthorized($"Yeni kod istemek için {wait} saniye bekleyin.")));
                }

                draft.Resends++;
                draft.LastSentAtUtc = now;
                return (draft, (draft, null));
            }, ct);

        if (reservation.Failure is not null) return Result<object>.Failure(reservation.Failure);
        var draft = reservation.Draft!;

        var code = NewCode();
        bool sent;
        if (draft.Stage == SignupStage.AwaitingEmail)
        {
            sent = await SendEmailCodeAsync(draft.Form, code, draft.ApplicationOnly, ct);
        }
        else
        {
            var (channel, ok) = await SendPhoneCodeAsync(draft.Form, code, draft.PreferredPhoneChannel, ct);
            draft.PhoneChannel = channel;
            sent = ok;
        }

        if (!sent) return Result<object>.Failure(Error.Unauthorized("Kod gönderilemedi. Lütfen tekrar deneyin."));

        draft.Code = code;
        draft.Attempts = 0;
        await _store.SetAsync(DraftKey(signupId), draft, DraftLifetime, ct);

        return Result<object>.Success(new
        {
            message = "Yeni doğrulama kodu gönderildi.",
            remaining = MaxResendsPerDraft - draft.Resends,
            devCode = _env.IsDevelopment ? code : null,
        });
    }

    // ----------------------------------------------------------------- ortak

    private static string NewCode() => RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

    private async Task<(SignupDraft? Draft, Error? Failure)> TakeDraftAsync(string signupId, SignupStage expected, CancellationToken ct, bool applicationOnly = false)
    {
        var draft = string.IsNullOrWhiteSpace(signupId)
            ? null
            : await _store.GetAsync<SignupDraft>(DraftKey(signupId), ct);
        // Başvuru taslağı yalnız bağlayıcıdan, kayıt taslağı yalnız herkese açık uçtan ilerler.
        if (draft is null || draft.ApplicationOnly != applicationOnly)
            return (null, Error.Unauthorized("Kayıt oturumunuz sona ermiş. Lütfen baştan başlayın."));
        // TAMAMLANMIŞ TASLAK BURADA ELENMEZ — idempotens kapısı CompleteSignupAsync'tedir.
        //
        // Kaydın hangi adımda bittiği artık SABİT DEĞİL: telefon doğrulaması açıkken
        // AwaitingPhone'da, kapalıyken AwaitingEmail'de biter (bkz. _requirePhoneVerification).
        // Buradaki eleme eskiden "yalnız AwaitingPhone" diye sabitlenmişti; bayrak kapalıyken
        // aynı kural, yanıtı yolda kaybolan kullanıcının tekrar denemesini "zaten tamamlandı"
        // hatasına çevirir ve geçici parolasını ASLA öğrenemezdi. Sıralama zaten aşağıdaki
        // aşama kontrolüyle korunur: yanlış adıma gelen tamamlanmış taslak oraya takılır.
        if (draft.Stage != expected)
            return (null, Error.Validation("Kayıt adımları sırayla tamamlanmalı. Sayfayı yenileyip tekrar deneyin."));
        return (draft, null);
    }

    /// <summary>
    /// Kodu doğrular. Yanlışsa deneme sayacını artırır; 5 yanlışta taslak silinir.
    /// </summary>
    /// <remarks>
    /// KARAR DEPO KİLİDİ ALTINDA verilir. Eskiden <c>lock (draft)</c> kullanılıyordu; durum
    /// process belleğindeyken bu işe yarıyordu çünkü <c>draft</c> paylaşılan TEK nesneydi. Durum
    /// depoya taşındığında ise her istek KENDİ nesnesini okur — nesne kilidi koruma GÖRÜNTÜSÜ
    /// verip hiçbir şey korumaz, deneme sayacı eşzamanlı isteklerde kaybolur ve 5 deneme freni
    /// delinirdi. Sayaç bu yüzden anahtarın kendisi üzerinde kilitlenir.
    /// </remarks>
    private async Task<Error?> CheckCodeAsync(string? code, string signupId, CancellationToken ct)
    {
        var trimmed = code?.Trim();
        return await _store.MutateAsync<SignupDraft, Error?>(DraftKey(signupId), DraftLifetime, draft =>
        {
            if (draft is null)
                return (null, Error.Unauthorized("Kayıt oturumunuz sona ermiş. Lütfen baştan başlayın."));

            if (draft.Attempts >= MaxAttempts)
                return (null, Error.Unauthorized("Çok fazla yanlış deneme. Lütfen baştan başlayın."));

            if (!string.Equals(draft.Code, trimmed, StringComparison.Ordinal))
            {
                draft.Attempts++;
                return (draft.Attempts >= MaxAttempts ? null : draft,
                    Error.Unauthorized("Kod hatalı. Tekrar deneyin."));
            }

            return (draft, null);
        }, ct);
    }

    /// <summary>
    /// Kayıt e-posta kodunu markalı "DOĞRULAMA KODU BİLGİLERİ" şablonuyla gönderir
    /// (bkz. <see cref="VerificationEmailTemplate"/>).
    /// </summary>
    /// <remarks>
    /// Geçerlilik metni ELLE YAZILMAZ: <see cref="DraftLifetime"/> geçirilir — sabit değiştiğinde
    /// e-posta kendiliğinden doğru kalır.
    /// </remarks>
    private async Task<bool> SendEmailCodeAsync(TenantSignupStartRequest form, string code, bool applicationOnly, CancellationToken ct)
    {
        // Maydanoz başvurusunda bağlantı YOK: kod, başvurunun açık olduğu sekmede girilir; bağlantı yeni sekmede boş
        // bir başvuru formu açardı (taslak o sekmede değildir).
        var body = VerificationEmailTemplate.Build(new VerificationEmailContent(
            Code: code,
            Email: form.Email,
            Validity: DraftLifetime,
            OperationType: applicationOnly ? "Kurum Kayıt Başvurusu" : "Kurum Kaydı",
            TenantName: form.TenantName,
            VerificationLink: applicationOnly ? null : VerificationEmailTemplate.BuildLink("/kayit",
                _config["App:PublicBaseUrl"], _config["Frontend:PublicBaseUrl"], _config["WhatsApp:PublicBaseUrl"]),
            SecurityNote: "Bu işlemi siz başlatmadıysanız bu e-postayı yok sayabilirsiniz."));

        return await TrySendAsync(() => _messaging.SendEmailAsync(form.Email, "BeautyAsist kayıt doğrulama kodunuz", body, ct), "e-posta");
    }

    /// <summary>
    /// Telefon kodunu gönderir: WhatsApp kuruluysa oradan, değilse SMS. Kullanılan kanalı döner.
    /// </summary>
    private async Task<(string Channel, bool Sent)> SendPhoneCodeAsync(
        TenantSignupStartRequest form, string code, string? preferred, CancellationToken ct)
    {
        var message = $"BeautyAsist kayıt doğrulama kodunuz: {code}. Kod 30 dakika geçerlidir. Kimseyle paylaşmayın.";
        var (smsReady, whatsAppReady) = await GetPhoneChannelsAsync(ct);

        // SIRA: kullanıcının SEÇTİĞİ kanal önce, diğeri yedek. Seçim yoksa WhatsApp öncelikli
        // (kontör maliyeti SMS'ten düşük). Seçilen kanal çalışmazsa diğerine düşülür —
        // kullanıcı kodsuz kalmaz, ama tercihi göz ardı edilmez.
        var order = preferred == "sms"
            ? new[] { "sms", "whatsapp" }
            : preferred == "whatsapp"
                ? new[] { "whatsapp", "sms" }
                : new[] { "whatsapp", "sms" };

        foreach (var channel in order)
        {
            if (channel == "sms" && !smsReady) continue;
            if (channel == "whatsapp" && !whatsAppReady) continue;

            var ok = channel == "sms"
                ? await TrySendAsync(() => _messaging.SendSmsAsync(form.Phone, message, ct), "SMS")
                : await TrySendAsync(() => _messaging.SendWhatsAppAsync(form.Phone, message, ct), "WhatsApp");
            if (ok) return (channel, true);
        }

        return (preferred ?? "sms", false);
    }

    /// <summary>Kanal adını normalize eder; tanınmayan değer null (sunucu karar verir).</summary>
    private static string? NormalizeChannel(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "sms" => "sms",
        "whatsapp" => "whatsapp",
        _ => null,
    };

    /// <summary>
    /// Gönderimi dener. <b>Simülasyon teslimat sayılmaz</b> — sağlayıcı yapılandırılmadığında
    /// PlatformMessagingService "başarılı ama simulated" döner; bunu teslimat saymak kullanıcıya
    /// "kod gönderildi" deyip hiç göndermemek olurdu. Geliştirmede simülasyon tek yoldur.
    /// </summary>
    private async Task<bool> TrySendAsync(Func<Task<MessagingTestResult>> send, string channel)
    {
        try
        {
            var result = await send();
            if (result.Success && (!result.Simulated || _env.IsDevelopment)) return true;
            _logger.LogWarning("Kurum kaydı {Channel} gönderimi başarısız: {Error}",
                channel, result.Error ?? (result.Simulated ? "sağlayıcı yapılandırılmamış (simülasyon)" : "bilinmeyen hata"));
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Kurum kaydı {Channel} gönderiminde hata.", channel);
            return false;
        }
    }

    /// <summary>
    /// Hoş geldin e-postası — kurum kodu + nereden giriş yapılacağı (best-effort).
    /// </summary>
    /// <remarks>
    /// <b>GEÇİCİ PAROLA E-POSTAYA YAZILMAZ.</b> E-posta kutusu kalıcı, iletilebilir ve çoğu
    /// kurulumda sunucuda düz metin saklanan bir ortamdır; oraya yazılan parola kayıt anından
    /// aylar sonra da okunabilir hâlde durur. Parola kullanıcıya YALNIZCA kayıt ekranında ve
    /// indirdiği PDF'te verilir — ikisi de kullanıcının kontrolündedir.
    /// </remarks>
    private async Task SendWelcomeAsync(TenantSignupStartRequest form, string tenantCode, CancellationToken ct)
    {
        // ŞIK ŞABLON (18 Kas 2026): doğrulama kodu e-postasıyla aynı görsel dil (NoticeEmailTemplate).
        var body = NoticeEmailTemplate.Build(new NoticeEmailContent(
            Title: "HESABINIZ HAZIR",
            Preheader: $"{form.TenantName} için BeautyAsist hesabınız hazır; {TrialDays} günlük ücretsiz denemeniz başladı.",
            Greeting: $"Merhaba {form.OwnerName},",
            Paragraphs:
            [
                $"{form.TenantName} için BeautyAsist hesabınız hazır. {TrialDays} günlük ücretsiz denemeniz başladı.",
                "Geçici şifreniz güvenlik gereği bu e-postaya yazılmaz; kayıt ekranında gösterildi ve indirdiğiniz giriş bilgileri belgesinde yer alıyor. Belgeyi indirmediyseniz giriş ekranındaki “şifremi unuttum” akışını kullanın.",
            ],
            TenantName: form.TenantName,
            HighlightLabel: "Kurum Kodu",
            Highlight: tenantCode,
            CardTitle: "HESAP BİLGİLERİ",
            Rows: [new("E-Posta", form.Email), new("Deneme", $"{TrialDays} gün ücretsiz")],
            Notes: ["Güvenlik gereği şifre e-postayla gönderilmez.", $"Destek almak için kurum kodunuzu ({tenantCode}) belirtmeniz yeterlidir."],
            AppLinks: true));

        await TrySendAsync(() => _messaging.SendEmailAsync(form.Email, $"BeautyAsist hesabınız hazır ({tenantCode})", body, ct), "hoş geldin e-postası");
    }
}
