using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GuzellikMerkezi.Application.Abstractions;
using GuzellikMerkezi.Application.Features.WhatsApp;
using GuzellikMerkezi.Infrastructure.Background;
using GuzellikMerkezi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace GuzellikMerkezi.Infrastructure.Services;

/// <summary>
/// Kuyruktaki iletim: Meta'nın ham gövdesi ve imza başlığı. <paramref name="Target"/> boşsa hedef Chatwoot'tur (eski
/// işler de böyledir), doluysa ortak numarayı kullanan öteki Asist'in webhook adresidir.
/// </summary>
public sealed record ChatwootRelayJob(string Body, string Signature, string? Target = null);

/// <summary>
/// OLAYLAR ÖNCE BEAUTYASIST'E — Chatwoot'a ham iletim (bkz. <see cref="IWhatsAppEventRelay"/>).
///
/// <para>
/// <b>Önce doğrudan, olmazsa kuyruk:</b> her giden mesaj ~3 durum olayı üretir; toplu hatırlatmada yüzlerce olay
/// kalıcı kuyruğu (hatırlatma, push, KVKK işleriyle ortak) tıkardı. Olağan yolda iletim istek içinde kısa zaman
/// aşımıyla yapılır; yalnız başarısız olan kuyruğa düşer (uzun yeniden deneme, sonra Sistem sayfasında görünür).
/// Kuyruğa da yazılamazsa istisna yukarı çıkar: Meta 200 almaz ve olayı yeniden gönderir — olay kaybolmaz.
/// </para>
/// <para>
/// <b>Bayt bayt aynı:</b> Chatwoot <c>X-Hub-Signature-256</c>'yı uygulama sırrıyla HAM gövde üzerinde doğrular.
/// BeautyAsist imzayı aynı UTF-8 baytları üzerinde doğruladığı için (doğrulama geçtiyse) bu baytlar Meta'nın
/// imzaladıklarıyla aynıdır; gövde yeniden serileştirilmez, başlık değiştirilmez.
/// </para>
/// <para>
/// <b>ORTAK NUMARADAKİ ÖTEKİ ASİST (22 Ara 2026):</b> Meta olayı tek adrese yollar. DoctorAsist aynı numaradan mesaj
/// atıyor, ama hastanın "Geleceğim / Gelemeyeceğim / Ertele" yanıtı yalnız buraya geliyordu; randevu "Planlandı" kalıyordu.
/// <c>WhatsApp:EventForwards</c> altındaki her adrese, YALNIZ yazılı numaranın olayları aynı bayt ve imzayla iletilir
/// (alan uygulama sırrıyla kendisi doğrular). Her hedef ayrı denenir: birinin kesintisi ötekini tekrar ettirmez.
/// </para>
/// </summary>
public sealed class ChatwootEventRelay : IWhatsAppEventRelay
{
    public const string HttpClientName = "ChatwootRelay";

    /// <summary>İstek yolundaki (Meta bekliyor) doğrudan deneme süresi.</summary>
    public static readonly TimeSpan InlineTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Kuyruktan yapılan denemenin süresi.</summary>
    public static readonly TimeSpan QueuedTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Kuyruk deneme hakkı: 30 sn·2^n bekleme ile ≈ 4 saatlik Chatwoot kesintisine dayanır; sonra iş "başarısız"
    /// olur ve Platform › Sistem › Arka plan iş kuyruğu'ndan elle yeniden denenebilir.
    /// </summary>
    public const int MaxAttempts = 10;

    private readonly GuzellikDbContext _db;
    private readonly IHttpClientFactory _http;
    private readonly IDurableJobQueue _queue;
    private readonly ILogger<ChatwootEventRelay> _logger;
    private readonly IReadOnlyList<EventForward> _forwards;

    /// <summary>Ortak numarayı kullanan öteki Asist: webhook adresi ve olayları istenen numara (phone_number_id).</summary>
    private sealed record EventForward(string Url, string PhoneNumberId);

    public ChatwootEventRelay(GuzellikDbContext db, IHttpClientFactory http, IDurableJobQueue queue, ILogger<ChatwootEventRelay> logger,
        IConfiguration? config = null)
    {
        // Yalnız sunucu ayarından okunur (panelden değiştirilemez): müşteri mesajları bu adrese gider.
        _forwards = config?.GetSection("WhatsApp:EventForwards").GetChildren()
            .Select(x => new EventForward(x["Url"]?.Trim() ?? "", x["PhoneNumberId"]?.Trim() ?? ""))
            .Where(x => x.Url.Length > 0 && x.PhoneNumberId.Length > 0)
            .ToList() ?? [];
        _db = db;
        _http = http;
        _queue = queue;
        _logger = logger;
    }

    public async Task RelayAsync(string payloadJson, string signatureHeader, CancellationToken ct = default)
    {
        // Target null = Chatwoot. Chatwoot iletimi kapalı olsa da öteki Asist olayını alır.
        var targets = new List<(string? Target, string Url)>();
        if (await RelayUrlAsync(ct) is { } chatwoot) targets.Add((null, chatwoot));
        targets.AddRange(ForwardsFor(payloadJson).Select(url => ((string?)url, url)));
        if (targets.Count == 0) return;

        // Birlikte denenir: yavaş bir hedef Meta'ya yanıtı hedef sayısı kadar geciktirmez.
        var delivered = await Task.WhenAll(targets.Select(x => TryPostAsync(x.Url, payloadJson, signatureHeader, ct)));

        // Kuyruğa da yazılamazsa istisna YUKARI çıkar (yutulmaz): Meta 200 almaz → olayı yeniden gönderir.
        // Yazımlar SIRAYLA: kuyruk istekle aynı veritabanı bağlamını kullanır.
        for (var i = 0; i < targets.Count; i++)
        {
            if (delivered[i]) continue;
            await _queue.EnqueueAsync(DurableJobTypes.ChatwootRelay,
                new ChatwootRelayJob(payloadJson, signatureHeader, targets[i].Target), MaxAttempts, ct);
        }
    }

    private async Task<bool> TryPostAsync(string url, string payloadJson, string signatureHeader, CancellationToken ct)
    {
        try
        {
            var status = await PostAsync(url, payloadJson, signatureHeader, InlineTimeout, ct);
            if (status is >= 200 and < 300) return true;
            _logger.LogWarning("[Olay iletimi] {Host} HTTP {Status} döndü — olay kuyruğa alındı, yeniden denenecek.", HostOf(url), status);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw; // istek iptal edildi: Meta 200 almadı, yeniden gönderecek
            _logger.LogWarning("[Olay iletimi] {Host} adresine doğrudan iletilemedi ({Error}) — olay kuyruğa alındı.", HostOf(url), ex.Message);
        }
        return false;
    }

    private static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "geçersiz adres";

    /// <summary>Bu olayı isteyen öteki Asist'ler: olaydaki numaralardan biri ayardaki numaraysa.</summary>
    private IReadOnlyList<string> ForwardsFor(string payloadJson)
    {
        if (_forwards.Count == 0) return [];
        var numbers = PhoneNumberIds(payloadJson);
        return _forwards.Where(x => numbers.Contains(x.PhoneNumberId)).Select(x => x.Url).Distinct(StringComparer.Ordinal).ToList();
    }

    private static HashSet<string> PhoneNumberIds(string payloadJson)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            foreach (var entry in Items(doc.RootElement, "entry"))
                foreach (var change in Items(entry, "changes"))
                    if (change.ValueKind == JsonValueKind.Object && change.TryGetProperty("value", out var value)
                        && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("metadata", out var metadata)
                        && metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("phone_number_id", out var id)
                        && id.ValueKind == JsonValueKind.String && id.GetString() is { } number)
                        found.Add(number);
        }
        catch (JsonException)
        {
            // Bozuk gövdenin numarası yoktur; Chatwoot'a yine olduğu gibi gider.
            return found;
        }
        return found;

        static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray() : [];
    }

    public async Task SendQueuedAsync(string payloadJson, string signatureHeader, string? target = null, CancellationToken ct = default)
    {
        // Öteki Asist'in adresi yalnız ayarda hâlâ duruyorsa kullanılır: kuyruktaki eski adrese müşteri mesajı gitmez.
        var url = target is null ? await RelayUrlAsync(ct) : _forwards.FirstOrDefault(x => x.Url == target)?.Url;
        if (url is null)
        {
            _logger.LogInformation("[Olay iletimi] İletim adresi kaldırılmış — kuyruktaki olay iletilmeden kapatıldı.");
            return;
        }

        var status = await PostAsync(url, payloadJson, signatureHeader, QueuedTimeout, ct);
        if (status is < 200 or >= 300)
            throw new HttpRequestException($"Olay iletimi ({HostOf(url)}) HTTP {status} döndü.");
    }

    private async Task<string?> RelayUrlAsync(CancellationToken ct)
    {
        var url = await _db.PlatformIntegrationSettings.AsNoTracking()
            .Select(p => p.ChatwootRelayUrl)
            .FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(url) ? null : url;
    }

    private async Task<int> PostAsync(string url, string payloadJson, string signatureHeader, TimeSpan timeout, CancellationToken ct)
    {
        // HER GÖNDERİMDE yeniden doğrulanır: ad kayıttan sonra iç bir adrese çözülecek şekilde değiştirilmiş olabilir.
        if (OutboundEndpointGuard.ValidateRelayUrl(url) is { } error) throw new InvalidOperationException(error);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(payloadJson)),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("X-Hub-Signature-256", signatureHeader);

        using var response = await _http.CreateClient(HttpClientName)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        return (int)response.StatusCode;
    }
}
