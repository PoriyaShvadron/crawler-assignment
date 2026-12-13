# Job-based Web Crawler

Submit a URL, the system crawls it asynchronously, stores the pages and links in PostgreSQL, and a React UI
shows progress, the resulting page tree with each page's **Domain Link Ratio**, and the job history.

- **Crawl API** (`src/Crawler.Api`) – ASP.NET Core 8 minimal API: creates jobs, serves status / tree / history.
  Talks only to PostgreSQL.
- **Crawl Worker** (`src/Crawler.Worker`) – relays queued tasks to RabbitMQ, consumes them, fetches, parses, persists;
  also fails jobs that stopped making progress.
- **RabbitMQ** – one task message per page, delay queue for retries, dead-letter queue.
- **PostgreSQL** – jobs, pages, edges, and the transactional outbox.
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

All services have Docker health checks; start-up is ordered on them (PostgreSQL / RabbitMQ → API, which applies the
migrations → worker → web), so `docker compose up --wait` returns once the system is usable.

The crawler refuses private and loopback addresses (SSRF guard). To crawl a site on your own machine or LAN, set
`Crawl__AllowPrivateNetworks: "true"` in `docker-compose.yml`.

Tests (need the .NET 8 SDK or newer, and Docker for the integration tests):

```bash
dotnet test
```

Run without containers for the apps: `docker compose up postgres rabbitmq`, then `dotnet run --project src/Crawler.Api`,
`dotnet run --project src/Crawler.Worker`, and `npm install && npm run dev` in `web/`. VS Code launch configurations
for all three are in `.vscode/`.

## API

| Method | Path | Purpose |
|---|---|---|
| `POST` | `/api/jobs` | `{ "url": "...", "maxDepth": 2 }` → `202 { "jobId" }` |
| `GET` | `/api/jobs/{jobId}` | status, timestamps, failure reason, `pagesProcessed` / `pagesTotal` |
| `GET` | `/api/jobs/{jobId}/tree` | hierarchical result, each node with its link counts and ratio |
| `GET` | `/api/jobs/{jobId}/pages/{pageId}/links` | outgoing links of one page |
| `GET` | `/api/jobs?page=1&pageSize=20` | history, most recent first |
| `POST` | `/api/jobs/{jobId}/cancel` | cancel a Pending / Running job (`409` if finished) |

Errors are RFC 7807 problem details. Creating a job needs only the database: if RabbitMQ is down the job is accepted
and stays `Pending` until the broker is back (the stalled-job reaper stands down while the broker is unreachable).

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
src/Crawler.Worker          consumer (ack / retry / DLQ), PageTaskHandler, fetcher + SSRF guard, link extractor,
                            outbox relay service, stalled-job reaper
tests/Crawler.Tests         unit tests + integration tests on HTML fixtures and a real PostgreSQL
```

### Key choices

- **One message per page, not per job.** The unit of work is "crawl this page". A message is short-lived, a crash
  loses at most one page, several workers can share one job, and retries / DLQ act on a single page. The cost is that
  job completion has to be detected explicitly (see below).
- **Job completion by counters.** `jobs.pages_total` counts pages accepted for crawling, `jobs.pages_processed` counts
  pages that reached a final state. Both change in the same transaction that records a page, under a row lock on the
  job, so "processed = total" is an exact "nothing left" signal.
- **Transactional outbox, relayed by the worker.** No code path writes to the database and then publishes. A task is
  inserted into `outbox_messages` in the same transaction as the state it belongs to (the job, or the parent page's
  result), and a relay publishes it afterwards. The relay runs only in the worker, so the API has no broker
  dependency at all. The cost is up to one poll interval (500 ms) before a new job starts; child tasks are relayed
  immediately because the worker that committed them wakes its own relay.
- **Persistence lives in the worker; the API only reads** (plus job creation and cancel). Both use the shared
  Infrastructure project. No result events flow back to the API, which keeps the system to one message type.
- **EF Core for the model, migrations and API reads; hand-written SQL for the worker's writes**, because the
  idempotency guarantees are properties of those statements (`ON CONFLICT`, guarded `UPDATE`s, `FOR UPDATE`,
  `SKIP LOCKED`).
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
  Bodies are read up to 2 MB. The text encoding comes from the byte-order mark, then the `Content-Type` charset, then
  a `<meta charset>` in the first 1024 bytes, then UTF-8; legacy code pages (`windows-1255`, …) are supported.
- URLs longer than 2000 characters are ignored: such a link is not counted as an outgoing link, and such a start URL
  is rejected with a `400`. URLs are index keys, and PostgreSQL refuses index entries above about 2.7 KB.
- HTTP: 10 s timeout per attempt, up to 3 retries with exponential backoff and jitter on 5xx, 408, 429, network errors
  and timeouts; 60 s overall; at most 5 redirects.
- A page that cannot be fetched is recorded as `Failed` and the job carries on. If the **start** page cannot be crawled
  the job becomes `Failed` with the reason.
- **SSRF guard.** The worker never connects to loopback, private (RFC 1918, unique-local), link-local (incl. the
  `169.254.169.254` cloud metadata endpoint), carrier-grade NAT, multicast or reserved addresses. The check runs in the
  HTTP handler's connect callback: it resolves the host itself, refuses it if *any* address is non-public, and
  connects to the address it checked. That covers redirects (every connection goes through it) and DNS rebinding
  (no second lookup between check and connect). A refused page is `Failed` with `Blocked: …` and is not retried.
  The API additionally rejects `localhost` and literal private IPs with a `400`, without DNS.
  IPv6 forms that carry an IPv4 address inside (NAT64, 6to4, Teredo, IPv4-compatible) are refused outright, because a
  translating gateway would forward them to that inner address.
  `Crawl:AllowPrivateNetworks=true` turns both off for local development.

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
start host) are read from the database, so they cannot drift between messages. The same JSON is what the outbox row
stores (`outbox_messages.payload`, `jsonb`).

### Outbox relay

The relay (`OutboxRelay`, hosted in every worker instance) loops over batches of up to 100 rows. One batch is one
transaction:

1. `SELECT … FROM outbox_messages ORDER BY id LIMIT 100 FOR UPDATE SKIP LOCKED` – concurrent relays take disjoint rows.
2. Publish each task and wait for the broker's confirm.
3. `DELETE` the rows, commit.

If publishing fails, the transaction rolls back and the rows are retried after 5 s; a broker outage only delays
crawls. A crash after the broker confirmed but before the commit publishes those tasks again, which the idempotent
consumer absorbs. So delivery from the database to the queue is at-least-once, never at-most-once.
Published rows are deleted, so the table holds only the backlog and stays small.

### Idempotency (at-least-once delivery)

The handler never relies on a message arriving once. Guarantees come from the database:

| Risk | Guard |
|---|---|
| Same page discovered twice (by two parents, or two workers) | `UNIQUE (job_id, normalized_url)` + `INSERT … ON CONFLICT DO NOTHING RETURNING` – only a row that was actually inserted gets an outbox row, in the same transaction |
| Same task delivered twice, also concurrently | `UPDATE pages … WHERE id = @id AND status = 'Queued'` – only the first delivery changes the row; the others see 0 rows affected, roll back and ack |
| Duplicate edges | primary key `(from_page_id, target_url)` + `ON CONFLICT DO NOTHING` |
| Counters counted twice | counters are updated only in the transaction in which the guarded `UPDATE` succeeded |
| Two workers of one job racing on the page budget / completion | `SELECT … FROM jobs WHERE id = @id FOR UPDATE` serializes the short write transaction per job |
| Crash between commit and publish | cannot lose a task: the task is part of the commit (outbox) and is published by the relay afterwards |
| The relay publishing a row twice (crash after confirm, before delete) | the consumer side guards above make the second copy a no-op |

A redelivered task whose page is already recorded does not fetch the page again.
`CrawlPipelineTests` verifies this: every task delivered twice, the whole history replayed after completion, and eight
concurrent deliveries of the same task – row counts, counters and outbox rows stay identical. `OutboxTests` verify
that tasks survive a broker outage and that four concurrent relays never publish the same row twice.

### Retry policy – what is transient

Two levels, deliberately separate:

1. **HTTP level (inside one task).** Transient = 5xx, 408, 429, network errors, timeouts → retried by the resilience
   pipeline. An SSRF refusal is never retried. If the page still cannot be fetched (or returns 4xx), that is a
   *result*, not a messaging failure: the page is stored as `Failed` and the message is acked.
2. **Message level.** Anything that prevents the handler from finishing – database or broker unavailable, command
   timeout, an unexpected exception – is treated as transient: the message is re-published to
   `crawl.page-tasks.delay` with `x-attempt + 1` and acked. The message carries its own 10 s expiration
   (`RabbitMq:RetryDelayMs`); when it expires the queue dead-letters it back to `crawl.page-tasks`, which gives a
   delayed retry without blocking the consumer. The delay is on the message, not the queue, because queue arguments
   cannot be changed once a queue exists: a delay kept there would make the worker's queue declaration fail after a
   configuration change. (RabbitMQ expires messages only at the head of a queue, so a lowered delay takes full effect
   once retries sent with the longer one have drained.) If the retry itself cannot be published, the original is requeued instead of being lost.

### Dead-letter queue

`crawl.page-tasks` dead-letters rejected messages to exchange `crawl.dlx` → queue `crawl.page-tasks.dlq`. Routed there:

- **Poison messages, immediately:** malformed JSON, unknown `schemaVersion`, missing ids / URL, or a task whose
  job / page does not exist.
- **Messages that failed 5 delivery attempts** (`RabbitMq:MaxAttempts`). Before rejecting, the worker records the page
  as `Failed` ("Gave up after repeated failures: …") with the same guarded write as a normal result, so the job still
  completes – or fails, if it was the start page – instead of waiting for a page that will never be processed.

Nothing consumes the DLQ automatically; it is for inspection and manual replay through the management UI.
Replaying is safe: a replayed task for a page that is already recorded is a no-op.

### Stalled jobs

A job can still stop moving if a task is lost in a way none of the above records, for example dead-lettered while the
database itself was unreachable, so the "record the page as Failed" write failed too. `StalledJobReaper` runs in every
worker once a minute and, in one statement, fails every `Pending` / `Running` job whose `last_activity_at` (set on
creation, on start and on every recorded page) is older than 10 minutes, and marks its remaining `Queued` pages
`Failed`. The 10 minutes are well above the worst case for one page (60 s HTTP budget + 5 attempts × 10 s retry delay).
**A broker outage is not a stall.** While the worker cannot consume, no job can progress, so idle time says nothing
about a job. The reaper therefore acts only after its own worker has been consuming without a break for a full stall
timeout (`ReapGate`): during an outage it does nothing, and once the broker is back every job
gets a fresh 10 minutes. The gate is per worker: a worker that just started also waits a full timeout before its own
reaper acts, while the reapers of other workers carry on. A job that is still idle after that had every chance to move and is failed.

It is safe to run concurrently with live workers: both sides take the job's row lock, the `WHERE` is re-checked after
the lock, and a page result that arrives after the reap sees a terminal job and is discarded.
Settings: `Reaper:StallTimeoutMinutes`, `Reaper:CheckIntervalSeconds`.

## SQL model

```
jobs            (id PK, input_url, start_host, max_depth, max_pages, status, failure_reason,
                 created_at, started_at, completed_at, last_activity_at, pages_total, pages_processed)
pages           (id PK, job_id FK, url, normalized_url, depth, parent_page_id, status, http_status, error,
                 total_links, internal_links, domain_link_ratio, crawled_at)
edges           (from_page_id FK, target_url) PK, job_id, is_internal
outbox_messages (id PK identity, job_id, message_id, payload jsonb, created_at)
```

- `pages.parent_page_id` is the *first* page that discovered a URL, so pages form a strict tree for the UI.
  `edges` holds the complete link graph (every outgoing link, internal or external), which is not a tree.
- **Indexes and the queries they serve**
  - `ux_pages_job_id_normalized_url` (unique) – de-duplication, and "all pages of a job" for the tree (prefix `job_id`).
  - `ix_jobs_created_at_id` (descending) – history, newest first, no sort step.
  - `ix_jobs_active_last_activity_at` – partial index (`WHERE status IN ('Pending','Running')`) for the reaper. It only
    contains active jobs, so it stays tiny however long the history grows.
  - `edges` primary key – links of one page; `ix_edges_job_id` – per-job cleanup / reporting.
  - `outbox_messages` primary key – the relay reads in id order; rows are deleted once published.
- **Performance choices**
  - Link counts and the ratio are stored on the page row, and progress counters on the job row, so the status,
    history and tree endpoints never aggregate over `edges`.
  - The tree endpoint is one indexed query (at most `maxPages` rows) assembled in memory – no recursive SQL, no N+1.
    Outgoing links are loaded per page on demand.
  - The worker writes edges, child pages and their outbox rows as set-based statements (`unnest` arrays), one round
    trip each, regardless of the number of links on the page.
  - HTTP fetching happens outside the transaction; the per-job row lock is held only for a few short statements.
- History uses offset paging, which is fine at this scale; keyset paging on `(created_at, id)` is the next step and the
  index already supports it.

## Observability

- Structured JSON logs on stdout in both services. Worker log lines carry `JobId`, `PageId`, `CorrelationId` and
  `Attempt` as scope properties, including retry, dead-letter and reaper messages; the correlation id of a crawl is its
  job id and travels in every message.
- `/health/live` (process is up) and `/health/ready` on both services. Ready means PostgreSQL reachable for the API;
  PostgreSQL + RabbitMQ reachable and "consumer is attached to the queue" for the worker. The consumer checks its
  channel and subscription every 5 s: if the broker closed the channel or canceled the subscription (which the client
  library does not recover from, unlike a lost connection) it reports not ready and reopens them. Docker uses `/health/ready`
  as the container health check (the image has no `curl`, so the app binary probes itself: `dotnet App.dll --probe <url>`).

## Tests

- **Unit:** URL normalization (relative links, fragments, case, ports, rejected schemes, length limit), Domain Link
  Ratio (zero links, mixed, rounding, `www.`, subdomains), link extraction (duplicates, `<base href>`), HTML encoding
  detection (byte-order mark, header, `<meta charset>`, fallbacks), SSRF address policy (blocked ranges with their
  neighbours, IPv4-mapped IPv6, IPv6 forms that embed IPv4), API request validation, the connect guard refusing
  `127.0.0.1` / `localhost` before a socket is opened, the reaper's gate, the consumer's health assessment and
  restart decision, the retry expiration format, and the fetcher decoding a `windows-1255` page.
- **Integration** (`tests/Crawler.Tests/Integration`): the real API use case, handler, fetcher, outbox relay and SQL
  against a real PostgreSQL (Testcontainers) with the real migrations. The network is replaced by local HTML fixtures
  (`tests/Crawler.Tests/Fixtures/site`) and RabbitMQ by an in-memory publisher, so the test controls delivery.
  - `CrawlPipelineTests`: tree and ratios, depth limit, page limit, 404 and non-HTML pages, duplicate and concurrent
    deliveries, cancel (waiting pages become `Canceled`), failed start URL, poison task, history far past the end.
  - `RabbitMessagingTests`: the real consumer and publisher against a real RabbitMQ (Testcontainers). An ordinary
    task never expires; a retry waits in the delay queue for its own expiration and returns to the task queue;
    changing the delay does not conflict with the existing queues; a poison message is dead-lettered without
    retries; a transient failure is retried and dead-lettered after the last attempt; a deleted queue is noticed,
    reported as not ready, redeclared and consumed again.
  - `OutboxTests`: job creation publishes nothing directly, tasks survive a broker outage, concurrent relays.
  - `RecoveryTests`: giving up on a page (child and start page), giving up after the page was already recorded,
    the reaper (only idle active jobs, queued pages abandoned, late tasks dropped, idempotent).

Checked by hand with `docker compose up`: a real crawl, a `localhost` URL (400), a host name resolving to a private
address (`Blocked`), a job created while RabbitMQ was stopped (accepted, `Pending`, completed once it was back),
PostgreSQL stopped mid-crawl (tasks wait in the delay queue with their expiration, the job then completes), the task
queue deleted while the worker runs (not ready, then the queue is redeclared and consuming resumes), and a job
canceled mid-crawl (no page left `Queued`).

## Priorities and trade-offs

**Implemented first, and why**

1. The message contract, the SQL schema and the worker's write transaction – correctness, idempotency and job
   completion all depend on them, and they are the hardest part to change later.
2. URL normalization and the ratio, with unit tests – pure logic that the rubric weighs most.
3. The integration test on fixtures – it proves the crawl ends and that redelivery is harmless without needing a broker.
4. API endpoints, then the UI, then Docker Compose and CI.
5. Then the robustness gaps the first version listed as cut: the outbox (no lost tasks on a crash), recording
   dead-lettered pages plus the reaper (no job stuck in `Running`), the SSRF guard, and container health checks.

**Cut, and why**

- **SSE / SignalR**, authentication, rate limiting, `robots.txt`, per-host politeness delay.
- **JavaScript-rendered pages** are not executed; only links present in the served HTML are seen.
- **Metrics and tracing** (OpenTelemetry); only logs and health checks exist.
- **LISTEN / NOTIFY for the outbox.** The relay polls every 500 ms when idle; a Postgres notification would remove that
  delay for jobs created by the API, at the cost of a dedicated connection with its own reconnect handling.

**Known limitations**

- The worker container trusts only the public CA bundle of its base image. Behind a TLS-intercepting proxy or
  content filter, HTTPS pages fail with an SSL error (recorded on the page / job as the failure reason).
- Cancel takes effect between pages: requests already in flight finish, and their result is discarded. Pages still
  waiting are marked `Canceled` in the same transaction as the job; their tasks still pass through the queue and are
  dropped by the worker. `pagesProcessed` keeps counting only pages that were actually processed.
- **A start URL that redirects to another site is crawled as a single page with ratio 0.** The starting domain is the
  host of the URL the user entered (as the assignment defines it), while links are resolved against the final URL
  after redirects. `http://old.example` → `https://new.example/` therefore makes every link on the page external:
  nothing is followed and the ratio is 0. Only a `www.` difference and `http` → `https` are absorbed. Enter the
  final URL to crawl such a site.
- **A page's depth and parent come from the first page that recorded it, not the nearest one.** Pages are processed
  concurrently, so "first" is whichever parent finished sooner. With the default `maxDepth` of 2 the set of crawled
  pages is always the same; only the parent a depth-2 page is shown under can differ between runs. With `maxDepth` ≥ 3
  a page linked from both a slow shallow page and a fast deeper one can be stored one level too deep; if that puts it
  at `maxDepth` its links are not followed, so pages within the depth limit can be missed.
- `example.com/a` and `www.example.com/a` count as the same site for the ratio but are distinct pages for de-duplication.
- A page reached through a redirect is stored under the URL that was requested, not the final one.
- Trailing-slash variants (`/a` vs `/a/`) are different pages.
- A job waiting behind a very long queue backlog for more than 10 minutes without any of its pages being processed
  is failed by the reaper; raise `Reaper:StallTimeoutMinutes` for deployments with large backlogs.
- The API applies migrations at startup, which is convenient here but not how a multi-instance deployment should do it.

**Next, with more time**

1. Metrics (queue depth, outbox backlog, pages/s, fetch latency, DLQ size) and distributed tracing through the message headers.
2. `robots.txt` and a per-host rate limit.
3. Push progress with SSE instead of polling.
4. Keyset pagination, and a retention job for old crawls.
5. A DLQ tool: list dead-lettered tasks with their failure reason and replay them from the UI.
