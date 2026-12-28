/* global module */

// Pure design-token source for the zero-build Fleet board GUI. Every value
// comes from the reviewed Fleet board artifact: quantized spacing, type and
// radius scales, 51 OKLCH semantic roles across dark and light themes, two
// elevation levels, desktop/touch targets, and the eight interaction states.

const SPACING = Object.freeze({
    xs: 4,
    sm: 8,
    md: 12,
    lg: 16,
    xl: 24,
    xxl: 32,
    xxxl: 48,
    xxxxl: 64,
})
const SPACING_SCALE = Object.freeze([4, 8, 12, 16, 24, 32, 48, 64])
const TYPE_SCALE = Object.freeze([12, 14, 16, 20, 25, 31])
const WEIGHTS = Object.freeze([400, 600, 700])
const LINE_HEIGHTS = Object.freeze({ 12: 18, 14: 20, 16: 24, 20: 24, 25: 30, 31: 36 })
const RADIUS = Object.freeze({ card: 8, control: 8, chip: 4, overlay: 12 })
const RADIUS_SCALE = Object.freeze([4, 8, 12])
const ELEVATION = Object.freeze({ card: 1, overlay: 2 })
const TARGETS = Object.freeze({ desktop: 40, touch: 44 })

const DARK_ROLES = Object.freeze({
    "surface-canvas": "oklch(0.16 0.02 258)",
    "surface-panel": "oklch(0.20 0.02 258)",
    "surface-raised": "oklch(0.24 0.022 258)",
    "surface-hover": "oklch(0.28 0.025 258)",
    "surface-inset": "oklch(0.13 0.018 258)",
    "border-subtle": "oklch(0.36 0.025 258)",
    "border-control": "oklch(0.60 0.04 255)",
    "border-strong": "oklch(0.72 0.04 250)",
    "text-base": "oklch(0.95 0.01 250)",
    "text-weak": "oklch(0.80 0.02 252)",
    "text-muted": "oklch(0.70 0.025 252)",
    "text-inverse": "oklch(0.99 0 0)",
    accent: "oklch(0.52 0.20 258)",
    "accent-hover": "oklch(0.47 0.19 258)",
    "accent-soft": "oklch(0.30 0.06 258)",
    "focus-ring": "oklch(0.78 0.13 245)",
    "status-info": "oklch(0.80 0.12 240)",
    "status-success": "oklch(0.82 0.14 150)",
    "status-danger": "oklch(0.78 0.15 20)",
    "status-warn": "oklch(0.85 0.15 85)",
    "status-neutral": "oklch(0.80 0.02 252)",
    "status-info-bg": "oklch(0.28 0.05 240)",
    "status-success-bg": "oklch(0.28 0.05 150)",
    "status-danger-bg": "oklch(0.28 0.06 20)",
    "status-warn-bg": "oklch(0.28 0.05 85)",
    scrim: "oklch(0.08 0.015 258)",
})

const LIGHT_ROLES = Object.freeze({
    "light-surface-canvas": "oklch(0.97 0.008 250)",
    "light-surface-panel": "oklch(1 0 0)",
    "light-surface-raised": "oklch(1 0 0)",
    "light-surface-hover": "oklch(0.95 0.01 250)",
    "light-surface-inset": "oklch(0.95 0.01 250)",
    "light-border-subtle": "oklch(0.88 0.015 250)",
    "light-border-control": "oklch(0.58 0.03 255)",
    "light-border-strong": "oklch(0.45 0.03 255)",
    "light-text-base": "oklch(0.22 0.03 258)",
    "light-text-weak": "oklch(0.42 0.03 255)",
    "light-text-muted": "oklch(0.50 0.03 255)",
    "light-text-inverse": "oklch(1 0 0)",
    "light-accent": "oklch(0.50 0.20 258)",
    "light-accent-soft": "oklch(0.94 0.03 255)",
    "light-focus-ring": "oklch(0.48 0.19 258)",
    "light-status-info": "oklch(0.48 0.15 250)",
    "light-status-success": "oklch(0.47 0.12 150)",
    "light-status-danger": "oklch(0.47 0.15 25)",
    "light-status-warn": "oklch(0.47 0.11 65)",
    "light-status-neutral": "oklch(0.42 0.03 255)",
    "light-status-info-bg": "oklch(0.95 0.025 250)",
    "light-status-success-bg": "oklch(0.95 0.025 150)",
    "light-status-danger-bg": "oklch(0.95 0.02 25)",
    "light-status-warn-bg": "oklch(0.95 0.025 85)",
    "light-scrim": "oklch(0.22 0.03 258)",
})

const ROLES = Object.freeze({ dark: DARK_ROLES, light: LIGHT_ROLES })

// Compatibility aliases used by view/model code map the reviewed semantic
// roles into the palette keys the board projection already exposes.
const PALETTE = Object.freeze({
    dark: Object.freeze({
        bg: DARK_ROLES["surface-canvas"],
        panel: DARK_ROLES["surface-panel"],
        raise: DARK_ROLES["surface-raised"],
        pop: DARK_ROLES["surface-raised"],
        line: DARK_ROLES["border-subtle"],
        lineStrong: DARK_ROLES["border-control"],
        text: DARK_ROLES["text-base"],
        textMuted: DARK_ROLES["text-weak"],
        textWeak: DARK_ROLES["text-muted"],
        run: DARK_ROLES.accent,
        review: DARK_ROLES["status-info"],
        danger: DARK_ROLES["status-danger"],
        success: DARK_ROLES["status-success"],
        solid: DARK_ROLES.accent,
        onSolid: DARK_ROLES["text-inverse"],
    }),
    light: Object.freeze({
        bg: LIGHT_ROLES["light-surface-canvas"],
        panel: LIGHT_ROLES["light-surface-panel"],
        raise: LIGHT_ROLES["light-surface-raised"],
        pop: LIGHT_ROLES["light-surface-raised"],
        line: LIGHT_ROLES["light-border-subtle"],
        lineStrong: LIGHT_ROLES["light-border-control"],
        text: LIGHT_ROLES["light-text-base"],
        textMuted: LIGHT_ROLES["light-text-weak"],
        textWeak: LIGHT_ROLES["light-text-muted"],
        run: LIGHT_ROLES["light-accent"],
        review: LIGHT_ROLES["light-status-info"],
        danger: LIGHT_ROLES["light-status-danger"],
        success: LIGHT_ROLES["light-status-success"],
        solid: LIGHT_ROLES["light-accent"],
        onSolid: LIGHT_ROLES["light-text-inverse"],
    }),
})

const TYPOGRAPHY = Object.freeze({
    body: Object.freeze({ size: 14, lineHeight: 20 }),
    header: Object.freeze({ size: 20, lineHeight: 24, weight: 600 }),
    detailTitle: Object.freeze({ size: 25, lineHeight: 30, weight: 600 }),
    columnTitle: Object.freeze({ size: 16, lineHeight: 24, weight: 600 }),
    cardTitle: Object.freeze({ size: 14, lineHeight: 20, weight: 600 }),
    meta: Object.freeze({ size: 12, lineHeight: 18 }),
    sectionTitle: Object.freeze({ size: 14, lineHeight: 20, weight: 600 }),
})

const COLUMN = Object.freeze({ minWidth: 272, gap: 12, pad: 16, compactPad: 12 })

const INTERACTION_STATES = Object.freeze({
    default: Object.freeze({ surface: "surface-raised", border: "border-subtle", text: "text-base" }),
    hover: Object.freeze({ surface: "surface-hover", border: "border-control", text: "text-base" }),
    focus: Object.freeze({
        surface: "surface-raised",
        border: "border-control",
        text: "text-base",
        outline: "focus-ring",
        outlineWidth: 2,
    }),
    active: Object.freeze({ surface: "accent-soft", border: "accent", text: "text-base" }),
    disabled: Object.freeze({ surface: "surface-inset", border: "border-subtle", text: "text-muted" }),
    loading: Object.freeze({ surface: "surface-raised", border: "border-control", text: "text-weak" }),
    empty: Object.freeze({ surface: "surface-panel", border: "border-subtle", text: "text-weak" }),
    error: Object.freeze({
        surface: "status-danger-bg",
        border: "status-danger",
        text: "status-danger",
        recovery: "Retry",
    }),
})

const PANEL_DESIGN_TOKENS = Object.freeze({
    palette: PALETTE,
    roles: ROLES,
    typography: TYPOGRAPHY,
    type: Object.freeze({ scale: TYPE_SCALE, weights: WEIGHTS, lineHeights: LINE_HEIGHTS }),
    spacing: SPACING,
    spacingScale: SPACING_SCALE,
    radius: RADIUS,
    radiusScale: RADIUS_SCALE,
    border: Object.freeze({ hairline: 1 }),
    column: COLUMN,
    targets: TARGETS,
    elevation: ELEVATION,
    interaction: INTERACTION_STATES,
})

module.exports = {
    SPACING,
    SPACING_SCALE,
    TYPE_SCALE,
    WEIGHTS,
    LINE_HEIGHTS,
    RADIUS,
    RADIUS_SCALE,
    ELEVATION,
    TARGETS,
    ROLES,
    PALETTE,
    TYPOGRAPHY,
    INTERACTION_STATES,
    PANEL_DESIGN_TOKENS,
}
