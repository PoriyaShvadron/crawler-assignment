# Job-based Web Crawler

Submit a URL, the system crawls it asynchronously, stores the pages and links in PostgreSQL, and a React UI
shows progress, the resulting page tree with each page's **Domain Link Ratio**, and the job history.

- **Crawl API** (`src/Crawler.Api`) – ASP.NET Core 8 minimal API: creates jobs, serves status / tree / history.
- **Crawl Worker** (`src/Crawler.Worker`) – consumes page tasks from RabbitMQ, fetches, parses, persists.
- **RabbitMQ** – one task message per page, retry queue, dead-letter queue.
- **PostgreSQL** – jobs, pages, edges.
- **Web** (`web/`) – React + Vite + TypeScript.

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

Tests (need the .NET 8 SDK or newer, and Docker for the integration tests):

```bash
dotnet test
```

Run without containers for the apps: `docker compose up postgres rabbitmq`, then `dotnet run --project src/Crawler.Api`,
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
  UI[React UI] -->|REST, polling| API[Crawl API]
  API -->|job + root page| DB[(PostgreSQL)]
  API -->|CrawlPageTask root| Q[[crawl.page-tasks]]
  Q --> W[Crawl Worker x N]
  W -->|fetch + parse| Site((website))
  W -->|page result, edges, child pages, progress| DB
  W -->|CrawlPageTask per new child| Q
  W -.transient failure.-> R[[crawl.page-tasks.retry  TTL 10s]] -.-> Q
  W -.poison / attempts exhausted.-> DLQ[[crawl.page-tasks.dlq]]
```

```
src/Crawler.Domain          entities, statuses, UrlNormalizer, DomainLinkRatio – no dependencies
src/Crawler.Infrastructure  EF Core model + migrations, CrawlStore (SQL), RabbitMQ topology / publisher
src/Crawler.Api             endpoints + JobService (use cases and read models)
src/Crawler.Worker          consumer (ack / retry / DLQ), PageTaskHandler, fetcher, link extractor
tests/Crawler.Tests         unit tests + integration tests on HTML fixtures and a real PostgreSQL
```

### Key choices

- **One message per page, not per job.** The unit of work is "crawl this page". A message is short-lived, a crash
  loses at most one page, several workers can share one job, and retries / DLQ act on a single page. The cost is that
  job completion has to be detected explicitly (see below).
- **Job completion by counters.** `jobs.pages_total` counts pages accepted for crawling, `jobs.pages_processed` counts
  pages that reached a final state. Both change in the same transaction that records a page, under a row lock on the
  job, so "processed = total" is an exact "nothing left" signal.
- **Persistence lives in the worker; the API only reads** (plus job creation and cancel). Both use the shared
  Infrastructure project. No result events flow back to the API, which keeps the system to one message type.
- **EF Core for the model, migrations and API reads; hand-written SQL for the worker's writes**, because the
  idempotency guarantees are properties of those statements (`ON CONFLICT`, guarded `UPDATE`s, `FOR UPDATE`).
- **Raw `RabbitMQ.Client`** instead of MassTransit: the topology, acks, retry and DLQ are explicit and small.
- **Polling in the UI** (1.5 s while the job is active). SSE / SignalR was a stretch goal and was cut.

## Crawling rules and assumptions

- Only `http` / `https` links from `<a href>` are considered. `mailto:`, `tel:`, `javascript:` and other schemes are ignored,
  and so are same-page `#anchor` links.
- **Normalization** (the de-duplication key): resolve against `<base href>` or the page's final URL after redirects,
  drop the fragment, lower-case scheme and host, drop default ports and credentials, empty path becomes `/`.
  Path case, trailing slashes and the query string are kept as they are (they can be significant).
- **Domain Link Ratio** = internal links / total links, over the page's *distinct* normalized links, rounded to 4 decimals;
  `0` when the page has no links. "Internal" means the link's host equals the host of the job's input URL.
  A leading `www.` is ignored on both sides (`example.com` ≡ `www.example.com`); other subdomains count as external.
- **Only internal links are followed.** External links are stored as edges and counted in the ratio, but not crawled.
- Depth 0 is the start page. `maxDepth` defaults to 2 (allowed 0–5). `maxPages` defaults to 200 per job; links beyond the
  budget are still stored as edges but not crawled.
- Only `text/html` / `application/xhtml+xml` responses are parsed. Anything else is recorded as a `Skipped` page.
  Bodies are read up to 2 MB.
- HTTP: 10 s timeout per attempt, up to 3 retries with exponential backoff and jitter on 5xx, 408, 429, network errors
  and timeouts; 60 s overall; at most 5 redirects.
- A page that cannot be fetched is recorded as `Failed` and the job carries on. If the **start** page cannot be crawled
  the job becomes `Failed` with the reason.

## Event-driven design

### Message schema

Exchange `crawl` (direct), routing key `page-task`, queue `crawl.page-tasks`. Persistent, JSON, published with
publisher confirms. `message_id` = `pageId`, `correlation_id` = `correlationId`, header `x-attempt` (starts at 1).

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

The message is a pointer to a `pages` row that already exists in status `Queued`; job settings (`maxDepth`, `maxPages`,
start host) are read from the database, so they cannot drift between messages.

### Idempotency (at-least-once delivery)

The handler never relies on a message arriving once. Guarantees come from the database:

| Risk | Guard |
|---|---|
| Same page discovered twice (by two parents, or two workers) | `UNIQUE (job_id, normalized_url)` + `INSERT … ON CONFLICT DO NOTHING RETURNING` – only a row that was actually inserted gets a task published |
| Same task delivered twice, also concurrently | `UPDATE pages … WHERE id = @id AND status = 'Queued'` – only the first delivery changes the row; the others see 0 rows affected, roll back and ack |
| Duplicate edges | primary key `(from_page_id, target_url)` + `ON CONFLICT DO NOTHING` |
| Counters counted twice | counters are updated only in the transaction in which the guarded `UPDATE` succeeded |
| Two workers of one job racing on the page budget / completion | `SELECT … FROM jobs WHERE id = @id FOR UPDATE` serializes the short write transaction per job |
| Crash after commit but before the child tasks were published | the parent message was not acked, so it is redelivered; the handler sees the page is already recorded and re-publishes tasks for its children that are still `Queued` |

A redelivered task whose page is already recorded does not fetch the page again.
`CrawlPipelineTests` verifies this: every task delivered twice, the whole history replayed after completion, and eight
concurrent deliveries of the same task – row counts and counters stay identical.

### Retry policy – what is transient

Two levels, deliberately separate:

1. **HTTP level (inside one task).** Transient = 5xx, 408, 429, network errors, timeouts → retried by the resilience
   pipeline. If the page still cannot be fetched (or returns 4xx), that is a *result*, not a messaging failure:
   the page is stored as `Failed` and the message is acked.
2. **Message level.** Anything that prevents the handler from finishing – database or broker unavailable, command
   timeout, an unexpected exception – is treated as transient: the message is re-published to
   `crawl.page-tasks.retry` with `x-attempt + 1` and acked. That queue has a 10 s TTL and dead-letters back to
   `crawl.page-tasks`, which gives a delayed retry without blocking the consumer. If the retry itself cannot be
   published, the original is requeued instead of being lost.

### Dead-letter queue

`crawl.page-tasks` dead-letters rejected messages to exchange `crawl.dlx` → queue `crawl.page-tasks.dlq`. Routed there:

- **Poison messages, immediately:** malformed JSON, unknown `schemaVersion`, missing ids / URL, or a task whose
  job / page does not exist.
- **Messages that failed 5 delivery attempts** (`RabbitMq:MaxAttempts`).

Nothing consumes the DLQ automatically; it is for inspection and manual replay through the management UI.

## SQL model

```
jobs   (id PK, input_url, start_host, max_depth, max_pages, status, failure_reason,
        created_at, started_at, completed_at, pages_total, pages_processed)
pages  (id PK, job_id FK, url, normalized_url, depth, parent_page_id, status, http_status, error,
        total_links, internal_links, domain_link_ratio, crawled_at)
edges  (from_page_id FK, target_url) PK, job_id, is_internal
```

- `pages.parent_page_id` is the *first* page that discovered a URL, so pages form a strict tree for the UI.
  `edges` holds the complete link graph (every outgoing link, internal or external), which is not a tree.
- **Indexes and the queries they serve**
  - `ux_pages_job_id_normalized_url` (unique) – de-duplication, and "all pages of a job" for the tree (prefix `job_id`).
  - `ix_jobs_created_at_id` (descending) – history, newest first, no sort step.
  - `ix_pages_parent_page_id` – "queued children of this page" on redelivery.
  - `edges` primary key – links of one page; `ix_edges_job_id` – per-job cleanup / reporting.
- **Performance choices**
  - Link counts and the ratio are stored on the page row, and progress counters on the job row, so the status,
    history and tree endpoints never aggregate over `edges`.
  - The tree endpoint is one indexed query (at most `maxPages` rows) assembled in memory – no recursive SQL, no N+1.
    Outgoing links are loaded per page on demand.
  - The worker writes edges and child pages as set-based statements (`unnest` arrays), one round trip each,
    regardless of the number of links on the page.
  - HTTP fetching happens outside the transaction; the per-job row lock is held only for a few short statements.
- History uses offset paging, which is fine at this scale; keyset paging on `(created_at, id)` is the next step and the
  index already supports it.

## Observability

- Structured JSON logs on stdout in both services. Worker log lines carry `JobId`, `PageId`, `CorrelationId` and
  `Attempt` as scope properties; the correlation id of a crawl is its job id and travels in every message.
- `/health/live` (process is up) and `/health/ready` (PostgreSQL + RabbitMQ reachable; for the worker also
  "consumer is attached to the queue") on both services.

## Tests

- **Unit:** URL normalization (relative links, fragments, case, ports, rejected schemes), Domain Link Ratio
  (zero links, mixed, rounding, `www.`, subdomains), link extraction (duplicates, `<base href>`).
- **Integration** (`tests/Crawler.Tests/Integration`): the real API use case, handler, fetcher and SQL against a real
  PostgreSQL (Testcontainers) with the real migrations. The network is replaced by local HTML fixtures
  (`tests/Crawler.Tests/Fixtures/site`) and RabbitMQ by an in-memory queue, so the test controls redelivery.
  Covers: tree and ratios, depth limit, page limit, 404 and non-HTML pages, duplicate and concurrent deliveries,
  cancel, failed start URL, poison task.

## Priorities and trade-offs

**Implemented first, and why**

1. The message contract, the SQL schema and the worker's write transaction – correctness, idempotency and job
   completion all depend on them, and they are the hardest part to change later.
2. URL normalization and the ratio, with unit tests – pure logic that the rubric weighs most.
3. The integration test on fixtures – it proves the crawl ends and that redelivery is harmless without needing a broker.
4. API endpoints, then the UI, then Docker Compose and CI.

**Cut, and why**

- **Transactional outbox.** Publishing happens after the commit. Lost child tasks are recovered when the parent is
  redelivered, and a failed publish at job creation marks the job `Failed`; a crash exactly between the two at job
  creation would leave a job `Pending`. An outbox removes that window but costs a table, a relay and its tests.
- **Stuck-job reaper.** If a task ends in the DLQ, its page stays `Queued` and the job stays `Running`. Nothing times it out.
- **SSE / SignalR**, authentication, rate limiting, `robots.txt`, per-host politeness delay.
- **SSRF protection.** The worker will fetch any URL it is given, including internal addresses. Must be fixed
  (block private / loopback ranges) before exposing this beyond a local machine.
- **JavaScript-rendered pages** are not executed; only links present in the served HTML are seen.
- **Metrics and tracing** (OpenTelemetry); only logs and health checks exist.
- **Container health checks for the API / worker** in Compose (the runtime image has no `curl`).

**Known limitations**

- The worker container trusts only the public CA bundle of its base image. Behind a TLS-intercepting proxy or
  content filter, HTTPS pages fail with an SSL error (recorded on the page / job as the failure reason).
- Cancel takes effect between pages: requests already in flight finish, and their result is discarded.
- `example.com/a` and `www.example.com/a` count as the same site for the ratio but are distinct pages for de-duplication.
- A page reached through a redirect is stored under the URL that was requested, not the final one.
- Trailing-slash variants (`/a` vs `/a/`) are different pages.
- The API applies migrations at startup, which is convenient here but not how a multi-instance deployment should do it.

**Next, with more time**

1. Outbox for publishing, and a reaper that fails jobs with no progress for N minutes.
2. SSRF guard, `robots.txt`, per-host rate limit.
3. Push progress with SSE instead of polling.
4. Metrics (queue depth, pages/s, fetch latency, DLQ size) and distributed tracing through the message headers.
5. Keyset pagination, and a retention job for old crawls.
