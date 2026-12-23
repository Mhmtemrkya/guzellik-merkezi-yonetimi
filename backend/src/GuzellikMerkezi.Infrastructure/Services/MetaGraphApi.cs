namespace GuzellikMerkezi.Infrastructure.Services;

/// <summary>
/// Meta Graph API adresi TEK YERDE: gönderim, medya yükleme ve şablon okuma aynı sürümü kullanır.
/// </summary>
/// <remarks>
/// Meta her sürümü yaklaşık iki yıl sonra kaldırır; v21.0 için son gün 21 Ocak 2027'ydi. Süresi dolan sürüme giden
/// çağrı, ayaktaki en eski sürümde çalıştırılır: hata vermeden davranış değişebilir. Bu yüzden sürüm, takvimi
/// (developers.facebook.com › Graph API › Changelog) dolmadan bilerek yükseltilir. v27.0: 4 Kasım 2026.
/// </remarks>
internal static class MetaGraphApi
{
    public const string BaseUrl = "https://graph.facebook.com/v27.0/";
}
