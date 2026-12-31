---
name: fleet-ui-design
description: "Load when a task is tagged visual or changes UI surfaces, layout, interaction, or accessibility."
---

# Fleet UI design

Use this skill whenever a task is tagged `visual` or touches a UI surface,
layout, interaction, or accessibility. Start from a reviewed HTML/CSS mockup or
reference screenshot and the recorded design constraints, including the recorded
token, grid, type, color, target, and state constraints, and keep implementation
aligned with them.

Good UI design is constraint satisfaction and information architecture. Replace
continuous raw values with discrete design systems and deterministic perceptual
rules. This skill is self-contained and project-neutral.

### 1. Quantized design tokens

Lock spacing to 4, 8, 12, 16, 24, 32, 48, 64 px. Limit type to 5–7 font sizes
and 2–3 weights. Define semantic color tokens (surface, muted text, accent) not
raw hex values. Use 2–3 radius and shadow/elevation levels. Define these first:
lock invariants before building screens.

### 2. Layout and spacing

Use an 8px spatial grid; reserve 4px only for tight micro-adjustments. Apply
Gestalt proximity: internal spacing between related items smaller than external
spacing between unrelated groups. For separation, favor whitespace over
borders/dividers.
Minimize alignment axes, left-align text and labels, and avoid centering
multi-line text.

### 3. Visual hierarchy

Establish visual hierarchy as a primary, secondary, and tertiary reading order
through size, weight (400 regular vs 600–700 bold), and contrast. Keep primary
calm: de-emphasize secondary elements rather than making primary louder, such as
a high-contrast value with smaller muted label.

### 4. Typography

Use one clean sans-serif UI family and one monospace for code/logs/tabular
numbers. Use a modular scale ratio about 1.25 from 16px base: 12 caption, 14
secondary, 16 body, 20 section header, 25 page title, 31 hero. Keep body line
length at 45–75ch and avoid >80. Use line-height 1.4–1.6 body and 1.1–1.25 large
headings.

### 5. Color

Use HSL/OKLCH semantic roles rather than RGB/hex values. Balance 60% neutral
backgrounds/surfaces, 30% secondary cards/borders/body text, 10% accent
reserved for primary actions/active tabs/links. Reserve fixed semantic success
green, warning amber/yellow, error red, info blue for those roles. Meet WCAG
contrast of at least 4.5:1 for normalized body text and 3:1 for large text (24px
regular/18px bold) and interactive UI components/icons/input borders.

### 6. Interaction and state machines

Apply Fitts: desktop primary targets at least 32–40px tall, touch targets at
least 44×44px, and actions near affected data. Apply Hick: limit top-level
navigation 5–7 items and use progressive disclosure for advanced settings.
Every interactive component explicitly defines default, hover, focus/visible
keyboard outline, active/pressed, disabled, loading (skeleton/spinner), empty,
and error (inline explanation + recovery action). Confirm the required state
set is default, hover, focus, active, disabled, loading, empty, and error.

### 7. Deterministic workflow

Follow this order: (a) information architecture—list exact fields and actions
and rank priority 1/2/3; (b) build a grayscale layout using white/black/2–3
grays and verify hierarchy before color; (c) apply locked spacing and type
scales and check proximity; (d) apply a single accent and semantic colors only
to status; (e) verify WCAG contrast, keyboard focus states, empty/loading/error
states.

## Accessibility and visual review

- Meet WCAG contrast: at least 4.5:1 for normalized body text and 3:1 for large
  text, UI boundaries, and interactive components, icons, and input borders. Do
  not use color alone to communicate status, severity, or selection.
- Provide labels, roles, keyboard operation, and visible focus for interactive
  elements, with focus order matching visual order.
- Every component defines default, hover, focus, active, disabled, loading,
  empty, and error explicitly; keep loading and error states meaningful instead
  of blank, and keep disabled controls readable without relying on color alone.
- Review visual hierarchy, spacing, alignment, proximity, contrast, wrapping,
  clipping, overflow, overlap, target sizes, state coverage, and affordance
  clarity with screenshot or visible-state evidence for every affected state.
- Treat mockups and reference screenshots as design inputs, not acceptance
  evidence; verify the result with observable real-host visual evidence for
  every affected state.

## Run artifacts

Never commit reference mockups or reference screenshots, interim screenshots or
before/after visual evidence, VM captures, logs and evidence files, or other
testing, verification, and review artifacts. Archive reviewed HTML/CSS mockups
or reference screenshots as task attachments or ignored artifact output, never
committed to the product repository; visual changes update the reviewed mockup
or reference screenshot before corresponding product code. Intentional
maintained test fixtures read by maintained tests or builds remain allowed.
Keep visual evidence on task attachments or in ignored CI/VM artifact output.

## Limits

Project rules, the recorded token, grid, type, color, target, and state
constraints, and the task's architect decision take precedence over this summary.
Load this skill instead of copying its guidance into prompts or briefs.
