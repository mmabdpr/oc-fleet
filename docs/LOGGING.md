# Structured logging budgets and limits

Audience: contributors changing the logging pipeline, its queue, or its
benchmarks. The limits live in `LogLimits` and `LogPipelineOptions`; the
catalog in `spec/logging/catalog.v1.json` is the wire contract. This page keeps
the budgets auditable next to the tests that enforce them.

## Pipeline limits

| Limit | Value | Source |
| --- | --- | --- |
| Record cap | 2,048 bytes | `LogLimits.RecordMaxBytes` |
| Frame cap | 65,536 bytes | `LogLimits.FrameMaxBytes` |
| Batch records | 64 | `LogLimits.BatchMaxRecords` |
| Batch delay | 25 ms | `LogLimits.BatchMaxDelayMilliseconds` |
| Producer queue | 512 records / 1 MiB | `LogQueueLimits.Producer` |
| Producer reserved lane | 64 records / 128 KiB | `LogQueueLimits.Producer` |
| Collector queue | 2,048 records / 4 MiB | `LogQueueLimits.Collector` |
| Collector reserved lane | 256 records / 512 KiB | `LogQueueLimits.Collector` |
| Retry attempts | 20 | `LogPipelineOptions.SinkRetryAttempts` |
| Retry delay | 50 ms | `LogPipelineOptions.SinkRetryDelay` |
| Retry budget | 1 s | `LogPipelineOptions.SinkRetryBudget` |
| Shutdown drain | 1 s | `LogPipelineOptions.DrainTimeout` |
| Pending flush generations | 4 | `LogPipeline.MaxPendingFlushGenerations` |

The reserved lane keeps warning and above records moving when the normal lane
is full. A flush freezes an ordinal boundary per lane; draining honors that
boundary before taking newer records so continuing high-severity traffic cannot
starve a record that was admitted before the flush request.

The first record of a lane is always admitted into a batch, even when its
conservative wire size alone exceeds the batch payload cap. A record is the
smallest unit a sink can receive, so a batch may exceed `MaxPayloadBytes` by at
most that first record; later records wait for the next batch, and every
multi-record batch stays within the cap.

## Performance budgets

`LoggingBenchmarkTests` asserts a CI-safe ceiling by default and a strict budget
when `OC_FLEET_STRICT_PERF=1` is set on the dedicated performance runner.

| Path | Budget | Notes |
| --- | --- | --- |
| Disabled admission | zero allocations; at most 20 ms for 200,000 calls | strict run, 100 ns per call; 2 s ceiling otherwise |
| Enabled admission | accepted p99 at most 20 µs | strict run; 20 ms CI ceiling otherwise |
| Filtered admission | p99 at most 20 µs | strict run; 20 ms CI ceiling otherwise |
| Sink throughput | at least 2,000 records per second | asserted on every run; sustained batches with a flush per batch |

These are design ceilings, not a claim that every host meets the final
production budget. The benchmark prints measured values so a regression is
visible in CI logs even when the wider ceiling passes.

## Failure accounting

Every accepted record is counted exactly once. Queue admission, filtering, and
drop decisions are exposed through `LogDropTelemetry`; a request that is
abandoned at the shutdown cutoff is counted as `ShutdownAbandoned`, and a batch
that the pump had already dequeued when the cutoff arrived is counted as
`ShutdownInFlight`. A sink failure after the cutoff never masks the unknown
outcome of that in-flight batch.

## Engine host instrumentation

The engine host owns exactly one logging pipeline. `Composition.CreateHost`
resolves the platform store layout and injects an engine-owned logging facade
into `EngineHost`; the host starts the pipeline lazily on the first request
loop, so constructing the host (including in tests and embedding tools) never
touches the user log directory. The pipeline is built with
`LoggingComposition.CreatePipeline` and the approved segmented JSONL store from
`LogStoreComposition.Create` at the default user-local root. The engine-level
starting point is recorded in `docs/CQRS.md`.

The host records these cataloged events:

| Event | Level | Content |
| --- | --- | --- |
| `logging.pipeline.start` / `logging.pipeline.stop` | info | engine process identity |
| `engine.host.start` / `engine.host.stop` | info | protocol version and bounded uptime |
| `engine.command.dispatch` | info | method token, outcome, duration, closed error code |
| `engine.query.dispatch` | debug | method token, outcome, duration, closed error code |
| `engine.user.action` | info | successful or failed command method token and outcome |
| `engine.request.rejected` | warn | closed request-shape reason and optional method token |
| `engine.logging.fallback` | warn | store busy or store unavailable |
| `logging.pipeline.dropped` | warn | new nonzero drop count per reason during the request loop and at shutdown |

Each request starts one correlation context, and every dispatch, rejection, and
user-action event recorded for that request shares it; lifecycle events use a
separate process context. The generic `tool` method is a wrapper over the
`fleet_*` operations: the host resolves `params.name` before labeling the
request, so a tool-wrapped command still emits a command dispatch and a user
action under the inner method token, while a tool-wrapped read stays a query
dispatch. Malformed wrappers stay labeled `tool` and are rejected as invalid
parameters.

Dispatch events carry only the method name, outcome, bounded duration, and a
closed error code from the catalog; request parameters, exception messages,
prompts, URLs, credentials, and payloads are never fields. The event field
rules live in `spec/logging/catalog.v1.json`, so an uncharted field or an open
error domain is rejected at producer admission and redaction revalidation.
Only request-shape failures (`invalid_request`, `invalid_params`, and
`unknown_method`) emit `engine.request.rejected`; a domain or internal failure
is reported once as the dispatch error and keeps the rejection warning narrow.

The request loop stays asynchronous and non-blocking: `TryEmit` is a bounded
queue admission, and request events are dropped and counted rather than waited
on. Lifecycle and shutdown-accounting events use a three-attempt, one
millisecond retry because they are emitted once at host start or shutdown, not
on the request path. Drop accounting is reported after each completed request
and again during shutdown, emitting only the growth since the previous report,
so a long-running process surfaces backpressure without repeating old totals.
Shutdown flushes the lifecycle order, reports the remaining drops, disposes the
bounded pipeline within its drain deadline, and then releases the single-writer
store lock.

If the store lock is already held by another engine process, or the store
cannot be opened, the host falls back to the no-op sink and emits
`engine.logging.fallback`. Because that sink cannot persist records, the host
also writes `oc-fleet-engine: structured logging disabled (<reason>)` to
standard error and exposes the closed reason through the logging facade; the
engine remains available with logging disabled for that process. Query and read
paths never take a logging write port: the
engine dispatch classifier is a pure query/command label, and the host observes
outcomes outside the engine graph. The guardrail in
`ArchitectureGuardrailTests` rejects any handler that depends on `ILogWrite`,
`IEngineLog`, or another logging port, and pins `EngineLog` to the logging
producer dependency rule.

## Quota probe diagnostics and retry policy

Quota probing is a command/refresh path; cached quota plan reads (`status` and
`fleet_status`) are query paths. The GUI RPC bridge classifies `quota` with its
command methods and rejects it on the read-only query port, matching the engine
dispatcher and preventing a GUI query action from invoking a cache-writing
probe. The probe command reaches the quota cache and diagnostics log only
through owned write ports, while the cached query handler
depends only on the clock, configuration reader, and cache reader. Guardrail
tests reject any query dependency on probe, cache-write, or diagnostics-log
ports, and source checks keep probe process and JSON-contract coupling inside
the narrow probe-result adapter wired at the composition root.

The adapter preserves each configured reviewer's probe `status`, exact `error`
code (for example `claude_timeout`, `ocx_timeout`, or
`checker_deadline_exceeded`), and `warnings` from
`models.<status_key>` into `ReviewerChoice` and the serialized quota plan, cache,
`fleet_quota` result, and `fleet_status` diagnostics. When a retry still fails,
the exact probe error code remains attached to the affected reviewer and the
plan reason instead of collapsing to bare `unknown`. A timed-out probe process
or missing models output is reported explicitly rather than silently treated as
healthy. Configured `quota_status_keys` (or `review_models`) are validated
against the model keys emitted by the probe; a mismatch records a clear
`config_errors` diagnostic in the plan, reason, cache, and status surface, so a
misaligned configuration does not degrade to silent `unknown`. Missing probe
models output yields the explicit `quota probe output has no models` error.

A transient probe failure (a timed-out process or a model/report error code for
a timeout) is retried at most once within the shared 45-second probe budget.
The retry timeout is capped to the remaining budget; nontransient failures are
not retried, and if the retry produces no parsable report the first report's
diagnostics are retained. `probe_attempts` records whether one or two attempts
were made. The configured probe executable/script is user-owned and outside
Fleet ownership: Fleet invokes it through the owned process port and does not
edit its timeout constants or probe policy. Operators who own the script
control its per-command timeout and overall deadline; Fleet bounds its own
retry around that contract.

The engine composition root wires the structured quota diagnostics adapter
through the owned filesystem port. Each probe command appends one bounded JSONL
entry to `.fleet/logs/loading.jsonl` with event `quota_probe`, the generated
timestamp, root, `probe_ok`/`probe_error`, `degraded`, `cached`, attempts, and
`config_errors` plus one bounded record per smart reviewer (`family`, `status`,
`rank`, `error`, `warnings`). The file rotates to `.1` past 5 MiB, and
diagnostics failures are swallowed so logging can never fail a probe or board
operation. Probe error strings, config errors, and reviewer warnings pass
through the shared redactor; raw probe stdout, stderr, command lines, prompts,
and secrets are never logged. The CLI's compatibility quota wrapper uses the
default no-op diagnostics sink, so structured `quota_probe` log entries are
emitted by the engine composition root. The plugin's `tool_end` loading entry
adds a whitelisted `quota` summary for `fleet_quota` with the same diagnostic
fields (including model error codes and warnings) without embedding raw tool
content. The closed engine event catalog is unchanged; cached query reads emit
neither a cache write nor a quota diagnostics entry.

## Persistent segmented JSONL store

The collector persists accepted records as canonical JSON lines in
owner-only, user-local storage outside the repository, the board directory,
backups, and sync state. The default root is:

| Platform | Root |
| --- | --- |
| macOS | `$HOME/Library/Application Support/oc-fleet/logging/` |
| Linux | `$XDG_STATE_HOME/oc-fleet/logging/` or `$HOME/.local/state/oc-fleet/logging/` |
| Windows | the local application data equivalent |

`LogStoreLayout` owns path resolution; an explicit root may be supplied by
the embedding host. The store contains `collector.lock`, `segments/`,
`positions.state`, and a `retired` marker when an old epoch is refused. It
never shares the board database, EF context, backups, or sync state.

### Segments and sidecar metadata

- Each producer identity has one active segment named
  `<proc>-<inst>-<YYYYMMDDHH>-<nnn>.ndjson.open`; a sealed segment drops the
  `.open` suffix. At most 32 identities are active.
- A record line is the exact schema-v1 `LogRecordJson` UTF-8 encoding plus a
  newline, at most 2,048 bytes. The storage sink stamps receipt time only; it
  preserves producer event time, sequence, instance, build, and correlation
  fields.
- `<segment>.meta.json` is a versioned sidecar written atomically. It carries
  the durable position runs, byte and record counts, sequence and time ranges,
  level counts, subsystem set, a 524,288-bit correlation Bloom filter, and a
  sealed SHA-256 digest. `position_runs` is the authoritative map from line
  order to global storage positions; a line index alone is never a position.
- Missing or unparseable metadata skips that segment; queries never recreate
  metadata on the read path. A sidecar that disappears when a seal renames the
  data file feeds the query retry path. Permission, sharing, and other I/O
  failures reading a sidecar, segment, or `positions.state` surface as
  `Unavailable` instead of silently skipping published records. Damage limited
  to optional pruning fields degrades to a full scan of the segment.

### Positions, visibility, and recovery

The sink is the single writer and the only allocator of 64-bit storage
positions. `positions.state` holds the committed `published_through`
watermark, the retention floor, and the store epoch. A batch commits only after
every touched segment and its metadata are durable: flush and fsync the
segment files, publish the sidecar maps, then atomically replace
`positions.state`. A failure before that replacement rolls the batch back; a
failure after it is post-commit and is counted rather than thrown.

A query reads `positions.state` before listing segments and re-reads it after
listing, before any segment metadata, so a concurrent retention pass that
deletes segments and advances the floor expires a cursor that would otherwise
fall between the old and new floor. It returns only published positions. A
cursor is the last position consumed plus the store epoch that produced it;
the next page starts above the position. A non-null cursor below the retention
floor, above the published watermark, or carrying a different store epoch
returns `Expired`, so an old cursor can never be reinterpreted in a retired or
re-created epoch. A missing store is an empty `Available` page. A transient
rename race is retried once and reported as `Busy`; a permission, sharing, or
other I/O failure is `Unavailable`. If a listed segment's sidecar disappears
because a seal renamed it after the listing, the query re-checks the data
listing and feeds the same retry/Busy path instead of dropping published
positions. Queries never emit, create storage, repair, prune, migrate, or touch
the board store.

The writer acquires the exclusive store lock before preparing any store
directory, so a second writer fails without changing the layout.

On startup the writer validates `positions.state` first. The store epoch must
be a generated 32-character lowercase hexadecimal token; anything else counts
as corrupt state. If the state is missing while segments exist, or corrupt, the
writer seals active segments `complete=false`, records the `retired` marker,
allocates nothing, and refuses appends until the host chooses a new empty store
root. Torn tails are handled meta-first: the writer narrows the sidecar map to
the largest complete published prefix, publishes it durably, and only then
truncates the file. A crash between an `.open` to sealed rename and the sealed
metadata rename is completed on the next start.

Rotation can seal a segment in the middle of a batch. If that batch later fails
before the state commit, the sealed segment may contain positions above the
committed watermark; rollback and reopen narrow it back to its committed
prefix, or delete a ghost-only segment, before any position is reused. If the
narrowing itself cannot be written, the writer refuses further allocation until
a reopen retries recovery, so a ghost record can never be served. Recovery
allocates above the maximum of the committed watermark and every intact sealed
or active position; a published position is never reused.

### Rotation and retention budgets

| Limit | Default |
| --- | --- |
| Segment size | 4 MiB |
| Active identities | 32 |
| Active segment bytes | 128 MiB |
| Sealed segments | 24 |
| Sealed segment bytes | 96 MiB |
| Accounted retained bytes | 224 MiB |
| Transient headroom | 32 MiB |
| Hard store cap | 256 MiB |
| Maximum receipt age | 7 days |
| Idle seal | 10 minutes |
| Query page size | 1..500 |

Rotation seals a segment when the next record would exceed 4 MiB, when the UTC
receipt date changes, or when the segment has been idle for ten minutes.
The writer's per-identity duplicate high-water is bounded to the retained
segments and the current epoch. A retention pass during batch admission prunes
instances whose last proof was deleted and the commit does not restore those
provisional entries. If retention deletes every segment that proves a sequence
was committed, a replay of that sequence can be accepted again after a
restart; logging delivery is best-effort and correctness never depends on
replay suppression.

Retention deletes sealed segments strictly oldest-first by first receipt time,
then first position, then file name. Age over seven days, accounted bytes over
224 MiB, sealed bytes over 96 MiB, and more than 24 sealed segments are
independent triggers; byte and count pressure may delete data younger than
seven days. Active segments and newer sealed segments are never deleted out of
order. A reader-owned segment is skipped while a page is open. When the budget
still cannot be met, the sink throws `LogStorePressureException` and the
pipeline drops and counts the batch through its normal bounded retry path.

The retention floor is the largest position whose every published predecessor
has been deleted, computed as the smallest retained first position minus one.
A cursor below the floor is `Expired`; a null cursor restarts at the oldest
retained record. The floor is committed only after segment unlinks are durable,
so a crash can leave it lower than the true boundary but never higher.

### Performance gates

`LogStorageBenchmarkTests` measures append throughput (at least 2,000 records
per second), commit visibility p95 (at most 250 ms), first page (at most
500 ms), selective query p95 (at most 150 ms over a 200 MiB store), and bounded
store bytes. CI runs a smaller fixture; the dedicated performance runner sets
`OC_FLEET_STRICT_STORAGE_PERF=1` for the absolute matrix:

```sh
OC_FLEET_STRICT_STORAGE_PERF=1 dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~LogStorageBenchmark"
```

The full coverage gate for the storage slice uses the core test project and the
board app test project, because the coverage checker pins the complete assembly
set. Build both solutions, collect both reports into one directory, then run the
checker:

```sh
dotnet restore OcFleet.slnx --locked-mode
dotnet restore apps/board-prototype/BoardPrototype.slnx --locked-mode
dotnet build OcFleet.slnx -c Release --no-restore
dotnet build apps/board-prototype/BoardPrototype.slnx -c Release --no-restore
rm -rf artifacts/coverage
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build   --collect:"XPlat Code Coverage" --results-directory artifacts/coverage
dotnet test apps/board-prototype/BoardPrototype.Tests/BoardPrototype.Tests.csproj   -c Release --no-build --collect:"XPlat Code Coverage"   --settings apps/board-prototype/coverlet.runsettings   --results-directory artifacts/coverage
python3 scripts/check_dotnet_coverage.py artifacts/coverage
```
