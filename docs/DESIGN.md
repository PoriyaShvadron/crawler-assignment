# Design notes

The detailed design behind the [README](../README.md): why each choice was made, how the outbox, retries, DLQ and
stalled-job recovery work, the SQL model, and what the tests cover. The README has the short version.

## Architecture

### Key choices in detail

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
  *Why distinct:* the brief's "total # outgoing links" can be read as anchors or as link targets. Counting targets
  makes the ratio describe where a page points rather than how its HTML is laid out: a header, a footer and a body
  link to the home page are one outgoing link, not three, so navigation repeated in templates does not inflate the
  internal share. It also makes the ratio consistent with the stored data: `total_links` equals the page's rows in
  `edges` (one per distinct target), so the figure can be re-derived from the graph. Counting every anchor would be
  a one-line change in `HtmlLinkExtractor` (and would need a count column instead of relying on the edges).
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
  and timeouts; 60 s overall; at most 5 redirects. A redirect from `https` to `http` is not followed, and the page
  fails with `HTTP 301` ([details and proposed fix](#redirects-from-https-to-http)).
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

- `pages.parent_page_id` is the page that discovered a URL on its shortest path, so pages form a strict tree for the UI.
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
  - `ShortestPathDepthTests`: a page reached through a longer path first ends at its shortest depth, whether it was
    still queued or already crawled ([details](#page-depth-and-the-shortest-path)).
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


## Page depth and the shortest path

**Problem.** A child page is inserted with `depth = parent.depth + 1` by whichever parent records it first
(`InsertChildPagesAsync`). Pages are processed concurrently, so "first" depends on timing rather than on the shortest
path. Example with `maxDepth = 3`: Home → A → X and Home → B → C → X, where A is slow. C finishes before A and stores
X at depth 3 instead of 2. Left alone, X would sit at `maxDepth`, its links would not be followed, and a page Y linked
from X (true depth 3) would never be crawled. X would also appear under C instead of A in the tree.

**Solution.** When a page is recorded, `ShortenPathsAsync` (in `CrawlStore`) checks the pages it links to. Any page
stored deeper than one level below it is lowered, and the recording page becomes its parent. The change then spreads
along the stored `edges` of each lowered page, until no depth changes:

- *The lowered page is still queued.* Nothing else is needed. Its message still carries the old depth, so
  `CompletePageAsync` ignores the depth in the message and reads the stored one back from the guarded
  `UPDATE … RETURNING depth`.
- *The lowered page was already crawled.* Its stored links are examined again: linked pages that are now too deep are
  lowered in turn, and links that were not followed because the page was at `maxDepth` are queued now
  (`InsertUnfollowedLinksAsync`), within the page budget. The page itself is not fetched again, because its links
  are already in `edges`.

**Why this is safe.** Everything happens in the transaction that records the page, under the job's row lock:

- Newly queued pages are added to `pages_total` and to the outbox in that transaction, so completion detection still
  holds: the job cannot complete while they are outstanding, and each page is still processed exactly once.
- A redelivery of the recording page changes nothing, because its guarded update matches no row.
- A lowering and the lowered page's own completion cannot interleave, because both take the job lock.
- Depths only decrease and never go below 1, so the loop ends. With at most 200 pages per job it is a handful of
  indexed statements.

**What it does not change.** When the page limit is reached, which pages were queued before the limit still depends
on timing. Links queued late by `InsertUnfollowedLinksAsync` are taken in URL order, because `edges` keeps no
document order.

Covered by `ShortestPathDepthTests`, which control the delivery order: a queued page is lowered, a crawled page is
lowered and its unfollowed link is queued, the change spreads through two crawled levels, the page budget and a
duplicate delivery are respected, and a longer path changes nothing.

## Redirects from HTTPS to HTTP

**Status:** known limitation, not fixed. It is unrelated to the page-depth change above.

**Symptom.** In a crawl of `iana.org` (13 December 2026), four pages ended as `Failed` with `HTTP 301`, although a
browser opens all four. Every other redirect in that crawl was followed.

**Cause.** Two behaviours meet:

1. *The .NET handler refuses this one kind of redirect.* The worker's `SocketsHttpHandler` has
   `AllowAutoRedirect = true` (`Program.cs`), but .NET does not follow a redirect from `https` to `http`, whatever
   that setting says. This is deliberate: following it would silently move a request that started encrypted onto an
   unencrypted connection. The handler does not throw. It stops and returns the `301` response to the caller.
2. *The fetcher treats every non-2xx response as a failure.* `HttpPageFetcher.FetchAsync` returns
   `FetchResult.Failure($"HTTP {status}")` when `IsSuccessStatusCode` is false, so the `301` that was handed back
   becomes the page's error.

The stored URL is not always the one that answered `301`. Three of the four pages were requested over `http`. Their
first redirect (`http` → `https`) was followed, and the *second* one (`https` → `http`) was refused:

| Stored URL | Redirect chain | Refused hop |
|---|---|---|
| `http://iana.org/audits` | → `https://www.iana.org/audits` → `http://www.iana.org/about/audits` | second |
| `http://iana.org/reviews` | → `https://www.iana.org/reviews` → `http://www.iana.org/archive/ntia-contract` | second |
| `http://iana.org/domains/root/online-system` | → `https://www.iana.org/domains/root/online-system` → `http://www.iana.org/help/rzm-system` | second |
| `https://www.iana.org/dnssec/icann-dps.txt` | → `http://www.iana.org/dnssec/procedures` | first |

In all four the last URL answers `200` with HTML. For comparison, `http://iana.org/dnssec` in the same crawl redirects
only upwards (→ `https://www.iana.org/dnssec`) and was crawled normally. The site's moved-page rules write their
`Location` with `http://`, so the limitation shows up on any site configured that way, not only on this one.

**Effect.** The page is recorded as `Failed`, its links are not extracted, and pages reachable only through it are
not crawled. The job itself is not affected, unless the start URL is such a page: then the job fails.

**Proposed fix: follow redirects in the fetcher.** Set `AllowAutoRedirect = false` and let `HttpPageFetcher` walk the
chain itself, so one place owns the redirect policy and the hop limit:

```csharp
private const int MaxRedirects = 5;
private static readonly int[] RedirectStatuses = [301, 302, 303, 307, 308];

var current = new Uri(url);
for (var hop = 0; ; hop++)
{
    using var response = await http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
    var status = (int)response.StatusCode;

    if (RedirectStatuses.Contains(status) && response.Headers.Location is { } location)
    {
        var next = new Uri(current, location); // Location may be relative
        if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
            return FetchResult.Failure($"Redirect to an unsupported scheme ({next.Scheme})", status);
        if (hop == MaxRedirects)
            return FetchResult.Failure($"More than {MaxRedirects} redirects", status);
        current = next;
        continue;
    }

    if (!response.IsSuccessStatusCode) return FetchResult.Failure($"HTTP {status}", status);
    // … unchanged from here, with finalUri = current
}
```

What stays as it is:

- *SSRF guard.* It runs in the handler's `ConnectCallback`, which is called for every connection, so each hop is
  checked exactly as today.
- *Timeouts and retries.* Each hop is one request through the resilience pipeline, and the fetcher's 60 s limit still
  covers the whole chain.
- *Storage.* The page is still stored under the requested URL, and relative links are still resolved against the
  final URL.
- *Hop limit.* Still 5, now enforced in the fetcher.

Why the downgrade is acceptable here, although .NET refuses it by default: the crawler sends anonymous `GET`
requests for public pages, with no credentials or `Authorization` header that could leak, and cookies marked `Secure`
are not sent over `http`. What is lost is integrity: someone on the network path could alter a page fetched over
`http`. That is already true for every `http` URL the crawler accepts today, and an altered page can only add links,
which pass through the same host filter and SSRF guard as any other link.

Alternatives considered:

- *Keep automatic redirects and follow only the refused hop by hand.* Fewer changed lines, but the hop limit would be
  split between the handler and the fetcher, and a chain could reach 5 hops in each.
- *Rewrite the `http` target to `https` and try again.* It would work for `iana.org`, but it guesses that the site
  serves the same page on both schemes.
- *Leave it and keep it documented.* Reasonable if such redirects are rare in the sites being crawled.

Tests to add with the fix. They become possible because redirects move out of `SocketsHttpHandler`, which the tests
replace with a stub handler: a chain with an `https` → `http` hop ends as `Crawled`; a relative `Location` is
resolved; a chain longer than 5 hops and a redirect to a non-HTTP scheme fail with their own messages; a `3xx`
without `Location` still fails with `HTTP 3xx`.
