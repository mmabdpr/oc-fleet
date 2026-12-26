using System.Text;
using System.Text.Json;

namespace OcFleet.Core;

/// <summary>
/// One entry of a project's ubiquitous language: a canonical term, its
/// definition, and the aliases the project has chosen to avoid.
/// </summary>
public sealed record GlossaryTerm
{
    public required string Term { get; init; }
    public required string Definition { get; init; }
    public IReadOnlyList<string> Aliases { get; init; } = [];
    public IReadOnlyList<string> Scope { get; init; } = [];
    public string Status { get; init; } = GlossaryStatus.Active;
    public required string CreatedAt { get; init; }
    public required string UpdatedAt { get; init; }

    public bool AppliesTo(IReadOnlyList<string> touches) =>
        Scope.Count == 0 || touches.Count == 0 || FleetValues.TouchesOverlap(Scope, touches);
}

public static class GlossaryStatus
{
    public const string Active = "active";
    public const string Archived = "archived";
}

public sealed record GlossaryBook
{
    public int Schema { get; init; } = 1;
    public IReadOnlyList<GlossaryTerm> Terms { get; init; } = [];
}

public sealed record GlossaryUpdate
{
    public string? Definition { get; init; }
    public IReadOnlyList<string>? Aliases { get; init; }
    public IReadOnlyList<string>? Scope { get; init; }
    public bool? Active { get; init; }
}

/// <summary>
/// Durable per-project glossary stored in <c>.fleet/glossary.json</c>. Reads
/// (<see cref="Load"/>, <see cref="List"/>, <see cref="Get"/>) never write;
/// state changes go only through <see cref="Seed"/>, <see cref="Add"/>,
/// <see cref="Update"/>, and <see cref="Archive"/>. Terms are never deleted.
/// </summary>
public sealed class FleetGlossary(string root, IClock clock, IFleetFileSystem files)
{
    private readonly string _path = FleetRoot.GlossaryPath(root);
    private readonly string _lockPath = Path.Combine(root, FleetRoot.FleetDir, FleetRoot.GlossaryLockName);

    public GlossaryBook Load()
    {
        if (!files.FileExists(_path))
        {
            return new GlossaryBook();
        }

        try
        {
            var json = files.ReadAllText(_path, Encoding.UTF8);
            GlossaryBook? book = JsonSerializer.Deserialize<GlossaryBook>(json, FleetJson.ConfigOptions);
            return book ?? new GlossaryBook();
        }
        catch (JsonException error)
        {
            throw new FleetException($"invalid_glossary: {_path}: {error.Message}", "invalid_glossary");
        }
    }

    /// <summary>
    /// Terms ordered by canonical name. Archived terms are excluded unless
    /// requested; when <paramref name="touches"/> is given, only global terms
    /// and terms whose scope overlaps those paths are returned.
    /// </summary>
    public IReadOnlyList<GlossaryTerm> List(bool includeArchived = false, IReadOnlyList<string>? touches = null) =>
        Load().Terms
            .Where(item => (includeArchived || item.Status != GlossaryStatus.Archived)
                           && (touches is null || item.AppliesTo(touches)))
            .OrderBy(item => Key(item.Term), StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The rendered <c>GLOSSARY:</c> block for the active terms applicable to
    /// <paramref name="touches"/>. A read: it never writes.
    /// </summary>
    public string Brief(IReadOnlyList<string>? touches) => GlossaryBrief.Render(List(false, touches));

    public GlossaryTerm Get(string term)
    {
        var key = Key(Require(term, "term"));
        return Load().Terms.FirstOrDefault(item => Key(item.Term) == key)
            ?? throw new FleetException($"unknown glossary term: {term.Trim()}", "term_not_found");
    }

    /// <summary>Creates an empty glossary file only when none exists.</summary>
    public bool Seed()
    {
        if (files.FileExists(_path))
        {
            return false;
        }

        Mutate(book => book);
        return true;
    }

    public GlossaryTerm Add(string term, string definition, IReadOnlyList<string>? aliases = null, IReadOnlyList<string>? scope = null)
    {
        var name = CollapseSpaces(Require(term, "term"));
        var body = Require(definition, "definition");
        List<string> normalizedAliases = NormalizeAliases(aliases);
        IReadOnlyList<string> normalizedScope = FleetValues.NormalizeTouches(scope);
        GlossaryTerm? added = null;
        Mutate(book =>
        {
            if (book.Terms.Any(item => Key(item.Term) == Key(name)))
            {
                throw new FleetException($"glossary term already exists: {name}", "term_exists");
            }

            var now = FleetTime.Format(clock.UtcNow);
            added = new GlossaryTerm
            {
                Term = name,
                Definition = body,
                Aliases = normalizedAliases,
                Scope = normalizedScope,
                CreatedAt = now,
                UpdatedAt = now,
            };
            RejectCollisions(book, added);
            return book with { Terms = [.. book.Terms, added] };
        });
        return added!;
    }

    public GlossaryTerm Update(string term, GlossaryUpdate patch)
    {
        var key = Key(Require(term, "term"));
        GlossaryTerm? updated = null;
        Mutate(book =>
        {
            GlossaryTerm current = book.Terms.FirstOrDefault(item => Key(item.Term) == key)
                ?? throw new FleetException($"unknown glossary term: {term.Trim()}", "term_not_found");
            var status = current.Status;
            if (patch.Active is not null)
            {
                status = patch.Active.Value ? GlossaryStatus.Active : GlossaryStatus.Archived;
            }

            updated = current with
            {
                Definition = patch.Definition is null ? current.Definition : Require(patch.Definition, "definition"),
                Aliases = patch.Aliases is null ? current.Aliases : NormalizeAliases(patch.Aliases),
                Scope = patch.Scope is null ? current.Scope : FleetValues.NormalizeTouches(patch.Scope),
                Status = status,
                UpdatedAt = FleetTime.Format(clock.UtcNow),
            };
            RejectCollisions(book, updated);
            return book with { Terms = book.Terms.Select(item => Key(item.Term) == key ? updated : item).ToList() };
        });
        return updated!;
    }

    public GlossaryTerm Archive(string term) => Update(term, new GlossaryUpdate { Active = false });

    private void Mutate(Func<GlossaryBook, GlossaryBook> change)
    {
        files.CreateDirectory(Path.GetDirectoryName(_path)!);
        for (var attempt = 0; attempt <= 59; attempt++)
        {
            try
            {
                using Stream lockFile = files.OpenExclusive(_lockPath);
                GlossaryBook next = change(Load());
                var temp = _path + ".tmp";
                files.WriteAllText(temp, JsonSerializer.Serialize(next, FleetJson.Options), Encoding.UTF8);
                MoveIntoPlace(temp);
                return;
            }
            catch (IOException) when (attempt < 59)
            {
                clock.Sleep(TimeSpan.FromMilliseconds(50));
            }
        }
    }

    /// <summary>
    /// Replaces the glossary with the staged file. When the replace fails the
    /// staged file is removed best effort and the original failure propagates
    /// unchanged, so the caller's retry on <see cref="IOException"/> still works.
    /// </summary>
    private void MoveIntoPlace(string temp)
    {
        try
        {
            files.Move(temp, _path);
        }
        catch
        {
            _ = TryDelete(temp);
            throw;
        }
    }

    /// <summary>Best-effort delete; a cleanup failure must never mask the original error.</summary>
    private bool TryDelete(string path)
    {
        try
        {
            files.DeleteFile(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// An active term may not share its name or an avoided alias with another
    /// active term, and may not list its own name as an alias to avoid.
    /// </summary>
    private static void RejectCollisions(GlossaryBook book, GlossaryTerm candidate)
    {
        if (candidate.Status == GlossaryStatus.Archived)
        {
            return;
        }

        var own = Key(candidate.Term);
        var names = candidate.Aliases.Select(Key).Append(own).ToList();
        if (candidate.Aliases.Any(alias => Key(alias) == own))
        {
            throw new FleetException($"alias collides with its own term: {candidate.Term}", "alias_collision");
        }

        foreach (GlossaryTerm? other in book.Terms.Where(item => Key(item.Term) != own && item.Status != GlossaryStatus.Archived))
        {
            IEnumerable<string> taken = other.Aliases.Select(Key).Append(Key(other.Term));
            var clash = names.Intersect(taken, StringComparer.Ordinal).FirstOrDefault();
            if (clash is not null)
            {
                throw new FleetException(
                    $"alias or term '{clash}' collides with glossary term '{other.Term}'",
                    "alias_collision");
            }
        }
    }

    private static List<string> NormalizeAliases(IReadOnlyList<string>? values) =>
        (values ?? [])
            .Select(CollapseSpaces)
            .Where(value => value.Length > 0)
            .DistinctBy(Key, StringComparer.Ordinal)
            .ToList();

    private static string Require(string value, string name)
    {
        var text = value.Trim();
        if (text.Length == 0)
        {
            throw new FleetException($"{name} is required", "validation");
        }
        return text;
    }

    private static string CollapseSpaces(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Key(string value) => CollapseSpaces(value).ToLowerInvariant();
}
