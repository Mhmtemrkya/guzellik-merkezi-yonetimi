// BeautyAsist — merkezi tip tanımları
// Backend DTO'ları (Api*) ve UI model katmanı (normalize edilmiş) burada.

// ---------------------------------------------------------------------------
// Ortak / API zarfı
// ---------------------------------------------------------------------------

export interface ApiErrorPayload {
  code?: string
  message?: string
  detail?: string
}

export interface ApiEnvelope<T> {
  success: boolean
  data?: T
  error?: ApiErrorPayload
  traceId?: string | null
}

export interface PagedResult<T> {
  items: T[]
  total?: number
  totalCount?: number
  page?: number
  pageSize?: number
}

export type ApiResultOrArray<T> = PagedResult<T> | T[] | null | undefined

export interface ApiRequestOptions {
  method?: 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE' | 'OPTIONS'
  headers?: HeadersInit
  body?: unknown
  /** Dizi değerler tekrarlanan anahtar olarak yazılır (?periods=a&periods=b). */
  query?: Record<string, string | number | boolean | null | undefined | readonly string[]>
  token?: string | null
  scope?: ApiScope | false
  cache?: RequestCache
  /** true ise GET yanıt önbelleğini atla (her zaman taze çek). */
  noCache?: boolean
  /** İç kullanım: 401 sonrası token yenilenip istek bir kez tekrar denendiğinde işaretlenir (sonsuz döngü koruması). */
  _retry?: boolean
  /** İç kullanım: çevrimdışı kuyruk tekrar oynatması — ağ hatasında yeniden kuyruklama YAPILMAZ. */
  _outboxBypass?: boolean
}

export interface ApiScope {
  tenantId: string | null
  branchId: string | null
}

// ---------------------------------------------------------------------------
// Auth
// ---------------------------------------------------------------------------

export type UserRole = 'PlatformAdmin' | 'InstitutionOwner' | 'BranchManager' | 'Staff'
export type RoleKey = 'admin' | 'personel' | 'platform'

export interface ApiUser {
  userId: string
  email: string
  fullName?: string | null
  role: UserRole
  tenantId?: string | null
  branchId?: string | null
  permissions?: string[] | null
  mustChangePassword?: boolean
}

export interface ApiStaffCredentials {
  staffId?: string
  fullName?: string
  email?: string
  initialPassword?: string
  tenantName?: string
  branchName?: string | null
  createdAtUtc?: string
}

export interface ApiStaffWithCredentials {
  staff?: ApiStaff & { email?: string | null; permissions?: string[] }
  credentials?: ApiStaffCredentials | null
}

export interface PermissionActionMeta {
  key: string
  label: string
}

export interface PermissionMeta {
  key: string
  label: string
  description: string
  /** Sayfa altındaki işlem (aksiyon) izinleri — "görsün ama yapamasın" ayrımı için. */
  actions?: PermissionActionMeta[]
}

export interface ApiLoginResponse {
  accessToken: string
  refreshToken: string
  expiresAtUtc: string
  user: ApiUser
}

export interface ApiLoginScopeBranch {
  branchId: string
  branchName: string
  city?: string
  isDefault?: boolean
}

export interface ApiLoginScopeTenant {
  tenantId: string
  tenantName: string
  plan?: string
  status?: string
  branches: ApiLoginScopeBranch[]
}

export interface ApiLoginScopeResponse {
  email?: string
  /** Rol gönderilmeden sorgulandıysa backend'in e-postadan tespit ettiği rol. */
  role?: UserRole | null
  tenants: ApiLoginScopeTenant[]
}

export interface SessionUser {
  userId: string
  email: string
  fullName?: string | null
  role: UserRole
  roleLabel: string
  tenantId?: string | null
  branchId?: string | null
  permissions: string[]
  mustChangePassword?: boolean
  avatar: string
}

export interface SessionScope {
  tenants: Institution[]
}

/**
 * Panel girişi 1. adımın yanıtı — HENÜZ OTURUM DEĞİL.
 * Kod doğrulanana kadar hiçbir token istemciye verilmez.
 *
 * TEK İSTİSNA mağaza inceleme hesabıdır: sunucu kod adımını atlar ve oturum alanlarını
 * (`accessToken`, `user` …) bu yanıtta verir. refreshToken'ı proxy HttpOnly çereze taşır.
 */
export interface ApiLoginChallenge extends Partial<ApiLoginResponse> {
  challengeId: string
  /** Kodun gittiği adres, maskeli (yazım hatası fark edilsin). */
  maskedEmail: string
  /** Geliştirme ortamında (ve mağaza inceleme hesabında) kod; diğer hesaplarda canlıda null. */
  devCode?: string | null
}

export interface AuthSession {
  accessToken: string
  refreshToken: string
  expiresAtUtc: string
  user: SessionUser
  scope: SessionScope | null
  selectedTenantId: string | null
  selectedBranchId: string | null
  createdAt: string
}

// ---------------------------------------------------------------------------
// Tenant / Institution / Branch (Platform + Admin)
// ---------------------------------------------------------------------------

export interface ApiBranch {
  id?: string
  branchId?: string
  name?: string
  branchName?: string
  city?: string
  isDefault?: boolean
  /** Şubeye kayıtlı AKTİF personel sayısı — backend canlı sayar (elle girilen kapasite alanı kaldırıldı). */
  staffCount?: number
  /** Eski login-scope alanı; şube listesi `staffCount` döndürür. */
  staff?: number
  todayAppointments?: number
  monthlyRevenue?: number
}

export interface ApiTenant {
  id?: string
  tenantId?: string
  name?: string
  tenantName?: string
  slug?: string
  city?: string
  plan?: string
  status?: string
  userCount?: number
  customerCount?: number
  users?: number
  customers?: number
  mrr?: number
  createdAt?: string
  joined?: string
  ownerName?: string
  owner?: string
  ownerEmail?: string
  domain?: string
  phone?: string | null
  taxNumber?: string | null
  legalName?: string | null
  taxOffice?: string | null
  email?: string | null
  currency?: string
  maxInstallments?: number
  overdueGraceDays?: number
  branchCount?: number
  branches?: ApiBranch[]
  subscriptionPlanId?: string | null
  subscriptionPlanKey?: string | null
  subscriptionPlanName?: string | null
  subscriptionPlanMonthlyPriceTRY?: number
  subscriptionPlanYearlyPriceTRY?: number
  trialEndsAtUtc?: string | null
  /** Ücretli abonelik dönemi: "Monthly" | "Yearly" | null (deneme/süresiz). */
  subscriptionPeriod?: string | null
  /** Ücretli abonelik bitiş tarihi (ISO). Null ise süresiz/deneme. */
  subscriptionEndsAtUtc?: string | null
  /**
   * İnsan-okur kurum kodu (`BA-01`) — destek ekibi kurumu bu kodla bulur.
   * Kod kolonu sonradan eklendiği için çok eski kayıtlarda null olabilir (backfill doldurur).
   */
  code?: string | null
  /** Kurum kendi kendine mi kaydoldu (self-servis 14 gün deneme)? */
  isSelfSignup?: boolean
}

export interface ApiTenantAvailabilityConflict {
  field: 'name' | 'slug' | 'domain' | 'ownerEmail' | string
  value?: string | null
  message: string
  suggestedValue?: string | null
}

export interface ApiTenantAvailability {
  name?: string | null
  suggestedName: string
  nameAvailable: boolean
  suggestedSlug: string
  slugAvailable: boolean
  suggestedDomain: string
  domainAvailable: boolean
  suggestedOwnerEmail: string
  ownerEmailAvailable: boolean
  conflicts: ApiTenantAvailabilityConflict[]
}

/** Kurum oluşturulurken şifre boş bırakıldıysa dönen otomatik yetkili giriş bilgileri. */
export interface ApiTenantCredentials {
  tenantId?: string
  ownerName?: string
  email?: string
  initialPassword?: string
  tenantName?: string
  branchName?: string | null
  mustChangePassword?: boolean
  createdAtUtc?: string
}

export interface ApiTenantWithCredentials {
  tenant?: ApiTenant
  /** Geriye uyumluluk: ilk (birincil) yöneticinin bilgileri. */
  credentials?: ApiTenantCredentials | null
  /** Otomatik şifre üretilen TÜM kurum yöneticileri (birincil + ek). */
  allCredentials?: ApiTenantCredentials[] | null
}

export type TenantStatusKey = 'active' | 'trial' | 'paused'

export interface Branch {
  id: string
  branchId: string
  name: string
  branchName: string
  city: string
  isDefault: boolean
  /** Aktif personel sayısı; `null` = henüz bilinmiyor (login-scope'ta gelmez, şube listesi çekilince dolar). */
  staff: number | null
  todayAppointments: number
  monthlyRevenue: number
}

export interface Institution {
  id: string
  tenantId: string
  name: string
  tenantName: string
  plan: string
  status: string
  branches: Branch[]
}

export interface Tenant {
  id: string
  name: string
  slug: string
  city: string
  plan: string
  status: TenantStatusKey
  users: number
  customers: number
  mrr: number
  joined: string
  owner: string
  domain: string
  phone: string
  taxNumber: string
  email: string
  legalName: string
  taxOffice: string
  currency: string
  maxInstallments: number
  overdueGraceDays: number
  ownerName: string
  health: number
  lastSync: string
  storage: number
  invoicesOpen: number
  loginEmails: string[]
  branchCount: number
  branches: ApiBranch[]
  subscriptionPlanId: string | null
  subscriptionPlanKey: string
  subscriptionPlanName: string
  subscriptionPlanMonthlyPriceTRY: number
  subscriptionPlanYearlyPriceTRY: number
  trialEndsAt: string | null
  /** Ücretli abonelik dönemi: "Monthly" | "Yearly" | null (deneme/süresiz). */
  subscriptionPeriod: string | null
  /** Ücretli abonelik bitiş tarihi (ISO). Null ise süresiz/deneme. */
  subscriptionEndsAt: string | null
  /** İnsan-okur kurum kodu (`BA-01`). Çok eski kayıtlarda boş olabilir. */
  code: string
  /** Kurum kendi kendine mi kaydoldu (self-servis 14 gün deneme)? */
  isSelfSignup: boolean
}

// ---------------------------------------------------------------------------
// Subscription Plans & Usage
// ---------------------------------------------------------------------------

export interface ApiSubscriptionPlan {
  id?: string
  planKey?: string
  name?: string
  description?: string | null
  monthlyPriceTRY?: number
  yearlyPriceTRY?: number
  maxBranches?: number
  maxStaff?: number
  maxCustomers?: number
  maxMonthlyAppointments?: number
  maxMonthlySmsCount?: number
  maxMonthlyWhatsAppCount?: number
  maxMonthlyEmailCount?: number
  maxMonthlyWhatsAppMarketing?: number
  /** Aylık mesaj kredisi harcama tavanı önerisi (WhatsApp + SMS); 0 = platform varsayılanı. */
  defaultSpendCapCredits?: number
  features?: string | null
  displayOrder?: number
  isActive?: boolean
  tenantCount?: number
  /** Fiyat şube başına mı? Paket fiyatları KDV HARİÇTİR. */
  chargePerBranch?: boolean
  customerTiers?: PricingTier[] | null
  consentTiers?: PricingTier[] | null
  yearlyTierMultiplier?: number
}

/** Hacim kademesi: sayaç `above` DEĞERİNİ AŞINCA aylık ek ücret (KDV hariç). Birikmez — aşılan en yüksek kademe geçerli. */
export interface PricingTier {
  above: number
  monthlyFee: number
}

/** Teklif kalemi (KDV hariç). */
export interface QuoteLine {
  code: 'plan' | 'branches' | 'customers' | 'consent' | 'branch-prorated' | string
  label: string
  quantity: number
  unitNet: number
  net: number
}

/** Abonelik teklifi — tahsilatın ve faturanın tek fiyat kaynağı (sunucuda hesaplanır). */
export interface SubscriptionQuote {
  planName: string
  period: 'Monthly' | 'Yearly'
  lines: QuoteLine[]
  subtotal: number
  vatRate: number
  vat: number
  total: number
  branches: number
  customers: number
  consentDocuments: number
}

/** Platform › Faturalama — tüm tutarlar sunucuda fiyatlama motoruyla hesaplanır. */
export interface PlatformBillingOverview {
  kpis: {
    mrrNet: number
    arrNet: number
    collectedThisMonthGross: number
    collectedThisMonthNet: number
    collectedLastMonthGross: number
    outstandingGross: number
    overdueInvoices: number
    activeSubscriptions: number
    trialTenants: number
    cardOnFile: number
    failedPaymentsLast30Days: number
    pendingPayments: number
    nextThirtyDaysRenewalsGross: number
  }
  subscriptions: PlatformSubscriptionRow[]
  recentPayments: PlatformPaymentRow[]
  monthlyCollections: { year: number; month: number; gross: number; net: number; invoiceCount: number }[]
  generatedAtUtc: string
}

export interface PlatformSubscriptionRow {
  tenantId: string
  tenantName: string
  status: 'Trial' | 'Active' | 'Suspended' | 'Cancelled' | string
  planName?: string | null
  period?: 'Monthly' | 'Yearly' | null
  subscriptionEndsAtUtc?: string | null
  trialEndsAtUtc?: string | null
  hasCard: boolean
  cardMasked?: string | null
  branches: number
  customers: number
  signedConsentForms: number
  monthlyEquivalentNet: number
  nextRenewalQuote?: SubscriptionQuote | null
}

export interface PlatformPaymentRow {
  id: string
  tenantId: string
  tenantName: string
  kind: 'Subscription' | 'BranchAddon' | string
  status: 'Pending' | 'Succeeded' | 'Failed' | 'Refunded' | string
  amountTRY: number
  errorMessage?: string | null
  attemptNumber: number
  createdAtUtc: string
  completedAtUtc?: string | null
}

export interface PlatformInvoice {
  id: string
  tenantId: string
  tenantName: string
  number: string
  periodStartUtc: string
  periodEndUtc: string
  amountTRY: number
  status: 'Draft' | 'Sent' | 'Paid' | 'Overdue' | 'Cancelled' | string
  issuedAtUtc: string
  dueDateUtc: string
  paidAtUtc?: string | null
  notes?: string | null
  netAmountTRY: number
  vatAmountTRY: number
  vatRate: number
  paymentReference?: string | null
  lines?: QuoteLine[] | null
  /** Card = karttan otomatik tahsil, Manual = elle kesilen. */
  source: 'Card' | 'Manual' | string
  /** Fatura ÖDENDİĞİNDE dönemi boyunca açılan onam kademesi eşiği; null = kademe açmaz. */
  consentTierAbove?: number | null
  /** Fatura ÖDENDİĞİNDE dönemi boyunca açılan müşteri kademesi eşiği; null = kademe açmaz. */
  customerTierAbove?: number | null
  /** Ödeme bekleyen şube talebi — fatura "Ödendi" yapılınca bu adla şube açılır; null = yok / açıldı. */
  pendingBranchName?: string | null
}

export interface BranchChargeQuote {
  chargeRequired: boolean
  canPurchase: boolean
  reason?: string | null
  quote?: SubscriptionQuote | null
  subscriptionEndsAtUtc?: string | null
  cardMasked?: string | null
  /** Card = kayıtlı karttan çekilir · Invoice = açık fatura kesilir (kart yok / ödeme kapalı) · None = ücret yok. */
  chargeMethod?: 'Card' | 'Invoice' | 'None' | string
  /** Bir şube daha eklenince ücret etkisi (deneme dahil) — sunucu hesaplar; şube başına olmayan pakette yok. */
  impact?: BranchImpact | null
  /** Kesilen şube faturası maydanozasist.com'da ödenebilir (sağlayıcı Maydanoz); değilse platform tahsil eder. */
  invoicePayOnline?: boolean
}

export interface BranchImpact {
  planName: string
  trial: boolean
  branches: number
  unitMonthly: number
  unitYearly: number
  vatRate: number
  currentMonthly: SubscriptionQuote
  nextMonthly: SubscriptionQuote
  nextYearly: SubscriptionQuote
  period?: 'monthly' | 'yearly' | null
  /** Bugünkü şube sayısıyla yıllık teklif (şube silme penceresi; eski sunucuda yok). */
  currentYearly?: SubscriptionQuote | null
}

/** Şube silme önizlemesi: aktarılacak kayıtlar (silinmez) ve paket tutarına etkisi; blocker doluysa silinemez. */
export interface BranchDeletePreview {
  id: string
  name: string
  canDelete: boolean
  blocker?: string | null
  customers: number
  staff: number
  users: number
  appointments: number
  upcomingAppointments: number
  sales: number
  impact?: BranchImpact | null
}

/**
 * Hacim hakkı (kayıtlı müşteri / dijital onam) — "sınırı geçen ödemeden kullanamaz". Kapasite yalnız ÖDENMİŞ
 * faturalardaki kademeden gelir; açık fatura kilidi açmaz (Invoice yolunda platform "Ödendi" yapınca açılır).
 */
export interface TierAllowance {
  /** Customers = kayıtlı müşteri (silinen düşer) · ConsentDocuments = imzalı onam evrakı (silinen de sayılır). */
  dimension: 'Customers' | 'ConsentDocuments' | string
  allowed: boolean
  /** Sayaç: kayıtlı müşteri ya da imzalı evrak. */
  count: number
  /** Ödenmiş kapasite; null = sınırsız. */
  capacity?: number | null
  paidTierAbove?: number | null
  nextTierAbove?: number | null
  nextTierMonthlyFee?: number | null
  canPurchase: boolean
  reason?: string | null
  quote?: SubscriptionQuote | null
  chargeMethod: 'Card' | 'Invoice' | 'None' | string
  cardMasked?: string | null
  /** Bu kademe için kesilmiş, henüz ÖDENMEMİŞ fatura. */
  openInvoiceNumber?: string | null
  subscriptionEndsAtUtc?: string | null
  /** Bir sonraki kademe eşiği aşılınca dönem toplamı (KDV dahil) — sunucu hesaplar; denemede de dolu. */
  impact?: TierImpact | null
}

export interface TierImpact {
  trial: boolean
  period: 'monthly' | 'yearly' | string
  above: number
  currentTotal: number
  nextTotal: number
  increase: number
  increaseNet: number
}

export interface TierUpgradeResult {
  /** Kademe ŞİMDİ açıldı mı? (Fatura yolunda ödeme gelene kadar false.) */
  unlocked: boolean
  pending: boolean
  message: string
  amountTRY: number
  invoiceNumber?: string | null
}

export interface SubscriptionPlan {
  id: string
  planKey: string
  name: string
  description: string
  monthlyPriceTRY: number
  yearlyPriceTRY: number
  maxBranches: number
  maxStaff: number
  maxCustomers: number
  maxMonthlyAppointments: number
  maxMonthlySmsCount: number
  maxMonthlyWhatsAppCount: number
  maxMonthlyEmailCount: number
  maxMonthlyWhatsAppMarketing?: number
  /** Aylık mesaj kredisi harcama tavanı önerisi (WhatsApp + SMS); 0 = platform varsayılanı. */
  defaultSpendCapCredits?: number
  features: string[]
  displayOrder: number
  isActive: boolean
  tenantCount: number
  chargePerBranch: boolean
  customerTiers: PricingTier[]
  consentTiers: PricingTier[]
  yearlyTierMultiplier: number
}

export interface ApiUsageMetric {
  key?: string
  label?: string
  used?: number
  limit?: number
  isUnlimited?: boolean
  percent?: number
  isOver?: boolean
  isWarning?: boolean
}

export interface UsageMetric {
  key: string
  label: string
  used: number
  limit: number
  isUnlimited: boolean
  percent: number
  isOver: boolean
  isWarning: boolean
}

export interface ApiTenantUsage {
  tenantId?: string
  tenantName?: string
  subscriptionPlanId?: string | null
  planName?: string | null
  planKey?: string | null
  planMonthlyPriceTRY?: number
  metrics?: ApiUsageMetric[]
  hasAnyOverflow?: boolean
  hasWarning?: boolean
  maxPercent?: number
}

export interface TenantUsage {
  tenantId: string
  tenantName: string
  subscriptionPlanId: string | null
  planName: string
  planKey: string
  planMonthlyPriceTRY: number
  metrics: UsageMetric[]
  hasOverflow: boolean
  hasWarning: boolean
  maxPercent: number
}

export interface ApiPlanUsageBreakdown {
  planId?: string | null
  planKey?: string
  planName?: string
  tenantCount?: number
  monthlyRevenueTRY?: number
}

export interface PlanUsageBreakdown {
  planId: string | null
  planKey: string
  planName: string
  tenantCount: number
  monthlyRevenueTRY: number
}

export interface ApiPlatformUsageSummary {
  totalTenants?: number
  activeTenants?: number
  trialTenants?: number
  pausedTenants?: number
  monthlyRecurringRevenueTRY?: number
  tenantsAtWarning?: number
  tenantsOverLimit?: number
  planBreakdown?: ApiPlanUsageBreakdown[]
  tenants?: ApiTenantUsage[]
}

export interface PlatformUsageSummary {
  totalTenants: number
  activeTenants: number
  trialTenants: number
  pausedTenants: number
  monthlyRecurringRevenueTRY: number
  tenantsAtWarning: number
  tenantsOverLimit: number
  planBreakdown: PlanUsageBreakdown[]
  tenants: TenantUsage[]
}

// ---------------------------------------------------------------------------
// Feature Catalog (Plan paketinde flag'lenebilir özellikler)
// ---------------------------------------------------------------------------

/**
 * FeatureCatalog.cs içindeki sabitlerle birebir eşleşir. Yeni özellik eklerken
 * önce backend'e ekleyip seed güncelle, sonra burayı genişlet.
 */
export type FeatureKey =
  // Excel
  | 'excel.customers' | 'excel.appointments' | 'excel.services'
  | 'excel.staff' | 'excel.branches' | 'excel.reports'
  // PDF
  | 'pdf.reports' | 'pdf.credentials'
  // Raporlar
  | 'reports.finance' | 'reports.customer' | 'reports.staff' | 'reports.services'
  // Bildirimler
  | 'notifications.sms' | 'notifications.whatsapp' | 'notifications.email'
  | 'notifications.bulk' | 'notifications.templates' | 'notifications.automation'
  // Ön Muhasebe
  | 'accounting.installments' | 'accounting.payments' | 'billing.adisyon'
  // Operasyon
  | 'stock.products' | 'stock.movements'
  | 'categories.expense.custom' | 'categories.service.custom'
  | 'audit.logs'
  // Klinik
  | 'clinical.consultation' | 'clinical.beforeafter' | 'clinical.customfields' | 'clinical.consentforms'
  // Müşteri / CRM
  | 'customers.blacklist' | 'customers.passive'
  // Personel
  | 'staff.commission' | 'staff.schedule'
  // Pazarlama
  | 'marketing.campaigns' | 'loyalty.points' | 'marketing.giftcards'
  // Faz 1 ek özellikler
  | 'finance.cashclosing' | 'appointments.waitlist'
  // Kurum & Sistem
  | 'staff.permissions' | 'approval.workflow' | 'multiBranch'
  | 'api.access' | 'ai.insights' | 'ai.assistant'
  // Güvenlik
  | 'security.devicecontrol'

export type FeatureCategoryKey =
  | 'Excel' | 'Pdf' | 'Reports' | 'Notifications'
  | 'Accounting' | 'Operations' | 'Organization'

export interface ApiFeatureCatalogItem {
  key?: string
  name?: string
  description?: string
  category?: string
  categoryOrder?: number
}

export interface ApiFeatureCatalog {
  items?: ApiFeatureCatalogItem[]
}

export interface FeatureCatalogItem {
  key: FeatureKey
  name: string
  description: string
  category: FeatureCategoryKey
  categoryOrder: number
}

export interface ApiTenantFeatures {
  tenantId?: string
  planId?: string | null
  planKey?: string | null
  planName?: string | null
  activeFeatures?: string[]
}

export interface TenantFeatures {
  tenantId: string
  planId: string | null
  planKey: string
  planName: string
  activeFeatures: Set<FeatureKey>
}

// ---------------------------------------------------------------------------
// Domain (Customer / Staff / Service / Appointment)
// ---------------------------------------------------------------------------

export type CustomerGender = 'Unspecified' | 'Female' | 'Male' | 'Other'

export interface ApiCustomer {
  id?: string
  tenantId?: string
  branchId?: string
  fullName?: string
  name?: string
  phone?: string
  email?: string | null
  birthDate?: string | null
  gender?: CustomerGender
  kvkkConsent?: boolean
  notes?: string | null
  photoUrl?: string | null
  isBlacklisted?: boolean
  blacklistReason?: string | null
  createdAtUtc?: string
  isVip?: boolean
  // --- liste uçlarında sunucuda hesaplanan satır özetleri (tekil uçta 0/null) ---
  debt?: number
  totalSpent?: number
  lastVisitUtc?: string | null
  lastServiceName?: string | null
  appointmentCount?: number
}

/** /customers/stats — liste ve pano kartları için toplu sayaçlar (liste çekilmeden). */
export interface ApiCustomerStats {
  total?: number
  birthdayThisMonth?: number
  kvkkPending?: number
  blacklisted?: number
  newByDay?: Array<{ date?: string; count?: number }>
  vip?: number
  newLast90?: number
  newThisMonth?: number
  newPrevMonth?: number
  totalDebt?: number
  debtorCount?: number
  avgSpent?: number
  topAgeSegment?: string | null
  topAgeSegmentPercent?: number
  /** Ortalama harcamanın dayandığı müşteri sayısı (harcaması olanlar). */
  spenderCount?: number
  /** Yaş segmentinin dayandığı müşteri sayısı (doğum tarihi girilmiş olanlar). */
  ageKnownCount?: number
}

/**
 * /customers/stats/spending — "Ortalama Harcama" kartının dönem seçimli karşılığı.
 * `days` null ise tüm zamanlar; aksi halde son N günde YAPILAN TAHSİLATLAR sayılır.
 */
export interface ApiCustomerSpendingStats {
  days?: number | null
  avgSpent?: number
  spenderCount?: number
  totalSpent?: number
}

export interface ApiPassiveCustomer {
  id?: string
  branchId?: string
  fullName?: string
  phone?: string
  email?: string | null
  lastActivityUtc?: string | null
  daysSinceActivity?: number
}

export interface ApiPassiveCustomerList {
  thresholdDays?: number
  items?: ApiPassiveCustomer[]
}

export interface Customer {
  id: string
  tenantId?: string
  branchId?: string
  name: string
  phone: string
  email: string
  city: string
  tier: string
  joined: string
  createdAt: string
  activePackages: number
  totalSpent: number
  debt: number
  remainingSessions: number
  lastVisit: string
  gender: CustomerGender
  notes: string
  photoUrl: string
  isBlacklisted: boolean
  blacklistReason?: string | null
  isVip: boolean
  /** Liste uçlarında sunucudan gelen satır özetleri. */
  lastVisitUtc?: string | null
  lastServiceName?: string
  appointmentCount?: number
}

export type GiftCardKind = 'Percentage' | 'FixedAmount' | 'StoredValue'

export interface ApiGiftCard {
  id?: string
  tenantId?: string
  branchId?: string | null
  code?: string
  kind?: GiftCardKind
  value?: number
  balance?: number
  validFromUtc?: string | null
  validUntilUtc?: string | null
  maxUses?: number
  usedCount?: number
  isActive?: boolean
  note?: string | null
  customerId?: string | null
  scopeLabel?: string | null
  serviceDefinitionId?: string | null
  servicePackageId?: string | null
  productId?: string | null
  recipientName?: string | null
  isValid?: boolean
}

export interface GiftCard {
  id: string
  code: string
  kind: GiftCardKind
  value: number
  balance: number
  /** Geçerlilik başlangıcı (opsiyonel) — oluşturulma tarihi DEĞİLDİR, ileri tarihli çek olabilir. */
  validFrom: string | null
  validUntil: string | null
  maxUses: number
  usedCount: number
  isActive: boolean
  note: string
  customerId: string | null
  /** Basılı kartta "geçerli ... çekidir" satırındaki kapsam (serbest metin). */
  scopeLabel: string
  /** Çekin bağlandığı hizmet — satış ekranı bunu otomatik seçer. */
  serviceDefinitionId: string | null
  /** Çekin bağlandığı paket. */
  servicePackageId: string | null
  /** Çekin bağlandığı ürün. Üçünden EN FAZLA BİRİ dolu olabilir. */
  productId: string | null
  /** Kartın üzerine basılan alıcı adı; boşsa elle yazılmak üzere boş bırakılır. */
  recipientName: string
  isValid: boolean
}

export type WaitlistStatus = 'Waiting' | 'Notified' | 'Booked' | 'Cancelled'

export interface ApiWaitlistEntry {
  id?: string
  tenantId?: string
  branchId?: string | null
  customerId?: string
  serviceDefinitionId?: string | null
  staffMemberId?: string | null
  preferredDate?: string
  status?: WaitlistStatus
  note?: string | null
  createdAtUtc?: string
  preferredStartUtc?: string | null
  durationMinutes?: number | null
  customerName?: string | null
  customerPhone?: string | null
  serviceName?: string | null
  staffName?: string | null
}

export interface WaitlistEntry {
  id: string
  customerId: string
  serviceDefinitionId: string | null
  staffMemberId: string | null
  preferredDate: string
  status: WaitlistStatus
  note: string
  createdAt: string
  /** İstenen slotun tam başlangıcı (ISO UTC); saatsiz (eski) kayıtlarda null. */
  preferredStartUtc: string | null
  durationMinutes: number | null
  customerName?: string
  customerPhone?: string
  /** Beklenen işlem (hizmet) adı — backend'den gelir; istemci eşleştirmesine gerek yok. */
  serviceName?: string
  staffName?: string
}

export interface ApiCashClosing {
  id?: string
  branchId?: string | null
  businessDate?: string
  openingBalance?: number
  cashIncome?: number
  cashExpense?: number
  systemCash?: number
  countedCash?: number
  difference?: number
  note?: string | null
  createdAtUtc?: string
}

export interface CashClosing {
  id: string
  businessDate: string
  openingBalance: number
  cashIncome: number
  cashExpense: number
  systemCash: number
  countedCash: number
  difference: number
  note: string
  createdAt: string
}

export interface ApiCashClosingPreview {
  businessDate?: string
  cashIncome?: number
  cashExpense?: number
  suggestedOpening?: number
  systemCash?: number
  alreadyClosed?: boolean
}

export interface ApiStaff {
  id?: string
  tenantId?: string
  branchId?: string
  tenantUserId?: string | null
  fullName?: string
  name?: string
  title?: string
  role?: string
  specialties?: string
  dept?: string
  phone?: string
  email?: string | null
  isActive?: boolean
  active?: boolean
  permissions?: string[]
  sessionsThisMonth?: number
  performanceScore?: number
  commissionRate?: number
  photoUrl?: string | null
  averageRating?: number | null
  ratingCount?: number
}

export interface Staff {
  id: string
  tenantId?: string
  branchId?: string
  tenantUserId?: string | null
  name: string
  role: string
  dept: string
  /** Ham uzmanlık listesi (virgüllü kategori/hizmet adları) — boşsa kısıt yok. */
  specialties: string
  phone: string
  email?: string | null
  active: boolean
  permissions: string[]
  sessionsThisMonth: number
  performanceScore: number
  commissionRate?: number
  photoUrl: string
  averageRating?: number | null
  ratingCount?: number
}

// ---------- Personel çizelge / izin (4A) ----------
export interface ApiStaffTimeOff {
  id?: string
  staffMemberId?: string
  staffName?: string | null
  date?: string
  reason?: string | null
  startMinute?: number | null
  endMinute?: number | null
  isFullDay?: boolean | null
}

/** Kapalı gün/saat. Dakikalar yerel (TR) gün içi dakika: 540 = 09:00. Tüm gün = 0–1440. */
export interface StaffTimeOff {
  id: string
  staffMemberId: string
  staffName: string
  date: string
  reason: string
  startMinute: number
  endMinute: number
  isFullDay: boolean
}

// ---------- Kampanya (4C) ----------
export type DiscountTypeKey = 'Percent' | 'Amount'
export type CampaignTargetKey = 'All' | 'Service' | 'Package'

export interface ApiCampaign {
  id?: string
  tenantId?: string
  branchId?: string | null
  name?: string
  discountType?: DiscountTypeKey | string
  discountValue?: number
  target?: CampaignTargetKey | string
  targetId?: string | null
  startDate?: string
  endDate?: string
  isActive?: boolean
  isRunning?: boolean
}

export interface Campaign {
  id: string
  tenantId?: string
  branchId: string | null
  name: string
  discountType: DiscountTypeKey
  discountValue: number
  target: CampaignTargetKey
  targetId: string | null
  startDate: string
  endDate: string
  isActive: boolean
  isRunning: boolean
}

// ---------- Sadakat / puan (4B) ----------
export interface ApiLoyaltyTransaction {
  id?: string
  customerId?: string
  points?: number
  sourceType?: string
  description?: string | null
  occurredAtUtc?: string
}

export interface ApiLoyaltyBalance {
  customerId?: string
  balance?: number
  totalEarned?: number
  totalRedeemed?: number
  history?: ApiLoyaltyTransaction[]
}

export interface LoyaltyTransaction {
  id: string
  points: number
  sourceType: string
  description: string
  occurredAtUtc: string
}

export interface LoyaltyBalance {
  customerId: string
  balance: number
  totalEarned: number
  totalRedeemed: number
  history: LoyaltyTransaction[]
}

export type CatalogStatusKey = 'Active' | 'Draft' | 'Passive' | 'Archived' | 'Cancelled'

export interface ApiService {
  id?: string
  tenantId?: string
  branchId?: string
  name?: string
  category?: string
  subCategory?: string | null
  group?: string
  session?: number
  /** Varsayılan seans sayısı — paket oluşturmada ön-dolum (orada düzenlenebilir). */
  defaultSessionCount?: number
  price?: number
  durationMinutes?: number
  duration?: number
  isActive?: boolean
  iconKey?: string | null
  status?: CatalogStatusKey | string | number
  /** Sadakat puanı karşılığı hediye maliyeti (null/0 = hediye edilemez). */
  loyaltyPointCost?: number | null
}

export interface Service {
  id: string
  tenantId?: string
  branchId?: string
  group: string
  subGroup: string
  name: string
  session: number
  price: number
  duration: number
  isActive: boolean
  iconKey: string
  status: CatalogStatusKey
  /** Sadakat puanı karşılığı hediye maliyeti (0 = hediye edilemez). */
  loyaltyPointCost: number
}

export interface ApiServicePackageItem {
  serviceDefinitionId?: string
  serviceName?: string | null
  sessionCount?: number
  unitPrice?: number
}

export interface ApiServicePackage {
  id?: string
  tenantId?: string
  branchId?: string | null
  name?: string
  description?: string | null
  category?: string | null
  subCategory?: string | null
  totalPrice?: number
  depositAmount?: number
  installmentCount?: number
  isActive?: boolean
  items?: ApiServicePackageItem[]
  totalDurationMinutes?: number
  totalSessions?: number
  iconKey?: string | null
  status?: CatalogStatusKey | string | number
  updatedAtUtc?: string | null
  /** Sadakat puanı karşılığı hediye maliyeti (null/0 = hediye edilemez). */
  loyaltyPointCost?: number | null
  /** Paket TANIMININ iptali (kurum vazgeçti) — müşterinin satış iptalinden ayrıdır. */
  cancelledAtUtc?: string | null
  cancellationReason?: string | null
}

export interface ServicePackageItem {
  serviceDefinitionId: string
  serviceName: string
  sessionCount: number
  unitPrice: number
}

export interface ServicePackage {
  id: string
  tenantId?: string
  branchId?: string | null
  name: string
  description: string
  category: string
  subCategory: string
  totalPrice: number
  depositAmount: number
  installmentCount: number
  isActive: boolean
  items: ServicePackageItem[]
  totalDurationMinutes: number
  totalSessions: number
  iconKey: string
  status: CatalogStatusKey
  updatedAt: string
  /** Sadakat puanı karşılığı hediye maliyeti (0 = hediye edilemez). */
  loyaltyPointCost: number
  /** Paket TANIMININ iptal gerekçesi (kurum vazgeçti). Müşterinin satış iptalinden ayrıdır. */
  cancellationReason: string
}

export type InstallmentStatusKey = 'Planned' | 'Paid' | 'Cancelled'

export interface ApiInstallment {
  id?: string
  no?: number
  dueDate?: string
  amount?: number
  /** Bu taksite dağıtılan tahsilat (kısmi/tam ödeme). */
  paidAmount?: number
  status?: InstallmentStatusKey | string
  paidAtUtc?: string | null
}

export interface ApiAccountPayment {
  id?: string
  amount?: number
  method?: string | null
  reference?: string | null
  occurredAtUtc?: string
}

export interface ApiCustomerAccount {
  id?: string
  tenantId?: string
  branchId?: string | null
  customerId?: string
  customerName?: string | null
  customerPhone?: string | null
  servicePackageId?: string | null
  servicePackageName?: string | null
  name?: string
  totalAmount?: number
  depositAmount?: number
  paidAmount?: number
  remainingAmount?: number
  isActive?: boolean
  notes?: string | null
  installments?: ApiInstallment[]
  payments?: ApiAccountPayment[]
  appointmentRevenue?: number
  completedAppointmentCount?: number
  createdAtUtc?: string
  /** Tüm borcu aşan tahsilat (fazla ödeme / kredi). */
  creditBalance?: number
  // --- satış kimliği (müşteri kartı "Paket & Hizmet Satışları") ---
  soldAtUtc?: string
  soldByStaffMemberId?: string | null
  soldByStaffName?: string | null
  /** Geçmiş satışta seansları uygulayan personel ("kim yaptı"). */
  appliedByStaffMemberId?: string | null
  appliedByStaffName?: string | null
  isHistorical?: boolean
  cancelledAtUtc?: string | null
  cancellationReason?: string | null
  sessionsTotal?: number
  sessionsUsed?: number
  sessionsRemaining?: number
  items?: ApiCustomerAccountItem[]
  saleStatus?: string
}

export interface ApiCustomerAccountItem {
  serviceDefinitionId?: string | null
  name?: string
  amount?: number
  sessionsTotal?: number
  sessionsUsed?: number
}

export interface AccountInstallmentItem {
  id: string
  no: number
  dueDate: string
  amount: number
  /** Bu taksite dağıtılan tahsilat. */
  paidAmount: number
  /** Bu taksitten kalan (amount − paidAmount). */
  remaining: number
  status: InstallmentStatusKey
  paidAtUtc: string | null
  overdue: boolean
}

export interface AccountPayment {
  id: string
  amount: number
  method: string
  reference: string
  occurredAtUtc: string
}

export interface CustomerAccount {
  id: string
  tenantId?: string
  branchId?: string | null
  customerId: string
  customerName: string
  customerPhone: string
  servicePackageId: string | null
  servicePackageName: string
  name: string
  totalAmount: number
  depositAmount: number
  paidAmount: number
  remainingAmount: number
  creditBalance: number
  isActive: boolean
  notes: string
  installments: AccountInstallmentItem[]
  payments: AccountPayment[]
  appointmentRevenue: number
  completedAppointmentCount: number
  createdAtUtc: string
  nextDueDate: string | null
  nextDueAmount: number
  hasOverdue: boolean
  // --- satış kimliği ---
  /** Satışın gerçekte yapıldığı tarih (geçmiş kayıtta geçmiş bir tarih). */
  soldAtUtc: string
  soldByStaffName: string
  /** Geçmiş satışta seansları uygulayan personel. */
  appliedByStaffName: string
  /** Yazılıma geçmeden önceki satışın elle girilmiş kaydı. */
  isHistorical: boolean
  cancelledAtUtc: string | null
  cancellationReason: string
  sessionsTotal: number
  sessionsUsed: number
  sessionsRemaining: number
  items: CustomerAccountItem[]
  /** 'Active' | 'Completed' | 'Cancelled' */
  saleStatus: SaleStatusKey
}

export type SaleStatusKey = 'Active' | 'Completed' | 'Cancelled'

/**
 * ARŞİVDEKİ iptal edilmiş satış. Canlı cari listesinde YER ALMAZ — iptalde kayıt
 * `cancelled_sales` tablosuna taşınıp canlı tablolardan silinir. "İptal Edilenler" ekranı
 * bu listeyi ayrı çeker (adminApi.listCancelledSales).
 */
export interface CancelledSale {
  id: string
  /** Silinen carinin Id'si — "iptali geri al" bununla da çağrılabilir. */
  originalAccountId: string
  branchId: string | null
  customerId: string
  customerName: string
  customerPhone: string
  servicePackageId: string | null
  name: string
  totalAmount: number
  depositAmount: number
  /** İptal anında müşteriden fiilen tahsil edilmiş toplam. */
  collectedAmount: number
  /** Bunun müşteriye geri ödenen kısmı. */
  refundedAmount: number
  /** Kurumda kalan (tahsil − iade) — gelirde sayılmaya devam eden tutar. */
  retainedAmount: number
  soldAtUtc: string
  soldByStaffName: string
  isHistorical: boolean
  sessionsTotal: number
  sessionsUsed: number
  adisyonId: string | null
  /**
   * İptal edilen satışın PAKETE bağlı seans kimlikleri. İptalde seans satırları silinir ama
   * randevunun bağı kalır; müşteri geçmişi bu listeyle "paketten mi" sorusunu iptalden SONRA da
   * doğru yanıtlar (yoksa iş "İşlemler" sekmesine kayıyordu).
   */
  packageSessionIds: string[]
  /**
   * İptal edilen satışın TÜM seans kimlikleri (paket + TEKİL hizmet). Yalnız paket kimlikleri
   * bilinince, iptal edilmiş TEKİL hizmet randevusu "bağ çözülemedi" sayılıp sezgiye düşüyor ve
   * müşterinin aynı hizmeti içeren BAŞKA paketi varsa yanlışlıkla "Seanslar"a yazılıyordu.
   */
  allSessionIds: string[]
  /** Arşivlenmiş tahsilatlar — ekstre gerçek tarih/yöntemi buradan okur. */
  payments: { id: string; amount: number; method: string; reference: string; occurredAtUtc: string }[]
  /**
   * Müşteriye yapılan İADELER — paranın çıktığı GERÇEK kanal (nakit/kart/havale).
   * Ekstre bunu "müşteriye geri ödendi" diye sentetik bir metinle gösteriyordu; kart iadesi
   * kasa kırılımında nakit çıkışı gibi okunuyordu. Bir iptalin birden çok kısmi iadesi olabilir.
   */
  refunds: { id: string; amount: number; method: string; reference: string; refundedAtUtc: string; reason: string }[]
  cancelledAtUtc: string
  cancellationReason: string
}

export interface CustomerAccountItem {
  serviceDefinitionId: string | null
  name: string
  amount: number
  sessionsTotal: number
  sessionsUsed: number
}

export interface ApiCustomerPackageSession {
  id?: string
  customerAccountId?: string
  servicePackageId?: string
  serviceDefinitionId?: string
  serviceName?: string
  totalSessions?: number
  usedSessions?: number
  remainingSessions?: number
}

// ---------- Pano "Genel Rapor" (cari/taksit/seans özeti) ----------
export interface ApiAccountMonthlyInstallment {
  year?: number
  month?: number
  due?: number
  collected?: number
  remaining?: number
  deposit?: number
  /** TAHSİLAT ekseni: o ay GERÇEKTEN kasaya giren toplam (bkz. AccountMonthlyInstallment). */
  collectedInMonth?: number
}

/** Pano "Hizmet Raporu" kartları — paket raporundan ayrı, kategori HİZMETİN kategorisidir. */
export interface ApiServiceReport {
  serviceSalesCount?: number
  activeSoldServiceCount?: number
  cancelledSoldServiceCount?: number
  sessionsTotal?: number
  sessionsUsed?: number
  sessionsRemaining?: number
  revenue?: number
}

export interface ApiAccountReport {
  packageSalesCount?: number
  customersWithPackages?: number
  activeSoldPackageCount?: number
  cancelledSoldPackageCount?: number
  totalAccounts?: number
  activeAccounts?: number
  sessionsTotal?: number
  sessionsUsed?: number
  sessionsRemaining?: number
  totalReceivable?: number
  totalCollected?: number
  /** Σ kalan borç — SATIŞ bazlı (taksitsiz peşin satış dahil). */
  openReceivable?: number
  /** Σ tahsilat — SATIŞ bazlı (peşinat + taksit + genel tahsilat − iade). */
  totalPaid?: number
  overdueAmount?: number
  collectedThisMonth?: number
  monthlyInstallments?: ApiAccountMonthlyInstallment[]
  categories?: ApiPackageCategoryBreakdown[]
  customers?: ApiPackageCustomerBreakdown[]
}

export interface ApiPackageSeller {
  staffMemberId?: string | null
  staffName?: string
  soldCount?: number
  customerCount?: number
  sessionsTotal?: number
  amount?: number
}

export interface ApiPackageCategoryService {
  serviceDefinitionId?: string
  serviceName?: string
  soldCount?: number
  customerCount?: number
  sessionsTotal?: number
  sessionsUsed?: number
  sessionsRemaining?: number
  amount?: number
  sellers?: ApiPackageSeller[]
}

export interface ApiPackageCategoryBreakdown {
  category?: string
  soldCount?: number
  customerCount?: number
  sessionsTotal?: number
  sessionsUsed?: number
  sessionsRemaining?: number
  amount?: number
  services?: ApiPackageCategoryService[]
  sellers?: ApiPackageSeller[]
}

export interface ApiPackageCustomerBreakdown {
  customerId?: string
  customerName?: string
  accountCount?: number
  packageNames?: string[]
  installmentCount?: number
  paidInstallmentCount?: number
  overdueInstallmentCount?: number
  totalAmount?: number
  paidAmount?: number
  remainingAmount?: number
  overdueAmount?: number
  nextDueDate?: string | null
  nextDueAmount?: number
  sessionsTotal?: number
  sessionsUsed?: number
  sessionsRemaining?: number
  sellers?: ApiPackageSeller[]
}

export interface AccountMonthlyInstallment {
  year: number
  month: number
  /** "Haz" gibi kısa ay etiketi (tr-TR). */
  label: string
  /** TAHAKKUK: o ay vadesi gelen taksitler + o ay alınan peşinat. */
  due: number
  /** TAHAKKUK: o ayın VADESİNE dağıtılan tahsilat (peşinat dahil). */
  collected: number
  remaining: number
  /**
   * `collected` içindeki PEŞİNAT payı. Grafikte ayrı bant çizilir: peşinat taksit satırı
   * üretmediği için eskiden hiç görünmüyordu (30.000'lik satışın peşin 10.000'i grafikte yoktu).
   * Toplama katmak yetmez — ayrılmazsa taksit tahsilatıyla karışıp "taksitler ödendi" gibi okunur.
   */
  deposit: number
  /**
   * TAHSİLAT EKSENİ: o ay GERÇEKTEN kasaya giren toplam (hangi taksiti kapattığına bakılmaz).
   *
   * `collected`ten AYRI bir sorudur: Eylül vadeli 1.000 ₺ Ağustos'ta tahsil edilirse Ağustos'un
   * `collectedInMonth`i 1.000, Eylül'ün `collected`ı 1.000 olur. Tek seri çizildiğinde bu,
   * "Ağustos'ta hiç para girmemiş" gibi okunuyordu.
   */
  collectedInMonth: number
}

export interface AccountReport {
  packageSalesCount: number
  customersWithPackages: number
  /** "Aktif Paket" — dönemde satılanlardan seansı hâlâ devam eden satış adedi. */
  activeSoldPackageCount: number
  /** "İptal Edilen" — satılmış ama sonradan iptal edilmiş satış adedi. */
  cancelledSoldPackageCount: number
  totalAccounts: number
  activeAccounts: number
  sessionsTotal: number
  sessionsUsed: number
  sessionsRemaining: number
  /** TAKSİT planındaki kalan — peşin satış ve peşinat BURAYA GİRMEZ (Paket Raporu KPI'ı). */
  totalReceivable: number
  /** TAKSİT planına dağıtılan tahsilat + peşinat (Paket Raporu KPI'ı). */
  totalCollected: number
  /** SATIŞ bazlı kalan borç — Ön Muhasebe'deki "Toplam açık alacak" ile aynı taban. */
  openReceivable: number
  /** SATIŞ bazlı toplam tahsilat — peşin satışlar dahil. */
  totalPaid: number
  overdueAmount: number
  collectedThisMonth: number
  monthlyInstallments: AccountMonthlyInstallment[]
  categories: PackageCategoryBreakdown[]
  customers: PackageCustomerBreakdown[]
}

/** "Kim sattı" satırı — satışı yapan personelin adet/seans/tutar payı. */
export interface PackageSeller {
  staffMemberId: string | null
  staffName: string
  soldCount: number
  customerCount: number
  sessionsTotal: number
  amount: number
}

export interface PackageCategoryService {
  serviceDefinitionId: string
  serviceName: string
  soldCount: number
  customerCount: number
  sessionsTotal: number
  sessionsUsed: number
  sessionsRemaining: number
  amount: number
  sellers: PackageSeller[]
}

export interface PackageCategoryBreakdown {
  category: string
  soldCount: number
  customerCount: number
  sessionsTotal: number
  sessionsUsed: number
  sessionsRemaining: number
  amount: number
  services: PackageCategoryService[]
  sellers: PackageSeller[]
}

export interface PackageCustomerBreakdown {
  customerId: string
  customerName: string
  accountCount: number
  packageNames: string[]
  installmentCount: number
  paidInstallmentCount: number
  overdueInstallmentCount: number
  totalAmount: number
  paidAmount: number
  remainingAmount: number
  overdueAmount: number
  /** ISO tarih (yyyy-MM-dd) ya da null. */
  nextDueDate: string | null
  nextDueAmount: number
  sessionsTotal: number
  sessionsUsed: number
  sessionsRemaining: number
  /** Bu müşteriye satışı kim yaptı — personel bazlı adet/tutar payı. */
  sellers: PackageSeller[]
}

export type TreatmentPhotoKind = 'Before' | 'After' | 'Progress'

export interface ApiTreatmentPhoto {
  id?: string
  customerId?: string
  serviceDefinitionId?: string | null
  serviceName?: string | null
  kind?: TreatmentPhotoKind
  imageUrl?: string
  takenAtUtc?: string
  note?: string | null
}

export interface ApiPlatformMessagingSettings {
  smsEnabled?: boolean
  smsProvider?: string
  hasSmsApiKey?: boolean
  hasSmsApiSecret?: boolean
  smsSender?: string | null
  smsApiUrl?: string | null
  smsConfigured?: boolean
  emailEnabled?: boolean
  emailFromAddress?: string | null
  emailFromName?: string | null
  smtpHost?: string | null
  smtpPort?: number
  smtpUsername?: string | null
  hasSmtpPassword?: boolean
  smtpUseSsl?: boolean
  emailConfigured?: boolean
  // WhatsApp (Meta Cloud API) — platform geneli; müşteri OTP/2FA kodu buradan gider
  whatsAppEnabled?: boolean
  whatsAppProvider?: string
  whatsAppPhoneNumberId?: string | null
  hasWhatsAppAccessToken?: boolean
  whatsAppBusinessAccountId?: string | null
  whatsAppConfigured?: boolean
  hasWhatsAppAppSecret?: boolean
  whatsAppVerifyToken?: string | null
  /** Chatwoot köprüsü anahtarı tanımlı mı (anahtarın kendisi hiç dönmez). */
  hasChatwootWebhookSecret?: boolean
  /** Olaylar önce BeautyAsist'e: imzası doğrulanan her Meta olayının aynen iletildiği Chatwoot adresi. */
  chatwootRelayUrl?: string | null
  // Ödeme (iyzico) — anahtarların KENDİSİ dönmez, yalnız "tanımlı mı" bilgisi döner.
  paymentsEnabled?: boolean
  paymentProvider?: string
  hasIyzicoApiKey?: boolean
  hasIyzicoSecretKey?: boolean
  iyzicoBaseUrl?: string | null
  paymentsReturnUrl?: string | null
  paymentsConfigured?: boolean
}

export interface ApiMessagingTestResult {
  success?: boolean
  simulated?: boolean
  providerMessageId?: string | null
  error?: string | null
}

export type WhatsAppConfirmation = 'None' | 'Pending' | 'Confirmed' | 'Declined' | 'RescheduleRequested'

export interface ApiWhatsAppSettings {
  enabled?: boolean
  phoneNumberId?: string | null
  displayPhoneNumber?: string | null
  connectionStatus?: 'NotConnected' | 'Pending' | 'Connected' | 'Disabled'
  isConnected?: boolean
  businessAccountId?: string | null
  reminderTemplate?: string | null
  provider?: string
  webhookUrl?: string
  marketingEnabled?: boolean
  allowWalletOverage?: boolean
  /** Aylık mesaj kredisi harcama tavanı (WhatsApp + SMS). null = paket/platform varsayılanı. */
  monthlySpendCapCredits?: number | null
  /** Meta onaylı şablon adları — 24 saat penceresi kapalıyken serbest metin iletilmez. */
  kvkkTemplateName?: string | null
  reminderTemplateName?: string | null
  templateLanguageCode?: string
  waitlistOfferTemplateName?: string | null
  waitlistActivatedTemplateName?: string | null
  ratingTemplateName?: string | null
  /** Tek yönlü bildirimlerin kanalı. SMS seçilirse plan SMS kotasından / mesaj kredisinden düşer. */
  ratingLinkChannel?: OneWayChannel
  waitlistActivatedChannel?: OneWayChannel
  /** WhatsApp: açık rıza isteği (ONAYLIYORUM). SMS: yalnız aydınlatma metni linki — rıza alınmaz. */
  kvkkChannel?: OneWayChannel
}

/** Tek yönlü bildirimlerde kurumun seçebildiği kanal. */
export type OneWayChannel = 'WhatsApp' | 'Sms'

// --- Mesaj kredisi (WhatsApp + SMS ortak cüzdan) ---
// 12 Kas 2026'da ₺ "kontör"den krediye geçildi: 1 kredi = 1 WhatsApp hatırlatma.
export type WhatsAppMessageCategory = 'Utility' | 'Marketing' | 'Authentication' | 'Service'
/** OwnAccount = kurumun kendi SMS hesabından (kota/kredi düşmez). */
export type WhatsAppBillingSource = 'None' | 'Quota' | 'Wallet' | 'Simulation' | 'OwnAccount'
export type WalletTransactionType = 'TopUp' | 'Reserve' | 'Capture' | 'Refund' | 'Adjustment' | 'Conversion'
/** Defter satırının birimi: dönüşüm öncesi satırlar ₺ (Try), sonrakiler kredi. */
export type WalletUnit = 'Try' | 'Credit'
export type CreditPurchaseStatus = 'Pending' | 'Approved' | 'Rejected' | 'Cancelled' | 'Failed'

export interface ApiCreditPackage {
  id: string
  name: string
  description?: string | null
  /** KDV HARİÇ fiyat (₺); platform bunu düzenler. */
  priceTry: number
  /** Ödenecek tutar (₺, KDV dahil). */
  priceWithVatTry: number
  /** Cüzdana eklenen kredi. */
  grantsCredits: number
  displayOrder: number
  isActive: boolean
  /** Paketin kanalındaki tahmini mesaj (WhatsApp: hatırlatma, SMS: tek parçalık SMS). */
  estimatedUtilityMessages: number
  /** SMS ve WhatsApp kredisi ayrı (18 Kas 2026); eski paketler WhatsApp. */
  channel?: CreditChannel
}

/** Mesaj kredisinin kanalı: her kanalın kendi bakiyesi, paketi ve birim fiyatı vardır. */
export type CreditChannel = 'WhatsApp' | 'Sms'

export interface ApiMessagingWallet {
  tenantId: string
  balanceCredits: number
  reservedCredits: number
  availableCredits: number
  lifetimeTopUpCredits: number
  lifetimeSpentCredits: number
  lowBalanceThresholdCredits: number
  isLowBalance: boolean
  utilityUsed: number
  utilityLimit: number
  marketingUsed: number
  marketingLimit: number
  smsUsed: number
  smsLimit: number
  monthlySpentCredits: number
  monthlySpendCapCredits?: number | null
  marketingEnabled: boolean
  allowWalletOverage: boolean
  /** WhatsApp hatırlatma (Utility) mesaj başı kredi. */
  utilityCreditCost: number
  /** WhatsApp kampanya (Marketing) mesaj başı kredi. */
  marketingCreditCost: number
  /** SMS parça başı kredi (Unicode: 70 karaktere kadar 1 parça, üstü 67'lik parçalar). */
  smsCreditsPerPart: number
  estimatedUtilityMessages: number
  estimatedSmsMessages: number
  /** Paket dışı kredi alımında 1 kredinin ₺ fiyatı (KDV hariç). */
  creditUnitPriceTry: number
  /** Kredi fiyatlarına eklenen KDV oranı (0,20). */
  vatRate: number
  billingEnabled: boolean
  creditPackages: ApiCreditPackage[]
  /** Ödeme maydanozasist.com'da (sağlayıcı Maydanoz): kart ya da havale / EFT orada seçilir. */
  payOnMaydanoz?: boolean
  // ---- SMS KREDİSİ (18 Kas 2026: WhatsApp'tan AYRI; yukarıdaki bakiye / harcama / fiyat alanları WhatsApp'ın) ----
  smsBalanceCredits?: number
  smsReservedCredits?: number
  smsAvailableCredits?: number
  smsLifetimeTopUpCredits?: number
  smsLifetimeSpentCredits?: number
  smsIsLowBalance?: boolean
  smsMonthlySpentCredits?: number
  smsCreditUnitPriceTry?: number
}

export interface ApiWalletTransaction {
  id: string
  type: WalletTransactionType
  unit: WalletUnit
  amount: number
  balanceAfter: number
  description?: string | null
  category?: WhatsAppMessageCategory | null
  channel?: 'Sms' | 'WhatsApp' | 'Email' | null
  createdAtUtc: string
}

export interface ApiCreditPurchase {
  id: string
  tenantId: string
  tenantName?: string | null
  creditPackageId?: string | null
  packageName: string
  priceTry: number
  grantsCredits: number
  status: CreditPurchaseStatus
  note?: string | null
  createdAtUtc: string
  processedAtUtc?: string | null
  /** Kartla ödeme talebiyse sağlayıcı adı; havale talebinde null. Elle onay YALNIZ null olanlarda. */
  provider?: string | null
  /** Yüklenecek kredinin kanalı (eski talepler WhatsApp). */
  channel?: CreditChannel
}

export interface ApiWhatsAppPricingRule {
  id: string
  category: WhatsAppMessageCategory
  metaUsdPrice: number
  /** Bu kategoride mesaj başı düşen kredi. */
  creditCost: number
  effectiveFromUtc: string
  note?: string | null
  isActive: boolean
  estimatedMetaTry: number
}

export interface ApiWhatsAppBillingSettings {
  billingEnabled: boolean
  chargeSimulated: boolean
  usdTryRate: number
  lowBalanceThresholdCredits: number
  defaultMonthlySpendCapCredits?: number | null
  autoApproveTopUps: boolean
  smsCreditsPerPart: number
  /** WhatsApp kredisinin paket dışı birim fiyatı (₺, KDV hariç). */
  creditUnitPriceTry: number
  /** SMS kredisinin paket dışı birim fiyatı (₺, 18 Kas 2026). */
  smsCreditUnitPriceTry?: number
}

/** Toplu gönderim ÖNCESİ tahmin (gönderimle aynı kitle + metin kuralı; kesin karar gönderimde). */
export interface ApiNotificationSendEstimate {
  channel: 'Sms' | 'WhatsApp' | 'Email'
  marketing: boolean
  recipients: number
  reachable: number
  totalSmsParts: number
  maxSmsParts: number
  /** Plan kotasında kalan mesaj; -1 sınırsız. */
  quotaRemaining: number
  quotaCovered: number
  creditMessages: number
  creditsNeeded: number
  availableCredits: number
  costPerUnit: number
  expectedToSend: number
  live: boolean
  warnings: string[]
  sampleBody: string
  sampleRecipientName?: string | null
  /** SMS kurumun KENDİ hesabından gidecek: kota/kredi düşmez, ücreti sağlayıcısı keser. */
  ownAccount?: boolean
}

/** Kurumun kendi SMS hesabı bağlantısının durumu. */
export type SmsConnectionStatus = 'NotConnected' | 'PendingTest' | 'Failed' | 'Connected' | 'Disabled'

/**
 * Kurumun KENDİ SMS hesabı (Verimor / Netgsm). Açık + test SMS'iyle doğrulanmışsa müşteri SMS'leri
 * bu hesaptan gider. Parola hiçbir yanıtta gelmez; kullanıcı adı yalnız son 4 hanesiyle.
 */
export interface ApiSmsConnection {
  status: SmsConnectionStatus
  /** Gönderim şu an bu hesaptan mı yapılıyor? */
  active: boolean
  provider?: string | null
  usernameHint?: string | null
  hasPassword: boolean
  sender?: string | null
  enabled: boolean
  verifiedAtUtc?: string | null
  lastTestAtUtc?: string | null
  lastError?: string | null
  /** Yalnız kurum sahibi (ve platform yöneticisi) değiştirebilir. */
  canManage: boolean
  /** Sağlayıcı panelinde izin verilmesi gereken sunucu IP'si. */
  serverIp?: string | null
  suggestedTestPhone?: string | null
  providers: string[]
  /** Paket SMS içeriyor mu? false ise bağlama/test reddedilir (kendi hesap da paket kapısına tabidir). */
  smsFeatureAllowed?: boolean
}

export interface ApiSmsConnectionTestResult {
  sent: boolean
  error?: string | null
  connection: ApiSmsConnection
}

export interface ApiSmsSendResult {
  sent: boolean
  simulated: boolean
  toPhone: string
  body: string
  parts: number
  chargedCredits: number
  error?: string | null
}

/** Bir sistem mesajının bağlı Meta şablonu (`/api/admin/whatsapp/template-bindings`). */
export interface ApiWhatsAppTemplateBinding {
  purpose: string
  title: string
  description: string
  templateName: string | null
  readyTemplateName: string
}

/** "Hazır şablonları ekle"nin tek mesajdaki sonucu (`/template-bindings/ready`). */
export interface ApiReadyWhatsAppTemplateResult {
  purpose: string
  title: string
  templateName: string
  readyTemplateName: string
  outcome: 'bound' | 'kept' | 'not_approved' | 'mismatch'
  reason: string | null
}

export interface ApiWhatsAppConnection {
  tenantId: string
  tenantName: string
  planName?: string | null
  phoneNumberId?: string | null
  businessAccountId?: string | null
  displayPhoneNumber?: string | null
  connectionStatus: 'NotConnected' | 'Pending' | 'Connected' | 'Disabled'
  isConnected: boolean
  hasTokenOverride: boolean
  webhookUrl: string
  /** Meta onaylı şablon adları — Meta Business Manager platformun olduğu için platform yönetir. */
  kvkkTemplateName?: string | null
  reminderTemplateName?: string | null
  templateLanguageCode?: string
  waitlistOfferTemplateName?: string | null
  waitlistActivatedTemplateName?: string | null
  ratingTemplateName?: string | null
  /** Chatwoot köprüsü: müşteri yanıtlarını bu kuruma bağlayan Chatwoot gelen kutusu kimliği. */
  chatwootInboxId?: number | null
  /** Paylaşımlı numara: yalnız BeautyAsist mesajlarına verilen yanıtlar kurum kaydına yazılır. */
  recordRepliesOnly?: boolean
}

/** Platform listesindeki satır: kurum + paketi + kendi SMS hesabı bağlantısı. */
export interface ApiPlatformSmsConnection {
  tenantId: string
  tenantName: string
  planName?: string | null
  connection: ApiSmsConnection
}

export interface ApiWhatsAppMessage {
  id?: string
  appointmentId?: string | null
  customerId?: string | null
  direction?: 'Outbound' | 'Inbound'
  phone?: string
  body?: string
  status?: string
  intent?: 'Unknown' | 'Confirm' | 'Cancel' | 'Reschedule'
  providerMessageId?: string | null
  errorMessage?: string | null
  createdAtUtc?: string
  category?: WhatsAppMessageCategory
  billingSource?: WhatsAppBillingSource
  chargedCredits?: number
}

export interface ApiWhatsAppReminderResult {
  sent?: boolean
  simulated?: boolean
  toPhone?: string
  body?: string
  providerMessageId?: string | null
  error?: string | null
}

export type SkinTypeValue = 'Unknown' | 'Type1' | 'Type2' | 'Type3' | 'Type4' | 'Type5' | 'Type6'

export interface ApiConsultationForm {
  id?: string
  customerId?: string
  isPregnant?: boolean
  isBreastfeeding?: boolean
  hasPacemakerOrImplant?: boolean
  hasEpilepsy?: boolean
  hasDiabetes?: boolean
  hasCancerHistory?: boolean
  usesBloodThinners?: boolean
  usedIsotretinoin?: boolean
  hasKeloidTendency?: boolean
  hasActiveSkinIssue?: boolean
  recentSunExposure?: boolean
  skinType?: SkinTypeValue
  allergies?: string | null
  medications?: string | null
  chronicConditions?: string | null
  complaint?: string | null
  notes?: string | null
  consentGiven?: boolean
  consentAtUtc?: string | null
  filledByName?: string | null
  takenAtUtc?: string
  updatedAtUtc?: string | null
  /** "Özel" bölümünde işaretlenen kuruma/şubeye özel seçenek etiketleri. */
  customSelections?: string[]
}

/** "Özel" bölümü için kuruma/şubeye özel işaretlenebilir seçenek tanımı. */
export interface ApiConsultationOption {
  id?: string
  label?: string
  branchId?: string | null
  isActive?: boolean
  displayOrder?: number
}

// ---------- Adisyon (onaylı cari aktarım katmanı) ----------
export type AdisyonStatusKey = 'Open' | 'Approved' | 'Cancelled'
export type AdisyonItemTypeKey = 'Service' | 'Product' | 'PackageUse' | 'Extra' | 'Payment' | 'Discount' | 'PackageSale'

export interface ApiAdisyonItem {
  id?: string
  type?: AdisyonItemTypeKey | string
  refId?: string | null
  description?: string
  quantity?: number
  unitPrice?: number
  lineTotal?: number
  staffMemberId?: string | null
  staffName?: string | null
  coveredByPackage?: boolean
  createdAtUtc?: string
}

export interface ApiAdisyon {
  id?: string
  tenantId?: string
  branchId?: string | null
  customerId?: string
  customerName?: string | null
  customerAccountId?: string | null
  status?: AdisyonStatusKey | string
  openedAtUtc?: string
  approvedAtUtc?: string | null
  notes?: string | null
  chargeTotal?: number
  paymentTotal?: number
  plannedInstallmentCount?: number
  plannedFirstDueDate?: string | null
  items?: ApiAdisyonItem[]
}

export interface AdisyonItem {
  id: string
  type: AdisyonItemTypeKey
  refId: string | null
  description: string
  quantity: number
  unitPrice: number
  lineTotal: number
  staffMemberId: string | null
  staffName: string | null
  coveredByPackage: boolean
  createdAtUtc: string
}

export interface Adisyon {
  id: string
  tenantId?: string
  branchId: string | null
  customerId: string
  customerName: string | null
  customerAccountId: string | null
  status: AdisyonStatusKey
  openedAtUtc: string
  approvedAtUtc: string | null
  notes: string | null
  chargeTotal: number
  paymentTotal: number
  plannedInstallmentCount: number
  plannedFirstDueDate: string | null
  items: AdisyonItem[]
}

// ---------- Günlük adisyon kartı ----------
export interface ApiDailyAdisyonRow {
  adisyonId?: string
  itemId?: string
  occurredAtUtc?: string
  customerId?: string
  customerName?: string | null
  type?: AdisyonItemTypeKey | string | number
  description?: string
  quantity?: number
  amount?: number
  staffMemberId?: string | null
  staffName?: string | null
  adisyonStatus?: AdisyonStatusKey | string | number
  method?: string | null
  coveredByPackage?: boolean
}

export interface ApiDailyAdisyon {
  fromUtc?: string
  toUtc?: string
  rows?: ApiDailyAdisyonRow[]
  serviceCount?: number
  paymentCount?: number
  customerCount?: number
  chargeTotal?: number
  paymentTotal?: number
}

export interface DailyAdisyonRow {
  adisyonId: string
  itemId: string
  occurredAtUtc: string
  customerId: string
  customerName: string | null
  type: AdisyonItemTypeKey
  description: string
  quantity: number
  amount: number
  staffMemberId: string | null
  staffName: string | null
  adisyonStatus: AdisyonStatusKey
  method: string | null
  /** Paketten karşılandı mı — etiket "Hizmet satışı" ↔ "Hizmet" ayrımını buradan yapar. */
  coveredByPackage: boolean
}

export interface DailyAdisyon {
  fromUtc: string
  toUtc: string
  rows: DailyAdisyonRow[]
  serviceCount: number
  paymentCount: number
  customerCount: number
  chargeTotal: number
  paymentTotal: number
}

// ---------- Personel primi (2B) ----------
export interface ApiStaffCommissionTotal {
  staffMemberId?: string
  staffName?: string | null
  earnedTotal?: number
  paidTotal?: number
  unpaidTotal?: number
  count?: number
}

export interface ApiCommissionSummary {
  earnedTotal?: number
  paidTotal?: number
  unpaidTotal?: number
  count?: number
  byStaff?: ApiStaffCommissionTotal[]
}

export interface StaffCommissionTotal {
  staffMemberId: string
  staffName: string
  earnedTotal: number
  paidTotal: number
  unpaidTotal: number
  count: number
}

export interface CommissionSummary {
  earnedTotal: number
  paidTotal: number
  unpaidTotal: number
  count: number
  byStaff: StaffCommissionTotal[]
}

export type ExpenseCategoryKey =
  | 'Salary'
  | 'Tax'
  | 'Rent'
  | 'Utilities'
  | 'Supplies'
  | 'Inventory'
  | 'Marketing'
  | 'Maintenance'
  | 'Professional'
  | 'Equipment'
  | 'Office'
  | 'Other'

export type ExpensePaymentMethodKey = 'Cash' | 'Card' | 'BankTransfer' | 'Check'

export interface ApiCustomExpenseCategory {
  id?: string
  tenantId?: string
  name?: string
  isActive?: boolean
  createdAtUtc?: string
}

export interface CustomExpenseCategory {
  id: string
  tenantId?: string
  name: string
  isActive: boolean
  createdAt: string
}

export interface ApiCustomServiceCategory {
  id?: string
  tenantId?: string
  name?: string
  isActive?: boolean
  createdAtUtc?: string
  parentId?: string | null
  sortOrder?: number
}

export interface CustomServiceCategory {
  id: string
  tenantId?: string
  name: string
  isActive: boolean
  createdAt: string
  parentId: string | null
  sortOrder: number
}

export interface ApiBusinessExpense {
  id?: string
  tenantId?: string
  branchId?: string | null
  category?: ExpenseCategoryKey | string
  amount?: number
  paymentMethod?: ExpensePaymentMethodKey | string
  occurredAtUtc?: string
  staffMemberId?: string | null
  staffName?: string | null
  periodLabel?: string | null
  description?: string | null
  reference?: string | null
  isApproved?: boolean
  approvedAtUtc?: string | null
  createdAtUtc?: string
  /** Sistem üretimi satır (müşteri iadesi) — düzenlenemez/silinemez. */
  isSystemGenerated?: boolean
}

export interface BusinessExpense {
  id: string
  tenantId?: string
  branchId: string | null
  category: ExpenseCategoryKey
  amount: number
  paymentMethod: ExpensePaymentMethodKey
  occurredAt: string
  staffMemberId: string | null
  staffName: string
  periodLabel: string
  description: string
  reference: string
  isApproved: boolean
  approvedAt: string | null
  createdAt: string
  /** Sistem üretimi satır (müşteri iadesi) — düzenlenemez/silinemez. */
  isSystemGenerated: boolean
  /** Dolu ise gider GEÇERSİZ KILINMIŞ: satır iz olarak durur, toplamlara girmez. */
  voidedAt?: string | null
  voidReason?: string | null
}

export interface ApiExpenseCategoryTotal {
  category?: ExpenseCategoryKey | string
  totalAmount?: number
  count?: number
}

export interface ApiExpenseStaffTotal {
  staffMemberId?: string
  staffName?: string
  totalAmount?: number
  count?: number
}

export interface ApiExpenseSummary {
  totalAmount?: number
  count?: number
  byCategory?: ApiExpenseCategoryTotal[]
  byStaff?: ApiExpenseStaffTotal[]
  /** Toplamın İÇİNDEKİ müşteri iadesi — gider listesinde görünmez, fark buradan açıklanır. */
  refundAmount?: number
  refundCount?: number
}

export interface ExpenseSummary {
  totalAmount: number
  count: number
  byCategory: Array<{ category: ExpenseCategoryKey; totalAmount: number; count: number }>
  byStaff: Array<{ staffMemberId: string; staffName: string; totalAmount: number; count: number }>
  /** Toplamın İÇİNDEKİ müşteri iadesi (business_expenses tablosunda yoktur). */
  refundAmount: number
  refundCount: number
}

export type CashFlowEntryTypeKey = 'income' | 'expense'
export type CashFlowMethodKey = 'cash' | 'card' | 'transfer' | 'check' | 'unknown'

export interface ApiCashFlowEntry {
  id?: string
  type?: 'Income' | 'Expense' | string | number
  occurredAtUtc?: string
  amount?: number
  method?: string | null
  category?: string | null
  description?: string | null
  reference?: string | null
  customerName?: string | null
  staffName?: string | null
  accountName?: string | null
  isApproved?: boolean
}

export interface CashFlowEntry {
  id: string
  type: CashFlowEntryTypeKey
  occurredAt: string
  date: string
  time: string
  amount: number
  method: CashFlowMethodKey
  methodRaw: string
  category: string
  description: string
  reference: string
  customerName: string
  staffName: string
  accountName: string
  isApproved: boolean
}

export interface ApiCashFlowMethodTotal {
  method?: string
  incomeAmount?: number
  expenseAmount?: number
  count?: number
}

export interface ApiCashFlowSummary {
  totalIncome?: number
  totalExpense?: number
  netAmount?: number
  incomeCount?: number
  expenseCount?: number
  byMethod?: ApiCashFlowMethodTotal[]
}

export interface CashFlowSummary {
  totalIncome: number
  totalExpense: number
  netAmount: number
  incomeCount: number
  expenseCount: number
  byMethod: Array<{
    method: CashFlowMethodKey
    methodRaw: string
    incomeAmount: number
    expenseAmount: number
    count: number
  }>
}

export type ProductCategoryKey = 'SkinCare' | 'Consumable' | 'Sale' | 'HairCare' | 'Makeup' | 'NailCare' | 'Other'
export type StockMovementTypeKey = 'Inbound' | 'Outbound' | 'Sale' | 'Adjustment' | 'Damage'
export type ProductStatusKey = 'sufficient' | 'critical' | 'out'

export interface ApiProduct {
  id?: string
  tenantId?: string
  branchId?: string | null
  name?: string
  category?: ProductCategoryKey | string
  unit?: string
  location?: string | null
  cost?: number
  salePrice?: number
  currentStock?: number
  minStockLevel?: number
  isActive?: boolean
  isOutOfStock?: boolean
  isCritical?: boolean
  barcode?: string | null
  imageUrl?: string | null
  createdAtUtc?: string
  updatedAtUtc?: string | null
  brand?: string | null
  expiryDate?: string | null
  lotNumber?: string | null
}

export interface Product {
  id: string
  tenantId?: string
  branchId: string | null
  name: string
  category: ProductCategoryKey
  categoryLabel: string
  unit: string
  location: string
  cost: number
  salePrice: number
  currentStock: number
  minStockLevel: number
  isActive: boolean
  isOutOfStock: boolean
  isCritical: boolean
  barcode: string
  imageUrl: string
  brand: string
  expiryDate: string
  lotNumber: string
  updatedAt: string
  status: ProductStatusKey
  margin: number
  marginPct: number
  stockValueCost: number
  stockValueSale: number
}

export interface ApiStockMovement {
  id?: string
  tenantId?: string
  productId?: string
  productName?: string | null
  productBarcode?: string | null
  type?: StockMovementTypeKey | string | number
  quantity?: number
  unitCost?: number | null
  totalCost?: number
  occurredAtUtc?: string
  reference?: string | null
  notes?: string | null
  staffMemberId?: string | null
  staffName?: string | null
}

export interface StockMovement {
  id: string
  productId: string
  productName: string
  productBarcode: string
  type: StockMovementTypeKey
  quantity: number
  unitCost: number
  totalCost: number
  occurredAt: string
  date: string
  time: string
  reference: string
  notes: string
  staffName: string
}

export interface ApiStockSummary {
  totalProducts?: number
  criticalCount?: number
  outOfStockCount?: number
  stockValueAtCost?: number
  stockValueAtSale?: number
  byCategory?: Array<{
    category?: ProductCategoryKey | string
    productCount?: number
    stockValueAtCost?: number
  }>
}

export interface StockSummary {
  totalProducts: number
  criticalCount: number
  outOfStockCount: number
  stockValueAtCost: number
  stockValueAtSale: number
  byCategory: Array<{
    category: ProductCategoryKey
    categoryLabel: string
    productCount: number
    stockValueAtCost: number
  }>
}

/** Processing = bir yönetici onayı başlattı, asıl işlem yürüyor (atomik sahiplenme). */
export type PendingOperationStatusKey = 'Pending' | 'Approved' | 'Rejected' | 'Cancelled' | 'Processing'
export type PendingOperationTypeKey =
  | 'CreateCustomer' | 'UpdateCustomer' | 'DeleteCustomer'
  | 'CreateAppointment' | 'UpdateAppointment' | 'ChangeAppointmentStatus' | 'DeleteAppointment'
  | 'CreateExpense' | 'DeleteExpense'
  | 'CreateAccount' | 'RegisterAccountPayment' | 'RescheduleAccount'
  | 'CreateStockMovement' | 'CreateProduct'
  | 'HttpReplay'
  | 'Other'

export interface ApiPendingOperation {
  id?: string
  tenantId?: string
  branchId?: string | null
  requestedByUserId?: string
  requestedByName?: string
  operationType?: PendingOperationTypeKey | string | number
  title?: string
  summary?: string | null
  payloadJson?: string
  status?: PendingOperationStatusKey | string | number
  requestedAtUtc?: string
  decidedAtUtc?: string | null
  decidedByUserId?: string | null
  rejectionReason?: string | null
  resultEntityId?: string | null
  isStuck?: boolean
}

export interface PendingOperation {
  id: string
  tenantId?: string
  branchId: string | null
  requestedByUserId: string
  requestedByName: string
  operationType: PendingOperationTypeKey
  operationTypeLabel: string
  title: string
  summary: string
  payload: Record<string, unknown> | null
  status: PendingOperationStatusKey
  requestedAt: string
  requestedAtFormatted: string
  decidedAt: string | null
  rejectionReason: string
  resultEntityId: string | null
  /**
   * TAKILDI: işlem sahiplenilmiş ama sonucu doğrulanamadan zaman aşımına uğramış. Kayıt kendi
   * başına Processing'den ÇIKAMAZ; yönetici hedefi kontrol edip "Elle çöz" ile kapatmalıdır.
   */
  isStuck: boolean
}

// ---------------------------------------------------------------------------
// Notifications (SMS / WhatsApp / Email)
// ---------------------------------------------------------------------------

export type NotificationChannelKey = 'Sms' | 'WhatsApp' | 'Email'
export type NotificationTriggerKey =
  | 'Manual'
  | 'AppointmentReminder'
  | 'BirthdayGreeting'
  | 'PaymentDue'
  | 'Campaign'
  | 'WinBack'
  | 'SessionRenewal'
export type NotificationTemplateStatusKey = 'Draft' | 'Active' | 'PendingApproval'
export type NotificationLogStatusKey = 'Queued' | 'Sent' | 'Failed'

export interface ApiNotificationTemplate {
  id?: string
  tenantId?: string
  branchId?: string | null
  name?: string
  channel?: NotificationChannelKey | string | number
  trigger?: NotificationTriggerKey | string | number
  body?: string
  status?: NotificationTemplateStatusKey | string | number
  totalSentCount?: number
  lastSentAtUtc?: string | null
  createdAtUtc?: string
}

export interface NotificationTemplate {
  id: string
  branchId: string | null
  name: string
  channel: NotificationChannelKey
  channelLabel: string
  trigger: NotificationTriggerKey
  triggerLabel: string
  body: string
  status: NotificationTemplateStatusKey
  statusLabel: string
  totalSentCount: number
  lastSentAt: string | null
  lastSentAtFormatted: string
  createdAt: string
}

export interface ApiNotificationLog {
  id?: string
  tenantId?: string
  branchId?: string | null
  templateId?: string | null
  templateName?: string | null
  customerId?: string | null
  customerName?: string | null
  channel?: NotificationChannelKey | string | number
  recipient?: string
  body?: string
  status?: NotificationLogStatusKey | string | number
  errorMessage?: string | null
  sentAtUtc?: string | null
  createdAtUtc?: string
  /** Şablonsuz sistem mesajının amacı ("rating-link", "gift-card"…); şablonlu gönderimde null. */
  purpose?: string | null
  billingSource?: WhatsAppBillingSource
  chargedCredits?: number
  smsParts?: number
}

export interface NotificationLog {
  id: string
  templateId: string | null
  templateName: string
  customerId: string | null
  customerName: string
  channel: NotificationChannelKey
  channelLabel: string
  recipient: string
  body: string
  status: NotificationLogStatusKey
  statusLabel: string
  errorMessage: string
  sentAt: string | null
  sentAtFormatted: string
  createdAt: string
  createdAtFormatted: string
  purpose: string | null
  purposeLabel: string
  /** Ücretin kaynağı: kota / kredi / simülasyon. */
  billingSource: WhatsAppBillingSource
  /** Krediden düşen (iade edildiyse 0). */
  chargedCredits: number
  /** SMS parça sayısı (SMS dışında 0). */
  smsParts: number
}

export interface ApiNotificationSummary {
  totalTemplates?: number
  activeTemplates?: number
  todaySent?: number
  todayFailed?: number
  todayQueued?: number
}

export interface NotificationSummary {
  totalTemplates: number
  activeTemplates: number
  todaySent: number
  todayFailed: number
  todayQueued: number
}

export interface SendNotificationResult {
  sent: number
  failed: number
  skipped: number
  logs: NotificationLog[]
}

// ---------------------------------------------------------------------------
// Audit Log
// ---------------------------------------------------------------------------

export interface ApiAuditLog {
  id?: string
  tenantId?: string | null
  branchId?: string | null
  actorUserId?: string | null
  actorName?: string | null
  actorRole?: string | null
  action?: string
  entityName?: string
  entityId?: string | null
  summary?: string | null
  dataJson?: string | null
  ipAddress?: string | null
  createdAtUtc?: string
  deviceId?: string | null
  deviceInfoJson?: string | null
}

export interface AuditLog {
  id: string
  branchId: string | null
  actorUserId: string | null
  actorName: string
  actorRole: string
  action: string
  actionLabel: string
  entityName: string
  entityLabel: string
  entityId: string | null
  summary: string
  data: Record<string, unknown> | null
  ipAddress: string
  deviceId: string | null
  deviceInfo: Record<string, unknown> | null
  createdAt: string
  createdAtFormatted: string
}

export type AppointmentStatusKey = 'tamamlandi' | 'devam' | 'bekliyor' | 'iptal' | 'taslak' | 'islemde'

/** Kurum yöneticisi aksiyon kutusu — saati gelmiş randevular + onay bekleyen taslaklar. */
export interface AppointmentInbox {
  awaitingOutcome: ApiAppointment[]
  awaitingApproval: ApiAppointment[]
}

export interface ApiAppointment {
  id?: string
  tenantId?: string
  branchId?: string
  customerId?: string
  staffMemberId?: string
  serviceDefinitionId?: string
  startUtc?: string
  endUtc?: string
  status?: string
  price?: number
  notes?: string
  cancellationReason?: string
  customerName?: string | null
  staffName?: string | null
  serviceName?: string | null
  customerConfirmation?: WhatsAppConfirmation
  lastReminderAtUtc?: string | null
  isOnline?: boolean
  customerPhone?: string | null
  customerIsVip?: boolean
  number?: number | null
  /** Randevunun düştüğü seans kaydı — paketten mi karşılandığının KESİN cevabı (eski kayıtta null). */
  sourceCustomerPackageSessionId?: string | null
  /** Müşterinin WhatsApp erteleme yanıtında önerdiği zaman ("cuma 15:00 olur mu"). */
  rescheduleProposalUtc?: string | null
}

export interface AppointmentLookups {
  customers?: Record<string, ApiCustomer>
  staff?: Record<string, ApiStaff>
  services?: Record<string, ApiService>
}

export interface Appointment {
  id: string
  tenantId?: string
  branchId?: string
  customerId?: string
  staffMemberId?: string
  serviceDefinitionId?: string
  date: string
  time: string
  musteri: string
  islem: string
  personel: string
  status: AppointmentStatusKey
  sure: number
  price: number
  notes: string
  rawStatus?: string
  customerConfirmation?: WhatsAppConfirmation
  lastReminderAtUtc?: string | null
  rescheduleProposalUtc?: string | null
  isOnline?: boolean
  customerPhone?: string
  isVip?: boolean
  number?: number | null
  /** Randevunun düştüğü seans kaydı — paketten mi karşılandığının KESİN cevabı (eski kayıtta null). */
  sourceSessionId?: string | null
}

// ---------------------------------------------------------------------------
// Onam formu (rıza/onay formu) — şablon, müşteri kaydı, tablet imza akışı
// ---------------------------------------------------------------------------

/** Backend ConsentFormStatus enum'u JSON'da string olarak gelir. */
export type ConsentFormStatusKey = 'Draft' | 'AwaitingSignature' | 'Signed' | 'Cancelled'

/**
 * Onam formunda müşteriye sorulan EVET/HAYIR sorusu.
 * Onay maddesinden farkı: madde "işaretlenmiş olmalı", soruda "Hayır" da geçerli bir yanıttır.
 */
export interface ConsentQuestion {
  id: string
  text: string
  /** true ise imza öncesi cevaplanması zorunlu. */
  required?: boolean
  /** true ise yanıtın yanında serbest açıklama alanı çıkar. */
  note?: boolean
}

/** Müşterinin bir soruya verdiği yanıt (soru metni de saklanır — şablon değişse de belge okunur). */
export interface ConsentAnswer {
  id: string
  text: string
  answer: boolean
  note?: string | null
}

export interface ApiConsentTemplate {
  id?: string
  title?: string
  body?: string
  checkItems?: string[]
  questions?: ConsentQuestion[]
  requiresSignature?: boolean
  isActive?: boolean
  sortOrder?: number
  serviceIds?: string[]
  serviceNames?: string[]
  packageIds?: string[]
  packageNames?: string[]
}

export interface ApiConsentForm {
  id?: string
  customerId?: string
  customerName?: string | null
  appointmentId?: string | null
  templateId?: string | null
  title?: string
  body?: string
  checkItems?: string[]
  checkedItems?: string[]
  questions?: ConsentQuestion[]
  answers?: ConsentAnswer[]
  requiresSignature?: boolean
  status?: ConsentFormStatusKey | number
  /** Aktif imza oturumu anahtarı — tablet imzalarken kullanır. */
  sessionToken?: string | null
  serviceDefinitionId?: string | null
  serviceName?: string | null
  staffName?: string | null
  staffNotes?: string | null
  signatureImage?: string | null
  signedAtUtc?: string | null
  signerName?: string | null
  stationName?: string | null
  sessionExpiresAtUtc?: string | null
  createdAtUtc?: string
}

export interface ApiConsentRequirement {
  templateId?: string
  title?: string
  requiresSignature?: boolean
  formId?: string | null
  status?: ConsentFormStatusKey | number | null
  signedAtUtc?: string | null
  serviceDefinitionId?: string | null
  serviceName?: string | null
  servicePackageId?: string | null
  packageName?: string | null
}

export interface ApiConsentStatus {
  complete?: boolean
  requiredCount?: number
  signedCount?: number
  requirements?: ApiConsentRequirement[]
  missing?: ApiConsentRequirement[]
}

// ---------------------------------------------------------------------------
// UI yardımcı tipleri
// ---------------------------------------------------------------------------

export interface NotificationItem {
  title: string
  description?: string
  meta?: string
  href?: string
}
