import type { TenantUsage, TierAllowance, UsageMetric } from '@/lib/types'

/**
 * Müşteri metriğinin sınırı paket alanından (çoğu pakette sınırsız) değil ÖDENMİŞ kademeden gelir: "∞" yazan çubuğun
 * yanında "10.000 sınırı doldu" kartı çelişirdi. Paketin kendi sınırı daha düşükse o geçerlidir ve metrik değişmez.
 */
export function withTierCapacity(metric: UsageMetric, allowance: TierAllowance | null): UsageMetric {
  if (!allowance || allowance.capacity == null) return metric
  const capacity = allowance.capacity
  if (!metric.isUnlimited && metric.limit <= capacity) return metric
  const percent = capacity > 0 ? Math.min(100, Math.round((allowance.count / capacity) * 100)) : 100
  return {
    ...metric,
    used: allowance.count,
    limit: capacity,
    percent,
    isUnlimited: false,
    isOver: !allowance.allowed,
    isWarning: allowance.allowed && percent >= 90,
  }
}

/** Kullanım özetine ödenmiş kademeyi işler; uyarı rozeti ve en yüksek yüzde de aynı sayıdan çıkar. */
export function usageWithTier(usage: TenantUsage, customers: TierAllowance | null): TenantUsage {
  const metrics = usage.metrics.map((m) => (m.key === 'customers' ? withTierCapacity(m, customers) : m))
  const hasOverflow = usage.hasOverflow || metrics.some((m) => m.isOver)
  return {
    ...usage,
    metrics,
    hasOverflow,
    hasWarning: !hasOverflow && (usage.hasWarning || metrics.some((m) => m.isWarning)),
    maxPercent: Math.max(usage.maxPercent, ...metrics.map((m) => m.percent)),
  }
}
