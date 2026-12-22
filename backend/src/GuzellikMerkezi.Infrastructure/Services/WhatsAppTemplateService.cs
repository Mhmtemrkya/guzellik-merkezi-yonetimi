using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using GuzellikMerkezi.Application.Abstractions;
using GuzellikMerkezi.Application.Common;
using GuzellikMerkezi.Application.Features.WhatsApp;
using GuzellikMerkezi.Domain.Entities;
using GuzellikMerkezi.Domain.Enums;
using GuzellikMerkezi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GuzellikMerkezi.Infrastructure.Services;

/// <summary>
/// Meta'daki hazır şablonları kuruma bağlar. Liste her istekte Meta'dan TAZE okunur (önbellek yok): duraklatılmış ya da
/// silinmiş şablon bağlanmasın. DoctorAsist'teki özelliğin BeautyAsist karşılığıdır; orada her yer tutucu bir değişkene
/// eşlenir, burada gönderimin değişken sırası sabit olduğu için eşleme yerine şablonun o sıraya uyduğu denetlenir.
/// </summary>
/// <remarks>
/// <b>Güvenlik:</b> kurum oturumdan gelir (uç katmanında <c>ResolveTenantId</c>). Erişim anahtarı yalnız Meta'ya giden
/// istekte kullanılır, günlüğe ve yanıta yazılmaz. WhatsApp Business hesap kimliği yalnız rakamsa adrese konur.
/// </remarks>
public sealed partial class WhatsAppTemplateService : IWhatsAppTemplateService
{
    /// <summary>Gönderimle aynı Graph sürümü.</summary>
    private const string GraphBase = "https://graph.facebook.com/v21.0/";
    private const int PageSize = 100;
    /// <summary>İstenen alanlar açıkça yazılır: Graph'ın varsayılanı değişirse gövdesiz şablon okunmasın.</summary>
    private const string Fields = "name,language,status,category,components";
    /// <summary>En çok okunan sayfa (1000 onaylı şablon).</summary>
    private const int MaxPages = 10;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly GuzellikDbContext _db;
    private readonly IEncryptionService _encryption;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<WhatsAppTemplateService> _logger;
    private readonly ICurrentUser _currentUser;

    public WhatsAppTemplateService(GuzellikDbContext db, IEncryptionService encryption, IHttpClientFactory httpFactory,
        ILogger<WhatsAppTemplateService> logger, ICurrentUser currentUser)
    {
        _db = db;
        _encryption = encryption;
        _httpFactory = httpFactory;
        _logger = logger;
        _currentUser = currentUser;
    }

    [GeneratedRegex(@"^[0-9]{5,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccountIdPattern();

    public async Task<Result<IReadOnlyList<WhatsAppTemplateBindingDto>>> GetBindingsAsync(Guid tenantId, CancellationToken ct = default)
    {
        var settings = await _db.WhatsAppSettings.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == tenantId && !s.IsDeleted, ct);
        return Result<IReadOnlyList<WhatsAppTemplateBindingDto>>.Success(WhatsAppReadyTemplates.All
            .Select(r => new WhatsAppTemplateBindingDto(r.Purpose, r.Title, r.Description, settings is null ? null : r.BoundName(settings), r.Name))
            .ToList());
    }

    public async Task<Result<IReadOnlyList<ReadyTemplateResultDto>>> BindReadyTemplatesAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (!_currentUser.IsPlatformAdmin && _currentUser.Role != UserRole.InstitutionOwner)
            return Fail(Error.Forbidden("Hazır WhatsApp şablonlarını yalnız kurum sahibi ekleyebilir."));

        var settings = await _db.WhatsAppSettings.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(s => s.TenantId == tenantId && !s.IsDeleted, ct);
        if (settings is null || !settings.IsConnected)
            return Fail(Error.Validation("WhatsApp numarası bağlı değil; hazır şablonlar numara bağlanınca eklenir."));
        var account = settings.BusinessAccountId?.Trim();
        if (string.IsNullOrEmpty(account) || !AccountIdPattern().IsMatch(account))
            return Fail(Error.Validation("WhatsApp Business hesap kimliği (WABA) tanımlı değil. Platform yöneticisi Platform › WhatsApp'tan girmeli."));
        var token = await WhatsAppAccessToken.ResolveAsync(_db, _encryption, settings, ct);
        if (token is null)
            return Fail(Error.Validation("WhatsApp erişim anahtarı tanımlı değil. Platform yöneticisi girmeli."));

        // Ağ çağrısı kilitten ÖNCE: satır kilidi yavaş bir sağlayıcıyı beklemesin.
        var fetched = await FetchApprovedAsync(tenantId, account, token, ct);
        if (fetched.IsFailure) return Fail(fetched.Error);
        return await BindAsync(tenantId, settings.Id, account, fetched.Value ?? [], ct);
    }

    /// <summary>
    /// Boş adları kilit altında doldurur. Okuma kilitten SONRA ve READ COMMITTED'dır: platformun az önce girdiği ad görülür ve
    /// ezilmez.
    /// </summary>
    private async Task<Result<IReadOnlyList<ReadyTemplateResultDto>>> BindAsync(Guid tenantId, Guid settingsId, string account,
        IReadOnlyList<ApprovedMetaTemplate> approved, CancellationToken ct)
    {
        await using var transaction = _db.Database.IsRelational() && _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct)
            : null;
        await RowLock.LockRowAsync(_db, "whatsapp_settings", settingsId, ct);
        var locked = await _db.WhatsAppSettings.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == settingsId && !s.IsDeleted, ct);
        if (locked is null || !locked.IsConnected || locked.BusinessAccountId?.Trim() != account)
            return Fail(Error.Conflict("WhatsApp bağlantısı bu sırada değişti; yeniden deneyin."));

        // Dil bütün şablonlar için TEK alandır. Hiç ad bağlı değilken hazır şablonların diline alınır; bağlı ad varken
        // değiştirilmez (o şablon başka dilde onaylı olabilir), hazır şablonlar da bağlanmaz.
        var anyBound = WhatsAppReadyTemplates.All.Any(r => !r.FixedInCode && !string.IsNullOrWhiteSpace(r.BoundName(locked)));
        var language = anyBound ? locked.TemplateLanguageCode : WhatsAppReadyTemplates.Language;

        var added = new Dictionary<string, string>(StringComparer.Ordinal);
        var results = WhatsAppReadyTemplates.All.Select(ready => Evaluate(ready, ready.BoundName(locked), language, approved, added)).ToList();

        if (added.Count > 0 || !string.Equals(language, locked.TemplateLanguageCode, StringComparison.Ordinal))
        {
            locked.UpdateTemplateBindings(
                added.GetValueOrDefault(WhatsAppReadyTemplates.Kvkk, locked.KvkkTemplateName ?? string.Empty),
                added.GetValueOrDefault(WhatsAppReadyTemplates.Reminder, locked.ReminderTemplateName ?? string.Empty),
                language,
                added.GetValueOrDefault(WhatsAppReadyTemplates.WaitlistOffer, locked.WaitlistOfferTemplateName ?? string.Empty),
                added.GetValueOrDefault(WhatsAppReadyTemplates.WaitlistActivated, locked.WaitlistActivatedTemplateName ?? string.Empty),
                added.GetValueOrDefault(WhatsAppReadyTemplates.Rating, locked.RatingTemplateName ?? string.Empty));
            await _db.SaveChangesAsync(ct);
        }
        if (transaction is not null) await transaction.CommitAsync(ct);

        _logger.LogInformation("[WhatsApp] {Tenant} kurumuna {Count} hazır şablon bağlandı.", tenantId, added.Count);
        return Result<IReadOnlyList<ReadyTemplateResultDto>>.Success(results);
    }

    /// <summary>Tek mesajın sonucu; bağlanacaksa adı <paramref name="added"/>'e yazar.</summary>
    private static ReadyTemplateResultDto Evaluate(ReadyWhatsAppTemplate ready, string? bound, string language,
        IReadOnlyList<ApprovedMetaTemplate> approved, Dictionary<string, string> added)
    {
        var current = string.IsNullOrWhiteSpace(bound) ? null : bound.Trim();
        ReadyTemplateResultDto Report(string outcome, string? reason = null) =>
            new(ready.Purpose, ready.Title, current ?? ready.Name, ready.Name, outcome, reason);

        // Platformun seçtiği başka ad korunur. Hazır adın kendisi bağlıysa yine denetlenir: Meta'da silinmiş ya da biçimi
        // değişmiş bir şablon "zaten bağlı" diye sağlam gösterilmez.
        if (current is not null && !string.Equals(current, ready.Name, StringComparison.Ordinal)) return Report(ReadyTemplateOutcomes.Kept);

        if (!string.Equals(language, WhatsAppReadyTemplates.Language, StringComparison.Ordinal))
            return Report(ReadyTemplateOutcomes.Mismatch,
                $"Kurumun şablon dili “{language}”; hazır şablonlar “{WhatsAppReadyTemplates.Language}” dilinde. Platform yöneticisi dili düzeltmeli.");

        var template = approved.FirstOrDefault(t => string.Equals(t.Name, ready.Name, StringComparison.Ordinal)
            && string.Equals(t.Language, language, StringComparison.Ordinal));
        if (template is null) return Report(ReadyTemplateOutcomes.NotApproved);
        if (WhatsAppReadyTemplates.Problem(ready, template) is { } problem) return Report(ReadyTemplateOutcomes.Mismatch, problem);
        if (current is not null) return Report(ReadyTemplateOutcomes.Kept);

        added[ready.Purpose] = ready.Name;
        return Report(ReadyTemplateOutcomes.Bound);
    }

    private static Result<IReadOnlyList<ReadyTemplateResultDto>> Fail(Error error) =>
        Result<IReadOnlyList<ReadyTemplateResultDto>>.Failure(error);

    // ==================== META ====================

    private static readonly Error Unreachable = Error.Validation("Meta'ya ulaşılamadı; biraz sonra yeniden deneyin.");

    /// <summary>Hesaptaki onaylı şablonlar. Adres Meta'nın yanıtından değil, imleçle burada kurulur.</summary>
    private async Task<Result<IReadOnlyList<ApprovedMetaTemplate>>> FetchApprovedAsync(Guid tenantId, string account, string token, CancellationToken ct)
    {
        var templates = new List<ApprovedMetaTemplate>();
        string? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var url = $"{GraphBase}{account}/message_templates?status=APPROVED&limit={PageSize}&fields={Fields}"
                      + (after is null ? string.Empty : $"&after={Uri.EscapeDataString(after)}");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await _httpFactory.CreateClient("WhatsApp").SendAsync(request, timeout.Token);
                var body = await response.Content.ReadAsStringAsync(timeout.Token);
                if (!response.IsSuccessStatusCode)
                    return Result<IReadOnlyList<ApprovedMetaTemplate>>.Failure(GraphFailure(tenantId, (int)response.StatusCode, body));

                using var document = JsonDocument.Parse(body);
                after = ReadPage(document.RootElement, templates);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("[WhatsApp] Şablon listesi zaman aşımına uğradı ({Tenant}).", tenantId);
                return Result<IReadOnlyList<ApprovedMetaTemplate>>.Failure(Unreachable);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning("[WhatsApp] Şablon listesi alınamadı ({Tenant}): {Error}", tenantId, ex.Message);
                return Result<IReadOnlyList<ApprovedMetaTemplate>>.Failure(Unreachable);
            }
            catch (JsonException)
            {
                _logger.LogWarning("[WhatsApp] Şablon listesi okunamadı ({Tenant}): Meta yanıtı JSON değil.", tenantId);
                return Result<IReadOnlyList<ApprovedMetaTemplate>>.Failure(Unreachable);
            }
            if (string.IsNullOrEmpty(after)) break;
        }
        return Result<IReadOnlyList<ApprovedMetaTemplate>>.Success(templates);
    }

    /// <summary>Sayfadaki şablonları ekler; sonraki sayfa varsa imlecini döndürür.</summary>
    private static string? ReadPage(JsonElement root, List<ApprovedMetaTemplate> templates)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var node in data.EnumerateArray())
                if (WhatsAppReadyTemplates.Parse(node) is { } template) templates.Add(template);
        }
        return root.TryGetProperty("paging", out var paging) && paging.ValueKind == JsonValueKind.Object
               && paging.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String
               && paging.TryGetProperty("cursors", out var cursors) && cursors.ValueKind == JsonValueKind.Object
               && cursors.TryGetProperty("after", out var cursor) && cursor.ValueKind == JsonValueKind.String
            ? cursor.GetString()
            : null;
    }

    /// <summary>Graph hatasını anlaşılır mesaja çevirir; ayrıntı yalnız günlüğe (anahtarsız).</summary>
    private Error GraphFailure(Guid tenantId, int status, string body)
    {
        var (code, subcode) = GraphCode(body);
        _logger.LogWarning("[WhatsApp] Şablon listesi Meta'dan alınamadı ({Tenant}): HTTP {Status}, Graph kodu {Code}/{Subcode}.", tenantId, status, code, subcode);
        return (code, subcode) switch
        {
            // 100/33: nesne yok (hesap kimliği yanlış); 100 başka alt kodla geçersiz parametredir.
            (100, 33) => Error.Validation("WhatsApp Business hesap kimliği (WABA) Meta'da bulunamadı. Platform yöneticisi denetlemeli."),
            (190, _) => Error.Validation("WhatsApp erişim anahtarı geçersiz ya da süresi dolmuş. Platform yöneticisi yenilemeli."),
            (3 or 10 or 200 or 294, _) => Error.Validation(
                "Erişim anahtarının şablonları okuma izni (whatsapp_business_management) yok. Platform yöneticisi bu izni vermeli."),
            (4 or 17 or 32 or 613 or 80008, _) => Error.Validation("Meta şu an çok fazla istek alıyor; biraz sonra yeniden deneyin."),
            _ => Error.Validation("Şablonlar Meta'dan alınamadı; biraz sonra yeniden deneyin."),
        };
    }

    private static (int? Code, int? Subcode) GraphCode(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object) return (null, null);
            return (Number(error, "code"), Number(error, "error_subcode"));
        }
        catch (JsonException)
        {
            // Gövde JSON değil (ör. ara sunucunun HTML sayfası): kodsuz değerlendirilir, HTTP durumu günlüğe yazılır.
            return (null, null);
        }
    }

    private static int? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
}
