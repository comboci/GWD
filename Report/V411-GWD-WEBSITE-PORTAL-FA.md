# V411 — ادغام Website Portal تأییدشده بر پایه V410

- تاریخ: 2026-12-09
- شاخه: main
- Baseline V410: `2590666966c9b3c664f3cd2a8f98ff441a23c4d9`
- کاندیدای تأییدشده: `d2765dcab05b817922384345e6b6c78bb1803985`
- مبنای تاریخی Portal: `5f70f89ca726943c438c42a12bf50ddd152ae986`
- Source commit: `61980fdc44291102ec71b6f5435e15ddd73599e0`
- Source tree: `24f0cf6e224828cdd8232630a8de06c9537108aa`
- وضعیت: IMPLEMENTED_PENDING_WINDOWS_VALIDATION

## قرارداد ادغام

مقایسه درخت کاندیدا با مبنای V408 ده اختلاف نشان داد: هفت فایل Portal و سه فایل نسخه/گزارش. درخت V410 مبنای انتشار باقی ماند. سه فایل موجود Portal در V410 همان blob مبنای تاریخی را داشتند؛ چهار فایل جدید نیز بدون تداخل هستند. هر هفت blob عیناً از کاندیدای تأییدشده منتقل شدند. هیچ فایل موجود حذف نشد. اصلاحات PB-PERF-07، GWD-PERF-08، فایل‌های محافظت مسیر، تست‌های ظرفیت و گزارش‌های عملکردی قبلی بدون تغییر محتوایی باقی ماندند. شماره نسخه در Directory.Build.props و deployment-manager.version.json به 411.0.0 تغییر کرد. Project Evolution بدون حذف داده‌های تاریخی با مرور V411 تکمیل شد. از 883 فایل موجود در V410، 877 فایل بدون تغییر و 6 فایل در محدوده مصوب تغییر کرده‌اند؛ 5 فایل شامل این گزارش افزوده شده است.

## هفت فایل منبع Portal

- `src/DeploymentManager/Services/IisLiveInventory.cs` — `32e3260bd45bb09ad031530d7123e07ed001e8d2`
- `src/DeploymentManager/Services/IisUtilityManagementEngine.WebsitePortal.cs` — `63ba7b20f1742c852e0b1e1c46f314acf6ec70f5`
- `src/DeploymentManager/Services/WebsitePortalPage.cs` — `d9d02ce97c7bc7dd0404e3744ce96bcb6ee8d504`
- `src/DeploymentManager/Services/WebsitePortalService.cs` — `478956ff5033aa06fca76c5e7a773bd91896555e`
- `src/DeploymentManager/UI/Utilities/WebsitePortalForm.cs` — `785875ff05f93824203e7f9015a4d7ac3ded0c3b`
- `src/DeploymentManager/WizardForm.IndependentUtilities.cs` — `a0d248f8260df3ce45a7d9a2db13f0906f76d146`
- `src/DeploymentManager/WizardForm.cs` — `505a0ae403009d11455760c900f77fcf951d955e`

## بازبینی استاتیک

- مسیر Utilities / Website Portal، عمر پنجره، قفل کار و خروج از برنامه بررسی شد.
- اتصال به IisLiveInventory و استفاده از همان مشاهده IIS بدون اسکنر جدید بررسی شد.
- قراردادهای موجود IisUtilityManagementEngine، Snapshot، Change، BindingTarget، IisPortSafety، IisProfileBinding، UtilityWorkspaceForm، UtilityMutation، CommandRunner، RecentProjectStore و پروژه SDK-style بررسی شدند.
- ایجاد سایت و pool مستقل، بازبینی مالکیت و پورت 80، تأیید صریح جابه‌جایی تنها یک binding HTTP، کنترل اثر روی پروفایل‌ها، backup و readback تنظیمات و HTTP بررسی شد.
- کاتالوگ استاتیک فقط شامل نام سایت، وضعیت مشاهده‌شده و bindingهای HTTP(S) است؛ DOM از textContent و URL محدود استفاده می‌کند. PNG اختیاری و کنترل مالکیت محتوا حفظ شده است.
- Workflow موجود تنها workflow_dispatch است و blob آن بدون تغییر باقی ماند. هیچ Workflow فراخوانی نشده است.

## پذیرش باقی‌مانده (NOT_RUN)

Build ویندوز، تست‌ها، Publish، اجرای برنامه، IIS و سنجش عملکرد انجام نشده‌اند. در محیط ایزوله، پورت آزاد 80، اشغال توسط یک HTTP binding، لغو تأیید، اشغال چندگانه یا HTTPS یا listener ناشناس، رزرو/تغییر هم‌زمان، خطای backup/readback، Start/Stop و autostart، باز شدن localhost و LAN، PNG، تازگی کاتالوگ، رفتار بعد از خروج GWD، مالکیت و عدم تغییر فایل/DB دیگر سایت‌ها باید آزموده شوند. انتقال پورت می‌تواند آدرس قبلی را مختل کند؛ در نتیجه نامطمئن باید backup و receipt بررسی شود، نه تکرار کور یا rollback سراسری. این انتشار پذیرش Runtime یا سرعت اندازه‌گیری‌شده نیست. هیچ داده عملیاتی IIS/SQL/SQLite تغییر نکرده است.
