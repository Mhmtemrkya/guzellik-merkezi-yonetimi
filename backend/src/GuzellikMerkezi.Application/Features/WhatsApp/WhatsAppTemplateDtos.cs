using GuzellikMerkezi.Application.Common;

namespace GuzellikMerkezi.Application.Features.WhatsApp;

/// <summary>Bir sistem mesajının bağlı Meta şablonu (Bildirimler › WhatsApp şablonları).</summary>
/// <param name="Purpose">reminder, kvkk, waitlist-offer, waitlist-activated, rating, payment-due.</param>
/// <param name="TemplateName">Gönderimde kullanılan şablon adı; bağlı değilse null.</param>
/// <param name="ReadyTemplateName">Bu mesajın BeautyAsist'teki hazır şablonu.</param>
public sealed record WhatsAppTemplateBindingDto(
    string Purpose, string Title, string Description, string? TemplateName, string ReadyTemplateName);

/// <summary>"Hazır şablonları ekle"nin tek mesajdaki sonucu.</summary>
public static class ReadyTemplateOutcomes
{
    /// <summary>Hazır şablon bu istekte bağlandı.</summary>
    public const string Bound = "bound";

    /// <summary>Bağlı şablona dokunulmadı: hazır şablon zaten bağlı ve Meta'da geçerli ya da başka bir ad seçilmiş.</summary>
    public const string Kept = "kept";

    /// <summary>Hazır şablon kurumun WhatsApp hesabında yok ya da Meta onaylamadı.</summary>
    public const string NotApproved = "not_approved";

    /// <summary>Aynı adlı şablon var ama gönderimin doldurduğu değişkenlere, başlığa ya da türe uymuyor.</summary>
    public const string Mismatch = "mismatch";
}

/// <param name="TemplateName">Bağlı kalan şablon; hiçbiri bağlı değilse hazır şablonun adı.</param>
/// <param name="Outcome"><see cref="ReadyTemplateOutcomes"/>.</param>
/// <param name="Reason">Uyuşmazlığın sebebi (yalnız mismatch).</param>
public sealed record ReadyTemplateResultDto(
    string Purpose, string Title, string TemplateName, string ReadyTemplateName, string Outcome, string? Reason);

/// <summary>
/// Meta'daki HAZIR şablonlar. Şablon adlarının sahibi platformdur (bkz. <c>WhatsAppTemplateOwnershipTests</c>): kurum ad
/// yazamaz, yalnız sunucudaki sabit listeyi bağlatabilir.
/// </summary>
public interface IWhatsAppTemplateService
{
    /// <summary>Her sistem mesajının bağlı şablonu (yalnız veritabanı; Meta'ya sorulmaz).</summary>
    Task<Result<IReadOnlyList<WhatsAppTemplateBindingDto>>> GetBindingsAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>
    /// Boş olan mesajlara hazır şablonu bağlar. Şablon Meta'da onaylı ve gönderimin sabit değişken sırasına uygun değilse
    /// bağlanmaz. Seçilmiş adın üstüne YAZMAZ. Yinelenmesi zararsızdır.
    /// </summary>
    Task<Result<IReadOnlyList<ReadyTemplateResultDto>>> BindReadyTemplatesAsync(Guid tenantId, CancellationToken ct = default);
}
