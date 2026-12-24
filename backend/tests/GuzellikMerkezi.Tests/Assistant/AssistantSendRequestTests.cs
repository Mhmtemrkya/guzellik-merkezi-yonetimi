using System.Text.Json;
using GuzellikMerkezi.Application.Features.Assistant;

namespace GuzellikMerkezi.Tests.Assistant;

/// <summary>
/// İstemcinin gönderdiği mesaj gövdesi. Mağazadaki mobil sürümler mesaj kimliğini GUID değil "zaman-rastgele" metni olarak üretir;
/// sunucu bunu reddederse telefonda Maydi hiçbir soruya cevap veremez.
/// </summary>
public sealed class AssistantSendRequestTests
{
    private static AssistantSendRequest Read(string clientMessageId) =>
        JsonSerializer.Deserialize<AssistantSendRequest>(
            $$"""{"conversationId":null,"message":"merhaba","clientMessageId":{{clientMessageId}},"context":{"route":null,"storeBuild":true,"allowAi":true} }""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public void AWebClientId_IsReadAsIs()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, Read($"\"{id}\"").ClientMessageId);
        Assert.Null(Read("null").ClientMessageId);
        Assert.Null(Read("\"\"").ClientMessageId);
    }

    [Fact]
    public void AnOldMobileId_IsAccepted_AndStaysTheSameOnRetry()
    {
        var first = Read("\"1766550000123456-918273645\"").ClientMessageId;
        Assert.NotNull(first);
        Assert.Equal(first, Read("\"1766550000123456-918273645\"").ClientMessageId);
        Assert.NotEqual(first, Read("\"1766550000123456-918273646\"").ClientMessageId);
    }
}
