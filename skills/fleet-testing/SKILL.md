---
name: fleet-testing
description: "Load when a task changes tests or behavior, declares Boundary: for an unowned boundary, or needs red evidence."
---

# Fleet testing

Use this skill whenever you design, implement, review, or verify tests in a
fleet task. Project rules, the architect decision, and declared test commands
remain authoritative when they are more specific.

## Test kinds

Classify every new or changed test before writing it:

- State-based unit test: exercises one observable behavior through a public
  entry point with real inputs and no unowned collaborators.
- Collaboration test: verifies how an owned component interacts with an owned
  port or collaborator through that port.
- Contract test: fixes the semantic behavior clients rely on, not only method
  signatures.
- True external-boundary integration test: crosses a real filesystem, process,
  git, or network boundary; keep it thin and do not use it to prove our own
  component's basic correctness.

Add integration tests only when behavior crosses a real boundary and cannot be
exercised at the unit level. Wrap unowned APIs in narrow owned ports and
never mock unowned types.

## Red evidence

- Derive each test outcome-first from its acceptance criterion before reading
  the implementation.
- Record a red run or reverted-fix failure for every behavior change: the
  exact failing command, test name, and observed failure reason.
- Keep tests hermetic: explicit environment, temporary directories, and no
  ambient git config or executability assumptions.
- Follow Arrange-Act-Assert with one Act and observable asserts; keep assertions
  out of setup and split tests that assert unrelated behaviors.
- Never weaken an existing test to make it pass. Exercise public behavior with
  real rendering and real inputs, and do not assert implementation or private
  structure unless it is a published contract.

## Run artifacts

Never commit interim testing, verification, or review artifacts: logs and
evidence files, coverage or report output, screenshots, before/after visual
captures, VM captures, or reference design inputs such as reviewed mockups and
reference screenshots. Archive reviewed mockups and reference screenshots as
task attachments or ignored artifact output, never committed to the product
repository; visual changes update the reviewed mockup or reference screenshot
before corresponding product code. Intentional maintained test fixtures read by
maintained tests or builds remain allowed. Keep evidence on board task
attachments, in submission evidence, or in ignored CI/VM artifact output.

## Limits

This skill guides judgment; it does not replace the task's acceptance criteria,
project rules, or declared commands.
