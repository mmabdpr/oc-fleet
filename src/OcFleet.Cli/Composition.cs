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
            Environment.CurrentDirectory);
        var boards = new SqliteBoardSource(
            git,
            processes,
            delivery,
            fileSystem,
            clock,
            receiptPin: receiptIngress);
        var backupReader = new ZipBackupArchiveReader(fileSystem);
        var backupValidator = new BackupArchiveValidator();
        var backupStagedBoards = new SqliteBackupStagedBoardValidator(fileSystem, receiptIngress);
        var backupLocks = new FileBackupLock(fileSystem);
        var backupJournal = new FileBackupRestoreJournalStore(fileSystem);
        var boardConnectionPool = new SqliteBoardConnectionPool();
        var backupReplaceTarget = new SqliteBoardReplaceTarget(
            fileSystem,
            backupJournal,
            backupStagedBoards,
            boardConnectionPool,
            new SqliteBackupStagedBoardMigrator());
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
            new FleetBackupCommandAdapter(
                new ImportFleetHandler(
                    backupReader,
                    backupValidator,
                    backupStagedBoards,
                    new SqliteBoardImportTarget(fileSystem, backupReplaceTarget),
                    backupLocks),
                new RestoreFleetHandler(
                    backupReader,
                    backupValidator,
                    backupStagedBoards,
                    backupReplaceTarget,
                    backupLocks)));
    }
}
