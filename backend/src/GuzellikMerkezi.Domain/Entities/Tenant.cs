using GuzellikMerkezi.Domain.Enums;
using GuzellikMerkezi.Domain.Exceptions;

namespace GuzellikMerkezi.Domain.Entities;

public sealed class Tenant : Entity
{
    private Tenant() { }

    /// <summary>Yeni tenant'lar için varsayılan deneme süresi.</summary>
    public const int DefaultTrialDays = 14;

    /// <summary>
    /// Dış bir kayıttan TÜRETİLEN sabit kimlik (Maydanoz başvurusu): aynı başvuru ikinci kurum açamaz.
    /// Yalnız kurum kaydedilmeden ve şube/kullanıcı eklenmeden önce çağrılır.
    /// </summary>
    public void UseIdentity(Guid id)
    {
        if (id == Guid.Empty) throw new DomainException("Kurum kimliği boş olamaz.");
        if (Branches.Count > 0 || Users.Count > 0) throw new DomainException("Kurum kimliği şube ve kullanıcılardan önce verilir.");
        Id = id;
    }

    public Tenant(string name, string slug, string plan, TenantStatus status = TenantStatus.Trial)
    {
        Rename(name);
        Slug = NormalizeSlug(slug);
        // TEK PAKET (13 Kas 2026): varsayılan paket adı tek paketin adıdır.
        Plan = string.IsNullOrWhiteSpace(plan) ? "BeautyAsist" : plan.Trim();
        Status = status;
        // Trial sayaç artık kurum oluşturulduğu anda değil, kurum yöneticisinin ilk girişinde başlar.
        TrialEndsAtUtc = null;
    }

    public string Name { get; private set; } = string.Empty;
    public string Slug { get; private set; } = string.Empty;
    public string Plan { get; private set; } = "BeautyAsist";
    public TenantStatus Status { get; private set; } = TenantStatus.Trial;
    public string? Domain { get; private set; }
    public string? OwnerName { get; private set; }
    public string? Phone { get; private set; }
    public string? TaxNumber { get; private set; }
    /// <summary>Yasal işletme adı (ticari unvan).</summary>
    public string? LegalName { get; private set; }
    /// <summary>Vergi dairesi.</summary>
    public string? TaxOffice { get; private set; }
    /// <summary>Kurumsal iletişim e-postası.</summary>
    public string? Email { get; private set; }
    public string Currency { get; private set; } = "TRY";
    public int MaxInstallments { get; private set; } = 12;
    public int OverdueGraceDays { get; private set; } = 3;
    /// <summary>Pasif müşteri eşiği (gün): bu kadar gündür randevu/paket işlemi olmayan müşteri "pasif" listesine düşer.</summary>
    public int PassiveCustomerThresholdDays { get; private set; } = 60;

    public void SetPassiveCustomerThreshold(int days)
    {
        PassiveCustomerThresholdDays = days < 1 ? 60 : days;
        Touch();
    }

    /// <summary>
    /// Çalışma saatleri (mesai penceresi) kısıtı kurum genelinde uygulanır mı?
    /// Kapalıysa personel şablonları saklanır ama randevu alırken denetlenmez.
    /// </summary>
    public bool EnforceWorkingHours { get; private set; } = true;

    public void SetEnforceWorkingHours(bool enabled)
    {
        EnforceWorkingHours = enabled;
        Touch();
    }

    /// <summary>
    /// Cihaz güvenliği (kısıtlama) kurum tarafından açık mı? Paket security.devicecontrol
    /// içeriyorsa yönetici bu anahtarla akışı devreye alır: personel yalnızca tanımlı
    /// cihazlarından giriş yapabilir, loglara cihaz kimliği/ağ bilgisi düşer.
    /// </summary>
    public bool DeviceControlEnabled { get; private set; }

    public void SetDeviceControl(bool enabled)
    {
        DeviceControlEnabled = enabled;
        Touch();
    }

    /// <summary>
    /// Personel mobil uygulamada ekran görüntüsü alabilir mi? Kapalıyken (varsayılan)
    /// personel cihazlarında FLAG_SECURE uygulanır; kurum yöneticisi izin verirse açılır.
    /// </summary>
    public bool AllowStaffScreenshots { get; private set; }

    public void SetAllowStaffScreenshots(bool allowed)
    {
        AllowStaffScreenshots = allowed;
        Touch();
    }

    /// <summary>
    /// Kullanım kılavuzu sıfırlama zamanı. Platform admin sıfırlayınca güncellenir;
    /// panel bu tarihten önce "görüldü" işaretlenmiş kılavuzları yeniden gösterir.
    /// </summary>
    public DateTime? GuideResetAtUtc { get; private set; }

    public void ResetGuide()
    {
        GuideResetAtUtc = DateTime.UtcNow;
        Touch();
    }

    /// <summary>Aktif abonelik paketinin Id'si. Null ise plan henüz atanmamış demektir.</summary>
    public Guid? SubscriptionPlanId { get; private set; }
    public SubscriptionPlan? SubscriptionPlan { get; private set; }

    /// <summary>Trial dönemi bitiş tarihi. Null ise süresiz; süre dolduğunda otomatik Suspended olur.</summary>
    public DateTime? TrialEndsAtUtc { get; private set; }

    /// <summary>Aktif ücretli aboneliğin dönemi (Aylık/Yıllık). Null ise henüz ücretli abonelik başlamamış (deneme veya süresiz).</summary>
    public BillingPeriod? SubscriptionPeriod { get; private set; }

    /// <summary>Ücretli abonelik bitiş tarihi. Null ise süresiz; süre dolduğunda trial gibi otomatik Suspended olur.</summary>
    public DateTime? SubscriptionEndsAtUtc { get; private set; }

    /// <summary>
    /// İnsan-okur kurum kodu — <c>BA-01</c>, <c>BA-02</c>, … Destek ve platform ekibi kurumu bu kodla bulur.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ŞİFRELENMEZ. <see cref="Name"/> ve <see cref="Phone"/> at-rest AES-GCM (rastgele nonce) ile
    /// şifreli olduğundan o kolonlarda SQL eşitliği/araması çalışmaz. Kod düz metin + UNIQUE
    /// indekslidir; hem aranabilir hem de mükerrer kayda karşı gerçek bir kapıdır.
    /// </para>
    /// <para>
    /// Eski kurumlarda NULL olabilir (migration geriye dönük kod üretmez; backfill doldurur).
    /// </para>
    /// </remarks>
    public string? Code { get; private set; }

    /// <summary>
    /// Kurum telefonunun blind index'i (HMAC) — <b>yalnızca mükerrer kayıt kontrolü için</b>.
    /// </summary>
    /// <remarks>
    /// Telefon şifreli saklandığı için "bu numarayla kurum var mı?" sorusu SQL'de sorulamaz; her
    /// kaydı çözmek 10 bin kurumda kabul edilemez. Bu kolon ham numarayı İÇERMEZ (anahtar olmadan
    /// geri döndürülemez) ama eşitlik karşılaştırmasına ve UNIQUE olmayan indekse izin verir.
    /// Doldurulması <see cref="SetPhoneIndex"/> ile altyapı katmanına aittir (anahtar orada).
    /// </remarks>
    public string? PhoneIndex { get; private set; }

    /// <summary>
    /// Kurum kendi kendine mi kayıt oldu (self-servis 14 gün deneme)? Platform panelinden açılan
    /// kurumlarda false. Denetim ve destek için ayrımı korumak gerekiyor.
    /// </summary>
    public bool IsSelfSignup { get; private set; }

    public ICollection<Branch> Branches { get; private set; } = new List<Branch>();
    public ICollection<TenantUser> Users { get; private set; } = new List<TenantUser>();

    /// <summary>
    /// Kurum kodunu atar. Kod DEĞİŞMEZ: bir kez atandıktan sonra üzerine yazılamaz — destek
    /// kayıtlarında, PDF'lerde ve yazışmalarda geçtiği için sabit kalmak zorundadır.
    /// </summary>
    public void AssignCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new DomainException("Kurum kodu boş olamaz.");
        if (!string.IsNullOrWhiteSpace(Code) && Code != code.Trim())
            throw new DomainException($"Kurum kodu değiştirilemez (mevcut: {Code}).");
        Code = code.Trim().ToUpperInvariant();
        Touch();
    }

    /// <summary>
    /// Kod BİÇİMİ değişiminde (BA-01 → BA-ŞEHİR-SIRA, kullanıcı kararı 23 Kas 2026) tek seferlik yeniden numaralama.
    /// Yalnız açılıştaki backfill çağırır; olağan akışta kod <see cref="AssignCode"/> ile bir kez verilir.
    /// </summary>
    public void RenumberCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new DomainException("Kurum kodu boş olamaz.");
        Code = code.Trim().ToUpperInvariant();
        Touch();
    }

    /// <summary>Telefon blind index'ini yazar (altyapı katmanı üretir). Boş → temizler.</summary>
    public void SetPhoneIndex(string? index)
    {
        PhoneIndex = string.IsNullOrWhiteSpace(index) ? null : index.Trim();
        Touch();
    }

    /// <summary>Self-servis kayıt işareti — yalnızca kayıt akışı çağırır.</summary>
    public void MarkSelfSignup()
    {
        IsSelfSignup = true;
        Touch();
    }

    public void Rename(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("Kurum adı boş olamaz.");
        Name = name.Trim();
        Touch();
    }

    public void ChangePlan(string plan)
    {
        if (string.IsNullOrWhiteSpace(plan)) throw new DomainException("Plan boş olamaz.");
        Plan = plan.Trim();
        Touch();
    }

    /// <summary>Plan kataloğundan yeni paketi atar. Plan string alanı senkron kalsın diye birlikte güncellenir.</summary>
    public void AssignSubscriptionPlan(SubscriptionPlan plan)
    {
        if (plan is null) throw new DomainException("Paket boş olamaz.");
        SubscriptionPlanId = plan.Id;
        SubscriptionPlan = plan;
        Plan = plan.Name;
        Touch();
    }

    public void ClearSubscriptionPlan()
    {
        SubscriptionPlanId = null;
        SubscriptionPlan = null;
        Touch();
    }

    public void SetProfile(string? domain, string? ownerName)
    {
        Domain = string.IsNullOrWhiteSpace(domain) ? null : domain.Trim().ToLowerInvariant();
        OwnerName = string.IsNullOrWhiteSpace(ownerName) ? null : ownerName.Trim();
        Touch();
    }

    public void SetContact(string? phone, string? taxNumber)
    {
        Phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
        TaxNumber = string.IsNullOrWhiteSpace(taxNumber) ? null : taxNumber.Trim();
        Touch();
    }

    public void SetProfileExtras(string? legalName, string? taxOffice, string? email)
    {
        LegalName = string.IsNullOrWhiteSpace(legalName) ? null : legalName.Trim();
        TaxOffice = string.IsNullOrWhiteSpace(taxOffice) ? null : taxOffice.Trim();
        Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();
        Touch();
    }

    public void SetFinanceSettings(string? currency, int maxInstallments, int overdueGraceDays)
    {
        var cur = string.IsNullOrWhiteSpace(currency) ? "TRY" : currency.Trim().ToUpperInvariant();
        if (cur.Length < 3 || cur.Length > 6) throw new DomainException("Para birimi 3-6 karakter olmalıdır.");
        if (maxInstallments < 1 || maxInstallments > 36) throw new DomainException("Taksit sınırı 1-36 arasında olmalı.");
        if (overdueGraceDays < 0 || overdueGraceDays > 60) throw new DomainException("Gecikme tolerans günü 0-60 arasında olmalı.");
        Currency = cur;
        MaxInstallments = maxInstallments;
        OverdueGraceDays = overdueGraceDays;
        Touch();
    }

    public Branch AddBranch(string name, string city, bool isDefault = false)
    {
        if (isDefault || Branches.Count == 0)
        {
            foreach (var existingBranch in Branches)
            {
                existingBranch.MarkDefault(false);
            }
        }

        var newBranch = new Branch(Id, name, city, isDefault || Branches.Count == 0);
        Branches.Add(newBranch);
        Touch();
        return newBranch;
    }

    public TenantUser GrantAccess(string email, UserRole role, Guid? branchId = null, string? fullName = null)
    {
        // ŞUBE YÖNETİCİSİ ŞUBESİZ OLAMAZ. Şubesiz kayıt sistemde "kurum geneli" anlamına gelir;
        // bu rolde kurum geneli yetki kurum yöneticisinin ayrıcalığıdır. Şubesiz bir şube yöneticisi
        // hem fail-closed davrandığı için hiçbir şeyi göremez hem de yanlış yorumlandığında TÜM
        // şubelerin verisine açılırdı (bkz. PendingOperationService.IsApprovalAudience).
        if (role == UserRole.BranchManager && branchId is null)
        {
            throw new BusinessRuleException("Şube yöneticisi bir şubeye bağlı olmalıdır; şube seçin.");
        }

        var normalizedEmail = TenantUser.NormalizeEmail(email);
        if (Users.Any(user => user.Email == normalizedEmail && user.Role == role && user.BranchId == branchId && user.IsActive))
        {
            throw new BusinessRuleException("Bu e-posta için aynı erişim zaten tanımlı.");
        }

        var user = new TenantUser(Id, normalizedEmail, role, branchId, fullName);
        Users.Add(user);
        Touch();
        return user;
    }

    public void Activate()
    {
        Status = TenantStatus.Active;
        TrialEndsAtUtc = null; // Aktif aboneliğe geçişle trial süresi alakasız hale gelir.
        // Not: Geçerli (ileri tarihli) abonelik bitişi KORUNUR; böylece profil düzenlemesinde
        // "Durum: Aktif" kaydetmek aboneliği sıfırlamaz. Süresi geçmiş bitiş ise kurum
        // middleware/arka plan tarafından yeniden askıya alınır — yeniden etkinleştirme için yeni dönem gerekir.
        Touch();
    }

    /// <summary>
    /// Ücretli aboneliği başlatır/yeniler. Paketi atar, dönemi (Aylık/Yıllık) belirler ve
    /// bitiş tarihini hesaplar. Kurum anında Aktif olur; deneme süresi alakasız hale gelir.
    /// Süre dolduğunda trial gibi otomatik Suspended olur (TrialAccessMiddleware + arka plan tarayıcı).
    /// </summary>
    public void StartSubscription(SubscriptionPlan plan, BillingPeriod period, DateTime nowUtc)
    {
        if (plan is null) throw new DomainException("Paket boş olamaz.");
        var start = nowUtc.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)
            : nowUtc.ToUniversalTime();

        SubscriptionPlanId = plan.Id;
        SubscriptionPlan = plan;
        Plan = plan.Name;
        SubscriptionPeriod = period;
        SubscriptionEndsAtUtc = period == BillingPeriod.Yearly ? start.AddYears(1) : start.AddMonths(1);
        Status = TenantStatus.Active;
        TrialEndsAtUtc = null;
        Touch(start);
    }

    /// <summary>Aktif aboneliğin süresinin dolup dolmadığını kontrol eder.</summary>
    public bool IsSubscriptionExpired(DateTime nowUtc)
        => Status == TenantStatus.Active && SubscriptionEndsAtUtc.HasValue && SubscriptionEndsAtUtc.Value <= nowUtc;

    /// <summary>
    /// Platform admin kurumu denemeye aldığında çağrılır. Sayaç kurum yöneticisi ilk giriş yapana kadar başlamaz.
    /// </summary>
    public void ResetTrialForNextOwnerLogin()
    {
        Status = TenantStatus.Trial;
        TrialEndsAtUtc = null;
        // Denemeye dönüşle ücretli abonelik kalkar — artık dönem/bitiş bilgisi taşınmaz.
        SubscriptionPeriod = null;
        SubscriptionEndsAtUtc = null;
        Touch();
    }

    /// <summary>Kurum yöneticisinin ilk girişinde 14 günlük canlı deneme sayacını başlatır.</summary>
    public void StartTrial(DateTime utcNow, int trialDays = DefaultTrialDays)
    {
        if (trialDays <= 0) throw new DomainException("Deneme gün sayısı pozitif olmalı.");
        var start = utcNow.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)
            : utcNow.ToUniversalTime();

        Status = TenantStatus.Trial;
        TrialEndsAtUtc = start.AddDays(trialDays);
        Touch(start);
    }

    public void Suspend()
    {
        Status = TenantStatus.Suspended;
        Touch();
    }

    public void Cancel()
    {
        Status = TenantStatus.Cancelled;
        Touch();
    }

    // ------------------------------------------------------------------ hesap silme talebi

    /// <summary>Kurum sahibinin silme talebini verdiği an. <c>null</c> ise talep yok.</summary>
    public DateTime? DeletionRequestedAtUtc { get; private set; }

    /// <summary>
    /// Verinin GERÇEKTEN silineceği an (talep + bekleme süresi).
    /// </summary>
    /// <remarks>
    /// <b>NEDEN ANINDA SİLİNMİYOR?</b> Silme geri alınamaz ve 50'den fazla tabloyu kapsar
    /// (bkz. TenantPurge). Yanlışlıkla ya da öfkeyle basılan bir düğme, kurumun tüm müşteri,
    /// randevu ve tahsilat geçmişini bir daha getirilemeyecek şekilde yok ederdi. Bekleme
    /// süresi kullanıcıya geri dönme fırsatı verir; süre AÇIKÇA ekranda yazar ve süre dolunca
    /// silme insan müdahalesi olmadan gerçekleşir.
    /// </remarks>
    public DateTime? DeletionScheduledAtUtc { get; private set; }

    /// <summary>Talebi veren kurum kullanıcısı (denetim izi).</summary>
    public Guid? DeletionRequestedBy { get; private set; }

    /// <summary>
    /// Kullanıcının yazdığı gerekçe (isteğe bağlı).
    /// </summary>
    /// <remarks>
    /// Uzunluk <see cref="MaxDeletionReasonLength"/> ile SINIRLANIR ve fazlası kırpılır. Sınırsız
    /// bırakılsaydı, MySQL'in strict modunda uzun bir metin "Data too long" hatası verir ve
    /// silme talebi — kullanıcının açıkça istediği işlem — bir metin alanı yüzünden başarısız
    /// olurdu. Gerekçe yardımcı bilgidir; işlemi engellemesi kabul edilemez.
    /// </remarks>
    public string? DeletionReason { get; private set; }

    /// <summary>Silme gerekçesinin en fazla uzunluğu (kolon genişliğiyle aynı).</summary>
    public const int MaxDeletionReasonLength = 500;

    /// <summary>Silme talebi var mı? (Bekleme süresi sürüyor ya da dolmuş.)</summary>
    public bool IsDeletionPending => DeletionRequestedAtUtc.HasValue;

    /// <summary>
    /// Silme talebini kaydeder. Kurum ANINDA SİLİNMEZ; <paramref name="graceDays"/> sonra silinir.
    /// </summary>
    /// <remarks>
    /// Durum DEĞİŞTİRİLMEZ (askıya alınmaz): kullanıcı bekleme süresi boyunca panelini
    /// kullanmaya, verisini dışa aktarmaya ve kararından dönmeye devam edebilmeli. Erişimi
    /// hemen kesmek, "fikrimi değiştirdim" diyen kullanıcıyı vazgeçemez hâle getirirdi.
    /// </remarks>
    public void RequestDeletion(DateTime nowUtc, int graceDays, Guid? requestedBy, string? reason)
    {
        if (graceDays < 0) throw new DomainException("Bekleme süresi negatif olamaz.");
        var now = nowUtc.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)
            : nowUtc.ToUniversalTime();

        // TEKRAR TALEP TARİHİ İLERİ ALMAZ. Aksi hâlde düğmeye her basış silme gününü öteler
        // ve talep hiç olgunlaşmazdı.
        if (DeletionRequestedAtUtc.HasValue) return;

        DeletionRequestedAtUtc = now;
        DeletionScheduledAtUtc = now.AddDays(graceDays);
        DeletionRequestedBy = requestedBy;
        DeletionReason = Truncate(reason, MaxDeletionReasonLength);
        Touch(now, requestedBy);
    }

    /// <summary>Silme talebini geri alır (bekleme süresi dolmadan).</summary>
    public void CancelDeletion(Guid? actorId = null)
    {
        DeletionRequestedAtUtc = null;
        DeletionScheduledAtUtc = null;
        DeletionRequestedBy = null;
        DeletionReason = null;
        Touch(null, actorId);
    }

    /// <summary>Bekleme süresi doldu mu? (Arka plan tarayıcısı buna bakar.)</summary>
    public bool IsDeletionDue(DateTime nowUtc)
        => DeletionScheduledAtUtc.HasValue && DeletionScheduledAtUtc.Value <= nowUtc;

    /// <summary>Boşsa null, uzunsa kırpar.</summary>
    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    /// <summary>Deneme tek seferde en çok bu kadar gün uzatılır.</summary>
    public const int MaxTrialExtensionDays = 90;

    /// <summary>Uzatılan deneme bugünden en çok bu kadar gün ileride bitebilir.</summary>
    public const int MaxTrialAheadDays = 365;

    /// <summary>
    /// Denemesi uzatılamayacak kurumun sebebi; uzatılabiliyorsa <c>null</c>. Uzatılabilen iki durum: süren (ya da bitmiş
    /// ama henüz askıya alınmamış) deneme ve deneme bitişi geçmişken askıda olan kurum. Denemesi sürerken askıya alınmış
    /// kurum ELLE kapatılmıştır, reddedilir. Askının sebebi saklanmaz: denemesi bittikten SONRA elle askıya alınan kurum
    /// kendiliğinden askıya düşenden ayırt edilemez; Maydanoz ekranı uzatmanın askıyı kaldıracağını bu yüzden açıkça yazar.
    /// </summary>
    public string? TrialExtensionProblem(DateTime nowUtc)
    {
        if (Status == TenantStatus.Cancelled) return "Kurum kapatılmış; deneme süresi uzatılamaz.";
        if (Status == TenantStatus.Active || SubscriptionEndsAtUtc > nowUtc)
            return "Kurum aktif; denemede olmadığı için uzatılacak süre yok.";
        if (TrialEndsAtUtc is not { } ends)
        {
            return Status == TenantStatus.Trial
                ? "Deneme henüz başlamadı: salonun sahibi ilk kez giriş yapınca 14 gün başlar."
                : "Kurum denemesi bittiği için askıda değil; deneme süresi uzatılamaz.";
        }

        return Status == TenantStatus.Suspended && ends > nowUtc
            ? "Kurum denemesi sürerken elle askıya alınmış; önce askıyı kaldırın."
            : null;
    }

    /// <summary>
    /// Denemeyi uzatır. Süren denemede gün bitişe, BİTMİŞ denemede bugüne eklenir (eski bitişe eklenseydi 30 gün önce biten
    /// deneme 14 gün uzatılınca yine bitmiş kalırdı). Denemesi bittiği için askıda olan kurum denemeye döner.
    /// </summary>
    public void ExtendTrial(int days, DateTime nowUtc)
    {
        if (days is < 1 or > MaxTrialExtensionDays)
            throw new DomainException($"Deneme tek seferde 1–{MaxTrialExtensionDays} gün uzatılabilir.");
        if (TrialExtensionProblem(nowUtc) is { } problem) throw new DomainException(problem);

        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        var from = TrialEndsAtUtc is { } ends && ends > now ? DateTime.SpecifyKind(ends, DateTimeKind.Utc) : now;
        var until = from.AddDays(days);
        if (until > now.AddDays(MaxTrialAheadDays))
            throw new DomainException($"Deneme bugünden en çok {MaxTrialAheadDays} gün ileriye uzatılabilir.");

        TrialEndsAtUtc = until;
        Status = TenantStatus.Trial;
        Touch(now);
    }

    /// <summary>Trial sürenin dolduğunu kontrol eder.</summary>
    public bool IsTrialExpired(DateTime nowUtc)
        => Status == TenantStatus.Trial && TrialEndsAtUtc.HasValue && TrialEndsAtUtc.Value <= nowUtc;

    private static string NormalizeSlug(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new DomainException("Slug boş olamaz.");
        return value.Trim().ToLowerInvariant().Replace(' ', '-');
    }
}
