using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace OcFleet.Core;

public sealed partial class FleetBoard : IReceiptAttachmentWritePort
{
    private static readonly TimeSpan StaleTemporaryFileAge = TimeSpan.FromHours(1);

    public FleetAttachment AddAttachment(AddAttachmentRequest request)
    {
        var taskId = AttachmentRules.ValidateSegment(request.TaskId, "task id");
        var fileName = AttachmentRules.ValidateFileName(request.FileName);
        var displayName = AttachmentRules.BuildDisplayName(fileName);
        var mediaType = AttachmentRules.NormalizeMediaType(request.MediaType);
        var content = request.Content
                      ?? throw new FleetException("attachment content is required", "invalid_attachment_content");
        AttachmentRules.ValidateSize(content.LongLength);
        if (mediaType == SvgAttachmentContent.MediaType)
        {
            SvgAttachmentContent.Validate(content);
        }

        using (FleetDbContext database = _store.Create())
        {
            _ = RequireTask(database, taskId);
        }

        var attachmentId = AttachmentRules.NewAttachmentId();
        var sha256 = AttachmentRules.ComputeSha256(content);
        var createdAt = FleetTime.Format(_clock.UtcNow);
        var storagePath = AttachmentRules.StoragePath(taskId, attachmentId);

        // Commit the record before writing bytes. Cleanup re-checks the record
        // for every candidate file, so an in-flight add can never have its file
        // deleted. A failed write is rolled back below; if even that fails the
        // record stays visible and reports an integrity error instead of losing
        // the attachment silently.
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            database.Attachments.Add(new AttachmentEntity
            {
                Id = attachmentId,
                TaskId = taskId,
                OriginalFileName = fileName,
                DisplayName = displayName,
                MediaType = mediaType,
                ByteSize = content.LongLength,
                Sha256 = sha256,
                CreatedAt = createdAt,
                StoragePath = storagePath,
            });
            database.LogEvent(_clock,
                taskId,
                "attachment_added",
                request.Actor,
                new
                {
                    attachment_id = attachmentId,
                    file_name = fileName,
                    media_type = mediaType,
                    byte_size = content.LongLength,
                    sha256,
                });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });

        try
        {
            _attachmentWriter.Write(taskId, attachmentId, content);
        }
        catch
        {
            WriteWithRetry(_clock, () =>
            {
                using FleetDbContext database = _store.Create();
                using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
                EnsureVmReceiptTable(database);
                AttachmentEntity attachment = RequireAttachment(database, taskId, attachmentId);
                database.Attachments.Remove(attachment);
                DeleteVmReceipt(database, attachmentId);
                database.LogEvent(_clock, taskId, "attachment_write_failed", request.Actor, new { attachment_id = attachmentId });
                database.SaveChanges();
                transaction.Commit();
                return true;
            });
            throw;
        }

        return GetAttachment(taskId, attachmentId);
    }

    /// <summary>
    /// Snapshots the receipt files once, preflights the task read-only, verifies the signed
    /// receipt against the pin, task, and submitted head, and stores every listed PNG attachment
    /// and receipt row atomically. Boards without the receipt table are rejected without DDL.
    /// </summary>
    public IReadOnlyList<FleetAttachment> AddReceiptAttachments(
        string taskId,
        IVmReceiptFiles files,
        string actor = "fleet")
    {
        var task = AttachmentRules.ValidateSegment(taskId, "task id");
        var snapshot = new ReceiptSnapshot(files);
        _ = snapshot.List();
        ReceiptPreflightResult preflight = _receiptPreflight.Query(task);
        if (preflight.ErrorCode is not null)
        {
            throw new FleetException(
                "the board needs the run-receipt schema upgrade before receipt ingress",
                preflight.ErrorCode);
        }

        VmReceipt verified = VerifyReceipt(snapshot, task, preflight.HeadSha ?? string.Empty);
        byte[] receiptBytes = snapshot.Read(VmReceiptContract.ReceiptFileName, VmReceiptContract.MaxDocumentBytes);
        byte[] signatureBytes = snapshot.Read(VmReceiptContract.SignatureFileName, VmReceiptContract.MaxSignatureBytes);
        byte[] selectionBytes = snapshot.Read(VmReceiptContract.SelectionFileName, VmReceiptContract.MaxDocumentBytes);
        var createdAt = FleetTime.Format(_clock.UtcNow);
        var plans = new List<ReceiptIngressPlan>(verified.Files.Count);
        foreach (var name in verified.Files.Select(file => file.Name))
        {
            byte[] content = snapshot.Read(
                $"{VmReceiptContract.FilesDirectoryName}/{name}",
                VmReceiptContract.MaxFileBytes);
            AttachmentRules.ValidateSize(content.LongLength);
            var id = AttachmentRules.NewAttachmentId();
            plans.Add(new ReceiptIngressPlan(
                new AttachmentEntity
                {
                    Id = id,
                    TaskId = task,
                    OriginalFileName = name,
                    DisplayName = AttachmentRules.BuildDisplayName(name),
                    MediaType = "image/png",
                    ByteSize = content.LongLength,
                    Sha256 = AttachmentRules.ComputeSha256(content),
                    CreatedAt = createdAt,
                    StoragePath = AttachmentRules.StoragePath(task, id),
                },
                content));
        }

        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            if (!HasVmReceiptTable(database))
            {
                throw new FleetException(
                    "the board needs the run-receipt schema upgrade before receipt ingress",
                    "vm_receipt_upgrade_required");
            }

            var currentHead = RequireTask(database, task).HeadSha ?? string.Empty;
            VmReceipt current = VerifyReceipt(snapshot, task, currentHead);
            database.Attachments.AddRange(plans.Select(plan => plan.Entity));
            foreach (AttachmentEntity attachment in plans.Select(plan => plan.Entity))
            {
                _ = database.Database.ExecuteSql(
                    $"""
                     INSERT INTO attachment_vm_receipts
                         (attachment_id, task_id, artifact_name, head_sha, receipt, signature, selection)
                     VALUES
                         ({attachment.Id}, {task}, {attachment.OriginalFileName}, {current.HeadSha}, {receiptBytes}, {signatureBytes}, {selectionBytes})
                     """);
            }

            database.LogEvent(
                _clock,
                task,
                "vm_receipt_ingested",
                actor,
                new
                {
                    run_id = current.RunId,
                    attachment_ids = plans.Select(plan => plan.Entity.Id).ToArray(),
                });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });

        var written = new List<AttachmentEntity>();
        try
        {
            foreach (ReceiptIngressPlan plan in plans)
            {
                _attachmentWriter.Write(task, plan.Entity.Id, plan.Content);
                written.Add(plan.Entity);
            }
        }
        catch
        {
            RemoveReceiptIngress(task, plans, actor);
            foreach (AttachmentEntity attachment in written)
            {
                _attachmentWriter.Remove(task, attachment.Id);
            }

            throw;
        }

        return plans.Select(plan => AttachmentMapping.ToDomain(plan.Entity)).ToArray();
    }

    private VmReceipt VerifyReceipt(IVmReceiptFiles files, string taskId, string head)
    {
        VmReceipt receipt = VmReceiptContract.Verify(files, _receiptPin.ReadPublicPem() ?? string.Empty);
        if (!string.Equals(receipt.TaskId, taskId, StringComparison.Ordinal)
            || !string.Equals(receipt.HeadSha, head, StringComparison.Ordinal))
        {
            throw new FleetException(
                "the receipt was signed for another task or head commit",
                "vm_receipt_binding");
        }

        return receipt;
    }

    private static bool HasVmReceiptTable(FleetDbContext database)
    {
        var connection = database.Database.GetDbConnection();
        using var command = connection.CreateCommand();
        command.Transaction = database.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText =
            "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'attachment_vm_receipts' LIMIT 1";
        return command.ExecuteScalar() is not null;
    }

    private void RemoveReceiptIngress(string taskId, IReadOnlyList<ReceiptIngressPlan> plans, string actor)
    {
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            string[] ids = plans.Select(plan => plan.Entity.Id).ToArray();
            var rows = database.Attachments
                .Where(attachment => ids.Contains(attachment.Id))
                .ToList();
            database.Attachments.RemoveRange(rows);
            foreach (var id in ids)
            {
                DeleteVmReceipt(database, id);
            }

            database.LogEvent(_clock, taskId, "vm_receipt_write_failed", actor, new { attachment_ids = ids });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
    }

    /// <summary>
    /// Stores the signed receipt of an image attachment, replacing any previous one. The receipt
    /// must verify against the pin and name this task, its current head commit, and these bytes.
    /// </summary>
    public void SaveVmReceipt(SaveVmReceiptRequest request)
    {
        var task = AttachmentRules.ValidateSegment(request.TaskId, "task id");
        var id = AttachmentRules.ValidateSegment(request.AttachmentId, "attachment id");
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            EnsureVmReceiptTable(database);
            var head = RequireTask(database, task).HeadSha ?? string.Empty;
            AttachmentEntity attachment = RequireAttachment(database, task, id);
            EnsureStoredPath(attachment);
            var row = new StoredVmReceipt(
                id, task, request.ArtifactName, head, request.Receipt, request.Signature, request.Selection);
            VmReceiptRows.Require(row, ReadVerifiedAttachment(_attachmentReader, attachment, task, id), _receiptPin);
            _ = database.Database.ExecuteSql(
                $"""
                 INSERT INTO attachment_vm_receipts
                     (attachment_id, task_id, artifact_name, head_sha, receipt, signature, selection)
                 VALUES
                     ({row.AttachmentId}, {row.TaskId}, {row.ArtifactName}, {row.HeadSha}, {row.Receipt}, {row.Signature}, {row.Selection})
                 ON CONFLICT(attachment_id) DO UPDATE SET
                     task_id = excluded.task_id,
                     artifact_name = excluded.artifact_name,
                     head_sha = excluded.head_sha,
                     receipt = excluded.receipt,
                     signature = excluded.signature,
                     selection = excluded.selection
                 """);
            database.LogEvent(_clock, task, "vm_receipt_saved", request.Actor, new { attachment_id = id });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
    }

    /// <summary>
    /// Boards created before run receipts do not have the receipt table, and opening them must not
    /// change the schema. Every write transaction that touches receipt rows creates the canonical
    /// table first, so attachment removal, cleanup, rollback, and save also work on those boards.
    /// </summary>
    private static void EnsureVmReceiptTable(FleetDbContext database) =>
        _ = database.Database.ExecuteSqlRaw(VmReceiptRows.CreateTableSql);

    private static void DeleteVmReceipt(FleetDbContext database, string attachmentId) =>
        _ = database.Database.ExecuteSql($"DELETE FROM attachment_vm_receipts WHERE attachment_id = {attachmentId}");

    public IReadOnlyList<FleetAttachment> ListAttachments(string taskId)
    {
        var id = AttachmentRules.ValidateSegment(taskId, "task id");
        using FleetDbContext database = _store.Create();
        _ = RequireTask(database, id);
        return database.Attachments
            .AsNoTracking()
            .Where(attachment => attachment.TaskId == id)
            .OrderBy(attachment => attachment.CreatedAt)
            .ThenBy(attachment => attachment.Id)
            .Select(attachment => new FleetAttachment
            {
                Id = attachment.Id,
                TaskId = attachment.TaskId,
                OriginalFileName = attachment.OriginalFileName,
                DisplayName = attachment.DisplayName,
                MediaType = attachment.MediaType,
                ByteSize = attachment.ByteSize,
                Sha256 = attachment.Sha256,
                CreatedAt = attachment.CreatedAt,
                StoragePath = attachment.StoragePath,
            })
            .ToArray();
    }

    public byte[] OpenAttachment(string taskId, string attachmentId)
    {
        var task = AttachmentRules.ValidateSegment(taskId, "task id");
        var id = AttachmentRules.ValidateSegment(attachmentId, "attachment id");
        using FleetDbContext database = _store.Create();
        _ = RequireTask(database, task);
        AttachmentEntity attachment = RequireAttachment(database, task, id);
        EnsureStoredPath(attachment);
        return ReadVerifiedAttachment(_attachmentReader, attachment, task, id);
    }

    public IReadOnlyList<BackupArchiveEntry> ReadAllAttachmentEntries()
    {
        using FleetDbContext database = _store.Create();
        return ReadAllAttachmentEntries(database, _attachmentReader);
    }

    internal static IReadOnlyList<BackupArchiveEntry> ReadAllAttachmentEntries(
        FleetDbContext database,
        IAttachmentFileReader reader)
    {
        var records = database.Attachments
            .AsNoTracking()
            .OrderBy(attachment => attachment.TaskId)
            .ThenBy(attachment => attachment.Id)
            .ToList();
        var entries = new List<BackupArchiveEntry>(records.Count);
        foreach (AttachmentEntity? attachment in records)
        {
            var task = AttachmentRules.ValidateSegment(attachment.TaskId, "task id");
            var id = AttachmentRules.ValidateSegment(attachment.Id, "attachment id");
            EnsureStoredPath(attachment);
            var content = ReadVerifiedAttachment(reader, attachment, task, id);
            entries.Add(new BackupArchiveEntry(
                BackupPaths.AttachmentEntryPath(task, id),
                content));
        }

        return entries;
    }

    public void RemoveAttachment(string taskId, string attachmentId, string actor = "fleet")
    {
        var task = AttachmentRules.ValidateSegment(taskId, "task id");
        var id = AttachmentRules.ValidateSegment(attachmentId, "attachment id");
        bool storedPathIsExpected;
        using (FleetDbContext database = _store.Create())
        {
            _ = RequireTask(database, task);
            AttachmentEntity attachment = RequireAttachment(database, task, id);
            storedPathIsExpected = string.Equals(
                attachment.StoragePath,
                AttachmentRules.StoragePath(task, id),
                StringComparison.Ordinal);
        }

        // Delete the record first. A failed bytes delete then leaves only an
        // orphan file that CleanupAttachments collects, never a record whose
        // bytes are gone and whose later removal is rejected.
        WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            EnsureVmReceiptTable(database);
            AttachmentEntity attachment = RequireAttachment(database, task, id);
            database.Attachments.Remove(attachment);
            DeleteVmReceipt(database, id);
            database.LogEvent(_clock, task, "attachment_removed", actor, new { attachment_id = id });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });

        if (!storedPathIsExpected)
        {
            // A tampered storage path is not trusted. The record is gone and
            // any bytes left at the expected path are collected by cleanup.
            return;
        }

        try
        {
            _attachmentWriter.Remove(task, id);
        }
        catch (FleetException exception) when (exception.Code == "attachment_integrity")
        {
            // The record is gone and the bytes were already absent, so the
            // requested end state is reached. Any remaining empty directory is
            // pruned by CleanupAttachments.
        }
    }

    public AttachmentCleanupResult CleanupAttachments()
    {
        List<AttachmentKey> records;
        HashSet<string> taskIds;
        using (FleetDbContext database = _store.Create())
        {
            taskIds = database.Tasks
                .AsNoTracking()
                .Select(task => task.Id)
                .ToHashSet(StringComparer.Ordinal);
            records = database.Attachments
                .AsNoTracking()
                .Select(attachment => new AttachmentKey(attachment.TaskId, attachment.Id))
                .ToList();
        }

        AttachmentKey[] active = records.Where(record => taskIds.Contains(record.TaskId)).ToArray();
        AttachmentKey[] orphanRecords = records.Where(record => !taskIds.Contains(record.TaskId)).ToArray();
        var activeKeys = active
            .Select(static record => (record.TaskId, record.AttachmentId))
            .ToHashSet();
        var removedRecords = WriteWithRetry(_clock, () =>
        {
            using FleetDbContext database = _store.Create();
            using IDbContextTransaction transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            EnsureVmReceiptTable(database);
            var ids = orphanRecords.Select(static record => record.AttachmentId).ToArray();
            var rows = database.Attachments
                .Where(attachment => ids.Contains(attachment.Id))
                .ToList();
            database.Attachments.RemoveRange(rows);
            database.SaveChanges();
            // Covers the rows removed above and any left behind without an attachment.
            _ = database.Database.ExecuteSql(
                $"DELETE FROM attachment_vm_receipts WHERE attachment_id NOT IN (SELECT id FROM attachments)");
            transaction.Commit();
            return rows.Count;
        });

        var removedFiles = 0;
        foreach (AttachmentFileEntry file in _attachmentWriter.ListFiles())
        {
            if (activeKeys.Contains((file.TaskId, file.AttachmentId))
                || HasAttachmentRecord(file.TaskId, file.AttachmentId))
            {
                continue;
            }

            try
            {
                _attachmentWriter.Remove(file.TaskId, file.AttachmentId);
                removedFiles++;
            }
            catch (FleetException exception) when (exception.Code == "attachment_integrity")
            {
                // The file vanished between listing and removal; there is
                // nothing left to collect.
            }
        }

        var removedTemporaryFiles = _attachmentWriter.RemoveStaleTemporaryFiles(
            _clock.UtcNow - StaleTemporaryFileAge);

        var missingFiles = new List<string>();
        foreach (AttachmentKey? record in active)
        {
            bool exists;
            try
            {
                exists = _attachmentReader.Exists(record.TaskId, record.AttachmentId);
            }
            catch (FleetException exception)
                when (exception.Code is "attachment_integrity" or "invalid_attachment_path")
            {
                // An unsafe path is not a valid stored attachment; report it as
                // missing instead of aborting the whole cleanup run.
                exists = false;
            }

            if (!exists)
            {
                missingFiles.Add(record.AttachmentId);
            }
        }

        var removedDirectories = _attachmentWriter
            .ListTaskDirectories()
            .Count(_attachmentWriter.PruneEmptyTaskDirectory);

        return new AttachmentCleanupResult
        {
            RemovedFiles = removedFiles,
            RemovedRecords = removedRecords,
            RemovedDirectories = removedDirectories,
            RemovedTemporaryFiles = removedTemporaryFiles,
            MissingFiles = missingFiles.ToArray(),
        };
    }

    public FleetAttachment GetAttachment(string taskId, string attachmentId)
    {
        var task = AttachmentRules.ValidateSegment(taskId, "task id");
        var id = AttachmentRules.ValidateSegment(attachmentId, "attachment id");
        using FleetDbContext database = _store.Create();
        _ = RequireTask(database, task);
        return AttachmentMapping.ToDomain(RequireAttachment(database, task, id));
    }

    private bool HasAttachmentRecord(string taskId, string attachmentId)
    {
        using FleetDbContext database = _store.Create();
        return database.Attachments.AsNoTracking().Any(
            attachment => attachment.Id == attachmentId && attachment.TaskId == taskId);
    }

    private static AttachmentEntity RequireAttachment(
        FleetDbContext database,
        string taskId,
        string attachmentId) =>
        database.Attachments.SingleOrDefault(
            attachment => attachment.Id == attachmentId && attachment.TaskId == taskId)
        ?? throw new FleetException($"unknown attachment {attachmentId}", "unknown_attachment");

    private static byte[] ReadVerifiedAttachment(
        IAttachmentFileReader reader,
        AttachmentEntity attachment,
        string taskId,
        string attachmentId)
    {
        var content = reader.Read(taskId, attachmentId);
        if (content.LongLength != attachment.ByteSize
            || !string.Equals(AttachmentRules.ComputeSha256(content), attachment.Sha256, StringComparison.Ordinal))
        {
            throw new FleetException(
                $"attachment {attachmentId} failed integrity verification",
                "attachment_integrity");
        }

        return content;
    }

    private static void EnsureStoredPath(AttachmentEntity attachment)
    {
        var expected = AttachmentRules.StoragePath(attachment.TaskId, attachment.Id);
        if (!string.Equals(attachment.StoragePath, expected, StringComparison.Ordinal))
        {
            throw new FleetException(
                $"attachment {attachment.Id} has an unexpected storage path",
                "attachment_integrity");
        }
    }

    private sealed record AttachmentKey(string TaskId, string AttachmentId);

    private sealed record ReceiptIngressPlan(AttachmentEntity Entity, byte[] Content);

    private sealed class ReceiptSnapshot(IVmReceiptFiles source) : IVmReceiptFiles
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        private IReadOnlyList<VmReceiptEntry>? _entries;

        public IReadOnlyList<VmReceiptEntry> List() => _entries ??= source.List();

        public byte[] Read(string path, int maxBytes)
        {
            if (_files.TryGetValue(path, out byte[]? cached))
            {
                return cached;
            }

            byte[] content = source.Read(path, maxBytes);
            _files[path] = content;
            return content;
        }
    }
}

internal static class AttachmentMapping
{
    public static FleetAttachment ToDomain(AttachmentEntity entity) => new()
    {
        Id = entity.Id,
        TaskId = entity.TaskId,
        OriginalFileName = entity.OriginalFileName,
        DisplayName = entity.DisplayName,
        MediaType = entity.MediaType,
        ByteSize = entity.ByteSize,
        Sha256 = entity.Sha256,
        CreatedAt = entity.CreatedAt,
        StoragePath = entity.StoragePath,
    };
}
