using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GuzellikMerkezi.Application.Abstractions;
using GuzellikMerkezi.Application.Common;
using GuzellikMerkezi.Application.Features.Features;
using GuzellikMerkezi.Application.Features.PlatformMessaging;
using GuzellikMerkezi.Application.Features.Waitlist;
using GuzellikMerkezi.Application.Features.WhatsApp;
using GuzellikMerkezi.Domain;
using GuzellikMerkezi.Domain.Entities;
using GuzellikMerkezi.Domain.Enums;
using GuzellikMerkezi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace GuzellikMerkezi.Infrastructure.Services;

public sealed class WhatsAppService : IWhatsAppService
{
    private const string DefaultTemplate =
        "Merhaba {ad}, {tarih} {saat} tarihli {hizmet} randevunuzu hatırlatırız. " +
        "Onaylıyorsanız EVET, iptal için HAYIR, ertelemek için ERTELE yazın. — {salon}";

    // Bekleme listesi otomasyonu şablonları (sabit — hatırlatma şablonundan bağımsız).
    // {hizmet} boş gelebildiğinden şablonlarda "{hizmet}" yerine hizmet cümleciği ({hizmetcumle})
    // kullanılır: hizmet varsa "Lazer Epilasyon randevusu", yoksa sadece "randevu" yazılır.
    private const string WaitlistOfferTemplate =
        "Merhaba {ad}, bekleme listesinde olduğunuz {tarih} {saat} için yer açıldı! " +
        "{hizmetcumlei} istiyorsanız EVET, vazgeçmek için HAYIR yazın.{salonimza}";
    private const string WaitlistActivatedTemplate =
        "Merhaba {ad}, {tarih} {saat} için {hizmetcumlen} oluşturuldu. Sizi bekliyoruz!{salonimza}";
    /// <summary>KVKK açık rıza isteği. Müşteri ONAYLIYORUM yazınca kayıt otomatik onaylanır.</summary>
    /// <summary>KVKK isteği mesajının şablon adı — gelen yanıt bununla eşleştirilir.</summary>
    internal const string KvkkTemplateName = "kvkk-consent";
    private const string KvkkConsentTemplate =
        "Merhaba {ad}, {salon} olarak kişisel verilerinizi (ad, telefon, işlem geçmişi) randevu ve " +
        "hizmet süreçlerinizi yürütmek için işliyoruz. Aydınlatma metnimiz ekteki PDF'tedir. " +
        "KVKK kapsamında açık rızanızı veriyorsanız ONAYLIYORUM yazmanız yeterlidir; dilediğiniz " +
        "zaman geri çekebilirsiniz.{link}";
    /// <summary>Onay alındıktan sonra müşteriye gönderilen teşekkür/bilgi mesajı.</summary>
    private const string KvkkThanksTemplate =
        "Teşekkürler {ad}, KVKK onayınız kaydedildi. İyi günler dileriz! — {salon}";
    private const string RatingLinkTemplate =
        "Merhaba {ad}! {salon} ziyaretiniz için teşekkür ederiz 💐 Deneyiminizi 1 dakikada değerlendirir misiniz? " +
        "Hem personelimizi hem salonumuzu puanlayabilirsiniz: {link} (Bağlantı 24 saat geçerlidir.)";

    private readonly GuzellikDbContext _db;
    private readonly IEncryptionService _encryption;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<WhatsAppService> _logger;
    private readonly IFeatureService _features;
    private readonly IWhatsAppBillingService _billing;
    private readonly ICurrentUser _currentUser;
    private readonly IWaitlistService _waitlist;
    private readonly Application.Features.AppNotifications.IAppNotificationService _notifications;
    private readonly Application.Features.PublicSalons.IKvkkDocumentService _kvkkDocuments;

    /// <summary>
    /// Randevu durum geçişleri KANONİK servisten geçer (kilit + taze okuma). Çalışma anında
    /// çözülür: AppointmentService → IWaitlistService → … zinciri ctor bağımlılığında döngü riski taşır.
    /// </summary>
    private readonly IServiceProvider _services;
    private readonly IWhatsAppEventRelay? _relay;

    /// <param name="relay">
    /// Chatwoot iletimi (olaylar önce BeautyAsist'e). DI kayıtlıysa enjekte edilir; null (testler) = iletim yok.
    /// </param>
    public WhatsAppService(GuzellikDbContext db, IEncryptionService encryption, IHttpClientFactory httpFactory, IConfiguration config, ILogger<WhatsAppService> logger, IFeatureService features, IWhatsAppBillingService billing, ICurrentUser currentUser, IWaitlistService waitlist, Application.Features.AppNotifications.IAppNotificationService notifications, Application.Features.PublicSalons.IKvkkDocumentService kvkkDocuments, IServiceProvider services, IWhatsAppEventRelay? relay = null)
    {
        _relay = relay;
        _db = db;
        _encryption = encryption;
        _httpFactory = httpFactory;
        _config = config;
        _logger = logger;
        _features = features;
        _billing = billing;
        _currentUser = currentUser;
        _waitlist = waitlist;
        _notifications = notifications;
        _kvkkDocuments = kvkkDocuments;
        _services = services;
    }

    // Personel müşteri telefonunu yalnızca son 4 hane görür; ham numara API'den hiç çıkmaz.
    private bool IsStaffViewer => _currentUser.Role == UserRole.Staff;

    // ==================== KURUM: AYAR (içerik + faturalama tercihleri) ====================

    public async Task<Result<WhatsAppSettingsDto>> GetSettingsAsync(Guid tenantId, CancellationToken ct = default)
    {
        var s = await _db.WhatsAppSettings.AsNoTracking().FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        return Result<WhatsAppSettingsDto>.Success(BuildSettingsDto(s));
    }

    public async Task<Result<WhatsAppSettingsDto>> SaveSettingsAsync(Guid tenantId, SaveWhatsAppSettingsRequest request, CancellationToken ct = default)
    {
        var s = await _db.WhatsAppSettings.FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (s is null)
        {
            s = new WhatsAppSettings(tenantId);
            _db.WhatsAppSettings.Add(s);
        }
        s.UpdateContent(request.ReminderTemplate);
        // ESKİ İSTEMCİ TAVANI SİLMESİN: kredi tavanını bilmeyen sürüm alanı hiç göndermez (null gelir);
        // birim işareti yoksa mevcut tavan korunur. Yeni istemci "Credits" ile boş gönderirse silinir.
        var capCredits = string.Equals(request.SpendCapUnit, "Credits", StringComparison.OrdinalIgnoreCase)
            ? request.MonthlySpendCapCredits
            : s.MonthlySpendCapCredits;
        s.UpdateBillingPreferences(request.MarketingEnabled, request.AllowWalletOverage, capCredits);
        // Meta şablon adları BURADA GÜNCELLENMEZ: platform yönetir (BindConnectionAsync). UpdateTemplateBindings
        // altı alanı birden yazar — kurum kaydından çağrılsaydı her kayıt platformun girdiği adları silerdi.

        // Kanal alanı GELMEDİYSE mevcut seçim korunur: kanalları bilmeyen eski istemci (mağazadaki
        // mobil sürüm) ayarları kaydettiğinde kurumun SMS tercihi sessizce WhatsApp'a dönmesin.
        // Geçersiz kanal (ör. e-posta) 400 döner — varsayılana düşürülmez.
        try
        {
            s.UpdateChannelPreferences(
                request.RatingLinkChannel ?? s.RatingLinkChannel,
                request.WaitlistActivatedChannel ?? s.WaitlistActivatedChannel,
                request.KvkkChannel ?? s.KvkkChannel);
        }
        catch (Domain.Exceptions.DomainException ex)
        {
            return Result<WhatsAppSettingsDto>.Failure(Error.Validation(ex.Message));
        }

        await _db.SaveChangesAsync(ct);
        return Result<WhatsAppSettingsDto>.Success(BuildSettingsDto(s));
    }

    // ==================== PLATFORM: BAĞLANTI YÖNETİMİ ====================

    public async Task<Result<IReadOnlyCollection<WhatsAppConnectionDto>>> GetConnectionsAsync(CancellationToken ct = default)
    {
        var webhookUrl = BuildWebhookUrl();
        var tenants = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Include(t => t.SubscriptionPlan)
            .Where(t => !t.IsDeleted)
            .Select(t => new { t.Id, t.Name, PlanName = t.SubscriptionPlan != null ? t.SubscriptionPlan.Name : null })
            .ToListAsync(ct);

        var settings = await _db.WhatsAppSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(x => !x.IsDeleted)
            .ToListAsync(ct);
        var byTenant = settings.ToDictionary(x => x.TenantId);

        var list = tenants.Select(t =>
        {
            byTenant.TryGetValue(t.Id, out var s);
            return ToConnectionDto(t.Id, t.Name, t.PlanName, s, webhookUrl);
        }).OrderBy(x => x.TenantName).ToList();

        return Result<IReadOnlyCollection<WhatsAppConnectionDto>>.Success(list);
    }

    public async Task<Result<WhatsAppConnectionDto>> BindConnectionAsync(Guid tenantId, BindWhatsAppConnectionRequest request, CancellationToken ct = default)
    {
        var tenant = await _db.Tenants.IgnoreQueryFilters().Include(t => t.SubscriptionPlan)
            .FirstOrDefaultAsync(t => t.Id == tenantId && !t.IsDeleted, ct);
        if (tenant is null) return Result<WhatsAppConnectionDto>.Failure(Error.NotFound("Kurum bulunamadı."));

        var s = await _db.WhatsAppSettings.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (s is null)
        {
            s = new WhatsAppSettings(tenantId);
            _db.WhatsAppSettings.Add(s);
        }

        if (!Enum.TryParse<WhatsAppConnectionStatus>(request.ConnectionStatus, ignoreCase: true, out var status))
            status = string.IsNullOrWhiteSpace(request.PhoneNumberId) ? WhatsAppConnectionStatus.NotConnected : WhatsAppConnectionStatus.Connected;

        // Aynı phone_number_id başka kuruma bağlı mı? (webhook tenant çözümü tekilliğe dayanır)
        if (!string.IsNullOrWhiteSpace(request.PhoneNumberId))
        {
            var clash = await _db.WhatsAppSettings.IgnoreQueryFilters().AsNoTracking()
                .AnyAsync(x => x.TenantId != tenantId && !x.IsDeleted && x.PhoneNumberId == request.PhoneNumberId.Trim(), ct);
            if (clash) return Result<WhatsAppConnectionDto>.Failure(Error.Conflict("Bu numara (phone_number_id) başka bir kuruma bağlı."));
        }

        // Chatwoot gelen kutusu da tekildir: köprü kurumu YALNIZ bu kimlikle bulur.
        if (request.ChatwootInboxId is > 0 and var inboxId)
        {
            var inboxOwner = await _db.WhatsAppSettings.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.TenantId != tenantId && !x.IsDeleted && x.ChatwootInboxId == inboxId)
                .Select(x => (Guid?)x.TenantId)
                .FirstOrDefaultAsync(ct);
            if (inboxOwner is { } ownerId)
            {
                // Yalnız platform yöneticisi bağlar ve tüm kurumları zaten görür: adı yazmak bağın nerede
                // kaldırılacağını gösterir (silinmekte olan kurum listede görünmeyebilir).
                var ownerName = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
                    .Where(t => t.Id == ownerId).Select(t => t.Name).FirstOrDefaultAsync(ct);
                return Result<WhatsAppConnectionDto>.Failure(Error.Conflict(
                    $"Bu Chatwoot gelen kutusu başka bir kuruma bağlı ({ownerName ?? "bilinmeyen kurum"}). Önce oradaki bağı kaldırın."));
            }
        }

        s.BindConnection(request.PhoneNumberId, request.BusinessAccountId, request.DisplayPhoneNumber, status, request.VerifyToken);
        // null = MEVCUT korunur (alanı bilmeyen istemci bağı silmesin); 0 = kaldır.
        if (request.ChatwootInboxId is { } chatwootInbox) s.SetChatwootInbox(chatwootInbox);
        if (request.RecordRepliesOnly is { } repliesOnly) s.SetRecordRepliesOnly(repliesOnly);
        if (request.AccessTokenOverride is not null)
        {
            var enc = string.IsNullOrWhiteSpace(request.AccessTokenOverride) ? null : _encryption.Encrypt(request.AccessTokenOverride.Trim());
            s.SetAccessTokenOverride(enc);
        }
        // Meta onaylı şablon adları (platform yönetir). null = MEVCUT korunur, boş metin = temizle:
        // UpdateTemplateBindings altı alanı birden yazar; alanları göndermeyen kayıt şablonları silmesin.
        s.UpdateTemplateBindings(
            request.KvkkTemplateName ?? s.KvkkTemplateName,
            request.ReminderTemplateName ?? s.ReminderTemplateName,
            request.TemplateLanguageCode ?? s.TemplateLanguageCode,
            request.WaitlistOfferTemplateName ?? s.WaitlistOfferTemplateName,
            request.WaitlistActivatedTemplateName ?? s.WaitlistActivatedTemplateName,
            request.RatingTemplateName ?? s.RatingTemplateName);
        await _db.SaveChangesAsync(ct);

        return Result<WhatsAppConnectionDto>.Success(
            ToConnectionDto(tenant.Id, tenant.Name, tenant.SubscriptionPlan?.Name, s, BuildWebhookUrl()));
    }

    /// <summary>
    /// Platform bağlantı satırı — liste ve bağlama yanıtı AYNI eşleyiciden geçer (şablon adları dahil);
    /// biri eksik kalsaydı pencere yalnız durumu değiştirmek için açıldığında şablonları boş görüp silerdi.
    /// </summary>
    private static WhatsAppConnectionDto ToConnectionDto(Guid tenantId, string tenantName, string? planName, WhatsAppSettings? s, string webhookUrl) =>
        new(
            tenantId, tenantName, planName,
            s?.PhoneNumberId, s?.BusinessAccountId, s?.DisplayPhoneNumber,
            (s?.ConnectionStatus ?? WhatsAppConnectionStatus.NotConnected).ToString(),
            s?.IsConnected ?? false,
            !string.IsNullOrWhiteSpace(s?.AccessTokenEncrypted),
            webhookUrl,
            s?.KvkkTemplateName,
            s?.ReminderTemplateName,
            s?.TemplateLanguageCode ?? "tr",
            s?.WaitlistOfferTemplateName,
            s?.WaitlistActivatedTemplateName,
            s?.RatingTemplateName,
            s?.ChatwootInboxId,
            s?.RecordRepliesOnly ?? false);

    public async Task<Result<ReminderResultDto>> SendTestMessageAsync(Guid tenantId, SendTestMessageRequest request, CancellationToken ct = default)
    {
        var toPhone = NormalizePhone(request.ToPhone);
        if (toPhone.Length == 0) return Result<ReminderResultDto>.Failure(Error.Validation("Geçerli bir telefon numarası girin."));

        var salon = await _db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Name).FirstOrDefaultAsync(ct) ?? "Salonumuz";
        var body = string.IsNullOrWhiteSpace(request.Text)
            ? $"Merhaba! {salon} WhatsApp bağlantısı başarıyla test edildi. ✅"
            : request.Text!.Trim();

        var ctx = await ResolveSendContextAsync(tenantId, ct);
        if (!ctx.Live)
            return Result<ReminderResultDto>.Failure(Error.Conflict("Kurumun WhatsApp bağlantısı aktif değil. Önce numarayı bağlayın ve durumu 'Connected' yapın."));

        var outcome = await SendViaMetaAsync(ctx.PhoneNumberId!, ctx.Token, toPhone, body, ct);
        _db.WhatsAppMessages.Add(new WhatsAppMessage(
            tenantId, null, null, null, WhatsAppMessageDirection.Outbound,
            toPhone, body, outcome.Success ? WhatsAppMessageStatus.Sent : WhatsAppMessageStatus.Failed,
            templateName: "connection-test", providerMessageId: outcome.ProviderMessageId, error: outcome.Error,
            category: WhatsAppMessageCategory.Utility, billingSource: WhatsAppBillingSource.None));
        await _db.SaveChangesAsync(ct);

        return Result<ReminderResultDto>.Success(new ReminderResultDto(outcome.Success, false, toPhone, body, outcome.ProviderMessageId, outcome.Error));
    }

    // ==================== GÖNDERİM ====================

    public Task<Result<ReminderResultDto>> SendReminderAsync(Guid tenantId, Guid appointmentId, CancellationToken ct = default)
        => SendReminderCoreAsync(tenantId, appointmentId, automatic: false, ct);

    /// <inheritdoc />
    public async Task<Result<ReminderResultDto>> SendAutomaticReminderAsync(Guid tenantId, Guid appointmentId, CancellationToken ct = default)
    {
        /*
         * SAHİPLENME, GÖNDERİMDEN ÖNCE VE TEK ATOMİK UPDATE İLE.
         *
         * SOMUT AÇIK (denetim, 31 Ağu 2026): arka plan taraması randevuları `LastReminderAtUtc IS
         * NULL` süzgeciyle SEÇİYOR, damgayı ise gönderim BAŞARILI olduktan SONRA vuruyordu. İki API
         * örneği (ya da iki zamanlayıcı turu) aynı randevuyu aynı anda seçip ikisi de "damgasız"
         * görüyor, müşteriye AYNI hatırlatma iki kez gidiyor ve kontör iki kez rezerve ediliyordu.
         * `DispatchAsync` içindeki "önceki deneme sürüyor mu?" kontrolü de SELECT+INSERT olduğu için
         * bu yarışı kapatmıyordu.
         *
         * Çözüm sayma değil, KOŞULLU UPDATE: `SET LastReminderAtUtc=@now WHERE ... AND
         * LastReminderAtUtc IS NULL`. MariaDB satır kilidi tek kazanan bırakır; etkilenen satır
         * sayısı 0 ise yarışı kaybettik ve sağlayıcıya HİÇ gitmeden başarıyla çıkarız.
         */
        var claimedAtUtc = DateTime.UtcNow;
        int claimed;
        try
        {
            claimed = await _db.Appointments.IgnoreQueryFilters()
                .Where(a => a.TenantId == tenantId && a.Id == appointmentId && !a.IsDeleted && a.LastReminderAtUtc == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(a => a.LastReminderAtUtc, claimedAtUtc)
                    .SetProperty(a => a.UpdatedAtUtc, claimedAtUtc), ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[WhatsApp] Hatırlatma sahiplenilemedi: {Appointment}", appointmentId);
            return Result<ReminderResultDto>.Failure(Error.Validation("Hatırlatma sahiplenilemedi."));
        }

        if (claimed == 0)
        {
            // Başka bir örnek (ya da önceki tur) bu randevuyu zaten aldı — mükerrer değil, no-op.
            return Result<ReminderResultDto>.Success(
                new ReminderResultDto(false, false, string.Empty, string.Empty, null, null));
        }

        var result = await SendReminderCoreAsync(tenantId, appointmentId, automatic: true, ct);

        /*
         * SAĞLAYICIYA HİÇ GİDİLMEDİYSE SAHİPLENME BIRAKILIR.
         *
         * Paket/kota/kontör kapısına takılmak ya da telefonun çözülememesi "hatırlatma yapıldı"
         * demek değildir; damga kalırsa kota ertesi ay açıldığında bu randevu bir daha HİÇ
         * denenmez. Buna karşılık sağlayıcı ÇAĞRILDIYSA (kabul etsin ya da reddetsin) damga
         * KALIR: tekrar denemek mükerrer mesaj riski taşır ve başarısız satır zaten mesaj
         * listesinde sebebiyle görünür.
         */
        if (ShouldReleaseReminderClaim(result))
        {
            try
            {
                await _db.Appointments.IgnoreQueryFilters()
                    .Where(a => a.TenantId == tenantId && a.Id == appointmentId && a.LastReminderAtUtc == claimedAtUtc)
                    .ExecuteUpdateAsync(s => s.SetProperty(a => a.LastReminderAtUtc, (DateTime?)null), ct);
            }
            catch (Exception ex)
            {
                // Bırakamamak veri bozmaz, yalnız bu randevu bir daha otomatik denenmez.
                _logger.LogWarning(ex, "[WhatsApp] Hatırlatma sahiplenmesi geri alınamadı: {Appointment}", appointmentId);
            }
        }

        return result;
    }

    /// <summary>
    /// Sağlayıcıya hiç gidilmediği için sahiplenmenin bırakılması gereken durumlar.
    /// <para>Gönderim ENGELLENDİ (paket/kota/kontör/şablon) ya da istek hiç oluşturulamadı
    /// (randevu yok, telefon yok) → bırak. Sağlayıcı çağrıldıysa → bırakma.</para>
    /// </summary>
    private static bool ShouldReleaseReminderClaim(Result<ReminderResultDto> result)
    {
        if (!result.IsSuccess) return true;
        // Başarı ama gönderim yok + hata da yok = telefon çözülemedi (DispatchResult.Skipped).
        return result.Value is { Sent: false, Error: null };
    }

    private async Task<Result<ReminderResultDto>> SendReminderCoreAsync(Guid tenantId, Guid appointmentId, bool automatic, CancellationToken ct)
    {
        if (!await _features.IsFeatureAllowedAsync(tenantId, FeatureCatalog.NotificationsWhatsApp, ct))
            return Result<ReminderResultDto>.Failure(Error.Conflict("WhatsApp gönderimi paketinizde yok. Üst pakete geçerek kullanabilirsiniz."));

        var appt = await _db.Appointments
            .Include(a => a.Customer)
            .Include(a => a.ServiceDefinition)
            .Include(a => a.Branch)
            .Include(a => a.StaffMember)
            .FirstOrDefaultAsync(a => a.TenantId == tenantId && a.Id == appointmentId, ct);
        if (appt is null) return Result<ReminderResultDto>.Failure(Error.NotFound("Randevu bulunamadı."));

        var phone = appt.Customer?.Phone;
        if (string.IsNullOrWhiteSpace(phone))
            return Result<ReminderResultDto>.Failure(Error.Validation("Müşterinin telefon numarası yok; hatırlatma gönderilemez."));

        var settings = await _db.WhatsAppSettings.FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        var body = RenderTemplate(settings?.ReminderTemplate ?? DefaultTemplate, appt);

        /*
         * 24 SAAT PENCERESİ KAPALIYKEN ONAYLI ŞABLON KULLANILIR.
         *
         * Meta, müşteri son 24 saatte yazmadıysa serbest metni İLETMEZ. Gerçek hayatta hatırlatma
         * mesajlarının neredeyse tamamı bu durumdadır (müşteri önce yazmaz), yani şablon bağlanmadan
         * canlıda hatırlatma HİÇ ULAŞMAZ — panelde "başarısız" görünür, sebebi Meta'nın ham hata
         * metnidir. Ayardaki `ReminderTemplateName` bu yüzden vardı ama gönderim yolunda hiç
         * okunmuyordu; artık okunuyor.
         *
         * Parametre sırası Meta'da onaylanan şablonla BİREBİR aynı olmalı (bkz. WhatsAppSettings):
         *   {{1}}=ad, {{2}}=tarih, {{3}}=saat, {{4}}=hizmet, {{5}}=kurum
         */
        var local = appt.StartUtc.AddHours(3); // Türkiye UTC+3
        var salonName = await SalonNameAsync(tenantId, appt.BranchId, ct);
        var reminderParams = new[]
        {
            TemplateParam(appt.Customer?.FullName, "Değerli müşterimiz"),
            local.ToString("dd.MM.yyyy"),
            local.ToString("HH:mm"),
            TemplateParam(appt.ServiceDefinition?.Name, "hizmet"),
            TemplateParam(salonName, "Salonumuz"),
        };

        var result = await DispatchAsync(tenantId, appt.BranchId, appt.Id, appt.CustomerId, waitlistEntryId: null,
            phone!, body, WhatsAppMessageCategory.Utility, templateName: "reminder", ct,
            attachment: null,
            templateFallback: s => string.IsNullOrWhiteSpace(s?.ReminderTemplateName)
                ? null
                : new TemplateFallback(s.ReminderTemplateName!, s.TemplateLanguageCode, reminderParams),
            // Şablon tanımlı değilken pencere kapalıysa denemek yerine ANLAŞILIR sebeple engelle:
            // serbest metin nasılsa Meta'dan dönecek, üstelik kontör rezervasyonu boşuna yapılacaktı.
            requireTemplateOutsideWindow: true);

        if (result.Blocked)
            return Result<ReminderResultDto>.Failure(Error.Conflict(result.BlockReason!));

        if (result.Success)
        {
            // Otomatik yolda damga sahiplenme anında ATILDI (bkz. SendAutomaticReminderAsync);
            // burada yalnız müşteri onay rozeti Beklemede'ye çekilir. Elle gönderimde ikisi de
            // burada yapılır — yönetici aynı randevuyu bilerek tekrar hatırlatabilir.
            if (automatic) appt.MarkReminderPendingConfirmation();
            else appt.MarkReminderSent();
            await _db.SaveChangesAsync(ct);
        }

        var resultPhone = IsStaffViewer ? PhoneMask.Mask(result.ToPhone) : result.ToPhone;
        return Result<ReminderResultDto>.Success(new ReminderResultDto(result.Success, result.Simulated, resultPhone, body, result.ProviderMessageId, result.Error));
    }

    public async Task<Result<IReadOnlyCollection<WhatsAppMessageDto>>> RecentMessagesAsync(Guid tenantId, Guid? appointmentId, CancellationToken ct = default)
    {
        var q = _db.WhatsAppMessages.AsNoTracking().Where(m => m.TenantId == tenantId);
        if (appointmentId.HasValue) q = q.Where(m => m.AppointmentId == appointmentId.Value);
        var rows = await q.OrderByDescending(m => m.CreatedAtUtc).Take(50)
            .Select(m => new WhatsAppMessageDto(m.Id, m.AppointmentId, m.CustomerId, m.Direction, m.Phone, m.Body, m.Status, m.Intent, m.ProviderMessageId, m.ErrorMessage, m.CreatedAtUtc, m.Category, m.BillingSource, m.ChargedCredits))
            .ToListAsync(ct);
        if (IsStaffViewer) rows = rows.Select(r => r with { Phone = PhoneMask.Mask(r.Phone) }).ToList();
        return Result<IReadOnlyCollection<WhatsAppMessageDto>>.Success(rows);
    }

    /// <summary>
    /// GÖNDERİM SONUCUNU ÇAĞIRANA (kuyruğa) BİLDİRİR.
    ///
    /// <para>
    /// Bu yol eskiden her hatayı yutup normal dönüyordu; kalıcı iş kuyruğu bunu BAŞARI sayıp işi
    /// kapatıyor, gönderilemeyen teklif hiç yeniden denenmeden kayboluyordu. Artık "bilerek
    /// atlandı" ile "gönderilemedi" ayrılır; ikincisinde kuyruk yeniden dener, tükenirse
    /// dead-letter'a düşer ve sistem sayfasında görünür.
    /// </para>
    /// </summary>
    public async Task<WhatsAppDispatchReport> SendWaitlistOfferAsync(Guid tenantId, Guid waitlistEntryId, CancellationToken ct = default)
    {
        try
        {
            var entry = await _db.WaitlistEntries.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(w => w.TenantId == tenantId && w.Id == waitlistEntryId && !w.IsDeleted, ct);
            if (entry is null || entry.PreferredStartUtc is not { } startUtc) return WhatsAppDispatchReport.Skipped;

            var customer = await _db.Customers.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Id == entry.CustomerId, ct);
            if (customer is null || string.IsNullOrWhiteSpace(customer.Phone)) return WhatsAppDispatchReport.Skipped;

            var serviceName = entry.ServiceDefinitionId is { } sid
                ? await _db.ServiceDefinitions.IgnoreQueryFilters().AsNoTracking().Where(s => s.Id == sid).Select(s => s.Name).FirstOrDefaultAsync(ct) ?? string.Empty
                : string.Empty;
            // Şube adı yoksa kurum adına düş — imzasız mesaj gitmesin.
            var salonName = entry.BranchId is { } bid
                ? await _db.Branches.IgnoreQueryFilters().AsNoTracking().Where(b => b.Id == bid).Select(b => b.Name).FirstOrDefaultAsync(ct) ?? string.Empty
                : string.Empty;
            if (string.IsNullOrWhiteSpace(salonName))
                salonName = await _db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Name).FirstOrDefaultAsync(ct) ?? string.Empty;

            var body = RenderSlotTemplate(WaitlistOfferTemplate, customer.FullName, startUtc, serviceName, salonName);
            var slotParams = SlotTemplateParams(customer.FullName, startUtc, serviceName, salonName);
            return Report(await DispatchAsync(tenantId, entry.BranchId, appointmentId: null, entry.CustomerId, waitlistEntryId: entry.Id, customer.Phone!, body, WhatsAppMessageCategory.Utility, templateName: "waitlist-offer", ct,
                attachment: null,
                templateFallback: s => string.IsNullOrWhiteSpace(s?.WaitlistOfferTemplateName)
                    ? null
                    : new TemplateFallback(s.WaitlistOfferTemplateName!, s.TemplateLanguageCode, slotParams)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Bekleme teklifi gönderilemedi: {Entry}", waitlistEntryId);
            return WhatsAppDispatchReport.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Gönderim sonucunu kuyruğun anlayacağı üç durumdan birine çevirir.
    /// ENGELLENEN gönderim (paket/kota/kontör) bir HATA DEĞİLDİR: tekrar denemek aynı duvara
    /// çarpar, iş başarıyla kapanmalıdır. Sağlayıcının reddettiği gönderim ise yeniden denenir.
    /// </summary>
    private static WhatsAppDispatchReport Report(DispatchResult result)
    {
        if (result.Blocked) return WhatsAppDispatchReport.Skipped;
        // Kayıt yok + engellenmemiş = gönderim hiç DENENMEDİ (telefon çözümlenemedi) → atlandı.
        if (result.Message is null) return WhatsAppDispatchReport.Skipped;
        return result.Success
            ? WhatsAppDispatchReport.Sent
            : WhatsAppDispatchReport.Failed(result.Error ?? "WhatsApp gönderimi başarısız.");
    }


    /// <summary>Hediye kartı mesajının şablon adı — mükerrer koruması bununla eşleşir.</summary>
    private const string GiftCardTemplateName = "gift-card";
    private const string GiftCardMessageTemplate =
        "Merhaba{ad}, {salon} hediye kartınız hazır! 🎁 Kart ekteki PDF'tedir; " +
        "işletmemizde kart üzerindeki kodu göstermeniz yeterlidir.{gecerlilik}";

    /// <summary>
    /// Hediye kartını PDF olarak gönderir.
    ///
    /// PDF'İ İSTEMCİ ÜRETİR ama SUNUCU DOĞRULAR: gelen `giftCardId` gerçekten bu kuruma ait mi,
    /// kart geçerli mi, numara kime ait? Aksi hâlde uç, herhangi bir PDF'i herhangi bir numaraya
    /// kurumun kontöründen gönderen açık bir kapı olurdu.
    /// </summary>
    public async Task<Result<ReminderResultDto>> SendGiftCardAsync(Guid tenantId, SendGiftCardRequest request, CancellationToken ct = default)
    {
        /*
         * ŞUBE KAPSAMI KORUNUR — `IgnoreQueryFilters` YOK.
         *
         * Bu bir İSTEK BAĞLAMI ucudur (arka plan işi değil): global query filter tenant VE şube
         * kapsamını uygular. Filtreyi kapatıp yalnız TenantId'yi elle kontrol etmek, aynı kurumun
         * BAŞKA ŞUBESİNE ait bir kart kimliği bilinirse o kartın gönderilmesine izin verirdi
         * (BOLA). Kartı bulamamak = yetkisi yok; ayrı bir "yetkisiz" mesajı da kartın varlığını
         * sızdırmamak için verilmez.
         */
        var card = await _db.GiftCards.AsNoTracking()
            .FirstOrDefaultAsync(g => g.TenantId == tenantId && g.Id == request.GiftCardId, ct);
        if (card is null) return Result<ReminderResultDto>.Failure(Error.NotFound("Hediye kartı bulunamadı."));

        // GEÇERSİZ KART GÖNDERİLMEZ: süresi dolmuş ya da bakiyesi bitmiş bir kartı müşteriye
        // yollamak, kontörü boşa harcamanın yanında müşteriyi de işletmeye boşuna getirir.
        if (!card.IsValid(DateTime.UtcNow))
            return Result<ReminderResultDto>.Failure(Error.Validation("Kart geçerli değil (pasif, süresi dolmuş, hakkı bitmiş veya bakiyesi yok)."));

        // Numara: istekte verilen ya da karta bağlı müşterinin kayıtlı numarası.
        var phone = (request.Phone ?? string.Empty).Trim();
        Customer? customer = null;
        if (card.CustomerId.HasValue)
        {
            // Müşteri de kapsam içinden okunur (aynı gerekçe).
            customer = await _db.Customers.AsNoTracking()
                .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Id == card.CustomerId.Value, ct);
            if (phone.Length == 0) phone = customer?.Phone ?? string.Empty;
        }
        if (phone.Length == 0)
            return Result<ReminderResultDto>.Failure(Error.Validation("Gönderilecek telefon numarası yok."));

        /*
         * NUMARA KEYFİ OLAMAZ.
         *
         * Kart bir müşteriye bağlıysa gönderim YALNIZ o müşterinin kayıtlı numarasına yapılır:
         * aksi hâlde uç, kurumun kontörüyle istenen numaraya belge gönderen bir kanala dönerdi
         * (kartın kendisi de değerli bir belgedir). Kart müşterisizse serbest numara kabul edilir —
         * o kart zaten kime verileceği belli olmayan basılı bir karttır.
         */
        if (customer is not null)
        {
            var registered = NormalizePhone(customer.Phone ?? string.Empty);
            var requested = NormalizePhone(phone);
            if (registered.Length == 0)
                return Result<ReminderResultDto>.Failure(Error.Validation("Karta bağlı müşterinin kayıtlı telefonu yok."));
            if (requested.Length > 0 && requested != registered)
                return Result<ReminderResultDto>.Failure(Error.Validation(
                    "Bu kart bir müşteriye tanımlı; yalnızca o müşterinin kayıtlı numarasına gönderilebilir."));
            phone = registered;
        }

        byte[] pdf;
        try
        {
            pdf = Convert.FromBase64String(request.PdfBase64 ?? string.Empty);
        }
        catch (FormatException)
        {
            return Result<ReminderResultDto>.Failure(Error.Validation("Kart dosyası okunamadı."));
        }
        // Boş/absürt boyut reddedilir: Meta 100 MB'a kadar kabul eder ama kart PDF'i birkaç yüz KB'dir.
        if (pdf.Length < 512 || pdf.Length > 8 * 1024 * 1024)
            return Result<ReminderResultDto>.Failure(Error.Validation("Kart dosyası geçersiz boyutta."));
        // İçerik gerçekten PDF mi? ("%PDF-" imzası) Aksi hâlde uç, keyfi dosya taşıyan bir kanal olur.
        if (pdf.Length < 5 || pdf[0] != 0x25 || pdf[1] != 0x50 || pdf[2] != 0x44 || pdf[3] != 0x46)
            return Result<ReminderResultDto>.Failure(Error.Validation("Kart dosyası PDF değil."));

        var salonName = await SalonNameAsync(tenantId, card.BranchId, ct);
        var firstName = customer is null ? string.Empty : FirstName(customer.FullName);
        var validity = card.ValidUntilUtc.HasValue
            ? $" Son kullanma: {card.ValidUntilUtc.Value.ToLocalTime():dd.MM.yyyy}."
            : string.Empty;

        var body = GiftCardMessageTemplate
            .Replace("{ad}", firstName.Length == 0 ? string.Empty : $" {firstName}")
            .Replace("{salon}", salonName)
            .Replace("{gecerlilik}", validity);

        // Ek ZORUNLU: mesaj kartın ekte olduğunu söylüyor, eksiz gitmesi anlamsız (bkz. OutboundAttachment).
        var attachment = new OutboundAttachment(pdf, $"Hediye-Karti-{card.Code}.pdf", Required: true);

        var dispatch = await DispatchAsync(tenantId, card.BranchId, appointmentId: null, card.CustomerId, waitlistEntryId: null,
            phone, body, WhatsAppMessageCategory.Marketing, templateName: GiftCardTemplateName, ct, attachment,
            /*
             * ŞABLON YEDEĞİ YOK — BİLEREK.
             *
             * Meta şablonları ONAYLI METİNLE gelir; KVKK ya da hatırlatma şablonunu hediye kartı
             * yerine kullanmak, müşteriye tamamen alakasız bir metin göndermek olurdu. Hediye
             * kartına özel onaylı şablon tanımlanana kadar, pencere kapalıyken gönderim
             * denenmez ve kullanıcı sebebi açıkça görür (aşağıdaki bayrak).
             */
            templateFallback: null,
            requireTemplateOutsideWindow: true);

        // Engellendi (paket kapalı / kontör yetersiz / sonucu bilinmeyen önceki deneme):
        // sebep kullanıcıya AYNEN aktarılır, "başarısız" diye yuvarlanmaz.
        if (dispatch.Blocked)
            return Result<ReminderResultDto>.Failure(Error.Conflict(dispatch.BlockReason ?? "Gönderim engellendi."));
        if (dispatch.Message is null)
            return Result<ReminderResultDto>.Failure(Error.Validation("Telefon numarası çözümlenemedi."));
        if (!dispatch.Success)
            return Result<ReminderResultDto>.Failure(Error.Validation(dispatch.Error ?? "WhatsApp gönderimi başarısız."));

        return Result<ReminderResultDto>.Success(new ReminderResultDto(
            true, dispatch.Simulated, dispatch.ToPhone, dispatch.Body, dispatch.ProviderMessageId, dispatch.Error));
    }

    /// <inheritdoc />
    /// <summary>Elle gönderilen randevu hatırlatmasının bakacağı ileri pencere.</summary>
    private static readonly TimeSpan ManualReminderLookahead = TimeSpan.FromDays(7);

    /// <inheritdoc />
    public async Task<MessagingTestResult> SendCustomerAppointmentReminderAsync(Guid tenantId, Guid customerId, string fallbackBody, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var until = now + ManualReminderLookahead;
        var appointmentId = await _db.Appointments.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.TenantId == tenantId && a.CustomerId == customerId && !a.IsDeleted
                     && a.StartUtc > now && a.StartUtc <= until
                     // Taslak (onay bekleyen) randevu hatırlatılmaz — otomatik taramayla aynı kural.
                     && (a.Status == AppointmentStatus.Scheduled || a.Status == AppointmentStatus.Confirmed))
            .OrderBy(a => a.StartUtc)
            .Select(a => (Guid?)a.Id)
            .FirstOrDefaultAsync(ct);

        // Yaklaşan randevu yoksa hatırlatılacak bir şey yoktur: genel mesaj olarak gitseydi tarih/saat boş kalır,
        // müşteri olmayan bir randevuya "EVET" yazardı. Gönderilmez; sebep bildirim geçmişinde görünür.
        if (appointmentId is null)
            return new MessagingTestResult(false, false, null,
                $"Müşterinin önümüzdeki {(int)ManualReminderLookahead.TotalDays} günde randevusu yok; hatırlatma gönderilmedi.");

        // Randevuya bağlı elle hatırlatma: onaylı şablon + damga (MarkReminderSent) — "Hatırlat" düğmesiyle aynı yol.
        var result = await SendReminderAsync(tenantId, appointmentId.Value, ct);
        if (!result.IsSuccess) return new MessagingTestResult(false, false, null, result.Error?.Message);
        var sent = result.Value!;
        return new MessagingTestResult(sent.Sent, sent.Simulated, sent.ProviderMessageId, sent.Error);
    }

    /// <summary>
    /// Bildirim tetikleyicisi → Meta'da onaylı şablon adı. Bu şablonlar BeautyAsist'in platform
    /// WhatsApp hesabında açıldı (24 Kas 2026). Eskiden bu bildirimler yalnız serbest metin
    /// gidiyordu: müşteri son 24 saatte yazmadıysa Meta mesajı kabul edip birkaç saniye sonra
    /// "teslim edilemedi" diye düşürüyordu — kurum "gönderildi" görüyor, müşteriye hiçbir şey ulaşmıyordu.
    /// </summary>
    internal const string PaymentDueTemplateName = "odeme_hatirlatma";
    internal const string SessionRenewalTemplateName = "paket_yenileme";
    internal const string WinBackTemplateName = "sizi_ozledik";
    internal const string BirthdayTemplateName = "dogum_gunu";
    internal const string CampaignTemplateName = "kampanya_duyuru";

    public async Task<MessagingTestResult> SendNotificationAsync(Guid tenantId, Guid customerId, string body, bool marketing, NotificationTrigger trigger, CancellationToken ct = default)
    {
        try
        {
            var customer = await _db.Customers.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Id == customerId && !c.IsDeleted, ct);
            if (customer is null || string.IsNullOrWhiteSpace(customer.Phone))
                return new MessagingTestResult(false, false, null, "Müşterinin telefon numarası yok.");

            // Şablon parametreleri (pencere kapalıyken kullanılır). Şablonlar {{1}} = müşterinin adı,
            // {{2}} = salon (seans yenilemede paket adı), {{3}} = kampanya metni bekler.
            var firstName = FirstName(customer.FullName);
            var salonName = await SalonNameAsync(tenantId, customer.BranchId, ct);
            TemplateFallback? template = trigger switch
            {
                NotificationTrigger.PaymentDue => new TemplateFallback(PaymentDueTemplateName, "tr",
                    new[] { TemplateParam(firstName, "Değerli müşterimiz"), TemplateParam(salonName, "Salonumuz") }),
                NotificationTrigger.SessionRenewal => new TemplateFallback(SessionRenewalTemplateName, "tr",
                    new[] { TemplateParam(firstName, "Değerli müşterimiz"),
                            TemplateParam(await RenewalPackageNameAsync(tenantId, customer.Id, ct), "Seans") }),
                NotificationTrigger.WinBack => new TemplateFallback(WinBackTemplateName, "tr",
                    new[] { TemplateParam(firstName, "Değerli müşterimiz"), TemplateParam(salonName, "Salonumuz") }),
                NotificationTrigger.BirthdayGreeting => new TemplateFallback(BirthdayTemplateName, "tr",
                    new[] { TemplateParam(firstName, "Değerli müşterimiz"), TemplateParam(salonName, "Salonumuz") }),
                NotificationTrigger.Campaign or NotificationTrigger.Manual => new TemplateFallback(CampaignTemplateName, "tr",
                    new[] { TemplateParam(firstName, "Değerli müşterimiz"), TemplateParam(salonName, "Salonumuz"),
                            // Meta şablon gövdesi en çok 1024 karakter: sabit metin (~100) + ad/salon payı.
                            ClipTemplateParam(TemplateParam(body, "-"), 800) }),
                _ => null,
            };

            var category = marketing ? WhatsAppMessageCategory.Marketing : WhatsAppMessageCategory.Utility;
            var result = await DispatchAsync(tenantId, customer.BranchId, appointmentId: null, customer.Id,
                waitlistEntryId: null, customer.Phone!, body, category, templateName: "notification", ct,
                templateFallback: s => template is null ? null : template with { LanguageCode = s?.TemplateLanguageCode ?? "tr" });

            // Engellenen gönderim de BAŞARISIZDIR: sebep (paket/kota/kontör/kampanya izni) çağırana
            // aynen taşınır ki bildirim geçmişinde "neden gitmedi" yazsın.
            if (result.Blocked) return new MessagingTestResult(false, false, null, result.BlockReason);
            if (result.Message is null) return new MessagingTestResult(false, false, null, "Telefon numarası çözümlenemedi.");
            return new MessagingTestResult(result.Success, result.Simulated, result.ProviderMessageId, result.Error);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "WhatsApp bildirimi gönderilemedi: {Customer}", customerId);
            return new MessagingTestResult(false, false, null, ex.Message);
        }
    }

    /// <inheritdoc cref="SendWaitlistOfferAsync" />
    /// <summary>KVKK isteğinin tekrar gönderilmeyeceği süre (otomatik + elle mükerrer gönderim freni).</summary>
    public static readonly TimeSpan KvkkResendCooldown = TimeSpan.FromHours(24);

    /// <summary>Bu müşteriye son <see cref="KvkkResendCooldown"/> içinde başarısız olmamış bir KVKK isteği gitti mi?</summary>
    private async Task<bool> HasRecentKvkkRequestAsync(Guid tenantId, Guid customerId, CancellationToken ct)
    {
        var since = DateTime.UtcNow - KvkkResendCooldown;
        return await _db.WhatsAppMessages.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(m => m.TenantId == tenantId && m.CustomerId == customerId && !m.IsDeleted
                        && m.Direction == WhatsAppMessageDirection.Outbound && m.TemplateName == KvkkTemplateName
                        && m.Status != WhatsAppMessageStatus.Failed && m.CreatedAtUtc >= since, ct);
    }

    public async Task<WhatsAppDispatchReport> SendKvkkConsentRequestAsync(Guid tenantId, Guid customerId, CancellationToken ct = default)
    {
        try
        {
            var customer = await _db.Customers.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Id == customerId && !c.IsDeleted, ct);
            if (customer is null || string.IsNullOrWhiteSpace(customer.Phone)) return WhatsAppDispatchReport.Skipped;
            // Zaten onaylıysa tekrar rahatsız etme.
            if (customer.KvkkConsent) return WhatsAppDispatchReport.Skipped;
            // YAKIN ZAMANDA İSTENDİYSE TEKRAR GÖNDERME (20 Kas 2026 canlı testi): müşteri kaydı KVKK isteğini
            // otomatik kuyruğa alıyor, 10 sn sonra toplu "KVKK mesajı" ikinci kez kuyrukluyordu → müşteriye aynı
            // istek iki kez gitti. Son 24 saatte başarısız olmamış bir istek varsa bu iş sessizce kapanır.
            if (await HasRecentKvkkRequestAsync(tenantId, customerId, ct)) return WhatsAppDispatchReport.Skipped;

            var salonName = await SalonNameAsync(tenantId, customer.BranchId, ct);
            var firstName = FirstName(customer.FullName);

            // KURUMA ÖZEL aydınlatma metni: PDF olarak eklenir, ayrıca herkese açık sayfa
            // linki mesaja konur (PDF'i açamayan müşteri metni tarayıcıda okuyabilsin).
            var link = await KvkkLinkAsync(tenantId, ct);
            byte[]? pdf = null;
            try { pdf = await _kvkkDocuments.BuildPdfAsync(tenantId, customer.FullName, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "KVKK PDF üretilemedi, mesaj eksiz gönderilecek: {Tenant}", tenantId); }

            var body = KvkkConsentTemplate
                .Replace("{ad}", firstName)
                .Replace("{salon}", salonName)
                // Link EN SONDA durur: hem cümleleri bölmez hem WhatsApp önizlemesi doğru çalışır.
                .Replace("{link}", string.IsNullOrEmpty(link) ? string.Empty : $"\n\nMetnin tamamı: {link}");

            var attachment = pdf is null
                ? null
                : new OutboundAttachment(pdf, $"KVKK-Aydinlatma-Metni-{Slugify(salonName)}.pdf");

            return Report(await DispatchAsync(tenantId, customer.BranchId, appointmentId: null, customer.Id, waitlistEntryId: null,
                customer.Phone!, body, WhatsAppMessageCategory.Utility, templateName: KvkkTemplateName, ct,
                attachment,
                // 24 saat penceresi kapalıysa Meta yalnızca onaylı şablon kabul eder.
                settings => string.IsNullOrWhiteSpace(settings?.KvkkTemplateName)
                    ? null
                    : new TemplateFallback(settings.KvkkTemplateName!, settings.TemplateLanguageCode,
                        new[]
                        {
                            TemplateParam(firstName, "Değerli müşterimiz"),
                            TemplateParam(salonName, "Salonumuz"),
                            // Link boş kalabilir (App:PublicBaseUrl tanımsızsa); BOŞ parametre Meta'da
                            // gönderimi reddettirir, o yüzden yer tutucu konur.
                            TemplateParam(link, "-"),
                        })));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "KVKK onay isteği gönderilemedi: {Customer}", customerId);
            return WhatsAppDispatchReport.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Herkese açık KVKK metni sayfasının adresi (WhatsApp mesajındaki link).
    /// Taban adres <c>App:PublicBaseUrl</c> ayarından gelir; tanımlı değilse link konmaz —
    /// çalışmayan bir link göndermek, hiç link göndermemekten kötüdür.
    /// </summary>
    private async Task<string?> KvkkLinkAsync(Guid tenantId, CancellationToken ct)
    {
        var baseUrl = _config["App:PublicBaseUrl"]?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl)) return null;
        var slug = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.Id == tenantId).Select(t => t.Slug).FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(slug) ? null : $"{baseUrl}/kvkk/{slug}";
    }

    /// <summary>Dosya adı için güvenli sadeleştirme (Türkçe karakterler dosya adında sorun çıkarır).</summary>
    private static string Slugify(string value)
    {
        var map = new Dictionary<char, char> { ['ç'] = 'c', ['ğ'] = 'g', ['ı'] = 'i', ['ö'] = 'o', ['ş'] = 's', ['ü'] = 'u', ['Ç'] = 'C', ['Ğ'] = 'G', ['İ'] = 'I', ['Ö'] = 'O', ['Ş'] = 'S', ['Ü'] = 'U' };
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            var c = map.TryGetValue(ch, out var m) ? m : ch;
            if (char.IsLetterOrDigit(c)) sb.Append(c);
            else if (c is ' ' or '-' or '_') sb.Append('-');
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "kurum" : slug;
    }

    /// <summary>Şube adı yoksa kurum adına düşer — imzasız mesaj gitmesin.</summary>
    private async Task<string> SalonNameAsync(Guid tenantId, Guid? branchId, CancellationToken ct)
    {
        var name = branchId is { } bid
            ? await _db.Branches.IgnoreQueryFilters().AsNoTracking().Where(b => b.Id == bid).Select(b => b.Name).FirstOrDefaultAsync(ct)
            : null;
        if (!string.IsNullOrWhiteSpace(name)) return name!;
        return await _db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Name).FirstOrDefaultAsync(ct) ?? "Salonumuz";
    }

    /// <summary>
    /// Seans yenileme şablonundaki paket adı: müşterinin EN SON kullanılan, kalanı 0-1 olan paketi
    /// (yenileme taramasının seçtiği paketle aynı ölçüt). Bulunamazsa null → şablonda yer tutucu.
    /// </summary>
    private async Task<string?> RenewalPackageNameAsync(Guid tenantId, Guid customerId, CancellationToken ct)
    {
        var rows = await _db.CustomerPackageSessions.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.CustomerId == customerId && s.TotalSessions > 1)
            .Select(s => new { s.ServicePackageId, s.TotalSessions, s.UsedSessions, s.UpdatedAtUtc })
            .ToListAsync(ct);
        var packageId = rows
            .GroupBy(r => r.ServicePackageId)
            .Where(g => g.Sum(x => x.TotalSessions - x.UsedSessions) <= 1)
            .OrderByDescending(g => g.Max(x => x.UpdatedAtUtc))
            .Select(g => (Guid?)g.Key)
            .FirstOrDefault();
        if (packageId is null) return null;
        return await _db.ServicePackages.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.Id == packageId.Value)
            .Select(p => p.Name)
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc cref="SendWaitlistOfferAsync" />
    public async Task<WhatsAppDispatchReport> SendRatingLinkAsync(Guid tenantId, Guid appointmentId, Guid ratingToken, CancellationToken ct = default)
    {
        try
        {
            var appt = await _db.Appointments.IgnoreQueryFilters().AsNoTracking()
                .Include(a => a.Customer)
                .FirstOrDefaultAsync(a => a.TenantId == tenantId && a.Id == appointmentId, ct);
            if (appt?.Customer is null || string.IsNullOrWhiteSpace(appt.Customer.Phone)) return WhatsAppDispatchReport.Skipped;

            var salonName = await _db.Tenants.IgnoreQueryFilters().AsNoTracking()
                .Where(t => t.Id == tenantId).Select(t => t.Name).FirstOrDefaultAsync(ct) ?? "Salonumuz";

            var link = $"{FrontendBaseUrl()}/rate/{ratingToken}";
            var body = RatingLinkTemplate
                .Replace("{ad}", FirstName(appt.Customer.FullName))
                .Replace("{salon}", salonName)
                .Replace("{link}", link);
            var ratingParams = new[]
            {
                TemplateParam(appt.Customer.FullName, "Değerli müşterimiz"),
                TemplateParam(salonName, "Salonumuz"),
                TemplateParam(link, "-"),
            };
            return Report(await DispatchAsync(tenantId, appt.BranchId, appt.Id, appt.CustomerId, waitlistEntryId: null, appt.Customer.Phone!, body, WhatsAppMessageCategory.Utility, templateName: "rating-link", ct,
                attachment: null,
                templateFallback: s => string.IsNullOrWhiteSpace(s?.RatingTemplateName)
                    ? null
                    : new TemplateFallback(s.RatingTemplateName!, s.TemplateLanguageCode, ratingParams)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Değerlendirme linki gönderilemedi: {Appointment}", appointmentId);
            return WhatsAppDispatchReport.Failed(ex.Message);
        }
    }

    /// <inheritdoc cref="SendWaitlistOfferAsync" />
    public async Task<WhatsAppDispatchReport> SendWaitlistActivatedAsync(Guid tenantId, Guid appointmentId, CancellationToken ct = default)
    {
        try
        {
            var appt = await _db.Appointments.IgnoreQueryFilters().AsNoTracking()
                .Include(a => a.Customer).Include(a => a.ServiceDefinition).Include(a => a.Branch)
                .FirstOrDefaultAsync(a => a.TenantId == tenantId && a.Id == appointmentId, ct);
            if (appt?.Customer is null || string.IsNullOrWhiteSpace(appt.Customer.Phone)) return WhatsAppDispatchReport.Skipped;

            var salonName = appt.Branch?.Name;
            if (string.IsNullOrWhiteSpace(salonName))
                salonName = await _db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Name).FirstOrDefaultAsync(ct);
            var body = RenderSlotTemplate(WaitlistActivatedTemplate, appt.Customer.FullName, appt.StartUtc,
                appt.ServiceDefinition?.Name ?? string.Empty, salonName ?? string.Empty);
            var slotParams = SlotTemplateParams(appt.Customer.FullName, appt.StartUtc,
                appt.ServiceDefinition?.Name, salonName);
            return Report(await DispatchAsync(tenantId, appt.BranchId, appt.Id, appt.CustomerId, waitlistEntryId: null, appt.Customer.Phone!, body, WhatsAppMessageCategory.Utility, templateName: "waitlist-activated", ct,
                attachment: null,
                templateFallback: s => string.IsNullOrWhiteSpace(s?.WaitlistActivatedTemplateName)
                    ? null
                    : new TemplateFallback(s.WaitlistActivatedTemplateName!, s.TemplateLanguageCode, slotParams)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Aktifleşti mesajı gönderilemedi: {Appt}", appointmentId);
            return WhatsAppDispatchReport.Failed(ex.Message);
        }
    }

    /// <summary>Bağlantı çözümü: canlı gönderim yapılabilir mi, hangi numara ve token ile?</summary>
    private async Task<SendContext> ResolveSendContextAsync(Guid tenantId, CancellationToken ct)
    {
        var settings = await _db.WhatsAppSettings.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.TenantId == tenantId && !x.IsDeleted, ct);
        if (settings is null || !settings.IsConnected || string.IsNullOrWhiteSpace(settings.PhoneNumberId))
            return SendContext.Offline;

        // Token: önce kuruma özel override, yoksa platform sistem token'ı (tek Business Manager).
        string? token = null;
        if (!string.IsNullOrWhiteSpace(settings.AccessTokenEncrypted))
            token = _encryption.Decrypt(settings.AccessTokenEncrypted);
        else
        {
            var platform = await _db.PlatformIntegrationSettings.AsNoTracking().FirstOrDefaultAsync(ct);
            if (platform is { WhatsAppEnabled: true } && !string.IsNullOrWhiteSpace(platform.WhatsAppAccessTokenEncrypted))
                token = _encryption.Decrypt(platform.WhatsAppAccessTokenEncrypted);
        }
        if (string.IsNullOrWhiteSpace(token)) return SendContext.Offline;
        return new SendContext(true, settings.PhoneNumberId, token!, settings);
    }

    /// <summary>
    /// Ortak gönderim: bağlantı çözümü → faturalama rezervasyonu (kota/kontör) → canlı/sim gönderim → mesaj kaydı.
    /// Engellenirse (kota/kontör/izin) mesaj gönderilmez; sonuç Blocked=true döner (reminder yolu kullanıcıya iletir,
    /// best-effort yollar yok sayar).
    /// </summary>
    /// <summary>
    /// Sonucu bilinmeyen (Queued kalmış) bir denemenin tekrar gönderimi bloklayacağı süre.
    /// Kuyruk kirasından (5 dk) ve makul yeniden deneme aralıklarından belirgin şekilde uzun;
    /// buna rağmen sonsuz değil ki eski bir kayıt gelecekteki meşru gönderimleri kilitlemesin.
    /// </summary>
    private static readonly TimeSpan UnknownOutcomeWindow = TimeSpan.FromMinutes(30);

    private async Task<DispatchResult> DispatchAsync(
        Guid tenantId, Guid? branchId, Guid? appointmentId, Guid? customerId, Guid? waitlistEntryId,
        string phone, string body, WhatsAppMessageCategory category, string? templateName, CancellationToken ct,
        OutboundAttachment? attachment = null, Func<WhatsAppSettings?, TemplateFallback?>? templateFallback = null,
        bool requireTemplateOutsideWindow = false)
    {
        var toPhone = NormalizePhone(phone);
        if (toPhone.Length == 0) return DispatchResult.Skipped;

        // Paket kapısı: WhatsApp özelliği açık değilse hiç gönderme (best-effort yollar sessizce atlar).
        if (!await _features.IsFeatureAllowedAsync(tenantId, FeatureCatalog.NotificationsWhatsApp, ct))
            return new DispatchResult(true, "WhatsApp gönderimi paketinizde yok.", null, false, false, IsStaffViewer ? PhoneMask.Mask(toPhone) : toPhone, body, null, null);

        var ctx = await ResolveSendContextAsync(tenantId, ct);

        // SONUCU BİLİNMEYEN ÖNCEKİ DENEME VARSA KÖRLEMESİNE TEKRAR GÖNDERİLMEZ.
        //
        // Aşağıda mesaj satırı gönderimden ÖNCE `Queued` olarak yazılıp commit ediliyor. Sağlayıcı
        // mesajı kabul ettikten sonra süreç çökerse satır `Queued` kalır: gerçekten gidip gitmediği
        // BİLİNMEZ. Kuyruk işi yeniden denediğinde eskiden aynı mesaj müşteriye ikinci kez
        // gidiyordu; artık durum "bilinmiyor" olarak raporlanır, satır listede görünür kalır ve
        // karar insana bırakılır. (Meta teslim webhook'u gelirse satır kendiliğinden Delivered'a
        // geçer ve pencere kapanır.)
        var inFlightSince = DateTime.UtcNow - UnknownOutcomeWindow;
        var inFlight = await _db.WhatsAppMessages.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(m => m.TenantId == tenantId
                           && m.Direction == WhatsAppMessageDirection.Outbound
                           && m.Status == WhatsAppMessageStatus.Queued
                           && m.TemplateName == templateName
                           && m.AppointmentId == appointmentId
                           && m.CustomerId == customerId
                           && m.WaitlistEntryId == waitlistEntryId
                           && m.CreatedAtUtc >= inFlightSince, ct);
        if (inFlight)
        {
            _logger.LogWarning(
                "[WhatsApp] Önceki denemenin sonucu bilinmiyor; tekrar gönderilmedi ({Tenant}/{Template}).",
                tenantId, templateName);
            return new DispatchResult(true,
                "Önceki gönderim denemesinin sonucu bilinmiyor; mükerrer mesaj göndermemek için tekrar denenmedi.",
                null, false, false, IsStaffViewer ? PhoneMask.Mask(toPhone) : toPhone, body, null, null);
        }

        /*
         * 24 SAAT PENCERESİ KONTROLÜ — REZERVASYONDAN ÖNCE.
         *
         * Meta, müşteri son 24 saatte yazmadıysa serbest metni (ve ekini) İLETMEZ; yalnız
         * onaylı şablon kabul eder. Şablon tanımlı değilken denemek, kontörü rezerve edip
         * sağlayıcıdan anlaşılmaz bir hata almak demekti. Zorunlu-şablon isteyen akışlarda
         * (hediye kartı) durum ÖNCEDEN anlaşılır bir sebeple engellenir.
         */
        if (requireTemplateOutsideWindow && ctx.Live)
        {
            var sessionOpen = await IsSessionOpenAsync(tenantId, toPhone, ct);
            if (!sessionOpen && templateFallback?.Invoke(ctx.Settings) is null)
            {
                return new DispatchResult(true,
                    "Müşteri son 24 saatte yazmadığı için WhatsApp yalnızca onaylı şablonla gönderime izin veriyor; " +
                    "bu gönderim için tanımlı şablon yok. Müşteri size yazdıktan sonra tekrar deneyin.",
                    null, false, false, IsStaffViewer ? PhoneMask.Mask(toPhone) : toPhone, body, null, null);
            }
        }

        // ---- KONTÖR REZERVASYONU + "GÖNDERİLİYOR" İZİ: TEK ATOMİK ADIM ----
        //
        // DEĞİŞMEZ: cüzdanda rezerve görünen tutar, karşılığı olan mesaj satırlarının toplamına
        // eşit olmalıdır. Rezervasyon ayrı, mesaj satırı ayrı commit edilseydi, aradaki bir hata
        // KARŞILIĞI OLMAYAN bir rezervasyon bırakırdı: 48 saatlik süpürge yalnız MESAJ satırlarını
        // taradığı için böyle bir tutar hiç iade edilmez, kurumun bakiyesinde sonsuza dek kilitli
        // kalırdı. İkisi aynı transaction'da kalıcı olur.
        //
        // Transaction dış çağrıdan (Meta) ÖNCE kapanır: satır kilidini bir ağ çağrısı boyunca
        // tutmak, tüm kurumun gönderimlerini yavaş bir sağlayıcının arkasında sıraya sokardı.
        var writeTx = _db.Database.IsRelational() && _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct)
            : null;

        BillingDecision decision;
        WhatsAppMessage msg;
        try
        {
            decision = await _billing.ReserveAsync(tenantId, category, ctx.Live, ct);
            if (!decision.Allowed)
            {
                _logger.LogInformation("[WhatsApp] Gönderim engellendi ({Tenant}/{Category}): {Reason}", tenantId, category, decision.BlockReason);
                return new DispatchResult(true, decision.BlockReason, null, false, false, IsStaffViewer ? PhoneMask.Mask(toPhone) : toPhone, body, null, null);
            }

            // DIŞ ETKİDEN ÖNCE İZ: satır `Queued` yazılır — sağlayıcı mesajı kabul ettikten sonra
            // süreç çökerse geriye "denendi, sonucu bilinmiyor" izi kalsın.
            msg = new WhatsAppMessage(
                tenantId, branchId, appointmentId, customerId, WhatsAppMessageDirection.Outbound,
                toPhone, body, WhatsAppMessageStatus.Queued, templateName: templateName,
                waitlistEntryId: waitlistEntryId,
                category: decision.Category, billingSource: decision.Source, chargedCredits: decision.Credits);
            _db.WhatsAppMessages.Add(msg);
            await _db.SaveChangesAsync(ct);
            if (writeTx is not null) await writeTx.CommitAsync(ct);
        }
        finally
        {
            // Commit edilmediyse rezervasyon da geri alınır (dispose → rollback).
            if (writeTx is not null) await writeTx.DisposeAsync();
        }

        WhatsAppSendOutcome outcome;
        bool simulated;
        if (ctx.Live)
        {
            // Meta kuralı: müşteri son 24 saatte yazmadıysa serbest metin İLETİLMEZ; yalnızca
            // önceden onaylanmış şablonla gönderilebilir. Pencere kapalıysa (ve şablon
            // tanımlıysa) şablon yoluna geçilir.
            var template = await IsSessionOpenAsync(tenantId, toPhone, ct)
                ? null
                : templateFallback?.Invoke(ctx.Settings);

            outcome = await SendViaMetaAsync(ctx.PhoneNumberId!, ctx.Token, toPhone, body, ct, attachment, template);
            simulated = false;
        }
        else
        {
            var extra = attachment is null ? string.Empty : $" [ek: {attachment.FileName}, {attachment.Content.Length} bayt]";
            _logger.LogInformation("[WhatsApp SIM] {Tenant} -> {Phone}: {Body}{Extra}", tenantId, toPhone, body, extra);
            outcome = new WhatsAppSendOutcome(true, $"sim-{Guid.NewGuid():N}", null);
            simulated = true;
        }

        // ---- SONUCUN YAZILMASI + OLASI İADE: TEK ATOMİK ADIM ----
        //
        // İade cüzdanın rezerve tutarını düşürür; mesajın "başarısız" damgası ile aynı kayıtta
        // kalmalıdır. Ayrı yazılsalardı biri olup diğeri olmayabilir ve rezerve tutar ile mesaj
        // satırları arasındaki denklik bozulurdu. Transaction ayrıca cüzdan satır kilidinin
        // (bkz. WhatsAppBillingService.GetOrCreateWalletAsync) gerçekten tutulmasını sağlar —
        // kilit yalnız bir transaction içinde yaşar.
        var resultTx = _db.Database.IsRelational() && _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct)
            : null;
        try
        {
            // Sonuç KESİNLEŞTİ: `Queued` satırı gerçek duruma çekilir.
            if (outcome.Success) msg.MarkSent(outcome.ProviderMessageId, simulated);
            else msg.MarkFailed(outcome.Error);

            // Canlı gönderim ANINDA başarısızsa (Meta hata döndü) kontör rezervasyonunu geri al.
            if (!outcome.Success)
                await _billing.RefundInlineAsync(tenantId, msg, ct);

            await _db.SaveChangesAsync(ct);
            if (resultTx is not null) await resultTx.CommitAsync(ct);
        }
        finally
        {
            if (resultTx is not null) await resultTx.DisposeAsync();
        }

        var outPhone = IsStaffViewer ? PhoneMask.Mask(toPhone) : toPhone;
        return new DispatchResult(false, null, msg, outcome.Success, simulated, outPhone, body, outcome.ProviderMessageId, outcome.Error);
    }

    // ==================== WEBHOOK ====================

    public async Task<string?> VerifyWebhookAsync(string? mode, string? verifyToken, string? challenge, CancellationToken ct = default)
    {
        if (!string.Equals(mode, "subscribe", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(verifyToken))
            return null;

        // 1) Platform geneli verify token (DB) — tek Business Manager modeli.
        var platformToken = await _db.PlatformIntegrationSettings.AsNoTracking().Select(p => p.WhatsAppVerifyToken).FirstOrDefaultAsync(ct);
        if (!string.IsNullOrEmpty(platformToken) && verifyToken == platformToken) return challenge;

        // 2) Config fallback.
        var appToken = _config["WhatsApp:VerifyToken"];
        if (!string.IsNullOrEmpty(appToken) && verifyToken == appToken) return challenge;

        // 3) Eski kuruma özel verify token (geriye uyumluluk).
        var matches = await _db.WhatsAppSettings.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(s => !s.IsDeleted && s.VerifyToken == verifyToken, ct);
        return matches ? challenge : null;
    }

    public async Task HandleInboundAsync(string payloadJson, string? signatureHeader, CancellationToken ct = default)
    {
        if (!await VerifyInboundSignatureAsync(payloadJson, signatureHeader, ct))
        {
            _logger.LogWarning("WhatsApp webhook imza doğrulaması başarısız — istek işlenmeden yok sayıldı.");
            return;
        }

        // ÖNCE İLET (olaylar önce BeautyAsist'e): Chatwoot HER olayı ister — hiçbir kuruma bağlı olmayan numaralar,
        // metin dışı mesajlar ve temsilcilerin Chatwoot'tan gönderdiği mesajların teslim durumları dahil. Bu yüzden
        // ayrıştırmadan ve kurum eşlemesinden ÖNCE, izlenen hiçbir değişiklik yokken çalışır (kuyruk yazımı ortak
        // bağlamı kaydeder). Yalnız imzası DOĞRULANMIŞ olay iletilir. Kuyruğa da yazılamazsa istisna yukarı
        // çıkar → Meta 200 almaz ve olayı yeniden gönderir (BeautyAsist tarafı wamid ile tekilleşir).
        if (_relay is not null) await _relay.RelayAsync(payloadJson, signatureHeader!, ct);

        JsonDocument doc;
        try { doc = JsonDocument.Parse(payloadJson); }
        catch (JsonException) { return; }
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("entry", out var entries)) return;
            foreach (var entry in entries.EnumerateArray())
            {
                if (!entry.TryGetProperty("changes", out var changes)) continue;
                foreach (var change in changes.EnumerateArray())
                {
                    if (!change.TryGetProperty("value", out var value)) continue;

                    // 1) Teslim/okundu/başarısız durum bildirimleri → kontör kesinleşme/iade.
                    if (value.TryGetProperty("statuses", out var statuses))
                    {
                        foreach (var st in statuses.EnumerateArray())
                        {
                            var wamid = st.TryGetProperty("id", out var sid) ? sid.GetString() : null;
                            var statusStr = st.TryGetProperty("status", out var ss) ? ss.GetString() : null;
                            if (string.IsNullOrWhiteSpace(wamid) || string.IsNullOrWhiteSpace(statusStr)) continue;
                            // Meta'nın ret sebebi (failed durumunda): errors[0].code / title.
                            int? errorCode = null;
                            string? errorTitle = null;
                            if (st.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var e in errs.EnumerateArray())
                                {
                                    if (e.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var c)) errorCode = c;
                                    if (e.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String) errorTitle = title.GetString();
                                    break;
                                }
                            }
                            await ProcessStatusAsync(wamid!, statusStr!, ct, errorCode, errorTitle);
                        }
                    }

                    // 2) Gelen mesajlar → niyet motoru (onay/iptal/erteleme).
                    var phoneNumberId = value.TryGetProperty("metadata", out var meta) && meta.TryGetProperty("phone_number_id", out var pnid) ? pnid.GetString() : null;
                    if (string.IsNullOrWhiteSpace(phoneNumberId)) continue;
                    if (!value.TryGetProperty("messages", out var messages)) continue;

                    var settings = await _db.WhatsAppSettings.IgnoreQueryFilters()
                        .FirstOrDefaultAsync(s => !s.IsDeleted && s.PhoneNumberId == phoneNumberId, ct);
                    if (settings is null) continue;
                    var tenantId = settings.TenantId;

                    foreach (var msg in messages.EnumerateArray())
                    {
                        // Metin, şablon düğmesi ya da etkileşimli düğme/liste seçimi. Görsel, ses, konum gibi
                        // mesajlar yanıt olarak okunmaz.
                        var content = WhatsAppInboundContent.Read(msg);
                        var from = msg.TryGetProperty("from", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                        if (string.IsNullOrWhiteSpace(from) || content is null) continue;

                        // Meta'nın mesaj kimliği (wamid) — mükerrer teslimi eleyen tek yetkili anahtar.
                        var wamid = msg.TryGetProperty("id", out var mid) ? mid.GetString() : null;

                        // Paylaşımlı numara (ör. aynı zamanda destek hattı): yalnız BeautyAsist mesajlarına verilen
                        // yanıtlar kurum kaydına girer; diğer konuşmalar Chatwoot'ta kalır.
                        await ProcessInboundMessageAsync(tenantId, phoneNumberId!, wamid, from, content.Text, ct,
                            repliesOnly: settings.RecordRepliesOnly, replyToProviderId: content.ReplyToProviderId);
                    }
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<bool> HandleChatwootInboundAsync(string payloadJson, string? pathToken, string? signatureHeader, string? timestampHeader, CancellationToken ct = default)
    {
        // FAIL-CLOSED: anahtar yoksa hiçbir istek işlenmez (yanıt randevu iptal edebilir, KVKK onaylayabilir).
        var secretEnc = await _db.PlatformIntegrationSettings.AsNoTracking().Select(p => p.ChatwootWebhookSecretEncrypted).FirstOrDefaultAsync(ct);
        var secret = string.IsNullOrWhiteSpace(secretEnc) ? null : _encryption.Decrypt(secretEnc);
        if (string.IsNullOrWhiteSpace(secret))
        {
            _logger.LogWarning("[Chatwoot] Köprü anahtarı tanımlı değil — istek reddedildi (Platform › Sistem Ayarları › WhatsApp).");
            return false;
        }

        if (!ChatwootWebhook.IsAuthorized(secret, payloadJson, pathToken, signatureHeader, timestampHeader, DateTimeOffset.UtcNow))
        {
            _logger.LogWarning("[Chatwoot] Webhook kimliği doğrulanamadı — istek işlenmeden reddedildi.");
            return false;
        }

        // Kimliği doğrulanmış her olay 200 alır: Chatwoot hesap webhook'unu YENİDEN DENEMEZ, hata kodu bir şey
        // kazandırmaz. Bunun yerine yok sayma NEDENİ günlüğe yazılır (metin ve telefon ASLA) — canlıda "hiç
        // gelmedi" ile "geldi ama reddedildi" ayrılabilsin.
        ChatwootParseResult parsed;
        try { parsed = ChatwootWebhook.Read(payloadJson); }
        catch (JsonException)
        {
            _logger.LogWarning("[Chatwoot] Biçimsiz gövde ({Length} karakter) — olay yok sayıldı.", payloadJson.Length);
            return true;
        }
        if (parsed.Inbound is not { } inbound)
        {
            if (parsed.Routine) _logger.LogDebug("[Chatwoot] Olay yok sayıldı: {Reason}.", parsed.IgnoredReason);
            else _logger.LogInformation("[Chatwoot] Olay yok sayıldı: {Reason}.", parsed.IgnoredReason);
            return true;
        }

        var settings = await _db.WhatsAppSettings.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(s => !s.IsDeleted && s.ChatwootInboxId == inbound.InboxId, ct);
        if (settings is null || string.IsNullOrWhiteSpace(settings.PhoneNumberId))
        {
            _logger.LogInformation("[Chatwoot] Gelen kutusu {Inbox} hiçbir kuruma bağlı değil — olay yok sayıldı.", inbound.InboxId);
            return true;
        }

        // Meta'dan gelmiş gibi AYNI yol: kayıt (tekilleştirme + 24 saat penceresi) → niyet → yan etkiler.
        // YALNIZ YANITLAR: Chatwoot gelen kutusu aynı zamanda canlı destek hattıdır. BeautyAsist'in yakın zamanda
        // mesaj göndermediği numaranın yazdıkları Chatwoot'ta kalır, kurumun mesaj kaydına YAZILMAZ.
        var outcome = await ProcessInboundMessageAsync(
            settings.TenantId, settings.PhoneNumberId!, inbound.MessageId, inbound.FromPhone, inbound.Text, ct, repliesOnly: true,
            replyToProviderId: inbound.ReplyToProviderId);
        switch (outcome)
        {
            case InboundOutcome.Recorded:
                _logger.LogInformation("[Chatwoot] Gelen kutusu {Inbox} → kurum {Tenant}: müşteri yanıtı işlendi (anahtar türü {Kind}).",
                    inbound.InboxId, settings.TenantId, inbound.MessageId.StartsWith("cw:", StringComparison.Ordinal) ? "chatwoot" : "wamid");
                break;
            case InboundOutcome.NotAReply:
                _logger.LogInformation("[Chatwoot] Gelen kutusu {Inbox} → kurum {Tenant}: numaraya son {Days} günde BeautyAsist mesajı yok — konuşma Chatwoot'ta kaldı.",
                    inbound.InboxId, settings.TenantId, (int)ReplyMatchWindow.TotalDays);
                break;
        }
        return true;
    }

    /// <summary>Meta teslim durumu (delivered/read/failed) → mesajı işaretle + kontörü kesinleştir/iade et.</summary>
    private async Task ProcessStatusAsync(string wamid, string status, CancellationToken ct, int? errorCode = null, string? errorTitle = null)
    {
        var msg = await _db.WhatsAppMessages.IgnoreQueryFilters()
            .FirstOrDefaultAsync(m => m.ProviderMessageId == wamid && m.Direction == WhatsAppMessageDirection.Outbound, ct);
        if (msg is null) return;

        switch (status.ToLowerInvariant())
        {
            case "delivered":
            case "read":
            {
                var firstDelivery = msg.MarkDelivered();
                if (status.Equals("read", StringComparison.OrdinalIgnoreCase)) msg.MarkRead();
                await _db.SaveChangesAsync(ct);
                if (firstDelivery) await _billing.CaptureAsync(msg, ct); // kontörü kesinleştir (teslim edildi)
                break;
            }
            case "failed":
            {
                var reason = DeliveryFailureReason(errorCode, errorTitle);
                if (msg.MarkFailed(reason))
                {
                    // BİLDİRİM GEÇMİŞİ DE DÜZELİR. Meta mesajı önce kabul edip (wamid döner) sonra
                    // düşürdüğünde bildirim satırı "Gönderildi" kalıyordu; kurum gitmeyen mesajı
                    // gitti sanıyordu (24 Kas 2026 canlıda görüldü).
                    await MarkNotificationLogFailedAsync(msg, reason, ct);
                    await _db.SaveChangesAsync(ct);
                    await _billing.RefundAsync(msg, ct); // rezervasyonu iade et
                }
                break;
            }
        }
    }

    /// <summary>Meta'nın teslim hatası kodunu kurumun anlayacağı Türkçe sebebe çevirir.</summary>
    internal static string DeliveryFailureReason(int? code, string? title) => code switch
    {
        131047 => "Meta teslim etmedi: müşteri son 24 saatte yazmadığı için yalnız onaylı şablonla mesaj gönderilebilir.",
        131026 => "Meta teslim etmedi: numara WhatsApp kullanmıyor ya da mesajı alamıyor.",
        131049 => "Meta teslim etmedi: bu müşteriye kısa sürede çok pazarlama mesajı gitti (Meta sınırı).",
        131050 => "Meta teslim etmedi: müşteri pazarlama mesajlarını almayı kapatmış.",
        132001 => "Meta teslim etmedi: WhatsApp şablonu henüz onaylanmamış ya da bulunamadı.",
        131042 => "Meta teslim etmedi: WhatsApp hesabında ödeme yöntemi sorunu var.",
        null => "Meta: teslim edilemedi",
        _ => string.IsNullOrWhiteSpace(title) ? $"Meta teslim etmedi (kod {code})." : $"Meta teslim etmedi (kod {code}): {title}",
    };

    /// <summary>
    /// Toplu/otomatik bildirimden doğan WhatsApp mesajı sonradan düştüyse, karşılık gelen bildirim
    /// satırını "Başarısız" yapar. İki kayıt arasında yabancı anahtar yok: aynı kurum + müşteri +
    /// WhatsApp kanalı ve mesajın oluşturulmasından hemen sonra "Gönderildi" işaretlenmiş EN YAKIN
    /// satır eşleştirilir (bildirim satırı sağlayıcı yanıtının hemen ardından işaretlenir).
    /// </summary>
    private async Task MarkNotificationLogFailedAsync(WhatsAppMessage msg, string reason, CancellationToken ct)
    {
        if (msg.TemplateName != "notification" || msg.CustomerId is null) return;
        var from = msg.CreatedAtUtc;
        var until = msg.CreatedAtUtc.AddMinutes(2);
        var log = await _db.NotificationLogs.IgnoreQueryFilters()
            .Where(l => l.TenantId == msg.TenantId && l.CustomerId == msg.CustomerId
                     && l.Channel == NotificationChannel.WhatsApp
                     && l.Status == NotificationLogStatus.Sent
                     && l.SentAtUtc >= from && l.SentAtUtc <= until)
            .OrderBy(l => l.SentAtUtc)
            .FirstOrDefaultAsync(ct);
        log?.MarkFailed(reason);
    }

    /// <summary>
    /// Meta webhook imzasını doğrular. Anahtar kaynağı: önce platform App Secret (DB, şifreli), yoksa
    /// <c>WhatsApp:AppSecret</c> config.
    /// <para>
    /// FAIL-CLOSED — her ortamda. Eskiden App Secret yoksa <c>Development</c>'ta imzasız gövde KABUL
    /// ediliyordu; webhook mesaj durumu değiştirebiliyor, kontör kesinleştirip iade edebiliyor, KVKK
    /// onayı işleyebiliyor ve randevu iptal edebiliyor. Yanlışlıkla Development olarak çalışan ya da
    /// dışarı açılmış bir staging kopyası imzasız payload'larla veri bütünlüğünü bozabilirdi.
    /// </para>
    /// </summary>
    private async Task<bool> VerifyInboundSignatureAsync(string rawBody, string? signatureHeader, CancellationToken ct)
    {
        string? appSecret = null;
        var platformSecretEnc = await _db.PlatformIntegrationSettings.AsNoTracking().Select(p => p.WhatsAppAppSecretEncrypted).FirstOrDefaultAsync(ct);
        if (!string.IsNullOrWhiteSpace(platformSecretEnc))
            appSecret = _encryption.Decrypt(platformSecretEnc);
        appSecret ??= _config["WhatsApp:AppSecret"];

        if (string.IsNullOrWhiteSpace(appSecret))
        {
            _logger.LogError("WhatsApp App Secret tanımlı değil — webhook imzası doğrulanamıyor, istek reddedildi. " +
                             "Platform ayarlarından App Secret girin ya da WhatsApp__AppSecret ortam değişkenini tanımlayın.");
            return false;
        }

        const string prefix = "sha256=";
        if (string.IsNullOrWhiteSpace(signatureHeader) ||
            !signatureHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        byte[] provided;
        try { provided = Convert.FromHexString(signatureHeader[prefix.Length..].Trim()); }
        catch (FormatException) { return false; }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), Encoding.UTF8.GetBytes(rawBody));
        return CryptographicOperations.FixedTimeEquals(provided, expected);
    }

    /// <summary>Gelen mesajın işlenme sonucu (köprü günlüğü için; Meta yolu kullanmaz).</summary>
    private enum InboundOutcome { Recorded, Duplicate, NotAReply }

    /// <summary>Bir yanıtın, kuruma giden hangi mesaja verildiğini aradığımız geriye dönük pencere.</summary>
    private static readonly TimeSpan ReplyMatchWindow = TimeSpan.FromDays(3);

    /// <summary>
    /// Bu numaraya <see cref="ReplyMatchWindow"/> içinde giden EN YENİ mesaj: yanıtın neye (hatırlatma, KVKK,
    /// bekleme teklifi) verildiği. Yoksa null.
    /// <para>
    /// SOMUT HATA (20 Kas 2026): eskiden yalnız kurumun son 25 giden mesajına bakılıyordu. Toplu hatırlatma
    /// gönderen bir salonda müşterinin EVET'i bu 25'in dışında kalınca eşleşmiyor, randevu onaylanmıyordu.
    /// Artık penceredeki TÜM giden mesajların yalnız kimliği ve telefonu okunur (telefon bellekte karşılaştırılır,
    /// biçim farkları için <see cref="PhonesMatch"/>); eşleşen TEK satır sonra yüklenir.
    /// </para>
    /// </summary>
    /// <param name="replyToProviderId">
    /// Müşterinin yanıtladığı mesajın Meta kimliği (<c>context.id</c>; düğmeye basıldıysa ya da mesaj kaydırılıp
    /// yanıtlandıysa gelir). VARSA YALNIZ O MESAJ (<see cref="FindRepliedMessageAsync"/>); bulunamazsa null.
    /// "Son giden mesaj" yedeğine DÜŞÜLMEZ. Neden: aynı numarayı paylaşan başka bir Asist'in (DoctorAsist) ya da
    /// Chatwoot temsilcisinin mesajına verilen "Gelemeyeceğim" düğmesi, bu kurumun aynı telefona attığı son hatırlatmaya
    /// kayıp randevuyu iptal ederdi. Paylaşımlı numarada sonuç "yanıt değil" olur (satır yazılmaz, bildirim gitmez).
    /// </param>
    private async Task<WhatsAppMessage?> FindReplyTargetAsync(Guid tenantId, string fromPhone, string? replyToProviderId, CancellationToken ct)
    {
        var since = DateTime.UtcNow - ReplyMatchWindow;
        if (WhatsAppInboundContent.ReplyTo(replyToProviderId) is { } providerId)
            return await FindRepliedMessageAsync(tenantId, fromPhone, providerId, since, ct);

        var candidates = await _db.WhatsAppMessages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.Direction == WhatsAppMessageDirection.Outbound && m.CreatedAtUtc >= since)
            .OrderByDescending(m => m.CreatedAtUtc)
            .Select(m => new { m.Id, m.Phone, m.TemplateName })
            .ToListAsync(ct);
        var mine = candidates.Where(c => PhonesMatch(c.Phone, fromPhone)).ToList();
        if (mine.Count == 0) return null;

        // Yanıt BEKLEMEYEN sistem mesajı (KVKK teşekkürü, bağlantı testi) yanıtı "yutmaz": müşteri onlardan sonra
        // yazdıysa yanıtı ondan ÖNCEKİ mesaja vermiştir (ör. hatırlatma → KVKK teşekkürü → müşteri "EVET").
        // Kampanya/doğum günü gibi genel mesajlar ise saydam DEĞİLDİR: onlara verilen "HAYIR" eski bir hatırlatmaya
        // kayıp randevuyu iptal etmemeli.
        var hit = mine.FirstOrDefault(c => c.TemplateName is null || !NonReplyTemplates.Contains(c.TemplateName)) ?? mine[0];
        return await _db.WhatsAppMessages.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(m => m.Id == hit.Id, ct);
    }

    /// <summary>
    /// Müşterinin yanıtladığı mesaj: bu kurumun, bu telefona, pencere içinde attığı ve Meta kimliği
    /// <paramref name="providerId"/> olan mesaj. Birebir eşleşme yoksa aynı mesajın öteki kimlik biçimi aranır
    /// (<see cref="WhatsAppInboundContent.MessageToken"/>). Bulunamazsa null.
    /// </summary>
    private async Task<WhatsAppMessage?> FindRepliedMessageAsync(Guid tenantId, string fromPhone, string providerId, DateTime since, CancellationToken ct)
    {
        var sent = _db.WhatsAppMessages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.Direction == WhatsAppMessageDirection.Outbound && m.CreatedAtUtc >= since);

        var exact = await sent.FirstOrDefaultAsync(m => m.ProviderMessageId == providerId, ct);
        if (exact is not null) return PhonesMatch(exact.Phone, fromPhone) ? exact : null;

        var token = WhatsAppInboundContent.MessageToken(providerId);
        if (token is not null)
        {
            var candidates = await sent.Where(m => m.ProviderMessageId != null)
                .Select(m => new { m.Id, m.Phone, m.ProviderMessageId })
                .ToListAsync(ct);
            var sameMessage = candidates.FirstOrDefault(c =>
                WhatsAppInboundContent.MessageToken(c.ProviderMessageId) == token && PhonesMatch(c.Phone, fromPhone));
            if (sameMessage is not null) return await sent.FirstOrDefaultAsync(m => m.Id == sameMessage.Id, ct);
        }

        // Kimliğin kendisi YAZILMAZ: içinde müşterinin telefonu var.
        _logger.LogInformation(
            "[WhatsApp] Yanıtlanan mesaj bu kurumun son mesajları arasında yok, yanıt işlenmedi ({TenantId}; kimlik çözüldü: {Decoded}).",
            tenantId, token is not null);
        return null;
    }

    /// <summary>Bu mesaj müşteriden yanıt BEKLİYOR mu: iki yönlü hatırlatma, KVKK isteği ya da bekleme teklifi.</summary>
    private static bool IsAwaitingReply(WhatsAppMessage message) =>
        (message.TemplateName == ReminderTemplateName && message.AppointmentId is not null)
        || (message.TemplateName == KvkkTemplateName && message.CustomerId is not null)
        || message.WaitlistEntryId is not null;

    /// <summary>
    /// Niyeti çıkarılamayan yanıtı yöneticiye bildirir (randevu/kayıt DEĞİŞTİRİLMEZ). Bildirim mesajın ilk 80
    /// karakterini taşır — yönetici WhatsApp kaydına zaten erişebilir; tekilleştirme gelen mesaj başınadır.
    /// </summary>
    private async Task NotifyUnclearReplyAsync(Guid tenantId, WhatsAppMessage match, Guid inboundId, string text, CancellationToken ct)
    {
        var name = match.CustomerId is { } cid
            ? await _db.Customers.IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.TenantId == tenantId && c.Id == cid).Select(c => c.FullName).FirstOrDefaultAsync(ct)
            : null;
        var snippet = text.Trim();
        if (snippet.Length > 80) snippet = snippet[..80] + "…";
        var (subject, route, id) = match.TemplateName == ReminderTemplateName && match.AppointmentId is { } appointmentId
            ? ("randevu hatırlatmasına", "/appointments", appointmentId.ToString())
            : match.WaitlistEntryId is not null
                ? ("bekleme listesi teklifine", "/customers", match.CustomerId?.ToString())
                : ("KVKK isteğine", "/customers", match.CustomerId?.ToString());

        await _notifications.NotifyRolesAsync(
            tenantId, match.BranchId,
            new[] { UserRole.InstitutionOwner, UserRole.BranchManager },
            AppNotificationType.WhatsAppReply, AppNotificationSeverity.Info,
            "Müşteri yanıtı kontrol bekliyor",
            $"{(string.IsNullOrWhiteSpace(name) ? "Müşteri" : name)} {subject} yanıt verdi: \"{snippet}\" — otomatik anlaşılamadı, lütfen kontrol edin.",
            data: new { route, id },
            dedupeKey: $"wa-unclear:{inboundId}",
            ct: ct);
    }

    /// <summary>
    /// Erteleme yanıtındaki önerilen zamanı UTC olarak çözer (Türkiye UTC+3). Eksik parça randevudan tamamlanır;
    /// geçmişte kalan öneri (ör. yanlış okunmuş tarih) yok sayılır.
    /// </summary>
    internal static DateTime? ResolveProposalUtc(string text, DateTime appointmentStartUtc)
    {
        var nowLocal = DateTime.UtcNow.AddHours(3);
        var apptLocal = appointmentStartUtc.AddHours(3);
        var proposal = WhatsAppTimeProposalParser.Parse(text, nowLocal);
        if (proposal.IsEmpty) return null;
        var date = proposal.Date ?? DateOnly.FromDateTime(apptLocal);
        var time = proposal.Time ?? TimeOnly.FromDateTime(apptLocal);
        var local = date.ToDateTime(time);
        if (local <= nowLocal) return null;
        return DateTime.SpecifyKind(local.AddHours(-3), DateTimeKind.Utc);
    }

    /// <summary>Yanıt beklemeyen sistem mesajları (bkz. <see cref="FindReplyTargetAsync"/>).</summary>
    private static readonly HashSet<string> NonReplyTemplates = new(StringComparer.Ordinal) { "kvkk-thanks", "connection-test" };

    /// <summary>
    /// İki yönlü randevu hatırlatması. Randevu onay/iptal/erteleme YALNIZ buna verilen yanıtla işlenir: randevu
    /// kimliği taşıyan değerlendirme linkine ya da bekleme onayına yazılan "hayır", tamamlanmış randevuya
    /// "müşteri iptal etti" bildirimi doğurmamalı.
    /// </summary>
    private const string ReminderTemplateName = "reminder";

    /// <param name="repliesOnly">
    /// true = yalnız BeautyAsist'in yakın zamanda mesaj gönderdiği numaranın YANITI kaydedilir (Chatwoot köprüsü:
    /// gelen kutusu canlı destek hattı da olabilir; başka kişilerin konuşması kurumun mesaj kaydına KARIŞMAZ).
    /// false = her gelen mesaj kaydedilir (kurumun kendi numarası; 24 saat penceresi bu kayda dayanır).
    /// </param>
    private async Task<InboundOutcome> ProcessInboundMessageAsync(Guid tenantId, string providerChannelId, string? providerMessageId, string fromPhone, string text, CancellationToken ct, bool repliesOnly = false, string? replyToProviderId = null)
    {
        var match = await FindReplyTargetAsync(tenantId, fromPhone, replyToProviderId, ct);
        if (match is null && repliesOnly) return InboundOutcome.NotAReply;

        var intent = WhatsAppReplyInterpreter.Interpret(text);
        var inbound = new WhatsAppMessage(
            tenantId, match?.BranchId, match?.AppointmentId, match?.CustomerId, WhatsAppMessageDirection.Inbound,
            NormalizePhone(fromPhone), text, WhatsAppMessageStatus.Received,
            providerMessageId: providerMessageId, intent: intent, waitlistEntryId: match?.WaitlistEntryId,
            category: WhatsAppMessageCategory.Service, billingSource: WhatsAppBillingSource.None,
            // Kanal kimliği YALNIZ wamid varsa yazılır: ikisi birlikte benzersizlik anahtarıdır.
            // wamid'siz bir yük (eski/biçimsiz webhook) tekilleştirilemez; satırı yazıp devam ederiz.
            providerChannelId: string.IsNullOrWhiteSpace(providerMessageId) ? null : providerChannelId);

        /*
         * ATOMİK CLAIM — HER TÜRLÜ DOMAIN YAN ETKİSİNDEN ÖNCE.
         *
         * Bu INSERT aynı zamanda "bu webhook'u ben işliyorum" ilanıdır. Benzersiz indeks
         * (ProviderChannelId, ProviderMessageId) ikinci teslimi reddeder; reddedilen taraf
         * HİÇBİR yan etki üretmeden çıkar ve Meta'ya başarı döner (aksi hâlde Meta tekrar
         * dener ve döngü büyür).
         *
         * SIRA ÖNEMLİ: satır önce kalıcı olur, sonra randevu iptali / KVKK onayı / bekleme
         * teklifi çalışır. Ters sırada, yan etki uygulanıp satır yazılamadığında aynı yanıt
         * bir sonraki teslimde İKİNCİ kez işlenirdi.
         */
        _db.WhatsAppMessages.Add(inbound);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (UniqueViolation.Is(ex))
        {
            _db.Entry(inbound).State = EntityState.Detached;
            _logger.LogInformation(
                "[WhatsApp] Webhook zaten işlenmiş, tekrar teslim yok sayıldı ({Channel}/{Wamid}).",
                providerChannelId, providerMessageId);
            return InboundOutcome.Duplicate;
        }

        if (match is null) return InboundOutcome.Recorded;

        // ANLAŞILAMAYAN YANIT KAYBOLMAZ: hatırlatmaya / KVKK isteğine / bekleme teklifine verilen yanıttan niyet
        // çıkarılamadıysa ("geç kalacağım", "yarın olur mu?", hem evet hem hayır) tahmin edilip randevu
        // değiştirilmez; yöneticiye "kontrol bekliyor" bildirimi gider. Genel mesajlara (kampanya, doğum günü)
        // verilen yanıtlar bildirim üretmez — gürültü olurdu.
        if (intent == WhatsAppReplyIntent.Unknown)
        {
            if (IsAwaitingReply(match)) await NotifyUnclearReplyAsync(tenantId, match, inbound.Id, text, ct);
            return InboundOutcome.Recorded;
        }

        // 0) KVKK açık rıza isteğine yanıt: son giden mesaj KVKK şablonuysa ve müşteri onayladıysa
        //    kayıt otomatik onaylanır (yönetici elle işaretlemek zorunda kalmaz).
        if (match.TemplateName == KvkkTemplateName && match.CustomerId is { } kvkkCustomerId)
        {
            if (intent is WhatsAppReplyIntent.Cancel or WhatsAppReplyIntent.Reschedule)
            {
                // Rızayı VERMEDİ: kayıt değişmez (rıza zaten yok), ama yönetici bilmeli — pazarlama/KVKK
                // gerektiren işlemler bu müşteride yapılmamalı.
                var declinedName = await _db.Customers.IgnoreQueryFilters().AsNoTracking()
                    .Where(c => c.TenantId == tenantId && c.Id == kvkkCustomerId).Select(c => c.FullName).FirstOrDefaultAsync(ct);
                await _notifications.NotifyRolesAsync(
                    tenantId, match.BranchId,
                    new[] { UserRole.InstitutionOwner, UserRole.BranchManager },
                    AppNotificationType.WhatsAppReply, AppNotificationSeverity.Warning,
                    "KVKK açık rızası verilmedi",
                    $"{(string.IsNullOrWhiteSpace(declinedName) ? "Müşteri" : declinedName)} WhatsApp'ta KVKK isteğini onaylamadı.",
                    data: new { route = "/customers", id = kvkkCustomerId.ToString() },
                    dedupeKey: $"kvkk-declined:{inbound.Id}",
                    ct: ct);
            }
            if (intent == WhatsAppReplyIntent.Confirm)
            {
                var customer = await _db.Customers.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Id == kvkkCustomerId && !c.IsDeleted, ct);
                if (customer is not null && !customer.KvkkConsent)
                {
                    customer.UpdateProfile(customer.BirthDate, customer.Gender, kvkkConsent: true, customer.Notes);
                    await _db.SaveChangesAsync(ct);

                    var salon = await SalonNameAsync(tenantId, customer.BranchId, ct);
                    await DispatchAsync(tenantId, customer.BranchId, null, customer.Id, null, customer.Phone!,
                        KvkkThanksTemplate.Replace("{ad}", FirstName(customer.FullName)).Replace("{salon}", salon),
                        WhatsAppMessageCategory.Utility, templateName: "kvkk-thanks", ct);

                    await _notifications.NotifyRolesAsync(
                        tenantId, customer.BranchId,
                        new[] { UserRole.InstitutionOwner, UserRole.BranchManager },
                        AppNotificationType.WhatsAppReply, AppNotificationSeverity.Success,
                        "KVKK onayı alındı",
                        $"{customer.FullName} WhatsApp üzerinden KVKK açık rızasını verdi.",
                        data: new { route = "/customers", id = customer.Id.ToString() },
                        dedupeKey: $"kvkk-consent:{customer.Id}",
                        ct: ct);
                }
            }
            return InboundOutcome.Recorded;
        }

        // 1) Bekleme listesi teklifine yanıt.
        if (match.WaitlistEntryId is { } waitlistId)
        {
            if (intent == WhatsAppReplyIntent.Confirm)
            {
                var res = await _waitlist.AcceptOfferAsync(tenantId, waitlistId, ct);
                if (res.IsSuccess && res.Value is { } newApptId) await SendWaitlistActivatedAsync(tenantId, newApptId, ct);
            }
            else if (intent == WhatsAppReplyIntent.Cancel)
            {
                var next = await _waitlist.DeclineOfferAsync(tenantId, waitlistId, ct);
                if (next.IsSuccess && next.Value is { } nextId) await SendWaitlistOfferAsync(tenantId, nextId, ct);
            }
            return InboundOutcome.Recorded;
        }

        // 2) Randevu hatırlatmasına yanıt — YALNIZ iki yönlü hatırlatma (bkz. ReminderTemplateName).
        if (match.AppointmentId is { } apptId && match.TemplateName == ReminderTemplateName)
        {
            var appt = await _db.Appointments.IgnoreQueryFilters()
                .FirstOrDefaultAsync(a => a.TenantId == tenantId && a.Id == apptId, ct);
            if (appt is null) return InboundOutcome.Recorded;

            DateTime? proposalUtc = null;
            if (intent == WhatsAppReplyIntent.Reschedule)
            {
                // Müşteri somut zaman önerdiyse ("cuma 15:00 olur mu") randevuya yazılır: ekranda "Bu saate taşı".
                // Yalnız tarih verildiyse randevunun saati, yalnız saat verildiyse randevunun günü kullanılır.
                proposalUtc = ResolveProposalUtc(text, appt.StartUtc);
                appt.RequestReschedule(proposalUtc);
            }
            else
            {
                appt.SetCustomerConfirmation(intent switch
                {
                    WhatsAppReplyIntent.Confirm => WhatsAppConfirmationStatus.Confirmed,
                    WhatsAppReplyIntent.Cancel => WhatsAppConfirmationStatus.Declined,
                    _ => WhatsAppConfirmationStatus.Pending,
                });
            }

            if (intent == WhatsAppReplyIntent.Cancel &&
                appt.Status is not (AppointmentStatus.Cancelled or AppointmentStatus.Completed or AppointmentStatus.NoShow))
            {
                // Müşteri onay bilgisi (Declined) önce kalıcı olsun; iptal kanonik servisten.
                await _db.SaveChangesAsync(ct);
                // İPTAL KANONİK SERVİSTEN: doğrudan Cancel()+SaveChanges kilit/taze-okuma
                // protokolünü atlıyordu — webhook eski nesneyi okurken yönetici randevuyu
                // tamamlayıp seansı tüketirse, webhook bayat nesneyi "İptal" yazıyordu.
                // Bekleme listesi teklifi de artık orada (tek yerde) tetikleniyor.
                var appointments = _services.GetRequiredService<Application.Features.Appointments.IAppointmentService>();
                await appointments.ChangeStatusAsync(tenantId, appt.Id,
                    new Application.Features.Appointments.ChangeAppointmentStatusRequest(
                        AppointmentStatus.Cancelled, "Müşteri WhatsApp ile iptal etti"),
                    ct);
            }
            else
            {
                await _db.SaveChangesAsync(ct);
            }

            var (title, severity) = intent switch
            {
                WhatsAppReplyIntent.Confirm => ("Müşteri randevusunu onayladı", AppNotificationSeverity.Success),
                WhatsAppReplyIntent.Cancel => ("Müşteri randevusunu iptal etti", AppNotificationSeverity.Warning),
                WhatsAppReplyIntent.Reschedule => ("Müşteri erteleme istedi", AppNotificationSeverity.Warning),
                _ => (string.Empty, AppNotificationSeverity.Info),
            };
            if (!string.IsNullOrEmpty(title))
            {
                var custName = await _db.Customers.IgnoreQueryFilters().AsNoTracking()
                    .Where(c => c.Id == appt.CustomerId).Select(c => c.FullName).FirstOrDefaultAsync(ct);
                await _notifications.NotifyRolesAsync(
                    tenantId, appt.BranchId,
                    new[] { UserRole.InstitutionOwner, UserRole.BranchManager },
                    AppNotificationType.WhatsAppReply, severity,
                    title,
                    $"{(string.IsNullOrWhiteSpace(custName) ? "Müşteri" : custName)} · {appt.StartUtc.AddHours(3):dd.MM.yyyy HH:mm}"
                        + (proposalUtc is { } p ? $" · önerdiği zaman: {p.AddHours(3):dd.MM.yyyy HH:mm}" : string.Empty),
                    data: new { route = "/appointments", id = appt.Id.ToString() },
                    dedupeKey: $"wa-reply:{appt.Id}:{intent}",
                    ct: ct);
            }
        }

        return InboundOutcome.Recorded;
    }

    /// <summary>
    /// Son 24 saatte müşteriden gelen mesaj var mı? (Meta "customer service window").
    /// Açıksa serbest metin gönderilebilir; kapalıysa yalnızca onaylı şablon iletilir.
    /// </summary>
    private async Task<bool> IsSessionOpenAsync(Guid tenantId, string toPhone, CancellationToken ct)
    {
        var since = DateTime.UtcNow.AddHours(-24);
        var digits = SearchText.NormalizePhone(toPhone);
        if (digits.Length == 0) return false;

        // Telefon şifreli saklandığı için karşılaştırma bellekte yapılır; pencere zaten dar (24 saat).
        var recent = await _db.WhatsAppMessages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == tenantId && !m.IsDeleted
                        && m.Direction == WhatsAppMessageDirection.Inbound
                        && m.CreatedAtUtc >= since)
            .Select(m => m.Phone)
            .ToListAsync(ct);

        return recent.Any(p => SearchText.NormalizePhone(p) == digits);
    }

    /// <summary>
    /// PDF'i Meta medya deposuna yükler ve media id döner. Başarısızsa null — çağıran
    /// eksiz gönderime düşer (onay isteği hiç gitmemektense eksiz gitsin).
    /// </summary>
    private async Task<string?> UploadMediaAsync(string phoneNumberId, string accessToken, OutboundAttachment attachment, CancellationToken ct)
    {
        try
        {
            var client = _httpFactory.CreateClient("WhatsApp");
            using var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(attachment.Content);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(attachment.MimeType);
            form.Add(file, "file", attachment.FileName);
            form.Add(new StringContent("whatsapp"), "messaging_product");
            form.Add(new StringContent(attachment.MimeType), "type");

            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://graph.facebook.com/v21.0/{phoneNumberId}/media") { Content = form };
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            using var resp = await client.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("[WhatsApp] Medya yüklenemedi ({Status}): {Body}", (int)resp.StatusCode, raw.Length > 200 ? raw[..200] : raw);
                return null;
            }
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("id", out var id) ? id.GetString() : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[WhatsApp] Medya yükleme hatası.");
            return null;
        }
    }

    private async Task<WhatsAppSendOutcome> SendViaMetaAsync(string phoneNumberId, string accessToken, string toPhone, string body, CancellationToken ct,
        OutboundAttachment? attachment = null, TemplateFallback? template = null)
    {
        try
        {
            var client = _httpFactory.CreateClient("WhatsApp");
            var url = $"https://graph.facebook.com/v21.0/{phoneNumberId}/messages";

            // Ek varsa önce medya deposuna yüklenir; id hem serbest belge mesajında hem
            // şablonun belge başlığında kullanılır.
            string? mediaId = null;
            if (attachment is not null)
            {
                mediaId = await UploadMediaAsync(phoneNumberId, accessToken, attachment, ct);
                // FAIL-CLOSED: ek zorunluysa ve yüklenemediyse mesaj HİÇ gönderilmez. Yarım
                // teslimat (eki olmayan "ekte" mesajı) sessiz başarıdan daha kötüdür; çağıran
                // hata alır, rezerve kontör iade edilir (bkz. DispatchAsync sonuç bloğu).
                if (mediaId is null && attachment.Required)
                {
                    _logger.LogWarning("[WhatsApp] Zorunlu ek yüklenemedi, gönderim iptal: {File}", attachment.FileName);
                    return new WhatsAppSendOutcome(false, null, "Kart dosyası WhatsApp'a yüklenemedi; mesaj gönderilmedi.");
                }
            }

            // Alıcı "+" ve ülke koduyla gider: "+"sız numaranın önüne Meta işletmenin ülke kodunu
            // ekler ("0532…" → "+90 0532…" = yanlış numara). Saklanan numara rakam olarak kalır.
            var to = WhatsAppRecipient.Format(toPhone);

            object payload;
            if (template is not null)
            {
                var components = new List<object>();
                if (mediaId is not null && attachment is not null)
                {
                    components.Add(new
                    {
                        type = "header",
                        parameters = new object[] { new { type = "document", document = new { id = mediaId, filename = attachment.FileName } } },
                    });
                }
                if (template.BodyParameters.Count > 0)
                {
                    components.Add(new
                    {
                        type = "body",
                        parameters = template.BodyParameters.Select(v => new { type = "text", text = v }).ToArray(),
                    });
                }
                payload = new
                {
                    messaging_product = "whatsapp",
                    recipient_type = "individual",
                    to,
                    type = "template",
                    template = new
                    {
                        name = template.Name,
                        language = new { code = template.LanguageCode },
                        components = components.ToArray(),
                    },
                };
            }
            else if (mediaId is not null && attachment is not null)
            {
                payload = new
                {
                    messaging_product = "whatsapp",
                    recipient_type = "individual",
                    to,
                    type = "document",
                    document = new { id = mediaId, filename = attachment.FileName, caption = Truncate(body, 1024) },
                };
            }
            else
            {
                payload = new { messaging_product = "whatsapp", recipient_type = "individual", to, type = "text", text = new { preview_url = true, body } };
            }
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(payload) };
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            using var resp = await client.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                var trimmed = raw.Length > 300 ? raw[..300] : raw;
                return new WhatsAppSendOutcome(false, null, $"Meta {(int)resp.StatusCode}: {trimmed}");
            }
            string? messageId = null;
            try
            {
                using var d = JsonDocument.Parse(raw);
                if (d.RootElement.TryGetProperty("messages", out var m) && m.GetArrayLength() > 0 && m[0].TryGetProperty("id", out var id))
                    messageId = id.GetString();
                WhatsAppRecipient.LogAccepted(_logger, d.RootElement, to, messageId);
            }
            catch (JsonException) { /* id parse edilemese de gönderim başarılı */ }
            return new WhatsAppSendOutcome(true, messageId, null);
        }
        catch (Exception ex)
        {
            return new WhatsAppSendOutcome(false, null, ex.Message);
        }
    }

    // ---- yardımcılar ----

    private WhatsAppSettingsDto BuildSettingsDto(WhatsAppSettings? s)
    {
        var webhookUrl = BuildWebhookUrl();
        if (s is null)
            return new WhatsAppSettingsDto(false, null, null, WhatsAppConnectionStatus.NotConnected.ToString(), false, null, null, "Meta", webhookUrl, false, false, null, null, null, "tr", null, null, null);
        return new WhatsAppSettingsDto(
            s.Enabled, s.PhoneNumberId, s.DisplayPhoneNumber, s.ConnectionStatus.ToString(), s.IsConnected,
            s.BusinessAccountId, s.ReminderTemplate, s.Provider, webhookUrl,
            s.MarketingEnabled, s.AllowWalletOverage, s.MonthlySpendCapCredits,
            s.KvkkTemplateName, s.ReminderTemplateName, s.TemplateLanguageCode,
            s.WaitlistOfferTemplateName, s.WaitlistActivatedTemplateName, s.RatingTemplateName,
            s.RatingLinkChannel, s.WaitlistActivatedChannel, s.KvkkChannel);
    }

    private string BuildWebhookUrl()
    {
        var baseUrl = _config["WhatsApp:PublicBaseUrl"]
            ?? _config["Urls"]?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
            ?? "http://localhost:5019";
        return $"{baseUrl.TrimEnd('/')}/api/whatsapp/webhook";
    }

    /// <summary>Rate sayfasının (Next.js) tabanı — API tabanından farklı olabilir.</summary>
    private string FrontendBaseUrl() =>
        (_config["Frontend:PublicBaseUrl"] ?? _config["WhatsApp:PublicBaseUrl"] ?? "http://localhost:3000").TrimEnd('/');

    private static string FirstName(string? fullName) =>
        string.IsNullOrWhiteSpace(fullName) ? "Değerli müşterimiz" : fullName.Trim().Split(' ')[0];

    /// <summary>
    /// Meta şablon parametresi için güvenli değer üretir.
    ///
    /// <para>Meta parametrede satır sonu/sekme ve 4'ten fazla ardışık boşluk KABUL ETMEZ; boş
    /// parametre de gönderimi reddettirir. Bu yüzden tüm boşluklar teke indirilir ve değer boşsa
    /// <paramref name="fallback"/> kullanılır — bir müşteri adındaki kopyala-yapıştır satır sonu
    /// yüzünden hatırlatma kaybolmasın.</para>
    /// </summary>
    private static string ClipTemplateParam(string value, int max) =>
        value.Length <= max ? value : value[..(max - 1)].TrimEnd() + "…";

    private static string TemplateParam(string? value, string fallback)
    {
        var raw = (value ?? string.Empty).Trim();
        if (raw.Length == 0) return fallback;

        var sb = new StringBuilder(raw.Length);
        var lastWasSpace = false;
        foreach (var ch in raw)
        {
            var c = char.IsWhiteSpace(ch) ? ' ' : ch;
            if (c == ' ')
            {
                if (lastWasSpace) continue;
                lastWasSpace = true;
            }
            else lastWasSpace = false;
            sb.Append(c);
        }

        var cleaned = sb.ToString().Trim();
        return cleaned.Length == 0 ? fallback : cleaned;
    }

    /// <summary>
    /// Bekleme/slot mesajlarını yazar. Hizmet ya da salon adı boş olabildiğinden metin
    /// boşluklu/asılı kalmasın diye cümlecik olarak üretilir:
    ///  {hizmetcumlei} → "Lazer Epilasyon randevusunu" / "randevuyu"  (belirtme hâli)
    ///  {hizmetcumlen} → "Lazer Epilasyon randevunuz" / "randevunuz"  (iyelik)
    ///  {salonimza}    → " — Salon Adı" / ""  (ad yoksa hiç yazılmaz)
    /// </summary>
    private static string RenderSlotTemplate(string template, string? name, DateTime startUtc, string serviceName, string salonName)
    {
        var local = startUtc.AddHours(3); // Türkiye UTC+3
        var service = (serviceName ?? string.Empty).Trim();
        var salon = (salonName ?? string.Empty).Trim();
        return template
            .Replace("{ad}", FirstName(name))
            .Replace("{tarih}", local.ToString("dd.MM.yyyy"))
            .Replace("{saat}", local.ToString("HH:mm"))
            .Replace("{hizmetcumlei}", service.Length > 0 ? $"{service} randevusunu" : "randevuyu")
            .Replace("{hizmetcumlen}", service.Length > 0 ? $"{service} randevunuz" : "randevunuz")
            .Replace("{hizmet}", service)
            .Replace("{personel}", string.Empty)
            .Replace("{salonimza}", salon.Length > 0 ? $" — {salon}" : string.Empty)
            .Replace("{salon}", salon);
    }

    /// <summary>
    /// Slot mesajlarının (bekleme teklifi / bekleme onayı) Meta şablon parametreleri.
    /// Sıra hatırlatma şablonuyla AYNI tutulur — kurum tek bir mantıkla şablon onaylatsın:
    /// {{1}}=ad, {{2}}=tarih, {{3}}=saat, {{4}}=hizmet, {{5}}=kurum.
    /// </summary>
    private static string[] SlotTemplateParams(string? name, DateTime startUtc, string? serviceName, string? salonName)
    {
        var local = startUtc.AddHours(3); // Türkiye UTC+3
        return
        [
            TemplateParam(name, "Değerli müşterimiz"),
            local.ToString("dd.MM.yyyy"),
            local.ToString("HH:mm"),
            TemplateParam(serviceName, "hizmet"),
            TemplateParam(salonName, "Salonumuz"),
        ];
    }

    private static string RenderTemplate(string template, Appointment appt)
    {
        var local = appt.StartUtc.AddHours(3); // Türkiye UTC+3
        return template
            .Replace("{ad}", appt.Customer?.FullName ?? "")
            .Replace("{tarih}", local.ToString("dd.MM.yyyy"))
            .Replace("{saat}", local.ToString("HH:mm"))
            .Replace("{hizmet}", appt.ServiceDefinition?.Name ?? "")
            .Replace("{personel}", appt.StaffMember?.FullName ?? "")
            .Replace("{salon}", appt.Branch?.Name ?? "");
    }

    private static string NormalizePhone(string? p) => new string((p ?? string.Empty).Where(char.IsDigit).ToArray());

    private static bool PhonesMatch(string a, string b)
    {
        var na = NormalizePhone(a);
        var nb = NormalizePhone(b);
        if (na.Length == 0 || nb.Length == 0) return false;
        if (na == nb) return true;
        var min = Math.Min(Math.Min(na.Length, nb.Length), 10);
        return na[^min..] == nb[^min..];
    }


    private readonly record struct SendContext(bool Live, string? PhoneNumberId, string Token, WhatsAppSettings? Settings = null)
    {
        public static readonly SendContext Offline = new(false, null, string.Empty);
    }

    /// <summary>Mesaja iliştirilecek belge (KVKK aydınlatma metni PDF'i).</summary>
    /// <summary>
    /// Giden mesaj eki.
    ///
    /// <para><b>Required</b>: ek olmadan mesajın ANLAMI BOZULUYORSA true verilir. Hediye kartı
    /// mesajı "kart ekteki PDF'tedir" der; PDF yüklenemediğinde metin tek başına gidince müşteri
    /// olmayan bir eki arar, personel ise "gönderildi" görür — üstelik kontör harcanmıştır.
    /// KVKK aydınlatmasında ise metnin içinde ayrıca link vardır, ek olmadan da mesaj işini görür;
    /// orada "hiç gitmemektense eksiz gitsin" tercihi korunur (false).</para>
    /// </summary>
    private sealed record OutboundAttachment(byte[] Content, string FileName, string MimeType = "application/pdf", bool Required = false);

    /// <summary>Meta belge açıklaması (caption) 1024 karakterle sınırlıdır.</summary>
    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..(max - 1)] + "…";

    /// <summary>
    /// 24 saat penceresi kapalıyken kullanılacak Meta onaylı şablon.
    /// <paramref name="BodyParameters"/> şablondaki {{1}}, {{2}}… sırasıyla eşlenir.
    /// </summary>
    private sealed record TemplateFallback(string Name, string LanguageCode, IReadOnlyList<string> BodyParameters);

    private sealed record DispatchResult(bool Blocked, string? BlockReason, WhatsAppMessage? Message, bool Success, bool Simulated, string ToPhone, string Body, string? ProviderMessageId, string? Error)
    {
        public static readonly DispatchResult Skipped = new(false, null, null, false, false, string.Empty, string.Empty, null, null);
    }
}

internal sealed record WhatsAppSendOutcome(bool Success, string? ProviderMessageId, string? Error);
