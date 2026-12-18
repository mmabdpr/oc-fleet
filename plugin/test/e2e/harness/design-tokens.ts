// Browser-side design-token probe and state-based diffing for the reviewed
// card metadata visuals. The probe reads only computed CSS values from the
// actual rendered GUI nodes, so the reviewed baseline records user-visible
// colors, typography, and badge geometry rather than implementation identifiers.

export const DESIGN_TOKEN_FIELDS = [
    "text",
    "color",
    "fontSize",
    "borderTopWidth",
    "borderTopStyle",
    "borderTopColor",
    "borderRadius",
    "padding",
] as const

export type DesignTokenField = (typeof DESIGN_TOKEN_FIELDS)[number]
export type DesignTokenValue = Record<DesignTokenField, string>
export type DesignTokenBaseline = Record<string, DesignTokenValue>

export const DESIGN_TOKEN_PROBES = [
    { name: "size-badge", key: "fleet-card-badge-size-T-0402" },
    { name: "size-xs", key: "fleet-card-size-T-0401" },
    { name: "size-s", key: "fleet-card-size-T-0402" },
    { name: "size-m", key: "fleet-card-size-T-0403" },
    { name: "size-l", key: "fleet-card-size-T-0404" },
    { name: "risk-badge", key: "fleet-card-badge-risk-T-0402" },
    { name: "risk-standard", key: "fleet-card-risk-T-0402" },
    { name: "risk-risky", key: "fleet-card-risk-T-0403" },
    { name: "risk-trivial", key: "fleet-card-risk-T-0401" },
    { name: "risk-unclassified", key: "fleet-card-risk-T-0404" },
    { name: "priority-badge", key: "fleet-card-badge-priority-T-0403" },
    { name: "priority-value", key: "fleet-card-priority-T-0403" },
] as const

export const GUI_DESIGN_TOKEN_EXPRESSION = `(() => {
  const probes = ${JSON.stringify(DESIGN_TOKEN_PROBES)};
  const snapshot = {};
  for (const probe of probes) {
    const el = document.querySelector('[data-key="' + probe.key + '"]');
    if (!el) throw new Error("missing design token element: " + probe.key);
    const style = getComputedStyle(el);
    snapshot[probe.name] = {
      text: (el.textContent || "").trim(),
      color: style.color,
      fontSize: style.fontSize,
      borderTopWidth: style.borderTopWidth,
      borderTopStyle: style.borderTopStyle,
      borderTopColor: style.borderTopColor,
      borderRadius: style.borderRadius,
      padding: style.padding
    };
  }
  return snapshot;
})()`

/** Compares computed card metadata design tokens with a reviewed snapshot. */
export function diffDesignTokens(expected: DesignTokenBaseline, actual: DesignTokenBaseline): string[] {
    const differences: string[] = []
    const keys = [...new Set([...Object.keys(expected), ...Object.keys(actual)])].sort()
    for (const key of keys) {
        const expectedValue = expected[key]
        const actualValue = actual[key]
        if (!expectedValue) {
            differences.push(`unexpected design token probe: ${key}`)
            continue
        }
        if (!actualValue) {
            differences.push(`missing design token probe: ${key}`)
            continue
        }
        for (const field of DESIGN_TOKEN_FIELDS) {
            if (expectedValue[field] !== actualValue[field]) {
                differences.push(
                    `${key}.${field}: expected ${JSON.stringify(expectedValue[field])}, got ${JSON.stringify(actualValue[field])}`,
                )
            }
        }
    }
    return differences
}
