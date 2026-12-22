using GuzellikMerkezi.Application.Abstractions;
using GuzellikMerkezi.Application.Features.Adisyonlar;
using GuzellikMerkezi.Application.Features.AppNotifications;
using GuzellikMerkezi.Application.Features.Appointments;
using GuzellikMerkezi.Application.Features.Auth;
using GuzellikMerkezi.Application.Features.AuditLogs;
using GuzellikMerkezi.Application.Features.Branches;
using GuzellikMerkezi.Application.Features.Campaigns;
using GuzellikMerkezi.Application.Features.CashFlow;
using GuzellikMerkezi.Application.Features.Commissions;
using GuzellikMerkezi.Application.Features.Consultations;
using GuzellikMerkezi.Application.Features.Customers;
using GuzellikMerkezi.Application.Features.DataImport;
using GuzellikMerkezi.Application.Features.CustomerAccounts;
using GuzellikMerkezi.Application.Features.CustomerPortal;
using GuzellikMerkezi.Application.Features.Expenses;
using GuzellikMerkezi.Application.Features.Features;
using GuzellikMerkezi.Application.Features.CashClosing;
using GuzellikMerkezi.Application.Features.GiftCards;
using GuzellikMerkezi.Application.Features.Waitlist;
using GuzellikMerkezi.Application.Features.Loyalty;
using GuzellikMerkezi.Application.Features.PendingOperations;
using GuzellikMerkezi.Application.Features.PlatformMessaging;
using GuzellikMerkezi.Application.Features.Ratings;
using GuzellikMerkezi.Application.Features.Reports;
using GuzellikMerkezi.Application.Features.Schedule;
using GuzellikMerkezi.Application.Features.ServiceCatalog;
using GuzellikMerkezi.Application.Features.Notifications;
using GuzellikMerkezi.Application.Features.ServicePackages;
using GuzellikMerkezi.Application.Features.Staff;
using GuzellikMerkezi.Application.Features.Stock;
using GuzellikMerkezi.Application.Features.SubscriptionPlans;
using GuzellikMerkezi.Application.Features.Tenants;
using GuzellikMerkezi.Application.Features.TreatmentPhotos;
using GuzellikMerkezi.Application.Features.Consents;
using GuzellikMerkezi.Application.Features.Usage;
using GuzellikMerkezi.Application.Features.WhatsApp;
using GuzellikMerkezi.Infrastructure.Background;
using GuzellikMerkezi.Infrastructure.Multitenancy;
using GuzellikMerkezi.Infrastructure.Persistence;
using GuzellikMerkezi.Infrastructure.Push;
using GuzellikMerkezi.Infrastructure.Security;
using GuzellikMerkezi.Infrastructure.Services;
using GuzellikMerkezi.Infrastructure.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;

namespace GuzellikMerkezi.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMemoryCache(); // feature-set gating önbelleği (hot read path) için

        // ════════════════════════════════════════════════════════════════════════════════════
        // OTP / CHALLENGE DURUM DEPOSU.
        //
        // Doğrulama kodları, panel giriş challenge'ı, kurum kayıt taslağı ve hız sınırı sayaçları
        // process belleğinde tutuluyordu: her yeniden başlatma (deploy dahil) o an geçerli TÜM
        // kodları düşürüyor, kullanıcı doğru kodu girip "süresi doldu" cevabı alıyordu.
        //
        // Redis:ConnectionString VERİLİRSE durum process dışına taşınır — yeniden başlatma
        // kodları düşürmez ve çok instance'a geçildiğinde kodu üreten ile doğrulayan instance
        // aynı olmak zorunda kalmaz. Verilmezse davranış eskisiyle AYNIdır (tek instance).
        //
        // Bağlantı kurulamazsa AÇILIŞTA PATLAMAK YERİNE belleğe düşülür: Redis'in geçici
        // erişilemezliği tüm girişleri durduran bir arızaya dönüşmemeli.
        // ════════════════════════════════════════════════════════════════════════════════════
        var otpRedis = configuration["Redis:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(otpRedis))
        {
            services.AddSingleton<Application.Abstractions.IOtpStateStore>(sp =>
            {
                var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>();
                try
                {
                    var mux = StackExchange.Redis.ConnectionMultiplexer.Connect(otpRedis!);
                    return new Services.RedisOtpStateStore(
                        mux,
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Services.RedisOtpStateStore>>(),
                        configuration["Redis:OtpKeyPrefix"]);
                }
                catch (Exception ex)
                {
                    Microsoft.Extensions.Logging.LoggerExtensions.LogError(logger.CreateLogger("OtpStateStore"), ex,
                        "Redis'e bağlanılamadı; OTP durumu process belleğinde tutulacak. " +
                        "Yeniden başlatma bekleyen kodları düşürür.");
                    return new Services.MemoryOtpStateStore(
                        sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>());
                }
            });
        }
        else
        {
            services.AddSingleton<Application.Abstractions.IOtpStateStore, Services.MemoryOtpStateStore>();
        }
        services.AddScoped<ITenantContext, TenantContext>();
        services.AddSingleton<IDateTimeProvider, SystemDateTimeProvider>();
        services.AddScoped<IPasswordHasher, PasswordHasher>();
        services.AddScoped<ITokenService, JwtTokenService>();
        services.AddScoped<IAuditLogger, AuditLogger>();
        services.AddScoped<IAuditActivityScope, AuditActivityScope>();
        // Field-level encryption singleton — yalnızca ham anahtarı tutar (ucuz), thread-safe.
        // AesGcm thread-safe olmadığından örneği paylaşmaz, çağrı başına yerel olarak oluşturur.
        services.AddSingleton<IEncryptionService, AesGcmEncryptionService>();
        // Şifreli alanlarda arama: blind index (HMAC). Yalnızca türetilmiş anahtarı tutar → singleton.
        services.AddSingleton<ISearchIndexService, HmacSearchIndexService>();

        services.AddDbContext<GuzellikDbContext>(options =>
        {
            var useInMemory = (bool.TryParse(configuration["Database:UseInMemory"], out var inMemoryEnabled) && inMemoryEnabled)
                || string.Equals(configuration["Database:Provider"], "InMemory", StringComparison.OrdinalIgnoreCase);

            if (useInMemory)
            {
                var databaseName = configuration["Database:Name"] ?? "GuzellikMerkeziDev";
                options
                    .UseInMemoryDatabase(databaseName)
                    .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning));
                return;
            }

            var connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? "server=localhost;port=3306;database=guzellik_merkezi_dev;user=root;password=change-me;";
            // Bağlantı karakter seti utf8mb4 olmalı; sunucu varsayılanı utf8mb3/latin1 ise Türkçe
            // harfler sessizce kayboluyordu (bkz. MySqlConnectionStrings).
            options.UseMySQL(MySqlConnectionStrings.EnsureUtf8Mb4(connectionString));
        });

        services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<GuzellikDbContext>());
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<ITenantService, TenantService>();
        services.AddScoped<GuzellikMerkezi.Application.Features.Connector.IConnectorQueries, ConnectorQueries>();
        services.AddScoped<GuzellikMerkezi.Application.Features.Connector.IConnectorCheckouts, ConnectorCheckouts>();
        services.AddScoped<GuzellikMerkezi.Application.Features.Billing.IInvoicePaymentService, InvoicePaymentService>();
        // Self-servis kurum kaydı (14 gün deneme). Taslakları IMemoryCache'te tutar — tek örnek
        // kurulum varsayımı CustomerOtpService ile aynı (bkz. servisin sınıf notu).
        services.AddScoped<TenantSignupService>();
        services.AddScoped<Application.Features.TenantSignup.ITenantSignupService>(sp => sp.GetRequiredService<TenantSignupService>());
        // Maydanoz'daki kayıt başvurusu (imzalı bağlayıcı): aynı servis, aynı kod/mükerrer/rezervasyon kuralları.
        services.AddScoped<GuzellikMerkezi.Application.Features.Connector.IConnectorApplications>(sp => sp.GetRequiredService<TenantSignupService>());
        // "Hesabımı sil" — kurum (bekleme süreli) ve müşteri (anında anonimleştirme).
        services.AddScoped<Application.Features.AccountDeletion.IAccountDeletionService, AccountDeletionService>();
        // Destek talepleri — tanıtım sayfası formu + panel + platform kuyruğu.
        services.AddScoped<Application.Features.Support.ISupportService, SupportService>();
        services.AddScoped<IBranchService, BranchService>();
        services.AddScoped<ICustomerService, CustomerService>();
        services.AddScoped<IDataImportService, DataImportService>();
        services.AddScoped<ICustomerPortalService, CustomerPortalService>();
        services.AddScoped<IStaffService, StaffService>();
        services.AddScoped<IServiceCatalogService, ServiceCatalogService>();
        services.AddScoped<ICustomServiceCategoryService, CustomServiceCategoryService>();
        services.AddScoped<IServicePackageService, ServicePackageService>();
        services.AddScoped<IAdisyonEffectsReversal, AdisyonEffectsReversal>();
        services.AddScoped<ICustomerAccountService, CustomerAccountService>();
        services.AddScoped<IAdisyonService, AdisyonService>();
        services.AddScoped<ICommissionService, CommissionService>();
        services.AddScoped<IScheduleService, ScheduleService>();
        services.AddScoped<ICampaignService, CampaignService>();
        services.AddScoped<IGiftCardService, GiftCardService>();
        services.AddScoped<IWaitlistService, WaitlistService>();
        services.AddScoped<ICashClosingService, CashClosingService>();
        services.AddScoped<ILoyaltyService, LoyaltyService>();
        services.AddScoped<IExpenseService, ExpenseService>();
        services.AddScoped<ICustomExpenseCategoryService, CustomExpenseCategoryService>();
        services.AddScoped<ICashFlowService, CashFlowService>();
        services.AddScoped<IReportsService, ReportsService>();
        services.AddScoped<IStockService, StockService>();
        services.AddScoped<IApprovalDispatcher, ApprovalDispatcher>();
        // Onay replay'i isteği AÇAN personelin kapsamıyla çalışır (onaylayanın yetkisiyle değil).
        services.AddScoped<IApprovalRequesterScope, ApprovalRequesterScope>();
        services.AddScoped<IPendingOperationService, PendingOperationService>();
        services.AddScoped<INotificationService, NotificationService>();
        // Tek yönlü linkli SMS'ler (puanlama, bekleme listesi, KVKK linki, hediye çeki) — gönderimi
        // NotificationService.SendSystemSmsAsync'e bırakır (kota/kredi protokolü orada).
        services.AddScoped<ICustomerSmsService, CustomerSmsService>();
        // Kurumun kendi SMS hesabı (Verimor/Netgsm): bağla → test SMS'iyle doğrula → SMS'ler o hesaptan gider.
        services.AddScoped<ITenantSmsConnectionService, TenantSmsConnectionService>();
        services.AddScoped<ISubscriptionPlanService, SubscriptionPlanService>();
        services.AddScoped<IUsageService, UsageService>();
        services.AddScoped<IFeatureService, FeatureService>();
        services.AddScoped<IAuditLogService, AuditLogService>();
        services.AddScoped<Application.Features.Devices.IDeviceService, DeviceService>();
        services.AddScoped<Application.Features.Security.ISecurityService, SecurityService>();
        services.AddScoped<Application.Features.PlatformOps.IPlatformOpsService, PlatformOpsService>();
        services.AddScoped<Application.Features.PlatformOps.IDatabaseMonitor, DatabaseMonitor>();

        // Kalıcı (DB-outbox) iş kuyruğu: kayıp toleransı olmayan arka plan işleri buradan akar.
        // RabbitMQ açıksa iş sinyali broker'a da gider (anında işleme); kapalıysa no-op → salt poller.
        if (configuration.GetValue<bool>("RabbitMq:Enabled"))
            services.AddSingleton<Background.IJobSignalPublisher, Background.RabbitMqJobSignalPublisher>();
        else
            services.AddSingleton<Background.IJobSignalPublisher, Background.NoopJobSignalPublisher>();
        services.AddScoped<IDurableJobQueue, Background.DurableJobQueue>();
        services.AddScoped<IDurableJobHandler, Background.WaitlistOfferJobHandler>();
        services.AddScoped<IDurableJobHandler, Background.WaitlistActivatedJobHandler>();
        services.AddScoped<IDurableJobHandler, Background.PushSendJobHandler>();
        services.AddScoped<IDurableJobHandler, Background.RatingLinkJobHandler>();
        services.AddScoped<IDurableJobHandler, Background.KvkkConsentJobHandler>();
        services.AddScoped<IDurableJobHandler, Background.SubscriptionRenewalJobHandler>();
        services.AddScoped<IDurableJobHandler, Background.ChatwootRelayJobHandler>();
        services.AddScoped<IAppointmentService, AppointmentService>();
        services.AddScoped<IRatingService, RatingService>();
        services.AddScoped<Application.Features.PublicSalons.IPublicSalonService, PublicSalonService>();
        services.AddScoped<Application.Features.PublicSalons.ITenantProfileService, TenantProfileService>();
        services.AddScoped<Application.Features.PublicSalons.IKvkkDocumentService, KvkkDocumentService>();
        services.AddScoped<ITreatmentPhotoService, TreatmentPhotoService>();
        services.AddScoped<IConsentService, ConsentService>();
        services.AddScoped<IConsultationService, ConsultationService>();
        services.AddScoped<IWhatsAppService, WhatsAppService>();
        services.AddScoped<Application.Features.WhatsApp.IWhatsAppTemplateService, WhatsAppTemplateService>();
        services.AddScoped<Application.Features.WhatsApp.IWhatsAppBillingService, WhatsAppBillingService>();
        // Dış gönderim HttpClient'ları Polly standart dayanıklılık boru hattıyla sarılır
        // (retry + timeout + circuit breaker + rate limiter) → tek deneme yerine geçici hatalara dayanıklı.
        services.AddHttpClient("WhatsApp").DisableRedirects().AddStandardResilienceHandler();
        // Olaylar önce BeautyAsist'e: Meta olayının Chatwoot'a ham iletimi. Dayanıklılık hattı YOK — istek yolunda
        // kısa zaman aşımıyla bir kez denenir, yeniden deneme kalıcı kuyruğun işidir. Günlük susturulur: her olay
        // (durumlar dahil) satır yazardı; hatalar iletim sınıfı kendi kısa satırıyla yazar.
        services.AddScoped<Application.Features.WhatsApp.IWhatsAppEventRelay, ChatwootEventRelay>();
        services.AddHttpClient(ChatwootEventRelay.HttpClientName).DisableRedirects().RemoveAllLoggers();
        services.AddScoped<IPlatformMessagingService, PlatformMessagingService>();
        // SMS istemcisi: URL LOGLANMAZ.
        //
        // Netgsm'in `/sms/send/get` ucu sağlayıcı protokolü gereği GET'tir ve kullanıcı adı,
        // parola, alıcı numarası ile mesaj gövdesi SORGU DİZESİNDE gider. HttpClient'ın
        // varsayılan günlüğü her isteğin URI'sini yazdığı için bu değerler uygulama loglarına
        // düşüyordu. Günlük burada susturulur; sağlayıcının GET zorunluluğu kod tarafından
        // değiştirilemez, ama BİZİM tuttuğumuz kayıtlara sızmaz.
        // RemoveAllLoggers() YALNIZ bu istemciyi susturur; diğer HTTP istemcilerinin günlüğü
        // yerinde kalır (genel bir filtre kaldırmak tüm uygulamanın istek günlüğünü söndürürdü).
        services.AddHttpClient("Sms")
            .DisableRedirects()
            .RemoveAllLoggers()
            .AddStandardResilienceHandler();

        // Uygulama-içi bildirim (push + feed) + FCM göndericisi (yapılandırma yoksa simülasyon).
        services.AddScoped<IAppNotificationService, AppNotificationService>();
        services.AddSingleton<IPushSender, FcmPushSender>();
        services.AddHttpClient("Fcm").DisableRedirects().AddStandardResilienceHandler();

        // Abonelik ödemesi (iyzico / simülasyon). Sağlayıcı ve anahtarlar platform ayarlarından
        // çalışma anında çözülür → anahtar değişince yeniden başlatma gerekmez.
        services.AddHttpClient("Iyzico").DisableRedirects().AddStandardResilienceHandler();

        // Yapay zekâ (Maydi) — OpenAI uyumlu tek istemci; sağlayıcı ayarları "Llm:{Sağlayıcı}" bölümünde,
        // anahtar YALNIZ user-secrets / ortam değişkeninde (Llm__OpenRouter__ApiKey). Standart dayanıklılık
        // boru hattı EKLENMEZ: istemci Retry-After'a uyan kendi yeniden denemesini ve çağrı başına zaman
        // aşımını yönetir; üstüne ikinci bir retry/timeout aynı ücretli çağrıyı iki kez ödetirdi.
        services.AddSingleton<ILlmUsageRecorder, Services.Llm.LlmUsageRecorder>();
        services.AddHttpClient<ILlmClient, Services.Llm.OpenAiCompatibleLlmClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .DisableRedirects();
        // Maydi yardım katmanı: yapay zekâ ile makale seçimi (anahtar yoksa kapalı) + katalog/anahtar kelime.
        services.AddScoped<Application.Features.Assistant.IAssistantHelpMatcher, Services.Assistant.AssistantHelpMatcher>();
        services.AddScoped<Application.Features.Assistant.IAssistantHelpService, Services.Assistant.AssistantHelpService>();
        services.AddScoped<Services.Assistant.AssistantEntityFinder>();
        services.AddScoped<Application.Features.Assistant.IAssistantService, Services.Assistant.AssistantService>();
        services.AddScoped<Application.Features.Assistant.IAssistantStatsService, Services.Assistant.AssistantStatsService>();
        services.AddScoped<Services.Assistant.AssistantDataRetention>();
        services.AddScoped<Application.Features.Assistant.IAssistantLogService, Services.Assistant.AssistantLogService>();
        services.AddScoped<Application.Features.Billing.IPaymentGatewayResolver, Payments.PaymentGatewayResolver>();
        services.AddScoped<Application.Features.Billing.IBillingService, Services.BillingService>();

        // Süreç-içi arka plan iş kuyruğu (yavaş dış gönderimleri request-path dışına taşır).
        services.AddSingleton<IBackgroundTaskQueue>(_ => new BackgroundTaskQueue(capacity: 1000));
        return services;
    }

    /// <summary>
    /// YÖNLENDİRME TAKİBİNİ KAPATIR (SSRF allowlist'inin kaçağını tıkar).
    ///
    /// <para>
    /// SOMUT AÇIK: <c>OutboundEndpointGuard</c> yalnız İLK adresi doğruluyor. <c>HttpClient</c>
    /// varsayılan olarak yönlendirmeleri kendiliğinden izlediği için, allowlist'teki host bir
    /// <c>302</c> ile başka bir hedefe (iç ağ, bulut metadata ucu) yönlendirdiğinde istek oraya
    /// gidiyor ve doğrulama BİR DAHA çalışmıyordu. Yani allowlist yalnız ilk sıçramayı bağlıyordu.
    /// </para>
    /// <para>
    /// Bu uçların hiçbiri meşru akışta yönlendirme kullanmaz (ödeme/SMS/push API'leri doğrudan
    /// yanıt döner), dolayısıyla kapatmanın işlevsel bedeli yok. Yönlendirme gelirse istek
    /// başarısız olur — sessizce başka bir yere gitmesindense görünür biçimde düşmesi doğrudur.
    /// </para>
    /// </summary>
    private static IHttpClientBuilder DisableRedirects(this IHttpClientBuilder builder) =>
        builder.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
}
