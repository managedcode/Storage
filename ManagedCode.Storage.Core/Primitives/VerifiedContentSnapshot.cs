using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;

namespace ManagedCode.Storage.Core.Primitives;

/// <summary>Creates a bounded local snapshot only when length and SHA-256 match.</summary>
public static class VerifiedContentSnapshot
{
    private const int Sha256HexLength = 64;

    internal static async Task<Result<Stream>> ReadFromStorageAsync(
        IStorage storage, string fileName, long expectedLength, string expectedSha256, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fileName) || expectedLength < 0 ||
            expectedSha256 is not { Length: Sha256HexLength } ||
            !expectedSha256.All(char.IsAsciiHexDigit))
        {
            return Result<Stream>.FailBadRequest("A file name, nonnegative length and SHA-256 digest are required.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var opened = await storage.GetStreamAsync(fileName, cancellationToken).ConfigureAwait(false);
            if (opened.IsFailed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return opened;
            }

            await using var source = opened.Value;
            cancellationToken.ThrowIfCancellationRequested();
            var verified = await CreateAsync(source, expectedLength, expectedSha256.ToLowerInvariant(), cancellationToken).ConfigureAwait(false);
            return verified is null
                ? Result<Stream>.Fail("Stored revision changed", "The current bytes differ from the requested content revision.", HttpStatusCode.Conflict)
                : Result<Stream>.Succeed(verified);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Result<Stream>.Fail(error);
        }
    }

    /// <remarks>The caller owns source; the caller must dispose a successful snapshot.</remarks>
    public static async Task<Stream?> CreateAsync(
        Stream source, long expectedLength, string expectedSha256, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(expectedSha256);
        if (expectedLength < 0)
        {
            return null;
        }

        Stream snapshot = OperatingSystem.IsBrowser() ? new MemoryStream() : CreateFileSnapshot();
        try
        {
            if (!await CopyExactAsync(source, snapshot, expectedLength, expectedSha256, cancellationToken).ConfigureAwait(false))
            {
                await snapshot.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            snapshot.Position = 0;
            return snapshot;
        }
        catch
        {
            await snapshot.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static FileStream CreateFileSnapshot()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), options);
    }

    private static async Task<bool> CopyExactAsync(Stream source, Stream snapshot, long expectedLength,
        string expectedSha256, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var buffer = MemoryPool<byte>.Shared.Rent();
        var memory = buffer.Memory;
        long length = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = expectedLength - length;
            var requested = remaining >= memory.Length ? memory : memory[..((int)remaining + 1)];
            var read = await source.ReadAsync(requested, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return length == expectedLength &&
                    string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), expectedSha256, StringComparison.Ordinal);
            }
            if (read > remaining)
            {
                return false;
            }

            length += read;
            hash.AppendData(memory.Span[..read]);
            await snapshot.WriteAsync(memory[..read], cancellationToken).ConfigureAwait(false);
        }
    }
}
