using System.Globalization;
using OcFleet.Core;

namespace BoardPrototype.Core;

/// <summary>Outcome of a native folder or archive picker interaction.</summary>
public enum FleetPickOutcome
{
    Selected,
    Cancelled,
    NotLocal,
}

/// <summary>Result returned by an owned native picker port.</summary>
public sealed record FleetPickResult(FleetPickOutcome Outcome, string? Path)
{
    public static FleetPickResult Selected(string path) => new(FleetPickOutcome.Selected, path);

    public static FleetPickResult Cancelled { get; } = new(FleetPickOutcome.Cancelled, null);

    public static FleetPickResult NotLocal { get; } = new(FleetPickOutcome.NotLocal, null);
}

/// <summary>Owned port for the native folder/archive pickers.</summary>
public interface IFleetPicker
{
    Task<FleetPickResult> PickFolderAsync(string? startingDirectory);

    Task<FleetPickResult> PickArchiveAsync(string? startingDirectory);
}

/// <summary>App-owned preferences stored outside every Fleet workspace.</summary>
public sealed record FleetPreferences(
    string? LastOpenedRoot,
    IReadOnlyList<string> RecentRoots,
    IReadOnlyDictionary<string, DateTimeOffset>? LastOpenedAt = null)
{
    public static FleetPreferences Empty { get; } = new(null, []);
}

/// <summary>Result of loading preferences, including a non-fatal warning.</summary>
public sealed record FleetPreferencesLoad(FleetPreferences Preferences, string? Warning);

/// <summary>Owned app-settings port for recent roots and the last opened Fleet.</summary>
public interface IFleetPreferences
{
    string Location { get; }

    FleetPreferencesLoad Load();

    void Save(FleetPreferences preferences);
}

/// <summary>Classification of a read-only workspace inspection.</summary>
public enum FleetInspectionStatus
{
    Available,
    Empty,
    ReadOnly,
    Missing,
    Corrupt,
    Unreadable,
    NeedsUpgrade,
    Outdated,
    NotLocal,
}

/// <summary>Prepared board client for a readable workspace.</summary>
public sealed record FleetBoardSession(
    string Root,
    string Name,
    BoardClient Client,
    BoardView InitialView,
    bool IsEmpty,
    bool IsReadOnly,
    ILoopPauseReadPort LoopPause)
{
    public int TaskCount => InitialView.Columns.Sum(column => column.Count);
}

/// <summary>Read-only inspection of a candidate workspace root.</summary>
public sealed record FleetInspection(
    FleetInspectionStatus Status,
    string Root,
    string Name,
    string? Detail,
    FleetBoardSession? Session,
    bool FolderMissing = false)
{
    public bool IsOpenable => Status is FleetInspectionStatus.Available
        or FleetInspectionStatus.Empty
        or FleetInspectionStatus.ReadOnly;
}

/// <summary>Owned port for inspecting a workspace without writing or upgrading it.</summary>
public interface IFleetInspector
{
    FleetInspection Inspect(string root);
}

/// <summary>Manifest-derived summary shown before an explicit import confirmation.</summary>
public sealed record FleetImportPreview(
    string Archive,
    string ArchiveName,
    int Schema,
    string Format,
    bool IncludesConfig,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Entries,
    IReadOnlyList<string> Attachments,
    int EntryCount);

/// <summary>Classification of a candidate import destination.</summary>
public enum FleetDestinationStatus
{
    New,
    Empty,
    Blocked,
    Invalid,
}

/// <summary>Read-only check of a destination folder.</summary>
public sealed record FleetDestinationCheck(
    FleetDestinationStatus Status,
    string Detail,
    IReadOnlyList<string> ExistingEntries);

/// <summary>Owned import port composed over the existing backup handlers and target.</summary>
public interface IFleetImport
{
    FleetImportPreview Preview(string archive);

    FleetDestinationCheck CheckDestination(string destinationRoot);

    ImportFleetResult Import(string archive, string destinationRoot);
}

/// <summary>Services wired at the application composition root for open/import.</summary>
public sealed record FleetOpenServices(
    IFleetPreferences Preferences,
    IFleetInspector Inspector,
    IFleetImport Import);

/// <summary>Pages rendered by the Fleet open/import workflow.</summary>
public enum FleetOpenPage
{
    Welcome,
    Preferences,
    Opening,
    Verifying,
    RecentInspection,
    FolderValidation,
    BoardReadFailure,
    ReadOnly,
    ImportConfirm,
    ImportBlocked,
    Importing,
    ImportSuccess,
    ImportError,
}

/// <summary>Semantic tone for notices and status chips.</summary>
public enum FleetOpenTone
{
    Neutral,
    Info,
    Success,
    Warning,
    Danger,
}

/// <summary>Visual kind of an action button.</summary>
public enum FleetOpenButtonKind
{
    Primary,
    Secondary,
}

/// <summary>Visible notice with text and semantic tone, never color alone.</summary>
public sealed record FleetOpenNotice(FleetOpenTone Tone, string Title, string Text);

/// <summary>Label/value row in a dialog summary.</summary>
public sealed record FleetOpenSummaryRow(
    string Label,
    string Value,
    string? Badge = null,
    bool BadgeOnly = false);

/// <summary>Action button descriptor with enabled, busy, and focus state.</summary>
public sealed record FleetOpenButtonView(
    string Key,
    string Label,
    FleetOpenButtonKind Kind,
    bool IsEnabled,
    bool IsBusy,
    bool IsFocused);

/// <summary>Restore-last-Fleet card state.</summary>
public sealed record FleetOpenRestoreView(
    bool IsEnabled,
    string Name,
    string Meta,
    string ButtonLabel,
    string DisabledReason);

/// <summary>One recent Fleet row with path, metadata, status, and availability.</summary>
public sealed record FleetOpenRecentView(
    string Root,
    string Name,
    string DisplayPath,
    string Meta,
    string StatusLabel,
    FleetOpenTone Tone,
    bool CanOpen,
    bool IsMissing,
    bool FolderMissing = false);

/// <summary>Archive/import details shared by confirmation, blocked, and busy pages.</summary>
public sealed record FleetOpenImportView(
    string ArchiveName,
    string ArchivePath,
    string Contents,
    string Destination,
    string DestinationBadge,
    string Writes,
    bool IncludesConfig,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Entries,
    string ProgressLabel,
    string? CancelDisabledReason);

/// <summary>Complete framework-neutral descriptor of the current welcome/open/import screen.</summary>
public sealed record FleetOpenView(
    FleetOpenPage Page,
    string WindowTitle,
    string Eyebrow,
    string Heading,
    string Description,
    bool IsBusy,
    bool ShowsDialog,
    IReadOnlyList<FleetOpenNotice> Notices,
    IReadOnlyList<FleetOpenSummaryRow> Summary,
    FleetOpenRestoreView Restore,
    IReadOnlyList<FleetOpenRecentView> Recents,
    FleetOpenImportView? Import,
    IReadOnlyList<FleetOpenButtonView> Buttons,
    string FocusKey,
    string? ActionNote)
{
    /// <summary>
    /// Gets whether the sheet renders the summary panel before its notice
    /// banners, matching the import confirmation and blocked mockups.
    /// </summary>
    public bool SummaryBeforeNotices { get; init; }
}

/// <summary>Text helpers for path display in the open/import workflow.</summary>
public static class FleetOpenFormatting
{
    public static string DisplayPath(string root, string homeDirectory)
    {
        if (string.IsNullOrEmpty(homeDirectory))
        {
            return root;
        }

        if (string.Equals(root, homeDirectory, StringComparison.Ordinal))
        {
            return "~";
        }

        var prefix = homeDirectory + Path.DirectorySeparatorChar;
        return root.StartsWith(prefix, StringComparison.Ordinal)
            ? "~" + root[homeDirectory.Length..]
            : root;
    }
}

/// <summary>One confirmed import request handed to the background import call.</summary>
public sealed record FleetImportRequest(string Archive, string DestinationRoot);

/// <summary>Result of reading an archive manifest and checking its default destination off the UI thread.</summary>
public sealed record FleetArchivePreviewCheck(
    string Archive,
    FleetImportPreview Preview,
    string Destination,
    FleetDestinationCheck Check);

/// <summary>
/// Pure open/import state machine. Read paths only inspect through read-only
/// ports; import writes only after explicit confirmation through the owned
/// import port. UI hosts perform inspection/import off the UI thread and feed
/// results back through CompleteOpen/CompleteImport/FailImport.
/// </summary>
public sealed class FleetOpenWorkflow
{
    public const int MaxRecentRoots = 8;

    public const string ConfirmNoticeText =
        "Nothing is written before you choose Import Archive. Cancel before confirming leaves the destination untouched; "
        + "a failed import attempts to roll back files it already moved.";

    public const string CancelDuringImportReason =
        "Import cannot be cancelled once it starts. Cancel returns when the import finishes.";

    private readonly IFleetPicker _picker;
    private readonly IFleetPreferences _preferences;
    private readonly IFleetInspector _inspector;
    private readonly IFleetImport _import;
    private readonly Func<DateTimeOffset> _utcNow;

    private FleetPreferences _preferencesData = FleetPreferences.Empty;
    private string? _preferenceWarning;
    private FleetOpenPage _page = FleetOpenPage.Welcome;
    private string? _currentOpenRoot;
    private string _currentOpenName = "Folder";
    private string? _replaceRecentRoot;
    private FleetInspection? _inspection;
    private string? _archivePath;
    private FleetImportPreview? _preview;
    private string? _destination;
    private FleetDestinationCheck? _destinationCheck;
    private ImportFleetResult? _importResult;
    private string? _importErrorTitle;
    private string? _importErrorText;
    private bool _importErrorTransient;
    private FleetBoardSession? _pendingBoard;
    private bool _deferRecentInspection;

    public FleetOpenWorkflow(
        IFleetPicker picker,
        IFleetPreferences preferences,
        IFleetInspector inspector,
        IFleetImport import,
        Func<DateTimeOffset>? utcNow = null)
    {
        _picker = picker ?? throw new ArgumentNullException(nameof(picker));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));
        _import = import ?? throw new ArgumentNullException(nameof(import));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        View = BuildWelcomeView(FleetPreferences.Empty, null);
    }

    public FleetOpenView View { get; private set; }

    public string? PendingOpenRoot { get; private set; }

    public FleetImportRequest? PendingImport { get; private set; }

    public string? PendingPreviewArchive { get; private set; }

    public IReadOnlyList<string>? PendingRecentRoots { get; private set; }

    public bool HasPendingBoard => _pendingBoard is not null;

    public FleetBoardSession? TakePendingBoard()
    {
        FleetBoardSession? board = _pendingBoard;
        _pendingBoard = null;
        return board;
    }

    public FleetOpenView Start()
    {
        _deferRecentInspection = false;
        return StartCore();
    }

    /// <summary>
    /// Starts the workflow while deferring recent-workspace inspection so a UI
    /// host can run it off the UI thread and return results through
    /// <see cref="CompleteRecentInspections"/>.
    /// </summary>
    public FleetOpenView StartDeferred()
    {
        _deferRecentInspection = true;
        return StartCore();
    }

    private FleetOpenView StartCore()
    {
        FleetPreferencesLoad loaded = _preferences.Load();
        _preferencesData = Normalize(loaded.Preferences);
        _preferenceWarning = loaded.Warning;
        if (_preferencesData.LastOpenedRoot is not null)
        {
            return StartOpening(_preferencesData.LastOpenedRoot, null);
        }

        return ShowWelcomeOrPending();
    }

    private FleetOpenView ShowWelcomeOrPending()
    {
        if (_deferRecentInspection && _preferencesData.RecentRoots.Count > 0)
        {
            PendingRecentRoots = _preferencesData.RecentRoots.ToArray();
            _page = FleetOpenPage.RecentInspection;
            View = BuildRecentInspectionView();
            return View;
        }

        return BuildWelcomeView(_preferencesData, _preferenceWarning);
    }

    public FleetInspection[] InspectPendingRecents()
    {
        return PendingRecentRoots is null
            ? []
            : PendingRecentRoots.Select(InspectSafe).ToArray();
    }

    public FleetOpenView CompleteRecentInspections(IReadOnlyList<FleetInspection> inspections)
    {
        ArgumentNullException.ThrowIfNull(inspections);
        if (_page != FleetOpenPage.RecentInspection)
        {
            return View;
        }

        if (inspections.Count != _preferencesData.RecentRoots.Count)
        {
            throw new ArgumentException(
                "Recent inspections must match the saved recent workspace count.",
                nameof(inspections));
        }

        PendingRecentRoots = null;
        return BuildWelcomeView(_preferencesData, _preferenceWarning, inspections);
    }

    public FleetOpenView ShowPreferences()
    {
        _page = FleetOpenPage.Preferences;
        View = BuildPreferencesView();
        return View;
    }

    public FleetOpenView RestoreLast()
    {
        if (_preferencesData.LastOpenedRoot is null)
        {
            return View;
        }

        return StartOpening(_preferencesData.LastOpenedRoot, null);
    }

    public FleetOpenView OpenRecent(string root) => StartOpening(root, null);

    public FleetOpenView RemoveRecent(string root)
    {
        string[] remaining = _preferencesData.RecentRoots
            .Where(candidate => !string.Equals(candidate, root, StringComparison.Ordinal))
            .ToArray();
        string? last = string.Equals(_preferencesData.LastOpenedRoot, root, StringComparison.Ordinal)
            ? null
            : _preferencesData.LastOpenedRoot;
        _preferencesData = new FleetPreferences(last, remaining, RemoveTimestamp(root));
        SavePreferences();
        ResetTransientState();
        return ShowWelcomeOrPending();
    }

    public async Task<FleetOpenView> ChooseFolderAsync()
    {
        FleetPickResult result;
        try
        {
            result = await _picker.PickFolderAsync(StartingDirectory).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return ShowPickerFailure(exception);
        }

        return CompleteFolderPick(result, null, "open-folder");
    }

    public async Task<FleetOpenView> ChooseAnotherFolderAsync()
    {
        FleetPickResult result;
        try
        {
            result = await _picker.PickFolderAsync(StartingDirectory).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return ShowPickerFailure(exception);
        }

        return CompleteFolderPick(result, null, "choose-folder");
    }

    public async Task<FleetOpenView> LocateRecentAsync(string root)
    {
        FleetPickResult result;
        try
        {
            result = await _picker.PickFolderAsync(StartingDirectory).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return ShowPickerFailure(exception);
        }

        if (result.Outcome == FleetPickOutcome.Cancelled)
        {
            return ApplyFocus(View, "recent-locate:" + root);
        }

        return CompleteFolderPick(result, root, "recent-locate:" + root);
    }

    public FleetInspection Inspect(string root) => InspectSafe(root);

    public FleetOpenView CompleteOpen(FleetInspection inspection)
    {
        ArgumentNullException.ThrowIfNull(inspection);
        if (_page != FleetOpenPage.Opening)
        {
            return View;
        }

        PendingOpenRoot = null;
        _inspection = inspection;
        return inspection.Status switch
        {
            FleetInspectionStatus.Available or FleetInspectionStatus.Empty => CompleteReadableOpen(inspection),
            FleetInspectionStatus.ReadOnly => CompleteReadOnlyOpen(inspection),
            FleetInspectionStatus.Corrupt or FleetInspectionStatus.Unreadable => ShowReadFailure(inspection),
            _ => ShowInspectionValidation(inspection),
        };
    }

    private FleetOpenView CompleteReadableOpen(FleetInspection inspection)
    {
        if (inspection.Session is null)
        {
            return ShowReadFailure(inspection);
        }

        SaveAfterOpen(inspection.Root);
        _pendingBoard = inspection.Session;
        _page = FleetOpenPage.Welcome;
        return View;
    }

    private FleetOpenView CompleteReadOnlyOpen(FleetInspection inspection)
    {
        if (inspection.Session is null)
        {
            return ShowReadFailure(inspection);
        }

        _page = FleetOpenPage.ReadOnly;
        View = BuildReadOnlyView(inspection);
        return View;
    }

    private FleetOpenView ShowInspectionValidation(FleetInspection inspection)
    {
        if (inspection.Status == FleetInspectionStatus.NeedsUpgrade)
        {
            string detail = DetailSentence(inspection.Detail, "Board schema is older than this app.");
            return ShowValidationForInspection(
                inspection,
                "Fleet checked the selected folder before opening it. This board needs a schema upgrade before Fleet can open it.",
                "Board needs a schema upgrade",
                "“" + inspection.Name + "” needs a schema upgrade before it can open. " + detail
                + " Choose another folder. No schema upgrade was attempted.",
                detail + " No upgrade attempted.");
        }

        if (inspection.Status == FleetInspectionStatus.Outdated)
        {
            string detail = DetailSentence(inspection.Detail, "Board schema is newer than this app.");
            return ShowValidationForInspection(
                inspection,
                "Fleet checked the selected folder before opening it. This board needs a newer Fleet version.",
                "Board schema is too new",
                "“" + inspection.Name + "” needs a newer Fleet version before it can open. " + detail
                + " Choose another folder or update Fleet. No schema upgrade was attempted.",
                detail + " No upgrade attempted.");
        }

        if (inspection.Status == FleetInspectionStatus.NotLocal)
        {
            return ShowValidationForInspection(
                inspection,
                "Fleet checked the selected folder before opening it. The folder is not a Fleet workspace.",
                "Not a Fleet workspace",
                "Choose a local folder on this computer. “" + inspection.Name
                + "” is not a local Fleet workspace.",
                "No upgrade attempted.");
        }

        return ShowValidationForInspection(
            inspection,
            "Fleet checked the selected folder before opening it. The folder is not a Fleet workspace.",
            "Not a Fleet workspace",
            "“" + inspection.Name
            + "” doesn’t contain a Fleet board or rules. Choose a folder that holds a Fleet workspace, "
            + "or import an archive into an empty folder.",
            "No upgrade attempted.");
    }

    public FleetOpenView OpenReadOnly()
    {
        if (_page != FleetOpenPage.ReadOnly)
        {
            return View;
        }

        FleetBoardSession session = _inspection!.Session!;
        SaveAfterOpen(_inspection.Root);
        _pendingBoard = session;
        _page = FleetOpenPage.Welcome;
        return View;
    }

    public FleetOpenView TryAgain()
    {
        if (_currentOpenRoot is null)
        {
            return View;
        }

        return StartOpening(_currentOpenRoot, _replaceRecentRoot);
    }

    public FleetOpenView Cancel()
    {
        if (_page is FleetOpenPage.Opening
            or FleetOpenPage.Verifying
            or FleetOpenPage.RecentInspection
            or FleetOpenPage.Importing
            or FleetOpenPage.Welcome)
        {
            return View;
        }

        ResetTransientState();
        return ShowWelcomeOrPending();
    }

    public FleetOpenView Done()
    {
        if (_page != FleetOpenPage.ImportSuccess)
        {
            return View;
        }

        ResetTransientState();
        return ShowWelcomeOrPending();
    }

    public async Task<FleetOpenView> ChooseArchiveAsync()
    {
        FleetPickResult result;
        try
        {
            result = await _picker.PickArchiveAsync(StartingDirectory).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return ShowImportError(exception, null);
        }

        return CompleteArchivePick(result);
    }

    public Task<FleetOpenView> ChooseAnotherArchiveAsync() => ChooseArchiveAsync();

    public async Task<FleetOpenView> ChangeDestinationAsync()
    {
        if (_preview is null || _destination is null)
        {
            return View;
        }

        FleetPickResult result;
        try
        {
            result = await _picker.PickFolderAsync(_destination).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return SetBlockedDestination(
                new FleetDestinationCheck(
                    FleetDestinationStatus.Invalid,
                    "The folder picker could not be used: " + exception.Message,
                    []));
        }

        if (result.Outcome == FleetPickOutcome.Cancelled)
        {
            return ApplyFocus(View, "change-destination");
        }

        if (result.Outcome == FleetPickOutcome.NotLocal)
        {
            return SetBlockedDestination(
                new FleetDestinationCheck(
                    FleetDestinationStatus.Invalid,
                    "Choose a local folder on this computer.",
                    []));
        }

        string? normalized = TryNormalizeRoot(result.Path);
        if (normalized is null)
        {
            return SetBlockedDestination(
                new FleetDestinationCheck(
                    FleetDestinationStatus.Invalid,
                    "The selected folder path is not valid.",
                    []));
        }

        _destination = normalized;
        _destinationCheck = CheckDestinationSafe(normalized);
        _page = IsDestinationUsable(_destinationCheck)
            ? FleetOpenPage.ImportConfirm
            : FleetOpenPage.ImportBlocked;
        View = BuildImportConfirmOrBlockedView();
        return View;
    }

    public FleetOpenView ConfirmImport()
    {
        if (_page != FleetOpenPage.ImportConfirm
            || _archivePath is null
            || _destination is null
            || _preview is null
            || _destinationCheck is null
            || !IsDestinationUsable(_destinationCheck))
        {
            return View;
        }

        PendingImport = new FleetImportRequest(_archivePath, _destination);
        _page = FleetOpenPage.Importing;
        View = BuildImportingView();
        return View;
    }

    public ImportFleetResult? PerformPendingImport()
    {
        if (PendingImport is null)
        {
            return null;
        }

        return _import.Import(PendingImport.Archive, PendingImport.DestinationRoot);
    }

    public FleetOpenView CompleteImport(ImportFleetResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (_page != FleetOpenPage.Importing || _preview is null || _destination is null)
        {
            return View;
        }

        PendingImport = null;
        _importResult = result;
        SaveAfterImport(_destination);
        _page = FleetOpenPage.ImportSuccess;
        View = BuildImportSuccessView();
        return View;
    }

    public FleetOpenView FailImport(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (_page != FleetOpenPage.Importing && _page != FleetOpenPage.Verifying)
        {
            return View;
        }

        PendingImport = null;
        PendingPreviewArchive = null;
        ImportError error = Classify(failure);
        _importErrorTitle = error.Title;
        _importErrorText = error.Text;
        _importErrorTransient = error.Transient;
        _page = FleetOpenPage.ImportError;
        View = BuildImportErrorView();
        return View;
    }

    public FleetOpenView RetryImport()
    {
        if (_page != FleetOpenPage.ImportError || !_importErrorTransient || _archivePath is null)
        {
            return View;
        }

        if (_preview is null || _destination is null)
        {
            return BeginPreviewArchive(_archivePath);
        }

        _destinationCheck = CheckDestinationSafe(_destination);
        if (!IsDestinationUsable(_destinationCheck))
        {
            _page = FleetOpenPage.ImportBlocked;
            View = BuildImportConfirmOrBlockedView();
            return View;
        }

        PendingImport = new FleetImportRequest(_archivePath, _destination);
        _page = FleetOpenPage.Importing;
        View = BuildImportingView();
        return View;
    }

    public FleetOpenView OpenImported()
    {
        if (_page != FleetOpenPage.ImportSuccess || _destination is null || _importResult is null)
        {
            return View;
        }

        return StartOpening(_destination, null);
    }

    private string? StartingDirectory => _preferencesData.LastOpenedRoot;

    private FleetOpenView StartOpening(string? root, string? replaceRecentRoot)
    {
        ResetImportState();
        PendingRecentRoots = null;
        _inspection = null;
        _pendingBoard = null;
        _replaceRecentRoot = replaceRecentRoot;
        string? normalized = TryNormalizeRoot(root);
        if (normalized is null)
        {
            _currentOpenRoot = null;
            _currentOpenName = "Folder";
            PendingOpenRoot = null;
            return ShowValidation(
                "Folder",
                "—",
                "Fleet checked the selected folder before opening it. The folder is not a Fleet workspace.",
                "Not a Fleet workspace",
                "The selected folder path is not valid. Choose a local folder.",
                "No upgrade attempted.");
        }

        _currentOpenRoot = normalized;
        _currentOpenName = NameFor(normalized);
        PendingOpenRoot = normalized;
        _page = FleetOpenPage.Opening;
        View = BuildOpeningView();
        return View;
    }

    private FleetOpenView CompleteFolderPick(FleetPickResult result, string? replaceRecentRoot, string cancelFocus)
    {
        switch (result.Outcome)
        {
            case FleetPickOutcome.Cancelled:
                return ApplyFocus(View, cancelFocus);
            case FleetPickOutcome.NotLocal:
                _currentOpenRoot = null;
                _currentOpenName = "Folder";
                PendingOpenRoot = null;
                return ShowValidation(
                    "Folder",
                    "—",
                    "Fleet checked the selected folder before opening it. The folder is not a Fleet workspace.",
                    "Not a Fleet workspace",
                    "Choose a local folder on this computer.",
                    "No upgrade attempted.");
            default:
                return StartOpening(result.Path ?? string.Empty, replaceRecentRoot);
        }
    }

    private FleetOpenView ShowPickerFailure(Exception exception)
    {
        _currentOpenRoot = null;
        _currentOpenName = "Folder";
        PendingOpenRoot = null;
        return ShowValidation(
            "Folder",
            "—",
            "Fleet could not open the native folder picker. Nothing was written.",
            "Folder picker failed",
            "The folder picker could not be used: " + exception.Message,
            "No upgrade attempted.");
    }

    private FleetOpenView CompleteArchivePick(FleetPickResult result)
    {
        if (result.Outcome == FleetPickOutcome.Cancelled)
        {
            return ApplyFocus(View, "choose-archive");
        }

        if (result.Outcome == FleetPickOutcome.NotLocal)
        {
            return ShowImportError(
                new InvalidOperationException("Choose a local archive file on this computer."),
                null);
        }

        string? normalized = TryNormalizeRoot(result.Path);
        if (normalized is null)
        {
            return ShowImportError(
                new ArgumentException("The selected archive path is not valid."),
                null);
        }

        return BeginPreviewArchive(normalized);
    }

    private FleetOpenView BeginPreviewArchive(string archivePath)
    {
        ResetImportState();
        _archivePath = archivePath;
        PendingPreviewArchive = archivePath;
        _page = FleetOpenPage.Verifying;
        View = BuildVerifyingView();
        return View;
    }

    public FleetArchivePreviewCheck? PerformPendingArchiveCheck()
    {
        if (PendingPreviewArchive is not { } archive)
        {
            return null;
        }

        FleetImportPreview preview = _import.Preview(archive);
        string destination = DefaultDestination(archive);
        FleetDestinationCheck check = CheckDestinationSafe(destination);
        return new FleetArchivePreviewCheck(archive, preview, destination, check);
    }

    public FleetOpenView CompleteArchivePreview(FleetArchivePreviewCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (_page != FleetOpenPage.Verifying)
        {
            return View;
        }

        PendingPreviewArchive = null;
        _archivePath = check.Archive;
        _preview = check.Preview;
        _destination = check.Destination;
        _destinationCheck = check.Check;
        _page = IsDestinationUsable(check.Check)
            ? FleetOpenPage.ImportConfirm
            : FleetOpenPage.ImportBlocked;
        View = BuildImportConfirmOrBlockedView();
        return View;
    }

    private FleetOpenView SetBlockedDestination(FleetDestinationCheck check)
    {
        _destinationCheck = check;
        _page = FleetOpenPage.ImportBlocked;
        View = BuildImportConfirmOrBlockedView();
        return View;
    }

    private FleetDestinationCheck CheckDestinationSafe(string destination)
    {
        try
        {
            return _import.CheckDestination(destination);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new FleetDestinationCheck(FleetDestinationStatus.Invalid, exception.Message, []);
        }
    }

    private FleetOpenView ShowImportError(Exception failure, string? archivePath)
    {
        ImportError error = Classify(failure);
        _archivePath = archivePath;
        _importErrorTitle = error.Title;
        _importErrorText = error.Text;
        _importErrorTransient = error.Transient;
        PendingImport = null;
        PendingPreviewArchive = null;
        _importResult = null;
        _page = FleetOpenPage.ImportError;
        View = BuildImportErrorView();
        return View;
    }

    private FleetOpenView ShowValidationForInspection(
        FleetInspection inspection,
        string description,
        string noticeTitle,
        string noticeText,
        string schemaValue)
    {
        return ShowValidation(
            inspection.Name,
            FleetOpenFormatting.DisplayPath(inspection.Root, HomeDirectory),
            description,
            noticeTitle,
            noticeText,
            schemaValue);
    }

    private FleetOpenView ShowValidation(
        string name,
        string selectedFolder,
        string description,
        string noticeTitle,
        string noticeText,
        string schemaValue)
    {
        _page = FleetOpenPage.FolderValidation;
        FleetOpenNotice notice = new(FleetOpenTone.Danger, noticeTitle, noticeText);
        View = new FleetOpenView(
            FleetOpenPage.FolderValidation,
            "Fleet",
            "Open Folder · Validation",
            "Can’t open “" + name + "”",
            description,
            false,
            true,
            [notice],
            [
                new FleetOpenSummaryRow("Selected folder", selectedFolder),
                new FleetOpenSummaryRow("What changed", "Nothing — no files were created or modified."),
                new FleetOpenSummaryRow("Schema", schemaValue),
            ],
            DisabledRestore,
            [],
            null,
            [
                Button("cancel", "Cancel", FleetOpenButtonKind.Secondary, true, "sheet"),
                Button("choose-folder", "Choose Another Folder…", FleetOpenButtonKind.Primary, true, "sheet"),
            ],
            "sheet",
            null);
        return View;
    }

    private FleetOpenView ShowReadFailure(FleetInspection inspection)
    {
        _page = FleetOpenPage.BoardReadFailure;
        List<FleetOpenSummaryRow> rows =
        [
            new FleetOpenSummaryRow(
                "Workspace",
                inspection.Name + " · " + FleetOpenFormatting.DisplayPath(inspection.Root, HomeDirectory)),
            new FleetOpenSummaryRow(
                "What changed",
                "Nothing — no files were created, modified, or migrated."),
            new FleetOpenSummaryRow(
                "Schema",
                "Opened without a schema upgrade; no upgrade attempted."),
        ];
        if (!string.IsNullOrWhiteSpace(inspection.Detail))
        {
            rows.Add(new FleetOpenSummaryRow("Detail", inspection.Detail));
        }

        View = new FleetOpenView(
            FleetOpenPage.BoardReadFailure,
            "Fleet",
            "Open · Read failed",
            "Couldn’t read “" + inspection.Name + "”",
            "Fleet could not read the board at "
            + FleetOpenFormatting.DisplayPath(inspection.Root, HomeDirectory)
            + ". Nothing was written and no schema upgrade ran.",
            false,
            true,
            [
                new FleetOpenNotice(
                    FleetOpenTone.Danger,
                    "Board read failed",
                    "The board database or rules could not be read. The workspace folder and its files are unchanged. "
                    + "Try again, choose another folder, or cancel."),
            ],
            rows,
            DisabledRestore,
            [],
            null,
            [
                Button("cancel", "Cancel", FleetOpenButtonKind.Secondary, true, "cancel"),
                Button("choose-folder", "Choose Another Folder…", FleetOpenButtonKind.Secondary, true, "cancel"),
                Button("try-again", "Try Again", FleetOpenButtonKind.Primary, true, "cancel"),
            ],
            "cancel",
            null);
        return View;
    }

    private static FleetOpenView BuildReadOnlyView(FleetInspection inspection)
    {
        FleetBoardSession session = inspection.Session!;
        return new FleetOpenView(
            FleetOpenPage.ReadOnly,
            "Fleet",
            "Open Folder · " + inspection.Name,
            "Opened read-only",
            "The board is readable, but Fleet will not modify it or upgrade its schema.",
            false,
            true,
            [
                new FleetOpenNotice(
                    FleetOpenTone.Warning,
                    "Board opened without a schema upgrade",
                    inspection.Name
                    + " is not writable. Fleet opened it read-only; "
                    + "board edits and Fleet loop actions stay disabled."),
            ],
            [
                new FleetOpenSummaryRow(
                    "Workspace",
                    inspection.Name + " · " + FleetOpenFormatting.DisplayPath(session.Root, HomeDirectory)),
                new FleetOpenSummaryRow("Mode", string.Empty, "Read-only", true),
                new FleetOpenSummaryRow(
                    "Schema",
                    "Opened without a schema upgrade; no migration ran."),
            ],
            DisabledRestore,
            [],
            null,
            [
                Button("choose-folder", "Choose Another Folder…", FleetOpenButtonKind.Secondary, true, "open-read-only"),
                Button("open-read-only", "Open Board Read-Only", FleetOpenButtonKind.Primary, true, "open-read-only"),
            ],
            "open-read-only",
            null);
    }

    private FleetOpenView BuildOpeningView()
    {
        return new FleetOpenView(
            FleetOpenPage.Opening,
            "Fleet",
            "Open Folder · Opening",
            "Opening " + _currentOpenName + "…",
            "Reading the workspace without upgrading its schema. Nothing is written.",
            true,
            false,
            [],
            [],
            DisabledRestore,
            [],
            null,
            [
                Button("cancel", "Cancel", FleetOpenButtonKind.Secondary, false, string.Empty),
                Button("opening", "Opening…", FleetOpenButtonKind.Primary, false, string.Empty, isBusy: true),
            ],
            string.Empty,
            null);
    }

    private static FleetOpenView BuildVerifyingView()
    {
        return new FleetOpenView(
            FleetOpenPage.Verifying,
            "Fleet",
            "Import Archive · Checking",
            "Checking archive…",
            "Verifying the archive and destination without writing anything.",
            true,
            false,
            [],
            [],
            DisabledRestore,
            [],
            null,
            [
                Button("cancel", "Cancel", FleetOpenButtonKind.Secondary, false, string.Empty),
                Button("checking", "Checking…", FleetOpenButtonKind.Primary, false, string.Empty, isBusy: true),
            ],
            string.Empty,
            null);
    }

    private static FleetOpenView BuildRecentInspectionView()
    {
        return new FleetOpenView(
            FleetOpenPage.RecentInspection,
            "Fleet",
            "Welcome",
            "Checking recent Fleets…",
            "Inspecting recent workspaces without changing any files.",
            true,
            false,
            [],
            [],
            DisabledRestore,
            [],
            null,
            [
                Button("cancel", "Cancel", FleetOpenButtonKind.Secondary, false, string.Empty),
                Button("checking", "Checking…", FleetOpenButtonKind.Primary, false, string.Empty, isBusy: true),
            ],
            string.Empty,
            null);
    }

    private static string DetailSentence(string? detail, string fallback)
    {
        string value = string.IsNullOrWhiteSpace(detail) ? fallback : detail.Trim();
        return value[^1] is '.' or '!' or '?' ? value : value + ".";
    }

    private FleetOpenView BuildPreferencesView()
    {
        List<FleetOpenNotice> notices = [];
        if (_preferenceWarning is not null)
        {
            notices.Add(new FleetOpenNotice(
                FleetOpenTone.Warning,
                "Preferences need attention",
                _preferenceWarning));
        }

        return new FleetOpenView(
            FleetOpenPage.Preferences,
            "Fleet",
            "Preferences",
            "Preferences",
            "Fleet keeps recent workspaces and the last opened Fleet in app-owned settings outside every workspace repository.",
            false,
            true,
            notices,
            [
                new FleetOpenSummaryRow("Location", _preferences.Location),
                new FleetOpenSummaryRow("Storage", "Application data; outside every workspace repository"),
                new FleetOpenSummaryRow(
                    "Recent Fleets",
                    _preferencesData.RecentRoots.Count.ToString(CultureInfo.InvariantCulture) + " saved"),
            ],
            DisabledRestore,
            [],
            null,
            [Button("back", "Back", FleetOpenButtonKind.Secondary, true, "back")],
            "back",
            null);
    }

    private FleetOpenView BuildWelcomeView(
        FleetPreferences preferences,
        string? warning)
    {
        List<FleetInspection> inspections = [];
        foreach (string root in preferences.RecentRoots)
        {
            inspections.Add(InspectSafe(root));
        }

        return BuildWelcomeView(preferences, warning, inspections);
    }

    private FleetOpenView BuildWelcomeView(
        FleetPreferences preferences,
        string? warning,
        IReadOnlyList<FleetInspection> inspections)
    {
        List<FleetOpenRecentView> recentViews = [];
        FleetInspection? lastInspection = null;
        for (int index = 0; index < inspections.Count; index++)
        {
            FleetInspection inspection = inspections[index];
            if (string.Equals(
                preferences.RecentRoots[index],
                preferences.LastOpenedRoot,
                StringComparison.Ordinal))
            {
                lastInspection = inspection;
            }

            recentViews.Add(ToRecentView(inspection, preferences));
        }

        FleetOpenRestoreView restore = BuildRestore(lastInspection);
        string focus = restore.IsEnabled ? "restore-last" : "open-folder";
        List<FleetOpenNotice> notices = [];
        if (warning is not null)
        {
            notices.Add(new FleetOpenNotice(FleetOpenTone.Warning, "Preferences need attention", warning));
        }

        FleetOpenView view = new(
            FleetOpenPage.Welcome,
            "Fleet",
            "Welcome",
            "Welcome to Fleet",
            "Open a Fleet workspace to view its board, or import a portable archive into a new folder.",
            false,
            false,
            notices,
            [],
            restore,
            recentViews,
            null,
            [
                Button(
                    "restore-last",
                    restore.ButtonLabel,
                    FleetOpenButtonKind.Primary,
                    restore.IsEnabled,
                    focus),
                Button(
                    "choose-folder",
                    "Choose Folder…",
                    restore.IsEnabled ? FleetOpenButtonKind.Secondary : FleetOpenButtonKind.Primary,
                    true,
                    focus),
                Button("choose-archive", "Choose Archive…", FleetOpenButtonKind.Secondary, true, focus),
            ],
            focus,
            null);
        _page = FleetOpenPage.Welcome;
        View = view;
        return view;
    }

    private FleetOpenView BuildImportConfirmOrBlockedView()
    {
        if (_page == FleetOpenPage.ImportBlocked)
        {
            return BuildImportBlockedView();
        }

        return BuildImportConfirmView();
    }

    private FleetOpenView BuildImportConfirmView()
    {
        FleetImportPreview preview = _preview!;
        FleetDestinationCheck check = _destinationCheck!;
        string destination = _destination!;
        string contents = Contents(preview);
        string writes = "Creates a new Fleet workspace at the destination; existing files are never overwritten.";
        if (preview.IncludesConfig)
        {
            writes += " The archive includes config.json.";
        }

        List<FleetOpenNotice> notices =
        [
            new FleetOpenNotice(FleetOpenTone.Info, "Explicit confirmation", ConfirmNoticeText),
        ];
        foreach (string warning in preview.Warnings)
        {
            notices.Add(new FleetOpenNotice(FleetOpenTone.Warning, "Manifest warning", warning));
        }

        List<FleetOpenSummaryRow> rows =
        [
            new FleetOpenSummaryRow("Archive", preview.ArchiveName),
            new FleetOpenSummaryRow("Contents", contents),
            new FleetOpenSummaryRow("Destination", destination, DestinationBadge(check.Status)),
            new FleetOpenSummaryRow("Writes", writes),
        ];
        if (preview.IncludesConfig)
        {
            rows.Add(new FleetOpenSummaryRow("Includes config", FleetBackupFormat.ConfigWarning));
        }

        FleetOpenView view = new(
            FleetOpenPage.ImportConfirm,
            "Fleet",
            "Import Archive · Confirm",
            "Import “" + preview.ArchiveName + "”?",
            "Review what will be imported. Nothing is written until you choose Import Archive; "
            + "Cancel leaves the destination untouched.",
            false,
            true,
            notices,
            rows,
            DisabledRestore,
            [],
            new FleetOpenImportView(
                preview.ArchiveName,
                preview.Archive,
                contents,
                destination,
                DestinationBadge(check.Status),
                writes,
                preview.IncludesConfig,
                preview.Warnings,
                preview.Entries,
                string.Empty,
                null),
            [
                Button("cancel", "Cancel", FleetOpenButtonKind.Secondary, true, "cancel"),
                Button("change-destination", "Change Destination…", FleetOpenButtonKind.Secondary, true, "cancel"),
                Button("confirm-import", "Import Archive", FleetOpenButtonKind.Primary, true, "cancel"),
            ],
            "cancel",
            null)
        {
            SummaryBeforeNotices = true,
        };
        View = view;
        return view;
    }

    private FleetOpenView BuildImportBlockedView()
    {
        FleetImportPreview preview = _preview!;
        FleetDestinationCheck check = _destinationCheck!;
        string destination = _destination!;
        bool invalid = check.Status == FleetDestinationStatus.Invalid;
        string existing = check.ExistingEntries.Count > 0
            ? string.Join(", ", check.ExistingEntries)
            : check.Detail;
        string contents = Contents(preview);
        string badge = DestinationBadge(check.Status);
        string heading = invalid ? "Destination can’t be used" : "Destination is not empty";
        string description = invalid
            ? "Fleet could not use the selected destination. Nothing has been written; choose another folder."
            : "Import needs a new or empty folder. Nothing has been written; existing files are never overwritten.";
        string noticeTitle = invalid ? "Destination can’t be used" : "Destination is not empty";
        string noticeText = invalid
            ? check.Detail + ". Change Destination… to choose another folder."
            : destination
              + " already contains files. Import won’t overwrite them. Change Destination… to choose a new or empty folder.";
        string note = invalid
            ? "Import Archive is unavailable until a usable destination is selected. "
              + "Change Destination… reopens the folder picker."
            : "Import Archive is unavailable while the destination is not empty. "
              + "Change Destination… reopens the folder picker.";
        FleetOpenView view = new(
            FleetOpenPage.ImportBlocked,
            "Fleet",
            "Import Archive · Destination blocked",
            heading,
            description,
            false,
            true,
            [new FleetOpenNotice(FleetOpenTone.Danger, noticeTitle, noticeText)],
            [
                new FleetOpenSummaryRow("Archive", preview.ArchiveName),
                new FleetOpenSummaryRow("Contents", contents),
                new FleetOpenSummaryRow("Destination", destination, badge),
                new FleetOpenSummaryRow("Existing files", existing),
                new FleetOpenSummaryRow(
                    "Writes",
                    "Blocked — no files will be written until you choose a new or empty destination."),
            ],
            DisabledRestore,
            [],
            new FleetOpenImportView(
                preview.ArchiveName,
                preview.Archive,
                contents,
                destination,
                badge,
                "Blocked — no files will be written until you choose a new or empty destination.",
                preview.IncludesConfig,
                preview.Warnings,
                preview.Entries,
                string.Empty,
                null),
            [
                Button("cancel", "Cancel", FleetOpenButtonKind.Secondary, true, "cancel"),
                Button("change-destination", "Change Destination…", FleetOpenButtonKind.Secondary, true, "cancel"),
                Button("confirm-import", "Import Archive", FleetOpenButtonKind.Primary, false, "cancel"),
            ],
            "cancel",
            note)
        {
            SummaryBeforeNotices = true,
        };
        View = view;
        return view;
    }

    private FleetOpenView BuildImportingView()
    {
        FleetImportPreview preview = _preview!;
        string destination = _destination!;
        string contents = Contents(preview);
        string writes = "Creates a new Fleet workspace at the destination; existing files are never overwritten.";
        FleetOpenView view = new(
            FleetOpenPage.Importing,
            "Fleet",
            "Import Archive · In progress",
            "Importing " + preview.ArchiveName + "…",
            "Writing to " + destination
            + ". Files are moved into the destination as import applies; "
            + "a failure attempts rollback, but a process crash can leave partial files.",
            true,
            true,
            [],
            [
                new FleetOpenSummaryRow("Archive", preview.ArchiveName),
                new FleetOpenSummaryRow("Destination", destination),
                new FleetOpenSummaryRow("Contents", contents),
            ],
            DisabledRestore,
            [],
            new FleetOpenImportView(
                preview.ArchiveName,
                preview.Archive,
                contents,
                destination,
                DestinationBadge(_destinationCheck!.Status),
                writes,
                preview.IncludesConfig,
                preview.Warnings,
                preview.Entries,
                "Importing archive into a new Fleet workspace…",
                CancelDuringImportReason),
            [
                Button("cancel", "Cancel", FleetOpenButtonKind.Secondary, false, string.Empty),
                Button("importing", "Importing…", FleetOpenButtonKind.Primary, false, string.Empty, isBusy: true),
            ],
            string.Empty,
            CancelDuringImportReason);
        View = view;
        return view;
    }

    private FleetOpenView BuildImportSuccessView()
    {
        FleetImportPreview preview = _preview!;
        ImportFleetResult result = _importResult!;
        string destination = _destination!;
        string name = NameFor(destination);
        string[] entryPaths = result.Entries.Select(entry => entry.Path).ToArray();
        FleetOpenView view = new(
            FleetOpenPage.ImportSuccess,
            "Fleet",
            "Import Archive · Complete",
            name + " is ready",
            "The archive was imported into a new Fleet workspace.",
            false,
            true,
            [
                new FleetOpenNotice(
                    FleetOpenTone.Success,
                    "Archive imported",
                    name + " was created at "
                    + FleetOpenFormatting.DisplayPath(destination, HomeDirectory)
                    + " from " + result.Entries.Count.ToString(CultureInfo.InvariantCulture)
                    + " manifest entries, including " + KeyFiles(entryPaths) + "."),
            ],
            [
                new FleetOpenSummaryRow("Destination", destination),
                new FleetOpenSummaryRow("Source archive", preview.ArchiveName),
                new FleetOpenSummaryRow(
                    "Next",
                    "Open the workspace to view its board. Opening does not upgrade its schema."),
            ],
            DisabledRestore,
            [],
            null,
            [
                Button("done", "Done", FleetOpenButtonKind.Secondary, true, "open-imported"),
                Button(
                    "open-imported",
                    "Open " + name,
                    FleetOpenButtonKind.Primary,
                    true,
                    "open-imported"),
            ],
            "open-imported",
            null);
        View = view;
        return view;
    }

    private FleetOpenView BuildImportErrorView()
    {
        string? archiveName = _archivePath is null ? null : Path.GetFileName(_archivePath);
        string destinationRow = _destination is null ? "—" : _destination + " · unchanged";
        string stagingRow = _destination is null
            ? "Not created."
            : "Staging removed; destination rollback is best-effort.";
        List<FleetOpenButtonView> buttons =
        [
            Button("cancel", "Cancel", FleetOpenButtonKind.Secondary, true, "cancel"),
            Button(
                "choose-archive",
                "Choose Another Archive…",
                _importErrorTransient ? FleetOpenButtonKind.Secondary : FleetOpenButtonKind.Primary,
                true,
                "cancel"),
        ];
        if (_importErrorTransient)
        {
            buttons.Add(Button(
                "try-again",
                "Try Again",
                FleetOpenButtonKind.Primary,
                true,
                "cancel"));
        }

        FleetOpenView view = new(
            FleetOpenPage.ImportError,
            "Fleet",
            "Import Archive · Failed",
            "Import failed — destination untouched",
            "Only an explicit, successful confirmed import creates files.",
            false,
            true,
            [new FleetOpenNotice(FleetOpenTone.Danger, _importErrorTitle!, _importErrorText!)],
            [
                new FleetOpenSummaryRow("Archive", archiveName ?? "—"),
                new FleetOpenSummaryRow("Destination", destinationRow),
                new FleetOpenSummaryRow("Staging", stagingRow),
            ],
            DisabledRestore,
            [],
            null,
            buttons,
            "cancel",
            null);
        View = view;
        return view;
    }

    private static FleetOpenRestoreView BuildRestore(FleetInspection? inspection)
    {
        if (inspection is null)
        {
            return new FleetOpenRestoreView(
                false,
                string.Empty,
                "Disabled because Recent Fleets is empty.",
                "No Fleet to Restore",
                "No last Fleet yet. This choice becomes available after you open a folder or import an archive.");
        }

        string path = FleetOpenFormatting.DisplayPath(inspection.Root, HomeDirectory);
        if (!inspection.IsOpenable)
        {
            string reason = string.IsNullOrWhiteSpace(inspection.Detail)
                ? StatusLabel(inspection.Status)
                : inspection.Detail;
            return new FleetOpenRestoreView(
                false,
                inspection.Name,
                "Disabled because the last Fleet can’t be opened · " + path,
                "Restore unavailable",
                "The last Fleet can’t be opened: " + reason);
        }

        string meta = MetaFor(inspection) + " · " + path;
        return new FleetOpenRestoreView(
            true,
            inspection.Name,
            meta,
            "Restore " + inspection.Name,
            string.Empty);
    }

    private FleetOpenRecentView ToRecentView(FleetInspection inspection, FleetPreferences preferences)
    {
        string label = StatusLabel(inspection.Status);
        return new FleetOpenRecentView(
            inspection.Root,
            inspection.Name,
            FleetOpenFormatting.DisplayPath(inspection.Root, HomeDirectory),
            RecentMeta(inspection, preferences),
            label,
            inspection.Status switch
            {
                FleetInspectionStatus.Available => FleetOpenTone.Success,
                FleetInspectionStatus.Empty => FleetOpenTone.Neutral,
                FleetInspectionStatus.ReadOnly => FleetOpenTone.Warning,
                FleetInspectionStatus.Outdated or FleetInspectionStatus.NeedsUpgrade => FleetOpenTone.Warning,
                _ => FleetOpenTone.Danger,
            },
            inspection.IsOpenable,
            inspection.Status == FleetInspectionStatus.Missing,
            inspection.FolderMissing);
    }

    private string RecentMeta(FleetInspection inspection, FleetPreferences preferences)
    {
        string meta = MetaFor(inspection);
        if (preferences.LastOpenedAt is not null
            && preferences.LastOpenedAt.TryGetValue(inspection.Root, out DateTimeOffset opened))
        {
            string relative = FormatRelative(opened);
            if (inspection.Session is null)
            {
                return "Last opened " + relative;
            }

            return meta + " · Last opened " + relative;
        }

        return meta;
    }

    private string FormatRelative(DateTimeOffset opened)
    {
        TimeSpan elapsed = _utcNow() - opened;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        if (elapsed < TimeSpan.FromHours(1))
        {
            int minutes = Math.Max(1, (int)elapsed.TotalMinutes);
            string suffix = minutes == 1 ? " min ago" : " mins ago";
            return minutes.ToString(CultureInfo.InvariantCulture) + suffix;
        }

        if (elapsed < TimeSpan.FromDays(1))
        {
            int hours = (int)elapsed.TotalHours;
            return hours.ToString(CultureInfo.InvariantCulture) + " h ago";
        }

        if (elapsed < TimeSpan.FromDays(7))
        {
            int days = (int)elapsed.TotalDays;
            return days.ToString(CultureInfo.InvariantCulture) + (days == 1 ? " day ago" : " days ago");
        }

        int weeks = (int)(elapsed.TotalDays / 7);
        return weeks == 1 ? "last week" : weeks.ToString(CultureInfo.InvariantCulture) + " weeks ago";
    }

    private static string MetaFor(FleetInspection inspection)
    {
        if (inspection.Session is null)
        {
            string label = StatusLabel(inspection.Status);
            return string.IsNullOrWhiteSpace(inspection.Detail) ? label : inspection.Detail;
        }

        int count = inspection.Session.TaskCount;
        if (inspection.Status == FleetInspectionStatus.ReadOnly)
        {
            return count.ToString(CultureInfo.InvariantCulture) + " tasks · Read-only";
        }

        return count.ToString(CultureInfo.InvariantCulture) + " tasks";
    }

    private static string StatusLabel(FleetInspectionStatus status) => status switch
    {
        FleetInspectionStatus.Available => "Available",
        FleetInspectionStatus.Empty => "Empty board",
        FleetInspectionStatus.ReadOnly => "Read-only",
        FleetInspectionStatus.Missing => "Folder missing",
        FleetInspectionStatus.Corrupt => "Board unreadable",
        FleetInspectionStatus.Unreadable => "Folder unreadable",
        FleetInspectionStatus.NeedsUpgrade => "Needs upgrade",
        FleetInspectionStatus.Outdated => "Needs newer app",
        _ => "Not on this computer",
    };

    private FleetInspection InspectSafe(string root)
    {
        try
        {
            return _inspector.Inspect(root);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new FleetInspection(
                FleetInspectionStatus.Unreadable,
                root,
                NameFor(root),
                "inspection failed: " + exception.Message,
                null);
        }
    }

    private FleetOpenView ApplyFocus(FleetOpenView view, string focusKey)
    {
        View = view with
        {
            FocusKey = focusKey,
            Buttons = view.Buttons
                .Select(button => button with
                {
                    IsFocused = string.Equals(button.Key, focusKey, StringComparison.Ordinal),
                })
                .ToArray(),
        };
        return View;
    }

    private void SaveAfterOpen(string root)
    {
        List<string> recents = [root];
        foreach (string existing in _preferencesData.RecentRoots)
        {
            if (string.Equals(existing, root, StringComparison.Ordinal)
                || (_replaceRecentRoot is not null
                    && string.Equals(existing, _replaceRecentRoot, StringComparison.Ordinal)))
            {
                continue;
            }

            recents.Add(existing);
        }

        _preferencesData = Normalize(new FleetPreferences(
            root,
            recents.Take(MaxRecentRoots).ToArray(),
            Stamp(root)));
        _replaceRecentRoot = null;
        SavePreferences();
    }

    private void SaveAfterImport(string destination)
    {
        List<string> recents = [destination];
        foreach (string existing in _preferencesData.RecentRoots)
        {
            if (!string.Equals(existing, destination, StringComparison.Ordinal))
            {
                recents.Add(existing);
            }
        }

        _preferencesData = Normalize(new FleetPreferences(
            _preferencesData.LastOpenedRoot,
            recents.Take(MaxRecentRoots).ToArray(),
            Stamp(destination)));
        SavePreferences();
    }

    private void SavePreferences()
    {
        try
        {
            _preferences.Save(_preferencesData);
            _preferenceWarning = null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _preferenceWarning = "Preferences could not be saved: " + exception.Message;
        }
    }

    private static FleetPreferences Normalize(FleetPreferences preferences)
    {
        List<string> roots = [];
        foreach (string? root in preferences.RecentRoots)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string trimmed = root.Trim();
            if (trimmed.Length > 0
                && !roots.Contains(trimmed, StringComparer.Ordinal)
                && roots.Count < MaxRecentRoots)
            {
                roots.Add(trimmed);
            }
        }

        string? last = string.IsNullOrWhiteSpace(preferences.LastOpenedRoot)
            ? null
            : preferences.LastOpenedRoot.Trim();
        if (last is not null && !roots.Contains(last, StringComparer.Ordinal))
        {
            roots.Insert(0, last);
            if (roots.Count > MaxRecentRoots)
            {
                roots.RemoveAt(roots.Count - 1);
            }
        }

        return new FleetPreferences(last, roots, FilterTimestamps(preferences.LastOpenedAt, roots));
    }

    private static Dictionary<string, DateTimeOffset>? FilterTimestamps(
        IReadOnlyDictionary<string, DateTimeOffset>? source,
        List<string> roots)
    {
        if (source is null)
        {
            return null;
        }

        Dictionary<string, DateTimeOffset> timestamps = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, DateTimeOffset> entry in source)
        {
            string trimmedRoot = entry.Key.Trim();
            if (trimmedRoot.Length > 0 && roots.Contains(trimmedRoot, StringComparer.Ordinal))
            {
                timestamps[trimmedRoot] = entry.Value;
            }
        }

        return timestamps.Count == 0 ? null : timestamps;
    }

    private Dictionary<string, DateTimeOffset>? RemoveTimestamp(string root)
    {
        if (_preferencesData.LastOpenedAt is null)
        {
            return null;
        }

        Dictionary<string, DateTimeOffset> remaining = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, DateTimeOffset> entry in _preferencesData.LastOpenedAt)
        {
            if (!string.Equals(entry.Key, root, StringComparison.Ordinal))
            {
                remaining[entry.Key] = entry.Value;
            }
        }

        return remaining.Count == 0 ? null : remaining;
    }

    private Dictionary<string, DateTimeOffset>? Stamp(string root)
    {
        Dictionary<string, DateTimeOffset> timestamps = _preferencesData.LastOpenedAt is null
            ? new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal)
            : new Dictionary<string, DateTimeOffset>(_preferencesData.LastOpenedAt, StringComparer.Ordinal);
        timestamps[root] = _utcNow();
        return timestamps;
    }

    private void ResetTransientState()
    {
        PendingOpenRoot = null;
        PendingRecentRoots = null;
        _pendingBoard = null;
        _replaceRecentRoot = null;
        _inspection = null;
        _currentOpenRoot = null;
        _currentOpenName = "Folder";
        ResetImportState();
    }

    private void ResetImportState()
    {
        PendingImport = null;
        PendingPreviewArchive = null;
        _archivePath = null;
        _preview = null;
        _destination = null;
        _destinationCheck = null;
        _importResult = null;
        _importErrorTitle = null;
        _importErrorText = null;
        _importErrorTransient = false;
    }

    private static bool IsDestinationUsable(FleetDestinationCheck check) =>
        check.Status is FleetDestinationStatus.New or FleetDestinationStatus.Empty;

    private static string DestinationBadge(FleetDestinationStatus status) => status switch
    {
        FleetDestinationStatus.New => "New folder",
        FleetDestinationStatus.Empty => "Empty folder",
        FleetDestinationStatus.Blocked => "Not empty",
        _ => "Unavailable",
    };

    private static string Contents(FleetImportPreview preview) =>
        "Fleet backup schema " + preview.Schema.ToString(CultureInfo.InvariantCulture)
        + " · " + preview.EntryCount.ToString(CultureInfo.InvariantCulture)
        + " manifest entries, including " + KeyFiles(preview.Entries) + ".";

    private static string KeyFiles(IReadOnlyList<string> entries)
    {
        string[] preferred =
        [
            FleetBackupFormat.BoardSnapshotPath,
            FleetRoot.RulesName,
            FleetBackupFormat.ConfigPath,
        ];
        HashSet<string> present = new(StringComparer.Ordinal);
        foreach (string entry in entries)
        {
            string fileName = Path.GetFileName(entry.TrimEnd('/', '\\'));
            if (preferred.Contains(fileName, StringComparer.Ordinal))
            {
                _ = present.Add(fileName);
            }
        }

        string[] keys = preferred.Where(present.Contains).ToArray();
        return keys.Length switch
        {
            0 => entries.Count == 0 ? "no files" : "archive files",
            1 => keys[0],
            2 => keys[0] + " and " + keys[1],
            _ => string.Join(", ", keys[..^1]) + " and " + keys[^1],
        };
    }

    private static string DefaultDestination(string archive)
    {
        string? directory = Path.GetDirectoryName(archive);
        string stem = Path.GetFileNameWithoutExtension(archive);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = "Fleet Import";
        }

        return Path.Combine(directory!, stem);
    }

    private static string? TryNormalizeRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(root);
        }
        catch (Exception exception) when (exception is ArgumentException
            or NotSupportedException
            or PathTooLongException)
        {
            return null;
        }
    }

    private static string NameFor(string root)
    {
        string trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? root : name;
    }

    private static string HomeDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static FleetOpenRestoreView DisabledRestore =>
        new(false, string.Empty, string.Empty, "No Fleet to Restore", string.Empty);

    private static FleetOpenButtonView Button(
        string key,
        string label,
        FleetOpenButtonKind kind,
        bool enabled,
        string focusKey,
        bool isBusy = false) =>
        new(
            key,
            label,
            kind,
            enabled,
            isBusy,
            string.Equals(key, focusKey, StringComparison.Ordinal));

    private static ImportError Classify(Exception failure)
    {
        if (failure is FleetException fleet)
        {
            if (fleet.Code == "backup_locked")
            {
                return new ImportError(
                    "Another Fleet operation is using the destination",
                    "The import did not start. " + fleet.Message + " The destination was left unchanged.",
                    true);
            }

            if (fleet.Code == "backup_import_failed")
            {
                return new ImportError(
                    "Import could not finish",
                    "The import failed before commit. " + fleet.Message + " The destination was left unchanged.",
                    true);
            }

            if (fleet.Code == "target_not_empty")
            {
                return new ImportError(
                    "Destination is not empty",
                    "Destination already contains files. " + fleet.Message
                    + " The destination was left unchanged.",
                    false);
            }

            if (ValidationErrorCodes.Contains(fleet.Code))
            {
                return new ImportError(
                    "Archive failed validation",
                    "The archive could not be imported. " + fleet.Message
                    + " Choose another archive. The destination was left unchanged.",
                    false);
            }

            return new ImportError(
                "Import failed",
                "The import failed before commit. " + fleet.Message
                + " The destination was left unchanged.",
                false);
        }

        if (failure is IOException or UnauthorizedAccessException)
        {
            return new ImportError(
                "Import could not finish",
                "The import failed before commit. " + failure.Message
                + " The destination was left unchanged.",
                true);
        }

        return new ImportError(
            "Import failed",
            "The import failed before commit. " + failure.Message
            + " The destination was left unchanged.",
            false);
    }

    private static readonly HashSet<string> ValidationErrorCodes = new(StringComparer.Ordinal)
    {
        "backup_checksum_mismatch",
        "invalid_backup_manifest",
        "invalid_backup_entry",
        "unsupported_backup_schema",
        "backup_size_mismatch",
        "backup_read_failed",
        "backup_extract_failed",
        "invalid_backup_board",
        "invalid_backup_attachment",
    };

    private sealed record ImportError(string Title, string Text, bool Transient);
}
/// <summary>
/// Deterministic preview views for visual checks of import states. Each preview
/// runs the same workflow state machine against in-memory ports.
/// </summary>
public static class FleetOpenPreviewViews
{
    public const string ImportConfirm = "import-confirm";
    public const string ImportBlocked = "import-blocked";
    public const string Importing = "importing";
    public const string ImportSuccess = "import-success";
    public const string ImportError = "import-error";
    public const string WelcomeRecents = "welcome-recents";
    public const string Opening = "opening";
    public const string Verifying = "verifying";
    public const string ReadOnly = "read-only";
    public const string BoardReadFailure = "board-read-failure";

    private const string ArchiveName = "alder-backup.zip";
    private const string ArchivePath = "/Users/alex/Downloads/alder-backup.zip";
    private const string Destination = "/Users/alex/Fleets/alder";
    private const string RecentRoot = "/Users/alex/Fleets/previous";
    private const string BirchRoot = "/Users/alex/Fleets/birch";
    private const string ReadOnlyRoot = "/Users/alex/Fleets/archive";
    private const string BrokenRoot = "/Users/alex/Fleets/broken";

    public static FleetOpenView Create(string preview) => preview switch
    {
        ImportConfirm or ImportBlocked or Importing or ImportSuccess or ImportError => BuildImport(preview),
        WelcomeRecents => BuildWelcomeRecents(),
        Opening => BuildOpening(),
        Verifying => BuildVerifying(),
        ReadOnly => BuildReadOnly(),
        BoardReadFailure => BuildBoardReadFailure(),
        _ => throw new ArgumentException($"unknown preview '{preview}'.", nameof(preview)),
    };

    private static FleetOpenView BuildImport(string preview)
    {
        var workflow = new FleetOpenWorkflow(
            new PreviewPicker(),
            new PreviewPreferences(null, [RecentRoot]),
            new PreviewInspector(),
            new PreviewImport(preview == ImportBlocked));
        workflow.Start();
        workflow.ShowPreferences();
        workflow.Cancel();
        workflow.ChooseArchiveAsync().GetAwaiter().GetResult();
        FleetArchivePreviewCheck check = workflow.PerformPendingArchiveCheck()!;
        workflow.CompleteArchivePreview(check);
        workflow.ChangeDestinationAsync().GetAwaiter().GetResult();
        if (preview == Importing)
        {
            return workflow.ConfirmImport();
        }

        if (preview == ImportSuccess)
        {
            workflow.ConfirmImport();
            ImportFleetResult result = workflow.PerformPendingImport()!;
            return workflow.CompleteImport(result);
        }

        if (preview == ImportError)
        {
            workflow.ConfirmImport();
            return workflow.FailImport(new FleetException(
                "The archive checksum does not match its manifest.",
                "backup_checksum_mismatch"));
        }

        return workflow.View;
    }

    private static readonly DateTimeOffset PreviewNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private static FleetOpenView BuildWelcomeRecents()
    {
        var inspector = new PreviewInspector(new Dictionary<string, FleetInspection>
        {
            [Destination] = new(
                FleetInspectionStatus.Available,
                Destination,
                "Alder Workspace",
                null,
                PreviewSession(Destination, "Alder Workspace", 8, false)),
            [BirchRoot] = new(
                FleetInspectionStatus.Empty,
                BirchRoot,
                "Birch Fleet",
                null,
                PreviewSession(BirchRoot, "Birch Fleet", 0, false)),
            [RecentRoot] = new(
                FleetInspectionStatus.Missing,
                RecentRoot,
                "Cedar Workspace",
                "The folder is no longer at that location.",
                null,
                FolderMissing: true),
        });
        var timestamps = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal)
        {
            [Destination] = PreviewNow.AddHours(-2),
            [BirchRoot] = PreviewNow.AddDays(-2),
            [RecentRoot] = PreviewNow.AddDays(-8),
        };
        var workflow = new FleetOpenWorkflow(
            new PreviewPicker(),
            new PreviewPreferences(Destination, [Destination, BirchRoot, RecentRoot], timestamps),
            inspector,
            new PreviewImport(false),
            () => PreviewNow);
        workflow.Start();
        workflow.ShowPreferences();
        return workflow.Cancel();
    }

    private static FleetOpenView BuildOpening()
    {
        var workflow = new FleetOpenWorkflow(
            new PreviewPicker(),
            new PreviewPreferences(Destination, [Destination]),
            new PreviewInspector(),
            new PreviewImport(false),
            () => PreviewNow);
        return workflow.Start();
    }

    private static FleetOpenView BuildVerifying()
    {
        var workflow = new FleetOpenWorkflow(
            new PreviewPicker(),
            new PreviewPreferences(null, [RecentRoot]),
            new PreviewInspector(),
            new PreviewImport(false),
            () => PreviewNow);
        workflow.Start();
        workflow.ShowPreferences();
        workflow.Cancel();
        return workflow.ChooseArchiveAsync().GetAwaiter().GetResult();
    }

    private static FleetOpenView BuildReadOnly()
    {
        var inspector = new PreviewInspector(new Dictionary<string, FleetInspection>
        {
            [ReadOnlyRoot] = new(
                FleetInspectionStatus.ReadOnly,
                ReadOnlyRoot,
                "Archive Workspace",
                null,
                PreviewSession(ReadOnlyRoot, "Archive Workspace", 2, true)),
        });
        var workflow = new FleetOpenWorkflow(
            new PreviewPicker(),
            new PreviewPreferences(ReadOnlyRoot, [ReadOnlyRoot]),
            inspector,
            new PreviewImport(false),
            () => PreviewNow);
        workflow.Start();
        FleetInspection inspection = workflow.Inspect(ReadOnlyRoot);
        return workflow.CompleteOpen(inspection);
    }

    private static FleetOpenView BuildBoardReadFailure()
    {
        var inspector = new PreviewInspector(new Dictionary<string, FleetInspection>
        {
            [BrokenRoot] = new(
                FleetInspectionStatus.Corrupt,
                BrokenRoot,
                "Broken Workspace",
                "The board database could not be read.",
                null),
        });
        var workflow = new FleetOpenWorkflow(
            new PreviewPicker(),
            new PreviewPreferences(BrokenRoot, [BrokenRoot]),
            inspector,
            new PreviewImport(false),
            () => PreviewNow);
        workflow.Start();
        FleetInspection inspection = workflow.Inspect(BrokenRoot);
        return workflow.CompleteOpen(inspection);
    }

    private static FleetBoardSession PreviewSession(
        string root,
        string name,
        int taskCount,
        bool isReadOnly)
    {
        BoardReadComposition composition = BoardReadComposition.CreateNoWorkspace();
        BoardView view = composition.Client.ConfigureLaunchState(null, null, null, null);
        if (taskCount > 0)
        {
            view = view with
            {
                Columns =
                [
                    new BoardColumnView(
                        "doing",
                        "Doing",
                        taskCount,
                        "Sort",
                        "Title",
                        "Asc",
                        [],
                        []),
                ],
            };
        }

        return new FleetBoardSession(
            root,
            name,
            composition.Client,
            view,
            taskCount == 0,
            isReadOnly,
            composition.LoopPause);
    }

    private static IReadOnlyList<string> Entries =>
        ["board.sqlite3", "rules.json", "attachments/todo.png"];

    private sealed class PreviewPicker : IFleetPicker
    {
        public Task<FleetPickResult> PickFolderAsync(string? startingDirectory) =>
            Task.FromResult(FleetPickResult.Selected(Destination));

        public Task<FleetPickResult> PickArchiveAsync(string? startingDirectory) =>
            Task.FromResult(FleetPickResult.Selected(ArchivePath));
    }

    private sealed class PreviewPreferences(
        string? lastOpenedRoot,
        IReadOnlyList<string> recentRoots,
        IReadOnlyDictionary<string, DateTimeOffset>? lastOpenedAt = null)
        : IFleetPreferences
    {
        public string Location => "/Users/alex/Fleets/preferences.json";

        public FleetPreferencesLoad Load() =>
            new(new FleetPreferences(lastOpenedRoot, recentRoots, lastOpenedAt), null);

        public void Save(FleetPreferences preferences)
        {
        }
    }

    private sealed class PreviewInspector : IFleetInspector
    {
        private readonly IReadOnlyDictionary<string, FleetInspection>? _inspections;

        public PreviewInspector()
        {
        }

        public PreviewInspector(IReadOnlyDictionary<string, FleetInspection> inspections)
        {
            _inspections = inspections;
        }

        public FleetInspection Inspect(string root) => _inspections is not null
            ? _inspections[root]
            : new FleetInspection(
                FleetInspectionStatus.Missing,
                root,
                "previous",
                "The folder is no longer at that location.",
                null,
                FolderMissing: true);
    }

    private sealed class PreviewImport(bool blocked) : IFleetImport
    {
        public FleetImportPreview Preview(string archive) =>
            new(
                archive,
                ArchiveName,
                FleetBackupFormat.Schema,
                FleetBackupFormat.Format,
                false,
                [],
                Entries,
                ["attachments/todo.png"],
                Entries.Count);

        public FleetDestinationCheck CheckDestination(string destinationRoot) =>
            blocked
                ? new FleetDestinationCheck(
                    FleetDestinationStatus.Blocked,
                    "folder is not empty",
                    ["notes.txt", "draft.txt"])
                : new FleetDestinationCheck(FleetDestinationStatus.New, "New folder", []);

        public ImportFleetResult Import(string archive, string destinationRoot) =>
            new()
            {
                Archive = archive,
                Schema = FleetBackupFormat.Schema,
                Format = FleetBackupFormat.Format,
                IncludesConfig = false,
                Warnings = [],
                Entries = Entries
                    .Select(path => new BackupManifestEntry
                    {
                        Path = path,
                        ByteSize = 1,
                        Sha256 = new string('a', 64),
                    })
                    .ToArray(),
            };
    }
}
