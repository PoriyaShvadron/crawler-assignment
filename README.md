# Job-based Web Crawler

Submit a URL, the system crawls it asynchronously, stores the pages and links in PostgreSQL, and a React UI
shows progress, the resulting page tree with each page's **Domain Link Ratio**, and the job history.

## TL;DR

- **Run:** `docker compose up --build`, then open http://localhost:3000.
- **Built:** every required item, plus the optional cancel and CI. Crawl API and Crawl Worker are separate services,
  connected through RabbitMQ. They use PostgreSQL, and there are 159 tests (unit tests, and integration tests against
  real PostgreSQL and RabbitMQ).
- **Focus:** correctness under at-least-once delivery. The worker is idempotent through database guards, there are
  delayed retries, a DLQ, and a transactional outbox, and no job can be left stuck in `Running`.
- **Cut:** SSE (the UI polls), metrics and tracing, `robots.txt` and politeness delays, and JavaScript rendering.
- **Deep dive:** [docs/DESIGN.md](docs/DESIGN.md) has the full reasoning, the outbox and recovery mechanics, the SSRF
  guard, the SQL details and the test inventory. [docs/SUMMARY.md](docs/SUMMARY.md) is the submission summary.

## Run locally

Requires Docker.

```bash
docker compose up --build
```

| What | URL |
|---|---|
| UI | http://localhost:3000 |
| API | http://localhost:8080/api/jobs |
| API health | http://localhost:8080/health/live , `/health/ready` |
| Worker health | http://localhost:8081/health/live , `/health/ready` |
| RabbitMQ management | http://localhost:15672 (guest / guest) |

Start-up is ordered on Docker health checks, so `docker compose up --wait` returns once the system is usable.
The crawler refuses private and loopback addresses (SSRF guard). To crawl a site on your own machine or LAN, set
`Crawl__AllowPrivateNetworks: "true"` in `docker-compose.yml`.

Tests need the .NET 8 SDK, plus Docker for the integration tests (Testcontainers): `dotnet test`.

Without containers for the apps: `docker compose up postgres rabbitmq`, then `dotnet run --project src/Crawler.Api`,
`dotnet run --project src/Crawler.Worker`, and `npm install && npm run dev` in `web/`.

## API

| Method | Path | Purpose |
|---|---|---|
| `POST` | `/api/jobs` | `{ "url": "...", "maxDepth": 2 }` → `202 { "jobId" }` |
| `GET` | `/api/jobs/{jobId}` | status, timestamps, failure reason, `pagesProcessed` / `pagesTotal` |
| `GET` | `/api/jobs/{jobId}/tree` | hierarchical result, each node with its link counts and ratio |
| `GET` | `/api/jobs/{jobId}/pages/{pageId}/links` | outgoing links of one page |
| `GET` | `/api/jobs?page=1&pageSize=20` | history, most recent first |
| `POST` | `/api/jobs/{jobId}/cancel` | cancel a Pending / Running job (`409` if finished) |

Errors are RFC 7807 problem details.

## Architecture

```mermaid
flowchart LR
  subgraph Worker[Crawl Worker x N]
    Relay[Outbox relay]
    Consumer[Consumer + handler]
    Reaper[Stalled-job reaper]
  end
  UI[React UI] -->|REST, polling| API[Crawl API]
  API -->|job + root page + root task, one transaction| DB[(PostgreSQL)]
  DB -->|outbox_messages| Relay
  Relay -->|CrawlPageTask| Q[[crawl.page-tasks]]
  Q --> Consumer
  Consumer -->|fetch + parse, SSRF-guarded| Site((website))
  Consumer -->|page result, edges, child pages + their tasks, progress| DB
  Consumer -.transient failure.-> R[[crawl.page-tasks.delay  10s per message]] -.-> Q
  Consumer -.poison / attempts exhausted.-> DLQ[[crawl.page-tasks.dlq]]
  Reaper -.fails jobs idle for 10 min.-> DB
```

```
src/Crawler.Domain          entities, statuses, UrlNormalizer, DomainLinkRatio, AddressPolicy – no dependencies
src/Crawler.Infrastructure  EF Core model + migrations, CrawlStore (SQL), outbox relay, RabbitMQ topology / publisher
src/Crawler.Api             endpoints + JobService (use cases and read models)
src/Crawler.Worker          consumer (ack / retry / DLQ), PageTaskHandler, fetcher + SSRF guard, link extractor
tests/Crawler.Tests         unit tests + integration tests on HTML fixtures, real PostgreSQL and RabbitMQ
web/                        React + Vite + TypeScript
```

### Key choices

- **One message per page, not per job.** A crash loses at most one page, several workers share a job, and retries
  and the DLQ act on one page. Job completion is detected by two counters on the job row (`pages_processed = pages_total`),
  updated under the job's row lock.
- **Transactional outbox.** Tasks are inserted in the same transaction as the state they belong to, and the worker
  relays them to RabbitMQ. No code path writes to the database and then publishes. The API never talks to the broker,
  so a job is accepted even while RabbitMQ is down.
- **The worker writes, the API reads** (plus job creation and cancel). EF Core is used for the model, migrations and
  reads. The worker's writes are hand-written SQL, because the idempotency guarantees live in those statements.
- **Raw `RabbitMQ.Client`** instead of MassTransit, so the topology, acks, retries and DLQ are explicit.
- **Polling in the UI** (every 1.5 s while the job is active).

## Crawling rules and assumptions

- Only `http(s)` links from `<a href>` are considered. `mailto:`, `tel:`, `javascript:` and same-page `#anchor` links
  are ignored. Only internal links are followed. External links are stored and counted, but not crawled.
- **Normalization** (the de-duplication key): resolve against `<base href>` or the page's final URL, drop the fragment,
  lower-case the scheme and host, drop default ports and credentials, and make an empty path `/`. Path case, trailing
  slashes and the query string are kept.
- **Domain Link Ratio** = internal / total, counted over the page's **distinct** normalized link targets and rounded
  to 4 decimals. It is `0` when there are no links. "Internal" means the same host as the job's input URL, with a
  leading `www.` ignored. *Why distinct:* "total # outgoing links" can be read as anchors or as targets. Counting
  targets means a home-page link repeated in the header, footer and body counts once, so template navigation does
  not inflate the internal share. It also keeps `total_links` equal to the page's rows in `edges`, so the ratio can
  be re-derived from the stored graph. Counting every anchor would be a one-line change.
- `maxDepth` defaults to 2 (allowed 0–5). `maxPages` is 200 per job. Only HTML responses are parsed (anything else
  is `Skipped`), with bodies read up to 2 MB. HTTP: a 10 s timeout, and 3 retries with backoff on 5xx / 408 / 429 /
  network errors, within 60 s overall.
- A page that cannot be fetched is `Failed` and the job carries on. If the **start** page fails, the job is `Failed`
  with the reason.

## Event-driven design

### Message schema

Exchange `crawl` (direct), routing key `page-task`, queue `crawl.page-tasks`. Messages are persistent JSON, published
with publisher confirms. `message_id` = `pageId`, `correlation_id` = `correlationId`, and the header `x-attempt`
starts at 1.

```json
{
  "schemaVersion": 1,
  "jobId": "5f0c…",
  "pageId": "9a1b…",
  "url": "https://example.com/about",
  "depth": 1,
  "correlationId": "5f0c…"
}
```

The message points to a `pages` row that already exists with status `Queued`. Job settings are read from the
database, so they cannot drift between messages.

### Idempotency

| Risk | Guard |
|---|---|
| Same page discovered twice | `UNIQUE (job_id, normalized_url)` + `INSERT … ON CONFLICT DO NOTHING RETURNING`. Only a row that was actually inserted gets a task. |
| Same task delivered twice, also concurrently | `UPDATE pages … WHERE id = @id AND status = 'Queued'`. Later deliveries change 0 rows and are acked. |
| Duplicate edges | primary key `(from_page_id, target_url)` + `ON CONFLICT DO NOTHING` |
| Counters counted twice / races on the page budget | counters change only in the transaction whose guarded `UPDATE` succeeded, under `SELECT … FOR UPDATE` on the job |
| Crash between commit and publish | the task is part of the commit (outbox), so it cannot be lost. A re-publish is absorbed by the guards above. |

The integration tests deliver every task twice, replay the whole history, and send eight concurrent copies of one
task. Row counts and counters stay identical.

### Retry policy – what is transient

1. **HTTP level:** 5xx, 408, 429, network errors and timeouts are retried inside the task. A page that still fails,
   or returns 4xx, is a *result*: it is stored as `Failed` and the message is acked.
2. **Message level:** anything that stops the handler from finishing (database or broker down, an unexpected
   exception) is transient. The message is re-published to `crawl.page-tasks.delay` with `x-attempt + 1` and a 10 s
   per-message expiration, after which it returns to the task queue. It gets up to 5 attempts.

### Dead-letter queue

`crawl.page-tasks` dead-letters to `crawl.dlx` → `crawl.page-tasks.dlq`:

- **Poison messages, immediately:** malformed JSON, an unknown `schemaVersion`, missing fields, or an unknown job or page.
- **Messages that failed 5 attempts.** The page is first recorded as `Failed`, so the job still completes.

The DLQ is for inspection and manual replay, which is safe because replays are no-ops. As a last resort, a reaper
fails jobs that make no progress for 10 minutes. It stands down during a broker outage.
See [DESIGN.md](docs/DESIGN.md#stalled-jobs).

## SQL model

```
jobs            (id PK, input_url, start_host, max_depth, max_pages, status, failure_reason,
                 created_at, started_at, completed_at, last_activity_at, pages_total, pages_processed)
pages           (id PK, job_id FK, url, normalized_url, depth, parent_page_id, status, http_status, error,
                 total_links, internal_links, domain_link_ratio, crawled_at)
edges           (from_page_id FK, target_url) PK, job_id, is_internal
outbox_messages (id PK identity, job_id, message_id, payload jsonb, created_at)
```

- `pages.parent_page_id` is the first page that discovered a URL, so the pages form a tree. `edges` holds the full link graph.
- Indexes: unique `(job_id, normalized_url)` for de-duplication and the tree query, `(created_at DESC, id DESC)` for
  history, and a partial index on active jobs for the reaper.
- The ratio and counts are stored on the page row and progress on the job row, so reads never aggregate `edges`.
  The tree is one indexed query assembled in memory. The worker writes edges and child pages as set-based statements
  (`unnest`). Fetching happens outside the transaction.

## Observability

- Structured JSON logs. Worker lines carry `JobId`, `PageId`, `CorrelationId` (= the job id) and `Attempt`.
- `/health/live` and `/health/ready` on both services. The worker's ready check also verifies that the consumer is
  attached to the queue. Docker health checks use them.

## Tests

- **Unit:** URL normalization, Domain Link Ratio, link extraction, encoding detection, SSRF policy, request validation.
- **Integration** on local HTML fixtures (`tests/Crawler.Tests/Fixtures/site`) against a real PostgreSQL and RabbitMQ:
  the tree and ratios, the depth and page limits, 404 and non-HTML pages, redelivery and concurrency, cancel, poison
  messages, the retry → DLQ path, the outbox during a broker outage, and recovery.

## Priorities and trade-offs

The original plan, with the time budget, the parallel tracks and the cut order, is in [docs/PLAN.md](docs/PLAN.md).

**Implemented first, and why**

1. The message contract, the SQL schema and the worker's write transaction. Correctness, idempotency and job
   completion depend on them, and they are the hardest part to change later.
2. URL normalization and the ratio, with unit tests. This is pure logic that the rubric weighs most.
3. The integration test on fixtures, which proves the crawl ends and that redelivery is harmless.
4. API endpoints, then the UI, then Docker Compose and CI.
5. Robustness gaps: the outbox, recording dead-lettered pages plus the reaper, the SSRF guard, and health checks.

**Cut, and why**

- **SSE / SignalR**, because polling meets the requirement. Also cut: authentication, rate limiting, `robots.txt`,
  and per-host politeness.
- **JavaScript-rendered pages**, because it would need a headless browser. Only links in the served HTML are seen.
- **Metrics and tracing** (OpenTelemetry). Logs and health checks cover the minimum.

**Known limitations**

- **A start URL that redirects to another host** is crawled as one page with ratio 0, because the starting domain is
  the host the user entered. A `www.` difference and `http` → `https` are absorbed.
- **A page's depth follows the shortest path only while the page is still queued.** Pages are crawled concurrently,
  so a page can be recorded through a longer path first. If a shorter path is found before the page is crawled, its
  depth and parent are corrected. If it was already crawled, it keeps the deeper level, and with `maxDepth` ≥ 3 its
  links may then not be followed. The default `maxDepth` of 2 always crawls the correct set of pages. Details:
  [DESIGN.md – Open issues](docs/DESIGN.md#open-issues).
- Trailing-slash variants (`/a` vs `/a/`) are different pages. A page reached through a redirect is stored under the
  requested URL.
- Cancel takes effect between pages: requests already in flight finish, and their results are discarded.
- Behind a TLS-intercepting proxy, HTTPS pages fail with an SSL error, because the container trusts only public CAs.
- The API applies migrations at startup. This is fine here, but not for multi-instance deployments.

**Next, with more time**

1. Metrics (queue depth, outbox backlog, pages/s, DLQ size) and distributed tracing through message headers.
2. Finish the shortest-path depth fix for pages that were already crawled ([open issue](docs/DESIGN.md#open-issues)).
3. `robots.txt` and a per-host rate limit.
4. SSE instead of polling, keyset pagination, and a retention job.
5. A DLQ tool to list and replay dead-lettered tasks from the UI.
