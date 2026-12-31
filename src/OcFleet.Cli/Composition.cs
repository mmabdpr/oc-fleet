using OcFleet.Core;

namespace OcFleet.Cli;

internal static class Composition
{
    /// <summary>
    /// Composition root. Wires the real adapters around the process
    /// boundaries; contains no command logic.
    /// </summary>
    internal static CliHost CreateHost()
    {
        var console = new SystemConsole();
        var environment = new SystemEnvironment();
        var git = new SystemGitProbe();
        var fileSystem = new SystemFleetFileSystem();
        var processes = new SystemProcessRunner();
        var delivery = new SystemDeliveryProcess(processes, git);
        var roots = new FleetRootLocator(git, fileSystem);
        var clock = new SystemClock();
        var receiptIngress = VmReceiptIngressSource.FromEnvironment(
            Environment.GetEnvironmentVariable,
            ReceiptCheckout(git, Environment.CurrentDirectory));
        var boards = new SqliteBoardSource(
            git,
            processes,
            delivery,
            fileSystem,
            clock,
            receiptPin: receiptIngress);
        var backupReader = new ZipBackupArchiveReader(fileSystem);
        var backupValidator = new BackupArchiveValidator();
        var backupLocks = new FileBackupLock(fileSystem);
        var backupJournal = new FileBackupRestoreJournalStore(fileSystem);
        var boardConnectionPool = new SqliteBoardConnectionPool();
        var backupCommands = new RootScopedBackupCommandAdapter(
            root => CreateBackupCommands(
                root,
                fileSystem,
                receiptIngress,
                backupReader,
                backupValidator,
                backupLocks,
                backupJournal,
                boardConnectionPool));
        return new CliHost(
            console,
            environment,
            roots,
            new FleetBoardSource(roots, boards, git, processes, fileSystem, receiptIngress),
            new FleetInitializerAdapter(git, fileSystem, clock),
            new FleetQuotaProbe(processes, clock, fileSystem),
            new SystemDoctorProbe(git, fileSystem, clock, new FileShellPermissionSource(fileSystem)),
            new FleetBackupQueryAdapter(
                new ExportFleetHandler(
                    new FleetBackupSource(),
                    new SqliteBoardSnapshotPort(),
                    new SqliteBackupAttachmentReader()),
                new VerifyFleetHandler(backupReader, backupValidator),
                new ZipBackupArchive(),
                backupLocks,
                backupJournal),
            backupCommands);
    }

    /// <summary>
    /// Returns the current directory when it is a git checkout to exclude from
    /// receipt roots and pins, or null when it is not a checkout.
    /// </summary>
    internal static string? ReceiptCheckout(IGitProbe git, string currentDirectory) =>
        git.IsInsideWorkTree(currentDirectory) ? currentDirectory : null;

    /// <summary>Builds the import/replace command adapter whose staged-board pin is scoped to the target root.</summary>
    internal static IBackupCommandPort CreateBackupCommands(
        string root,
        IFleetFileSystem fileSystem,
        IVmReceiptIngressSource receiptIngress,
        IBackupArchiveReader backupReader,
        BackupArchiveValidator backupValidator,
        IBackupLock backupLocks,
        IBackupRestoreJournalStore backupJournal,
        SqliteBoardConnectionPool boardConnectionPool)
    {
        var stagedBoards = new SqliteBackupStagedBoardValidator(
            fileSystem,
            receiptIngress.PinFor(root));
        var replaceTarget = new SqliteBoardReplaceTarget(
            fileSystem,
            backupJournal,
            stagedBoards,
            boardConnectionPool,
            new SqliteBackupStagedBoardMigrator());
        return new FleetBackupCommandAdapter(
            new ImportFleetHandler(
                backupReader,
                backupValidator,
                stagedBoards,
                new SqliteBoardImportTarget(fileSystem, replaceTarget),
                backupLocks),
            new RestoreFleetHandler(
                backupReader,
                backupValidator,
                stagedBoards,
                replaceTarget,
                backupLocks));
    }
}
