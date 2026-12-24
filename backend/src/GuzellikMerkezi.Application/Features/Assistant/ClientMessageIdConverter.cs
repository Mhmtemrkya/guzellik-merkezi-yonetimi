using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GuzellikMerkezi.Application.Features.Assistant;

/// <summary>
/// İstemcinin mesaj kimliği (aynı mesajın ikinci gönderimini ayırt eder). Mağazadaki mobil sürümler GUID yerine "zaman-rastgele"
/// metni gönderir; varsayılan okuyucu bunu reddettiği için telefonda Maydi hiçbir soruya cevap veremiyordu. Böyle bir metinden
/// her seferinde AYNI GUID türetilir: yeniden gönderim yine aynı mesaj sayılır.
/// </summary>
public sealed class ClientMessageIdConverter : JsonConverter<Guid?>
{
    private const int MaxLength = 100;

    public override Guid? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.String) throw new JsonException("Mesaj kimliği metin olmalıdır.");
        var text = reader.GetString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.Length > MaxLength) throw new JsonException("Mesaj kimliği çok uzun.");
        return Guid.TryParse(text, out var id) ? id : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));
    }

    public override void Write(Utf8JsonWriter writer, Guid? value, JsonSerializerOptions options)
    {
        if (value is { } id) writer.WriteStringValue(id);
        else writer.WriteNullValue();
    }
}
