/**
 * EK KREDİ FİYATI (26 Ara 2026): platformun girdiği paket ve birim fiyatları KDV HARİÇTİR, kurum KDV dahil tutarı öder.
 * Buradaki hesap yalnız GÖSTERİMDİR — tahsil edilen tutarı sunucu hesaplar (CreditPricing) — ama aynı kuruşu bulmalıdır:
 * net kuruşa yuvarlanır, KDV net üzerinden ayrıca yuvarlanır. Ara hesap tam sayıyla yapılır (0,17 × 3 gibi ondalık kaymasın).
 */
export const CREDIT_VAT_RATE = 0.2

/** KDV hariç fiyattan (₺) ödenecek tutar (₺). */
export function creditPriceWithVat(net: number, vatRate: number = CREDIT_VAT_RATE): number {
  const kurus = Math.round(Math.round(net * 10_000) / 100)
  return (kurus + vatKurus(kurus, vatRate)) / 100
}

/** Paket dışı miktarın ödenecek tutarı (₺): birim fiyat 4 hanelidir, yalnız toplam yuvarlanır. */
export function customCreditPrice(credits: number, unitPrice: number, vatRate: number = CREDIT_VAT_RATE): number {
  const kurus = Math.round((credits * Math.round(unitPrice * 10_000)) / 100)
  return (kurus + vatKurus(kurus, vatRate)) / 100
}

const vatKurus = (netKurus: number, vatRate: number) => Math.round((netKurus * Math.round(vatRate * 100)) / 100)
