import { publicWebBaseUrl } from './publicWebUrl'

/**
 * UYGULAMA BAĞLANTILARI — tek kaynak (kullanıcı isteği 7 Ara 2026: giriş belgelerinde ve e-postalarda web girişi ile
 * mağaza bağlantıları). Sitedeki mağaza rozetleri ve giriş bilgileri PDF'i buradan okur.
 */
export const APP_STORE_URL = 'https://apps.apple.com/tr/app/beautyasist/id6788379960?l=tr'
export const PLAY_STORE_URL = 'https://play.google.com/store/apps/details?id=com.beautyasist.app'
export const MAC_APP_STORE_URL = 'https://apps.apple.com/tr/app/beautyasist-desktop/id6829016092?l=tr&mt=12'

/** Bütün uygulamaların (Windows kurulum dosyası dahil) listelendiği sayfa; belgedeki QR buraya gider. */
export function appsPageUrl(): string {
  return `${publicWebBaseUrl()}/uygulamalar`
}

/** Belgeye basılan mağaza bağlantıları (etiket + adres), sitedeki rozet sırasıyla. */
export const APP_DOWNLOAD_LINKS: ReadonlyArray<{ label: string; href: string }> = [
  { label: 'App Store', href: APP_STORE_URL },
  { label: 'Google Play', href: PLAY_STORE_URL },
  { label: 'Mac App Store', href: MAC_APP_STORE_URL },
]
