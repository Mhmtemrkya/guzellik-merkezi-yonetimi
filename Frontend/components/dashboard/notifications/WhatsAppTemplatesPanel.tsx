'use client'

import { useState } from 'react'
import { AlertTriangle, CheckCircle2, ListChecks, Loader2, MessageSquareText } from 'lucide-react'
import { useApiQuery } from '@/hooks/useApiQuery'
import { adminApi } from '@/lib/apiClient'
import type { ApiReadyWhatsAppTemplateResult, ApiWhatsAppTemplateBinding } from '@/lib/types'
import { readyTemplateText } from '@/lib/whatsappTemplates'

interface Props {
  tenantId?: string
  /** Kurum sahibi ya da platform yöneticisi: hazır şablonları ekler. Diğerleri yalnız görür (sunucu ayrıca denetler). */
  canManage: boolean
}

/** Son denemenin sonucu. */
interface Attempt {
  results: ApiReadyWhatsAppTemplateResult[]
  error: string
}

/**
 * BİLDİRİMLER › WHATSAPP ŞABLONLARI. Müşteri son 24 saatte yazmadıysa WhatsApp yalnız Meta'da onaylı şablonla mesaj iletir.
 * Buradaki düğme, BeautyAsist'in Meta'daki hazır şablonlarını boş mesajlara tek seferde bağlar; bağlı şablona dokunmaz.
 *
 * Çağıran `key` olarak kurumu vermelidir: istek sürerken kurum değişirse önceki kurumun geç gelen listesi ve sonucu yeni
 * kurumda görünmesin (eski örnek kaldırılır, güncellemesi düşer).
 */
export default function WhatsAppTemplatesPanel({ tenantId, canManage }: Props) {
  const { data, loading, error, reload } = useApiQuery(
    () => adminApi.whatsappTemplateBindings<ApiWhatsAppTemplateBinding>(tenantId),
    [tenantId],
  )
  const [busy, setBusy] = useState(false)
  const [attempt, setAttempt] = useState<Attempt | null>(null)

  const bindings = data ?? []
  const allBound = bindings.length > 0 && bindings.every((b) => b.templateName)

  const bindReady = async (): Promise<void> => {
    if (busy) return
    setBusy(true)
    setAttempt(null)
    try {
      const results = await adminApi.bindReadyWhatsappTemplates<ApiReadyWhatsAppTemplateResult>(tenantId)
      setAttempt({ results, error: '' })
      await reload()
    } catch (e) {
      setAttempt({ results: [], error: e instanceof Error ? e.message : 'Hazır şablonlar eklenemedi.' })
    } finally {
      setBusy(false)
    }
  }

  return (
    <section aria-labelledby="wa-templates-title" className="rounded-[16px] border border-[#EAD8DF] bg-white/80 px-4 py-3.5">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <h2 id="wa-templates-title" className="flex items-center gap-2 text-[14px] font-semibold text-[#241923]">
            <MessageSquareText className="h-4 w-4 text-[#A5556E]" /> WhatsApp şablonları
          </h2>
          <p className="mt-1 max-w-[720px] text-[12px] leading-relaxed text-[#5A4B53]">
            Müşteri son 24 saatte size yazmadıysa WhatsApp yalnız Meta&apos;da onaylı şablonla mesaj iletir. Hazır şablonları tek
            seferde ekleyin; bağlı olanlara dokunulmaz.
          </p>
        </div>
        {canManage && (
          <button type="button" disabled={busy} onClick={() => void bindReady()}
            className="inline-flex shrink-0 items-center gap-1.5 rounded-[12px] bg-gradient-to-r from-[#A5556E] to-[#8C4460] px-3.5 py-2 text-[12px] font-semibold text-white transition-transform duration-150 ease-out active:scale-[0.97] disabled:opacity-60">
            {busy ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <ListChecks className="h-3.5 w-3.5" />}
            {busy ? 'Meta’ya soruluyor…' : allBound ? 'Şablonları denetle' : 'Hazır şablonları ekle'}
          </button>
        )}
      </div>

      {error && <p role="alert" className="mt-3 text-[12px] font-semibold text-rose-700">{error}</p>}
      {attempt?.error && <p role="alert" className="mt-3 text-[12px] font-semibold text-rose-700">{attempt.error}</p>}
      {loading && !data && <p className="mt-3 text-[12px] text-[#74616A]">Şablonlar yükleniyor…</p>}

      <ul aria-live="polite" className="mt-3 grid gap-2.5 sm:grid-cols-2 xl:grid-cols-3">
        {bindings.map((b) => {
          const result = attempt?.results.find((r) => r.purpose === b.purpose)
          const outcome = result ? readyTemplateText(result) : null
          return (
            <li key={b.purpose} className="rounded-[14px] border border-[#EAD8DF] bg-[#F7F6F6] p-3">
              <div className="flex items-start justify-between gap-2">
                <div className="text-[12.5px] font-semibold text-[#241923]">{b.title}</div>
                <span className={`max-w-[55%] truncate rounded-full px-2 py-0.5 text-[10.5px] font-semibold ${
                  b.templateName ? 'bg-emerald-50 text-emerald-700' : 'bg-white text-[#74616A]'}`} title={b.templateName ?? undefined}>
                  {b.templateName ?? 'Bağlı değil'}
                </span>
              </div>
              <div className="mt-1 text-[11px] leading-snug text-[#5A4B53]">{b.description}</div>
              {outcome && (
                <div className={`mt-2 flex items-start gap-1.5 text-[11px] leading-snug ${outcome.ok ? 'text-emerald-700' : 'text-amber-800'}`}>
                  {outcome.ok
                    ? <CheckCircle2 className="mt-0.5 h-3 w-3 shrink-0" />
                    : <AlertTriangle className="mt-0.5 h-3 w-3 shrink-0" />}
                  <span>{outcome.text}</span>
                </div>
              )}
            </li>
          )
        })}
      </ul>
    </section>
  )
}
