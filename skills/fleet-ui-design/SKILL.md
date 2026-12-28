---
name: fleet-ui-design
description: "Load when a task is tagged visual or changes UI surfaces, layout, interaction, or accessibility."
---

# Fleet UI design

Use this skill whenever a task is tagged `visual` or touches a UI surface,
layout, interaction, or accessibility. Start from a reviewed design artifact and
keep implementation aligned with it.

## Hierarchy and layout

- Establish a clear visual hierarchy: primary action first, then supporting
  controls, then metadata. Use spacing, size, weight, and alignment before
  decoration.
- Keep board columns in one horizontally scrollable row; never wrap or stack
  them. Present task detail as a modal or overlay dialog, not inline at the
  bottom of the page.
- Let text wrap without clipping or overlap, preserve reachable pointer targets,
  and make focus order match visual order.

## States

Design and verify every UI state: default, hover, focus, active, disabled,
loading, empty, and error. Keep loading and error states explicit rather than
blank, and keep disabled controls readable without relying on color alone.

## Accessibility and visual review

- Meet WCAG contrast: at least 4.5:1 for normal text and 3:1 for large text and
  UI boundaries. Do not use color alone to communicate status, severity, or
  selection.
- Provide labels, roles, keyboard operation, and visible focus for interactive
  elements.
- Capture before and after screenshots from the selected VM in every affected
  layout and review hierarchy, spacing, alignment, contrast, wrapping, clipping,
  overflow, overlap, and affordance clarity.

## Limits

Project rules, the reviewed design artifact, and the task's architect decision
take precedence over this summary. Load this skill instead of copying its
guidance into prompts or briefs.
