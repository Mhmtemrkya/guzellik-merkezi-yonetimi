namespace GuzellikMerkezi.Domain.Billing;

/// <summary>
/// EK KREDİ FİYATI (kullanıcı kararı 26 Ara 2026: "kredi alımında KDV'yi unutmuşuz"). Platformun girdiği paket ve birim
/// fiyatları — abonelik fiyatları gibi — KDV HARİÇTİR; kurumun ödeyeceği tutar bunun KDV eklenmiş hâlidir ve YALNIZ
/// burada hesaplanır. Satın alma kaydına, ödeme sayfasına ve faturaya giden tutar KDV DAHİL olandır.
/// </summary>
public static class CreditPricing
{
    public const decimal VatRate = SubscriptionPricing.DefaultVatRate;

    /// <summary>KDV oranı, tam sayı yüzde (gösterim ve Maydanoz sözleşmesi için).</summary>
    public const int VatPercent = (int)(VatRate * 100m);

    /// <summary>Kuruşa yuvarlı KDV hariç tutar.</summary>
    public static decimal Net(decimal price) => decimal.Round(price, 2, MidpointRounding.AwayFromZero);

    /// <summary>Paket dışı alımın KDV hariç tutarı: kredi × birim fiyat (birim fiyat 4 hanelidir, yalnız toplam yuvarlanır).</summary>
    public static decimal Net(decimal credits, decimal unitPrice) => Net(credits * unitPrice);

    /// <summary>Ödenecek tutar: kuruşa yuvarlı net + kuruşa yuvarlı KDV.</summary>
    public static decimal WithVat(decimal price)
    {
        var net = Net(price);
        return net + decimal.Round(net * VatRate, 2, MidpointRounding.AwayFromZero);
    }
}
