# Plan: Job-based Web Crawler (home assignment, 4 hours)

> This is the plan written before implementation, kept as a record of the original decisions.
> **The [README](../README.md) describes the system as built.** Where the two differ, the README is right:
>
> - `edges` has no `to_page_id` column.
> - **Transactional outbox instead of "commit, then publish".** Tasks are written to `outbox_messages` in the same
>   transaction as the job / page result and published by a relay in the worker. This replaces the recovery in
>   step 2 of the worker flow (re-publishing queued children on redelivery) and the "publish failure → job `Failed`
>   + 503" path at job creation. The API no longer talks to RabbitMQ at all.
> - The retry delay is a per-message expiration on `crawl.page-tasks.delay` (routing key `page-task.delay`), not a
>   queue TTL on `crawl.page-tasks.retry`, so changing the delay cannot conflict with the queue on the broker.
> - Pages have a fifth status, `Canceled`, set on pages still waiting when their job is canceled.
> - Items listed under "cut" below that were implemented afterwards: the outbox, a reaper for stalled jobs
>   (plus recording dead-lettered pages as `Failed`), SSRF protection, and container health checks.

## Context

Home assignment for a Senior Software Engineer role: an asynchronous crawl system with an API, a Worker, RabbitMQ, SQL and React.
The budget is 4 hours, so the plan is: **a short, sequential foundation phase that freezes the contracts**, followed by **4 tracks in separate folders** that can run in parallel (several sessions / two people) without conflicts.
Priorities follow the rubric: correctness (30%) + architecture (25%) + messaging robustness (15%) + SQL (15%) come before UI polish.

**Environment checked:** .NET SDK 9.0.301 only (no 8), Docker 29, Compose v5, Node 22, git.
- Projects target `net8.0` (assignment requirement). SDK 9 builds net8; to run tests locally add `<RollForward>Major</RollForward>` in `Directory.Build.props`. Docker uses the 8.0 images.
- Risk: network filtering may block NuGet / Docker Hub / npm. Checked in the first minutes of phase 0 (`dotnet restore`, `docker pull postgres:16-alpine`, `npm create vite`).

**Location:** `crawler-assignment` (new git repo).

## Key decisions

| Topic | Decision | Why |
|---|---|---|
| Broker | RabbitMQ with raw `RabbitMQ.Client` 7 (no MassTransit) | Explicit control over topology / retry / DLQ, easy to explain |
| DB | PostgreSQL 16, EF Core 8 (mapping + migrations) and raw SQL for upserts | `ON CONFLICT DO NOTHING` is the heart of idempotency |
| Message granularity | **One message per page** (`CrawlPageTask`), not per job | Real event-driven design, parallelism, per-page retry |
| Persistence | Worker writes, API reads; both through `Crawler.Infrastructure` | Simple, no event layer back to the API |
| What is crawled | Internal links only (same host, ignoring `www.`); external links are stored as edges and counted in the ratio | Assumption documented in the README |
| Ratio | Over distinct http(s) links after normalization; 0 links → 0 | Documented |
| Frontend | Vite + React + TS, react-router, TanStack Query (polling) | Minimal code for loading / error states |
| Logs | Built-in JSON console + scopes (`JobId`, `PageId`, `CorrelationId`) | No extra dependency |

## Repository layout

```
crawler-assignment/
  Crawler.sln  Directory.Build.props  docker-compose.yml  README.md
  .github/workflows/ci.yml
  src/
    Crawler.Domain/          # no dependencies: entities, enums, UrlNormalizer, DomainLinkRatio
    Crawler.Infrastructure/  # EF DbContext + migrations, CrawlStore (SQL), RabbitMQ topology/publisher, CrawlPageTask
    Crawler.Api/             # Minimal API: jobs endpoints, health, Dockerfile
    Crawler.Worker/          # consumer, PageFetcher, HtmlLinkExtractor, PageTaskHandler, health, Dockerfile
  tests/Crawler.Tests/       # xUnit: unit + integration (Testcontainers + HTML fixtures)
  web/                       # React app + Dockerfile (nginx, proxy to /api)
```

## SQL model

```sql
jobs(id uuid PK, input_url text, start_host text, max_depth int, max_pages int,
     status text, failure_reason text NULL,
     created_at, started_at NULL, completed_at NULL,
     pages_total int, pages_processed int)          -- denormalized counters for history / progress
  INDEX (created_at DESC, id)                        -- history

pages(id uuid PK, job_id FK, url text, normalized_url text, depth int,
      parent_page_id uuid NULL,                      -- first discoverer => a real tree
      status text,  -- Queued | Crawled | Failed | Skipped(non-HTML)
      http_status int NULL, error text NULL,
      total_links int, internal_links int, domain_link_ratio numeric(5,4), crawled_at NULL)
  UNIQUE (job_id, normalized_url)                    -- de-dup within a job

edges(job_id, from_page_id FK, target_url text, is_internal bool, to_page_id uuid NULL)
  PK (from_page_id, target_url)                      -- all outgoing links, full graph
  INDEX (job_id)
```
- The UI tree is built from `pages.parent_page_id` (one query by `job_id`, up to 200 rows, assembled in memory). `edges` holds the full graph and each page's outgoing links.
- History: offset paging (`page`, `pageSize`) ordered by `created_at DESC`; keyset paging documented as an improvement.

## Frozen contracts (set in phase 0)

**Message** (JSON, persistent, `message_id` = `pageId`, header `x-attempt`):
```json
{ "schemaVersion": 1, "jobId": "guid", "pageId": "guid", "url": "https://...", "depth": 0, "correlationId": "guid" }
```

**RabbitMQ topology** (declared in `Infrastructure/Messaging/RabbitTopology.cs`, by both API and Worker):
- exchange `crawl` (direct) → queue `crawl.page-tasks` (durable, DLX = `crawl.dlx`)
- queue `crawl.page-tasks.retry` (TTL 10s, dead-letters back to `crawl`) — retry delay
- exchange `crawl.dlx` → queue `crawl.page-tasks.dlq`

**REST API:**
- `POST /api/jobs` `{url, maxDepth?=2}` → `202 {jobId}` (validation: absolute http/https, depth 0..5)
- `GET /api/jobs/{id}` → status, timestamps, failureReason, `pagesTotal`, `pagesProcessed`
- `GET /api/jobs/{id}/tree` → `{ root: { pageId,url,depth,status,domainLinkRatio,totalLinks,internalLinks,children[] } }`
- `GET /api/jobs/{id}/pages/{pageId}/links` → outgoing links (lazy)
- `GET /api/jobs?page=1&pageSize=20` → `{ items[], total }`
- `POST /api/jobs/{id}/cancel` → 202 / 409 if already finished
- `GET /health/live`, `GET /health/ready` (DB + RabbitMQ) — on both API and Worker

## Worker algorithm (the core of the assignment)

`PageTaskHandler.Handle(CrawlPageTask)`:
1. Load job + page. Terminal job (Canceled / Failed / Completed) → ack and return. `Pending` → `Running` (`UPDATE ... WHERE status='Pending'`).
2. **Page is no longer `Queued`** (redelivery) → re-publish tasks for children that are still `Queued` (recovery after a crash between commit and publish) → ack.
3. Fetch outside the transaction: `HttpClient` + `Microsoft.Extensions.Http.Resilience` (10s timeout per attempt, 3 exponential retries on 5xx / 408 / 429 / network errors), 2MB size cap, `Content-Type: text/html` only (otherwise `Skipped`).
4. Parse (AngleSharp): `a[href]`, honour `<base href>`, normalize, filter schemes, de-dup → links + ratio.
5. **One transaction**, `SELECT job FOR UPDATE`:
   - `UPDATE pages SET status=..., metrics WHERE id=@id AND status='Queued'` — 0 rows means someone else finished it: rollback and ack.
   - `INSERT edges ... ON CONFLICT DO NOTHING`
   - if `depth < max_depth`: `INSERT pages (internal children) ... ON CONFLICT (job_id, normalized_url) DO NOTHING RETURNING`, limited to `max_pages - pages_total`
   - update `pages_total`, `pages_processed`; when equal → `Completed`. Failure of the root page → job `Failed` with a reason.
6. After commit: publish the new children with publisher confirms → ack.

**Idempotency:** unique keys + `ON CONFLICT DO NOTHING` + a guarded status transition (`WHERE status='Queued'`) that protects the counters. Duplicate delivery, even concurrent, creates no duplicate rows and does not count twice.

**Retry / DLQ at the message level:**
- A page fetch failure (after the HTTP retries) is a business outcome: page `Failed`, ack. No message retry.
- Transient (DB / broker unavailable, SQL timeout) → re-publish to the retry queue with `x-attempt+1`; after 5 attempts → DLQ.
- Poison (invalid JSON, unknown `schemaVersion`, job / page does not exist) → `nack(requeue:false)` straight to the DLQ.
- `prefetch=8`, manual ack.

**API – creating a job:** transaction: job + root page (`Queued`, depth 0), then publish. Publish failure → job `Failed` + 503 (outbox documented as the next step).

## Schedule and parallel tracks

### Phase 0 — foundation (0:00–0:30, sequential, one session)
1. `git init`, solution, 5 projects, `Directory.Build.props`, network check (NuGet / Docker / npm).
2. `Crawler.Domain`: entities, enums, signatures of `UrlNormalizer.TryNormalize(baseUri, href, out string)` and `DomainLinkRatio.Calculate(links, startHost)`.
3. `Crawler.Infrastructure`: `CrawlerDbContext` + first migration, `CrawlPageTask`, `RabbitTopology`, `IPageTaskPublisher`, `AddCrawlerInfrastructure()`.
4. `docker-compose.yml` with postgres + rabbitmq (management) + healthchecks.
5. Commit `foundation` — contracts are frozen from here; a contract change is announced to all tracks.

### Phase 1 — parallel tracks (0:30–2:45)
Each track touches only its own folder. A `git worktree` per track is recommended (branches `track/a..d`), or work in one tree with per-folder commits.

| Track | Folder | Content | Done when |
|---|---|---|---|
| **A – API** | `src/Crawler.Api` | endpoints, validation, `JobQueries` (tree, history), publish, ProblemDetails, health, CORS, migrate on startup, Dockerfile | `POST` creates a job and a message appears in the queue; `GET`s return data |
| **B – Worker** (critical) | `src/Crawler.Worker` + `Infrastructure/Persistence/CrawlStore.cs` | consumer + retry / DLQ, `PageFetcher`, `HtmlLinkExtractor`, `PageTaskHandler`, health, Dockerfile | a job on a real site reaches `Completed` |
| **C – Frontend** | `web/` | 3 screens, `api.ts`, polling every 1.5s until a terminal status, progress bar, collapsible tree with ratio, loading / error states, cancel, Dockerfile + nginx | works against the API (or a mock of the contract until A is ready) |
| **D – Domain + Tests + CI** | `src/Crawler.Domain`, `tests/`, `.github/` | implement `UrlNormalizer` + `DomainLinkRatio`, unit tests, integration test, `ci.yml` (build + test, npm build) | `dotnet test` is green |

Suggested split: one session on **B** (highest risk), a second on **A+D**, a third on **C**. Track D should finish `UrlNormalizer` within ~30 minutes because B depends on it.

**Tests (D):**
- `UrlNormalizer`: relative (`../a`, `/a`, `?q=`), fragment dropped, bare `#`, lower-case scheme / host, default port, empty path → `/`, reject `mailto:` / `tel:` / `javascript:`, malformed href.
- `DomainLinkRatio`: zero links → 0, mixed, all internal, `www.`, subdomain counts as external.
- Integration: PostgreSQL in Testcontainers + a fake `HttpMessageHandler` serving `tests/Fixtures/site/*.html` + an in-memory publisher feeding the handler. Verifies: tree, ratios, depth, de-dup, **and that processing the same message twice does not change row counts or counters**. (If Testcontainers is blocked by the network — fall back to the Compose PostgreSQL through a connection string from the environment.)

### Phase 2 — integration (2:45–3:30)
Merge, complete `docker-compose.yml` (api, worker, web), `docker compose up --build`, end-to-end fixes.

### Phase 3 — README and summary (3:30–4:00)
README: how to run, architecture (mermaid diagram), message schema, idempotency, retry / transient, DLQ, SQL model and indexes, assumptions, what was built first and why, what was cut, what is next. Plus a short submission summary.

## Deliberately cut (for the README)
Transactional outbox; reaper for stuck jobs; SSE / SignalR; robots.txt and per-host rate limiting; SSRF protection (blocking private IPs); JavaScript rendering; auth; keyset pagination; OpenTelemetry / metrics; a cancel that aborts HTTP requests already in flight.

**Cut order if time runs out:** links endpoint → cancel → CI → Testcontainers (keep integration against a fake store) → web in Compose (run `npm run dev` instead).

## Verification
1. `dotnet build` + `dotnet test` — unit + integration green.
2. `docker compose up --build` → all services healthy; `curl localhost:8080/health/ready` and worker `:8081/health/ready`.
3. UI at `http://localhost:3000`: start a crawl on `https://example.com` and on a link-heavy site (depth 2) → progress updates → `Completed` → tree with ratios → appears in history.
4. Idempotency: publish a duplicate message by hand through RabbitMQ management (`:15672`) → `SELECT count(*)` on pages / edges does not change.
5. DLQ: publish broken JSON → it appears in `crawl.page-tasks.dlq`.
6. Retry: `docker compose stop postgres` mid-job → messages move to the retry queue; after `start` the job finishes.
7. Cancel mid-run → status `Canceled`, the queue drains without processing.
