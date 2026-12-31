# Local UI design workflow

Audience: contributors who design or change the product interface. This guide
covers using reviewed HTML/CSS mockups or reference screenshots, recording the
reviewed design constraints before implementation, and verifying the result on
the real host. Interface changes start from a reviewed HTML/CSS mockup or
reference screenshot and its recorded design constraints, before product UI
code is changed.

## Design inputs

Design inputs are local, untracked reference material. They are design inputs,
not acceptance evidence; acceptance proof is observable real-host visual
evidence captured from the shipped host path. Do not commit mockups, reference
screenshots, review captures, verification evidence, or other testing and review
artifacts to the repository. Future design inputs are archived as board/task
attachments or ignored artifact output, never committed to the product
repository.

- **HTML/CSS mockups** stay local to the contributor's workspace, as board or
  task attachments, or in ignored artifact output directories such as
  `artifacts/` or `plugin/test/e2e/visual/artifacts/`; they are never tracked
  in the repository. Use synthetic or scrubbed content only. They are not
  runtime code, build inputs, or public product documentation. Never import,
  execute, or open them as part of the product, build, or test suites, and do
  not copy their sample content, demo identifiers, provider references, or raw
  visual values into product code, tests, or reviewed tokens.
- **Reference screenshots** from other sources stay local, in the design
  discussion, as board or task attachments, or in ignored artifact output
  directories, and are never committed. Label every screenshot as a design
  input, not acceptance evidence. Use synthetic or scrubbed content only;
  never include real user data, credentials, or secrets.
- **Design inputs before code**: visual changes update the reviewed mockup or
  reference screenshot before corresponding product code.

Never commit interim screenshots, before/after captures, VM captures, logs, or
other testing, verification, review, or reference design artifacts. Intentional
maintained test fixtures read by maintained tests or builds remain allowed. Keep
evidence on board/task attachments, in submission evidence, or in ignored CI/VM
artifact output.

`docs/design/` tracks authored Markdown design contracts and policy only. The
recorded token, grid, type, color, target, and state constraints live in
[docs/UI-DESIGN-EVIDENCE.md](UI-DESIGN-EVIDENCE.md) and in each UI task's
`UI DESIGN:` brief. See [docs/design/README.md](design/README.md) for the design inputs.
The portable cross-project principles and the concrete review
checklist and question set live in
[docs/UI-DESIGN-PRINCIPLES.md](UI-DESIGN-PRINCIPLES.md). Implementation follows
the UI design principles; update the reviewed constraints and evidence before
changing product UI code.

Maintained test fixtures are intentional repository inputs, not run artifacts.
Reviewed visual baseline snapshots and their manifest, seeded visual fixtures,
end-to-end host fixtures, and golden/spec fixtures stay tracked; transient
screenshots, captures, VM or launch evidence, spike probes and reports, and
other verification outputs stay in ignored artifact directories or local
workspace. `.gitignore` and
`tests/OcFleet.Tests/RepositoryArtifactGuardrailTests.cs` enforce that boundary.

## Recorded design constraints

Before implementation starts, record the reviewed design constraints in the
task brief and evidence. A design change for a product interface includes:

- design tokens for color, typography, spacing, radii, and the spatial grid;
- a component and variant catalog;
- layouts for every currently supported layout, excluding retired layouts;
- interaction and edge states such as hover, focus, disabled, empty, loading,
  and error;
- target sizes, navigation limits, and accessibility and contrast notes,
  including keyboard focus order and WCAG AA contrast for text and controls.

Map a mockup's raw type, control, radius, weight, spacing, and color values onto
the reviewed tokens instead of copying them. Keep supported layouts such as the
Archived lane, omit retired layouts, and keep the reviewed design input
reference-only.

## Review before implementation

Design review is part of the change, not an optional step after coding:

1. Review the HTML/CSS mockup or reference screenshot together with the
   recorded design constraints and evidence.
2. Confirm the change includes the required tokens, components and variants,
   layouts for every current supported layout, interaction and edge states, and
   accessibility/contrast notes, and that the recorded token, grid, type, color,
   target, and state constraints are present and approved.
3. Confirm the design contains no retired layouts and no real user data or
   secrets in a mockup or screenshot.
4. Record approval in the normal code review of the archived design inputs and
   recorded constraints.
5. Implement product UI changes only after the reviewed constraints are
   approved, and keep the constraints and evidence updated whenever the
   interface changes.

## Verify on the real host

Acceptance proof comes from observable real-host visual evidence captured from
the shipped host path through the guarded test VM runner, together with the
documented visual, layout, interaction, and structural assertions. Capture
before and after screenshots for every affected layout and state, review them
for hierarchy, spacing, alignment, contrast, wrapping, clipping, overflow,
overlap, and affordance clarity, and update reviewed baselines only through the
documented update workflow. Keep real-host visual evidence separate from design
inputs; never present a reference screenshot or HTML/CSS mockup as acceptance
evidence.

## Privacy and offline use

Keep design inputs local and offline-capable. Use locally installed fonts when
rendering mockups, scrub all sample content, and never commit credentials,
secrets, real user data, or the design input files themselves. No proprietary
accounts or hosted design services are required for this workflow.
