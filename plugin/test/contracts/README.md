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
from the adapter it replaces. Only fakes exported from this directory are
contract subjects; private fixtures in other test files are out of scope (see
Known gaps). Every case is a complete Arrange-Act-Assert body; the factory only
builds the fixture.

| Port                              | Production adapter                            | Fakes and doubles                                                                                                                                                                                                                                                                 | Contract suite         |
| --------------------------------- | --------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ---------------------- |
| `PluginFilesystem`                | `nodeFilesystem`                              | `memoryFilesystem`; `missingFileFilesystem`, `existingLeaseFilesystem`, `readOnlyFilesystem` crash doubles                                                                                                                                                                        | `filesystem.ts`        |
| `EngineClock`                     | `nodeClock`                                   | `memoryClock`                                                                                                                                                                                                                                                                     | `engine-ports.ts`      |
| `PluginIds`                       | `nodeIds`                                     | `sequentialIds`                                                                                                                                                                                                                                                                   | `engine-ports.ts`      |
| `EngineEnvironment`               | `nodeEnvironment`                             | `memoryEnvironment`                                                                                                                                                                                                                                                               | `engine-ports.ts`      |
| `EngineSpawn`                     | `nodeSpawn`                                   | `scriptedSpawn` / `scriptedProcess`; missing-executable scenario                                                                                                                                                                                                                  | `engine-ports.ts`      |
| `EnginePorts`                     | `nodeEnginePorts`                             | n/a (composition contract)                                                                                                                                                                                                                                                        | `engine-ports.ts`      |
| `SessionQuery` / `SessionCommand` | `createSessionClient`                         | `memorySessionClient`; `sessionHostFixture` host fixture; failure/reply doubles `crashingSessionClient`, `ignoredMoveSessionClient`, `misreportingSessionClient`, `replyingSessionClient`, `delayedReadbackSessionClient`; attach callbacks `deniedAttach`, `stringAttachFailure` | `session-client.ts`    |
| `PsychoscriptRpcTransport`        | Psychoscript host adapter (`Server.RpcAsync`) | `createMemoryRpcTransport`; `createPsychoscriptHostFixture` host fixture; `createFailingRpcHostFixture` / `failingRpcServer`, `createFailingLayoutHostFixture` command failure doubles                                                                                            | `psychoscript.ts`      |
| `AttachmentSource`                | `createSessionAttachmentSource`               | Empty-context missing case; uri-only expired-metadata case; rejected-context unreadable failure                                                                                                                                                                                   | `attachment-source.ts` |

The real process and filesystem cases are thin true external-boundary checks.
They prove the adapter and our understanding of the platform; the port
semantics they assert are the same cases the fakes run.

The Psychoscript RPC bridge contract runs the same semantic cases against the
host adapter transport and the exported memory transport. Its query cases only
use `query` methods and must reject engine command names before the transport
is called; its command cases only use `command` methods and must reject query
names before the transport is called. `ensure` is a command: the query port has
no `ensure` entry point, query `call` rejects it before the transport, and the
panel shell runs the command ensure before querying loop state. A query call
therefore cannot reach a write handler, and the panel shell has no board or
store write path of its own.

## Crash-test doubles

A crash-test double raises the errors the real supplier can raise. It is not a
working fake with one method overridden: each double exists only for a failure
path. No single double implements the whole contract; the set covers it
collectively.

| Double                                             | Failure response                                               | Contract case it mirrors                                   |
| -------------------------------------------------- | -------------------------------------------------------------- | ---------------------------------------------------------- |
| `missingFileFilesystem`                            | `ENOENT` for reads, stat, and unlink                           | the real adapter's missing-path cases                      |
| `existingLeaseFilesystem`                          | `EEXIST` for `writeNew` and `link`                             | the real adapter's create-new collision cases              |
| `readOnlyFilesystem`                               | `EACCES` for writes and directory creation                     | the real adapter's permission failure class                |
| `deniedSessionHost`                                | every host call rejects                                        | the session client's failure propagation cases             |
| `crashingSessionClient`                            | the named port calls reject; other calls keep the base         | the session client failure double cases                    |
| `ignoredMoveSessionClient`                         | an accepted move leaves the directory unchanged                | the ignored move contract case                             |
| `misreportingSessionClient`                        | reads report the supplied wrong fields                         | the misreporting read contract case                        |
| `replyingSessionClient`                            | context returns the supplied SDK-shaped messages               | the reply double contract case                             |
| `delayedReadbackSessionClient`                     | bounded reads report the stale directory before the moved one  | the delayed readback contract cases                        |
| `deniedAttach`                                     | worker bind rejects with an error                              | the denied attach contract case                            |
| `stringAttachFailure`                              | worker bind rejects with a non-Error string                    | the non-Error attach contract case                         |
| scripted spawn `missing()`                         | the `error` event carries `ENOENT`                             | the real spawn's missing-executable case                   |
| `failingRpcServer` / `createFailingRpcHostFixture` | server RPC returns `ok: false` with status 503 and error text  | the RPC bridge failure propagation cases                   |
| `createFailingLayoutHostFixture`                   | `Layout.TogglePanel` throws `PsychoscriptHostUnavailableError` | the palette command failure case in the host adapter suite |

The permission failure class is a deliberate, documented scope. Arranging a
real `EACCES` requires changing filesystem ownership or permissions, which is
environment-dependent and would make the suite brittle; the real adapter
surfaces the platform error unchanged, so the class is asserted on the double.
The adapter's success, `ENOENT`, and `EEXIST` paths still run against the real
filesystem.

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

The plugin CI job runs headless suites on the generic hosted runner: `npm ci`,
`npm run lint:boundaries`, `npm run lint`, `npm run format:check`,
`npm run typecheck`, `npm test`, `npm run test:jsx:headless`, and
`npm run test:coverage:headless`. It never sets a UI
isolation marker or starts a guest channel, because it never launches real UI
suites. The real UI suites and full coverage gate run only through the
selected assigned-VM gate (`bash scripts/oc-fleet-vm.sh run --suite coverage`).
These contract modules are
`.ts` node test sources, not JSX or GUI sources: `npm test` and the node half of
`npm run test:coverage:headless` execute them through the collaboration test
files that import the `define*Contracts()` functions. `npm run lint`, `npm run
format:check`, and `npm run typecheck` check the modules themselves, and the
typecheck step also enforces the compile-time OpenCode SDK conformance in
`session-client.ts`. `npm run test:jsx:headless` does not execute these files.
`npm run test:coverage:headless` measures production code
only, including the `gui/**/*.js` CommonJS modules executed through the test
loader, so these suites raise behavior coverage without changing the 100%
production metric floor. Because the full `npm run test:coverage` launches the
real UI suites and is guarded against host execution, run it locally through
`bash scripts/oc-fleet-vm.sh run --suite coverage`.

## Known gaps

- Private collaboration fixtures in `engine.test.ts` (`FakeChild`, `fakeSpawn`,
  `fakeEnvironment`, and `testPorts`) and `loop-session.test.ts` (`recorder` and
  its `LoopSessionDeps` fixture) are not exported and are not run through these
  suites. They are private collaboration fixtures, not shared contract subjects,
  and editing those test files is outside this directory's scope. The shared
  suites cover the production adapters and the fakes exported here:
  `memoryFilesystem`, `memoryClock`, `sequentialIds`, `memoryEnvironment`,
  `scriptedSpawn` / `scriptedProcess`, and `memorySessionClient`. A private
  fixture that disagrees with a contract case is a defect in that fixture, not
  a missing implementation.
- The real OpenCode session host exists only inside OpenCode. `sessionHostFixture`
  is the structural host boundary, checked against the installed SDK at
  typecheck time. It and `memorySessionClient` share the same faithful
  in-memory session store, so the filter, create, update, remove, and move
  cases run against both the adapter and the exported fake. The session command
  move contract covers the `sessionID`/`directory` input, readback of the moved
  directory, an absent `SessionHost.move` returning `false` so callers fail
  closed, and the denied host propagating failure unchanged. The failure
  doubles cover a rejected create/move/get/remove/prompt/wait/context, an
  ignored move, a stale first readback, a misreporting read, an SDK-shaped
  reply list, and both error and non-Error worker bind failures. Moving a child
  into its assigned worktree must happen before readback and binding; the
  broker contract calls the same port.
- The real Psychoscript host exists only inside OpenCode Desktop. The host
  fixture pins the documented Desktop 2.6.1 host contract (`Server.RpcAsync`,
  `Layout.TogglePanel`, `Sessions.RoutedChanged`, `AddPanel`, `AddCommand`,
  `AddDialog`, `CreateSignal`, and `task.spawn`) without importing unowned host
  types. The `AddDialog` contract includes optional dialog `onDismiss`
  callbacks: the registration suite asserts the task detail dialog registers
  `onDismiss`, and the browser fixture host contract suite dismisses a task
  dialog through the host path and reopens it to verify the callback cleared
  stale detail. The package contract test also pins the `plugin.toml` manifest,
  package export, and zero-build CommonJS packaging against that contract, and
  runs `install.sh` in an isolated temporary repository and home to verify the
  installed package contains `gui/plugin.toml` and resolves its own
  `./gui-experimental` export.
- `test/psychoscript-host.test.ts` is a host adapter contract suite, not a
  true external-boundary integration test: the Desktop host cannot be launched
  from plugin tests. It pins only the documented boundary (registration,
  generic-workspace and popup/narrow-popup layout routing, RPC request shape,
  host adapter ports, and failure doubles). Controller and view behavior live in
  collaboration tests through owned ports and the `@opencode/ui` contract
  suite, so no integrated test drives the full stack to assert our own
  components' basic correctness.
- `EngineClock` is a wall clock. The contract requires a finite integer
  epoch-millisecond value, not monotonicity, because the system clock can move
  backwards; `memoryClock.set` can also move time backwards by design. Callers
  that measure elapsed time must tolerate a negative delta.
- The `EACCES` class is asserted on `readOnlyFilesystem` only; see Crash-test
  doubles for why.
