# UI design principles

Audience: designers, engineers, reviewers, and agents working on any project
with a user interface. This is a portable, project-neutral guide. It preserves
the seven UI design groups and their concrete thresholds, and it includes a
review checklist and question set for planning, implementation, and review.

Good UI design is constraint satisfaction and information architecture. Replace
continuous raw values with discrete design systems and deterministic perceptual
rules so every screen, state, and review can be checked against the same
expectations.

Start UI work from a reviewed HTML/CSS mockup or reference screenshot and the
recorded design constraints, including the recorded token, grid, type, color,
target, and state constraints. Treat mockups and reference screenshots as design
inputs, not acceptance evidence, and verify the result with observable real-host
visual evidence. Recorded design constraints must be present and approved before
implementation starts. When a task has no UI surface, record `not applicable`
with a concrete reason.

## 1. Quantized design tokens

- Lock spacing to the scale 4, 8, 12, 16, 24, 32, 48, 64 px.
- Limit typography to 5–7 font sizes and 2–3 weights.
- Define semantic color tokens (surface, muted text, accent) not raw hex values.
- Use 2–3 radius and shadow/elevation levels.
- Define these invariants first: lock invariants before building screens; do
  not invent one-off values in a component.

## 2. Layout and spacing

- Use an 8px spatial grid; use 4px only for tight micro-adjustments.
- Apply Gestalt proximity: internal spacing between related items smaller than
  external spacing between unrelated groups.
- For separation, favor whitespace over borders/dividers.
- Minimize alignment axes, left-align text and labels, and avoid centering
  multi-line text.

## 3. Visual hierarchy

- Establish a primary, secondary, and tertiary reading order through size,
  weight (400 regular vs 600–700 bold), and contrast.
- Keep emphasis restrained: de-emphasize secondary elements rather than making
  primary louder; for example, use a high-contrast value with smaller muted
  label.

## 4. Typography

- Use one clean sans-serif UI family and one monospace for code/logs/tabular
  numbers.
- Use a modular scale ratio about 1.25 from 16px base: 12 caption, 14 secondary,
  16 body, 20 section header, 25 page title, 31 hero.
- Keep body line length at 45–75ch and avoid >80.
- Use line-height 1.4–1.6 body and 1.1–1.25 large headings.

## 5. Color

- Use HSL/OKLCH semantic roles rather than picking RGB/hex values.
- Balance 60% neutral backgrounds/surfaces, 30% secondary cards/borders/body
  text, 10% accent reserved for primary actions/active tabs/links.
- Reserve fixed semantic success green, warning amber/yellow, error red, info
  blue for those meanings.
- Meet WCAG at least 4.5:1 for normalized body text and 3:1 for large text (24px
  regular/18px bold) and interactive UI components/icons/input borders.

## 6. Interaction and state machines

- Apply Fitts: desktop primary targets at least 32–40px tall, touch targets at
  least 44×44px, and actions near affected data.
- Apply Hick: limit top-level navigation 5–7 items and use progressive
  disclosure for advanced settings.
- Every interactive component explicitly defines default, hover,
  focus/visible keyboard outline, active/pressed, disabled, loading
  (skeleton/spinner), empty, and error (inline explanation + recovery action).

## 7. Deterministic workflow

Use this order for every UI change:

- (a) Information architecture: list the exact fields and actions, and rank
  priority 1/2/3.
- (b) Build a grayscale layout using white/black/2–3 grays; verify hierarchy
  before color.
- (c) Apply locked spacing and type scales and check proximity.
- (d) Apply a single accent and semantic colors only to status.
- (e) Then verify WCAG contrast, keyboard focus states, empty/loading/error
  states.

## Review checklist and question set

Ask these questions against the reviewed HTML/CSS mockup or reference
screenshot, the recorded constraints, and the implemented UI:

1. Are all token invariants locked before screens are built: the 4, 8, 12, 16,
   24, 32, 48, 64 px spacing scale, 5–7 font sizes, 2–3 weights, semantic color
   tokens, and 2–3 radius and shadow/elevation levels?
2. Does the layout follow the 8px spatial grid, with 4px only for tight
   micro-adjustments, proximity grouping, whitespace over borders, minimal
   alignment axes, and left-aligned text?
3. Is the visual hierarchy an explicit primary, secondary, tertiary reading
   order using size, 400 regular vs 600–700 bold weight, and contrast, with
   secondary detail de-emphasized?
4. Does typography use one sans-serif plus one monospace, the 12/14/16/20/25/31
   scale, 45–75ch body lines, and the required body and heading line-height?
5. Does color use HSL/OKLCH semantic roles with a 60/30/10 balance, fixed status
   green/amber/yellow/red/blue meanings, and WCAG 4.5:1 body and 3:1 large text,
   component, icon, and input-border contrast?
6. Are primary targets at least 32–40px tall on desktop and 44×44px on touch,
   actions near affected data, top-level navigation near 5–7 items, and advanced
   settings progressively disclosed?
7. Are default, hover, focus/visible keyboard outline, active/pressed, disabled,
   loading (skeleton/spinner), empty, and error (inline explanation + recovery
   action) all explicitly designed and verified?
8. Did the deterministic workflow happen in order: information architecture,
   grayscale layout, locked spacing and type, single accent and status colors,
   and verification of contrast, focus, and non-happy states?
9. Were the reviewed HTML/CSS mockup or reference screenshot and the recorded
   token, grid, type, color, target, and state constraints present and approved
   before implementation?
10. Does any exception have a documented approval, and are there observable
    screenshot or visible-state checks proving the result?

## Applying the direction across roles

- **Architect** folds UI constraints, required tests, risks, and missing
  design-input handling into the existing decision fields; it never invents
  missing constraints or visual values and never adds an optional UI field.
- **Worker** implements only from the reviewed HTML/CSS mockup or reference
  screenshot and the recorded token, grid, type, color, target, and state
  constraints, and records observable checks and screenshot or state evidence.
- **Reviewer** blocks UI design violations as S1 unless the review records an
  approved, documented exception.
- **Verifier** runs the declared UI checks and confirms screenshot and state
  evidence against the reviewed design inputs and recorded constraints.
- **Scout** reports affected UI surfaces, available reviewed design inputs and
  recorded constraints, and missing constraints or implementation gaps with file
  references.
- **Orchestrator** carries the reviewed design inputs, recorded constraints, and
  required checks in the briefs, or records `not applicable` with a reason.
