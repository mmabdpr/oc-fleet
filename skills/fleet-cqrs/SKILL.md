---
name: fleet-cqrs
description: "Load when a task declares CQRS: or changes a read path, write path, or persistence in the fleet or an external system."
---

# Fleet CQRS

Use this skill whenever a task declares `CQRS:` or changes an external read or
write path or persistence. Keep the read path separate from the write path in
the smallest design that satisfies the task.

## Narrow split

- Query or read path: expose a separate query port or read model; a query never
  mutates state and never calls the write path.
- Command or write path: mutate state only through a narrow command handler and
  an owned write port. Handlers validate input and return the outcome.
- Do not share a mutable read/write model where a narrow separation is
  practical. Use an in-process read model or projection unless a separate read
  store has its own task.
- Inject and wire handlers and adapters at the composition root. Entry points
  contain no business logic and use no service locators, singletons, or static
  mutable state.
- Wrap unowned APIs in narrow owned ports and test the adapter at the real
  boundary; never mock unowned types.

## Guardrail and evidence

- Add a guardrail test that fails when the read path reaches the write path or
  when the write path bypasses its named write port.
- Record how the guardrail fails on the broken split and passes on the fix.
- If the task changes no read path, write path, or persistence, state
  `not applicable` with the reason in the architect decision.

## Limits

A CQRS split is adopted with the boundary-testing and dependency-inversion
program, not as parallel architecture. Project rules and the architect decision
take precedence over this summary.
