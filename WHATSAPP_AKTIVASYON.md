# WhatsApp Altyapısı — Canlıya Alma Listesi

> 31 Ağu 2026. Kod tarafı büyük ölçüde hazır; sistem şu an **simülasyon** modunda çalışıyor.
> Bu dosya "aktif etmek için ne lazım" sorusunun tam cevabıdır. Meta onayları **gün** sürdüğü için
> 2. bölümü hemen başlatın, 4. ve 5. bölüm paralel ilerleyebilir.

---

## 0. Şu an neden "aktif değil"?

Gönderim yolu `WhatsAppService.ResolveSendContextAsync` (`backend/src/GuzellikMerkezi.Infrastructure/Services/WhatsAppService.cs:572`)
üzerinden geçiyor. Bu metot **canlı bağlantı bulamazsa** `Offline` dönüyor ve `DispatchAsync`
simülasyona düşüyor: log satırı yazılır, `sim-xxxx` sahte mesaj id'si üretilir, **müşteriye hiçbir şey gitmez**
(`WhatsAppService.cs:723-729`). Ekranda "gönderildi" görünür — bu yüzden sorun sessizdir.

Canlı olmak için aşağıdaki **7 halkanın hepsi** gerekli. Her biri tek tek doğrulanabilir:

| # | Halka | Nerede | Kırıksa ne olur |
|---|-------|--------|-----------------|
| 1 | `PlatformIntegrationSettings.WhatsAppEnabled = true` **ve** sistem token'ı kayıtlı | Platform → Sistem Ayarları → Mesajlaşma | Her kurum sessizce simülasyona düşer |
| 2 | Kurumun `WhatsAppSettings.ConnectionStatus = Connected` + `PhoneNumberId` dolu | Platform → WhatsApp → Bağlantılar | O kurum simülasyonda kalır |
| 3 | Kurumun paketinde `notifications.whatsapp` özelliği açık | Platform → Paketler | Gönderim 409 ile reddedilir ("paketinizde yok") |
| 4 | `WhatsAppBillingService.ReserveAsync` izin veriyor (kota/kontör/tavan) | Kurum → Ayarlar → WhatsApp + Kontör | Gönderim engellenir, sebep kullanıcıya yazılır |
| 5 | App Secret tanımlı (platform ayarı **veya** `WhatsApp__AppSecret`) | Platform → Sistem Ayarları / env | Webhook **fail-closed**: gelen yanıt işlenmez, `delivered` gelmez → 48 saatte tüm rezervasyonlar iade edilir |
| 6 | Verify token Meta'daki `hub.verify_token` ile birebir aynı | Platform → Sistem Ayarları | Meta webhook'u hiç kaydedemez (403) |
| 7 | `WhatsApp:PublicBaseUrl` public HTTPS adres | env / appsettings | Panelde gösterilen webhook adresi `localhost` çıkar |

---

## 1. ÖNCE KARAR: numara kimin Business Manager'ında olacak?

Sistem **Tech Provider modeline** göre yazılmış: **tek** platform sistem token'ı, **her kurumun kendi**
`phone_number_id`'si ile gönderim yapar (`ResolveSendContextAsync`: önce kuruma özel token, yoksa platform token'ı).

Bu şu demek: **salonun WhatsApp numarası bizim Business Manager'ımızın altında olmalı.**

İki seçenek var, biri seçilmeden Meta'da tıklamaya başlamayın:

- **(A) Önerilen — bizim BM'imiz:** salonun numarası bizim Business Manager'a eklenir/taşınır. Tek token,
  tek fatura, tek App Secret. Kurum hiçbir teknik ayar görmez.
- **(B) Kurumun kendi WABA'sı varsa:** Platform → WhatsApp → Bağlantılar ekranındaki **"Kuruma özel token"**
  alanına o kurumun kendi kalıcı token'ı girilir (`AccessTokenOverride`). Fatura o kuruma gider,
  webhook yine bizim adresimize bağlanmalı (App Secret o kurumun App'inden gelir → **aynı sunucuda iki farklı
  App Secret'i doğrulayamayız**, bu yüzden karma model önerilmez).

> Aynı `phone_number_id` iki kuruma bağlanamaz — webhook'ta tenant çözümü buna dayanır (`WhatsAppService.cs:158-163`).

---

## 2. Meta tarafı (sizin yapacaklarınız — en uzun süren kısım)

Sırasıyla:

1. **Meta Business Manager** hesabı + **iş doğrulaması (Business Verification)** — vergi levhası/ticaret sicil
   belgesi ile. Onaylanmadan günlük gönderim limiti çok düşük kalır.
2. **WhatsApp Business Account (WABA)** oluştur.
3. **Numara ekle.** Kritik: o numara **kişisel WhatsApp'ta kayıtlı olmamalı** (varsa önce hesabı silin, 24-48 saat bekleyin).
   Doğrulama SMS/arama ile yapılır.
4. **Display name (görünen işletme adı) onayı** — Meta ayrıca onaylar, reddedilirse mesaj gönderilemez.
5. **Meta App** oluştur → WhatsApp ürününü ekle → **App'i "Live" moda al** (Development modda yalnızca test
   numaralarına gider).
6. **System User + kalıcı token:** Business Settings → Users → System Users → yeni sistem kullanıcısı →
   **Generate Token**, izinler: `whatsapp_business_messaging` + `whatsapp_business_management`.
   ⚠️ Geçici (24 saatlik) test token'ı **kullanmayın**, gece yarısı gönderim durur.
7. **App Secret:** App Dashboard → Settings → Basic → App Secret.
8. **Webhook:** App Dashboard → WhatsApp → Configuration →
   - Callback URL: `https://<panel-domaini>/api/whatsapp/webhook`
   - Verify Token: kendi belirlediğiniz gizli dizi (panele de aynısı girilecek)
   - **Abone olunacak alanlar: `messages` (zorunlu) + `message_template_status_update` (önerilir)**
   - `messages` alanı işaretlenmezse: müşteri "EVET/İPTAL" yazdığında hiçbir şey olmaz **ve** teslim
     bildirimi gelmediği için rezerve kontör 48 saatte iade edilir.
9. **Şablonları oluştur** (bkz. bölüm 3) — onay 1 saat ile 2 gün arası sürer.

### Bana/panele girilecek bilgiler (bunları toplayın)

| Bilgi | Nereden | Nereye girilecek |
|-------|---------|------------------|
| `PHONE_NUMBER_ID` | WhatsApp → API Setup | Platform → WhatsApp → Bağlantılar (kurum bazlı) |
| `WABA_ID` | WhatsApp → API Setup | Aynı ekran |
| Görünen numara (+90…) | — | Aynı ekran (yalnız gösterim) |
| Kalıcı **Access Token** | System User | Platform → Sistem Ayarları → Mesajlaşma → WhatsApp |
| **App Secret** | App Settings → Basic | Aynı ekran |
| **Verify Token** | siz belirlersiniz | Aynı ekran + Meta webhook formu |

---

## 3. Şablon sözleşmesi (parametre SIRASI şart)

Meta kuralı: **müşteri son 24 saat içinde size yazmadıysa serbest metin iletilmez**, yalnızca önceden
onaylanmış şablon geçer. Gerçek hayatta giden mesajların neredeyse tamamı bu durumdadır — yani
**şablonlar olmadan sistem canlıda çalışmaz.**

Şablonları Meta panelinde oluştururken gövdedeki `{{n}}` sırası aşağıdakiyle **birebir** aynı olmalı;
farklı parametre sayısıyla onaylanan şablon gönderimde hata verir.

| Amaç | Şablon adı (öneri) | Kategori | Parametreler | Bugün kodda bağlı mı? |
|------|--------------------|----------|--------------|------------------------|
| KVKK açık rıza | `kvkk_consent` | Utility | `{{1}}`=ad, `{{2}}`=kurum, `{{3}}`=metin linki | ✅ Evet (`KvkkTemplateName`) |
| **Randevu hatırlatma** | `randevu_hatirlatma` | Utility | `{{1}}`=ad, `{{2}}`=tarih, `{{3}}`=saat, `{{4}}`=hizmet, `{{5}}`=kurum | ✅ Evet (`ReminderTemplateName` — 31 Ağu 2026'da bağlandı) |
| Bekleme listesi teklifi | `bekleme_teklif` | Utility | `{{1}}`=ad, `{{2}}`=tarih, `{{3}}`=saat, `{{4}}`=hizmet, `{{5}}`=kurum | ✅ Evet (`WaitlistOfferTemplateName`) |
| Bekleme → randevu açıldı | `bekleme_onay` | Utility | aynı | ✅ Evet (`WaitlistActivatedTemplateName`) |
| Değerlendirme linki | `degerlendirme` | Utility | `{{1}}`=ad, `{{2}}`=kurum, `{{3}}`=link | ✅ Evet (`RatingTemplateName`) |
| Hediye kartı (PDF ekli) | `hediye_karti` | **Marketing** | `{{1}}`=ad, `{{2}}`=kurum + **document header** | ❌ Hayır (pencere kapalıysa bilerek engelleniyor) |

> **Boş parametre göndermeyin.** Meta boş `{{n}}` değerini, satır sonu/sekme içeren değeri ve 4'ten fazla
> ardışık boşluğu reddeder. Kod tarafında `TemplateParam` yardımcısı boşlukları teke indirip boş değerleri
> yer tutucuyla dolduruyor — yine de şablon metnini buna göre kurun.

⚠️ **"Hızlı Yanıt (Quick Reply)" düğmeli şablon, düğme okuyan sürüm (`wa-dugme-yanitlari`, 16 Ara 2026) canlıya
çıkmadan hiçbir salona BAĞLANMAZ.** Eski sürüm yalnız `type == "text"` okur; düğmeye basınca gelen yanıt sessizce
atılır, randevu onaylanmaz. O sürüm canlıdayken (bkz. Eksik C):
- Düğme etiketi kural motorunun kesin anladığı bir ifade olmalı: **Geleceğim** (onay), **Gelemeyeceğim** (iptal),
  **Ertele** (erteleme), **Evet** / **Hayır**. Başka bir etiket "anlaşılamadı"ya düşer, yöneticiye bildirim gider.
- Değişken sırası kodda sabittir: hatırlatma ve bekleme {{1}} ad, {{2}} tarih, {{3}} saat, {{4}} hizmet, {{5}} kurum.
- Düz metin şablonu ("EVET / HAYIR / ERTELE yazın") da çalışmaya devam eder.

---

## 4. Panel + ortam ayarları (sırayla, her adım doğrulanabilir)

### 4.1 Ortam değişkenleri (canlı sunucu)

```
WhatsApp__AppSecret        = <Meta App Secret>            # panelden de girilebilir; ikisinden biri ŞART
WhatsApp__PublicBaseUrl    = https://<api-domaini>        # webhook adresi buradan üretilir
App__PublicBaseUrl         = https://<panel-domaini>      # KVKK mesajındaki "metnin tamamı" linki
Frontend__PublicBaseUrl    = https://<panel-domaini>      # değerlendirme (yıldız) linki
```

Tanımsızsa: App Secret yoksa webhook **hiçbir isteği işlemez**; `App__PublicBaseUrl` yoksa KVKK mesajına link
konmaz (PDF yine gider); `WhatsApp__PublicBaseUrl` yoksa panelde `http://localhost:5019/...` gösterilir.

### 4.2 Platform → Sistem Ayarları → Mesajlaşma Altyapısı → WhatsApp

- [ ] **Aktif** anahtarını aç
- [ ] Access Token (sistem kullanıcısı, kalıcı)
- [ ] Platform Phone Number ID (OTP/2FA mesajları buradan gider)
- [ ] WABA ID
- [ ] App Secret
- [ ] Webhook Verify Token
- [ ] **Test WhatsApp** düğmesiyle kendi numaranıza deneme gönderin

### 4.3 Platform → WhatsApp → Bağlantılar (her kurum için)

- [ ] Kurumu seç → `phone_number_id`, WABA id, görünen numara gir
- [ ] Durum: **Bağlı (Connected)** — `Enabled` bu seçimden türetilir, ayrıca bir yerde açmanız gerekmez
- [ ] Aynı ekrandaki **Bağlantı testi** ile gerçek numaraya deneme at (aşağıdaki uyarıya dikkat)

### 4.4 Platform → Paketler

- [ ] Kurumun paketinde **`notifications.whatsapp`** özelliği işaretli olmalı
- [ ] `MaxMonthlyWhatsAppUtility` — boş bırakılırsa **500/ay** varsayılan uygulanır (hatırlatma/KVKK bu kovadan)
- [ ] `MaxMonthlyWhatsAppMarketing` — **varsayılan 0**. Hediye kartı Marketing kategorisindedir;
      bu kota 0 iken kurum ayrıca **"Kampanya mesajları"nı açmalı + kontör yüklemeli**, yoksa gönderim engellenir.
      (Bu, canlıda kesin gelecek "neden hediye kartı gitmiyor" sorusunun cevabıdır.)

### 4.5 Kurum → Ayarlar → WhatsApp (kurum yöneticisi)

- [ ] Hatırlatma şablon **metni** (serbest metin, 24 saat penceresi açıkken kullanılır)
- [ ] Meta'da onaylanan **şablon adları** + dil kodu (`tr`)
- [ ] Kampanya mesajları (Marketing) — hediye kartı gönderilecekse **açık**
- [ ] Kontör taşması + aylık harcama tavanı (₺) — sürpriz fatura freni

---

## 5. Kod tarafında eksikler

### ✅ Eksik A — ÇÖZÜLDÜ (31 Ağu 2026): randevu hatırlatması artık onaylı şablon kullanıyor

**Sorun neydi:** `SendReminderAsync` → `DispatchAsync(...)` çağrısı `templateFallback` vermiyordu.
`WhatsAppSettings.ReminderTemplateName` alanı veritabanında vardı, kurum ayarları ekranında
düzenlenebiliyordu (`WhatsAppSettingsCard.tsx:197`), ama **gönderim yolunda hiçbir yerde okunmuyordu** —
yalnız kaydedilip DTO'da geri dönüyordu. Sonuç: 24 saat penceresi kapalıyken hatırlatma serbest metin
olarak gidiyor, Meta `131047 Re-engagement message` ile reddediyordu.

**Yapılan** (`WhatsAppService.SendReminderAsync`):
- Pencere kapalıysa `ReminderTemplateName` + `TemplateLanguageCode` ile onaylı şablona geçiliyor;
  parametreler bölüm 3'teki sırayla (ad / tarih / saat / hizmet / kurum) gönderiliyor.
- Şablon **tanımlı değilken** pencere kapalıysa gönderim, Meta'nın ham hata metni yerine anlaşılır bir
  sebeple engelleniyor (`requireTemplateOutsideWindow: true`) — kontör de boşuna rezerve edilmiyor.
- Yeni `TemplateParam` yardımcısı: satır sonu/sekme temizliği, ardışık boşluk sadeleştirmesi, boş
  parametre yerine yer tutucu. KVKK şablonundaki link parametresine de uygulandı
  (`App:PublicBaseUrl` tanımsızken boş parametre gidiyordu → Meta reddederdi).
- **Web "Hatırlat" düğmesi artık sunucunun SEBEBİNİ gösteriyor** (`AppointmentReminderControl.tsx`):
  önceden her hata genel "Gönderilemedi"ye yuvarlanıyordu; kurulum sırasında kullanıcının çözebileceği
  tek bilgi (şablon yok / kota doldu / kontör yetersiz) ekrana hiç ulaşmıyordu. Mobil zaten sebebi
  gösteriyordu — parite sağlandı.

Backend derleniyor (0 hata), WhatsApp testleri **14/14 geçiyor**, frontend `typecheck` temiz.

### ✅ Eksik A2 — ÇÖZÜLDÜ (31 Ağu 2026): bekleme listesi + değerlendirme şablonları

`waitlist-offer`, `waitlist-activated`, `rating-link` yolları da artık pencere kapalıyken onaylı
şablona geçiyor. `WhatsAppSettings`'e üç alan eklendi (`WaitlistOfferTemplateName`,
`WaitlistActivatedTemplateName`, `RatingTemplateName`), kurum ayarları ekranına (web + mobil) girildi.

⚠️ **Migration `20260831064756_WhatsAppWaitlistRatingTemplates` canlıda UYGULANMALI** —
`whatsapp_settings` tablosuna üç nullable `varchar(128)` kolonu ekler, mevcut veriyi değiştirmez.
Uygulanmazsa WhatsApp ayarları uçları eksik kolon nedeniyle **500** verir.

Bu üç yolda gönderim, şablon tanımlı değilken **bilerek engellenmez**: denenir, Meta reddederse mesaj
listesinde sebebiyle birlikte **Başarısız** satırı kalır ve kalıcı iş kuyruğu dead-letter'a düşürür.
(Hatırlatmada tersi tercih edildi: kullanıcı ekranda beklediği için anlaşılır sebeple engellenir.)

### ✅ Eksik B — ÇÖZÜLDÜ (31 Ağu 2026): otomatik randevu hatırlatması gerçekten gidiyor

**Sorun neydi:** `NotificationService` gönderim switch'inde yalnız SMS ve e-posta gerçekten
gönderiliyordu; WhatsApp kanalı `default` dalına düşüp **gönderilmeden "gönderildi" sayılıyordu**.
Kanalı WhatsApp seçip otomatik hatırlatma kuran kurum, geçmişte "Gönderildi" görüyor, müşteriye hiçbir
şey ulaşmıyordu.

**Yapılan:**
- `NotificationDispatchBackgroundService`: kanalı WhatsApp olan **randevu hatırlatma** şablonu varsa,
  yaklaşan randevular (24 saat, `LastReminderAtUtc == null`, durumu Planlandı/Onaylandı) `SendReminderAsync`
  ile gönderilir. Böylece onaylı şablon, kontör rezervasyonu **ve 2 yönlü onay akışı** (müşteri EVET
  yazınca randevu onaylanır) otomatik hatırlatmada da çalışır. Tekilleştirme `LastReminderAtUtc` ile;
  tek taramada en fazla 100 mesaj.
- `IWhatsAppService.SendNotificationAsync`: diğer tetikleyiciler (doğum günü, ödeme, geri kazanım,
  seans yenileme, elle kampanya) artık gerçekten WhatsApp'tan gider. **Kategori otomatik**: hatırlatma ve
  ödeme = Utility; kalanlar = Marketing (kurumun "Kampanya mesajları" iznini ve kontörünü gerektirir).
  Bunlar serbest metindir — 24 saat penceresi kapalıysa Meta reddeder ve sebep bildirim geçmişine yazılır.
- **Simülasyon artık "gönderildi" sayılmaz** (SMS/e-posta ile aynı kural).

### ✅ Eksik C2 — ÇÖZÜLDÜ (31 Ağu 2026): iki eşzamanlılık açığı (denetim bulgusu)

Denetim, canlıya geçmeden iki KRİTİK yarış koşulu buldu; ikisi de kapatıldı ve gerçek veritabanı
testleriyle doğrulandı (düzeltme devre dışı bırakılınca testler kırmızıya döndü — kanıtlandı).

**1. Zamanlayıcı mükerrer hatırlatma.** Arka plan taraması randevuları `LastReminderAtUtc IS NULL`
ile seçip damgayı gönderim BAŞARILI olduktan SONRA vuruyordu. İki API örneği (ya da iki tarama turu)
aynı randevuyu aynı anda "damgasız" görüp ikisi de gönderiyordu → müşteriye çift mesaj, kontör iki
kez rezerve. `DispatchAsync` içindeki "önceki deneme sürüyor mu?" kontrolü SELECT+INSERT olduğu için
bu yarışı kapatmıyordu.
→ Yeni `SendAutomaticReminderAsync`: gönderimden ÖNCE tek atomik
`UPDATE … SET LastReminderAtUtc=@now WHERE … AND LastReminderAtUtc IS NULL`. Etkilenen satır 0 ise
yarış kaybedilmiştir ve **sağlayıcıya hiç gidilmez**. Sağlayıcıya hiç ulaşılamadıysa (paket/kota/
kontör kapısı, telefon yok) sahiplenme geri bırakılır ki kota açıldığında yeniden denensin.
**Elle "Hatırlat" kısıtlanmadı** — randevu ertelenince yönetici bilerek tekrar gönderebilmeli.

**2. Webhook tekrar teslimi.** Meta, 200 alamadığını sandığı webhook'u TEKRAR gönderir. Mesaj
kimliği (`wamid`) saklanmadığı için aynı yanıt ikinci kez işleniyor, randevu iptali / KVKK onayı /
bekleme teklifi gibi domain yan etkileri tekrarlanıyordu.
→ `wamid` + `phone_number_id` artık saklanıyor ve **veritabanı benzersiz indeksi** ikinci teslimi
eliyor. Satır, her türlü yan etkiden ÖNCE atomik olarak yazılır; ihlal "zaten işlendi" demektir ve
Meta'ya başarı döner. Aynı metni taşıyan FARKLI mesajlar ayrı kalır (gövdeye göre tekilleştirme yok).

Ayrıca `EmailMask.Mask` imzası `[NotNullIfNotNull]` ile düzeltildi: Release build'i durduran CS8604
uyarısı `!` ile bastırılmak yerine gerçek sözleşme yazıldı.

Doğrulama: Release `--warnaserror` **0 uyarı / 0 hata**, tam backend suite **681/681 geçti
(0 atlandı, gerçek veritabanı zorunlu modda)**, migration manifesti 86 dosya.

Bilinen kenar durum (bloke değil): `SendNotificationAsync` yolunda mükerrer koruması anahtarı
`("notification", müşteri)` çiftidir. Aynı müşteriye 30 dakika içinde **iki farklı** bildirim şablonu
gider ve ilki `Queued` takılı kalırsa ikincisi "önceki denemenin sonucu bilinmiyor" diyerek engellenir.
Sonuç sessiz kayıp değil, sebebi yazan bir kayıttır; şablon başına ayrı anahtar gerekirse
`DispatchAsync` çağrısındaki `templateName` şablon kimliğiyle zenginleştirilmeli.

### 🟢 Eksik C — KODDA ÇÖZÜLDÜ (16 Ara 2026, dal `wa-dugme-yanitlari`; canlıya çıkmadı)

Gelen mesajda `text`, şablon düğmesi `button` (`button.text`, yoksa `payload`) ve etkileşimli `interactive`
(`button_reply` / `list_reply` başlığı) okunur (`WhatsAppInboundContent`). Görsel, ses, konum, tepki yanıt sayılmaz.

Yanıtın hangi mesaja verildiği `context.id`'den bulunur (düğmeye basınca ya da mesaj kaydırılıp yanıtlanınca gelir).
Kimlik VARSA yanıt yalnız o mesaja işlenir: bu kurumun, aynı telefona, son 3 günde attığı mesaj. Bulunamazsa "son
giden mesaj" yedeğine DÜŞÜLMEZ. Böylece aynı numarayı paylaşan DoctorAsist'in ya da Chatwoot temsilcisinin
mesajındaki "Gelemeyeceğim" düğmesi BeautyAsist randevusunu iptal edemez; paylaşımlı numarada böyle bir yanıt kayda
bile girmez. Kimliksiz düz metin ("EVET") eskisi gibi son giden mesaja eşlenir; ortak numarada bu yanıt, numaralar
ayrılana kadar belirsiz kalır. Müşteri kendi mesajını alıntıladıysa da düz metin sayılır.

- **İki kimlik biçimi:** aynı mesajın kimliği telefon ya da kullanıcı kimliği (BSUID) kapsamlı gelebilir; metinler
  farklı, içindeki mesaj anahtarı aynıdır. Birebir eşleşme yoksa anahtar karşılaştırılır (`MessageToken`). Meta bunu
  belgelemez, bilgi Chatwoot'un canlı gözleminden (chatwoot/chatwoot#14953, #15107). Kimlik müşterinin telefonunu
  içerir: günlüğe yazılmaz.
- **Chatwoot köprüsünün sınırı (yedek yol):** kurulu Chatwoot 4.16.2, yanıtlanan mesajı kendisi göndermediyse kimliği
  siler; köprüden gelen düğme yanıtı son giden mesaja eşlenir. Yeni Chatwoot sürümü kimliği korur (#16851).
  **Aynı numarada doğrudan yol (Meta → BeautyAsist) açıkken köprüyü AÇMAYIN:** doğrudan yolda elenen yanıt köprüden
  kimliksiz olarak ikinci kez gelir ve son hatırlatmaya işlenir. 16 Ara 2026'da Chatwoot hesabında (19) tanımlı
  webhook yok, köprü kapalı.
- **Canlıda izleme:** günlükte "[WhatsApp] Yanıtlanan mesaj bu kurumun son mesajları arasında yok" satırı, kimliği
  bizde bulunmayan bir yanıt demektir (ortak numarada beklenir; kendi numarasında sık görülürse eşleşme incelenmeli).

Testler: `WhatsAppReplyTargetTests` (gerçek MySQL dahil).

Canlıya çıktıktan sonra: `ba_randevu_hatirlatma` (Geleceğim / Gelemeyeceğim / Ertele) Meta onayına gönderilir,
onaylanınca salonun hatırlatma şablon adı ona çevrilir.

---

## 6. Doğrulama sırası (canlıya geçtikten sonra)

1. **Webhook kaydı:** Meta'da "Verify and Save" → yeşil. Kırmızıysa verify token ya da HTTPS erişimi hatalı.
2. **⚠️ Test etmeden önce 24 saat penceresini açın:** test edeceğiniz telefondan işletme numarasına
   herhangi bir mesaj yazın. Bağlantı testi **serbest metin** gönderir (`SendTestMessageAsync`), pencere
   kapalıysa bağlantı doğru olsa bile "gönderilemedi" der.
3. **Bağlantı testi:** Platform → WhatsApp → Bağlantılar → Test. Mesaj gelmeli.
4. **Gelen yanıt:** test numarasından "EVET" yazın → Kurum → Ayarlar → WhatsApp → Mesajlar listesinde
   **Inbound** satırı görünmeli. Görünmüyorsa App Secret ya da `messages` aboneliği eksiktir.
5. **Teslim durumu:** giden mesajın durumu `Sent` → `Delivered` olmalı. Olmuyorsa webhook status
   bildirimleri gelmiyor demektir → 48 saat sonra kontör iade edilir, gönderimler "ücretsiz" görünür.
6. **Uçtan uca:** bir randevuya "Hatırlat" bas → müşteri "EVET" yazsın → randevu **Onaylandı** olmalı,
   yöneticiye uygulama içi bildirim düşmeli.
7. **Kontör:** Kurum → Ayarlar → Kontör kartında bakiye/kullanım artmalı.

---

## 7. Canlı sonrası izleme

- `whatsapp_messages` tablosunda `Status = Queued` kalan satırlar = sonucu bilinmeyen deneme; 30 dakika
  boyunca aynı mesaj tekrar gönderilmez (mükerrer koruması).
- `WhatsAppReservationSweepBackgroundService` 48 saatte teslim edilmeyen rezervasyonları iade eder.
- Kalıcı iş kuyruğu (`background_jobs`) dead-letter satırları Platform → Sistem sayfasında görünür.
- Meta fatura kategorileri: Utility ≈ ₺0,04 · Marketing ≈ ₺0,52 (fiyatlar `WhatsAppPricingRule` tablosunda,
  koda gömülü değil — 1 Eki 2026 zammı için ileri tarihli satır eklenebilir).

---

## 8. Chatwoot köprüsü — YEDEK YOL: webhook Chatwoot'ta kalırsa müşteri yanıtları (20 Kas 2026)

> **Asıl yol §9'dur** (olaylar önce BeautyAsist'e, kullanıcı kararı 20 Kas). Bu köprü yalnız bir numaranın Meta
> webhook'u Chatwoot'ta kalmak zorundaysa kullanılır; §9 kuruluyken köprü anahtarı ve gelen kutusu kimliği GEREKMEZ.

**Neden:** platform numarası (+90 850 242 84 25) canlı destek için Chatwoot'a (`chatdash.sophy.co`, gelen kutusu 82)
bağlı ve Meta webhook'u Chatwoot'a gidiyor. Meta bir numaranın olaylarını **tek** adrese yollar. Bu yüzden müşteri
yanıtları (randevu EVET/HAYIR/ERTELE, KVKK ONAYLIYORUM, bekleme listesi EVET) BeautyAsist'e Chatwoot'un hesap
webhook'uyla ulaşır. Yanıt, Meta'dan gelmiş gibi aynı yoldan işlenir (`ProcessInboundMessageAsync`): tekilleştirme,
24 saat penceresi ve niyet aynıdır.

### 8.1 Kurulum (sırayla)

1. **Yayın:** BeautyAsist backend + web. Migration `ChatwootBridge` elle uygulanır (önce DB yedeği).
2. **Anahtar:** Platform › Sistem Ayarları › WhatsApp Altyapısı › **Chatwoot köprüsü anahtarı**. Chatwoot sürümüne göre:
   - **İmzalı webhook:** Chatwoot webhook formu bir gizli anahtar (secret) gösteriyorsa onu buraya yapıştırın.
     Chatwoot'taki adres `https://<API>/api/whatsapp/chatwoot` olur. Doğrulama `X-Chatwoot-Signature` ile yapılır:
     `sha256=` + HMAC-SHA256(anahtar, `"{X-Chatwoot-Timestamp}.{ham gövde}"`). Zaman damgası 5 dakikadan eskiyse reddedilir.
   - **İmzasız webhook (eski sürüm):** **Üret** → Kaydet. Chatwoot'taki adres `https://<API>/api/whatsapp/chatwoot/<anahtar>`
     olur. Anahtar adresin içindedir, Chatwoot ayarlarını görebilen herkes görebilir: adresi paylaşmayın.
   - Anahtar yoksa köprü **hiçbir** isteği işlemez (fail-closed, 401).
3. **Chatwoot webhook'u:** Ayarlar › Entegrasyonlar › Webhook'lar › yeni webhook. Yalnız **Mesaj oluşturuldu**
   (`message_created`) seçilir.
4. **Kurum bağı:** Platform › WhatsApp › Bağlantılar › kurum › **Chatwoot gelen kutusu kimliği** = 82 → Kaydet. Kimlik,
   Chatwoot'taki gelen kutusu ayar adresindeki sayıdır (`…/settings/inboxes/82`). Bir gelen kutusu yalnız bir kuruma
   bağlanabilir; alan boş kaydedilirse bağ kaldırılır.
5. **Doğrulama:** randevuya "Hatırlat" → test telefonundan "EVET" → randevu **Onaylandı** olmalı. Ayrıca Kurum › WhatsApp
   › Mesajlar'da **Inbound** satırı görünmeli. Sunucu logunda `[Chatwoot] Gelen kutusu 82 → kurum …: müşteri yanıtı işlendi`
   satırı çıkar. 401 görünüyorsa anahtar ya da adres uyuşmuyordur.
   - KVKK: ONAYLIYORUM yalnız o müşteriye giden **son** mesaj KVKK isteğiyse rıza sayılır (mevcut kural).

**İşlenenler ve yok sayılanlar:** yalnız WhatsApp kanalından **gelen**, herkese açık **metin** mesajları işlenir. Temsilci
yanıtları, özel notlar, ekler ve başka kanallar 200 alır ama yok sayılır. Tekilleştirme anahtarı Meta mesaj kimliğidir
(wamid). Bu sayede Meta webhook'u ileride BeautyAsist'e de gelse aynı yanıt iki kez işlenmez.

**Yalnız yanıtlar kaydedilir:** gelen kutusu 82 aynı zamanda Maydanoz'un canlı destek hattıdır. Köprü yalnız BeautyAsist'in
son 3 günde mesaj gönderdiği numaraların yanıtlarını alır. Diğer konuşmalar (destek, fiyat sorusu) Chatwoot'ta kalır ve
kurumun mesaj kaydına **yazılmaz**. Günlükte `numaraya son 3 günde BeautyAsist mesajı yok — konuşma Chatwoot'ta kaldı` görünür.

**Günlük:** Chatwoot hesap webhook'unu **yeniden denemez**; kaçan ya da reddedilen yanıt kaybolur. Bu yüzden yok sayılan her
olay nedeniyle loglanır. Neden yalnız yapısal bilgidir (olay, mesaj türü, kanal; metin ve telefon asla). Örnekler:
`[Chatwoot] Olay yok sayıldı: telefon yok.` ve `… content_type=input_select.` Temsilci yanıtı ve özel not gibi beklenen
gürültü Debug seviyesinde kalır.

**İlk kurulumda adres anahtarı yolu:** imza biçimi Chatwoot kaynağıyla doğrulandı (`lib/webhooks/trigger.rb`:
`sha256=` + hex HMAC-SHA256, `"{ts}.{gövde}"`, saniye cinsinden damga). Yine de sürüm farkı riskine karşı ilk kurulum
`/api/whatsapp/chatwoot/<anahtar>` ile yapılır. İmzalı yola geçiş, imzalı bir olayın doğrulandığı görüldükten sonra yapılır.

**Doğrulama kaydı (20 Kas, yerel):** yerel API'de gerçek HTTP istekleriyle denendi.
- Doğru anahtar ve imza 200, yanlışlar 401.
- Hatırlatmaya bağlı "Evet" randevuyu Onaylandı yaptı; aynı olay iki kez teslim edildi, bir kez yazıldı.
- Destek mesajı kayda yazılmadı.
- Başka kuruma aynı kutu bağlanınca 409 ve sahibinin adı döndü.

**Eşleşme düzeltmesi (Meta yolu da):** yanıt eskiden kurumun yalnız son 25 giden mesajında aranıyordu. Toplu hatırlatmadan
sonra müşterinin EVET'i eşleşmiyordu. Artık 3 günlük penceredeki tüm giden mesajlara bakılıyor (`FindReplyTargetAsync`).

### 8.2 Bilinen sınır — teslim durumu ve kontör (KARAR VERİLDİ: A → §9)

BeautyAsist'in gönderdiği mesajların `delivered/read/failed` bildirimleri Chatwoot'a gider. Chatwoot bunları kendi
mesajı olmadığı için yok sayar; köprü bunları taşıyamaz. Sonuçları:

- Mesajlar BeautyAsist'te `Sent` kalır; "Teslim edildi/Okundu" görünmez. Meta'nın sonradan gelen hata bildirimi
  (ör. numara WhatsApp'ta yok) görülmez.
- **Kontörden (Wallet) düşülen mesajlar 48 saat sonra iade edilir.** Kural `WhatsAppBillingService.SweepStaleReservationsAsync`
  içindedir: `DeliveredAtUtc == null` olan mesaj iade edilir. Paket kotasından gidenler etkilenmez. Bu kurulumda kurumlar
  kontörlü WhatsApp'ı fiilen ücretsiz kullanır, Meta ücretini platform öder.
- Çözüm seçenekleri:
  - **(A)** Numaraya Meta **webhook override** tanımlanır ve adres BeautyAsist olur. BeautyAsist ham olayı imza başlığıyla
    birlikte Chatwoot'a iletir; bütün durumlar gelir.
  - **(B)** Webhook Chatwoot'ta kalır, ama "Chatwoot modunda" Meta'nın kabul ettiği (wamid alınmış) mesaj kesin
    ücretlenir. Teslim edilemeyen az sayıda mesaj da ücretlenir.
- **Karar (20 Kas, kullanıcı):** (A) "olaylar önce BeautyAsist'e gelsin". Kullanıcının sorusu "mesajlar Chatwoot'ta
  görünecek mi" idi; cevap evet, olaylar aynen iletilir. Uygulaması §9'dadır (override yerine uygulama düzeyinde webhook).

---

## 9. Olaylar önce BeautyAsist'e — çok salonlu düzgün yol (20 Kas 2026)

**Kullanıcının ifadesi:** "bu sadece bir kurum, bir sürü kurum eklenecek, düzgün yol çiz. Önemli olan BeautyAsist'in
EVET/HAYIR gibi mesajları okuması. Chatwoot'ta da bağlantı olacak, oradan görülecek."

```
Müşteri ⇄ WhatsApp (her salonun kendi numarası)
             │  Meta (tek uygulama "Maydanoz Asist"; webhook = BeautyAsist)
             ▼
  BeautyAsist /api/whatsapp/webhook
     ├─ imzayı App Secret ile doğrular (doğrulanamayan olay ne işlenir ne iletilir)
     ├─ olayı AYNEN Chatwoot'a iletir: gövde bayt bayt + X-Hub-Signature-256 (önce doğrudan 3 sn, olmazsa
     │   kalıcı kuyruk: 10 deneme ≈ 4 saat; kuyruk da yazılamazsa 500 → Meta yeniden gönderir)
     └─ phone_number_id → salon: EVET/HAYIR/ERTELE, KVKK ONAYLIYORUM, bekleme EVET + teslim/okundu (kontör doğru)
             ▼
  Chatwoot /webhooks/whatsapp/<herhangi bir kayıtlı numara>
     └─ olayı gövdedeki numaraya göre (display_phone_number + phone_number_id) o salonun gelen kutusuna koyar
```

**Neden tek iletim adresi yeter:** Chatwoot `object == whatsapp_business_account` olan olayda kanalı adresten değil
gövdedeki numaradan bulur (`Webhooks::WhatsappEventsJob#get_channel_from_wb_payload`, kaynakla doğrulandı). İmzayı
uygulama sırrıyla ham gövde üzerinde doğrular; BeautyAsist gövdeyi ve başlığı değiştirmediği için imza geçerli kalır.
Chatwoot'ta kutusu olmayan numaranın olayını Chatwoot yok sayar.

### 9.1 Bir kerelik geçiş (şimdiki numara için) — sırayla

Ön koşullar (biri eksikse geçiş yapılmaz):
1. BeautyAsist canlıda bu sürüm (migration `ChatwootRelay`).
2. Platform › Sistem Ayarları › WhatsApp Altyapısı: **App Secret kayıtlı** (Meta › uygulama › Ayarlar › Temel › Uygulama
   Sırrı; kullanıcı yapıştırır) ve **Webhook Verify Token** dolu. App Secret yoksa BeautyAsist hiçbir olayı doğrulayamaz
   → işlemez ve Chatwoot'a da İLETMEZ (Chatwoot susar).
3. Bugünkü Meta webhook adresi (Meta › uygulama › WhatsApp › Yapılandırma › Geri arama URL'si) okunur ve AYNEN
   **Chatwoot iletim adresi** alanına yazılır. Chatwoot o zaman bugün aldığının aynısını alır.
4. Geri dönüş için Chatwoot'un o gelen kutusundaki **webhook verify token**'ı not edilir (Chatwoot › gelen kutusu ayarları).
5. Numarada ya da WABA'da **webhook override** olmadığı kontrol edilir (öncelik: numara > WABA > uygulama; varsa uygulama
   düzeyindeki değişiklik sessizce etkisiz kalır).

Geçiş:
6. Meta › uygulama › WhatsApp › Yapılandırma: Geri arama URL'si = `https://maydanozasist.beautyasist.com/api/whatsapp/webhook`,
   Doğrulama belirteci = BeautyAsist'teki verify token → **Doğrula ve kaydet** (Meta BeautyAsist'i yoklar). `messages`
   aboneliği açık kalır.
7. Doğrulama:
   - Test telefonundan numaraya yazılır: mesaj Chatwoot'ta görünür (iletim) ve BeautyAsist'te gelen satırı oluşur.
   - Hatırlatma → "EVET" → randevu Onaylandı.
   - Giden mesaj `Sent` → `Delivered` olur (kontör kesinleşir).
   - Chatwoot'tan temsilci yanıtı gider ve Chatwoot'ta iletildi/okundu tikleri görünür (durumlar da iletilir).

**Geri dönüş:** 6. adımdaki URL'yi bugünkü Chatwoot adresine, belirteci 4. adımdaki Chatwoot belirtecine geri alın.

Geçiş ve App Secret onay gerektirir (dış sistem ayarı); Meta'dan inceleme/onay GEREKMEZ.

### 9.2 Yeni salon ekleme (her salon için)

1. **Meta:** numara platformun WABA'sına eklenir (numara doğrulaması + görünen ad onayı — Meta'nın olağan adımları).
   Uygulama incelemesi gerekmez. Şablonlar WABA düzeyindedir: onaylı 5 şablon yeni salonda da geçerli.
2. **Chatwoot:** o numara için WhatsApp gelen kutusu **manuel kurulumla** açılır (Phone Number ID, WABA ID, API anahtarı =
   platform uygulamasının sistem kullanıcısı token'ı).
   - ⚠️ Chatwoot'un gösterdiği webhook adresini ve verify token'ı Meta'ya **GİRMEYİN**. Girilirse uygulamanın webhook'u
     bütün salonlar için Chatwoot'a döner ve BeautyAsist yanıtları göremez.
   - ⚠️ Chatwoot'un "WhatsApp ile bağlan" (embedded signup) akışını KULLANMAYIN. Numara başka bir Meta uygulamasına
     bağlanır ve olayları BeautyAsist'e hiç gelmez.
3. **BeautyAsist:** Platform › WhatsApp › Bağlantılar › salon → phone_number_id, WABA id (hazır şablonlar için şart), görünen
   numara, durum Bağlı. Chatwoot için salon başına ayar YOK (tek iletim adresi hepsine yeter).
   - Şablon adlarını yazmaya gerek yok: salonun Bildirimler › WhatsApp şablonları › **Hazır şablonları ekle** düğmesi boş olanları
     bağlar. Kırmızı/sarı satır kalırsa sebebi satırda yazar.
4. **Paylaşımlı numara:** numara aynı zamanda destek hattıysa bağlantıda "Paylaşımlı numara: yalnız BeautyAsist
   mesajlarına verilen yanıtları kaydet" açılır. Salonun kendi numarasında kapalı kalır.
5. **Deneme:** hatırlatma → EVET → Onaylandı; mesaj Chatwoot'ta da görünür.

### 9.2b Müşteri yanıtları (20 Kas, canlı test sonrası)

- Yanıt yalnız **iki yönlü hatırlatmaya** verilirse randevuya işlenir (EVET → Gelecek, HAYIR → iptal, ERTELE / zaman
  önerisi → Erteleme istedi + önerilen saat). Bildirimler sayfasından gönderilen randevu hatırlatması da artık bu yoldan
  gider. Anlaşılamayan yanıt yöneticiye "kontrol bekliyor" bildirimi olarak düşer. Ayrıntı: TURETILEN_URUNLERE_AKTARIM.md
  paket 22.

### 9.2c Ortak numarayı kullanan öteki Asist (DoctorAsist, 22 Ara 2026)

Meta olayları tek adrese (BeautyAsist) gelir. DoctorAsist aynı numaradan mesaj attığı için hastanın "Geleceğim /
Gelemeyeceğim / Ertele" ve KVKK yanıtları da buraya düşer. Sunucu ayarıyla (panelde yok; adres müşteri mesajı taşır)
yalnız o numaranın olayları aynı bayt ve imzayla öteki Asist'e de iletilir. `backend.env`:

    WhatsApp__EventForwards__0__Url=https://panel.doctorasist.com/api/proxy/api/whatsapp/webhook
    WhatsApp__EventForwards__0__PhoneNumberId=1483540431508918

- Önce DoctorAsist › Platform › Sistem Ayarları › WhatsApp'a aynı Meta uygulamasının **App Secret**'ı kaydedilir. Yoksa
  DoctorAsist imzayı doğrulayamaz ve olayı işlemez (yine 200 döner, olay kaybolur). Değer 32 karakterdir; 22 Ara'da yanlış
  değer (6 karakter) girildiği için ONAYLIYORUM yanıtları düşmedi. Denetim ve sıra: TURETILEN_URUNLERE_AKTARIM.md paket 24.
- Hedefler ayrı denenir; ulaşılamayan hedef kendi işiyle `whatsapp.chatwoot-relay` kuyruğuna düşer.
- Kapatmak için iki satır silinir ve servis yeniden başlatılır; kuyruktaki eski işler gönderilmeden kapanır.

### 9.3 İzleme ve sınırlar

- Doğrudan iletilemeyen olaylar `background_jobs` (`whatsapp.chatwoot-relay`) içinde bekler. 10 denemeden sonra
  Platform › Sistem › Arka plan iş kuyruğu'nda "başarısız" görünür ve oradan yeniden denenebilir. İş yükü müşteri metni
  içerir; başarılılar 7 günde silinir.
- Şimdiki test kurumu Maydanoz destek hattıyla aynı numarada: geçişten sonra bağlantısında "paylaşımlı numara" AÇIK
  olmalı. Yoksa destek mesajları salonun kaydına düşer.
- Meta'nın günlük "işletmenin başlattığı mesaj" sınırı salonlar çoğaldıkça önem kazanır. İşletme doğrulaması
  (Business Verification) bu sınırı yükseltir; WhatsApp Manager'dan izlenir.
