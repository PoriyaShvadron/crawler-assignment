# תוכנית: Web Crawler מבוסס Jobs (מטלת בית, 4 שעות)

## Context

מטלת בית ל־Senior Software Engineer: מערכת crawl אסינכרונית עם API, Worker, RabbitMQ, SQL ו־React.
התקציב 4 שעות, ולכן התוכנית בנויה כך: **שלב יסוד קצר וסדרתי שמקפיא חוזים**, ואחריו **4 מסלולים בתיקיות נפרדות** שאפשר להריץ במקביל (כמה סשנים / אתה ואני) בלי התנגשויות.
סדר העדיפויות נגזר מהרובריקה: נכונות (30%) + ארכיטקטורה (25%) + robustness של ההודעות (15%) + SQL (15%) קודמים לעיצוב UI.

**סביבה שנבדקה:** .NET SDK 9.0.301 בלבד (אין 8), Docker 29, Compose v5, Node 22, git.
- הפרויקטים יכוונו ל־`net8.0` (דרישת המטלה). ה־SDK 9 בונה net8; להרצת טסטים מקומית נוסיף `<RollForward>Major</RollForward>` ב־`Directory.Build.props`. ב־Docker משתמשים ב־images של 8.0.
- סיכון: סינון רשת (NetFree) עלול לחסום NuGet / Docker Hub / npm. נבדק בדקות הראשונות של שלב 0 (`dotnet restore`, `docker pull postgres:16-alpine`, `npm create vite`).

**מיקום:** `C:\Users\Poriya Shvadron\crawler-assignment` (ריפו git חדש).

## החלטות מפתח

| נושא | החלטה | למה |
|---|---|---|
| Broker | RabbitMQ עם `RabbitMQ.Client` 7 ישיר (בלי MassTransit) | שליטה מפורשת ב־topology/retry/DLQ, קל להסביר בראיון |
| DB | PostgreSQL 16, EF Core 8 (מיפוי + migrations) ו־raw SQL ל־upserts | `ON CONFLICT DO NOTHING` הוא לב ה־idempotency |
| גרעיניות הודעה | **הודעה אחת לכל דף** (`CrawlPageTask`), לא לכל job | מדגים event-driven אמיתי, מקביליות, retry ברמת דף |
| Persistence | Worker כותב, API קורא; שניהם דרך `Crawler.Infrastructure` | פשוט, בלי שכבת events חזרה ל־API |
| מה נסרק | רק קישורים פנימיים (אותו host, התעלמות מ־`www.`); חיצוניים נשמרים כ־edges ונספרים ב־ratio | הנחה מתועדת ב־README |
| Ratio | על קישורי http(s) ייחודיים אחרי נרמול; 0 קישורים → 0 | מתועד |
| Frontend | Vite + React + TS, react-router, TanStack Query (polling) | מינימום קוד למצבי loading/error |
| Logs | JSON console מובנה + scopes (`JobId`, `PageId`, `CorrelationId`) | בלי תלות נוספת |

## מבנה הריפו

```
crawler-assignment/
  Crawler.sln  Directory.Build.props  docker-compose.yml  README.md
  .github/workflows/ci.yml
  src/
    Crawler.Domain/          # ללא תלויות: entities, enums, UrlNormalizer, DomainLinkRatio
    Crawler.Infrastructure/  # EF DbContext+migrations, CrawlStore (SQL), RabbitMQ topology/publisher, CrawlPageTask
    Crawler.Api/             # Minimal API: jobs endpoints, health, Dockerfile
    Crawler.Worker/          # consumer, PageFetcher, HtmlLinkExtractor, PageTaskHandler, health, Dockerfile
  tests/Crawler.Tests/       # xUnit: unit + integration (Testcontainers + HTML fixtures)
  web/                       # React app + Dockerfile (nginx, proxy ל־/api)
```

## מודל SQL

```sql
jobs(id uuid PK, input_url text, start_host text, max_depth int, max_pages int,
     status text, failure_reason text NULL,
     created_at, started_at NULL, completed_at NULL,
     pages_total int, pages_processed int)          -- מונים מנורמלים להיסטוריה/progress
  INDEX (created_at DESC, id)                        -- היסטוריה

pages(id uuid PK, job_id FK, url text, normalized_url text, depth int,
      parent_page_id uuid NULL,                      -- המגלה הראשון => עץ אמיתי
      status text,  -- Queued | Crawled | Failed | Skipped(non-HTML)
      http_status int NULL, error text NULL,
      total_links int, internal_links int, domain_link_ratio numeric(5,4), crawled_at NULL)
  UNIQUE (job_id, normalized_url)                    -- dedup בתוך job

edges(job_id, from_page_id FK, target_url text, is_internal bool, to_page_id uuid NULL)
  PK (from_page_id, target_url)                      -- כל הקישורים היוצאים, גרף מלא
  INDEX (job_id)
```
- העץ ל־UI נבנה מ־`pages.parent_page_id` (שאילתה אחת לפי `job_id`, עד 200 שורות, הרכבה בזיכרון). `edges` מחזיק את הגרף המלא + רשימת outgoing links לכל דף.
- היסטוריה: offset paging (`page`,`pageSize`) ממוין `created_at DESC`; keyset מתועד כשיפור.

## חוזים קפואים (נקבעים בשלב 0)

**הודעה** (JSON, persistent, `message_id` = `pageId`, header `x-attempt`):
```json
{ "schemaVersion": 1, "jobId": "guid", "pageId": "guid", "url": "https://...", "depth": 0, "correlationId": "guid" }
```

**RabbitMQ topology** (מוכרז ב־`Infrastructure/Messaging/RabbitTopology.cs`, ע"י API וגם Worker):
- exchange `crawl` (direct) → queue `crawl.page-tasks` (durable, DLX=`crawl.dlx`)
- queue `crawl.page-tasks.retry` (TTL 10s, dead-letter חזרה ל־`crawl`) — השהיית retry
- exchange `crawl.dlx` → queue `crawl.page-tasks.dlq`

**REST API:**
- `POST /api/jobs` `{url, maxDepth?=2}` → `202 {jobId}` (ולידציה: http/https מוחלט, depth 0..5)
- `GET /api/jobs/{id}` → status, timestamps, failureReason, `pagesTotal`, `pagesProcessed`
- `GET /api/jobs/{id}/tree` → `{ root: { pageId,url,depth,status,domainLinkRatio,totalLinks,internalLinks,children[] } }`
- `GET /api/jobs/{id}/pages/{pageId}/links` → outgoing links (lazy)
- `GET /api/jobs?page=1&pageSize=20` → `{ items[], total }`
- `POST /api/jobs/{id}/cancel` → 202 / 409 אם סופי
- `GET /health/live`, `GET /health/ready` (DB + RabbitMQ) — ב־API וב־Worker

## אלגוריתם ה־Worker (הלב של המטלה)

`PageTaskHandler.Handle(CrawlPageTask)`:
1. טען job + page. job סופי (Canceled/Failed/Completed) → ack ויציאה. `Pending` → `Running` (`UPDATE ... WHERE status='Pending'`).
2. **page כבר לא `Queued`** (redelivery) → פרסם מחדש tasks לילדים שעדיין `Queued` (שחזור אחרי קריסה בין commit ל־publish) → ack.
3. Fetch מחוץ לטרנזקציה: `HttpClient` + `Microsoft.Extensions.Http.Resilience` (timeout 10s לניסיון, 3 retries אקספוננציאליים על 5xx/408/429/שגיאות רשת), הגבלת גודל 2MB, `Content-Type: text/html` בלבד (אחרת `Skipped`).
4. Parse (AngleSharp): `a[href]`, כיבוד `<base href>`, נרמול, סינון schemes, dedup → links + ratio.
5. **טרנזקציה אחת**, `SELECT job FOR UPDATE`:
   - `UPDATE pages SET status=..., metrics WHERE id=@id AND status='Queued'` — אם 0 שורות, מישהו אחר סיים: rollback ו־ack.
   - `INSERT edges ... ON CONFLICT DO NOTHING`
   - אם `depth < max_depth`: `INSERT pages (ילדים פנימיים) ... ON CONFLICT (job_id, normalized_url) DO NOTHING RETURNING`, מוגבל ל־`max_pages - pages_total`
   - עדכון `pages_total`, `pages_processed`; אם שווים → `Completed`. כשל בדף השורש → job `Failed` עם סיבה.
6. אחרי commit: publish ילדים חדשים עם publisher confirms → ack.

**Idempotency:** unique keys + `ON CONFLICT DO NOTHING` + מעבר סטטוס מותנה (`WHERE status='Queued'`) ששומר על המונים. מסירה כפולה, גם במקביל, לא יוצרת שורות כפולות ולא סופרת פעמיים.

**Retry / DLQ ברמת ההודעה:**
- כשל fetch של דף (אחרי retries של HTTP) = תוצאה עסקית: page `Failed`, ack. לא retry להודעה.
- Transient (DB/broker לא זמין, timeout של SQL) → republish ל־retry queue עם `x-attempt+1`; אחרי 5 ניסיונות → DLQ.
- Poison (JSON לא תקין, `schemaVersion` לא מוכר, job/page לא קיימים) → `nack(requeue:false)` ישר ל־DLQ.
- `prefetch=8`, manual ack.

**API – יצירת job:** טרנזקציה: job + root page (`Queued`, depth 0), ואז publish. כשל publish → job `Failed` + 503 (outbox מתועד כצעד הבא).

## לוח זמנים ומסלולים מקבילים

### שלב 0 — יסוד (0:00–0:30, סדרתי, סשן אחד)
1. `git init`, solution, 5 פרויקטים, `Directory.Build.props`, בדיקת רשת (NuGet/Docker/npm).
2. `Crawler.Domain`: entities, enums, חתימות `UrlNormalizer.TryNormalize(baseUri, href, out string)` ו־`DomainLinkRatio.Calculate(links, startHost)`.
3. `Crawler.Infrastructure`: `CrawlerDbContext` + migration ראשון, `CrawlPageTask`, `RabbitTopology`, `IPageTaskPublisher`, `AddCrawlerInfrastructure()`.
4. `docker-compose.yml` עם postgres + rabbitmq (management) + healthchecks.
5. commit `foundation` — מכאן החוזים קפואים; שינוי חוזה = הודעה לכל המסלולים.

### שלב 1 — מסלולים מקבילים (0:30–2:45)
כל מסלול נוגע רק בתיקייה שלו. מומלץ `git worktree` לכל מסלול (ענפים `track/a..d`), או עבודה באותו עץ עם commits לפי תיקייה.

| מסלול | תיקייה | תוכן | Done כאשר |
|---|---|---|---|
| **A – API** | `src/Crawler.Api` | endpoints, ולידציה, `JobQueries` (עץ, היסטוריה), publish, ProblemDetails, health, CORS, migrate on startup, Dockerfile | `POST` יוצר job ורואים הודעה בתור; `GET` מחזירים נתונים |
| **B – Worker** (קריטי) | `src/Crawler.Worker` + `Infrastructure/Persistence/CrawlStore.cs` | consumer + retry/DLQ, `PageFetcher`, `HtmlLinkExtractor`, `PageTaskHandler`, health, Dockerfile | job על אתר אמיתי מגיע ל־`Completed` |
| **C – Frontend** | `web/` | 3 מסכים, `api.ts`, polling כל 1.5s עד סטטוס סופי, progress bar, tree מתקפל עם ratio, מצבי loading/error, cancel, Dockerfile+nginx | עובד מול API (או מול mock לפי החוזה עד ש־A מוכן) |
| **D – Domain + Tests + CI** | `src/Crawler.Domain`, `tests/`, `.github/` | מימוש `UrlNormalizer` + `DomainLinkRatio`, unit tests, integration test, `ci.yml` (build+test, npm build) | `dotnet test` ירוק |

הצעת חלוקה: אני על **B** (הכי מסוכן), סשן שני על **A+D**, שלישי/אתה על **C**. מסלול D צריך לסיים את `UrlNormalizer` בתוך ~30 דקות כי B תלוי בו.

**בדיקות (D):**
- `UrlNormalizer`: יחסי (`../a`, `/a`, `?q=`), fragment נזרק, `#` בלבד, lowercase ל־scheme/host, פורט ברירת מחדל, path ריק → `/`, דחיית `mailto:`/`tel:`/`javascript:`, href פגום.
- `DomainLinkRatio`: אפס קישורים → 0, מעורב, הכל פנימי, `www.`, subdomain נחשב חיצוני.
- Integration: Postgres ב־Testcontainers + `HttpMessageHandler` מזויף שמגיש `tests/Fixtures/site/*.html` + publisher בזיכרון שמזין חזרה את ה־handler. מוודא: עץ, ratios, עומק, dedup, **ושעיבוד אותה הודעה פעמיים לא משנה ספירת שורות/מונים**. (אם Testcontainers נחסם ברשת — fallback ל־Postgres מה־compose דרך connection string מ־env.)

### שלב 2 — אינטגרציה (2:45–3:30)
מיזוג, השלמת `docker-compose.yml` (api, worker, web), `docker compose up --build`, תיקוני e2e.

### שלב 3 — README וסיכום (3:30–4:00)
README: הרצה, ארכיטקטורה (דיאגרמת mermaid), message schema, idempotency, retry/transient, DLQ, מודל SQL ואינדקסים, הנחות, מה נבנה קודם ולמה, מה נחתך, מה הלאה. + סיכום קצר להגשה.

## מה נחתך במודע (ל־README)
Transactional outbox; reaper ל־jobs תקועים; SSE/SignalR; robots.txt ו־rate limiting לכל host; הגנת SSRF (חסימת IP פרטיים); רינדור JavaScript; auth; keyset pagination; OpenTelemetry/metrics; ביטול שעוצר בקשות HTTP שכבר רצות.

**סדר חיתוך אם נגמר הזמן:** links endpoint → cancel → CI → Testcontainers (להשאיר integration מול fake store) → web ב־compose (להריץ `npm run dev`).

## Verification
1. `dotnet build` + `dotnet test` — unit + integration ירוקים.
2. `docker compose up --build` → כל השירותים healthy; `curl localhost:8080/health/ready` ו־worker `:8081/health/ready`.
3. UI ב־`http://localhost:3000`: להתחיל crawl על `https://example.com` ועל אתר עם קישורים רבים (depth 2) → progress מתעדכן → `Completed` → עץ עם ratios → מופיע בהיסטוריה.
4. Idempotency: לפרסם ידנית הודעה כפולה דרך RabbitMQ management (`:15672`) → `SELECT count(*)` על pages/edges לא משתנה.
5. DLQ: לפרסם JSON שבור → מופיע ב־`crawl.page-tasks.dlq`.
6. Retry: `docker compose stop postgres` באמצע job → הודעות עוברות ל־retry queue; אחרי `start` ה־job מסתיים.
7. Cancel באמצע ריצה → סטטוס `Canceled`, התור מתרוקן בלי עיבוד.
