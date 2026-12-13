# Plugin contract suites

These modules hold the reusable contract suites for the plugin's shared ports.
They are not standalone test files: the node test runner loads `test/*.test.ts`,
and the collaboration tests import a `define*Contracts()` function from here so
the suite registers in that file's run. The .NET equivalents live in
`tests/OcFleet.Tests/Contracts`.

## The factory pattern

`contract-suite.ts` registers one test per implementation and case. A port
module exports a `define*Contracts()` function that supplies:

- one factory per implementation clients can receive (the real Node adapter and
  the exported fake), and
- the semantic cases clients rely on.

The same cases run against every implementation, so a fake cannot drift away
from the adapter it replaces. Every case is a complete Arrange-Act-Assert body;
the factory only builds the fixture.

| Port | Production adapter | Fakes and doubles | Contract suite |
| --- | --- | --- | --- |
| `PluginFilesystem` | `nodeFilesystem` | `memoryFilesystem`; `missingFileFilesystem`, `existingLeaseFilesystem`, `readOnlyFilesystem` crash doubles | `filesystem.ts` |
| `EngineClock` | `nodeClock` | `memoryClock` | `engine-ports.ts` |
| `PluginIds` | `nodeIds` | `sequentialIds` | `engine-ports.ts` |
| `EngineEnvironment` | `nodeEnvironment` | `memoryEnvironment` | `engine-ports.ts` |
| `EngineSpawn` | `nodeSpawn` | `scriptedSpawn` / `scriptedProcess`; missing-executable scenario | `engine-ports.ts` |
| `EnginePorts` | `nodeEnginePorts` | n/a (composition contract) | `engine-ports.ts` |
| `SessionQuery` / `SessionCommand` | `createSessionClient` | `sessionHostFixture`; `deniedSessionHost` crash double | `session-client.ts` |

The real process and filesystem cases are thin true external-boundary checks.
They prove the adapter and our understanding of the platform; the port
semantics they assert are the same cases the fakes run.

## Crash-test doubles

A crash-test double raises the errors the real supplier can raise. It is not a
working fake with one method overridden: each double exists only for a failure
path. No single double implements the whole contract; the set covers it
collectively.

| Double | Failure response | Contract case it mirrors |
| --- | --- | --- |
| `missingFileFilesystem` | `ENOENT` for reads, stat, and unlink | the real adapter's missing-path cases |
| `existingLeaseFilesystem` | `EEXIST` for `writeNew` and `link` | the real adapter's create-new collision cases |
| `readOnlyFilesystem` | `EACCES` for writes and directory creation | the real adapter's permission failure class |
| `deniedSessionHost` | every host call rejects | the session client's failure propagation cases |
| scripted spawn `missing()` | the `error` event carries `ENOENT` | the real spawn's missing-executable case |

The permission failure class is asserted on the double only. Arranging a real
`EACCES` requires changing filesystem ownership or permissions, which is
environment-dependent and would make the suite brittle; the real adapter
surfaces the platform error unchanged, and the double preserves that class.

## Collaboration/contract correspondence

Collaboration tests and contract tests check each other:

- A **stub** in a collaboration test is a claim about a contract **result**.
  When a collaboration test stubs a filesystem or host result, the matching
  case here states that result for the same class of input.
- An **expectation** in a collaboration test is a claim about a contract
  **action**. When a collaboration test expects a supplier to receive a
  message, the matching case here describes what happens when the supplier
  receives it.

If a stub or expectation has no matching case, the assumption is unverified:
write the case or record the risk. Do not let doubles drift.

## What runs in CI

`npm test`, `npm run typecheck`, `npm run lint`, and `npm run format:check`
cover these files. The node suite runs the contract modules through the
collaboration test files that import them; the typecheck job also enforces the
compile-time OpenCode SDK conformance in `session-client.ts`. `npm run
test:coverage` measures production code only, so these suites raise behavior
coverage without changing the 100% production metric floor.

## Known gaps

- The fakes declared inside `engine.test.ts` and `loop-session.test.ts` are
  private to those files. They cannot be run through these suites without
  changing existing test files, which is outside this directory's scope. The
  exported fakes above cover the same ports and should be used for new
  collaboration tests.
- The real OpenCode session host exists only inside OpenCode. The structural
  `SessionHost` fake is the boundary, checked against the installed SDK at
  typecheck time.
