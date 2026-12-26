using System.Security.Cryptography;
using System.Text;
using OcFleet.Core.Logging;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("OcFleet.Tests")]

namespace OcFleet.Diagnostics.LogStorage;

/// <summary>
/// Installation-keyed HMAC-SHA256 reference hasher. The salt lives in an
/// owner-only file under the log store root and is created only by a caller
/// that already holds the single-writer store lease. The 256-bit MAC is
/// truncated to 128 bits and rendered as 32 lowercase hex characters, matching
/// the pseudonym shape accepted by <see cref="OperationContext"/>.
/// </summary>
public sealed class LogRefHasher : ILogRefHasher
{
    public const int SaltLength = 32;

    public const int DigestLength = 16;

    public const string SaltFileName = "refs.salt";

    private readonly byte[]? salt;

    private LogRefHasher(byte[]? salt)
    {
        this.salt = salt;
    }

    /// <summary>Resolves the salt path under the supplied store layout.</summary>
    public static string SaltPath(ILogStoreLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return Path.Combine(layout.Root, SaltFileName);
    }

    /// <summary>
    /// Opens the hasher for the writer that owns the store lock: reuses the
    /// existing salt or creates a new 32-byte owner-only salt file.
    /// </summary>
    public static LogRefHasher OpenWriter(ILogStoreLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var path = SaltPath(layout);
        var windows = layout is LogStoreLayout concrete && concrete.Windows;
        if (TryReadSalt(path, out var existing))
        {
            LogStoreLayout.SetOwnerOnly(path, windows, directory: false);
            return new LogRefHasher(existing);
        }

        Directory.CreateDirectory(layout.Root);
        LogStoreLayout.SetOwnerOnly(layout.Root, windows, directory: true);
        var created = RandomNumberGenerator.GetBytes(SaltLength);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            BufferSize = 0,
            Options = FileOptions.WriteThrough,
        };
        if (!windows && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(path, options))
        {
            stream.Write(created);
            stream.Flush(flushToDisk: true);
        }

        LogStoreLayout.SetOwnerOnly(path, windows, directory: false);
        return new LogRefHasher(created);
    }

    /// <summary>
    /// Reads an existing salt without creating storage. A missing salt yields
    /// a hasher that returns <see langword="null"/> for every identifier.
    /// </summary>
    public static LogRefHasher OpenExisting(ILogStoreLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return TryReadSalt(SaltPath(layout), out var existing)
            ? new LogRefHasher(existing)
            : new LogRefHasher(null);
    }

    public string? Hash(LogRefKind kind, string? identifier)
    {
        if (salt is null || string.IsNullOrWhiteSpace(identifier))
        {
            return null;
        }

        ReadOnlySpan<byte> prefix = KindPrefix(kind);
        var identifierBytes = Encoding.UTF8.GetBytes(identifier);
        var input = new byte[prefix.Length + identifierBytes.Length];
        prefix.CopyTo(input);
        identifierBytes.CopyTo(input.AsSpan(prefix.Length));
        var digest = HMACSHA256.HashData(salt, input);
        return FormatDigest(digest.AsSpan(0, DigestLength));
    }

    internal static string? FormatDigest(ReadOnlySpan<byte> digest)
    {
        var nonzero = false;
        foreach (var value in digest)
        {
            nonzero |= value != 0;
        }

        return nonzero ? Convert.ToHexString(digest).ToLowerInvariant() : null;
    }

    private static ReadOnlySpan<byte> KindPrefix(LogRefKind kind) => kind switch
    {
        LogRefKind.Workspace => "workspace\0"u8,
        LogRefKind.Task => "task\0"u8,
        LogRefKind.Session => "session\0"u8,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static bool TryReadSalt(string path, out byte[]? salt)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length != SaltLength)
            {
                throw new InvalidDataException(
                    $"log reference salt must be {SaltLength} bytes");
            }

            salt = bytes;
            return true;
        }
        catch (FileNotFoundException)
        {
            salt = null;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            salt = null;
            return false;
        }
    }
}
