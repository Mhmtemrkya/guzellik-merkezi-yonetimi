import type { ApiReadyWhatsAppTemplateResult } from '@/lib/types'

/** "Hazır şablonları ekle"nin tek mesajdaki sonucu: ok false ise mesaj 24 saat penceresi dışında gitmez ya da denetlenmeli. */
export function readyTemplateText(result: ApiReadyWhatsAppTemplateResult): { ok: boolean; text: string } {
  switch (result.outcome) {
    case 'bound':
      return { ok: true, text: 'Eklendi.' }
    case 'kept':
      return result.templateName === result.readyTemplateName
        ? { ok: true, text: 'Zaten bağlı, Meta’da onaylı.' }
        : { ok: true, text: 'Başka bir şablon seçilmiş, değiştirilmedi.' }
    case 'not_approved':
      return { ok: false, text: `“${result.readyTemplateName}” Meta’da onaylı değil. Onaylanınca yeniden deneyin.` }
    case 'mismatch':
      return { ok: false, text: result.reason ?? 'Şablonun içeriği beklenenden farklı.' }
  }
}
