# دانلود منیجر Flux (Flux Download Manager)

[فارسی](README.fa.md) | [English](README.md)

[![CI](https://github.com/omidgharaee/flux/actions/workflows/ci.yml/badge.svg)](https://github.com/omidgharaee/flux/actions/workflows/ci.yml)
[![Release](https://github.com/omidgharaee/flux/actions/workflows/release.yml/badge.svg)](https://github.com/omidgharaee/flux/actions/workflows/release.yml)

**Flux Download Manager** یک دانلود منیجر دسکتاپ متن‌باز و پرسرعت برای ویندوز است که با **.NET 10**، **.NET MAUI**، **Blazor Hybrid** و **EF Core / SQLite** ساخته شده است. برنامه بدون نیاز به وب‌سرور خارجی کار می‌کند و موتور بومی .NET آن همراه با افزونهٔ **Google Chrome** و **Microsoft Edge** امکان انتقال خودکار دانلودها، تشخیص کیفیت ویدیوها، دانلود از یوتیوب/HLS/DASH و استخراج صوت MP3 را فراهم می‌کند.

---

## ویژگی‌ها و قابلیت‌ها

### موتور دانلود پرسرعت و چنداتصالی
- **دانلود موازی هوشمند**: پشتیبانی از **۱ تا ۳۲ اتصال** برای هر فایل (مقدار پیش‌فرض به‌صورت خودکار متناسب با CPU و RAM سیستم انتخاب می‌شود) و **۱ تا ۶ دانلود هم‌زمان** (پیش‌فرض: ۳).
- **تقسیم پویای بخش‌ها (Work-Stealing) و نجات اتصال کند**: اگر یک اتصال کند یا متوقف شود، اتصال‌های آزاد بخش باقی‌مانده را تقسیم می‌کنند؛ اتصال‌های قفل‌شده پیش از دریافت هدر یا در انتهای فایل سریعاً جایگزین می‌شوند و در مواجهه با خطای `429` محدودیت نرخ سرور، هم‌زمانی خودکار کنترل می‌شود.
- **رقابت آدرس‌های IPv4/IPv6 (Happy Eyeballs)**: چرخش و تست موازی IPهای CDN برای جلوگیری از کندی یا گیر کردن روی مسیرهای IPv6 معیوب.
- **نوشتن مستقیم در Offset نهایی (Zero-Copy)**: نوشتن ناهمگام بخش‌ها مستقیماً در موقعیت نهایی فایل موقت با `RandomAccess`، `ArrayPool` و تجمیع نوشتن‌ها؛ بدون نیاز به کپی یا ادغام مجدد در پایان دانلودهای HTTP.
- **ادامهٔ امن و مدیریت Redirect**: بررسی `ETag` قوی، `Last-Modified`، `If-Range` و `Content-Range`؛ پشتیبانی از سرورهای بدون `Range` (تک‌اتصالی) و فایل‌های بدون `Content-Length`؛ استفادهٔ مجدد از مقصد Redirect و بازسازی خودکار لینک‌های امضاشدهٔ منقضی‌شده (`403`/`410`).
- **پایداری و بازیابی بعد از بسته‌شدن**: ذخیرهٔ تراکنشی وضعیت در SQLite (`downloads.db`) هر ۲ ثانیه، هنگام توقف و هنگام خروج؛ دانلودهای ناتمام پس از اجرای مجدد قابل ادامه هستند.
- **تلاش مجدد قابل تنظیم**: پشتیبانی از ۰ تا ۲۰ بار تلاش مجدد با تأخیر افزایشی برای خطاهای موقت شبکه، timeout و کدهای `408`، `429` و `5xx` (خطاهای دائمی مانند `404` فوراً متوقف می‌شوند).

### تجمیع چند اینترنت (Multi-Network / Multi-ISP)
- **شناسایی خودکار کارت‌های شبکه**: تشخیص آداپتورهای فعال متصل به اینترنت (`Ethernet`، `Wi-Fi`، `Cellular` و `VPN/PPP`) و فیلتر کردن رابط‌های محلی/مجازی بدون اینترنت.
- **اتصال اختصاصی یا تجمیع هم‌زمان**: امکان اختصاص دادن یک دانلود به یک اینترنت مشخص یا تجمیع چند اینترنت روی بخش‌های موازی یک فایل، همراه با Failover خودکار در صورت قطع شدن یک آداپتور یا دریافت خطای `403` قفل‌شده روی IP.

### دانلود یوتیوب، ویدیوهای وب و استخراج MP3
- **موتور بومی استخراج رسانه (C#)**: پشتیبانی داخلی از **یوتیوب** (`youtube.com`، `youtu.be`، Shorts، Embed و Live URL)، **HLS** (`.m3u8` شامل قطعه‌های byte-range و رمزنگاری AES-128)، **DASH** (`.mpd` استاتیک) و استریم‌های مستقیم ویدیو؛ بدون نیاز به سرویس واسط یا `yt-dlp`.
- **اجرای امن اسکریپت پخش‌کنندهٔ یوتیوب**: تحلیل AST اسکریپت پخش (Acornima) و اجرای توابع بازگشایی امضا و پارامتر `n` داخل مفسر مدیریت‌شدهٔ `Jint` با محدودیت حافظه، زمان و بدون دسترسی به شبکه یا فایل‌سیستم.
- **کمک از نشست مرورگر (Browser Seed Fallback)**: در صورت مواجهه با محدودیت `LOGIN_REQUIRED` یا بررسی ربات یوتیوب، افزونهٔ مرورگر اطلاعات استریم صفحه را (با حفظ ترک‌های صوتی) به‌صورت امن از طریق Native Bridge به Flux ارسال می‌کند.
- **تبدیل به MP3 و ترکیب صدا و تصویر**: استفاده از `FFmpeg` / `ffprobe` همراه برنامه برای تبدیل صوت به **MP3** یا ترکیب ترک‌های جداگانهٔ ویدیو و صدا به `.mkv` / `.mp4`.

### افزونهٔ مرورگر (Google Chrome و Microsoft Edge)
- **دریافت خودکار دانلودها**: توقف موقت دانلودهای مرورگر منطبق با فهرست پسوندهای مجاز (قابل ویرایش در تنظیمات) و نمایش پنجرهٔ تأیید Flux؛ در صورت رد کردن یا بستن، دانلود در خود مرورگر ادامه می‌یابد. حتی اگر Flux بسته باشد، پل بومی برنامه را باز می‌کند.
- **دکمهٔ شناور روی ویدیوهای وب**: نمایش دکمهٔ **Download** همراه با **آیکون Flux** روی پخش‌کننده‌های واقعی ویدیو به همراه منوی انتخاب کیفیت و گزینهٔ مستقیم **MP3**، و حذف هوشمند پیش‌نمایش‌های هاور روی تامبنیل‌ها (مانند نتایج جستجوی گوگل، صفحهٔ اصلی و سایدبار یوتیوب و کارت‌های لینک‌دار) تا دکمه پرش نداشته باشد.

### زمان‌بندی، دانلود گروهی و امکانات دسکتاپ
- در **زمان‌بندی** برای هر صف نام، تاریخ یا روزهای هفته و ساعت محلی با AM/PM تعیین کنید. شروع فوری فایل‌های ناتمام را اجرا می‌کند. توقف فقط روی همان صف اثر دارد و حذف صف فایل‌ها را نگه می‌دارد. برای فعال‌سازی دوبارهٔ شروع خودکار، صف را ویرایش کنید. هر فایل برای اولین نوبت بعدی ثبت می‌شود و فایل‌های کامل‌شده دوباره دانلود نمی‌شوند.
- در تب **زمان‌بندی** فرم تکی یا گروهی، تیک زمان‌بندی را بزنید و زمان مستقل، صف موجود یا صف جدید را انتخاب کنید. Flux باید باز باشد یا کنار ساعت ویندوز اجرا شود. خاموشی اختیاری پیش‌فرض غیرفعال است. پس از موفقیت صف و در نبود دانلود فعال دیگر، ۶۰ ثانیه برای لغو خاموشی فرصت دارید.
- **زمان‌بندی ماندگار (Scheduler)**: زمان‌بندی دانلودها با Hangfire + SQLite در دو حالت صف **ترتیبی (Sequential)** یا **موازی (Parallel)**، همراه با گزینه‌های شروع فوری، ویرایش زمان، لغو همهٔ زمان‌بندی‌ها و شروع موارد لغوشده.
- **افزودن گروهی (Batch Add)**: وارد کردن چند لینک به‌صورت متنی، ایمپورت از فایل `.txt` یا کشف خودکار لینک‌ها از آدرس یک صفحهٔ وب (`Discover Links`) به همراه بررسی هم‌زمان حجم فایل‌ها.
- **پروکسی و امنیت رمزها**: پشتیبانی از حالت‌های `Direct`، `System` و `Manual` (`HTTP`، `HTTPS`، `SOCKS5`) به‌صورت سراسری یا مجزا برای هر دانلود؛ ذخیرهٔ رمز عبور پروکسی به‌صورت رمزگذاری‌شده در Windows `SecureStorage` (بدون ذخیره در دیتابیس).
- **رابط کاربری دوزبانه و مدرن**: پشتیبانی کامل از **فارسی (RTL)** و **انگلیسی (LTR)** با فونت محلی `Vazirmatn`، تم **سیستم / تیره / روشن** هماهنگ با نوار عنوان ویندوز، **نمای فشرده (Minimal)**، **System Tray**، اجرای خودکار هنگام روشن شدن ویندوز (`--startup`)، میانبر `Ctrl+V` برای افزودن سریع لینک از کلیپ‌بورد، انتخاب **پوشهٔ موقت** جداگانه برای `.flux-partials`، و پنجرهٔ تکمیل دانلود (**باز کردن فایل** / **نمایش در پوشه**).

---

## نصب نسخهٔ آماده (Windows x64)

1. فایل **`Flux-Installer.exe`** را از بخش [Releases گیت‌هاب](https://github.com/omidgharaee/flux/releases) دانلود کنید.
2. فایل **`Flux-Installer.exe`** را اجرا کرده و مراحل نصب را دنبال کنید (نصب برای کاربر جاری بدون نیاز به دسترسی Administrator).
   - نصاب به‌صورت **کاملاً Self-Contained** ساخته شده و شامل .NET 10 Runtime، Windows App SDK، `BrowserBridge`، `BrowserExtension` و `FFmpeg`/`ffprobe` است.
   - **پیش‌نیاز سیستم**: ویندوز ۱۰ یا ۱۱ (۶۴ بیتی) دارای **Microsoft Edge WebView2 Runtime** (روی ویندوز ۱۱ و نسخه‌های به‌روز ویندوز ۱۰ به‌صورت پیش‌فرض نصب است).

---

## نحوهٔ نصب افزونهٔ مرورگر (Google Chrome و Microsoft Edge)

۱. پس از نصب (یا اجرای نسخهٔ ساخته‌شده)، **یک بار برنامهٔ Flux را اجرا کنید** تا پل ارتباطی Native Messaging (`com.flux.downloadmanager`) به‌صورت خودکار در رجیستری ویندوز برای Chrome و Edge ثبت شود (شناسهٔ ثابت افزونه: `bhcpnjjgcelccaoikjjjkhelmchpipje`).

۲. صفحهٔ افزونه‌ها را در مرورگر باز کنید:
   - در **Google Chrome**: آدرس `chrome://extensions` را وارد کنید.
   - در **Microsoft Edge**: آدرس `edge://extensions` را وارد کنید.

۳. گزینهٔ **Developer mode** (حالت برنامه‌نویس) را فعال کنید.

۴. روی **Load unpacked** (بارگذاری افزونهٔ بازشده) کلیک کنید و پوشهٔ افزونه را انتخاب نمایید:
   - از داخل برنامهٔ Flux وارد **تنظیمات ← عمومی ← اتصال به مرورگر** شوید و روی **باز کردن پوشهٔ افزونه** کلیک کنید؛ مرورگر را به همین پوشهٔ `BrowserExtension` بدهید.
   - *(یا فایل `Flux-Browser-Extension-v*.zip` را از صفحهٔ Release استخراج کرده و انتخاب کنید، و یا در حالت توسعه پوشهٔ `browser-extension` را بدهید.)*

۵. **نکتهٔ مهم هنگام به‌روزرسانی**: پس از نصب نسخهٔ جدید Flux، در صفحهٔ `chrome://extensions` یا `edge://extensions` یک بار روی دکمهٔ **Reload** (`↻`) کارت افزونه کلیک کنید تا فایل‌های جدید افزونه بارگذاری شوند.

### تنظیمات افزونه و نوع فایل‌ها
- چند لینک را در صفحه انتخاب و از منوی راست‌کلیک **Download All Links with Flux** را بزنید. در جدول، فرمت و حجم را بررسی و ردیف‌های مورد نظر را برای دانلود فوری یا زمان‌بندی انتخاب کنید. خط تیره یعنی اطلاعات فایل در دسترس نیست. پس از به‌روزرسانی افزونه، آن را Reload و صفحه‌های باز را تازه‌سازی کنید.
- روی لینک HTTP یا HTTPS راست‌کلیک کنید و **Download with Flux** را انتخاب کنید تا پنجرهٔ دانلود Flux باز شود. این گزینه برای لینک‌های بدون پسوند هم کار می‌کند.
- در **تنظیمات ← نوع فایل‌ها** می‌توانید پسوندهایی که از مرورگر به Flux منتقل می‌شوند را با ویرگول، فاصله یا خط جدید مشخص کنید (نقطهٔ اول اختیاری است؛ خالی گذاشتن فهرست دریافت خودکار فایل از مرورگر را غیرفعال می‌کند).
- دانلودهای پنجرهٔ ناشناس (Incognito/InPrivate)، دانلودهای سایر افزونه‌ها و لینک‌های `blob:`/`data:` در خود مرورگر باقی می‌مانند.

---

## ساخت از سورس و تولید نصاب Self-Contained

### پیش‌نیازهای توسعه
- ویندوز ۱۰ یا ۱۱ (۶۴ بیتی)
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (نسخهٔ `10.0.102` یا جدیدتر از شاخهٔ `10.0.x` مطابق [`global.json`](global.json))
- نصب Workload ویندوز MAUI:
  ```powershell
  dotnet workload install maui-windows
  ```
- **WiX Toolset v6** (فقط برای ساخت فایل نصاب `Flux-Installer.exe`):
  ```powershell
  dotnet tool install --global wix --version 6.0.2
  wix extension add -g WixToolset.UI.wixext/6.0.2
  wix extension add -g WixToolset.BootstrapperApplications.wixext/6.0.2
  ```

### اجرا در محیط توسعه
```powershell
./tools/Install-MediaTools.ps1
dotnet run --project src/DownloadManager.App -c Release
```

### ساخت نصاب تک‌فایل (Self-Contained)
```powershell
# برای افزایش نسخه Y بزنید. با Enter نسخهٔ فعلی حفظ می‌شود.
./Build-Installer.ps1

# یا ساخت بدون تغییر نسخه در فایل‌های csproj
./Build-Installer.ps1 -NoVersionBump
```

فایل نصاب نهایی در مسیر `Flux-Installer.exe` در ریشهٔ پروژه ساخته می‌شود.

---

## اجرای تست‌ها

```powershell
# بررسی تطابق کلیدهای ترجمهٔ فارسی/انگلیسی و نبود متن مستقیم در کد
python tools/verify_localization.py

# تست‌های افزونهٔ مرورگر و فیلتر پیش‌نمایش ویدیوها (Node.js)
node tests/browser-extension.test.cjs

# بیلد پل مرورگر و اجرای مجموعه تست‌های کامل هسته، پروکسی، دیتابیس، رسانه و پایداری
dotnet build src/DownloadManager.BrowserBridge/DownloadManager.BrowserBridge.csproj -c Release
dotnet build tests/DownloadManager.Core.Tests/DownloadManager.Core.Tests.csproj -c Release
dotnet run --project tests/DownloadManager.Core.Tests -c Release --no-build

# تست‌های استخراج YouTube و HLS (با fixture آفلاین)
dotnet run --project tests/DownloadManager.Core.Tests -c Release --no-build -- --youtube-only
```

گزینه‌های اختیاری:
- `--youtube-smoke`: تست آنلاین بررسی و دریافت ویدیو از یوتیوب (نیازمند دسترسی اینترنت به یوتیوب).
- `-- --serve`: راه‌اندازی سرور تست محلی برای آزمایش دستی رابط کاربری.

---

## ایجاد خودکار Release در GitHub

این مخزن دارای دو ورک‌فلوی GitHub Actions است:
- [`.github/workflows/ci.yml`](.github/workflows/ci.yml): اجرای خودکار بررسی ترجمه، تست‌های افزونه، تست‌های هسته/پروکسی/ذخیره‌سازی/رسانه/یوتیوب و بیلد اپلیکیشن روی هر push یا Pull Request به `main`.
- [`.github/workflows/release.yml`](.github/workflows/release.yml): ساخت خودکار نصاب و انتشار **GitHub Release** هنگام push کردن تگ `v*` (یا اجرای دستی از تب **Actions → Release → Run workflow**).

برای انتشار نسخهٔ جدید کافی است تگ بزنید و push کنید:
```powershell
git tag v1.0.0
git push origin v1.0.0
```

پس از پایان اجرا، فایل‌های زیر به‌صورت خودکار به Release اضافه می‌شوند:
- `Flux-Installer.exe` (نصاب Self-Contained ویندوز ۶۴ بیتی)
- `Flux-Installer.exe.sha256` (هش SHA-256 برای بررسی صحت فایل)
- `Flux-Browser-Extension-v<version>.zip` (بستهٔ آمادهٔ افزونهٔ مرورگر)

---

## ساختار پروژه

```text
.github/workflows/                 ورک‌فلوهای CI و انتشار خودکار Release
browser-extension/                 افزونهٔ MV3 برای Chrome و Edge (content.js و background.js)
docs/                              مستندات معماری و بنچمارک (performance-analysis.md)
installer/                         تنظیمات WiX v6 برای ساخت MSI و Bundle
src/
  DownloadManager.App/             اپلیکیشن ویندوز MAUI، سرویس System Tray و رابط Blazor Hybrid
  DownloadManager.BrowserBridge/   برنامهٔ پل Native Messaging بین مرورگر و Flux
  DownloadManager.Core/            موتور دانلود، لایهٔ SQLite/EF Core و استخراج‌کننده‌های YouTube/HLS/DASH
tests/
  DownloadManager.Core.Tests/      تست‌های یکپارچه HTTP/HTTPS/SOCKS5 و رسانه
  browser-extension.test.cjs       تست‌های افزونهٔ مرورگر با Node.js
tools/
  Install-MediaTools.ps1           دریافت باینری‌های FFmpeg و ffprobe در vendor/MediaTools/
  verify_localization.py           بررسی سلامت فایل‌های ترجمهٔ resx
Build-Installer.ps1                اسکریپت کامل بیلد Self-Contained و تولید نصاب WiX
```

---

## ابزارهای شخص ثالث

جزئیات لایسنس و منابع ابزارهای جانبی (**FFmpeg / ffprobe** با لایسنس GPL-3.0 از `BtbN/FFmpeg-Builds`، **Jint** با لایسنس BSD-2-Clause و **Acornima** با لایسنس BSD-3-Clause) در [`tools/MediaTools.NOTICE.txt`](tools/MediaTools.NOTICE.txt) و نتایج بررسی سرعت در [`docs/performance-analysis.md`](docs/performance-analysis.md) آمده است.
