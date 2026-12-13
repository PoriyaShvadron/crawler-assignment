# Submission summary

A job-based web crawler: a React UI submits a URL, an ASP.NET Core 8 API records the job, a worker crawls it page by
page through RabbitMQ, results go to PostgreSQL, and the UI shows progress, a page tree with each page's Domain Link
Ratio, and the job history. `docker compose up --build` runs everything; the [README](../README.md) has the details.

## What is implemented

Every required item of the brief, plus the optional ones:

- **Services:** Crawl API (job creation, status, tree, history, cancel) and Crawl Worker (fetch, parse, metrics,
  progress) as separate projects and containers, with RabbitMQ and PostgreSQL in Docker Compose.
- **Crawling:** HTML only, default depth 2, max 200 pages per job, URL normalization (relative links, fragments,
  `<base href>`, case, default ports), per-job de-duplication, HTTP timeouts and retries with backoff.
- **Domain Link Ratio** per page, over distinct outgoing http(s) links; 0 for a page without links.
- **Event-driven robustness:** idempotent worker (unique keys, `ON CONFLICT`, status-guarded updates, a per-job row
  lock), delayed retries through a delay queue (per-message TTL), a dead-letter queue for poison messages and exhausted retries,
  a **transactional outbox**, and a **reaper** for jobs that stop making progress.
- **UI:** Start Crawl, Job Details (polling, progress bar, collapsible tree with ratios and per-page links, cancel),
  History (paginated); loading and error states throughout.
- **Quality:** 162 tests – unit tests for normalization, ratio, link extraction, encoding detection and the SSRF policy; integration
  tests on local HTML fixtures against a real PostgreSQL (Testcontainers) covering the crawl, redelivery, concurrency,
  the outbox and recovery, and against a real RabbitMQ covering retry through the delay queue, dead-lettering and
  consumer recovery. Structured JSON logs with `JobId` / `CorrelationId`, health endpoints and Docker health
  checks, GitHub Actions CI (build, test, lint, image build).
- **Security:** an SSRF guard, since the service fetches arbitrary user-supplied URLs.

## Key choices

- **One message per page, not per job.** Retries, the DLQ and parallelism act on one page; a crash loses at most one
  page of work. Completion is detected with two counters updated in the same transaction as each page result.
- **The database is the source of truth; a message is only a pointer** to a `Queued` page row. Settings are read
  from the job row, so they cannot drift between messages, and every guarantee is enforced in SQL rather than by
  hoping a message arrives once.
- **Transactional outbox, relayed by the worker.** Tasks are written in the same transaction as the state that
  produced them and published afterwards (`FOR UPDATE SKIP LOCKED`, publisher confirms). Nothing can be committed
  without its task, and the API needs no broker: a job created while RabbitMQ is down simply starts when it is back.
- **No job stays `Running` forever.** A page whose task exhausts its retries is recorded as `Failed` before the
  message is dead-lettered; a reaper fails any job idle for 10 minutes while the worker was able to consume, as the last safety net.
- **Hand-written SQL for the worker's writes, EF Core for the rest.** The idempotency lives in the statements, so they
  are explicit; EF Core gives the model, migrations and simple reads.
- **Raw RabbitMQ.Client over MassTransit**, so the topology, acks, retry and DLQ are visible in a few small classes.

## Priorities under the time limit

1. The parts that are hardest to change later and that correctness depends on: message contract, schema, the
   worker's write transaction.
2. The logic the rubric weighs most, with unit tests: normalization and the ratio.
3. One integration test that proves a crawl finishes and that duplicate delivery is harmless.
4. API, UI, Compose, CI.
5. With the core working, the robustness gaps: outbox, dead-letter recording + reaper, SSRF guard, health checks.

## Trade-offs and what is not done

- **Polling** (1.5 s) instead of SSE / SignalR; the outbox relay also polls (500 ms) instead of using LISTEN / NOTIFY.
- **No metrics or tracing** yet – logs and health checks only.
- **No `robots.txt`, per-host rate limit, authentication, or JavaScript rendering.**
- Offset pagination for history (keyset is the next step; the index supports it).
- The API applies migrations on startup – convenient for a demo, not for multiple instances.
- Behind a TLS-intercepting proxy, HTTPS fetches fail inside the container (the failure is recorded on the job).
- A redirect from `https` to `http` is not followed, so such a page fails with `HTTP 301`; the cause and a proposed
  fix are in [DESIGN.md](DESIGN.md#redirects-from-https-to-http).

## Next steps

Metrics (queue depth, outbox backlog, DLQ size, fetch latency) and tracing across the message hop; `robots.txt` and
per-host politeness; SSE for progress; a small DLQ view with replay.
