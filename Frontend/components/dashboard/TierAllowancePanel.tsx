'use client'

import { useRef, useState } from 'react'
import Link from 'next/link'
import { motion, type Variants } from 'framer-motion'
import { AlertTriangle, FileSignature, Loader2, Lock, Users, type LucideIcon } from 'lucide-react'
import type { useTierAllowances } from '@/hooks/useTierAllowances'
import { adminApi, ApiClientError } from '@/lib/apiClient'
import { idempotencyKey, newIdempotencySalt } from '@/lib/idempotency'
import type { TierAllowance, TierUpgradeResult } from '@/lib/types'

/**
 * KOTALAR — kayıtlı müşteri ve dijital onam: "sınırı geçen ödemeden kullanamaz".
 *
 * Kapasite yalnız ÖDENMİŞ kademeden gelir (sunucu kuralı). Kademe buradan istenir: kart varsa çekilir, yoksa açık fatura
 * kesilir ve ödenince açılır. Paketim ve Ayarlar aynı bileşeni çizer; kademesiz (sınırsız) pakette hiçbir şey görünmez.
 */

type TierKind = 'customers' | 'consent'

/** Kademe kartının boyuta göre dili — para kodu tek, yalnız metin ayrışır. */
const TIER_TEXT: Record<TierKind, {
  title: string; icon: LucideIcon; countLabel: string; unit: string; lockedBadge: string; lockedText: string; footnote: string; name: string
}> = {
  customers: {
    title: 'Kayıtlı Müşteri', icon: Users, countLabel: 'kayıtlı müşteri', unit: 'müşteri',
    lockedBadge: 'Yeni müşteri eklenemiyor',
    lockedText: 'Ödenmiş müşteri kapasitesi doldu — bu kademenin bedeli ödenmeden yeni müşteri eklenemez; online kayıt da durur.',
    footnote: 'Silinen müşteri sayaçtan düşer.', name: 'Müşteri kademesi',
  },
  consent: {
    title: 'Dijital Onam Evrakı', icon: FileSignature, countLabel: 'imzalı evrak', unit: 'evrak',
    lockedBadge: 'Yeni onam imzalatılamıyor',
    lockedText: 'Ödenmiş onam kapasitesi doldu — bu kademenin bedeli ödenmeden yeni onam imzalatılamaz.',
    footnote: 'Silinen imzalı evrak da sayılır.', name: 'Onam kademesi',
  },
}

const cardVariant: Variants = {
  hidden: { opacity: 0, y: 16 },
  visible: { opacity: 1, y: 0, transition: { duration: 0.5, ease: [0.22, 1, 0.36, 1] } },
}

/** Kuruşlu tutar — orantılı ücret küsuratlıdır; yuvarlamak onaylanan tutarı yanlış gösterirdi. */
const tlExact = (n: number) => `₺${Number(n ?? 0).toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`

export default function TierAllowancePanel({ tenantId, tiers, onChanged, payHref }: {
  tenantId?: string
  /** `useTierAllowances` sonucu; sayfadaki kullanım çubuğu da aynı veriyi kullanır. */
  tiers: ReturnType<typeof useTierAllowances>
  /** Kademe isteği sunucuya ulaştı (fatura kesilmiş olabilir): açık fatura listesi tazelensin. */
  onChanged?: () => void
  /** Açık faturanın ödendiği sayfa; kart o sayfanın dışında çizildiğinde verilir. */
  payHref?: string
}) {
  const [message, setMessage] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  // KADEME YÜKSELTME para yazar: anahtar İÇERİKTEN türer (tuz + boyut + kademe + tutar). Sonucu bilinmeyen
  // deneme aynı anahtarla tekrarlanır (ikinci ücret / fatura yazılmaz); kesin yanıtta tuz döner.
  const saltRef = useRef<Record<TierKind, string>>({ customers: newIdempotencySalt(), consent: newIdempotencySalt() })
  const [busy, setBusy] = useState<TierKind | null>(null)

  const upgrade = async (kind: TierKind) => {
    if (busy) return
    const allowance = tiers[kind]
    if (!allowance?.quote || allowance.nextTierAbove == null) return
    const text = TIER_TEXT[kind]
    const total = allowance.quote.total
    const tier = `${allowance.nextTierAbove.toLocaleString('tr-TR')} üzeri ${text.unit}`
    const question = allowance.chargeMethod === 'Card'
      ? `${text.name} (${tier}) açılacak. Bugün ${tlExact(total)} (KDV dahil, dönem sonuna kadar orantılı) kayıtlı kartınızdan${allowance.cardMasked ? ` (${allowance.cardMasked})` : ''} çekilecek. Onaylıyor musunuz?`
      : `${text.name} (${tier}) için ${tlExact(total)} (KDV dahil) tutarında fatura kesilecek. Kademe, ödeme alındığında açılır. Onaylıyor musunuz?`
    if (!confirm(question)) return
    const key = idempotencyKey(saltRef.current[kind], `${kind}-upgrade`, allowance.nextTierAbove, total)
    setBusy(kind); setMessage(null); setError(null)
    try {
      // Tip argümanı YAZILMAZ: idempotency konvansiyon kapısı çağrıyı düz metinle (ad + açılan parantez) arar.
      const result: TierUpgradeResult | null = kind === 'customers'
        ? await adminApi.purchaseCustomerUpgrade(total, tenantId, key)
        : await adminApi.purchaseConsentUpgrade(total, tenantId, key)
      saltRef.current[kind] = newIdempotencySalt()
      setMessage(result?.message || 'İşlem tamamlandı.')
      onChanged?.()
      await tiers.refresh()
    } catch (e) {
      if (e instanceof ApiClientError && e.status > 0 && e.status < 500) saltRef.current[kind] = newIdempotencySalt()
      setError(e instanceof Error && e.message ? e.message : `${text.name} yükseltilemedi.`)
      // Yanıt kaybolmuş olabilir: fatura kesildiyse açık fatura listesinde görünsün.
      onChanged?.()
      await tiers.refresh()
    } finally {
      setBusy(null)
    }
  }

  const cards = (['customers', 'consent'] as const).flatMap((kind) => {
    const allowance = tiers[kind]
    // Sınırsız ve kilitsizse gösterilecek bir şey yok.
    return allowance && !(allowance.capacity == null && allowance.allowed) ? [{ kind, allowance }] : []
  })
  if (cards.length === 0 && !tiers.unavailable && !message && !error) return null

  return (
    <section aria-labelledby="kotalar-baslik" className="space-y-3">
      <div>
        <h2 id="kotalar-baslik" className="font-display text-lg tracking-tight text-[#2A2027]">Kotalar</h2>
        <p className="text-[12px] leading-relaxed text-[#74616A]">
          Sınır dolduğunda yeni müşteri eklenemez ve yeni onam imzalatılamaz; sonraki kademenin bedeli ödenince açılır.
        </p>
      </div>
      {message && <p role="status" className="rounded-[12px] border border-emerald-200 bg-emerald-50 px-4 py-2.5 text-[12.5px] text-emerald-800">{message}</p>}
      {error && <p role="alert" className="rounded-[12px] border border-red-200 bg-red-50 px-4 py-2.5 text-[12.5px] text-red-700">{error}</p>}
      {tiers.unavailable && (
        <p role="status" className="rounded-[12px] border border-amber-200 bg-amber-50 px-4 py-2.5 text-[12.5px] text-amber-800">
          Kota bilgisi şu an okunamadı. Birkaç dakika sonra sayfayı yenileyin.
        </p>
      )}
      {cards.map(({ kind, allowance }) => (
        <TierAllowanceCard key={kind} kind={kind} allowance={allowance} busy={busy === kind} payHref={payHref} onUpgrade={() => void upgrade(kind)} />
      ))}
    </section>
  )
}

/**
 * KADEME KARTI (kayıtlı müşteri / dijital onam) — sayaç / ödenmiş kapasite, kilit durumu ve bir sonraki kademe.
 * Kapasite YALNIZ ödenmiş faturadaki kademeden gelir: fatura yolunda kilit, ödeme alınınca kalkar.
 */
function TierAllowanceCard({ kind, allowance, busy, payHref, onUpgrade }: {
  kind: TierKind; allowance: TierAllowance; busy: boolean; payHref?: string; onUpgrade: () => void
}) {
  const text = TIER_TEXT[kind]
  const Icon = text.icon
  const capacity = allowance.capacity ?? null
  const percent = capacity ? Math.min(100, Math.round((allowance.count / capacity) * 100)) : 6
  const locked = !allowance.allowed
  const near = !locked && capacity != null && percent >= 90
  const bar = locked ? 'from-rose-400 to-rose-300' : near ? 'from-amber-400 to-amber-300' : 'from-[#e0617f] to-[#f3a3bf]'
  const total = allowance.quote?.total ?? 0
  const canBuy = allowance.canPurchase && total > 0 && allowance.nextTierAbove != null
  return (
    <motion.section variants={cardVariant} initial="hidden" animate="visible"
      className={`rounded-[18px] border bg-white p-5 shadow-[0_22px_54px_-38px_rgba(150,78,104,0.46)] ${locked ? 'border-rose-200' : 'border-[#EAD8DF]'}`}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex items-center gap-2 text-[10px] font-mono uppercase tracking-widest text-[#A5556E]/75">
          <Icon className="h-3.5 w-3.5" /> {text.title}
        </div>
        {locked ? (
          <span className="inline-flex items-center gap-1 rounded-md border border-rose-300/40 bg-rose-50 px-2 py-1 text-[10px] font-semibold text-rose-700">
            <Lock className="h-3 w-3" /> {text.lockedBadge}
          </span>
        ) : near ? (
          <span className="inline-flex items-center gap-1 rounded-md border border-amber-300/40 bg-amber-50 px-2 py-1 text-[10px] font-semibold text-amber-700">
            <AlertTriangle className="h-3 w-3" /> sınıra yakın
          </span>
        ) : null}
      </div>

      <div className="mt-4 grid gap-4 lg:grid-cols-[minmax(0,1fr)_minmax(0,1.1fr)]">
        <div>
          <div className="flex items-baseline gap-2">
            <span className="font-display text-[30px] leading-none tracking-tight text-[#2A2027] tabular-nums">{allowance.count.toLocaleString('tr-TR')}</span>
            <span className="text-[13px] text-[#5A4B53]">/ {capacity != null ? capacity.toLocaleString('tr-TR') : '∞'} {text.countLabel}</span>
          </div>
          <div className="mt-3 h-2 overflow-hidden rounded-full bg-[#f7e9ee]">
            <motion.div initial={{ width: 0 }} animate={{ width: `${percent}%` }} transition={{ duration: 0.7, ease: [0.22, 1, 0.36, 1] }}
              className={`h-full rounded-full bg-gradient-to-r ${bar}`} />
          </div>
          <p className="mt-2 text-[11.5px] leading-relaxed text-[#5A4B53]">
            {allowance.paidTierAbove != null
              ? `Ödenmiş kademe: ${allowance.paidTierAbove.toLocaleString('tr-TR')} üzeri ${text.unit}.`
              : 'Ücretsiz bölüm kullanılıyor.'}{' '}
            {text.footnote}
          </p>
        </div>

        <div className={`rounded-[14px] border p-4 ${locked ? 'border-rose-200 bg-rose-50/60' : 'border-[#EAD8DF] bg-[#fff7fa]'}`}>
          {locked && <p className="text-[12px] font-semibold text-rose-700">{text.lockedText}</p>}
          {allowance.nextTierAbove != null && (
            <p className={`${locked ? 'mt-1.5' : ''} text-[12px] text-[#3E343A]`}>
              Sonraki kademe: <b>{allowance.nextTierAbove.toLocaleString('tr-TR')} üzeri {text.unit}</b>
              {allowance.nextTierMonthlyFee != null && <> · {tlExact(allowance.nextTierMonthlyFee)} / ay + KDV</>}
            </p>
          )}
          {allowance.openInvoiceNumber && (
            <p className="mt-1.5 text-[11.5px] text-amber-700">
              {allowance.openInvoiceNumber} numaralı fatura ödeme bekliyor; ödeme alındığında kademe açılır.
              {payHref && <> <Link href={payHref} className="font-semibold text-[#A5556E] underline underline-offset-2">Paketim&apos;den ödeyin</Link></>}
            </p>
          )}
          {!allowance.canPurchase && allowance.reason && !allowance.openInvoiceNumber && (
            <p className="mt-1.5 text-[11.5px] text-[#74616A]">{allowance.reason}</p>
          )}
          {canBuy && (
            <>
              {allowance.quote && (
                <div className="mt-2 space-y-0.5 text-[11px] text-[#5A4B53]">
                  {allowance.quote.lines.map((l) => (
                    <div key={l.code + l.label} className="flex justify-between gap-2"><span className="truncate">{l.label}</span><span className="tabular-nums">{tlExact(l.net)}</span></div>
                  ))}
                  <div className="flex justify-between gap-2 text-[#74616A]"><span>KDV (%{Math.round(allowance.quote.vatRate * 100)})</span><span className="tabular-nums">{tlExact(allowance.quote.vat)}</span></div>
                </div>
              )}
              <button type="button" onClick={onUpgrade} disabled={busy}
                className="mt-3 inline-flex items-center gap-1.5 rounded-full bg-[#A5556E] px-4 py-2 text-[12px] font-semibold text-white transition hover:bg-[#8C4460] disabled:opacity-60">
                {busy && <Loader2 className="h-3.5 w-3.5 animate-spin" />}
                {allowance.chargeMethod === 'Card' ? `${tlExact(total)} öde ve kademeyi aç` : `${tlExact(total)} faturayı onayla`}
              </button>
              {allowance.chargeMethod !== 'Card' && (
                <p className="mt-1.5 text-[10.5px] text-[#74616A]">Fatura kesilir; kademe ödeme alındığında açılır.</p>
              )}
            </>
          )}
        </div>
      </div>
    </motion.section>
  )
}
