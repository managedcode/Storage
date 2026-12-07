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

/// <summary>Creates bounded exact-length snapshots and computes or verifies their SHA-256.</summary>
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
        var captured = await CaptureExactAsync(source, expectedLength, cancellationToken).ConfigureAwait(false);
        if (captured is not { } snapshot)
        {
            return null;
        }

        if (string.Equals(snapshot.Sha256, expectedSha256, StringComparison.Ordinal))
        {
            return snapshot.Content;
        }

        await snapshot.Content.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>Captures exactly the expected byte length and computes the SHA-256 in one pass.</summary>
    /// <remarks>The caller owns source and must dispose the returned content on success.</remarks>
    public static async Task<(Stream Content, string Sha256)?> CaptureExactAsync(
        Stream source, long expectedLength, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (expectedLength < 0)
        {
            return null;
        }

        try
        {
            return await CaptureExactOrThrowAsync(source, expectedLength, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageUploadLengthException)
        {
            return null;
        }
    }

    /// <summary>Captures exactly the expected bytes and computes their SHA-256 in one pass.</summary>
    /// <remarks>The caller owns the source and must dispose the successful snapshot.</remarks>
    /// <exception cref="StorageUploadLengthException">The source is shorter or longer than expected.</exception>
    public static async Task<(Stream Content, string Sha256)> CaptureExactOrThrowAsync(
        Stream source, long expectedLength, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedLength);
        Stream snapshot = OperatingSystem.IsBrowser() ? new MemoryStream() : CreateFileSnapshot();
        try
        {
            var sha256 = await CopyExactAsync(source, snapshot, expectedLength, cancellationToken).ConfigureAwait(false);
            snapshot.Position = 0;
            return (snapshot, sha256);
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

    private static async Task<string> CopyExactAsync(Stream source, Stream snapshot, long expectedLength,
        CancellationToken cancellationToken)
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
                if (length != expectedLength)
                    throw new StorageUploadLengthException(tooLarge: false);
                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            if (read > remaining)
            {
                throw new StorageUploadLengthException(tooLarge: true);
            }

            length += read;
            hash.AppendData(memory.Span[..read]);
            await snapshot.WriteAsync(memory[..read], cancellationToken).ConfigureAwait(false);
        }
    }
}
