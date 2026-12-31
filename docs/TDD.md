# سند طراحی فنی: Quantitative Research Platform با Multi-Agent LLM

**نسخه:** 0.1 (پیش‌نویس) · **تاریخ:** December 31, 2026

<aside>
⚠️

این یک پلتفرم پژوهشی است و سودآوری آن فرض نشده است. عددهای آستانه، ریسک و هزینه در این سند پیشنهاد اولیه‌اند و باید پیش از شروع آزمایش تأیید و تثبیت شوند.

</aside>

## ۱. هدف و محدوده

**پرسش پژوهش:** آیا افزودن TradingAgents به یک استراتژی کمی، پس از کسر هزینه‌ها، نتیجه‌ی تعدیل‌شده با ریسک را بهتر می‌کند؟

**در محدوده‌ی MVP**

- تایم‌فریم Daily و سبک Swing Trading
- دارایی اصلی SPY، به‌همراه چند ETF کم‌همبسته برای افزایش تعداد نمونه (پیشنهاد: TLT، GLD، EFA)
- فقط Long/Flat و معامله‌ی آزمایشی

**خارج از محدوده**

- پول واقعی، اهرم، فروش استقراضی و معاملات درون‌روزی
- تغییر خودکار استراتژی بر اساس سود و زیان اخیر

## ۲. معماری

```mermaid
flowchart TD
    MD[Market Data] --> DP[Point-in-Time Data Processing]
    DP --> QS[Quantitative Strategy]
    DP --> TA[TradingAgents]
    QS --> SA[Signal Aggregator]
    TA --> SA
    SA --> PC[Portfolio Construction]
    PC --> RE[Risk Engine]
    RE -->|Approved| EX[Execution Engine]
    RE -->|Rejected| LOG[Decision Log]
    EX --> BR[Simulated Broker]
    BR --> PM[Portfolio Monitoring]
    PM --> PE[Performance Evaluation]
    KS[Kill Switch] --> RE
    KS --> EX
    OV[Offline Strategy Validation] -.release.-> QS
```

- Risk Engine آخرین کنترل پیش از هر سفارش است و حق رد دارد.
- Offline Validation در چرخه‌ی انتشار است، نه در مسیر زنده.

**فناوری پیشنهادی**

- هسته (Domain، Risk، Portfolio، Execution): .NET و [ASP.NET](http://ASP.NET) Core با Clean Architecture
- TradingAgents و مدل XGBoost: سرویس‌های جدای Python
- ذخیره‌سازی MVP: SQLite، با دسترسی از پشت Repository

## ۳. زمان‌بندی تصمیم

1. پس از بسته‌شدن بازار، داده تا لحظه‌ی `as_of` منجمد می‌شود.
2. مدل کمی و TradingAgents مستقل از هم اجرا می‌شوند.
3. تصمیم ترکیبی ساخته و از Risk Engine عبور می‌کند.
4. سفارش در بازگشایی روز بعد شبیه‌سازی می‌شود.

## ۴. قرارداد خروجی کامپوننت‌ها

### QuantSignal

```json
{"run_id":"uuid","symbol":"SPY","as_of":"ISO-8601","action":"LONG|FLAT","score":0.0,"horizon_days":5,"strategy_version":"string"}
```

### LlmAssessment

```json
{"run_id":"uuid","symbol":"SPY","as_of":"ISO-8601","stance":"SUPPORT|CAUTION|OPPOSE","reasons":["string"],"source_ids":["string"],"model":"string","prompt_version":"string","cost_usd":0.0,"status":"OK|TIMEOUT|INVALID"}
```

### TradeIntent

```json
{"intent_id":"uuid","run_id":"uuid","symbol":"SPY","target_weight":0.0,"reason":"string"}
```

### RiskDecision

```json
{"intent_id":"uuid","approved":true,"approved_weight":0.0,"violated_rules":[]}
```

## ۵. سیاست ترکیب سیگنال

در نسخه‌ی اول، LLM فقط می‌تواند ورود یا افزایش موقعیت را رد یا کوچک کند. معامله‌ی جدید نمی‌سازد و مانع خروج یا کاهش ریسک نمی‌شود.

| خروجی LLM | ضریب ورود پیشنهادی مدل کمی |
| --- | --- |
| SUPPORT | 1.0 |
| CAUTION | 0.5 |
| OPPOSE | 0.0 |
| TIMEOUT یا INVALID | 0.0 برای ورود جدید، با ثبت خطا |

در TradingAgents تحلیلگر تکنیکال خاموش می‌شود تا داده‌ی مدل کمی دوباره شمرده نشود. تحلیل بنیادی شرکت برای ETF کاربرد مستقیم ندارد، پس تمرکز بر خبر و اقتصاد کلان است.

## ۶. مدل داده

| موجودیت | فیلدهای اصلی |
| --- | --- |
| MarketBar | symbol, date, OHLCV, adjusted_close, available_at, source |
| NewsItem | id, published_at, available_at, source, content_hash |
| DecisionRun | run_id, as_of, code_version, config_version, portfolio_snapshot |
| Signal | run_id, type, payload, version, cost |
| RiskDecision | intent_id, approved, violated_rules |
| Order / Fill | idempotency_key, intent_id, status, expected_price, fill_price, fee |
| Position | symbol, quantity, average_price |
| Outcome | run_id, symbol, return_1d, return_5d, return_20d |

رکوردهای تصمیم Append-only هستند. خروجی خام LLM نیز ذخیره می‌شود، چون اجرای دوباره لزوماً همان پاسخ را نمی‌دهد. نتیجه‌ی تصمیم‌های ردشده هم ثبت می‌شود. از آنجا که `market_bars` فقط‌افزودنی است (ویرایش و حذف با تریگر SQLite مسدود است)، مانیفست هر `DecisionRun` برای قیمت‌ها به‌صورت **واترمارک فشرده + هش** (`as_of`، `max_bar_ingested_at`، `bar_count`، `manifest_sha256` و فیلترهای اختیاری دامنه) ذخیره می‌شود و با شرط `available_at <= as_of AND ingested_at <= max_bar_ingested_at` بازسازی می‌گردد؛ برای `news_items` همچنان فهرست کامل کلیدها و هش محتوا نگهداری می‌شود.

## ۷. قواعد ریسک (پیشنهاد اولیه)

| قاعده | مقدار |
| --- | --- |
| حداکثر وزن هر ETF | ۳۰٪ |
| حداکثر Exposure کل | ۱۰۰٪ |
| ریسک هر معامله تا حد خروج | ۱٪ سرمایه |
| هشدار و توقف ورود جدید در Drawdown | ۱۰٪ |
| Kill Switch در Drawdown | ۱۵٪ |
| داده‌ی ناقص یا قدیمی | توقف ورود |

**Kill Switch** علاوه بر Drawdown، با مغایرت موقعیت‌ها، خطای پیاپی اجرا یا دستور دستی فعال می‌شود. فعال‌سازی دوباره فقط دستی است. سیاست بستن موقعیت‌های باز باید جداگانه تعیین شود.

## ۸. خرابی و امنیت

- سفارش‌ها Idempotency Key دارند تا تلاش مجدد سفارش تکراری نسازد.
- وضعیت سیستم و کارگزار پیش از هر اجرا تطبیق داده می‌شود.
- متن خبر و شبکه‌های اجتماعی داده‌ی غیرقابل‌اعتماد است و LLM هیچ دسترسی مستقیمی به اجرای سفارش ندارد.
- کلیدهای API خارج از کد و لاگ نگهداری می‌شوند.
- برای هزینه‌ی LLM سقف روزانه و ماهانه تعریف می‌شود.

## ۹. طرح آزمایش

| بازو | توضیح |
| --- | --- |
| A0 | Buy & Hold (SPY و سبد هم‌وزن) |
| A1 | قانون ساده‌ی Momentum |
| A2 | XGBoost |
| A3 | فقط TradingAgents (آزمایشی و جدا) |
| A4 | بهترین مدل کمی به‌همراه TradingAgents |
- XGBoost با Walk-forward، Purging و Embargo ارزیابی می‌شود.
- بک‌تست تاریخی LLM به‌دلیل احتمال Look-ahead فقط برای تست فنی است. شواهد اصلی از داده‌ی رو به جلو می‌آید.
- همه‌ی بازوها هزینه، لغزش قیمت و زمان‌بندی یکسان دارند. هزینه‌ی API در بازوهای LLM کم می‌شود.

**معیارها:** بازده خالص، Sharpe، Max Drawdown، Turnover، هزینه، دقت سیگنال در ۱، ۵ و ۲۰ روز، و مقایسه‌ی نتیجه‌ی معاملات ردشده با پذیرفته‌شده توسط LLM.

## ۱۰. مراحل و معیار عبور

| مرحله | خروجی | معیار عبور |
| --- | --- | --- |
| M0 | دریافت داده‌ی Point-in-Time و Decision Log | هر تصمیم قابل بازسازی باشد |
| M1 | Backtester و بازوهای A0 تا A2 | تست Look-ahead پاس شود و XGBoost با A1 مقایسه شود |
| M2 | Risk، Execution و Broker شبیه‌سازی‌شده | تست همه‌ی قواعد و سناریوهای خرابی پاس شود |
| M3 | اتصال TradingAgents و ثبت رو به جلو | خروجی معتبر و هزینه در سقف باشد |
| M4 | حداقل ۶ ماه معامله‌ی آزمایشی | گزارش مقایسه‌ای طبق بخش ۹ |

ثبت خروجی TradingAgents بهتر است هرچه زودتر، حتی پیش از تکمیل M2، شروع شود.

**معیار حذف LLM:** اگر پس از دوره‌ی آزمایشی (حداقل ۶ ماه تقویمی و ۳۰ ورود مشمول فیلتر LLM)، A4 پس از همه‌ی هزینه‌ها از مدل کمی تنها بهتر نباشد، یا معاملات ردشده بدتر از معاملات پذیرفته‌شده نباشند، LLM حذف می‌شود. اگر نتیجه از نظر آماری مبهم باشد، آزمایش تمدید می‌شود و پول واقعی وارد نمی‌شود. رسیدن به آستانه‌ی ۶ ماه / ۳۰ ورود و کسب برچسب `KEEP` **از نظر آماری قطعی نیست** و فقط ادامه‌ی پژوهش روی معامله‌ی کاغذی را توجیه می‌کند، نه ورود پول واقعی را.

## ۱۱. پرسش‌های باز

- [x]  منبع داده‌ی قیمت تاریخی حل شد: **Tiingo EOD REST API** (داده روزانه خام و `adjClose` از ۲۰۱۵ تا اکنون برای `SPY`، `TLT`، `GLD` و `EFA`؛ صرفاً برای پژوهش داخلی). منبع خبر point-in-time همچنان باز است.
- [ ]  کدام LLM قابل دسترس است و بودجه‌ی ماهانه چقدر است؟
- [ ]  مسیر اجرای واقعی چیست؟ تحریم صرافی‌ها و محدودیت‌های صادرکننده‌ی توکن باید پیش از هر پول واقعی بررسی شود.
- [ ]  سهام توکن‌شده با سهم و ETF اصلی چقدر اختلاف قیمت دارد و کدام نمادها موجودند؟
- [ ]  فهرست نهایی ETFها و آستانه‌های ریسک تأیید شود.

## ۱۲. رابط MCP

پلتفرم یک MCP Server با .NET دارد که برای Antigravity و سایر کلاینت‌ها رابط پژوهش و مشاهده است. هسته مستقل از IDE اجرا می‌شود و تصمیم‌گیری زمان‌بندی‌شده و Kill Switch به آن وابسته نیستند.

| ابزار | کار |
| --- | --- |
| run_backtest | اجرای بک‌تست با نسخه‌ی مشخص استراتژی |
| compare_experiments | مقایسه‌ی بازوهای آزمایش |
| get_quant_signal | دریافت سیگنال کمی |
| run_llm_assessment | اجرای ارزیابی TradingAgents با سقف هزینه |
| get_portfolio | وضعیت پرتفوی شبیه‌سازی‌شده |
| get_decision_log | خواندن تاریخچه‌ی تصمیم‌ها |
- ابزاری برای ثبت سفارش، تغییر قواعد ریسک یا غیرفعال کردن Kill Switch ارائه نمی‌شود.
- اتصال محلی با stdio است و لاگ‌ها به stderr می‌روند.
- بسته‌بندی به‌صورت پلاگین Antigravity پس از آزمایش اتصال مستقیم انجام می‌شود.
