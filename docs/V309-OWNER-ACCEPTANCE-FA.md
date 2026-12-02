# دستورالعمل پذیرش GWD V309 (نسخه پیشنهادی، تأییدنشده)

## حدود مأموریت
مبنا V308 با HEAD `1f6f40ce52e1b23d3f61534d159ce259cd8f9421` است. این بسته صرفاً تغییرات Working Tree/Patch است؛ هیچ Commit، Push، Merge، نصب یا تغییری روی Production انجام نمی‌دهد. اجرای IIS/SQL فقط روی VM ویندوز مجزا و قابل حذف مجاز است. اگر ماشین یا دیتابیس به محیط عملیاتی متصل است، ادامه ندهید.

## ۱. Build و آزمون‌های بدون استقرار
پس از تولید و بررسی Patch طبق README بسته و اعمال آن در checkout آزمایشی:

```powershell
Set-Location 'G:\GWD-Test'
git status --short
git rev-parse HEAD
dotnet build DeploymentManager.sln -c Release -warnaserror
node tests/verify-v309-contract-routing.cjs
node tests/verify-v296-fast-artifact.cjs
node tests/verify-v305-source-prefetch.cjs
node tests/verify-v306-dependencies.cjs
node tests/verify-v307-restore-build.cjs
node tests/verify-v308-audit.cjs
dotnet run --project src/DeploymentManager.SmokeTests -c Release --no-build -- --project-contract-routing
dotnet run --project src/DeploymentManager.SmokeTests -c Release --no-build -- --workspace-sync
dotnet run --project src/DeploymentManager.SmokeTests -c Release --no-build -- --deployment-startup
dotnet run --project src/DeploymentManager.SmokeTests -c Release --no-build -- --project-workflow
dotnet run --project src/DeploymentManager.SmokeTests -c Release --no-build -- --fast-artifact-plan
dotnet run --project src/DeploymentManager.SmokeTests -c Release --no-build -- --workspace-benchmark
```

هر خطا = FAIL؛ عدم دسترسی به ابزار = BLOCKED. در صورت شکست Build یا Regression به استقرار نروید. آزمون‌های فوق را این بسته اجرا نکرده است. فرمان زیر فقط GWD را باز می‌کند:

```powershell
dotnet run --project src/DeploymentManager -c Release --no-build
```

## ۲. تست دقیق UI روی ماشین آزمایشی
1. File > New Project. پوشه اصلی checkout واقعی Portfolio را انتخاب کنید؛ نه زیرپوشه server. نام پوشه را در یک کپی آزمایشی تغییر دهید: تشخیص باید مستقل از نام باشد.
2. نتیجه تشخیص باید `HTTP contract 2 / SQL Schema 3 / port 5088` باشد. `Next` باید `Open deployment workflow` شود؛ مسیر عمومی و Auto Deploy نباید فعال بمانند. هیچ عملیات نوشتن با انتخاب پوشه انجام نشود.
3. در workflow، Workspace و Repository مجزا از سورس، Hosting، Data و Backup انتخاب کنید. در صورت نیاز و با مجوز دسترسی آنلاین، Hybrid را انتخاب کنید؛ Offline Only نیازمند Cache کامل است. `Prepare package from source` را بزنید و تأیید صریح Build را بررسی کنید. سورس باید trusted و clean Git باشد. خروجی به صورت publish package مستقل در Workspace نگه داشته می‌شود. در صورت checkout کثیف یا ZIP، از prepared package معتبر استفاده کنید؛ GWD نباید commit جعلی بسازد.
4. PackageFolder را بررسی کنید. `Validate` و `Check / Plan`؛ باید manifest، SHA256، نسخه اسمبلی و releaseId واقعی تأیید شود. فایل tampered یا descriptor ناشناخته باید BLOCKED شود. یک پروژه معمولی ASP.NET هم جداگانه انتخاب شود تا مسیر Generic همچنان کار کند.
5. فقط در VM ایزوله، سه مسیر جدید و جدا از هم، SQL instance محلی، IPv4 و HTTP Host محلی (برای همین تست `127.0.0.1`) و نام Windows manager واقعی را تعیین کنید. تنظیمات SQL Server از قبل باید با گواهی معتبر و Integrated Security قابل اتصال باشند؛ `Encrypt` و `TrustServerCertificate=false` تغییر نکنند. این تنظیمات SQL ارتباطی با HTTPS سایت ندارند.
6. `Install` → `Check / Plan` → در صورت تطبیق دقیق هویت NSPPortfolio/NSPPortfolioPool/5088 و نبود تداخل، `Apply`. سپس `InitializeSql` → Plan → Apply. اسکیما 3 و runtime principal غیر db_owner را کنترل کنید.
7. `Activate` → Plan → Apply. `Health` → Check / Plan. باید HTTP 200 با releaseId صحیح، schema=3 و protocol=http دریافت شود. مسیر editor بدون احراز هویت باید 401 باشد؛ Redirect به HTTPS پذیرفته نیست.
8. `Backup` → Plan → Apply. `RestoreDrill` را با مسیر جدید restore و backup ایجادشده انجام دهید. هیچ restore روی DB اصلی انجام نشود.
9. همان بسته A: `FastUpdate` → Plan → Apply. فقط در صورت releaseId/Hash/Health یکسان انتظار FAST_NOOP و عدم ایجاد activation journal جدید می‌رود. سپس بسته معتبر متفاوت B: `FastUpdate` یا `Update` → Plan → Apply و Health. `Rollback` → releaseId A → Plan → Apply؛ Health باید A را نشان دهد.
10. پیش و پس از آزمون، snapshot سایت‌ها و App Poolهای IIS، DBها، binding پورت 80 و پروفایل‌های آزمایشی Generic را مقایسه کنید. NSPOffice واقعی نباید روی ماشین آزمایش وجود داشته باشد. تست با پروژه عمومی/سایت sentinel غیرعملیاتی انجام شود؛ صرف نبود سایت NSPOffice، تست واقعی عدم تداخل با NSPOffice عملیاتی محسوب نمی‌شود.

## ۳. آزمون خودکار واقعی SQL/IIS (فقط VM disposable)
پیش‌نیازها: Windows + IIS + ANCM/ASP.NET Core Hosting Bundle + SDK مورد نیاز GWD و Portfolio، SQL Server محلی خالی از user database، اعتماد معتبر به گواهی SQL، اجرای PowerShell با Administrator، دو بسته واقعی و معتبر A/B با releaseId متفاوت و دارای Microsoft.Data.SqlClient. مسیر Evidence نباید وجود داشته باشد. اگر VM جداگانه ندارید وضعیت BLOCKED است.

```powershell
$env:GWD_ISOLATED_SQL_IIS_CONFIRM = "${env:COMPUTERNAME}:DISPOSABLE"
$env:GWD_ISOLATED_SQL_IIS_ROOT = 'C:\GWD-Isolated-Run-309'
$env:GWD_ISOLATED_SQL_INSTANCE = 'localhost'
$env:GWD_REAL_PORTFOLIO_PACKAGE_A = 'C:\IsolatedPackages\A\publish'
$env:GWD_REAL_PORTFOLIO_PACKAGE_B = 'C:\IsolatedPackages\B\publish'
dotnet run --project src/DeploymentManager.SmokeTests -c Release --no-build -- --portfolio-sql-iis-acceptance
```

هارنس پیش از نصب، VM/Administrator، DBهای موجود و سایت/Poolهای رزروشده را بررسی می‌کند؛ در وضعیت غیرایمن Fail-closed است. روی VM ایزوله DB تست واقعی `NSPPortfolio` را ایجاد می‌کند؛ پس از خطا، شواهد را نگه می‌دارد. نام Instance و مسیرها نمونه هستند و باید به محیط ایزوله واقعی اشاره کنند. هیچ شرط ایمنی را برای PASS کردن آزمون دور نزنید. نتیجه V309 در زمان تحویل NOT_RUN/BLOCKED است.

## ۴. Benchmark هم‌سطح با Visual Studio
- یک نسخه و SDK و Configuration=Release، یک وضعیت Cache و یک مسیر build output؛ اجرای VS Build را با GWD Compile/Publish مقایسه کنید، نه با Deploy کامل.
- سه سناریوی cold، warm unchanged و one-file-changed، هر کدام سه مرتبه. زمان‌های Scan/Snapshot، Workspace Sync، Restore، Publish، Validate، Backup، IIS، Health جداگانه ثبت شوند؛ median هر مرحله گزارش شود.
- لاگ جدید `[CONTRACT][SOURCE]`، `[CONTRACT][SNAPSHOT]`، `[CONTRACT][SYNC]`، `[CONTRACT][RESTORE]`، `[CONTRACT][PUBLISH]`، `[CONTRACT][PACKAGE]` را ذخیره کنید. انتشار تغییرکرده و FastUpdate بدون تغییر دو سناریوی متفاوت‌اند.
- V298 واقعی قبلی 1106s total و 527.666s Sync داشت. V308 synthetic برابر 804ms repeat و 218ms sync با 99ms prefetch بود؛ این اعداد قابل تبدیل به زمان واقعی سرور نیستند. درخت Portfolio بررسی‌شده 835 فایل / 96,904,864 بایت، recipe فعلی 31 فایل / 8,491,245 بایت. این فقط کاهش محدوده ورودی است، نه نتیجه سرعت.

## معیار تحویل
Build، Smoke، Regression، نصب ایزوله، SQL Schema 3، HTTP Health، Backup/Restore Drill، Update، Rollback، عدم تغییر سایر سایت‌ها/Poolها و Benchmark واقعی باید با شواهد مستقل ثبت شوند. تا آن زمان V309 candidate است، نه نسخه پذیرفته‌شده. هیچ commit/push/merge لازم یا مجاز نیست مگر با اجازه جداگانه کاربر.
