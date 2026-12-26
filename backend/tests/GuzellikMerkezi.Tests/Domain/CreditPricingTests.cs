using GuzellikMerkezi.Domain.Billing;

namespace GuzellikMerkezi.Tests.Domain;

/// <summary>Ek kredi fiyatları KDV hariç tutulur; ödenecek tutar = kuruşa yuvarlı net + kuruşa yuvarlı KDV (%20).</summary>
public sealed class CreditPricingTests
{
    [Theory]
    [InlineData(150, 180)]
    [InlineData(350, 420)]
    [InlineData(490, 588)]
    [InlineData(1750, 2100)]
    [InlineData(4500, 5400)]
    [InlineData(0, 0)]
    [InlineData(0.01, 0.01)]    // KDV'si yarım kuruşun altında
    [InlineData(99.99, 119.99)] // 99,99 + 20,00
    public void The_package_price_gets_vat_on_top(decimal net, decimal payable) => Assert.Equal(payable, CreditPricing.WithVat(net));

    /// <summary>Aynı satırlar Maydanoz'un ve panelin kuruş hesabında da var (creditPrice testleri): üç taraf aynı toplamı bulmalı.</summary>
    [Theory]
    [InlineData(1000, 0.15, 150, 180)]
    [InlineData(3, 0.17, 0.51, 0.61)]
    [InlineData(1, 0.15, 0.15, 0.18)]
    [InlineData(7, 0.1234, 0.86, 1.03)]
    [InlineData(1000, 0.0333, 33.30, 39.96)]
    public void The_custom_amount_rounds_the_total_not_the_unit(decimal credits, decimal unit, decimal net, decimal payable)
    {
        Assert.Equal(net, CreditPricing.Net(credits, unit));
        Assert.Equal(payable, CreditPricing.WithVat(CreditPricing.Net(credits, unit)));
        // Sözleşmedeki tam sayı formülü (UnitPriceNetE4 / VatPercent) aynı kuruşu verir.
        var netKurus = decimal.Round(credits * (unit * 10_000m) / 100m, 0, MidpointRounding.AwayFromZero);
        var vatKurus = decimal.Round(netKurus * CreditPricing.VatPercent / 100m, 0, MidpointRounding.AwayFromZero);
        Assert.Equal(payable * 100m, netKurus + vatKurus);
    }

    [Fact]
    public void The_rate_is_the_subscription_rate() => Assert.Equal((SubscriptionPricing.DefaultVatRate, 20), (CreditPricing.VatRate, CreditPricing.VatPercent));
}
