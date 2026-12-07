using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using ManagedCode.Storage.Core.Primitives;

namespace ManagedCode.Storage.Server.Models;

/// <summary>Describes the exact content permitted by a server-authorized upload.</summary>
/// <remarks>The application supplies admission and owns its durable receipt and retry policy.</remarks>
public sealed class StorageUploadSession
{
    private const int Sha256HexLength = 64;
    internal const string InvalidLength = "The upload does not match the admitted content length.";
    private const string InvalidDigest = "The upload does not match the admitted SHA-256 digest.";

    public StorageUploadSession(long contentLength, string? expectedSha256 = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(contentLength);
        if (expectedSha256 is not null &&
            (expectedSha256.Length != Sha256HexLength || !expectedSha256.All(char.IsAsciiHexDigit)))
        {
            throw new ArgumentException("A SHA-256 digest must contain 64 hexadecimal characters.", nameof(expectedSha256));
        }

        ContentLength = contentLength;
        ExpectedSha256 = expectedSha256?.ToLowerInvariant();
    }

    public long ContentLength { get; }

    public string? ExpectedSha256 { get; }

    /// <summary>Verifies the incoming bytes before invoking the application's commit or normalization.</summary>
    /// <remarks>The source belongs to the caller. The verified content remains open only during the callback.</remarks>
    public async Task<Result<TReceipt>> ReceiveAsync<TReceipt>(
        Stream source,
        Func<StorageUploadContent, CancellationToken, Task<Result<TReceipt>>> commit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(commit);

        (Stream Content, string Sha256) captured;
        try
        {
            captured = await VerifiedContentSnapshot.CaptureExactOrThrowAsync(source, ContentLength, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (StorageUploadLengthException error)
        {
            return Result<TReceipt>.Fail(error.TooLarge ? HttpStatusCode.RequestEntityTooLarge : HttpStatusCode.Conflict, InvalidLength);
        }

        await using var verified = captured.Content;
        return await CommitAsync(verified, captured.Sha256, commit, cancellationToken).ConfigureAwait(false);
    }

    internal Task<Result<TReceipt>> CommitAsync<TReceipt>(
        Stream content, string sha256,
        Func<StorageUploadContent, CancellationToken, Task<Result<TReceipt>>> commit,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExpectedSha256 is not null && !string.Equals(ExpectedSha256, sha256, StringComparison.Ordinal)
            ? Task.FromResult(Result<TReceipt>.Fail(HttpStatusCode.Conflict, InvalidDigest))
            : commit(new StorageUploadContent(content, ContentLength, sha256), cancellationToken);
    }
}
