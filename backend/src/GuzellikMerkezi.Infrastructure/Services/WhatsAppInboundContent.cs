using System.Text;
using System.Text.Json;

namespace GuzellikMerkezi.Infrastructure.Services;

/// <summary>Gelen WhatsApp mesajının yanıt olarak okunan içeriği.</summary>
/// <param name="Text">Müşterinin yazdığı metin, bastığı düğmenin ya da seçtiği liste satırının başlığı.</param>
/// <param name="ReplyToProviderId">
/// Müşterinin yanıtladığı İŞLETME mesajının Meta kimliği (<c>context.id</c>): düğmeye basıldıysa düğmeyi taşıyan mesaj,
/// mesaj kaydırılıp yanıtlandıysa o mesaj. Yoksa ya da müşteri kendi mesajını alıntıladıysa null.
/// </param>
public sealed record WhatsAppInbound(string Text, string? ReplyToProviderId);

/// <summary>
/// Meta webhook'undaki <c>messages[]</c> öğesinden yanıt içeriğini okur (DoctorAsist 5b adım 2a'nın aktarımı).
///
/// <para>
/// <b>Neden:</b> eskiden yalnız <c>type: "text"</c> okunuyordu. Şablondaki hızlı yanıt düğmesine basan müşterinin
/// mesajı <c>type: "button"</c>, etkileşimli düğme ya da liste seçimi <c>type: "interactive"</c> gelir; bunlar sessizce
/// atılıyor, müşterinin "Geleceğim"i kayboluyordu.
/// </para>
/// <para>
/// Düğme yükü (payload) gönderimde ayarlanmaz; niyet düğmenin ETİKETİNDEN (şablonda Meta onaylı, sabit metin) kural
/// motoruyla çıkar, hangi mesaja verildiği <c>context.id</c>'den.
/// </para>
/// </summary>
public static class WhatsAppInboundContent
{
    private const string ProviderIdPrefix = "wamid.";

    /// <summary>Bundan uzun bir kimlik çözülmeye çalışılmaz (gerçek kimlikler 60–100 karakter).</summary>
    private const int MaxDecodedIdLength = 512;

    /// <summary>Mesaj anahtarının uzunluk sınırları (görülenler: API 18, telefon uygulaması 20 ve 32).</summary>
    private const int MinTokenLength = 16;
    private const int MaxTokenLength = 64;

    /// <summary>Kimliğin ikili biçiminde "uzunluk + metin" alanının işareti.</summary>
    private const byte StringField = 0x18;

    /// <summary>Okunabilen bir yanıt değilse (görsel, ses, konum, tepki, form yanıtı...) null.</summary>
    public static WhatsAppInbound? Read(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object) return null;
        var text = Str(message, "type") switch
        {
            "text" => Child(message, "text") is { } body ? Str(body, "body") : null,
            "button" => Child(message, "button") is { } button ? Str(button, "text") ?? Str(button, "payload") : null,
            "interactive" => Child(message, "interactive") is { } interactive
                             && (Child(interactive, "button_reply") ?? Child(interactive, "list_reply")) is { } reply
                ? Str(reply, "title")
                : null,
            _ => null,
        };
        return text is null ? null : new WhatsAppInbound(text, RepliedMessageId(message));
    }

    /// <summary>
    /// Yanıtlanan mesajın kimliği; boşsa null. Uzunluğa BAKILMAZ: sütuna sığmayan bir kimlik hiçbir giden mesajla
    /// eşleşmez, ama "kimlik yok" da değildir. Öyle sayılsaydı yanıt son giden mesaja kayardı.
    /// </summary>
    public static string? ReplyTo(string? providerId) => string.IsNullOrWhiteSpace(providerId) ? null : providerId;

    /// <summary>
    /// Kimliğin içindeki mesaj anahtarı (büyük harf onaltılık); çözülemezse null.
    ///
    /// <para>
    /// <b>Neden:</b> aynı mesajın kimliği iki biçimde gelebilir: telefon kapsamlı ve kullanıcı kimliği (BSUID)
    /// kapsamlı. Metinleri farklı, anahtarları aynıdır (2026 Temmuz'da canlıda görüldü: chatwoot/chatwoot#14953, #15107).
    /// Meta bu kodlamayı BELGELEMEZ; bu yüzden yalnız birebir eşleşme bulunamayınca kullanılır, çözülemeyen kimlik
    /// "eşleşmedi" sayılır. Kimlik müşterinin telefonunu içerir: GÜNLÜĞE YAZILMAZ.
    /// </para>
    /// </summary>
    public static string? MessageToken(string? providerId)
    {
        if (providerId is null || providerId.Length > MaxDecodedIdLength
            || !providerId.StartsWith(ProviderIdPrefix, StringComparison.Ordinal)) return null;
        Span<byte> buffer = stackalloc byte[MaxDecodedIdLength];
        if (!Convert.TryFromBase64String(providerId[ProviderIdPrefix.Length..], buffer, out var written)) return null;

        // Biçim: ... 0x18 <uzunluk> <anahtar> 0x00
        var data = buffer[..written];
        if (data.Length == 0 || data[^1] != 0) return null;
        for (var length = MinTokenLength; length <= MaxTokenLength && length + 3 <= data.Length; length++)
        {
            var start = data.Length - 1 - length;
            if (data[start - 1] != length || data[start - 2] != StringField) continue;
            var token = data.Slice(start, length);
            return IsHex(token) ? Encoding.ASCII.GetString(token).ToUpperInvariant() : null;
        }
        return null;
    }

    /// <summary>
    /// Müşteri KENDİ önceki mesajını alıntıladıysa (alıntının yazarı = gönderen) null: bu, işletmenin bir mesajına
    /// verilmiş yanıt değildir, düz metin gibi ele alınır.
    /// </summary>
    private static string? RepliedMessageId(JsonElement message)
    {
        if (Child(message, "context") is not { } context) return null;
        return SameAuthor(context, message, "from") || SameAuthor(context, message, "from_user_id")
            ? null
            : ReplyTo(Str(context, "id"));
    }

    private static bool SameAuthor(JsonElement context, JsonElement message, string field) =>
        Str(context, field) is { Length: > 0 } author && author == Str(message, field);

    private static bool IsHex(ReadOnlySpan<byte> value)
    {
        foreach (var b in value)
            if (!char.IsAsciiHexDigit((char)b)) return false;
        return true;
    }

    private static JsonElement? Child(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
