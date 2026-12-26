'use client'

import { useCallback } from 'react'
import { useApiQuery } from '@/hooks/useApiQuery'
import { adminApi, ApiClientError } from '@/lib/apiClient'
import type { TierAllowance } from '@/lib/types'

export interface TierAllowances {
  customers: TierAllowance | null
  consent: TierAllowance | null
  /** Kota okunamadı (sunucu hatası ya da bağlantı): kart sessizce kaybolmaz, durum söylenir. */
  unavailable: boolean
}

const NONE: TierAllowances = { customers: null, consent: null, unavailable: false }

/**
 * Kayıtlı müşteri ve dijital onam kotası (sayaç + ödenmiş kapasite). Faturalama bilgisi yalnız kurum sahibine ve platforma
 * açıktır; `enabled` kapalıysa istek atılmaz. Paketim ve Ayarlar aynı kancayı kullanır: çubuk ile kart aynı sayıyı gösterir.
 */
export function useTierAllowances(tenantId: string | undefined, enabled: boolean): TierAllowances & { refresh: () => Promise<void> } {
  const { data, reload } = useApiQuery<TierAllowances>(
    async () => {
      if (!enabled) return NONE
      let unavailable = false
      const read = (request: Promise<TierAllowance>) => request.catch((error: unknown) => {
        // 4xx: bu kullanıcı kotayı göremez (kart çizilmez). Gerisi: okunamadı.
        if (!(error instanceof ApiClientError) || error.status === 0 || error.status >= 500) unavailable = true
        return null
      })
      const [customers, consent] = await Promise.all([
        read(adminApi.customerAllowance<TierAllowance>(tenantId)),
        read(adminApi.consentAllowance<TierAllowance>(tenantId)),
      ])
      return { customers, consent, unavailable }
    },
    [tenantId, enabled],
    { initialData: NONE },
  )
  const refresh = useCallback(async () => { await reload() }, [reload])
  return { ...(data ?? NONE), refresh }
}
