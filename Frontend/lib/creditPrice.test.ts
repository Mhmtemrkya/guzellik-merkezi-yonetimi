import { describe, expect, it } from 'vitest'
import { creditPriceWithVat, customCreditPrice } from './creditPrice'

/** Satırlar sunucudaki CreditPricingTests ile aynıdır: ekranda görünen tutar, tahsil edilen tutardır. */
describe('kredi fiyatı', () => {
  it.each([[150, 180], [350, 420], [490, 588], [1750, 2100], [4500, 5400], [0, 0], [0.01, 0.01], [99.99, 119.99]])(
    'paket: %d ₺ + KDV = %d ₺', (net, payable) => expect(creditPriceWithVat(net)).toBe(payable))

  it.each([[1000, 0.15, 180], [3, 0.17, 0.61], [1, 0.15, 0.18], [7, 0.1234, 1.03], [1000, 0.0333, 39.96]])(
    'özel miktar: %d kredi × %d ₺ + KDV = %d ₺', (credits, unit, payable) => expect(customCreditPrice(credits, unit)).toBe(payable))
})
