/**
 * Shared display-copy policy for GUI and TUI notices. Logs keep raw detail;
 * this helper runs only at user-facing display sinks.
 */
const UNSAFE_PUBLIC_TEXT = new RegExp(
    [
        "\\bses_[A-Za-z0-9_-]+",
        "\\bfile:(?://|/)",
        "(^|[\\s(\"'`=:;,\\[{<|])/(?!fleet(?![A-Za-z0-9_/-]|\\.[A-Za-z0-9_]))(?:[^\\s/\\\\(\"'`=:;,\\[\\]]+/)*[^\\s/\\\\(\"'`=:;,\\[\\]]+",
        "(^|[\\s(\"'`=:;,\\[{<|])~/",
        "\\b[A-Za-z]:[\\\\/]",
        "\\\\\\\\[^\\s\\\\/]+\\\\[^\\s\\\\/]+",
        "(^|[\\s(\"'`=:;,/\\\\\\[{<|])\\.fleet(?![A-Za-z0-9_])",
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
        "\\b(?:4\\d{2}|5\\d{2})\\s+(?:bad request|unauthorized|payment required|forbidden|not found|method not allowed|not acceptable|proxy authentication required|request timeout|conflict|gone|length required|precondition failed|payload too large|uri too long|unsupported media type|range not satisfiable|expectation failed|unprocessable entity|too early|too many requests|internal server error|not implemented|bad gateway|service unavailable|gateway time-?out|http version not supported)\\b",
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
