# V420 — ساده‌سازی Website Portal و جداسازی محدوده مستقیم

- تاریخ: 2026-12-09
- مخزن: comboci/GWD — main
- Baseline V419: `b4348fde65cd2b37b81db45bf792c56927e43e8a`
- Source commit: `252026bd6c8294870a2011fb7a1a3debe6f86862`
- Source tree: `c40d0b277dfc1c0b10322fdeb17bb3c7c355a7b2`
- وضعیت: IMPLEMENTED_PENDING_WINDOWS_VALIDATION

## علت عملی و اصلاح قرارداد

گزارش V419 سه Marker با attempt `b5ffd9c90c164de7992db49a69a8b751` و Journal مفقود را نشان داد. Lock receiptها به مسیر قدیمی G:\ChatGPT\outputs\NSPOffice\NSP Office 2\.closeout\runtime\Manager\IisAttempts اشاره داشتند؛ دستور خواندنی مالک ORIGINAL JOURNAL NOT FOUND برگرداند. علت از بین رفتن فایل یا مالک واقعی استقرار قبلی اثبات نشده است. V419 نیاز داشت تمام گروه‌های سراسری Recovery پیش از Start قابل نسبت دادن باشند. با دستور صریح مالک، V420 این الزام را فقط برای Website Portal حذف می‌کند.

مقایسه SHA-256 هویت site:GWD Website Portal، pool:GWDWebsitePortalPool، مسیر C:\GWDWebsitePortal و مسیر C:\ProgramData\NSP\DeploymentManager\WebsitePortal به همراه والدهای غیرریشه انجام شد. اشتراک با سه هش گزارش‌شده صفر است. در قرارداد جدید این Markerها بررسی نمی‌شوند و مانع Start مستقل نیستند؛ همچنان حل‌نشده باقی می‌مانند. این مقایسه بر اساس نام‌ها و مسیرهای گزارش‌شده انجام شده، نه فایل‌های واقعی سرور.

## تغییرات مصوب

- **PORTAL-SIMPLE-01 — Remove global historical recovery dependency from Website Portal:** No global marker enumeration, journal lookup, owner attribution, saved profile scanning for recovery, or drive-wide historical marker gate. Check only hashes of portal site/pool/content/private roots and ancestors, plus direct sibling/nested physical evidence. Unknown unrelated marker groups are neither opened nor modified.
- **PORTAL-SIMPLE-02 — Keep only affected-site safeguards and live coordination:** Independent creation on free port 80 does not check other websites' historical markers. A confirmed single ordinary HTTP binding relocation adds the affected site's pool/path/site identities to the direct scope. Active shared IIS configuration and physical volume locks are retained, separate from historical marker checks. Native namespace, port, listener, backup and readback protections unchanged. Other deployment, SQL and recovery engines untouched.
- **PORTAL-SIMPLE-03 — Simple Start/Stop and resumable owned portal:** Remove recovery investigation button and prerequisite from Portal. Retain the existing owned/prepared content and durable receipt checks, preflight-before-content sequence, explicit binding confirmation, static HTML/catalog/logo, local HTTP verification and autostart. Catalog refresh takes direct leases only; no extra native scanner.
- **PORTAL-SIMPLE-04 — Record reported orphan-group regression and supersede V419 policy tests:** Use the three reported marker hashes as fixture inputs. Independent portal direct-key set has no intersection with the reported hashes for the reported Windows paths. Verify direct keys only, relocation scope, no global history reads, preserved active locks and preflight/ownership sequence. Keep V419 historical assertions for V419; its later-version entrypoint delegates to V420 contract.

### مسیر ساده عملیات

Scan / Refresh → بررسی مالکیت Portal و پورت 80 → تأیید Start یا انتقال دقیق یک Binding عادی HTTP در صورت اشغال → قفل‌های زنده و بررسی Markerهای مستقیم → native preflight و Backup تنظیمات IIS → ایجاد یا ادامه فایل‌های متعلق به Portal → Commit تنظیمات محدود IIS → Start، بررسی HTTP، Autostart. هیچ Load Project، Build، Publish، Database، یا جستجوی Journal پروژه دیگر برای Portal لازم نیست. دکمه Recovery evidence از Portal برداشته شد؛ مسیرهای اصلی بررسی Recovery در GWD بدون تغییر باقی ماندند.

تنها site/pool/path خود Portal، مسیرهای والد، Markerهای فیزیکی مستقیم و در صورت انتقال Binding هویت همان سایت و pool/pathهای آن بررسی می‌شوند. Marker ناشناخته در مجموعه سراسری یا Marker تاریخی سطح volume مانع مستقل نیست. قفل انحصاری زنده volume و هماهنگی نوشتن applicationHost.config حفظ شده‌اند؛ کلید قفل زنده سایت‌های دیگر به معنی بررسی Markerهای قدیمی آنها نیست. Catalog heartbeat تنها قفل‌های محدوده مستقیم را می‌گیرد و اجازه mutation IIS ندارد. هیچ اسکنر IIS اضافه‌ای ایجاد نشده است.

### نصب نیمه‌تمام

منطق V419 برای ادامه محتوای اثبات‌شده، ACL، receipt و catalog token حفظ شد. اگر IIS هنوز ایجاد نشده باشد و پوشه آماده‌شده مالکیت معتبر داشته باشد، Start جدید می‌تواند ادامه دهد. هویت نامطمئن live legacy یا جابه‌جایی Binding نیمه‌تمام بدون شواهد کافی به‌صورت خودکار adopt نمی‌شود. هیچ فایل یا Marker قبلی پاک نمی‌شود. انتقال چند Binding، HTTPS یا listener ناشناس خارج از قرارداد فعلی است و باید جداگانه بررسی شود.

## کنترل یکپارچگی

907 فایل مبنا؛ 897 فایل بدون تغییر؛ 10 فایل موجود تغییر کرده؛ 2 فایل جدید شامل گزارش؛ صفر حذف. 20 مسیر منتخب حفاظت‌شده برابر baseline هستند، از جمله IisDeploymentAttempt، IisUtilityManagementEngine عمومی، حفاظت مسیرها، DeploymentService، Diagnostic Reset، Project Session Isolation، صفحه HTML و گزارش‌های پیشین. هیچ مسیر SQL/SQLite یا سیاست استقرار سایر پروژه‌ها تغییر نکرده است. سوابق قبلی Evolution حفظ شده‌اند.

## اعتبارسنجی

Fixture سیاست مستقیم شامل سه هش واقعی گزارش‌شده، Marker غیرمرتبط، Marker مستقیم، والد مسیر، انتقال Binding، و خطای خواندن Marker مستقیم اضافه/به‌روز شد. قرارداد استاتیک V420 حفظ gate عمومی، جدایی scope مستقیم از قفل‌های زنده، ترتیب preflight و receipt و catalog را کنترل می‌کند. قرارداد V419 برای نسخه خودش حفظ شده و در V420+ به قرارداد جدید ارجاع می‌دهد. **هیچ‌کدام اجرا نشده‌اند.** Build، Tests، Runtime، Publish و Actions انجام نشده‌اند؛ IIS و دیتابیس عملیاتی دست نخورده‌اند.

پذیرش عملی: نصب V420 روی سرور، Scan / Refresh در Website Portal، Start در پورت 80 آزاد با سه Marker قبلی دست‌نخورده، Open portal و بررسی HTML. سپس در محیط ایزوله direct marker و تداخل پورت/مسیر، relocation، resume و Stop/Start بررسی شوند.

## محدودیت

- No live host access, compilation, tests or native Windows execution. Only source and tree review plus static hash comparison of the operator-reported identities.
- Reported orphan markers have zero intersection with the reported portal direct keys; other direct markers, occupied port, invalid namespace/ownership, active locks or IIS feature/configuration failures may still block.
- Single ordinary HTTP binding relocation only; multiple, HTTPS or unidentified listeners require separate review. An approved relocation also checks direct affected site/pool/path markers. Native configuration backup, explicit approval and active shared IIS/physical locks remain.
- Incomplete owned preparation resumes only with valid receipt, matching content/ACL and appropriate live identity proof. No arbitrary directory adoption or automatic rollback. No marker or journal changes. V419 all-orphan policy is intentionally superseded only for Portal.
