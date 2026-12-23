# Primary sources

Part of the [testing guide](TESTING.md).

Both series are by J.B. Rainsberger and are hosted on
[The Code Whisperer](https://blog.thecodewhisperer.com/).

## Boundary-test series

- [Beware the Integrated Tests Scam (was Integrated Tests Are a Scam)](https://blog.thecodewhisperer.com/series#beware-the-integrated-tests-scam-was-integrated-tests-are-a-scam)
  — series index.
- [Beware the Integrated Tests Scam](https://blog.thecodewhisperer.com/permalink/integrated-tests-are-a-scam)
- [Clearing Up the Integrated Tests Scam](https://blog.thecodewhisperer.com/permalink/clearing-up-the-integrated-tests-scam)
  — integrated versus integration, programmer versus customer tests, and the
  limits of mocking unowned types.
- [Interlude: Basic Correctness](https://blog.thecodewhisperer.com/permalink/interlude-basic-correctness)
- [Which Kinds of Tests Should I Write? Revisited](https://blog.thecodewhisperer.com/permalink/which-kinds-of-tests-should-i-write-revisited)
  — programmer tests versus customer tests.
- [Who Tests the Contract Tests?](https://blog.thecodewhisperer.com/permalink/who-tests-the-contract-tests)
  — syntax and semantics, and the correspondence between collaboration stubs
  and expectations and contract results.
- [A Contract Is Just An Understanding](https://blog.thecodewhisperer.com/permalink/a-contract-is-just-an-understanding)
  — contracts as records of negotiated understanding.
- [Simulating Failure in Collaboration Tests](https://blog.thecodewhisperer.com/permalink/limiting-beliefs-and-unstated-assumptions)
  — crash-test dummies for failure paths.
- [Getting Started with Contract Tests](https://blog.thecodewhisperer.com/permalink/getting-started-with-contract-tests)
- [Contract Tests: An Example](https://blog.thecodewhisperer.com/permalink/contract-tests-an-example)

## Dependency Inversion Principle series

- [Dependency Inversion Principle (DIP)](https://blog.thecodewhisperer.com/series#dependency-inversion-principle-dip)
  — series index.
- [Demystifying the Dependency Inversion Principle](https://blog.thecodewhisperer.com/permalink/consequences-of-dependency-inversion-principle)
  — push implementation choices up the call stack; never call the container
  from production code.
- [Injecting dependencies doesn't have to hurt](https://blog.thecodewhisperer.com/permalink/injecting-dependencies-doesnt-have-to-hurt)
  — the granularity ladder, no service locator, split the class instead of
  bundling a context object, and setter injection as a transient step.
- [Refactor Your Way to a Dependency Injection Container](https://blog.thecodewhisperer.com/permalink/refactor-your-way-to-a-dependency-injection-container)
  — the container as an emergent artifact of deduplicating the entry point.
- [Keep Dependency Injection Simple](https://blog.thecodewhisperer.com/permalink/keep-dependency-injection-simple)
  — dependency injection without a required container or factory layer.
- [Designing the Entry Point](https://blog.thecodewhisperer.com/permalink/designing-the-entry-point)
  — composition at the entry point.
- [Code Rejects Inheritance-Based Reuse: An Example](https://blog.thecodewhisperer.com/permalink/code-rejects-inheritance-based-reuse-an-example)
  — inheritance extraction as a temporary design probe, not a reuse mechanism.
- [Use Your Singletons Wisely: Ten Years Later](https://blog.thecodewhisperer.com/permalink/use-your-singletons-wisely-ten-years-later)
  — rejection of test-only singleton setters as a final design.
- [From dependent tests to independent tests to independent assertions](https://blog.thecodewhisperer.com/permalink/from-dependent-tests-to-independent-tests-to-independent-assertions)
  — assertion independence and the missing-abstraction heuristic.
