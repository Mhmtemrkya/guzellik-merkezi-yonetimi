import { describe, expect, it } from 'vitest'
import type { ApiReadyWhatsAppTemplateResult } from '@/lib/types'
import { readyTemplateText } from '@/lib/whatsappTemplates'

const result = (over: Partial<ApiReadyWhatsAppTemplateResult>): ApiReadyWhatsAppTemplateResult => ({
  purpose: 'reminder', title: 'Randevu hatırlatma', templateName: 'randevu_hatirlatma', readyTemplateName: 'randevu_hatirlatma',
  outcome: 'bound', reason: null, ...over,
})

describe('readyTemplateText', () => {
  it('eklenen ve zaten bağlı olan olumlu görünür', () => {
    expect(readyTemplateText(result({}))).toEqual({ ok: true, text: 'Eklendi.' })
    expect(readyTemplateText(result({ outcome: 'kept' })).text).toContain('Zaten bağlı')
  })

  it('platformun seçtiği başka şablon "Meta’da onaylı" diye gösterilmez (denetlenmedi)', () => {
    const text = readyTemplateText(result({ outcome: 'kept', templateName: 'ozel_hatirlatma' })).text
    expect(text).toContain('değiştirilmedi')
    expect(text).not.toContain('onaylı')
  })

  it('onaysız ve uyumsuz şablon eklenmiş gibi gösterilmez, sebebi yazar', () => {
    expect(readyTemplateText(result({ outcome: 'not_approved' }))).toMatchObject({ ok: false, text: expect.stringContaining('randevu_hatirlatma') })
    expect(readyTemplateText(result({ outcome: 'mismatch', reason: 'Belge başlığı yok.' }))).toEqual({ ok: false, text: 'Belge başlığı yok.' })
    expect(readyTemplateText(result({ outcome: 'mismatch' })).text).not.toBe('')
  })
})
