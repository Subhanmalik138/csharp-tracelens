# TraceLens — a tiny distributed tracing backend

TraceLens is a small, zero-dependency (beyond the .NET runtime) observability
backend: services POST spans to it, and it stores them, rebuilds the call
tree of each trace, and answers the questions an operator actually asks —
*which request was slow, where did the time go, which service is erroring?*

It is the kind of thing you would run next to a side project to learn how
tools like Jaeger work under the hood, without running Jaeger.

## What it does

- **Ingest spans** over HTTP (`POST /api/v1/spans`), OpenTelemetry-style:
  128-bit trace id, 64-bit span id, parent link, service, operation, start
  time, duration, status, tags.
- **Rebuild call trees** from out-of-order spans. Orphan spans (parent
  sampled out or never reported) become roots instead of being dropped.
- **Trace views**: nested JSON tree, ASCII waterfall in the terminal, and a
  **critical path** (the root-to-leaf chain where the trace's time went).
- **Search** traces by service, operation, minimum duration, status, or time
  range.
- **Per-service stats**: trace/span counts, error rate, p50/p95/p99 latency.
- **Deterministic head sampling**: the same trace id always gets the same
  decision, so a sampled-in trace is complete, not half missing.
- **Durable storage**: spans are appended to a JSONL journal and checkpointed
  to snapshots; a restart replays the journal, and a torn final line from a
  crash mid-append is truncated on recovery.
- **Retention**: prune traces that ended before a cutoff, via API or CLI.

## Design decisions

1. **All HTTP decisions live in `TraceApi`, not in the route handlers.**
   Parsing, validation, status codes and response shapes are plain static
   methods over `ITraceStore`, so they are unit-tested without a socket.
   `ServerHost` only maps results onto HTTP responses and owns the process
   lifecycle.
2. **Batches are atomic.** One invalid span rejects the whole batch with
   per-span errors. A buggy client cannot silently store half a trace.
3. **In-memory index + append-only journal.** Traces are few and queries are
   ad-hoc, so the whole working set lives in dictionaries; the journal is
   the durability story, not a query engine. Snapshots keep recovery fast
   and bound journal growth.
4. **Sampling is a pure function of the trace id** (SHA-256, first 8 bytes),
   not RNG state — decisions survive restarts and agree across replicas.
5. **No external packages in the runtime projects.** Only the test project
   pulls in xUnit. The server is ASP.NET Core minimal APIs on Kestrel.

## Project layout

```
TraceLens.sln
src/
  TraceLens.Core/     Span + Trace model, tree assembly, sampler,
                      percentiles, ITraceStore, JSONL journal store
  TraceLens.Server/   TraceApi (all HTTP decisions) + ServerHost (Kestrel)
  TraceLens.Cli/      `tracelens` command line (serve, ingest, trace,
                      search, services, prune, demo)
tests/
  TraceLens.Tests/    39 xUnit tests
```

## How to run

Requires .NET 8 SDK.

```bash
# Start the server (default port 5317, data in ./tracelens-data)
dotnet run --project src/TraceLens.Cli -- serve

# ...in another terminal, ingest the demo checkout trace (one failed payment)
dotnet run --project src/TraceLens.Cli -- demo

# ...and look at it
dotnet run --project src/TraceLens.Cli -- trace aa11bb22cc33dd44ee55ff6677889900

# Per-service latency and error rates
dotnet run --project src/TraceLens.Cli -- services

# Slow traces only
dotnet run --project src/TraceLens.Cli -- search --min-duration-ms 200
```

Or build once and use the binary directly:

```bash
dotnet build -c Release
./src/TraceLens.Cli/bin/Release/net8.0/TraceLens.Cli serve --port 5317
```

Every read command also works offline against the data directory, with no
server running:

```bash
tracelens demo --local --data ./tracelens-data
tracelens trace aa11bb22cc33dd44ee55ff6677889900 --local --data ./tracelens-data
```

### Ingesting your own spans

```bash
# JSONL file, one span object per line (or a JSON array / {"spans": [...]})
tracelens ingest spans.jsonl

# ...or POST directly
curl -X POST http://127.0.0.1:5317/api/v1/spans \
  -H 'Content-Type: application/json' \
  -d '{"spans": [{"traceId": "aa11bb22cc33dd44ee55ff6677889900",
                  "spanId": "1000000000000001",
                  "service": "api", "operation": "GET /x",
                  "startTime": "2026-12-01T19:00:00Z",
                  "durationMs": 120, "status": "ok",
                  "tags": {"http.route": "/x"}}]}'
```

### HTTP API

| Method | Endpoint | Description |
| ------ | -------- | ----------- |
| `GET` | `/health` | Liveness + trace/span counts |
| `POST` | `/api/v1/spans` | Ingest a batch `{"spans": [...]}` → 202, or 400 with per-span errors |
| `GET` | `/api/v1/traces/{traceId}` | One trace as a nested call tree (+ summary, critical path) |
| `GET` | `/api/v1/traces` | Search: `?service=&operation=&minDurationMs=&status=&since=&until=&limit=` |
| `GET` | `/api/v1/services` | Per-service latency (p50/p95/p99) + error rates |
| `POST` | `/api/v1/admin/prune` | `{"before": "<ISO 8601>"}` drops old traces |

### Options

`serve` accepts `--port` (default `5317`), `--bind` (default `127.0.0.1`),
`--data` (default `tracelens-data`) and `--sample-rate` (0–1, default `1`).
Each also has a `TRACELENS_*` environment variable (`TRACELENS_PORT`,
`TRACELENS_DATA`, `TRACELENS_SAMPLE_RATE`, `TRACELENS_ENDPOINT`).

## How to run tests

```bash
dotnet test
```

39 tests: span validation, tree assembly (orphans, cycles, ordering),
critical path, deterministic sampling, journal recovery (including torn
final lines and snapshot-only recovery), search filters, service stats,
API decisions (202/400/404), and CLI rendering/file parsing.

## Tech stack

- C# 12 / .NET 8, ASP.NET Core minimal APIs (Kestrel)
- `System.Text.Json` throughout; zero runtime dependencies
- xUnit for tests

## License

MIT — see [LICENSE](LICENSE).
