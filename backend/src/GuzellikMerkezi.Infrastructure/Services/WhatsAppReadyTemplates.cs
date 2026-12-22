using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GuzellikMerkezi.Domain.Entities;

namespace GuzellikMerkezi.Infrastructure.Services;

/// <summary>BeautyAsist'in Meta'daki hazır şablonu ve gönderimin ondan beklediği biçim.</summary>
/// <param name="Parameters">
/// Gönderimin {{1}}'den başlayarak doldurduğu değişkenler. Sıra <see cref="WhatsAppService"/>'te SABİTTİR; burası yalnız sayıyı
/// denetlemek ve uyuşmazlığı anlatmak içindir.
/// </param>
/// <param name="DocumentHeader">KVKK isteği aydınlatma metnini PDF başlığıyla gönderir: şablon belge başlıklı OLMALI.</param>
/// <param name="BoundName">Kurumda bağlı şablon adı.</param>
internal sealed record ReadyWhatsAppTemplate(
    string Purpose, string Title, string Description, string Name,
    IReadOnlyList<string> Parameters, bool DocumentHeader, Func<WhatsAppSettings, string?> BoundName)
{
    /// <summary>Şablon adı kodda sabit: kaydedilecek ayar yoktur, yalnız Meta'daki durumu denetlenir.</summary>
    public bool FixedInCode { get; init; }
}

/// <summary>Meta'daki onaylı şablonun gönderimle uyumunu belirleyen özeti.</summary>
internal sealed record ApprovedMetaTemplate(
    string Name, string Language, string Category, string? HeaderFormat, bool HeaderHasVariable,
    IReadOnlyList<string> BodyPlaceholders, bool HasVariableButton);

/// <summary>Hazır şablon listesi, Meta yanıtının okunması ve uyum denetimi. Saf mantık; ağ ve veritabanı <see cref="WhatsAppTemplateService"/>'te.</summary>
internal static partial class WhatsAppReadyTemplates
{
    public const string Reminder = "reminder";
    public const string Kvkk = "kvkk";
    public const string WaitlistOffer = "waitlist-offer";
    public const string WaitlistActivated = "waitlist-activated";
    public const string Rating = "rating";
    public const string PaymentDue = "payment-due";

    /// <summary>Hazır şablonların Meta'daki dili.</summary>
    public const string Language = "tr";

    private static readonly string[] SlotParameters = ["ad", "tarih", "saat", "hizmet", "kurum"];
    private static readonly string[] LinkParameters = ["ad", "kurum", "bağlantı"];

    public static readonly IReadOnlyList<ReadyWhatsAppTemplate> All =
    [
        new(Reminder, "Randevu hatırlatma", "Randevudan önce gider; müşterinin yanıtı randevuya işlenir.",
            "randevu_hatirlatma", SlotParameters, false, s => s.ReminderTemplateName),
        new(Kvkk, "KVKK onay isteği", "Aydınlatma metnini PDF olarak gönderir; ONAYLIYORUM yanıtı kaydedilir.",
            "kvkk_consent", LinkParameters, true, s => s.KvkkTemplateName),
        new(WaitlistOffer, "Bekleme listesi: yer açıldı", "Boşalan saati bekleme listesindeki müşteriye önerir.",
            "bekleme_teklif", SlotParameters, false, s => s.WaitlistOfferTemplateName),
        new(WaitlistActivated, "Bekleme listesi: randevu oluştu", "Bekleme listesinden oluşan randevuyu bildirir.",
            "bekleme_onay", SlotParameters, false, s => s.WaitlistActivatedTemplateName),
        new(Rating, "Değerlendirme bağlantısı", "Tamamlanan randevudan sonra değerlendirme bağlantısını gönderir.",
            "degerlendirme", LinkParameters, false, s => s.RatingTemplateName),
        new(PaymentDue, "Ödeme hatırlatması", "Vadesi gelen taksidi hatırlatır.",
            WhatsAppService.PaymentDueTemplateName, ["ad", "kurum"], false, _ => WhatsAppService.PaymentDueTemplateName) { FixedInCode = true },
    ];

    [GeneratedRegex(@"\{\{\s*([^{}]*?)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderPattern();

    private static IReadOnlyList<string> Placeholders(string? text) =>
        string.IsNullOrEmpty(text)
            ? []
            : PlaceholderPattern().Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>Graph API'nin <c>message_templates</c> listesindeki tek öğe; adı ya da dili yoksa, onaylı değilse null.</summary>
    public static ApprovedMetaTemplate? Parse(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object) return null;
        var name = Str(node, "name");
        var language = Str(node, "language");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(language)) return null;
        if (!string.Equals(Str(node, "status"), "APPROVED", StringComparison.OrdinalIgnoreCase)) return null;

        string? headerFormat = null, headerText = null, body = null;
        var variableButton = false;
        if (node.TryGetProperty("components", out var components) && components.ValueKind == JsonValueKind.Array)
        {
            foreach (var component in components.EnumerateArray())
            {
                if (component.ValueKind != JsonValueKind.Object) continue;
                switch ((Str(component, "type") ?? string.Empty).ToUpperInvariant())
                {
                    case "HEADER":
                        headerFormat = (Str(component, "format") ?? "TEXT").ToUpperInvariant();
                        headerText = Str(component, "text");
                        break;
                    case "BODY":
                        body = Str(component, "text");
                        break;
                    case "BUTTONS":
                        variableButton = component.TryGetProperty("buttons", out var buttons) && buttons.ValueKind == JsonValueKind.Array
                            && buttons.EnumerateArray().Any(NeedsParameter);
                        break;
                }
            }
        }
        return new ApprovedMetaTemplate(name.Trim(), language.Trim(), (Str(node, "category") ?? string.Empty).ToUpperInvariant(),
            headerFormat, Placeholders(headerText).Count > 0, Placeholders(body), variableButton);
    }

    /// <summary>Gönderim düğme bileşeni yollamaz: hızlı yanıt, telefon ve sabit bağlantı dışındaki düğme parametre ister.</summary>
    private static bool NeedsParameter(JsonElement button)
    {
        if (button.ValueKind != JsonValueKind.Object) return true;
        return (Str(button, "type") ?? string.Empty).ToUpperInvariant() switch
        {
            "QUICK_REPLY" or "PHONE_NUMBER" => false,
            "URL" => Placeholders(Str(button, "url")).Count > 0,
            _ => true,
        };
    }

    /// <summary>
    /// Onaylı şablon, gönderimin yolladığı parametrelerle gider mi? Gitmezse sebebi. Meta parametre sayısı ya da başlığı
    /// uymayan gönderimi reddeder; bu yüzden uyumsuz şablon bağlanmaz.
    /// </summary>
    public static string? Problem(ReadyWhatsAppTemplate ready, ApprovedMetaTemplate template)
    {
        if (template.Category != "UTILITY")
            return $"Meta bu şablonu işlem (UTILITY) türünde değil, {(template.Category.Length == 0 ? "bilinmeyen" : template.Category)} türünde onaylamış.";
        if (ready.DocumentHeader && template.HeaderFormat != "DOCUMENT")
            return "Şablonun belge başlığı yok; KVKK metni PDF olarak eklenemez.";
        if (!ready.DocumentHeader && template.HeaderFormat is not (null or "TEXT"))
            return "Şablonun başlığı belge, görsel ya da konum istiyor; bu mesajda yalnız metin gönderilir.";
        if (template.HeaderHasVariable) return "Şablonun başlığında değişken var; başlık değişkeni gönderilmiyor.";
        if (template.HasVariableButton) return "Şablondaki düğme değişken istiyor; düğme değişkeni gönderilmiyor.";
        if (!IsPositional(template.BodyPlaceholders, ready.Parameters.Count))
            return $"Şablonda {{{{1}}}}…{{{{{ready.Parameters.Count}}}}} sırasıyla {ready.Parameters.Count} değişken olmalı ({string.Join(", ", ready.Parameters)}).";
        return null;
    }

    /// <summary>Yer tutucular tam olarak {{1}}…{{count}} mi (metindeki geçiş sırası önemsiz; adlandırılmış olan sayılmaz).</summary>
    private static bool IsPositional(IReadOnlyList<string> placeholders, int count) =>
        placeholders.Count == count
        && Enumerable.Range(1, count).All(n => placeholders.Contains(n.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal));

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
