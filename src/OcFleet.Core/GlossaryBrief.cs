namespace OcFleet.Core;

/// <summary>
/// Renders the <c>GLOSSARY:</c> block that task briefs carry, so every brief
/// receives the applicable terms deterministically instead of relying on the
/// orchestrator to copy them. Pure: no I/O and no clock.
/// </summary>
public static class GlossaryBrief
{
    /// <summary>Line returned when no glossary term applies.</summary>
    public const string NoneDefined = "GLOSSARY: none defined";

    /// <summary>
    /// Renders <c>GLOSSARY:</c> followed by one <c>- term: definition</c> line
    /// per term, ordered by canonical name, with an <c>(avoid: aliases)</c>
    /// suffix when the term lists aliases. Returns <see cref="NoneDefined"/>
    /// for an empty sequence.
    /// </summary>
    public static string Render(IEnumerable<GlossaryTerm> terms)
    {
        var lines = terms
            .OrderBy(term => term.Term, StringComparer.Ordinal)
            .Select(Line)
            .ToList();
        return lines.Count == 0 ? NoneDefined : string.Join('\n', ["GLOSSARY:", .. lines]);
    }

    private static string Line(GlossaryTerm term) =>
        term.Aliases.Count == 0
            ? $"- {term.Term}: {term.Definition}"
            : $"- {term.Term}: {term.Definition} (avoid: {string.Join(", ", term.Aliases)})";
}
