/**
 * Shared display-copy policy for GUI and TUI notices. Logs keep raw detail;
 * this helper runs only at user-facing display sinks.
 */
const UNSAFE_PUBLIC_TEXT = new RegExp(
    [
        "\\bses_[A-Za-z0-9_-]+",
        "(^|[\\s(\"'`=:;,])/(?:[^\\s/\\\\(\"'`=:;,]+/)*[^\\s/\\\\(\"'`=:;,]+",
        "(^|[\\s(\"'`=:;,])~/",
        "\\b[A-Za-z]:[\\\\/]",
        "\\\\\\\\[^\\s\\\\/]+\\\\[^\\s\\\\/]+",
        "(^|[\\s(\"'`=:;,/\\\\])\\.fleet(?![A-Za-z0-9_])",
        "(^|\\n)\\s*at\\s+(?:async\\s+)?(?:[^\\s()]+\\s+)?(?:\\([^\\s()]+:\\d+(?::\\d+)?\\)|[^\\s()]*[\\\\/][^\\s()]*:\\d+(?::\\d+)?|[A-Za-z<][\\w<>.-]*:\\d+(?::\\d+)?)",
        "\\b[\\w.-]+\\.(?:[cm]?[jt]sx?|py|cs|json|rs|go):\\d+(?::\\d+)?\\b",
        "\\bfleet_[A-Za-z0-9_]+\\b",
        "\\boc-fleet engine\\b",
        "\\bplugin\\.engine\\b",
        "\\bengine\\s+(?:busy|timeout|timed out|error|failed|failure|unavailable|status|transport)\\b",
        "\\brpc(?:\\b|_)",
        "\\bsqlite\\b",
        "\\bHTTP(?:\\s+\\d{3}|\\s+status)?\\b",
        "\\bUnexpectedStatus(?:\\s*:\\s*\\d{3})?\\b",
        "\\bloop session\\b",
    ].join("|"),
    "i",
)

/** Return public copy for a display sink, or the caller's fallback when raw text exposes internals. */
export function publicText(raw: unknown, fallback: string): string {
    const text = typeof raw === "string" ? raw : ""
    const trimmed = text.trim()
    if (!trimmed) return fallback
    if (UNSAFE_PUBLIC_TEXT.test(trimmed)) return fallback
    return trimmed
}
