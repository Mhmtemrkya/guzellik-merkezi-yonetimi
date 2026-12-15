using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GuzellikMerkezi.Application.Abstractions;
using GuzellikMerkezi.Application.Features.AppNotifications;
using GuzellikMerkezi.Application.Features.Appointments;
using GuzellikMerkezi.Application.Features.PublicSalons;
using GuzellikMerkezi.Application.Features.Waitlist;
using GuzellikMerkezi.Application.Features.WhatsApp;
using GuzellikMerkezi.Domain.Entities;
using GuzellikMerkezi.Domain.Enums;
using GuzellikMerkezi.Infrastructure.Persistence;
using GuzellikMerkezi.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace GuzellikMerkezi.Tests.Infrastructure;

/// <summary>
/// DÜĞMELİ YANITLAR VE "HANGİ MESAJA VERİLDİ" (DoctorAsist 5b adım 2a'nın aktarımı): şablon düğmesi ve etkileşimli
/// yanıtların okunması, <c>context.id</c> ile kesin eşleşme ve kimlik bilinmiyorsa "son giden mesaj" yedeğine
/// DÜŞÜLMEMESİ (aynı numarayı paylaşan DoctorAsist'in düğmesi BeautyAsist randevusunu iptal etmesin).
/// </summary>
public sealed class WhatsAppReplyTargetTests
{
    // ==================== 1) GELEN MESAJIN OKUNMASI (saf) ====================

    private static WhatsAppInbound? Read(string json)
    {
        using var document = JsonDocument.Parse(json);
        return WhatsAppInboundContent.Read(document.RootElement);
    }

    [Fact]
    public void TextButtonAndInteractiveReplies_AreRead_WithTheirContext()
    {
        Assert.Equal(new WhatsAppInbound("EVET", null), Read("""{"type":"text","text":{"body":"EVET"}}"""));
        Assert.Equal(new WhatsAppInbound("Geleceğim", "wamid.HATIRLATMA"),
            Read("""{"type":"button","button":{"payload":"Geleceğim","text":"Geleceğim"},"context":{"from":"908502428425","id":"wamid.HATIRLATMA"}}"""));
        Assert.Equal("Ertele", Read("""{"type":"button","button":{"payload":"Ertele"}}""")?.Text);
        Assert.Equal(new WhatsAppInbound("Evet", "wamid.SORU"),
            Read("""{"type":"interactive","interactive":{"type":"button_reply","button_reply":{"id":"e","title":"Evet"}},"context":{"id":"wamid.SORU"}}"""));
        Assert.Equal(new WhatsAppInbound("Cum 19 Ara 15:30", "wamid.LISTE"),
            Read("""{"type":"interactive","interactive":{"type":"list_reply","list_reply":{"id":"s1","title":"Cum 19 Ara 15:30"}},"context":{"id":"wamid.LISTE"}}"""));
    }

    [Fact]
    public void NonReplyMessages_AndMalformedFields_AreNotRead()
    {
        Assert.Null(Read("""{"type":"image","image":{"id":"1"}}"""));
        Assert.Null(Read("""{"type":"reaction","reaction":{"message_id":"wamid.X","emoji":"👍"}}"""));
        Assert.Null(Read("""{"type":"interactive","interactive":{"type":"nfm_reply","nfm_reply":{"response_json":"{}"}}}"""));
        Assert.Null(Read("""{"type":"text","text":{"body":42}}"""));
        Assert.Null(Read("""{"text":{"body":"EVET"}}"""));
        Assert.Null(Read("""[]"""));
        Assert.Null(Read("""{"type":"text","text":{"body":"EVET"},"context":{"id":7}}""")?.ReplyToProviderId);
        Assert.Null(Read("""{"type":"text","text":{"body":"EVET"},"context":{"id":" "}}""")?.ReplyToProviderId);
        Assert.Null(Read("""{"type":"text","text":{"body":"EVET"},"context":{"forwarded":true}}""")?.ReplyToProviderId);
    }

    /// <summary>Müşteri kendi mesajını alıntıladıysa bu, işletmenin bir mesajına yanıt değildir: düz metin gibi okunur.</summary>
    [Fact]
    public void QuotingOnesOwnMessage_IsNotAReplyToTheBusiness()
    {
        Assert.Equal(new WhatsAppInbound("EVET", "wamid.ISLETME"),
            Read("""{"from":"905306480225","type":"text","text":{"body":"EVET"},"context":{"from":"908502428425","id":"wamid.ISLETME"}}"""));
        Assert.Equal(new WhatsAppInbound("EVET", null),
            Read("""{"from":"905306480225","type":"text","text":{"body":"EVET"},"context":{"from":"905306480225","id":"wamid.KENDI"}}"""));
        Assert.Equal(new WhatsAppInbound("EVET", null),
            Read("""{"from_user_id":"TR.1234567890123456","type":"text","text":{"body":"EVET"},"context":{"from_user_id":"TR.1234567890123456","id":"wamid.KENDI"}}"""));
    }

    /// <summary>
    /// Gerçek yapıda mesaj kimliği: kapsam (telefon ya da kullanıcı kimliği) + mesaj anahtarı. Kapsam türü ve yön
    /// baytları biçime göre değişir (gönderilen/telefon 0x02, 0x11; gelen/kullanıcı kimliği 0x14, 0x12).
    /// </summary>
    private static string Wamid(string scope, string token, byte scopeKind = 0x02, byte direction = 0x11) => "wamid." + Convert.ToBase64String(
        [0x1C, 0x18, (byte)scope.Length, .. Encoding.ASCII.GetBytes(scope), 0x15, scopeKind, 0x00,
         direction, 0x18, (byte)token.Length, .. Encoding.ASCII.GetBytes(token), 0x00]);

    /// <summary>Aynı mesajın telefon ve kullanıcı kimliği (BSUID) kapsamlı kimlikleri aynı anahtarı taşır.</summary>
    [Fact]
    public void MessageToken_IsTheSameInBothIdForms_AndNullWhenUnreadable()
    {
        const string token = "5F425A74F13033492A";
        Assert.Equal("wamid.HBgLMTY0NjcwNDM1OTUVAgARGBI1RjQyNUE3NEYxMzAzMzQ5MkEA", Wamid("16467043595", token)); // Meta belgesindeki örnek
        Assert.Equal(token, WhatsAppInboundContent.MessageToken(Wamid("905306480225", token)));
        Assert.Equal(token, WhatsAppInboundContent.MessageToken(Wamid("905306480225", token.ToLowerInvariant())));
        Assert.Equal(token, WhatsAppInboundContent.MessageToken(Wamid("TR.1234567890123456", token, scopeKind: 0x14, direction: 0x12)));
        // Kullanıcı kimliğindeki uzun rakam dizisi anahtar sanılmaz.
        Assert.Equal(token, WhatsAppInboundContent.MessageToken(Wamid("TR.13491208655302741918", token)));
        Assert.Equal(new string('A', 32), WhatsAppInboundContent.MessageToken(Wamid("905306480225", new string('A', 32))));

        Assert.Null(WhatsAppInboundContent.MessageToken(null));
        Assert.Null(WhatsAppInboundContent.MessageToken("wamid."));
        Assert.Null(WhatsAppInboundContent.MessageToken("wamid.R1"));
        Assert.Null(WhatsAppInboundContent.MessageToken("wamid.base64-degil!"));
        Assert.Null(WhatsAppInboundContent.MessageToken("cw:555"));
        Assert.Null(WhatsAppInboundContent.MessageToken("wamid." + Convert.ToBase64String([0x00])));
        Assert.Null(WhatsAppInboundContent.MessageToken(Wamid("905306480225", "ONALTILIK-OLMAYAN")));
        Assert.Null(WhatsAppInboundContent.MessageToken("wamid." + new string('A', 4096)));
    }

    /// <summary>Düğme etiketleri kural motoruyla kesin anlaşılır (düğmeli şablonun önkoşulu).</summary>
    [Theory]
    [InlineData("Geleceğim", WhatsAppReplyIntent.Confirm)]
    [InlineData("Gelemeyeceğim", WhatsAppReplyIntent.Cancel)]
    [InlineData("Ertele", WhatsAppReplyIntent.Reschedule)]
    [InlineData("Evet", WhatsAppReplyIntent.Confirm)]
    [InlineData("Hayır", WhatsAppReplyIntent.Cancel)]
    public void ButtonLabels_AreUnderstood(string label, WhatsAppReplyIntent expected) =>
        Assert.Equal(expected, WhatsAppReplyInterpreter.Interpret(label));

    [Fact]
    public void ChatwootReply_CarriesTheRepliedMessageId()
    {
        static ChatwootInbound? Parse(string? attributes) => ChatwootWebhook.Read(
            "{\"event\":\"message_created\",\"id\":555,\"content\":\"Geleceğim\",\"message_type\":\"incoming\",\"private\":false," +
            "\"content_type\":\"text\",\"source_id\":\"wamid.CW1\"," + (attributes ?? string.Empty) +
            "\"inbox\":{\"id\":82},\"conversation\":{\"id\":9,\"inbox_id\":82,\"channel\":\"Channel::Whatsapp\",\"contact_inbox\":{\"source_id\":\"905306480225\"}}," +
            "\"sender\":{\"type\":\"contact\",\"phone_number\":\"+905306480225\"}}").Inbound;

        Assert.Equal("wamid.HATIRLATMA", Parse("\"content_attributes\":{\"in_reply_to_external_id\":\"wamid.HATIRLATMA\"},")?.ReplyToProviderId);
        Assert.Null(Parse(null)?.ReplyToProviderId);
        Assert.Null(Parse("\"content_attributes\":{\"in_reply_to_external_id\":5},")?.ReplyToProviderId);
        // Kurulu sürüm (4.16.2), yanıtlanan mesajı kendisi göndermediyse kimliği siler.
        Assert.Null(Parse("\"content_attributes\":{\"in_reply_to_external_id\":null,\"in_reply_to\":null},")?.ReplyToProviderId);
    }

    // ==================== 2) UÇTAN UCA (gerçek MySQL) ====================

    private const string AppSecret = "reply-target-app-secret";
    private const string ChatwootSecret = "yanit-hedefi-kopru-anahtari-0123456789";
    private const int ChatwootInbox = 82;
    private const string PhoneNumberId = "148354043150891";
    private const string CustomerPhone = "905306480225";
    private const string TokenA = "5F425A74F13033492A";
    private const string TokenB = "6A536B85024144503B";

    /// <summary>"enc:" önekli değeri çözen sahte şifreleme (köprü anahtarı veritabanında şifreli durur).</summary>
    private static IEncryptionService IdentityEncryption()
    {
        var encryption = Substitute.For<IEncryptionService>();
        encryption.Decrypt(Arg.Any<string?>()).Returns(call => call.ArgAt<string?>(0) is { } c && c.StartsWith("enc:") ? c[4..] : null);
        return encryption;
    }

    private static (WhatsAppService Service, IAppNotificationService Notifications, IAppointmentService Appointments) NewService(GuzellikDbContext db)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["WhatsApp:AppSecret"] = AppSecret })
            .Build();
        var notifications = Substitute.For<IAppNotificationService>();
        var appointments = Substitute.For<IAppointmentService>();
        var services = Substitute.For<IServiceProvider>();
        services.GetService(typeof(IAppointmentService)).Returns(appointments);
        var service = new WhatsAppService(
            db, IdentityEncryption(), Substitute.For<IHttpClientFactory>(), config,
            NullLogger<WhatsAppService>.Instance, new AllowAllFeatureService(), Substitute.For<IWhatsAppBillingService>(),
            new TestCurrentUser(UserRole.InstitutionOwner), Substitute.For<IWaitlistService>(), notifications,
            Substitute.For<IKvkkDocumentService>(), services);
        return (service, notifications, appointments);
    }

    private sealed record Seed(Guid TenantId, Guid BranchId, Guid CustomerId, Guid First, Guid Second);

    /// <summary>Aynı müşterinin iki randevusu (20 ve 22 saat sonra); numara isteğe göre paylaşımlı.</summary>
    private static async Task<Seed> SeedAsync(MySqlTestDatabase database, bool sharedNumber = false)
    {
        await using var db = database.NewContext();
        var tenant = new Tenant("Yanıt Salonu", $"yt-{Guid.NewGuid():N}"[..20], "Premium", TenantStatus.Active);
        var branch = tenant.AddBranch("Merkez", "Ankara", true);
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();

        var customer = new Customer(tenant.Id, branch.Id, "SELIN OZGURLER", CustomerPhone, null);
        db.Customers.Add(customer);
        var settings = new WhatsAppSettings(tenant.Id);
        settings.BindConnection(PhoneNumberId, "waba-yt", "+90 850 242 84 25", WhatsAppConnectionStatus.NotConnected);
        if (sharedNumber) settings.SetRecordRepliesOnly(true);
        settings.SetChatwootInbox(ChatwootInbox);
        db.WhatsAppSettings.Add(settings);
        var platform = new PlatformIntegrationSettings();
        platform.UpdateChatwootBridge("enc:" + ChatwootSecret);
        db.PlatformIntegrationSettings.Add(platform);
        var staff = new StaffMember(tenant.Id, branch.Id, "UZMAN", "Uzman");
        var service = new ServiceDefinition(tenant.Id, branch.Id, "Cilt Bakımı", 60, 500m);
        db.StaffMembers.Add(staff);
        db.ServiceDefinitions.Add(service);
        await db.SaveChangesAsync();

        Appointment At(double hours)
        {
            var start = DateTime.UtcNow.AddHours(hours);
            return new Appointment(tenant.Id, branch.Id, customer.Id, staff.Id, service.Id, start, start.AddHours(1), 0m);
        }
        var first = At(20);
        var second = At(22);
        db.Appointments.AddRange(first, second);
        await db.SaveChangesAsync();
        return new Seed(tenant.Id, branch.Id, customer.Id, first.Id, second.Id);
    }

    /// <summary>Randevu hatırlatması olarak giden mesaj (Meta kimliğiyle); <paramref name="minutesAgo"/> kadar önce.</summary>
    private static Task AddReminderAsync(MySqlTestDatabase database, Seed seed, Guid appointmentId, string wamid, int minutesAgo,
        string phone = CustomerPhone) =>
        AddOutboundAsync(database, seed, appointmentId, "reminder", wamid, minutesAgo, phone);

    /// <summary>Giden mesaj (Meta kimliğiyle); <paramref name="minutesAgo"/> kadar önce.</summary>
    private static async Task AddOutboundAsync(MySqlTestDatabase database, Seed seed, Guid? appointmentId, string templateName,
        string wamid, int minutesAgo, string phone = CustomerPhone)
    {
        await using var db = database.NewContext();
        var message = new WhatsAppMessage(seed.TenantId, seed.BranchId, appointmentId, seed.CustomerId,
            WhatsAppMessageDirection.Outbound, phone, templateName + " gövdesi", WhatsAppMessageStatus.Sent, templateName: templateName,
            providerMessageId: wamid);
        db.WhatsAppMessages.Add(message);
        await db.SaveChangesAsync();
        await db.WhatsAppMessages.IgnoreQueryFilters().Where(m => m.Id == message.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAtUtc, DateTime.UtcNow.AddMinutes(-minutesAgo)));
    }

    private static string ButtonEvent(string wamid, string label, string? contextId) =>
        "{\"object\":\"whatsapp_business_account\",\"entry\":[{\"id\":\"1\",\"changes\":[{\"value\":{\"messaging_product\":\"whatsapp\"," +
        "\"metadata\":{\"display_phone_number\":\"908502428425\",\"phone_number_id\":\"" + PhoneNumberId + "\"}," +
        "\"messages\":[{\"from\":\"" + CustomerPhone + "\",\"id\":\"" + wamid + "\",\"timestamp\":\"1795200000\",\"type\":\"button\"," +
        "\"button\":{\"payload\":\"" + label + "\",\"text\":\"" + label + "\"}" +
        (contextId is null ? string.Empty : ",\"context\":{\"from\":\"908502428425\",\"id\":\"" + contextId + "\"}") +
        "}]},\"field\":\"messages\"}]}]}";

    /// <param name="ownQuote">Doluysa müşteri KENDİ mesajını alıntılamıştır (alıntının yazarı = gönderen).</param>
    private static string TextEvent(string wamid, string text, string? ownQuote = null) =>
        "{\"object\":\"whatsapp_business_account\",\"entry\":[{\"id\":\"1\",\"changes\":[{\"value\":{\"messaging_product\":\"whatsapp\"," +
        "\"metadata\":{\"display_phone_number\":\"908502428425\",\"phone_number_id\":\"" + PhoneNumberId + "\"}," +
        "\"messages\":[{\"from\":\"" + CustomerPhone + "\",\"id\":\"" + wamid + "\",\"timestamp\":\"1795200000\",\"type\":\"text\"," +
        "\"text\":{\"body\":\"" + text + "\"}" +
        (ownQuote is null ? string.Empty : ",\"context\":{\"from\":\"" + CustomerPhone + "\",\"id\":\"" + ownQuote + "\"}") +
        "}]},\"field\":\"messages\"}]}]}";

    private static async Task<(IAppNotificationService Notifications, IAppointmentService Appointments)> DeliverAsync(
        MySqlTestDatabase database, string payload)
    {
        await using var db = database.NewContext();
        var (service, notifications, appointments) = NewService(db);
        var signature = "sha256=" + Convert.ToHexString(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(AppSecret), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        await service.HandleInboundAsync(payload, signature);
        return (notifications, appointments);
    }

    /// <summary>Chatwoot hesap webhook'undaki gelen mesaj: düğme başlığı "content"te, yanıtlanan mesaj content_attributes'ta.</summary>
    private static string ChatwootEvent(string wamid, string text, string? inReplyTo) =>
        "{\"event\":\"message_created\",\"id\":777,\"content\":\"" + text + "\",\"message_type\":\"incoming\",\"private\":false," +
        "\"content_type\":\"text\",\"source_id\":\"" + wamid + "\"," +
        (inReplyTo is null ? string.Empty : "\"content_attributes\":{\"in_reply_to_external_id\":\"" + inReplyTo + "\"},") +
        "\"inbox\":{\"id\":" + ChatwootInbox + "},\"conversation\":{\"id\":9,\"inbox_id\":" + ChatwootInbox +
        ",\"channel\":\"Channel::Whatsapp\",\"contact_inbox\":{\"source_id\":\"" + CustomerPhone + "\"}}," +
        "\"sender\":{\"type\":\"contact\",\"phone_number\":\"+" + CustomerPhone + "\"}}";

    /// <summary>Chatwoot köprüsünden teslim (adres anahtarı kipi: imza yerine yoldaki anahtar).</summary>
    private static async Task<(IAppNotificationService Notifications, IAppointmentService Appointments)> DeliverThroughChatwootAsync(
        MySqlTestDatabase database, string payload)
    {
        await using var db = database.NewContext();
        var (service, notifications, appointments) = NewService(db);
        Assert.True(await service.HandleChatwootInboundAsync(payload, ChatwootSecret, null, null));
        return (notifications, appointments);
    }

    private static async Task<WhatsAppConfirmationStatus> ConfirmationAsync(MySqlTestDatabase database, Guid appointmentId)
    {
        await using var check = database.NewContext();
        return await check.Appointments.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.Id == appointmentId).Select(a => a.CustomerConfirmation).SingleAsync();
    }

    private static async Task<int> InboundCountAsync(MySqlTestDatabase database, Guid tenantId)
    {
        await using var check = database.NewContext();
        return await check.WhatsAppMessages.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(m => m.TenantId == tenantId && m.Direction == WhatsAppMessageDirection.Inbound);
    }

    /// <summary>
    /// İki randevunun hatırlatması giden müşteri ESKİ hatırlatmadaki "Geleceğim" düğmesine basar: yanıt o randevuya
    /// işlenir (son giden mesaja bakmak onu öteki randevuya yazardı). Düğme yanıtı eskiden hiç okunmuyordu.
    /// </summary>
    [MySqlFact]
    public async Task ButtonTap_AnswersTheReminderItBelongsTo()
    {
        await using var database = await MySqlTestDatabase.CreateAsync();
        var seed = await SeedAsync(database);
        await AddReminderAsync(database, seed, seed.First, "wamid.R1", minutesAgo: 10);
        await AddReminderAsync(database, seed, seed.Second, "wamid.R2", minutesAgo: 5);

        await DeliverAsync(database, ButtonEvent("wamid.IN-1", "Geleceğim", "wamid.R1"));

        Assert.Equal(WhatsAppConfirmationStatus.Confirmed, await ConfirmationAsync(database, seed.First));
        Assert.NotEqual(WhatsAppConfirmationStatus.Confirmed, await ConfirmationAsync(database, seed.Second));
        Assert.Equal(1, await InboundCountAsync(database, seed.TenantId));
    }

    /// <summary>
    /// ORTAK NUMARA: müşteri BAŞKA bir Asist'in (DoctorAsist) ya da Chatwoot temsilcisinin mesajındaki "Gelemeyeceğim"
    /// düğmesine basar. Kimlik bu kurumda yok: BeautyAsist'in aynı telefona attığı son hatırlatmaya DÜŞÜLMEZ. Randevu
    /// değişmez, satır yazılmaz, yöneticiye bildirim gitmez.
    /// </summary>
    [MySqlFact]
    public async Task UnknownContext_OnASharedNumber_TouchesNothing()
    {
        await using var database = await MySqlTestDatabase.CreateAsync();
        var seed = await SeedAsync(database, sharedNumber: true);
        await AddReminderAsync(database, seed, seed.Second, "wamid.BA-R", minutesAgo: 5);

        var (notifications, appointments) = await DeliverAsync(database, ButtonEvent("wamid.IN-DA", "Gelemeyeceğim", "wamid.DA-UNKNOWN"));

        Assert.Equal(WhatsAppConfirmationStatus.None, await ConfirmationAsync(database, seed.Second));
        Assert.Equal(0, await InboundCountAsync(database, seed.TenantId));
        Assert.Empty(notifications.ReceivedCalls());
        Assert.Empty(appointments.ReceivedCalls());
    }

    /// <summary>Kimlik başka numaraya giden mesajı gösteriyorsa kullanılmaz; düz metin yanıt eskisi gibi son hatırlatmaya gider.</summary>
    [MySqlFact]
    public async Task ContextOfAnotherNumber_IsNotUsed_AndPlainTextStillMatchesTheLatest()
    {
        await using var database = await MySqlTestDatabase.CreateAsync();
        var seed = await SeedAsync(database);
        await AddReminderAsync(database, seed, seed.First, "wamid.OTHER", minutesAgo: 10, phone: "905309998877");
        await AddReminderAsync(database, seed, seed.Second, "wamid.MINE", minutesAgo: 5);

        await DeliverAsync(database, ButtonEvent("wamid.IN-2", "Geleceğim", "wamid.OTHER"));
        await AddReminderAsync(database, seed, seed.First, Wamid("905309998877", TokenA), minutesAgo: 9, phone: "905309998877");
        await DeliverAsync(database, ButtonEvent("wamid.IN-2B", "Geleceğim", Wamid("TR.1234567890123456", TokenA)));
        Assert.NotEqual(WhatsAppConfirmationStatus.Confirmed, await ConfirmationAsync(database, seed.First));
        Assert.NotEqual(WhatsAppConfirmationStatus.Confirmed, await ConfirmationAsync(database, seed.Second));

        await DeliverAsync(database, TextEvent("wamid.IN-3", "Evet"));
        Assert.Equal(WhatsAppConfirmationStatus.Confirmed, await ConfirmationAsync(database, seed.Second));
    }

    /// <summary>Eşleşme penceresinden (3 gün) eski bir mesajdaki düğme hiçbir randevuyu değiştirmez.</summary>
    [MySqlFact]
    public async Task ButtonOnAMessageOlderThanTheWindow_ChangesNothing()
    {
        await using var database = await MySqlTestDatabase.CreateAsync();
        var seed = await SeedAsync(database);
        await AddReminderAsync(database, seed, seed.First, "wamid.OLD", minutesAgo: 4 * 24 * 60);

        await DeliverAsync(database, ButtonEvent("wamid.IN-4", "Geleceğim", "wamid.OLD"));

        Assert.NotEqual(WhatsAppConfirmationStatus.Confirmed, await ConfirmationAsync(database, seed.First));
    }

    /// <summary>
    /// Gönderimde telefon kapsamlı dönen kimlik yanıtta kullanıcı kimliği (BSUID) kapsamlı gelir: düğme yine kendi
    /// hatırlatmasına işlenir. Yalnız birebir karşılaştırma müşterinin yanıtını sessizce düşürürdü.
    /// </summary>
    [MySqlFact]
    public async Task ButtonTap_WithTheOtherIdForm_StillAnswersItsReminder()
    {
        await using var database = await MySqlTestDatabase.CreateAsync();
        var seed = await SeedAsync(database, sharedNumber: true);
        await AddReminderAsync(database, seed, seed.First, Wamid(CustomerPhone, TokenA), minutesAgo: 10);
        await AddReminderAsync(database, seed, seed.Second, Wamid(CustomerPhone, TokenB), minutesAgo: 5);

        await DeliverAsync(database, ButtonEvent("wamid.IN-5", "Geleceğim", Wamid("TR.1234567890123456", TokenA, scopeKind: 0x14)));

        Assert.Equal(WhatsAppConfirmationStatus.Confirmed, await ConfirmationAsync(database, seed.First));
        Assert.NotEqual(WhatsAppConfirmationStatus.Confirmed, await ConfirmationAsync(database, seed.Second));
    }

    /// <summary>Müşteri kendi mesajını alıntılayıp "Evet" yazarsa yanıtı kaybolmaz: düz metin gibi son hatırlatmaya gider.</summary>
    [MySqlFact]
    public async Task QuotingOnesOwnMessage_StillAnswersTheLatestReminder()
    {
        await using var database = await MySqlTestDatabase.CreateAsync();
        var seed = await SeedAsync(database, sharedNumber: true);
        await AddReminderAsync(database, seed, seed.First, "wamid.R1", minutesAgo: 10);

        await DeliverAsync(database, TextEvent("wamid.IN-6", "Evet", ownQuote: "wamid.KENDI"));

        Assert.Equal(WhatsAppConfirmationStatus.Confirmed, await ConfirmationAsync(database, seed.First));
    }

    /// <summary>
    /// Sütuna sığmayan kimlik "kimlik yok" sayılmaz ve kırpılarak eşleşmez: ilk 128 karakteri saklı kimlikle aynı olsa
    /// da "Gelemeyeceğim" randevuyu iptal etmez.
    /// </summary>
    [MySqlFact]
    public async Task ReplyIdLongerThanTheColumn_ChangesNothing()
    {
        await using var database = await MySqlTestDatabase.CreateAsync();
        var seed = await SeedAsync(database);
        var stored = "wamid." + new string('Q', 122);
        Assert.Equal(128, stored.Length);
        await AddReminderAsync(database, seed, seed.First, stored, minutesAgo: 10);

        var (_, appointments) = await DeliverAsync(database, ButtonEvent("wamid.IN-7", "Gelemeyeceğim", stored + "Q"));

        Assert.Equal(WhatsAppConfirmationStatus.None, await ConfirmationAsync(database, seed.First));
        Assert.Empty(appointments.ReceivedCalls());
    }

    /// <summary>
    /// CHATWOOT KÖPRÜSÜ: hatırlatmadaki "Geleceğim", ondan SONRA giden kampanyaya değil hatırlatmaya işlenir (yanıtlanan
    /// mesaj <c>in_reply_to_external_id</c>'den). Son giden mesaja bakılsaydı yanıt kampanyaya düşer, randevu onaylanmazdı.
    /// </summary>
    [MySqlFact]
    public async Task ButtonTap_ThroughChatwoot_AnswersTheReminderItBelongsTo()
    {
        await using var database = await MySqlTestDatabase.CreateAsync();
        var seed = await SeedAsync(database);
        await AddReminderAsync(database, seed, seed.First, "wamid.CW-R1", minutesAgo: 10);
        await AddOutboundAsync(database, seed, null, "kampanya_duyuru", "wamid.CW-KAMPANYA", minutesAgo: 5);

        await DeliverThroughChatwootAsync(database, ChatwootEvent("wamid.CW-IN1", "Geleceğim", "wamid.CW-R1"));

        Assert.Equal(WhatsAppConfirmationStatus.Confirmed, await ConfirmationAsync(database, seed.First));
    }

    /// <summary>CHATWOOT KÖPRÜSÜ, ORTAK NUMARA: başka bir Asist'in mesajına verilen düğme yanıtı hiçbir şeye dokunmaz.</summary>
    [MySqlFact]
    public async Task UnknownReplyTo_ThroughChatwoot_TouchesNothing()
    {
        await using var database = await MySqlTestDatabase.CreateAsync();
        var seed = await SeedAsync(database);
        await AddReminderAsync(database, seed, seed.Second, "wamid.CW-BA", minutesAgo: 5);

        var (notifications, appointments) = await DeliverThroughChatwootAsync(
            database, ChatwootEvent("wamid.CW-IN2", "Gelemeyeceğim", "wamid.DA-UNKNOWN"));

        Assert.Equal(WhatsAppConfirmationStatus.None, await ConfirmationAsync(database, seed.Second));
        Assert.Equal(0, await InboundCountAsync(database, seed.TenantId));
        Assert.Empty(notifications.ReceivedCalls());
        Assert.Empty(appointments.ReceivedCalls());
    }
}
