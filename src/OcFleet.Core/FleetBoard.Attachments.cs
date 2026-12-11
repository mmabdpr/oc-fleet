using System.Data;
using Microsoft.EntityFrameworkCore;

namespace OcFleet.Core;

public sealed partial class FleetBoard
{
    public FleetAttachment AddAttachment(AddAttachmentRequest request)
    {
        var taskId = AttachmentRules.ValidateSegment(request.TaskId, "task id");
        var fileName = AttachmentRules.ValidateFileName(request.FileName);
        var displayName = AttachmentRules.BuildDisplayName(fileName);
        var mediaType = AttachmentRules.NormalizeMediaType(request.MediaType);
        var content = request.Content
                      ?? throw new FleetException("attachment content is required", "invalid_attachment_content");
        AttachmentRules.ValidateSize(content.LongLength);
        using (var database = Contexts.Create())
        {
            _ = RequireTask(database, taskId);
        }

        var attachmentId = AttachmentRules.NewAttachmentId();
        var sha256 = AttachmentRules.ComputeSha256(content);
        var createdAt = FleetTime.UtcNow();
        var storagePath = AttachmentRules.StoragePath(taskId, attachmentId);
        _attachmentWriter.Write(taskId, attachmentId, content);
        WriteWithRetry(() =>
        {
            using var database = Contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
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
            database.LogEvent(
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

        return GetAttachment(taskId, attachmentId);
    }

    public IReadOnlyList<FleetAttachment> ListAttachments(string taskId)
    {
        var id = AttachmentRules.ValidateSegment(taskId, "task id");
        using var database = Contexts.Create();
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
        using var database = Contexts.Create();
        _ = RequireTask(database, task);
        var attachment = RequireAttachment(database, task, id);
        EnsureStoredPath(attachment);
        var content = _attachmentReader.Read(task, id);
        if (content.LongLength != attachment.ByteSize
            || !string.Equals(AttachmentRules.ComputeSha256(content), attachment.Sha256, StringComparison.Ordinal))
        {
            throw new FleetException(
                $"attachment {id} failed integrity verification",
                "attachment_integrity");
        }

        return content;
    }

    public void RemoveAttachment(string taskId, string attachmentId, string actor = "fleet")
    {
        var task = AttachmentRules.ValidateSegment(taskId, "task id");
        var id = AttachmentRules.ValidateSegment(attachmentId, "attachment id");
        using (var database = Contexts.Create())
        {
            _ = RequireTask(database, task);
            EnsureStoredPath(RequireAttachment(database, task, id));
        }

        _attachmentWriter.Remove(task, id);
        WriteWithRetry(() =>
        {
            using var database = Contexts.Create();
            using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
            var attachment = RequireAttachment(database, task, id);
            database.Attachments.Remove(attachment);
            database.LogEvent(task, "attachment_removed", actor, new { attachment_id = id });
            database.SaveChanges();
            transaction.Commit();
            return true;
        });
    }

    public AttachmentCleanupResult CleanupAttachments()
    {
        List<AttachmentKey> records;
        HashSet<string> taskIds;
        using (var database = Contexts.Create())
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

        var active = records.Where(record => taskIds.Contains(record.TaskId)).ToArray();
        var orphanRecords = records.Where(record => !taskIds.Contains(record.TaskId)).ToArray();
        var activeKeys = active
            .Select(static record => (record.TaskId, record.AttachmentId))
            .ToHashSet();
        var removedRecords = orphanRecords.Length == 0
            ? 0
            : WriteWithRetry(() =>
            {
                using var database = Contexts.Create();
                using var transaction = database.Database.BeginTransaction(IsolationLevel.Serializable);
                var ids = orphanRecords.Select(static record => record.AttachmentId).ToArray();
                var rows = database.Attachments
                    .Where(attachment => ids.Contains(attachment.Id))
                    .ToList();
                database.Attachments.RemoveRange(rows);
                database.SaveChanges();
                transaction.Commit();
                return rows.Count;
            });

        var removedFiles = 0;
        foreach (var file in _attachmentWriter.ListFiles())
        {
            if (activeKeys.Contains((file.TaskId, file.AttachmentId)))
            {
                continue;
            }

            _attachmentWriter.Remove(file.TaskId, file.AttachmentId);
            removedFiles++;
        }

        var missingFiles = active
            .Where(record => !_attachmentReader.Exists(record.TaskId, record.AttachmentId))
            .Select(static record => record.AttachmentId)
            .ToArray();
        var removedDirectories = _attachmentWriter
            .ListTaskDirectories()
            .Count(_attachmentWriter.PruneEmptyTaskDirectory);

        return new AttachmentCleanupResult
        {
            RemovedFiles = removedFiles,
            RemovedRecords = removedRecords,
            RemovedDirectories = removedDirectories,
            MissingFiles = missingFiles,
        };
    }

    private FleetAttachment GetAttachment(string taskId, string attachmentId)
    {
        using var database = Contexts.Create();
        return AttachmentMapping.ToDomain(RequireAttachment(database, taskId, attachmentId));
    }

    private static AttachmentEntity RequireAttachment(
        FleetDbContext database,
        string taskId,
        string attachmentId) =>
        database.Attachments.SingleOrDefault(
            attachment => attachment.Id == attachmentId && attachment.TaskId == taskId)
        ?? throw new FleetException($"unknown attachment {attachmentId}", "unknown_attachment");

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
