import { describe, expect, it } from 'vitest'
import { usageWithTier, withTierCapacity } from './tierUsage'
import type { TenantUsage, TierAllowance, UsageMetric } from './types'

const metric = (over: Partial<UsageMetric> = {}): UsageMetric => ({ key: 'customers', label: 'Kayıt', used: 40, limit: -1,
  isUnlimited: true, percent: 0, isOver: false, isWarning: false, ...over })
const allowance = (count: number, capacity: number | null, allowed = true): TierAllowance => ({ dimension: 'Customers', allowed, count,
  capacity, canPurchase: false, chargeMethod: 'None' })
const usage = (metrics: UsageMetric[]): TenantUsage => ({ tenantId: '', tenantName: '', subscriptionPlanId: null, planName: '', planKey: '',
  planMonthlyPriceTRY: 0, metrics, hasOverflow: false, hasWarning: false, maxPercent: 20 })

describe('kota çubuğu ödenmiş kademeyi gösterir', () => {
  it('sınırsız görünen metrik gerçek sınırıyla yazılır', () => {
    expect(withTierCapacity(metric(), allowance(40, 10_000))).toMatchObject({ used: 40, limit: 10_000, percent: 0, isUnlimited: false, isOver: false })
    expect(withTierCapacity(metric(), allowance(9_000, 10_000))).toMatchObject({ percent: 90, isWarning: true, isOver: false })
    expect(withTierCapacity(metric(), allowance(10_000, 10_000, false))).toMatchObject({ percent: 100, isOver: true, isWarning: false })
  })

  it('kademesi olmayan ya da okunamayan kota metriği değiştirmez', () => {
    expect(withTierCapacity(metric(), null)).toEqual(metric())
    expect(withTierCapacity(metric(), allowance(40, null))).toEqual(metric())
  })

  it('paketin kendi sınırı daha düşükse o kalır', () => {
    const strict = metric({ limit: 500, isUnlimited: false, percent: 8 })
    expect(withTierCapacity(strict, allowance(40, 10_000))).toEqual(strict)
  })

  it('uyarı ve en yüksek yüzde aynı sayıdan çıkar; öteki metriklere dokunulmaz', () => {
    const staff = metric({ key: 'staff', limit: 10, used: 2, percent: 20, isUnlimited: false })
    const full = usageWithTier(usage([metric(), staff]), allowance(10_000, 10_000, false))
    expect(full).toMatchObject({ hasOverflow: true, hasWarning: false, maxPercent: 100 })
    expect(full.metrics[1]).toEqual(staff)
    expect(usageWithTier(usage([staff]), null)).toEqual(usage([staff]))
    expect(usageWithTier(usage([]), null).maxPercent).toBe(20)
  })
})
