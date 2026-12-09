# V418 — جداسازی کامل چرخه عمر پروژه (ماموریت GWD-V412-PROJECT-SESSION-ISOLATION)

- تاریخ: 2026-12-09
- مخزن: comboci/GWD — main
- مبنا: V417.0.0، `57268f8eb57351f340e08755cb2196b765bce33e`
- نسخه درخواستی ماموریت: V412؛ این شماره قبلاً برای مرحله دیگری استفاده شده است. نسخه واقعی انتشار V418.0.0 است؛ اصلاحات V412 تا V417 حفظ شدند.
- Source commit: `c67bfb0069ebc4e6254d9a0b01af149623782c0f`
- Source tree: `5f8d90f1f3f1f5f9cbc2667dc23864d0f3db779e`
- وضعیت: IMPLEMENTED_PENDING_WINDOWS_VALIDATION

## اصلاحات RESET-01 تا RESET-08

- **RESET-01 — Unify New, Load, Recent, Startup and Start Over:** One ProjectSessionReset boundary; new identity even on same-profile reload. Preserve saved selection only for Start Over.
- **RESET-02 — Revoke SQL, SQLite, credential and transient verification state:** Clear exact session connection and passwords, invalidate SQL advisory, revoke SQLite installation consent, clear SQL inventory; results checked against current session before adoption.
- **RESET-03 — Reject retired async callbacks and isolate late logs:** Unique identity + lifetime token, per-owner command runner, cancellation and identity checks; old logs go to retired disk session with label, no active UI queue. Native machine probes receive session cancellation.
- **RESET-04 — Retire independent utility session context safely:** Block switch during active utility work; close idle windows, explicitly discard SQL credentials and context, ask before losing unsaved SQL editor text. No stop or deletion of installed portal/IIS/SQL.
- **RESET-05 — Replace deployment services without abandoning an active attempt:** Fresh DeploymentService, runner, SQL/environment/prerequisite/remote and health monitor. Refuse live attempt or mutation; retain journals, backups and all valid on-disk caches.
- **RESET-06 — Drain outgoing settings writes:** Drain settings before and after outgoing presenter disposal; reject switch if saves cannot finish; keep old profile. Preserve global settings policy.
- **RESET-07 — Bind loaded profile identity to parsed bytes:** Hash exact parsed bytes, recheck bounded file under FileShare.Read and hold handle through publication; preserve exact saved fingerprint and reject changed file before switching.
- **RESET-08 — Reset UI, health, compile results and navigation continuations:** Clear notices, temporary paths, status, progress, timestamps, readiness, auto policy and health display; scope queued review action. Start Over preserves saved selection, durable recovery warning and requested disk-log policy.

## مرز وضعیت

Startup، New Project، File / Load Profile، Recent Projects (از جمله Manage Projects)، و هر دو Start Over از یک ProjectSessionReset استفاده می‌کنند. برای Load فقط تنظیمات فایل مقصد پذیرفته می‌شود. Start Over یک شیء جدید از همان انتخاب می‌سازد و تنظیمات گذرای قبلی را طبق قرارداد فعلی بازنشانی می‌کند؛ Auto Deploy خاموش و تأییدیه‌ها مجدداً لازم‌اند. Load یک پروفایل ذخیره‌شده اجازه سیاست Auto Deploy را فقط از مسیر شناخته‌شدهٔ Load می‌دهد؛ هیچ استقرار خودکاری آغاز نمی‌شود. Session ID مستقل حتی برای Load دوباره همان پروژه صادر می‌شود.

خدمات اصلی (CommandRunner، EnvironmentService، PrerequisiteService، SqlServerService، DeploymentService، RemoteDeploymentService و BackgroundHealthMonitor) جایگزین می‌شوند. قفل یا Recovery Journal عملیات فعال به زور پاک نمی‌شود. پیش از جایگزینی، درخواست‌های read-only، source watcher/prefetch، advisory، navigation و environment لغو و پنجره‌های قبلی کنار گذاشته می‌شوند. نتایج دیررس با مالک Session و عمر Presenter/Request کنترل می‌شوند. اصلاح مشخص SQL: نتیجه DetectInstancesAsync فقط پس از بررسی مجدد Session و صفحه در _sqlInstances درج می‌شود. native SDK/Node/IIS inventory با توکن عمر پروژه لغو می‌شود. خروجی دیررس Runner و cleanup سراسری به Log تاریخی فرستاده می‌شود؛ هیچ خط دیررس وارد صف نمایشی پروژه جدید نمی‌شود. در Keep Log همان فایل دیسکی با برچسب RETIRED SESSION ادامه می‌یابد.

SQL Utility در حال کار، استقرار فعال، یا عملیات جهشی IIS مانع تعویض هستند. پنجره‌های idle بسته می‌شوند (در صورت باز بودن SQL Utility، هشدار حفظ متن ذخیره‌نشدهٔ اسکریپت). توقف یا حذف Website Portal، IIS یا دیتابیس انجام نمی‌شود. Cache دیسکی NuGet/npm و Workspace، Backup، پروفایل ذخیره‌شده، Journal و شواهد بازیابی حفظ می‌شوند.

## کنترل فایل و سورس

بایت‌های دقیق JSON و SHA256 زیر یک handle خوانده می‌شوند. در زمان Apply فایل با FileShare.Read مجدداً تأیید شده و تا ثبت هویت پروفایل باز می‌ماند. تغییر فایل پیش از Apply باعث رد Load می‌شود و پروژه قبلی باقی می‌ماند. صف ذخیره تنظیمات قبل و بعد از Dispose کنترل می‌شود. هیچ حذف فایل یا پاک‌سازی Cache به این Reset اضافه نشده است.

مقایسه کامل درخت با V417: 897 فایل مبنا، 879 فایل بدون تغییر، 18 فایل موجود اصلاح‌شده، 5 فایل افزوده شامل گزارش نهایی، صفر حذف. تمام سوابق Project Evolution پیشین، Workflow و 15 مسیر محافظت‌شده منتخب مرتبط با Portal و Performance بدون تغییر محتوایی باقی ماندند. تغییرات سورس محدود به مسیرهای چرخه عمر، کنترل نتیجه، لاگ، لغو و تست‌ها است.

## تست‌ها (افزوده شده، NOT_RUN)

- tests/verify-v418-project-session-isolation.cjs — قراردادهای سورس Reset، شناسه، لغو، انتقال لاگ، فایل Profile، قفل، حفظ سوابق و نسخه.
- tests/SqlUtility.WindowsTests/ProjectSessionFixture.cs — fixture ایزوله با پروفایل‌های مصنوعی، جایگزینی خدمات، رد فایل تغییرکرده، رد تعویض در زمان mutation، بررسی Secretهای قبلی، خروجی دیررس Runner، Load مجدد همان پروژه، هر دو Start Over و حفظ شواهد روی دیسک. selector: --project-session.

پذیرش عملی باقی‌مانده: NSPOffice ↔ Portfolio Builder، SQL Server ↔ SQLite، Local ↔ Remote، Load پس از Build ناموفق/Deploy موفق، Load هنگام Source/Environment/SQL scan، لغو Load، فایل نامعتبر/تغییر یافته، utility باز، هر دو Start Over و بررسی Recovery. فقط در محیط ایزوله و با اجازه مالک اجرا شود.

## محدودیت

Build، Tests، Publish، Runtime و GitHub Actions انجام نشده‌اند. صحت کامپایل و اجرای واقعی ویندوز تأیید نشده است. خواندن‌های غیرقابل لغو ممکن است دیرتر پایان یابند؛ نتیجه آن‌ها به پروژه جدید تعلق ندارد. رشته‌های managed حاوی credential در snapshot قدیمی تا پایان worker لزوماً فوراً صفر نمی‌شوند. خطای چرخش Log در Diagnostics ثبت و شواهد حفظ می‌شود. Cache و داده پایدار حذف نمی‌شوند؛ شواهد موقت در حافظه عمداً از نو ساخته می‌شوند. هیچ تغییر عملیاتی IIS، SQL Server یا SQLite انجام نشده است.
