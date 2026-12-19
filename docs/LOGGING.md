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
