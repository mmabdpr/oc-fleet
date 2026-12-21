# Structured logging budgets and limits

Audience: contributors changing the logging pipeline, its queue, or its
benchmarks. The limits live in `LogLimits` and `LogPipelineOptions`; the
catalog in `spec/logging/catalog.v1.json` is the wire contract. This page keeps
the budgets auditable next to the tests that enforce them.

## Pipeline limits

| Limit                     | Value                 | Source                                   |
| ------------------------- | --------------------- | ---------------------------------------- |
| Record cap                | 2,048 bytes           | `LogLimits.RecordMaxBytes`               |
| Frame cap                 | 65,536 bytes          | `LogLimits.FrameMaxBytes`                |
| Batch records             | 64                    | `LogLimits.BatchMaxRecords`              |
| Batch delay               | 25 ms                 | `LogLimits.BatchMaxDelayMilliseconds`    |
| Producer queue            | 512 records / 1 MiB   | `LogQueueLimits.Producer`                |
| Producer reserved lane    | 64 records / 128 KiB  | `LogQueueLimits.Producer`                |
| Collector queue           | 2,048 records / 4 MiB | `LogQueueLimits.Collector`               |
| Collector reserved lane   | 256 records / 512 KiB | `LogQueueLimits.Collector`               |
| Retry attempts            | 20                    | `LogPipelineOptions.SinkRetryAttempts`   |
| Retry delay               | 50 ms                 | `LogPipelineOptions.SinkRetryDelay`      |
| Retry budget              | 1 s                   | `LogPipelineOptions.SinkRetryBudget`     |
| Shutdown drain            | 1 s                   | `LogPipelineOptions.DrainTimeout`        |
| Pending flush generations | 4                     | `LogPipeline.MaxPendingFlushGenerations` |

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

| Path                          | Budget                                                                                          | Notes                                                                      |
| ----------------------------- | ----------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------- |
| Disabled admission            | zero allocations; at most 20 ms for 200,000 calls                                               | strict run, 100 ns per call; 2 s ceiling otherwise                         |
| Enabled admission             | accepted p99 at most 20 µs                                                                      | strict run; 20 ms CI ceiling otherwise                                     |
| Filtered admission            | p99 at most 20 µs                                                                               | strict run; 20 ms CI ceiling otherwise                                     |
| Sink throughput               | at least 2,000 records per second                                                               | asserted on every run; sustained batches with a flush per batch            |
| Producer CPU                  | at most 250 µs per record in a strict run; 5 ms CI ceiling                                      | `Process.TotalProcessorTime` over 20,000 records with chunked flushes      |
| Drained managed memory        | at most 512 KiB retained in a strict run; 8 MiB CI ceiling                                      | `GC.GetTotalMemory(true)` after warmup and flush with the no-op sink       |
| Stalled-sink retention        | queue hard-capped at 512 records / 1 MiB; retained managed heap at most 2 MiB strict, 16 MiB CI | blocked sink; excess admissions are counted drops                          |
| Store append CPU              | at most 5 ms per record in a strict run; 20 ms CI ceiling                                       | `Process.TotalProcessorTime` over 2,048 records in 64 KiB segments         |
| Store retained bytes          | at most 768 KiB in a strict run; 2 MiB accounted ceiling in CI                                  | append, idle seal, and retention with at most 4 sealed segments            |
| Store retained managed memory | at most 2 MiB in a strict run; 16 MiB CI ceiling                                                | `GC.GetTotalMemory(true)` after seal and retention                         |
| Store segment bound           | no open segment and at most 4 sealed segments after retention                                   | 64 KiB policy with a 512 KiB sealed-byte budget and 2 MiB accounted budget |

The queue hard limit is always 512 records and 1 MiB for the producer lane, with
64 reserved records and 128 KiB reserved bytes; the stalled-sink test asserts
those limits rather than trusting them. Retention also bounds the sealed
segment count to the configured policy maximum and removes every open segment
after an idle seal.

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

The producer path never throws for a sink fault. `TryEmit` returns the admission
decision, and the pump retries a failed batch within the pipeline's configured
attempts, delay, and retry budget. When retries are exhausted or the budget
expires, the batch is dropped and counted against `SinkFailure` or
`SinkTimeout`; queue pressure is counted against `QueueFull` or
`QueueContention`, filtering against `BelowMinimumLevel` or `InvalidEvent`, and
shutdown against `Stopped`, `ShutdownAbandoned`, or `ShutdownInFlight`. This
holds for real-filesystem faults as well as logical sink failures: a read-only
segments directory, a store root replaced by a file, and a retention policy
that cannot meet its pressure budget all become counted drops without an
exception on the producer path.

`LogPipeline.Stats()` reports accepted, filtered, dropped, batch, sink-failure,
queue, and per-reason drop counters. `LogStorageCounters.Snapshot()` reports
storage-side pressure, revalidation, duplicate, identity rejection, pinned
retention, corrupt segment, and post-commit failure counts. These counters are
the operational surface for a host embedding the pipeline; no separate log
query or maintenance CLI is required.

## Operations and retention controls

An embedding host configures storage at its composition root with
`LogStoreComposition.Create`, optionally supplying a `LogRetentionPolicy`; the
engine uses `LogStoreLayout` defaults and the default retention policy. A host
may tighten segment size, active identity or byte limits, sealed segment count
or bytes, accounted bytes, transient headroom, the hard store cap, maximum
receipt age, or idle seal age through that policy without changing the read
path. Pipeline limits, retry attempts, retry delay, retry budget, shutdown drain,
and minimum level are likewise supplied through `LogPipelineOptions` to
`LoggingComposition.CreatePipeline`.

Retention runs during admission and idle sealing. Sealed segments are deleted
strictly oldest-first; active segments are never deleted to satisfy a budget, a
segment leased by an open query page is skipped, and the retention floor
advances only after unlinks are durable. When the policy still cannot be met,
the sink throws `LogStorePressureException`, the pipeline counts a sink failure,
and the batch is eventually dropped without reaching the producer. If the
engine cannot open its store or lock at startup, it falls back to the no-op sink
and standard-error notice described below instead of failing requests. An
operator diagnosing a full or damaged store inspects the counters and the
standard-error fallback notice rather than expecting a command to repair,
prune, or migrate the store; storage is only written by the single writer lease.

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

| Event                                              | Level | Content                                                                   |
| -------------------------------------------------- | ----- | ------------------------------------------------------------------------- |
| `logging.pipeline.start` / `logging.pipeline.stop` | info  | engine process identity                                                   |
| `engine.host.start` / `engine.host.stop`           | info  | protocol version and bounded uptime                                       |
| `engine.command.dispatch`                          | info  | method token, outcome, duration, closed error code                        |
| `engine.query.dispatch`                            | debug | method token, outcome, duration, closed error code                        |
| `engine.user.action`                               | info  | successful or failed command method token and outcome                     |
| `engine.request.rejected`                          | warn  | closed request-shape reason and optional method token                     |
| `engine.logging.fallback`                          | warn  | store busy or store unavailable                                           |
| `logging.pipeline.dropped`                         | warn  | new nonzero drop count per reason during the request loop and at shutdown |

Each request starts one correlation context, and every dispatch, rejection, and
user-action event recorded for that request shares it; lifecycle events use a
separate process context. A request may supply an optional top-level
`correlation_id` string containing 32 lowercase nonzero hexadecimal
characters; when present, that value becomes the request correlation id so an
upstream caller can join its trace to the engine events. An absent, null, or
blank property receives a fresh 128-bit trace id, and a malformed or all-zero
value is rejected as `invalid_request` before any engine dispatch. The generic
`tool` method is a wrapper over the
`fleet_*` operations: the host resolves `params.name` before labeling the
request, so a tool-wrapped command still emits a command dispatch and a user
action under the inner method token, while a tool-wrapped read stays a query
dispatch. Malformed wrappers stay labeled `tool` and are rejected as invalid
parameters.

Dispatch, user-action, and rejection records also carry the top-level
`WorkspaceRef`, `TaskRef`, and `SessionRef` pseudonyms when the request
identifies a workspace root, a task-scoped method's task id (or `task_id` for
`assume`, including an unwrapped tool input), or an optional `session`
parameter. These identifiers are never recorded raw and never become event
attributes: the engine logging facade hashes them through the owned
`ILogRefHasher` port. The diagnostics adapter stores a 32-byte random
installation salt in `refs.salt` under the log store root, owned by the same
single writer that opens the store. Hashing uses domain-separated
HMAC-SHA256 inputs for workspace, task, and session refs and truncates the MAC
to 128 bits rendered as 32 lowercase hexadecimal characters; an all-zero
digest is omitted. The writer reuses the existing salt when present and
creates it owner-only only while holding the store lease. A missing salt
produces no reference (never a raw identifier or an in-memory fallback key),
and non-writer readers may only read an existing salt. Corrupt salts or other
non-missing read failures surface the unavailable store fallback instead of
silently rotating the key.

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
`ILogRefHasher`, `IEngineLog`, `IEngineLogIngress`, or another logging port,
and pins `EngineLog` and `EngineLogIngress` to the logging producer dependency
rule. Query handlers receive no logging port.

### Engine log ingress

The engine exposes one write-only cross-process command, `log_ingest`, handled
by the host request loop before query/command dispatch classification. It
never reaches `FleetEngine.Dispatch` and emits no `engine.command.dispatch`,
`engine.user.action`, or `engine.request.rejected` record of its own; malformed
requests return a structured error response without self-logging. `log_ingest`
is not a query method. `ping` advertises the additive `capabilities:
["log_ingest"]` field while the engine protocol stays at version 12, so
upstream clients gate ingestion on the advertised capability instead of sending
batches to an older engine.

`log_ingest` parameters are a closed object:

| Field     | Rule                                                                                |
| --------- | ----------------------------------------------------------------------------------- |
| `root`    | optional string workspace root; resolved against the request root or engine default |
| `origin`  | required closed string `plugin`, `gui`, or `tui`                                    |
| `records` | required array of at most 64 records                                                |

The parameters payload is capped at 65,532 bytes and each raw record at 2,048
bytes. Each record is a closed object with `event` (required catalog event
code), optional `level`, `outcome`, and `dur_us`, optional client tracing
fields `corr` (32 lowercase nonzero hexadecimal characters), `span`, and
`parent` (16 lowercase nonzero hexadecimal characters), optional raw `task`
(`[A-Za-z0-9._-]`, 1 to 32 characters) and `session`
(`[A-Za-z0-9._:-]`, 1 to 64 characters), and required closed `attrs` mapped by
the catalog event. Unknown events, extra or duplicate fields, client-supplied
`origin` attributes, free text outside closed catalog values, oversize records
or payloads, invalid raw task/session identifiers, and malformed attributes
reject that record and count it as dropped; a rejected record is never
partially stripped or admitted. The engine never trusts client-supplied
process, instance, build, timestamp, or sequence fields: those are engine
stamped by the logging pipeline as process `engine`, the runtime instance,
build version, timestamp, and monotonic sequence. `origin` is stored as a
closed catalog attribute on the record and is diagnostic channel attribution,
not authentication or a security boundary.

The engine hashes the resolved workspace root and valid raw `task` and
`session` identifiers through `ILogRefHasher` using the same `refs.salt`
domain-separated HMAC scheme as dispatch events. A null or all-zero hash omits
that reference; raw identifiers are never stored or logged. Present valid
`corr`, `span`, and `parent` values are preserved; an absent parent span is
allowed. If correlation, span, or parent is absent or malformed, the record
starts a fresh `LogCorrelation.NewRoot()` while keeping the hashed workspace,
task, and session references. The response is a counters-only acknowledgment
of `accepted`, `filtered`, `dropped`, `stored`, and `min_level`: each admitted
record calls `ILogWrite.TryEmit` once, with no retry or sleep, and the
engine-owned `IEngineLogIngress` port is the single holder of `ILogWrite` and
`ILogRefHasher` for ingress.

`stored` is true only when this engine process holds the persistent writer
store. A second engine process sharing the store keeps the no-op sink fallback
described above, so its `log_ingest` returns `stored: false` and records are
lost; there is no forwarding or second writer. Drop accounting reaches a
persistent store only through the engine that holds the writer lease.

### Plugin log producer

The plugin owns one bounded producer port, `PluginLog`, for the plugin logging
command path. Its typed catalog module `plugin/src/log-catalog.generated.ts` is
generated deterministically from `spec/logging/catalog.v1.json` by
`plugin/scripts/gen-log-catalog.mjs`; the generated file is Prettier-conformant
and parity-tested against the shared catalog. Producers never submit free text
outside closed catalog events, fields, and values.

`PluginLog.enqueue(origin, record, root)` validates a record against the
generated catalog and returns immediately without awaiting transport, so request
and dispatch loops are never blocked by logging. The queue is capped at 256
records or 64 KiB: a 224-record / 56 KiB normal lane plus a reserved 32-record /
8 KiB error lane for `ui.error`, error/fatal records, and
`logging.ingress.dropped` summaries. Overflow drops the incoming record with
closed reason `queue_full`. Flushes run every 25 ms or when 64 records are
queued, whichever comes first. Each queued entry carries its `origin` and
validated workspace `root`; a flush dequeues at most 64 contiguous records for
one `origin` and `root`, and only one batch overall is in flight at a time, so
multi-workspace logs never mix attribution.

`EngineClient.ingest(records, origin, root)` is the plugin's write path to the
engine's `log_ingest` command, carrying the validated target `root` and channel
`origin` in the request envelope. It never spawns an engine, never changes the
engine idle-stop timer, and never restarts the engine. With no attached child
it drops with `no_engine`. The client caches the additive `log_ingest`
capability from `ping`/`ensure` replies for the current child and clears the
cache when that child stops, exits, or is replaced; when the cache lacks the
capability, ingest drops with `no_capability`. An engine that answers
`unknown_method` to ingest marks the capability absent for that child, counts
the batch as `rejected`, and does not restart. Ingest uses its own roughly
one-second request timeout and maps timeouts, write failures, and malformed
replies to `transport_error`, other engine errors to `rejected`, and a
concurrent ingest to `engine_busy`.

A `stored: false` reply (for example from a second engine process holding the
no-op sink) drops the batch as `store_unavailable` and starts exponential
backoff from 1 second, doubling up to 60 seconds, while the next batch waits
for the backoff window. A successful `stored: true` reply resets the backoff.
Records sent to a second engine are lost because only the engine holding the
writer lease reaches a persistent store.

Drop reasons are closed to `no_engine`, `no_capability`, `queue_full`,
`engine_busy`, `rejected`, `transport_error`, and `store_unavailable`. Each
drop increments cumulative counters and queues a bounded
`logging.ingress.dropped` summary carrying the affected record's channel
`origin`, the reason, and the count. Summaries use the reserved lane, are not
themselves counted as dropped user records, and reach persistent storage only
when the engine holds the writer lease; if the engine stays unavailable the
summaries can also be dropped without recursive drop summaries.

The server exposes distinct closed handlers `gui_log` and `tui_log` that accept
only `{root, records}` with at most 64 catalog-validated records. Each handler
hardcodes its own `gui` or `tui` origin server-side and never reads a client
origin field. Channel `origin` is diagnostic attribution, not authentication
or a security boundary. The generic `call` handler rejects `log_ingest`,
`gui_log`, and `tui_log` with a closed `method_not_allowed` error before any
engine call. Outward `ping` and `ensure` replies keep the strict protocol-12
schema and strip the additive `capabilities` field. The server emits closed
`plugin.rpc.call`, `plugin.port.call`, `plugin.engine.lifecycle`, and
`plugin.tick` events through `PluginLog`; the engine client emits
`plugin.engine.lifecycle` (`spawn`, `ready`, `restart`, `stop`, `exit`) through
the same port. The plugin no longer writes `.fleet/logs/loading.jsonl` and
`ping`, `ensure`, and `status` replies no longer include the legacy
`loading_log` field (the server, GUI, and TUI ship together, so this is an
intentional removal from the RPC output contract).

The GUI main process forwards `FleetGui.log` batches through the distinct
`gui_log` RPC path, and both the GUI and TUI emit closed `ui.action.invoke`,
`ui.view.open`, and `ui.error` events fire-and-forget without blocking or
altering their read/control paths. The legacy `call` method value `log` is a
side-effect-free tombstone: it returns `{result: {ok: true}}` without writing a
log record, calling the engine, or mutating board/session state. The tombstone
stays for one release so a stale GUI does not send `log` to the engine as an
unknown method and trigger an engine restart.

Interaction-boundary coverage is pinned by a checked manifest. Every registered
RPC method (`FleetRpc.methods`) maps to `plugin.rpc.call`, and every registered
shared UI command or emitted GUI/TUI action token maps to `ui.action.invoke`. A
contract test derives the registered methods and actions from the live RPC,
command, and GUI/TUI registries, rejects any missing or stale manifest entry,
and validates every manifest target against the closed catalog. Adding an RPC
method or UI action without a catalog event therefore fails the test suite. The
manifest records interaction-boundary events; it is not literal per-function
instrumentation.

`tracedPort` is the owned port decorator used at composition seams. It emits one
trace-level `plugin.port.call` record carrying normalized `port` and `method`
tokens before delegating to the original method, without mutating the target or
changing its receiver, arguments, return value, or thrown error. The engine
composition seam wraps `ensure_compatible`, `call`, `ping`, and `ensure` through
this decorator; raw engine ingest stays on the transport path to avoid recursive
logging. Query paths emit logs only through the owned `PluginLog` write port and
never mutate board, session, or host-storage state. Guardrail tests verify that
read-only RPCs and query tools leave those states untouched, reject manual
`plugin.port.call` emissions and direct engine port calls that bypass the
decorator, and keep pure-core runtime imports inside the pure-core boundary so
unowned coupling is rejected.

CLI, daemon, and standalone board-application logging are not part of catalog
v1.1. They are deferred to a separate follow-up collector/spool owner; no
`board.*` events are defined, and `FatalSpool` and other unused limits remain
outside the v1.1 logging scope until that owner defines them.

### Catalog v1.1 closed events

The shared catalog at `spec/logging/catalog.v1.json` and the compiled
`LogCatalog.CreateCore()` add the approved closed events: `plugin.rpc.call`,
`plugin.engine.lifecycle`, `plugin.tick`, `plugin.port.call` (trace level),
`ui.action.invoke`, `ui.view.open`, `ui.error`, and `logging.ingress.dropped`
with closed `origin`, bounded `reason`, and nonnegative `count` attributes.
Every field is a closed enum, bounded integer, or bounded token; `origin` is
closed to `plugin`, `gui`, and `tui`, and `logging.ingress.dropped` reasons are
closed to `no_engine`, `no_capability`, `queue_full`, `engine_busy`,
`rejected`, `transport_error`, and `store_unavailable`. No `board.*` events are
defined. Workspace, task, and session references remain top-level record
fields, not catalog attributes, and no open free-text attribute is admitted.
The shared golden wire fixture `tests/OcFleet.Tests/golden-ingress-batch.v1.json`
covers every catalog v1.1 event and can be replayed unchanged by upstream
producers and process tests.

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
a timeout) is retried at most once within one shared 45-second monotonic probe
deadline. Two seconds of that deadline are reserved as reply headroom for cache
persistence and response serialization, so probe attempts share a 43-second
budget. The first attempt is capped at 30 seconds, leaving room for the single
direct retry; the retry timeout is capped to the remaining monotonic budget, and
wall-clock jumps cannot extend or exhaust that budget. The monotonic deadline
starts before configuration and cache reads so slow setup also comes out of the
shared budget; when setup leaves no usable attempt budget, the probe is skipped
without launching a process and the plan records `quota probe budget exhausted
before launch` with zero attempts. Nontransient failures are not retried, and
if the retry produces no parsable report or only a partial model map, the first
report's model diagnostics are retained for every mapped reviewer the retry did
not report. Fields the retry does report replace the first attempt's values, so
a healthy retry remains healthy while an omitted mapped reviewer keeps its
exact first error and warnings. A retry entry that neither resolves the model
(exact `ok`, `low`, or `exhausted` status or a replacement error code) nor
supplies replacement evidence (for example an empty object, null value, a bare
`unknown`, or status-only `error` without an error code) is treated as
inconclusive, so it cannot erase the first attempt's diagnostics, warnings, or
healthy status. Planning ranks statuses with the same exact values, so
whitespace- or case-variant statuses stay unresolved for both retry merging and
reviewer ranking. A warning-only first snapshot also survives an empty retry
entry. `probe_attempts`
records whether zero, one, or two attempts were made. The configured probe
executable/script is user-owned and outside Fleet ownership: Fleet invokes it
through the owned process port and does not edit its timeout constants or probe
policy. Operators who own the script control its
per-command timeout and overall deadline; Fleet bounds its own retry around
that contract.

The owned process adapter also bounds cleanup and pipe drain after a timeout or
exit so a stuck child process or inherited pipe cannot stall the serial engine
tool loop past the quota deadline. The 250-millisecond cleanup budget covers
both tree termination and the wait for process exit: tree termination and every
capture run on independent dedicated background workers rather than the shared
thread pool, so synchronous process callers that occupy all pool workers cannot
starve kill or capture progress. A stalled termination is not awaited past the
budget and the owned process session is disposed only after that task finishes,
and a failed termination is swallowed so the timeout result and partial output
are preserved. Pipe drain waits at most 750 milliseconds. Each Unix pipe reader
is owned by the system process adapter and wraps the inherited pipe descriptor
in a poll-based cancellable stream instead of a blocking stream read. Disposing
a blocking process reader cannot interrupt a pending read while an inherited
descendant keeps the write end open; each reader polls with a short native wait
and checks the drain cancellation token and disposal on every iteration, so
both capture workers stop within the remaining drain budget and can be joined
within it even when the pipe never reaches EOF and its writer stays open.
Both stdout and stderr captures start independently before the process wait
begins, so a continuously readable producer cannot starve stderr capture or the
exit timeout. The process session explicitly owns and disposes the original
standard-output and standard-error readers it takes over, and an in-flight native
read keeps its reader lease open until the read completes; repeated commands and
inherited-writer cancellations therefore do not leak pipe descriptors. Windows
retains the platform process readers. `OutputCaptureStopped` reports
whether both capture workers were confirmed terminated within that bound.
Incomplete capture is fail-closed for shared process callers: the result
reports a nonzero exit code with `OutputIncomplete`
set instead of looking like a clean success, while preserving any partial
stdout/stderr that was already captured. Stream read failures during cleanup
keep the captured output and never propagate out of the adapter. The quota
probe adapter explicitly consumes that partial output, parses its partial JSON,
and reports an incomplete non-timeout capture as the transient
`quota probe output was incomplete` error; a timed-out capture reports
`quota probe timed out` while retaining the partial model diagnostics. The
combination of the 43-second attempt budget and 1 second of worst-case cleanup
leaves at least 1 second of the 45-second deadline for the reply.

The engine composition root wires the structured quota diagnostics adapter
through the owned filesystem port. Each probe command enqueues one bounded JSONL
entry to `.fleet/logs/loading.jsonl` with event `quota_probe`, the generated
timestamp, root, `probe_ok`/`probe_error`, `degraded`, `cached`, attempts, and
`config_errors` plus one bounded record per smart reviewer (`family`, `status`,
`rank`, `error`, `warnings`). Enqueue is nonblocking and keeps at most 64
pending entries in FIFO order; overflow is dropped instead of blocking the probe
reply, and a bounded background drain running on a dedicated worker thread rather
than the shared thread pool performs the filesystem writes, so a saturated pool
cannot delay the host's shutdown drain. The file rotates to `.1` past 5 MiB, and
diagnostics preparation or filesystem failures are swallowed so logging can
never fail a probe or board operation. Probe error
strings, config errors, and reviewer warnings pass through the shared redactor;
raw probe stdout, stderr, command lines, prompts, and secrets are never logged.
The engine host owns a bounded shutdown drain (2 seconds) for the quota
diagnostics writer in its finally path after the input stream reaches EOF, so
an accepted `quota_probe` entry queued immediately before shutdown is flushed
before the host returns. The plugin's normal stop and engine replacement close
the child's stdin instead of sending an immediate termination signal, which
delivers that EOF and lets the host drain before exiting; a bounded grace timer
(5 seconds) still sends a forced termination signal if the child does not exit
within the grace period. The drain waits only for the already-bounded queue and
never blocks enqueue; if the sink is still stalled at the drain bound, shutdown
continues without failing the host. The plugin transport deadline remains 600
seconds, well above the 45-second probe budget and 2-second host drain, so a
quota reply and its flushed diagnostics fit inside one client tool call. The
CLI's compatibility quota wrapper uses the default no-op diagnostics sink, so
structured `quota_probe` log entries are emitted by the engine composition
root. The plugin no longer mirrors `fleet_quota` results into a legacy
`tool_end` loading entry; the engine remains the owner of the `quota_probe`
diagnostics file. The closed engine event catalog is unchanged; cached query
reads emit neither a cache write nor a quota diagnostics entry.

## Persistent segmented JSONL store

The collector persists accepted records as canonical JSON lines in
owner-only, user-local storage outside the repository, the board directory,
backups, and sync state. The default root is:

| Platform | Root                                                                          |
| -------- | ----------------------------------------------------------------------------- |
| macOS    | `$HOME/Library/Application Support/oc-fleet/logging/`                         |
| Linux    | `$XDG_STATE_HOME/oc-fleet/logging/` or `$HOME/.local/state/oc-fleet/logging/` |
| Windows  | the local application data equivalent                                         |

`LogStoreLayout` owns path resolution; an explicit root may be supplied by
the embedding host. The store contains `collector.lock`, `segments/`,
`positions.state`, `refs.salt` (the 32-byte owner-only reference-hash salt
created only by the writer on successful store open), and a `retired` marker
when an old epoch is refused. It never shares the board database, EF context,
backups, or sync state.

### Query port and read-only layout

`ILogQuery.ReadPage(LogFilter filter, LogCursor? cursor, int limit)` returns an
immutable `LogPage(Records, Next, Status)` and is the only read port for
persisted records. `LogStoreComposition.Create` wires the real
`JsonlLogQuery` over the same root as the writer; callers use the returned
`.Query` component directly. There is no log-query CLI or engine method in
this boundary, and the read port adds none.

`LogFilter` narrows by `MinimumLevel`, `Subsystem`, `CorrelationId`, `TaskRef`,
`Since`, and `Until`. `limit` is 1 to 500 records. `LogPage.Status` is
`Available` for an ordinary page, `Expired` when a cursor is below the
retention floor, above the published watermark, or bound to another store
epoch, `Busy` for a transient listing race retried once, and `Unavailable` for
permission, sharing, or other I/O failures. A missing store returns an empty
`Available` page. `Next` is an opaque cursor over storage order; pass it back
to continue after the last returned position.

The persisted layout read by the query is the store root's `segments/`
directory (`<segment>.ndjson[.open]` data files and `<segment>.meta.json`
sidecars) plus the root's `positions.state` watermark, retention floor, and
store epoch. Reads require no writer lease, take shared read access, and
snapshot no mutable state: a query never emits, starts a writer, creates a
directory or file, repairs or prunes metadata, rotates or seals a segment,
migrates storage, changes `positions.state`, or reads or creates `refs.salt`.
The read-path tests snapshot
segment bytes, sidecars, and `positions.state` before and after `ReadPage` and
assert that every byte is unchanged.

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

| Limit                    | Default    |
| ------------------------ | ---------- |
| Segment size             | 4 MiB      |
| Active identities        | 32         |
| Active segment bytes     | 128 MiB    |
| Sealed segments          | 24         |
| Sealed segment bytes     | 96 MiB     |
| Accounted retained bytes | 224 MiB    |
| Transient headroom       | 32 MiB     |
| Hard store cap           | 256 MiB    |
| Maximum receipt age      | 7 days     |
| Idle seal                | 10 minutes |
| Query page size          | 1..500     |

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

`LoggingBenchmarkTests` and `LogStorageBenchmarkTests` carry the
`Category=Benchmark` trait. Their default run asserts CI-safe ceilings on every
push. The workflow runs the default benchmark gate after the coverage test
step:

```sh
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build --filter "Category=Benchmark" --logger "trx;LogFileName=benchmark.trx" --results-directory artifacts/benchmark
```

The workflow counts tests recorded in `artifacts/benchmark/**/*.trx` and fails
when the filter matched zero tests, so a renamed or missing benchmark cannot
silently disable the gate. Strict budgets are reserved for the dedicated
performance runner and are never enabled in CI:

```sh
OC_FLEET_STRICT_PERF=1 dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~LoggingBenchmark"
OC_FLEET_STRICT_STORAGE_PERF=1 dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~LogStorageBenchmark"
```

The logging benchmarks measure disabled, enabled, and filtered admission p99,
sustained sink throughput, producer CPU per record from
`Process.TotalProcessorTime`, drained managed memory from
`GC.GetTotalMemory(true)`, and a stalled-sink queue bounded to 512 records /
1 MiB with retained managed memory bounded. The storage benchmarks measure
append throughput (at least 2,000 records per second), commit visibility p95
(at most 250 ms), first page (at most 500 ms), selective query p95 (at most
150 ms over a 200 MiB store), append CPU per record, retained bytes and managed
memory, and a bounded sealed segment count with no open segment after idle
seal and retention. The exact strict and CI ceilings are listed in the
performance budget table above and in the log messages each benchmark prints.

The focused real-sink and engine-process gate exercises failure and process
boundaries that do not belong in the benchmark filter:

```sh
dotnet test tests/OcFleet.Tests/OcFleet.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~LoggingRealSink|FullyQualifiedName~EngineLoggingProcess"
```

`LoggingRealSinkStressTests` runs concurrent producers through the real
`LoggingComposition.CreatePipeline` into a real `LogStoreComposition.Create`
store on a temporary root, reads mixed-severity records back in order through
`ILogQuery.ReadPage`, and asserts the queue bounds, drop counters, and read-path
byte stability. Its real-filesystem fault cases cover a read-only segments
directory, a store root replaced by a file, and a tiny retention policy that
rotates segments and forces `LogStorePressureException`; each asserts the
producer path observed no exception and the drop was counted.

`EngineLoggingProcessTests` is the local-install verification resolution for
persisted engine records. It starts the built `oc-fleet-engine.dll` over stdio
with `HOME` and `XDG_STATE_HOME` pointed at temporary directories, so
`LogStoreLayout` resolves the engine's default store inside the test's
isolated user state instead of the operator's real log directory. It sends one
`ping` query and one `loop_pause` command, closes standard input, and asserts
exit code zero. It then reopens the resolved default root with
`LogStoreComposition.Create(...).Query` and asserts that the `ping` request
persisted its default-level debug `engine.query.dispatch` record alongside the
command dispatch record. This verifies the default local engine logging path
without adding a log-query CLI command; the process variant is skipped on
Windows because that platform's default root is local application data rather
than `HOME`/`XDG_STATE_HOME`.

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
