using GuzellikMerkezi.Application.Abstractions;
using GuzellikMerkezi.Application.Common;
using GuzellikMerkezi.Application.Features.Connector;
using GuzellikMerkezi.Application.Features.PlatformMessaging;
using GuzellikMerkezi.Application.Features.TenantSignup;
using GuzellikMerkezi.Domain.Entities;
using GuzellikMerkezi.Domain.Enums;
using GuzellikMerkezi.Domain.Exceptions;
using GuzellikMerkezi.Infrastructure.Persistence;
using GuzellikMerkezi.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace GuzellikMerkezi.Tests.Infrastructure;

/// <summary>
/// SELF-SERVİS KURUM KAYDI — iki faktörlü akış, mükerrer kayıt kapısı ve kurum kodu.
/// </summary>
public sealed class TenantSignupTests
{
    private static DbContextOptions<GuzellikDbContext> NewOptions() =>
        new DbContextOptionsBuilder<GuzellikDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

    private static GuzellikDbContext NewDb(DbContextOptions<GuzellikDbContext> options) =>
        new(options, null, new TestCurrentUser(), null, null, TestSearchIndex.Create());

    private sealed class DevEnvironment : IAppEnvironment
    {
        public bool IsDevelopment => false; // devCode sızmasın; kodu mesajdan okuyacağız
    }

    /// <summary>E-posta + WhatsApp kurulu bir platform (ikisi de gerçek gönderim döner).</summary>
    private static IPlatformMessagingService NewMessaging(bool email = true, bool whatsApp = true, bool sms = true)
    {
        var m = Substitute.For<IPlatformMessagingService>();
        m.GetSettingsAsync(Arg.Any<CancellationToken>())
            .Returns(Result<PlatformIntegrationSettingsDto>.Success(new PlatformIntegrationSettingsDto(
                SmsEnabled: sms, SmsProvider: "Netgsm", HasSmsApiKey: sms, HasSmsApiSecret: sms,
                SmsSender: "BEAUTY", SmsApiUrl: null, SmsConfigured: sms,
                EmailEnabled: email, EmailFromAddress: "no-reply@beautyasist.app", EmailFromName: "BeautyAsist",
                SmtpHost: "smtp.example.com", SmtpPort: 587, SmtpUsername: "u", HasSmtpPassword: email,
                SmtpUseSsl: true, EmailConfigured: email,
                WhatsAppEnabled: whatsApp, WhatsAppProvider: "Meta", WhatsAppPhoneNumberId: "1",
                HasWhatsAppAccessToken: whatsApp, WhatsAppBusinessAccountId: "1", WhatsAppConfigured: whatsApp,
                HasWhatsAppAppSecret: whatsApp, WhatsAppVerifyToken: null)));

        m.SendEmailAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MessagingTestResult(true, !email, "id", null));
        m.SendWhatsAppAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MessagingTestResult(true, !whatsApp, "id", null));
        m.SendSmsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MessagingTestResult(true, !sms, "id", null));
        return m;
    }

    /// <param name="requirePhoneVerification">
    /// Telefon doğrulama adımı açık mı? <b>Testlerde varsayılan TRUE, canlıda FALSE</b> —
    /// bilinçli bir fark.
    /// <para>
    /// Canlıda adım kapalıdır çünkü SMS sağlayıcısı henüz yok (bkz.
    /// <c>TenantSignup:RequirePhoneVerification</c>). Ama adım KOD OLARAK DURUYOR ve sağlayıcı
    /// kurulunca tek ayarla geri açılacak; o gün çalışmazsa kayıt tümüyle kırılır. Bu yüzden
    /// testlerin çoğu üç adımlı akışı sürmeye devam eder: kapalı bayrağa göre yazılmış bir test
    /// takımı, açılan adımı hiç denemeden canlıya bırakırdı.
    /// </para>
    /// Kapalı yol ayrıca test edilir (bkz. <c>PhoneVerificationKapali_*</c>).
    /// </param>
    private static TenantSignupService NewService(
        GuzellikDbContext db, IPlatformMessagingService messaging, IOtpStateStore? store = null,
        string? trialPlanKey = null, bool requirePhoneVerification = true) =>
        new(db,
            store ?? new GuzellikMerkezi.Infrastructure.Services.MemoryOtpStateStore(new MemoryCache(new MemoryCacheOptions())),
            messaging,
            new PlainPasswordHasher(),
            new StubTokenService(),
            TestSearchIndex.Create(),
            new FixedClock(),
            new DevEnvironment(),
            new NoopAuditLogger(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TenantSignup:TrialPlanKey"] = trialPlanKey,
                ["TenantSignup:RequirePhoneVerification"] = requirePhoneVerification ? "true" : "false",
                ["App:PublicBaseUrl"] = "https://beautyasist.example",
            }).Build(),
            NullLogger<TenantSignupService>.Instance);

    /// <summary>Denemeye atanacak aktif paket olmadan kurum oluşturulamaz (feature gating fail-closed).</summary>
    private static async Task SeedPlanAsync(DbContextOptions<GuzellikDbContext> options)
    {
        await using var db = NewDb(options);
        db.SubscriptionPlans.Add(new SubscriptionPlan(
            "Starter", "Başlangıç", 599m, 1, 3, 300, 200, 0, "excel.customers", "Deneme paketi", 1));
        await db.SaveChangesAsync();
    }

    private static TenantSignupStartRequest Form(
        string tenantName = "Güzel Salon",
        string email = "sahip@ornek.com",
        string phone = "0555 111 22 33") =>
        new(tenantName, "Ayşe Yılmaz", email, phone, "Merkez", "İstanbul");

    /// <summary>Gönderilen mesajdan 6 haneli kodu ayıklar (testin kodu başka türlü bilmesi mümkün değil).</summary>
    private static string CodeFromEmail(IPlatformMessagingService m) =>
        System.Text.RegularExpressions.Regex.Match(
            m.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(IPlatformMessagingService.SendEmailAsync))
                .Select(c => (string)c.GetArguments()[2]!)
                .Last(),
            @"letter-spacing:8px[^>]*>(\d{6})<").Groups[1].Value;

    private static string CodeFromPhone(IPlatformMessagingService m, string method) =>
        System.Text.RegularExpressions.Regex.Match(
            m.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == method)
                .Select(c => (string)c.GetArguments()[1]!)
                .Last(),
            @"(\d{6})").Groups[1].Value;

    /// <summary>
    /// Kayıt kodu markalı "DOĞRULAMA KODU BİLGİLERİ" şablonuyla gider ve alanlar BU AKIŞTAN
    /// gelir: geçerlilik <c>DraftLifetime</c>'dan (30 dk) türer, işlem tipi "Kurum Kaydı",
    /// başlıkta kurum adı.
    /// </summary>
    [Fact]
    public async Task EmailKodu_MarkaliSablonla_AkisinKendiDegerleriniTasir()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging();

        await using var db = NewDb(options);
        var start = await NewService(db, messaging).StartAsync(Form());
        Assert.True(start.IsSuccess);

        var body = (string)messaging.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IPlatformMessagingService.SendEmailAsync))
            .Select(c => c.GetArguments()[2]!)
            .Last();

        Assert.Contains("DOĞRULAMA KODU BİLGİLERİ", body, StringComparison.Ordinal);
        Assert.Contains("30 Dakika", body, StringComparison.Ordinal);   // DraftLifetime
        Assert.Contains("Kurum Kaydı", body, StringComparison.Ordinal);
        Assert.Contains("Güzel Salon", body, StringComparison.Ordinal); // ham UTF-8, varlık değil
        Assert.Contains("sahip@ornek.com", body, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ mutlu yol

    /// <summary>
    /// TAM AKIŞ: bilgiler → e-posta kodu → telefon kodu → kurum oluşur, kod atanır, deneme başlar.
    /// </summary>
    [Fact]
    public async Task FullFlow_CreatesTenantWithCodeAndTrial()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging();

        await using var db = NewDb(options);
        var service = NewService(db, messaging);

        var start = await service.StartAsync(Form());
        Assert.True(start.IsSuccess);
        Assert.Contains("•", start.Value!.MaskedEmail); // adres maskeli döner

        var emailCode = CodeFromEmail(messaging);
        var step2 = await service.VerifyEmailAsync(new TenantSignupVerifyEmailRequest(start.Value.SignupId, emailCode));
        Assert.True(step2.IsSuccess);
        // WhatsApp kurulu → ikinci faktör oradan gitti.
        Assert.Equal("whatsapp", step2.Value!.Channel);

        var phoneCode = CodeFromPhone(messaging, nameof(IPlatformMessagingService.SendWhatsAppAsync));
        var done = await service.VerifyPhoneAsync(new TenantSignupVerifyPhoneRequest(start.Value.SignupId, phoneCode));
        Assert.True(done.IsSuccess);

        Assert.Equal("BA-ISTANBUL-001", done.Value!.TenantCode);
        Assert.Equal(TenantStatus.Trial, done.Value.Tenant.Status);
        Assert.True(done.Value.Credentials.MustChangePassword);
        Assert.False(string.IsNullOrWhiteSpace(done.Value.Credentials.InitialPassword));
        // Oturum döner: kullanıcı ayrıca giriş yapmak zorunda değil.
        Assert.False(string.IsNullOrWhiteSpace(done.Value.Session.AccessToken));

        await using var verify = NewDb(options);
        var tenant = await verify.Tenants.IgnoreQueryFilters().Include(t => t.Branches).Include(t => t.Users)
            .SingleAsync();
        Assert.Equal("BA-ISTANBUL-001", tenant.Code);
        Assert.True(tenant.IsSelfSignup);
        Assert.NotNull(tenant.TrialEndsAtUtc);   // sayaç HEMEN başlar
        Assert.NotNull(tenant.PhoneIndex);       // mükerrer kontrolü için blind index
        Assert.Single(tenant.Branches);
        Assert.Single(tenant.Users);
        Assert.Equal(UserRole.InstitutionOwner, tenant.Users.First().Role);
    }

    // ------------------------------------------------ telefon adımı KAPALI (canlı varsayılan)

    /// <summary>
    /// TELEFON ADIMI KAPALIYKEN kayıt E-POSTA KODUYLA BİTER.
    /// </summary>
    /// <remarks>
    /// Canlının bugünkü hâli budur: SMS sağlayıcısı yok, telefon sahipliği kanıtlanamıyor
    /// (bkz. <c>TenantSignup:RequirePhoneVerification</c>). Akış telefon adımında bekleseydi
    /// HİÇBİR kayıt tamamlanamazdı.
    /// </remarks>
    [Fact]
    public async Task PhoneVerificationKapali_KayitEpostaKoduylaBiter()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        // Telefon kanalı KURULU DEĞİL: bayrağın gerçekten gereksiz kıldığını göstermek için.
        var messaging = NewMessaging(whatsApp: false, sms: false);

        await using var db = NewDb(options);
        var service = NewService(db, messaging, requirePhoneVerification: false);

        var start = await service.StartAsync(Form());
        Assert.True(start.IsSuccess);

        var step2 = await service.VerifyEmailAsync(
            new TenantSignupVerifyEmailRequest(start.Value!.SignupId, CodeFromEmail(messaging)));
        Assert.True(step2.IsSuccess);

        // AYRIK BİRLEŞİM: karar nextStep'ten OKUNUR, alanların doluluğundan çıkarılmaz.
        Assert.Equal(TenantSignupVerifyEmailResponse.StepDone, step2.Value!.NextStep);
        Assert.NotNull(step2.Value.Completed);
        Assert.Null(step2.Value.Channel);

        var done = step2.Value.Completed!;
        Assert.Equal("BA-ISTANBUL-001", done.TenantCode);
        Assert.Equal(TenantStatus.Trial, done.Tenant.Status);
        Assert.False(string.IsNullOrWhiteSpace(done.Session.AccessToken));

        // Telefon kodu GÖNDERİLMEDİ: kapalı adım için para harcanmaz.
        Assert.DoesNotContain(messaging.ReceivedCalls(), c =>
            c.GetMethodInfo().Name == nameof(IPlatformMessagingService.SendSmsAsync) ||
            c.GetMethodInfo().Name == nameof(IPlatformMessagingService.SendWhatsAppAsync));

        await using var verify = NewDb(options);
        var tenant = await verify.Tenants.IgnoreQueryFilters().SingleAsync();
        Assert.True(tenant.IsSelfSignup);
        Assert.NotNull(tenant.TrialEndsAtUtc);
    }

    /// <summary>
    /// TELEFON ADIMI KAPALIYKEN de idempotens korunur: aynı istek tekrar gelirse AYNI yanıt döner.
    /// </summary>
    /// <remarks>
    /// Yanıtı yolda kaybolan kullanıcı (ağ koptu, sekme kapandı) geçici parolasını ve oturumunu
    /// ancak böyle geri alabilir. Eski kod "tamamlandı" elemesini sabit biçimde telefon adımına
    /// bağlamıştı; bayrak kapalıyken aynı kural kullanıcıyı parolasını ASLA öğrenemeyeceği bir
    /// hataya düşürürdü — bu test tam olarak o gerilemeyi kapatır.
    /// </remarks>
    [Fact]
    public async Task PhoneVerificationKapali_AyniIstekAyniYanitiDoner()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging(whatsApp: false, sms: false);

        await using var db = NewDb(options);
        var service = NewService(db, messaging, requirePhoneVerification: false);

        var start = await service.StartAsync(Form());
        var code = CodeFromEmail(messaging);
        var first = await service.VerifyEmailAsync(new TenantSignupVerifyEmailRequest(start.Value!.SignupId, code));
        Assert.True(first.IsSuccess);

        var second = await service.VerifyEmailAsync(new TenantSignupVerifyEmailRequest(start.Value.SignupId, code));
        Assert.True(second.IsSuccess);
        Assert.Equal(TenantSignupVerifyEmailResponse.StepDone, second.Value!.NextStep);
        Assert.Equal(first.Value!.Completed!.TenantCode, second.Value.Completed!.TenantCode);

        // TEK kurum açıldı — ikinci istek yenisini üretmedi.
        await using var verify = NewDb(options);
        Assert.Equal(1, await verify.Tenants.IgnoreQueryFilters().CountAsync());
    }

    /// <summary>
    /// Telefon adımı kapalıyken TELEFON KANALI ŞARTI ARANMAZ: kayıt yine alınabilir.
    /// </summary>
    /// <remarks>
    /// Şart korunsaydı, hiç kullanılmayacak bir sağlayıcı yüzünden form "kayıt alınamıyor" der
    /// ve kimse kaydolamazdı — bayrağı kapatmanın tek amacı tam olarak bunu önlemekti.
    /// </remarks>
    [Fact]
    public async Task PhoneVerificationKapali_TelefonKanaliOlmadanDaKayitAlinir()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging(whatsApp: false, sms: false);

        await using var db = NewDb(options);
        var service = NewService(db, messaging, requirePhoneVerification: false);

        var readiness = await service.GetReadinessAsync();
        Assert.True(readiness.Value!.CanSignup);
        Assert.False(readiness.Value.PhoneVerification); // istemci telefon adımını hiç göstermez
        Assert.False(readiness.Value.Phone);

        Assert.True((await service.StartAsync(Form())).IsSuccess);
    }

    /// <summary>
    /// Telefon adımı AÇIKKEN telefon kanalı yoksa kayıt HİÇ BAŞLAMAZ.
    /// </summary>
    /// <remarks>
    /// Kullanıcıyı üç adım doldurup son adımda duvara çarptırmak yerine formu hiç göstermemek
    /// daha dürüsttür (bkz. GetReadinessAsync).
    /// </remarks>
    [Fact]
    public async Task PhoneVerificationAcik_TelefonKanaliYoksaKayitAlinmaz()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging(whatsApp: false, sms: false);

        await using var db = NewDb(options);
        var service = NewService(db, messaging, requirePhoneVerification: true);

        var readiness = await service.GetReadinessAsync();
        Assert.False(readiness.Value!.CanSignup);
        Assert.True(readiness.Value.PhoneVerification);

        Assert.True((await service.StartAsync(Form())).IsFailure);
    }

    /// <summary>Kodlar sırayla verilir: ikinci kurum şehir içinde BA-ISTANBUL-002 olur.</summary>
    [Fact]
    public async Task SecondTenant_GetsNextCode()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        await using (var seed = NewDb(options))
        {
            var existing = new Tenant("Önceki Kurum", "onceki-kurum", "Başlangıç", TenantStatus.Active);
            existing.AssignCode("BA-ISTANBUL-001");
            seed.Tenants.Add(existing);
            await seed.SaveChangesAsync();
        }

        var messaging = NewMessaging();
        await using var db = NewDb(options);
        var service = NewService(db, messaging);

        var code = await CompleteAsync(service, messaging, Form());
        Assert.Equal("BA-ISTANBUL-002", code);
    }

    /// <summary>
    /// SİLİNEN KURUMUN KODU YENİDEN DAĞITILMAZ. Aksi hâlde eski destek kayıtları yanlış kurumu
    /// gösterirdi. (Silinmiş kurum satırı yok; kodun rezerve kaldığını gösteren şey en büyük
    /// numaranın korunmasıdır — bu test iptal edilmiş kurum üzerinden doğrular.)
    /// </summary>
    [Fact]
    public async Task CancelledTenantCode_IsNotReused()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        await using (var seed = NewDb(options))
        {
            var cancelled = new Tenant("İptal Kurum", "iptal-kurum", "Başlangıç", TenantStatus.Active);
            cancelled.AssignCode("BA-ISTANBUL-005");
            cancelled.Cancel();
            seed.Tenants.Add(cancelled);
            await seed.SaveChangesAsync();
        }

        var messaging = NewMessaging();
        await using var db = NewDb(options);
        var code = await CompleteAsync(NewService(db, messaging), messaging, Form());
        Assert.Equal("BA-ISTANBUL-006", code);
    }

    // ------------------------------------------------------------------ mükerrer

    /// <summary>Aynı e-postayla ikinci kurum açılamaz.</summary>
    /// <summary>
    /// KAYITLI E-POSTA 1. ADIMDA SIZDIRILMAZ.
    ///
    /// Anonim biri bir adres listesi deneyerek "bu kişi sistemde var mı?" sorusunu
    /// cevaplayabilmemeli. Bu yüzden e-posta kayıtlı olsa da akış aynen sürer, aynı yanıt
    /// döner ve kod yine adresin KENDİSİNE gider — gözlenebilir hiçbir fark yoktur.
    /// </summary>
    [Fact]
    public async Task DuplicateEmail_StartSucceeds_WithoutLeaking()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        await using (var seed = NewDb(options))
        {
            var t = new Tenant("Mevcut", "mevcut", "Başlangıç", TenantStatus.Active);
            t.GrantAccess("sahip@ornek.com", UserRole.InstitutionOwner, null, "Sahip");
            seed.Tenants.Add(t);
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb(options);
        var result = await NewService(db, NewMessaging()).StartAsync(Form(email: "sahip@ornek.com"));

        Assert.True(result.IsSuccess);
    }

    /// <summary>
    /// GERÇEK DURUM KOD DOĞRULANINCA SÖYLENİR.
    ///
    /// Kodu doğru giren kişi o posta kutusuna erişebiliyordur; ona "zaten hesabınız var" demek
    /// kendi bilgisini vermektir. Telefon kodu bu noktada HİÇ gönderilmez — kayıt zaten
    /// bitmiştir, boşuna SMS maliyeti doğmamalıdır.
    /// </summary>
    [Fact]
    public async Task DuplicateEmail_IsRevealed_AfterEmailVerification()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        await using (var seed = NewDb(options))
        {
            var t = new Tenant("Mevcut", "mevcut", "Başlangıç", TenantStatus.Active);
            t.GrantAccess("sahip@ornek.com", UserRole.InstitutionOwner, null, "Sahip");
            seed.Tenants.Add(t);
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb(options);
        var messaging = NewMessaging();
        var service = NewService(db, messaging);

        var start = await service.StartAsync(Form(email: "sahip@ornek.com"));
        Assert.True(start.IsSuccess);

        var code = CodeFromEmail(messaging);
        var verify = await service.VerifyEmailAsync(
            new TenantSignupVerifyEmailRequest(start.Value!.SignupId, code));

        Assert.True(verify.IsFailure);
        Assert.Equal("Conflict", verify.Error.Code);
        Assert.Contains("zaten bir hesabınız var", verify.Error.Message);

        // Telefon kodu gönderilmemiş olmalı: akış e-posta adımında bitti.
        Assert.DoesNotContain(
            messaging.ReceivedCalls(),
            c => c.GetMethodInfo().Name is "SendSmsAsync" or "SendWhatsAppAsync");
    }

    /// <summary>
    /// Aynı TELEFONLA ikinci kurum açılamaz. Telefon şifreli olduğu için bu kontrol yalnızca
    /// blind index sayesinde çalışır — SQL eşitliği ciphertext'te asla eşleşmez.
    /// </summary>
    [Fact]
    public async Task DuplicatePhone_IsRejected_ViaBlindIndex()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var search = TestSearchIndex.Create();
        await using (var seed = NewDb(options))
        {
            var t = new Tenant("Mevcut", "mevcut", "Başlangıç", TenantStatus.Active);
            t.SetContact("+90 555 111 22 33", null);
            t.SetPhoneIndex(search.BuildPhoneKey("+90 555 111 22 33"));
            seed.Tenants.Add(t);
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb(options);
        // Aynı numara BAŞKA biçimde yazıldı (0555… vs +90 555…) — normalizasyon yakalamalı.
        var result = await NewService(db, NewMessaging()).StartAsync(Form(phone: "0555 111 22 33"));

        Assert.True(result.IsFailure);
        Assert.Equal("Conflict", result.Error.Code);
    }

    /// <summary>Aynı işletme adıyla ikinci kurum açılamaz (ad şifreli → bellekte karşılaştırılır).</summary>
    [Fact]
    public async Task DuplicateTenantName_IsRejected()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        await using (var seed = NewDb(options))
        {
            seed.Tenants.Add(new Tenant("Güzel Salon", "guzel-salon", "Başlangıç", TenantStatus.Active));
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb(options);
        // Farklı yazım (büyük harf + fazla boşluk) yine aynı ada işaret eder.
        var result = await NewService(db, NewMessaging()).StartAsync(Form(tenantName: "GÜZEL   SALON"));

        Assert.True(result.IsFailure);
        Assert.Equal("Conflict", result.Error.Code);
    }

    /// <summary>Aynı taslakla İKİ kurum açılamaz (kod tek kullanımlık).</summary>
    [Fact]
    public async Task SameDraft_IsIdempotent_AndCreatesOnlyOneTenant()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging();
        var cache = new GuzellikMerkezi.Infrastructure.Services.MemoryOtpStateStore(new MemoryCache(new MemoryCacheOptions()));

        await using var db = NewDb(options);
        var service = NewService(db, messaging, cache);

        var start = await service.StartAsync(Form());
        var emailCode = CodeFromEmail(messaging);
        await service.VerifyEmailAsync(new TenantSignupVerifyEmailRequest(start.Value!.SignupId, emailCode));
        var phoneCode = CodeFromPhone(messaging, nameof(IPlatformMessagingService.SendWhatsAppAsync));

        var first = await service.VerifyPhoneAsync(new TenantSignupVerifyPhoneRequest(start.Value.SignupId, phoneCode));
        Assert.True(first.IsSuccess);

        // İDEMPOTENS: ikinci istek hata değil, AYNI yanıtı döndürür. Yanıtı kaybolan kullanıcı
        // geçici parolasını ve oturumunu böyle geri alır — aksi hâlde hesabı açılmış ama
        // giriş bilgisini hiç öğrenememiş olurdu.
        var second = await service.VerifyPhoneAsync(new TenantSignupVerifyPhoneRequest(start.Value.SignupId, phoneCode));
        Assert.True(second.IsSuccess);
        Assert.Equal(first.Value!.TenantCode, second.Value!.TenantCode);
        Assert.Equal(first.Value.Credentials.InitialPassword, second.Value.Credentials.InitialPassword);

        // AMA İKİNCİ KURUM AÇILMAZ.
        await using var verify = NewDb(options);
        Assert.Equal(1, await verify.Tenants.IgnoreQueryFilters().CountAsync());
    }

    // ------------------------------------------------------------------ kanal tercihi

    /// <summary>
    /// KULLANICININ SEÇTİĞİ KANAL ÖNCELİKLİDİR: SMS seçildiyse WhatsApp kurulu olsa bile
    /// kod SMS'ten gider.
    /// </summary>
    /// <remarks>
    /// WhatsApp kullanmayan bir işletme sahibine WhatsApp'tan kod göndermek, App Store 3.2.2(v)
    /// reddinin kurumsal taraftaki karşılığı olurdu.
    /// </remarks>
    [Fact]
    public async Task PhoneCode_HonorsUserSelectedChannel()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging(whatsApp: true, sms: true);

        await using var db = NewDb(options);
        var service = NewService(db, messaging);

        var start = await service.StartAsync(Form() with { PhoneChannel = "sms" });
        var step2 = await service.VerifyEmailAsync(
            new TenantSignupVerifyEmailRequest(start.Value!.SignupId, CodeFromEmail(messaging)));

        Assert.True(step2.IsSuccess);
        Assert.Equal("sms", step2.Value!.Channel);
        await messaging.Received(1).SendSmsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await messaging.DidNotReceive().SendWhatsAppAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Seçilen kanal kurulu değilse diğerine düşülür — kullanıcı kodsuz kalmaz.</summary>
    [Fact]
    public async Task PhoneCode_FallsBack_WhenSelectedChannelUnavailable()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        // SMS seçilecek ama kurulu DEĞİL; WhatsApp kurulu.
        var messaging = NewMessaging(whatsApp: true, sms: false);

        await using var db = NewDb(options);
        var service = NewService(db, messaging);

        var start = await service.StartAsync(Form() with { PhoneChannel = "sms" });
        var step2 = await service.VerifyEmailAsync(
            new TenantSignupVerifyEmailRequest(start.Value!.SignupId, CodeFromEmail(messaging)));

        Assert.True(step2.IsSuccess);
        Assert.Equal("whatsapp", step2.Value!.Channel);
    }

    /// <summary>Hazırlık ucu SMS ve WhatsApp'ı AYRI döner (istemci yalnız kurulu olanı göstersin).</summary>
    [Fact]
    public async Task Readiness_ReportsPhoneChannelsSeparately()
    {
        var options = NewOptions();
        await using var db = NewDb(options);

        var readiness = await NewService(db, NewMessaging(whatsApp: true, sms: false)).GetReadinessAsync();

        Assert.True(readiness.Value!.WhatsApp);
        Assert.False(readiness.Value.Sms);
        Assert.True(readiness.Value.CanSignup);
    }

    // ------------------------------------------------------------------ tekillik + fren

    /// <summary>
    /// TEKİLLİĞİN DB GARANTİSİ: kayıt tamamlanınca rezervasyon satırı yazılır.
    /// </summary>
    /// <remarks>
    /// Uygulama içindeki "önce sor, sonra yaz" kontrolü eşzamanlı iki isteği birlikte
    /// geçirebiliyordu. Son söz veritabanındaki UNIQUE kısıttadır; bu test satırın gerçekten
    /// yazıldığını (yani kısıtın devrede olduğunu) sabitler.
    ///
    /// NOT: <c>tenant_users.Email</c>'e global UNIQUE KONULMADI — aynı e-postanın birden çok
    /// kurumda bulunması desteklenen bir özelliktir (bkz. MultiTenantLoginTests). Kısıt yalnız
    /// self-servis kayıt yoluna özeldir.
    /// </remarks>
    [Fact]
    public async Task Signup_WritesUniquenessReservation()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging();

        await using var db = NewDb(options);
        await CompleteAsync(NewService(db, messaging), messaging, Form());

        await using var verify = NewDb(options);
        var reservation = await verify.TenantSignupReservations.SingleAsync();
        Assert.Equal("sahip@ornek.com", reservation.EmailKey);
        Assert.False(string.IsNullOrWhiteSpace(reservation.PhoneKey));
    }

    /// <summary>
    /// MÜKERRER MESAJI TEK VE GENELDİR — hangi alanın çakıştığı söylenmez.
    /// </summary>
    /// <remarks>
    /// "Telefon kayıtlı" / "işletme adı alınmış" diye ayrı mesajlar dönmek, anonim bir uçtan
    /// "bu kişi ya da işletme sistemde var mı?" sorusunu cevaplanabilir hâle getiriyordu.
    /// İki durumda da AYNI metin dönmeli.
    ///
    /// E-POSTA ARTIK BU KARŞILAŞTIRMAYA GİRMEZ, çünkü daha güçlü korunuyor: kayıtlı bir
    /// e-postayla başlatılan akış hiç REDDEDİLMEZ, aynen sürer — saldırgan için gözlenebilir
    /// fark kalmaz. Gerçek durum yalnız kod doğrulandıktan sonra söylenir
    /// (bkz. <see cref="DuplicateEmail_IsRevealed_AfterEmailVerification"/>).
    /// </remarks>
    [Fact]
    public async Task DuplicateMessages_AreIdentical_AcrossFields()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        await using (var seed = NewDb(options))
        {
            var t = new Tenant("Güzel Salon", "guzel-salon", "Başlangıç", TenantStatus.Active);
            t.SetContact("+90 555 111 22 33", null);
            t.SetPhoneIndex(TestSearchIndex.Create().BuildPhoneKey("+90 555 111 22 33"));
            t.GrantAccess("sahip@ornek.com", UserRole.InstitutionOwner, null, "Sahip");
            seed.Tenants.Add(t);
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb(options);
        var service = NewService(db, NewMessaging());

        var byPhone = await service.StartAsync(Form(tenantName: "Baska Ad Daha", email: "yeni@ornek.com", phone: "0555 111 22 33"));
        var byName = await service.StartAsync(Form(tenantName: "Güzel Salon", email: "bir@ornek.com", phone: "0533 000 00 00"));

        Assert.True(byPhone.IsFailure && byName.IsFailure);
        Assert.Equal(byPhone.Error.Message, byName.Error.Message);
    }

    /// <summary>
    /// KAYITLI E-POSTA, MÜSAİT E-POSTADAN AYIRT EDİLEMEZ.
    ///
    /// Enumerasyon korumasının özü budur: saldırgan iki durumu yan yana koyduğunda yanıtın
    /// aynı olduğunu görmelidir. Aksi hâlde adres listesi deneyerek hangi işletmelerin sistemde
    /// olduğu öğrenilebilirdi.
    /// </summary>
    [Fact]
    public async Task RegisteredEmail_IsIndistinguishable_FromFreeEmail()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        await using (var seed = NewDb(options))
        {
            var t = new Tenant("Mevcut", "mevcut", "Başlangıç", TenantStatus.Active);
            t.GrantAccess("sahip@ornek.com", UserRole.InstitutionOwner, null, "Sahip");
            seed.Tenants.Add(t);
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb(options);
        var service = NewService(db, NewMessaging());

        var kayitli = await service.StartAsync(Form(tenantName: "Bir Ad", email: "sahip@ornek.com", phone: "0532 000 00 00"));
        var musait = await service.StartAsync(Form(tenantName: "Baska Ad", email: "bos@ornek.com", phone: "0533 000 00 00"));

        Assert.Equal(musait.IsSuccess, kayitli.IsSuccess);
        Assert.True(kayitli.IsSuccess);
    }

    /// <summary>
    /// RESEND MALİYET FRENİ: arka arkaya istenen kod bekleme süresine takılır.
    /// </summary>
    /// <remarks>
    /// Her gönderim e-posta/SMS, yani para. Frensiz bir "tekrar gönder" ucu, taslak elinde olan
    /// birinin sınırsız gönderim tetiklemesine izin verirdi; IP/e-posta kovaları saldırganın
    /// değiştirebildiği değerlere bağlı olduğu için tek başına yetmiyor.
    /// </remarks>
    [Fact]
    public async Task Resend_IsRateLimited()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging();

        await using var db = NewDb(options);
        var service = NewService(db, messaging);

        var start = await service.StartAsync(Form());
        // İlk gönderim cooldown saatini başlattı → hemen ardından gelen istek reddedilir.
        var immediate = await service.ResendAsync(start.Value!.SignupId);

        Assert.True(immediate.IsFailure);
        // Yalnız İLK gönderim yapıldı; ikinci bir e-posta çıkmadı.
        await messaging.Received(1).SendEmailAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // ------------------------------------------------------------------ deneme paketi

    /// <summary>
    /// DENEMEDE EN ZAYIF PAKET VERİLMEZ.
    ///
    /// <para>
    /// Deneme sürümünün işi ürünü göstermek. En düşük <c>DisplayOrder</c>'lı paket (Başlangıç)
    /// atanırsa kullanıcı 14 gün boyunca rapor, WhatsApp, adisyon ve çok şubeyi göremez — yani
    /// satın alma kararını etkileyecek her özelliği kapalı bulur. Varsayılan tam pakettir.
    /// </para>
    /// </summary>
    [Fact]
    public async Task TrialPlan_IsTheFullPlan_NotTheWeakestOne()
    {
        var options = NewOptions();
        await using (var seed = NewDb(options))
        {
            seed.SubscriptionPlans.AddRange(
                new SubscriptionPlan("Starter", "Başlangıç", 599m, 1, 3, 300, 200, 0, "excel.customers", null, 1),
                new SubscriptionPlan("Premium", "Premium", 2990m, 6, 25, 8000, 5000, 2500, "excel.customers,reports.finance", null, 3));
            await seed.SaveChangesAsync();
        }

        var messaging = NewMessaging();
        await using var db = NewDb(options);
        await CompleteAsync(NewService(db, messaging), messaging, Form());

        await using var verify = NewDb(options);
        var tenant = await verify.Tenants.IgnoreQueryFilters().Include(t => t.SubscriptionPlan).SingleAsync();
        // Tek paket yoksa en kapsamlı (en yüksek sıradaki) pakete düşülür — en zayıfa DEĞİL.
        Assert.Equal("Premium", tenant.SubscriptionPlan!.PlanKey);
    }

    /// <summary>
    /// TEK PAKET (13 Kas 2026): yapılandırma verilmezse deneme TEK PAKETLE başlar — vitrin sırası
    /// (DisplayOrder 0) en düşük olsa bile.
    /// </summary>
    [Fact]
    public async Task TrialPlan_DefaultsToTheSinglePlan()
    {
        var options = NewOptions();
        await using (var seed = NewDb(options))
        {
            seed.SubscriptionPlans.AddRange(
                new SubscriptionPlan(GuzellikMerkezi.Infrastructure.Persistence.DatabaseBootstrap.SinglePlanKey, "BeautyAsist",
                    1000m, -1, -1, -1, -1, 2500, "excel.customers,reports.finance", null, 0),
                new SubscriptionPlan("Premium", "Premium", 2990m, 6, 25, 8000, 5000, 2500, "reports.finance", null, 3));
            await seed.SaveChangesAsync();
        }

        var messaging = NewMessaging();
        await using var db = NewDb(options);
        await CompleteAsync(NewService(db, messaging), messaging, Form());

        await using var verify = NewDb(options);
        var tenant = await verify.Tenants.IgnoreQueryFilters().Include(t => t.SubscriptionPlan).SingleAsync();
        Assert.Equal("BeautyAsist", tenant.SubscriptionPlan!.PlanKey);
    }

    /// <summary>Yapılandırmayla başka bir paket seçilebilir (kurulumdan kuruluma değişebilir).</summary>
    [Fact]
    public async Task TrialPlan_CanBeOverriddenByConfiguration()
    {
        var options = NewOptions();
        await using (var seed = NewDb(options))
        {
            seed.SubscriptionPlans.AddRange(
                new SubscriptionPlan("Starter", "Başlangıç", 599m, 1, 3, 300, 200, 0, "excel.customers", null, 1),
                new SubscriptionPlan("Premium", "Premium", 2990m, 6, 25, 8000, 5000, 2500, "reports.finance", null, 3));
            await seed.SaveChangesAsync();
        }

        var messaging = NewMessaging();
        await using var db = NewDb(options);
        await CompleteAsync(NewService(db, messaging, trialPlanKey: "Starter"), messaging, Form());

        await using var verify = NewDb(options);
        var tenant = await verify.Tenants.IgnoreQueryFilters().Include(t => t.SubscriptionPlan).SingleAsync();
        Assert.Equal("Starter", tenant.SubscriptionPlan!.PlanKey);
    }

    // ------------------------------------------------------------------ zorunlu alanlar + kanallar

    [Theory]
    [InlineData("", "Ayşe Yılmaz", "a@b.com", "05551112233", "Merkez", "İstanbul")] // işletme adı
    [InlineData("Salon", "Ayşe", "a@b.com", "05551112233", "Merkez", "İstanbul")]   // soyadı eksik
    [InlineData("Salon", "Ayşe Yılmaz", "gecersiz", "05551112233", "Merkez", "İstanbul")] // e-posta
    [InlineData("Salon", "Ayşe Yılmaz", "a@b.com", "123", "Merkez", "İstanbul")]    // telefon
    [InlineData("Salon", "Ayşe Yılmaz", "a@b.com", "05551112233", "", "İstanbul")]  // şube
    [InlineData("Salon", "Ayşe Yılmaz", "a@b.com", "05551112233", "Merkez", "")]    // şehir
    public async Task AllFieldsAreRequired(string name, string owner, string email, string phone, string branch, string city)
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        await using var db = NewDb(options);

        var result = await NewService(db, NewMessaging())
            .StartAsync(new TenantSignupStartRequest(name, owner, email, phone, branch, city));

        Assert.True(result.IsFailure);
        Assert.Equal("Validation", result.Error.Code);
    }

    /// <summary>
    /// WhatsApp kurulu DEĞİLSE ikinci faktör SMS'ten gider — kayıt WhatsApp'a mahkûm değildir
    /// (App Store 3.2.2(v) ile aynı ilke).
    /// </summary>
    [Fact]
    public async Task WithoutWhatsApp_SecondFactorGoesBySms()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging(whatsApp: false, sms: true);

        await using var db = NewDb(options);
        var service = NewService(db, messaging);

        var start = await service.StartAsync(Form());
        var step2 = await service.VerifyEmailAsync(
            new TenantSignupVerifyEmailRequest(start.Value!.SignupId, CodeFromEmail(messaging)));

        Assert.True(step2.IsSuccess);
        Assert.Equal("sms", step2.Value!.Channel);
        await messaging.DidNotReceive().SendWhatsAppAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Kanal yoksa kayıt HİÇ BAŞLAMAZ. "Kod gönderildi" deyip göndermemek, kullanıcıyı üç adım
    /// doldurttuktan sonra çıkışsız bırakırdı.
    /// </summary>
    [Fact]
    public async Task WithoutEmailChannel_SignupIsRefusedUpFront()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        await using var db = NewDb(options);
        var service = NewService(db, NewMessaging(email: false));

        var readiness = await service.GetReadinessAsync();
        Assert.False(readiness.Value!.CanSignup);

        var result = await service.StartAsync(Form());
        Assert.True(result.IsFailure);
    }

    /// <summary>Yanlış kod 5 denemede taslağı düşürür.</summary>
    [Fact]
    public async Task WrongCode_LocksDraftAfterFiveAttempts()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging();
        await using var db = NewDb(options);
        var service = NewService(db, messaging);

        var start = await service.StartAsync(Form());
        for (var i = 0; i < 5; i++)
        {
            var attempt = await service.VerifyEmailAsync(new TenantSignupVerifyEmailRequest(start.Value!.SignupId, "000000"));
            Assert.True(attempt.IsFailure);
        }

        // Taslak düştü: DOĞRU kod bile artık çalışmaz.
        var afterLock = await service.VerifyEmailAsync(
            new TenantSignupVerifyEmailRequest(start.Value!.SignupId, CodeFromEmail(messaging)));
        Assert.True(afterLock.IsFailure);
    }

    /// <summary>Adımlar sırayla: e-posta doğrulanmadan telefon adımına geçilemez.</summary>
    [Fact]
    public async Task CannotSkipEmailVerification()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging();
        await using var db = NewDb(options);
        var service = NewService(db, messaging);

        var start = await service.StartAsync(Form());
        var result = await service.VerifyPhoneAsync(
            new TenantSignupVerifyPhoneRequest(start.Value!.SignupId, CodeFromEmail(messaging)));

        Assert.True(result.IsFailure);
        await using var verify = NewDb(options);
        Assert.Equal(0, await verify.Tenants.IgnoreQueryFilters().CountAsync());
    }

    /// <summary>Yarım kalan kayıt veritabanına HİÇ yazılmaz (kod tüketilmez, ad kilitlenmez).</summary>
    [Fact]
    public async Task AbandonedSignup_WritesNothingToDatabase()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging();
        await using var db = NewDb(options);

        var start = await NewService(db, messaging).StartAsync(Form());
        Assert.True(start.IsSuccess);

        await using var verify = NewDb(options);
        Assert.Equal(0, await verify.Tenants.IgnoreQueryFilters().CountAsync());
        Assert.Equal(0, await verify.TenantUsers.IgnoreQueryFilters().CountAsync());
    }

    // ------------------------------------------------------------------ yardımcı

    private static async Task<string> CompleteAsync(
        TenantSignupService service, IPlatformMessagingService messaging, TenantSignupStartRequest form)
    {
        var start = await service.StartAsync(form);
        Assert.True(start.IsSuccess);
        var step2 = await service.VerifyEmailAsync(
            new TenantSignupVerifyEmailRequest(start.Value!.SignupId, CodeFromEmail(messaging)));
        Assert.True(step2.IsSuccess);
        var method = step2.Value!.Channel == "whatsapp"
            ? nameof(IPlatformMessagingService.SendWhatsAppAsync)
            : nameof(IPlatformMessagingService.SendSmsAsync);
        var done = await service.VerifyPhoneAsync(
            new TenantSignupVerifyPhoneRequest(start.Value.SignupId, CodeFromPhone(messaging, method)));
        Assert.True(done.IsSuccess);
        return done.Value!.TenantCode;
    }

    // ----------------------------------------------------------------- Maydanoz'daki kayıt başvurusu

    private const string ApplicationId = "app_01m7mvaaaaaaaaaaaaaaaaaaaa";

    /// <summary>Tek paket: şube başı 1000 + KDV (yıllık 10000).</summary>
    private static async Task SeedSinglePlanAsync(DbContextOptions<GuzellikDbContext> options)
    {
        await using var db = NewDb(options);
        var plan = new SubscriptionPlan("BeautyAsist", "BeautyAsist", 1000m, -1, -1, -1, -1, 0, yearlyPriceTRY: 10000m);
        plan.SetPricingModel(true, null, null, 10m);
        db.SubscriptionPlans.Add(plan);
        await db.SaveChangesAsync();
    }

    private static ConnectorApplicationStartRequest ApplicationForm(string email = "sahip@ornek.com", string phone = "0555 111 22 33") =>
        new("Güzel Salon", "Ayşe Yılmaz", email, phone, null, "İstanbul");

    private static ConnectorApplicationApproveRequest Approve(string applicationId = ApplicationId, string email = "yeni@ornek.com",
        string phone = "0555 999 88 77", string tenantName = "Işıl Güzellik") =>
        new(applicationId, tenantName, "Işıl Kaya", email, phone, "Alsancak", "İzmir", "Işıl Güzellik Ltd. Şti.", "Konak", "1234567890",
            "https://maydanozasist.com/giris/beauty");

    /// <summary>
    /// Başvuru doğrulaması mevcut kayıt akışının kodlarıyla yapılır ama sonunda KURUM AÇILMAZ; başvuru taslağı
    /// herkese açık uçlarla ilerletilemez (onaysız kurum açılamaz), kayıt taslağı da bağlayıcıyla.
    /// </summary>
    [Fact]
    public async Task Application_VerifiesEmailAndPhone_WithoutOpeningATenant()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging();
        await using var db = NewDb(options);
        var service = NewService(db, messaging);

        var started = await service.StartVerificationAsync(ApplicationForm());
        Assert.True(started.IsSuccess, started.IsFailure ? started.Error.Message : null);
        var id = started.Value!.VerificationId;
        var emailCode = CodeFromEmail(messaging);
        // Başvuru kodunun e-postasında kayıt bağlantısı yok (yeni sekmede boş form açardı); herkese açık kayıtta var.
        Assert.DoesNotContain("beautyasist.example/kayit", (string)messaging.ReceivedCalls().Last(c => c.GetMethodInfo().Name == "SendEmailAsync").GetArguments()[2]!);

        // Herkese açık uç başvuru taslağını tanımaz.
        Assert.Equal("Unauthorized", (await service.VerifyEmailAsync(new TenantSignupVerifyEmailRequest(id, emailCode))).Error.Code);
        Assert.Equal("Unauthorized", (await service.ResendAsync(id)).Error.Code);

        var email = await service.VerifyApplicationEmailAsync(new ConnectorApplicationCodeRequest(id, emailCode));
        Assert.Equal((ConnectorApplicationStepDto.StepPhone, "whatsapp"), (email.Value!.NextStep, email.Value.Channel));
        var phone = await service.VerifyApplicationPhoneAsync(new ConnectorApplicationCodeRequest(id, CodeFromPhone(messaging, nameof(IPlatformMessagingService.SendWhatsAppAsync))));
        Assert.Equal(ConnectorApplicationStepDto.StepDone, phone.Value!.NextStep);
        Assert.Empty(await db.Tenants.IgnoreQueryFilters().ToListAsync());
        Assert.Equal("Unauthorized", (await service.VerifyApplicationPhoneAsync(new ConnectorApplicationCodeRequest(id, "123456"))).Error.Code);

        // Bağlayıcı da kayıt taslağını tanımaz; yeniden gönderme başvuru taslağında freni uygular.
        var signup = await service.StartAsync(Form(email: "baska@ornek.com", phone: "0555 444 55 66"));
        Assert.Contains("beautyasist.example/kayit", (string)messaging.ReceivedCalls().Last(c => c.GetMethodInfo().Name == "SendEmailAsync").GetArguments()[2]!);
        Assert.Equal("Unauthorized", (await service.VerifyApplicationEmailAsync(new ConnectorApplicationCodeRequest(signup.Value!.SignupId, CodeFromEmail(messaging)))).Error.Code);
        var other = await service.StartVerificationAsync(ApplicationForm(email: "ucuncu@ornek.com", phone: "0555 777 88 99"));
        Assert.Contains("saniye", (await service.ResendApplicationCodeAsync(new ConnectorApplicationResendRequest(other.Value!.VerificationId))).Error.Message);
        Assert.Equal("Unauthorized", (await service.ResendApplicationCodeAsync(new ConnectorApplicationResendRequest(signup.Value.SignupId))).Error.Code);
        Assert.Equal("Unauthorized", (await service.VerifyApplicationEmailAsync(new ConnectorApplicationCodeRequest(other.Value.VerificationId, "000000"))).Error.Code);
        Assert.True((await service.ReadinessAsync()).Value!.CanSignup);
    }

    [Fact]
    public async Task Application_EmailOnly_AndARegisteredEmailIsToldOnlyAfterTheCode()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging();
        await using var db = NewDb(options);
        var service = NewService(db, messaging, requirePhoneVerification: false);

        var started = await service.StartVerificationAsync(ApplicationForm());
        var done = await service.VerifyApplicationEmailAsync(new ConnectorApplicationCodeRequest(started.Value!.VerificationId, CodeFromEmail(messaging)));
        Assert.Equal(ConnectorApplicationStepDto.StepDone, done.Value!.NextStep);

        // Kayıtlı e-posta: 1. adım aynen geçer (enumerasyon freni), kod doğrulanınca söylenir.
        await SeedSinglePlanAsync(options);
        Assert.True((await service.ApproveAsync(Approve(email: "sahip@ornek.com"))).IsSuccess);
        var again = await service.StartVerificationAsync(ApplicationForm(phone: "0555 222 33 44"));
        Assert.True(again.IsSuccess);
        var taken = await service.VerifyApplicationEmailAsync(new ConnectorApplicationCodeRequest(again.Value!.VerificationId, CodeFromEmail(messaging)));
        Assert.Contains("zaten bir BeautyAsist hesabınız var", taken.Error.Message);
        Assert.Equal("Validation", (await service.StartVerificationAsync(ApplicationForm(email: "eposta"))).Error.Code);
    }

    [Fact]
    public async Task Application_PhoneCodeFailure_KeepsTheEmailStep()
    {
        var options = NewOptions();
        await SeedPlanAsync(options);
        var messaging = NewMessaging(whatsApp: false, sms: true);
        messaging.SendSmsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new MessagingTestResult(false, false, null, "kapalı"));
        await using var db = NewDb(options);
        var service = NewService(db, messaging);
        var started = await service.StartVerificationAsync(ApplicationForm());
        var failed = await service.VerifyApplicationEmailAsync(new ConnectorApplicationCodeRequest(started.Value!.VerificationId, CodeFromEmail(messaging)));
        Assert.Contains("gönderilemedi", failed.Error.Message);
    }

    /// <summary>
    /// Maydanoz onayı kurumu açar: deneme (sayaç ilk girişte), vergi bilgileri, parolasız e-posta. Aynı başvuru
    /// ikinci kez onaylanırsa aynı kurum döner.
    /// </summary>
    [Fact]
    public async Task Approve_OpensATrialTenantOnce_WithoutAPassword()
    {
        var options = NewOptions();
        await SeedSinglePlanAsync(options);
        var messaging = NewMessaging();

        await using (var db = NewDb(options))
        {
            var created = await NewService(db, messaging).ApproveAsync(Approve());
            Assert.True(created.IsSuccess, created.IsFailure ? created.Error.Message : null);
            Assert.Equal((true, true, "https://maydanozasist.com/giris/beauty"), (created.Value!.Created, created.Value.EmailSent, created.Value.LoginUrl));

            var again = await NewService(db, messaging).ApproveAsync(Approve() with { LoginUrl = "http://kotu.example" });
            Assert.Equal((false, created.Value.TenantId, created.Value.Code), (again.Value!.Created, again.Value.TenantId, again.Value.Code));
            Assert.Equal("https://beautyasist.example/login", again.Value.LoginUrl);
        }

        await using (var check = NewDb(options))
        {
            var tenant = await check.Tenants.IgnoreQueryFilters().Include(t => t.Branches).SingleAsync();
            Assert.Equal((TenantStatus.Trial, (DateTime?)null, "1234567890", "Konak", "Işıl Güzellik Ltd. Şti."),
                (tenant.Status, tenant.TrialEndsAtUtc, tenant.TaxNumber, tenant.TaxOffice, tenant.LegalName));
            Assert.Equal(("Alsancak", "İzmir"), (Assert.Single(tenant.Branches).Name, tenant.Branches.Single().City));
            var owner = await check.TenantUsers.IgnoreQueryFilters().SingleAsync();
            Assert.Equal(("yeni@ornek.com", UserRole.InstitutionOwner, true), (owner.Email, owner.Role, owner.MustChangePassword));
        }

        var body = (string)messaging.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "SendEmailAsync").GetArguments()[2]!;
        Assert.Contains("Şifremi unuttum", body);
        Assert.Contains("14 günlük ücretsiz deneme", body);
        Assert.Contains("https://maydanozasist.com/giris/beauty", body);
        Assert.Contains("HESABINIZ AÇILDI", body);
        Assert.Contains("İLK GİRİŞ NASIL YAPILIR?", body);
        Assert.Contains("href=\"https://maydanozasist.com/giris/beauty\"", body);
        // Salon sahibine panel girişi + uygulamalar sayfası bağlantısı (7 Ara 2026).
        Assert.Contains("href=\"https://beautyasist.com/uygulamalar\"", body);
    }

    [Fact]
    public async Task Approve_RefusesDuplicatesBadInputAndMissingPlan()
    {
        var options = NewOptions();
        var messaging = NewMessaging();
        await using (var db = NewDb(options))
        {
            Assert.Equal("Conflict", (await NewService(db, messaging).ApproveAsync(Approve())).Error.Code);
        }

        await SeedSinglePlanAsync(options);
        await using var check = NewDb(options);
        var service = NewService(check, messaging);
        Assert.True((await service.ApproveAsync(Approve())).IsSuccess);
        Assert.Equal("Conflict", (await service.ApproveAsync(Approve(applicationId: "app_01m7mvbbbbbbbbbbbbbbbbbbbb", phone: "0555 000 11 22", tenantName: "Başka"))).Error.Code);
        Assert.Equal("Conflict", (await service.ApproveAsync(Approve(applicationId: "app_01m7mvcccccccccccccccccccc", email: "c@ornek.com", tenantName: "Üçüncü"))).Error.Code);
        Assert.Equal("Validation", (await service.ApproveAsync(Approve(applicationId: "basvuru"))).Error.Code);
        Assert.Equal("Validation", (await service.ApproveAsync(Approve(applicationId: "app_01m7mvdddddddddddddddddddd", email: "eposta", phone: "0555 000 55 66", tenantName: "Beşinci"))).Error.Code);
        Assert.Single(await check.Tenants.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task Notify_SendsTheReceivedAndRejectedEmails()
    {
        var options = NewOptions();
        var messaging = NewMessaging();
        await using var db = NewDb(options);
        var service = NewService(db, messaging);
        ConnectorApplicationNotifyRequest Notice(string kind, string? reason = null, string? link = null) =>
            new(kind, ApplicationId, "sahip@ornek.com", "Ayşe Yılmaz", "Güzel Salon", reason, link);

        Assert.True((await service.NotifyAsync(Notice("received"))).Value!.Sent);
        Assert.True((await service.NotifyAsync(Notice("rejected", "Vergi levhası okunmuyor.", "https://maydanozasist.com/kayit/beauty"))).Value!.Sent);
        Assert.True((await service.NotifyAsync(Notice("rejected", "Kimlik eksik.", "javascript:alert(1)"))).Value!.Sent);
        var bodies = messaging.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "SendEmailAsync").Select(c => (string)c.GetArguments()[2]!).ToList();
        Assert.Contains("14 gün ücretsiz", bodies[0]);
        Assert.Contains("Vergi levhası okunmuyor.", bodies[1]);
        Assert.Contains("https://maydanozasist.com/kayit/beauty", bodies[1]);
        Assert.DoesNotContain("javascript", bodies[2]);
        // Şık şablon (18 Kas 2026): doğrulama e-postasıyla aynı görsel dil, görsel yok.
        Assert.All(bodies, b => Assert.DoesNotContain("<img", b, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("BAŞVURUNUZ ALINDI", bodies[0]);
        Assert.Contains("İnceleniyor", bodies[0]);
        Assert.Contains("<b>Gerekçe:</b> Vergi levhası okunmuyor.", bodies[1]);
        Assert.Contains("Yeniden başvur", bodies[1]);
        Assert.DoesNotContain("Yeniden başvur", bodies[2]);

        Assert.Equal("Validation", (await service.NotifyAsync(Notice("rejected"))).Error.Code);
        Assert.Equal("Validation", (await service.NotifyAsync(Notice("approved"))).Error.Code);
        Assert.Equal("Validation", (await service.NotifyAsync(Notice("received") with { Email = "eposta" })).Error.Code);
        Assert.Equal("Validation", (await service.NotifyAsync(Notice("received") with { ApplicationId = "x" })).Error.Code);
        Assert.Equal("Validation", (await service.NotifyAsync(Notice("received") with { OwnerName = " " })).Error.Code);
    }

    [Fact]
    public void UseIdentity_IsOnlyForANewTenant()
    {
        var tenant = new Tenant("Salon", "salon", "BeautyAsist");
        Assert.Throws<DomainException>(() => tenant.UseIdentity(Guid.Empty));
        tenant.AddBranch("Merkez", "İzmir", isDefault: true);
        Assert.Throws<DomainException>(() => tenant.UseIdentity(Guid.NewGuid()));
    }
}
