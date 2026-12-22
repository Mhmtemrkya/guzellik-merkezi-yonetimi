using System.Net;
using System.Text;
using System.Text.Json;
using GuzellikMerkezi.Application.Abstractions;
using GuzellikMerkezi.Application.Common;
using GuzellikMerkezi.Application.Features.WhatsApp;
using GuzellikMerkezi.Domain.Entities;
using GuzellikMerkezi.Domain.Enums;
using GuzellikMerkezi.Infrastructure.Persistence;
using GuzellikMerkezi.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace GuzellikMerkezi.Tests.Infrastructure;

/// <summary>
/// HAZIR ŞABLONLARI EKLE. Gönderimin değişken sırası koddadır: uymayan şablon bağlanırsa Meta her mesajı reddeder ya da
/// müşteriye yanlış bilgi gider. Bu yüzden yalnız sabit listedeki ad, yalnız Meta'daki güncel hâli uyuyorsa ve yalnız BOŞ
/// mesaja bağlanır.
/// </summary>
public sealed class WhatsAppReadyTemplateTests
{
    private const string Slots = "Merhaba {{1}}, {{2}} günü saat {{3}} için {{4}} randevunuz var. {{5}} sizi bekliyor.";
    private const string Links = "Merhaba {{1}}, {{2}} için bağlantı: {{3}} teşekkürler.";

    private static object Template(string name, string body, string? header = null, string category = "UTILITY", string language = "tr",
        string status = "APPROVED", string? headerText = null, object? button = null)
    {
        var components = new List<object>();
        if (header is not null) components.Add(new { type = "HEADER", format = header, text = headerText });
        components.Add(new { type = "BODY", text = body });
        if (button is not null) components.Add(new { type = "BUTTONS", buttons = new[] { button } });
        return new { name, language, status, category, components };
    }

    /// <summary>Canlıdaki hesabın hazır şablonları (biçimleriyle).</summary>
    private static List<object> AllReady() =>
    [
        Template("randevu_hatirlatma", Slots), Template("bekleme_teklif", Slots), Template("bekleme_onay", Slots),
        Template("degerlendirme", Links), Template("kvkk_consent", Links, "DOCUMENT"),
        Template("odeme_hatirlatma", "Sayın {{1}}, {{2}} salonunda ödemeniz var."),
        Template("da_randevu_hatirlatma", Slots),
    ];

    private sealed class FakeGraph(Func<string, (HttpStatusCode, string)> respond) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Urls.Add(url);
            Authorization = request.Headers.Authorization?.ToString();
            var (status, body) = respond(url);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static FakeGraph Graph(IEnumerable<object> templates) => new(_ => (HttpStatusCode.OK, JsonSerializer.Serialize(new { data = templates })));

    private static DbContextOptions<GuzellikDbContext> NewOptions() =>
        new DbContextOptionsBuilder<GuzellikDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

    private static GuzellikDbContext NewDb(DbContextOptions<GuzellikDbContext> options) =>
        new(options, null, new TestCurrentUser(UserRole.InstitutionOwner), null, null, TestSearchIndex.Create());

    private static async Task<Guid> SeedAsync(DbContextOptions<GuzellikDbContext> options, Action<WhatsAppSettings>? configure = null, string? account = "1844734790001832")
    {
        await using var db = NewDb(options);
        var tenant = new Tenant("Hazır QA", $"rdy-{Guid.NewGuid():N}"[..20], "Premium", TenantStatus.Active);
        tenant.AddBranch("Merkez", "İstanbul", true);
        db.Tenants.Add(tenant);
        var s = new WhatsAppSettings(tenant.Id);
        s.BindConnection($"{Random.Shared.NextInt64(100000000000000, 999999999999999)}", account, "+90 555 000 00 00", WhatsAppConnectionStatus.Connected, null);
        s.SetAccessTokenOverride("anahtar");
        configure?.Invoke(s);
        db.WhatsAppSettings.Add(s);
        await db.SaveChangesAsync();
        return tenant.Id;
    }

    private static async Task<Result<IReadOnlyList<ReadyTemplateResultDto>>> BindAsync(DbContextOptions<GuzellikDbContext> options, Guid tenantId,
        FakeGraph graph, UserRole role = UserRole.InstitutionOwner)
    {
        await using var db = NewDb(options);
        var encryption = Substitute.For<IEncryptionService>();
        encryption.Decrypt(Arg.Any<string>()).Returns(c => c.Arg<string>());
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("WhatsApp").Returns(_ => new HttpClient(graph, disposeHandler: false));
        return await new WhatsAppTemplateService(db, encryption, factory, NullLogger<WhatsAppTemplateService>.Instance, new TestCurrentUser(role))
            .BindReadyTemplatesAsync(tenantId);
    }

    private static async Task<WhatsAppSettings> ReadAsync(DbContextOptions<GuzellikDbContext> options, Guid tenantId)
    {
        await using var db = NewDb(options);
        return await db.WhatsAppSettings.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.TenantId == tenantId);
    }

    private static ReadyTemplateResultDto For(Result<IReadOnlyList<ReadyTemplateResultDto>> result, string purpose)
    {
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : null);
        return Assert.Single(result.Value!, r => r.Purpose == purpose);
    }

    [Fact]
    public async Task NewConnection_BindsAllReadyTemplates_AndRepeatIsHarmless()
    {
        var options = NewOptions();
        var tenantId = await SeedAsync(options);
        var other = await SeedAsync(options);
        var graph = Graph(AllReady());

        var first = await BindAsync(options, tenantId, graph);
        Assert.All(new[] { "reminder", "kvkk", "waitlist-offer", "waitlist-activated", "rating" },
            p => Assert.Equal(ReadyTemplateOutcomes.Bound, For(first, p).Outcome));
        Assert.Equal(ReadyTemplateOutcomes.Kept, For(first, "payment-due").Outcome);

        var saved = await ReadAsync(options, tenantId);
        Assert.Equal(("randevu_hatirlatma", "kvkk_consent", "bekleme_teklif"), (saved.ReminderTemplateName, saved.KvkkTemplateName, saved.WaitlistOfferTemplateName));
        Assert.Equal(("bekleme_onay", "degerlendirme", "tr"), (saved.WaitlistActivatedTemplateName, saved.RatingTemplateName, saved.TemplateLanguageCode));
        Assert.Null((await ReadAsync(options, other)).ReminderTemplateName);
        Assert.StartsWith("https://graph.facebook.com/v21.0/1844734790001832/message_templates?", Assert.Single(graph.Urls));
        Assert.Equal("Bearer anahtar", graph.Authorization);

        var second = await BindAsync(options, tenantId, graph);
        Assert.All(second.Value!, r => Assert.Equal(ReadyTemplateOutcomes.Kept, r.Outcome));
    }

    [Fact]
    public async Task NameChosenByPlatform_IsKept_OthersAreFilled()
    {
        var options = NewOptions();
        var tenantId = await SeedAsync(options, s => s.UpdateTemplateBindings(null, "ozel_hatirlatma", "tr"));

        var result = await BindAsync(options, tenantId, Graph(AllReady()));

        Assert.Equal((ReadyTemplateOutcomes.Kept, "ozel_hatirlatma"), (For(result, "reminder").Outcome, For(result, "reminder").TemplateName));
        var saved = await ReadAsync(options, tenantId);
        Assert.Equal("ozel_hatirlatma", saved.ReminderTemplateName);
        Assert.Equal("kvkk_consent", saved.KvkkTemplateName);
    }

    /// <summary>Hazır ad bağlı ama Meta'da artık onaylı değil: "zaten bağlı" denmez, ad da silinmez (karar platformun).</summary>
    [Fact]
    public async Task AlreadyBoundReadyName_MissingAtMeta_IsReported_NotCleared()
    {
        var options = NewOptions();
        var tenantId = await SeedAsync(options, s => s.UpdateTemplateBindings(null, "randevu_hatirlatma", "tr"));
        var templates = AllReady();
        templates[0] = Template("randevu_hatirlatma", Slots, status: "PAUSED");

        var result = await BindAsync(options, tenantId, Graph(templates));

        Assert.Equal(ReadyTemplateOutcomes.NotApproved, For(result, "reminder").Outcome);
        Assert.Equal("randevu_hatirlatma", (await ReadAsync(options, tenantId)).ReminderTemplateName);
    }

    public static TheoryData<string, string> Incompatible() => new()
    {
        { "eksik değişken", JsonSerializer.Serialize(Template("randevu_hatirlatma", "Merhaba {{1}}, {{2}} saat {{3}}.")) },
        { "fazla değişken", JsonSerializer.Serialize(Template("randevu_hatirlatma", Slots + " {{6}} notu.")) },
        { "atlanan numara", JsonSerializer.Serialize(Template("randevu_hatirlatma", "{{1}} {{2}} {{3}} {{4}} {{6}} son.")) },
        { "adlandırılmış", JsonSerializer.Serialize(Template("randevu_hatirlatma", "{{ad}} {{tarih}} {{saat}} {{hizmet}} {{kurum}} son.")) },
        { "belge başlığı", JsonSerializer.Serialize(Template("randevu_hatirlatma", Slots, "DOCUMENT")) },
        { "görsel başlık", JsonSerializer.Serialize(Template("randevu_hatirlatma", Slots, "IMAGE")) },
        { "başlıkta değişken", JsonSerializer.Serialize(Template("randevu_hatirlatma", Slots, "TEXT", headerText: "Sayın {{1}}")) },
        { "pazarlama", JsonSerializer.Serialize(Template("randevu_hatirlatma", Slots, category: "MARKETING")) },
        { "değişkenli bağlantı düğmesi", JsonSerializer.Serialize(Template("randevu_hatirlatma", Slots, button: new { type = "URL", text = "Aç", url = "https://a.test/{{1}}" })) },
        { "kod düğmesi", JsonSerializer.Serialize(Template("randevu_hatirlatma", Slots, button: new { type = "COPY_CODE", text = "Kopyala" })) },
    };

    [Theory]
    [MemberData(nameof(Incompatible))]
    public async Task IncompatibleTemplate_IsNotBound_AndSaysWhy(string scenario, string json)
    {
        var options = NewOptions();
        var tenantId = await SeedAsync(options);
        var templates = AllReady();
        templates[0] = JsonSerializer.Deserialize<JsonElement>(json);

        var result = await BindAsync(options, tenantId, Graph(templates));

        var reminder = For(result, "reminder");
        Assert.True(reminder.Outcome == ReadyTemplateOutcomes.Mismatch, scenario);
        Assert.False(string.IsNullOrWhiteSpace(reminder.Reason), scenario);
        var saved = await ReadAsync(options, tenantId);
        Assert.Null(saved.ReminderTemplateName);
        Assert.Equal("bekleme_teklif", saved.WaitlistOfferTemplateName);
    }

    [Fact]
    public async Task QuickReplyButtonsAndPlainTextHeader_AreCompatible()
    {
        var options = NewOptions();
        var tenantId = await SeedAsync(options);
        var templates = AllReady();
        templates[0] = Template("randevu_hatirlatma", Slots, "TEXT", headerText: "Randevu", button: new { type = "QUICK_REPLY", text = "Geleceğim" });

        Assert.Equal(ReadyTemplateOutcomes.Bound, For(await BindAsync(options, tenantId, Graph(templates)), "reminder").Outcome);
    }

    /// <summary>KVKK isteği PDF'i belge başlığıyla yollar: başlıksız şablonu Meta reddeder, rıza hiç istenemez.</summary>
    [Fact]
    public async Task KvkkTemplate_WithoutDocumentHeader_IsNotBound()
    {
        var options = NewOptions();
        var tenantId = await SeedAsync(options);
        var templates = AllReady();
        templates[4] = Template("kvkk_consent", Links);

        Assert.Equal(ReadyTemplateOutcomes.Mismatch, For(await BindAsync(options, tenantId, Graph(templates)), "kvkk").Outcome);
        Assert.Null((await ReadAsync(options, tenantId)).KvkkTemplateName);
    }

    /// <summary>
    /// Dil bütün şablonlar için tek alandır; ödeme ve kampanya gibi adı kodda sabit şablonlar da onu kullanır. Hiç ad bağlı
    /// olmasa bile değiştirilmez: yoksa o mesajlar Meta'da bulunmayan bir dille gönderilir.
    /// </summary>
    [Theory]
    [InlineData("custom_reminder", ReadyTemplateOutcomes.Kept)]
    [InlineData(null, ReadyTemplateOutcomes.Mismatch)]
    public async Task OtherLanguageInUse_IsNotChanged_AndReadyTemplatesAreNotBound(string? reminder, string expected)
    {
        var options = NewOptions();
        var tenantId = await SeedAsync(options, s => s.UpdateTemplateBindings(null, reminder, "en"));

        var result = await BindAsync(options, tenantId, Graph(AllReady()));

        Assert.Equal(expected, For(result, "reminder").Outcome);
        Assert.Equal(ReadyTemplateOutcomes.Mismatch, For(result, "kvkk").Outcome);
        var saved = await ReadAsync(options, tenantId);
        Assert.Equal(("en", null), (saved.TemplateLanguageCode, saved.KvkkTemplateName));
    }

    [Fact]
    public async Task SecondPage_IsRead_WithCursorOnOurOwnAddress()
    {
        var options = NewOptions();
        var tenantId = await SeedAsync(options);
        var graph = new FakeGraph(url => (HttpStatusCode.OK, url.Contains("after=", StringComparison.Ordinal)
            ? JsonSerializer.Serialize(new { data = AllReady() })
            : JsonSerializer.Serialize(new { data = Array.Empty<object>(), paging = new { next = "https://baska.test/x", cursors = new { after = "imleç/1" } } })));

        Assert.Equal(ReadyTemplateOutcomes.Bound, For(await BindAsync(options, tenantId, graph), "reminder").Outcome);
        Assert.Equal(2, graph.Urls.Count);
        Assert.All(graph.Urls, u => Assert.StartsWith("https://graph.facebook.com/", u));
    }

    [Theory]
    [InlineData(UserRole.BranchManager)]
    [InlineData(UserRole.Staff)]
    public async Task OnlyOwnerOrPlatform_CanBind(UserRole role)
    {
        var options = NewOptions();
        var tenantId = await SeedAsync(options);
        var graph = Graph(AllReady());

        var result = await BindAsync(options, tenantId, graph, role);

        Assert.True(result.IsFailure);
        Assert.Equal("Forbidden", result.Error.Code);
        Assert.Empty(graph.Urls);
        Assert.Null((await ReadAsync(options, tenantId)).ReminderTemplateName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("WABA1")]
    [InlineData("123/../456")]
    public async Task MissingOrInvalidAccountId_NeverReachesMeta(string? account)
    {
        var options = NewOptions();
        var tenantId = await SeedAsync(options, account: account);
        var graph = Graph(AllReady());

        var result = await BindAsync(options, tenantId, graph);

        Assert.True(result.IsFailure);
        Assert.Contains("WABA", result.Error.Message, StringComparison.Ordinal);
        Assert.Empty(graph.Urls);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":190,"message":"GIZLI"}}""", "süresi dolmuş")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":100,"error_subcode":33,"message":"GIZLI"}}""", "bulunamadı")]
    [InlineData(HttpStatusCode.Forbidden, """{"error":{"code":200,"message":"GIZLI"}}""", "izni")]
    [InlineData(HttpStatusCode.BadGateway, "<html>GIZLI</html>", "yeniden deneyin")]
    [InlineData(HttpStatusCode.OK, "GIZLI", "yeniden deneyin")]
    public async Task MetaFailure_BindsNothing_AndDoesNotLeakDetails(HttpStatusCode status, string body, string expected)
    {
        var options = NewOptions();
        var tenantId = await SeedAsync(options);

        var result = await BindAsync(options, tenantId, new FakeGraph(_ => (status, body)));

        Assert.True(result.IsFailure);
        Assert.Contains(expected, result.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("GIZLI", result.Error.Message, StringComparison.Ordinal);
        Assert.Null((await ReadAsync(options, tenantId)).ReminderTemplateName);
    }

    /// <summary>Gerçek MySQL: satır kilidi sorgusu çalışır ve adlar kalıcı olur.</summary>
    [MySqlFact]
    public async Task MySql_BindsUnderRowLock()
    {
        await using var database = await MySqlTestDatabase.CreateAsync();
        Guid tenantId;
        await using (var db = database.NewContext())
        {
            var tenant = new Tenant("Hazır MySQL", $"rdy-{Guid.NewGuid():N}"[..20], "Premium", TenantStatus.Active);
            tenant.AddBranch("Merkez", "İstanbul", true);
            db.Tenants.Add(tenant);
            var s = new WhatsAppSettings(tenant.Id);
            s.BindConnection("123456789012345", "1844734790001832", "+90 555 000 00 00", WhatsAppConnectionStatus.Connected, null);
            s.SetAccessTokenOverride("anahtar");
            db.WhatsAppSettings.Add(s);
            await db.SaveChangesAsync();
            tenantId = tenant.Id;
        }

        await using (var db = database.NewContext())
        {
            var encryption = Substitute.For<IEncryptionService>();
            encryption.Decrypt(Arg.Any<string>()).Returns(c => c.Arg<string>());
            var factory = Substitute.For<IHttpClientFactory>();
            var graph = Graph(AllReady());
            factory.CreateClient("WhatsApp").Returns(_ => new HttpClient(graph, disposeHandler: false));
            var result = await new WhatsAppTemplateService(db, encryption, factory, NullLogger<WhatsAppTemplateService>.Instance,
                new TestCurrentUser(UserRole.InstitutionOwner)).BindReadyTemplatesAsync(tenantId);
            Assert.Equal(ReadyTemplateOutcomes.Bound, For(result, "reminder").Outcome);
        }

        await using var read = database.NewContext();
        var saved = await read.WhatsAppSettings.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.TenantId == tenantId);
        Assert.Equal(("randevu_hatirlatma", "kvkk_consent"), (saved.ReminderTemplateName, saved.KvkkTemplateName));
    }
}
