using System.Text.Json;

namespace BoardPrototype.Core;

/// <summary>
/// Deterministic fingerprint of the framework-neutral view used by hosts to
/// skip control-tree rebuilds when a refresh produces unchanged content.
/// </summary>
public static class BoardViewFingerprint
{
    public static string Compute(BoardView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return JsonSerializer.Serialize(view);
    }
}
