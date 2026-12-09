# V419 — جداسازی Recovery در Website Portal

- تاریخ: 2026-12-09
- مخزن: comboci/GWD — main
- Baseline V418: `7dff83854d051f837ccac301ed81cc6e13523d47`
- Source commit: `7887c99e35e6ddaf6c901c8e165b09924cc28664`
- Source tree: `6022e74a31daeddec749601e79e3ec8b4b4c072e`
- وضعیت: IMPLEMENTED_PENDING_WINDOWS_VALIDATION

## علت مشاهده‌شده و مرز شواهد

تصویر V418 سه Marker حل‌نشده مربوط به attempt `b5ffd9c90c164de7992db49a69a8b751` را نشان می‌دهد که Journal مورد انتظار پیدا نشده است. منطق عمومی AcquireTargetLocks هر Marker حل‌نشده را مانع تغییر IIS می‌کرد؛ مسیر Portal قبلاً پس از آماده‌سازی پوشه و فایل‌ها به آن می‌رسید. Journal در منطق استقرار با فایل موقت، flush و move نوشته می‌شود؛ DiagnosticResetService از شواهد Recovery حفاظت می‌کند. مسیر داده برنامه می‌تواند با GWDM_APPDATA_ROOT تغییر کند، درحالی‌که TargetLocks مشترک است. این یک احتمال اختلاف محل Journal است، نه اثبات علت مفقود شدن آن در میز کار مالک. فایل‌های واقعی Windows بررسی نشده‌اند؛ مالک دقیق Markerهای تصویر و علت فقدان Journal نامعلوم است.

## اصلاحات

- **PORTAL-REC-01 — Diagnose missing recovery journals without removing markers:** Group exact target marker hashes by attempt; show expected journal, any temp journal, original lock-receipt journal location hint and matching local live/saved profile. Read-only diagnostics; no automatic recovery claim.
- **PORTAL-REC-02 — Separate independent Portal namespace from unrelated pending IIS recovery:** Require exact three-key target identity from journal or matching local profile/current site; check target key intersection, fixed-device physical separation, sibling/ancestor/nested and volume markers. Unknown, incomplete, unsafe or overlapping evidence remains blocking. Existing-site relocation remains blocked by any pending recovery evidence. General IIS deployment/recovery gates unchanged.
- **PORTAL-REC-03 — Complete recovery, native path/port preflight and verified config backup before content preparation:** Dedicated non-truncating target/path/volume leases and reviewed recovery proof held through configuration, content, runtime and receipt writes; repeat native namespace and port/URLACL/config checks immediately before IIS commit. No unrelated site/pool or database mutation.
- **PORTAL-REC-04 — Recover provably owned interrupted portal preparation:** Protected directory ACL and known entries; legacy incomplete receipt requires matching catalog token and both IIS identities absent; durable prepared site ID and backup before public assets/native commit. Resume exact independent committed identity only with prepared ID, matching unrelated topology and native ownership. Legacy live/relocated uncertain commit and unowned/corrupt content stay blocked.
- **PORTAL-REC-05 — Expose actionable review and guard catalog refresh:** Recovery evidence button, disable Start when plan blocked, revalidate Start, catalog-only heartbeat yields to leases and rechecks scope only for actual writes; no additional native scanner.

### مجوز محدود Portal مستقل

هیچ استثنایی در AcquireTargetLocks عمومی، IisDeploymentAttempt، بازیابی استقرار یا حفاظت SQL اضافه نشده است. فقط عملیات مشخص Portal که Binding سایت دیگری را جابه‌جا نمی‌کند می‌تواند پس از اثبات استقلال ادامه یابد. هر گروه Marker باید سه کلید دقیق SHA256 مربوط به هویت target داشته باشد؛ با Journal معتبر یا تطبیق دقیق site/pool/path پروفایل محلی یا inventory IIS. تطبیق پروفایل، اثبات بازیابی استقرار قبلی نیست. Markerهای ناشناخته، ناقص، malformed، متداخل، مسیرهای غیرقابل‌اثبات، volume marker بدون گروه مالک و تغییر شواهد بعد از تأیید همچنان مانع هستند. هیچ Marker حذف، rename یا resolve نمی‌شود. انتقال پورت سایت دیگر همچنان در حضور Recovery مسدود است.

### ترتیب عملیات

Review Recovery → گرفتن قفل‌های انحصاری site/pool/path و volume بدون truncate کردن شواهد قبلی → revalidate → بررسی namespace واقعی IIS و مسیرها روی device ثابت، پورت و HTTP.sys → native preflight بدون mutation → Backup تأییدشده تنظیمات IIS → ثبت receipt و site ID آماده‌شده و آماده‌سازی محتوای Portal → بررسی دوباره namespace/port/URLACL/config/recovery → commit محدود IIS → readback → Start و HTTP verification → autostart و receipt نهایی. در صورت رد preflight، فایل محتوایی Portal ایجاد نمی‌شود؛ فایل‌های هماهنگی lock ممکن است ایجاد شوند و Backup ایمنی در مراحل مربوط حفظ می‌شود.

### ادامه نصب نیمه‌تمام

برای نصب قبلی با SiteId=0 و نبود هر دو IIS object، ACL حفاظت‌شده، محتوای شناخته‌شده و catalog دارای token متناظر بررسی می‌شوند؛ در صورت اثبات، نصب با تأیید جدید ادامه می‌یابد. ثبت durable هویت آماده‌شده برای V419 پیش از ساخت public content و native commit، امکان resume هویت مستقل با ID دقیق و topology سازگار را فراهم می‌کند. Legacy live SiteId=0، commit نامطمئن همراه relocation، فایل‌های ناشناخته و مالکیت مبهم قابل adopt خودکار نیستند. هیچ global rollback انجام نمی‌شود. دکمه Recovery evidence در پنجره Portal شناسه تلاش، مسیر Journal مورد انتظار، وجود فایل موقت، سرنخ مسیر Journal ثبت‌شده در lock receipt و تطبیق هدف را read-only گزارش می‌کند. فایل موقت خودکار جایگزین Journal نمی‌شود.

### Catalog

همان IIS monitor فعلی حفظ شده است. فقط هنگام نیاز واقعی به نوشتن catalog، lease و proof دوباره گرفته می‌شوند؛ در صورت قفل/تداخل، refresh صرف‌نظر کرده و timestamp کهنه باقی می‌ماند. اسکنر native جدید برای heartbeat راه‌اندازی نمی‌شود.

## کنترل یکپارچگی و تست

مقایسه کل درخت با V418: 902 فایل قبلی، 894 فایل دست‌نخورده، 8 فایل موجود اصلاح‌شده (با Evolution و نسخه)، 5 فایل افزوده شامل گزارش نهایی، صفر حذف. 19 مسیر منتخب حفاظت‌شده، از جمله مسیرهای عمومی IIS Recovery، Session Isolation، Diagnostic Reset، Workflow و گزارش‌های پیشین، برابر baseline هستند. دو fixture افزوده شده‌اند:
- tests/IisSafety.Tests/PortalRecoveryIsolationTests.cs — exact matching، گروه ناقص و ناشناخته، duplicate key، marker متعلق به portal، overlap والد/فرزند، و relocation.
- tests/verify-v419-portal-recovery-isolation.cjs — قراردادهای ترتیب preflight و backup، حفظ gate عمومی، قفل و revalidation، receipt و رفتار UI/heartbeat.

هیچ fixture، Build، Tests، GitHub Actions، Publish یا Runtime اجرا نشده است. پذیرش واقعی Windows باید روی محیط ایزوله شامل port 80 آزاد، unrelated marker با Journal، missing journal با پروفایل منطبق، missing journal ناشناخته، volume marker، تداخل path/pool/site، تغییر binding، interrupted prepare/commit، ACL نامعتبر و Start/Stop/catalog انجام شود. این تغییر صحت کامپایل یا عملکرد عملی را اثبات نمی‌کند. IIS و دیتابیس عملیاتی دست نخورده‌اند.
