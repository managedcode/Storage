using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using ManagedCode.Storage.Core;
using ManagedCode.Storage.Core.Models;
using ManagedCode.Storage.Server.Models;

namespace ManagedCode.Storage.Server.ChunkUpload;

/// <summary>
/// Coordinates multi-part uploads by persisting temporary chunks and merging them on completion.
/// </summary>
public sealed class ChunkUploadService
{
    private readonly ChunkUploadOptions _options;
    private readonly ConcurrentDictionary<string, ChunkUploadSession> _sessions = new();
    private readonly object _admission = new();

    /// <summary>
    /// Initialises the service with the specified options.
    /// </summary>
    /// <param name="options">Chunk upload options.</param>
    public ChunkUploadService(ChunkUploadOptions options)
    {
        _options = options;
        Directory.CreateDirectory(_options.TempPath);
    }

    /// <summary>
    /// Appends a chunk to an upload session, creating the session if necessary.
    /// </summary>
    /// <param name="payload">Incoming file payload.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A result that indicates whether the chunk was accepted.</returns>
    public async Task<Result> AppendChunkAsync(FileUploadPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(payload.File);
        ArgumentNullException.ThrowIfNull(payload.Payload);
        cancellationToken.ThrowIfCancellationRequested();

        var descriptor = payload.Payload;
        var uploadId = ValidateUploadId(ChunkUploadDescriptor.ResolveUploadId(descriptor));
        var chunkLength = payload.File.Length;
        if (descriptor.ChunkIndex <= 0 || descriptor.TotalChunks < 0 ||
            (descriptor.TotalChunks > 0 && descriptor.ChunkIndex > descriptor.TotalChunks) ||
            descriptor.ChunkSize <= 0 || descriptor.FileSize < 0 || chunkLength < 0 || chunkLength > descriptor.ChunkSize)
            return Result.Fail(HttpStatusCode.BadRequest, "Invalid chunk index or declared size");
        if (chunkLength > ChunkUploadSession.ResolveExpectedLength(descriptor.TotalChunks, descriptor.FileSize))
            return Result.Fail(HttpStatusCode.BadRequest, "Upload exceeds its declared length");

        RemoveExpiredSessions();
        var session = AdmitSession(uploadId, descriptor);
        if (session is null)
            return Result.Fail("Maximum number of parallel chunk uploads exceeded");

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session.Closed)
                return Result.Fail("Upload session is closed");
            if (TryExpireSession(session, DateTimeOffset.UtcNow))
                return Result.Fail("Upload session has expired");
            if (session.TotalChunks != descriptor.TotalChunks || session.FileSize != descriptor.FileSize)
                return Result.Fail(HttpStatusCode.BadRequest, "Chunk does not match the upload session");
            if (!session.CanAcceptChunk(descriptor.ChunkIndex, chunkLength))
                return Result.Fail(HttpStatusCode.BadRequest, "Upload exceeds its declared length");

            await ChunkUploadFiles.StageChunkAsync(session, payload, chunkLength, cancellationToken).ConfigureAwait(false);
            return Result.Succeed();
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private ChunkUploadSession? AdmitSession(string uploadId, FilePayload descriptor)
    {
        lock (_admission)
        {
            if (_sessions.TryGetValue(uploadId, out var existing))
                return existing;
            if (_options.MaxActiveSessions > 0 && _sessions.Count >= _options.MaxActiveSessions)
                return null;

            var directory = Path.Combine(_options.TempPath, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var session = new ChunkUploadSession(uploadId, descriptor.FileName ?? descriptor.UploadId,
                descriptor.ContentType, descriptor.TotalChunks, descriptor.ChunkSize, descriptor.FileSize, directory);
            _sessions[uploadId] = session;
            return session;
        }
    }

    /// <summary>
    /// Merges all chunks for a given upload and optionally commits the result to storage.
    /// </summary>
    /// <param name="request">Completion request.</param>
    /// <param name="storage">Storage abstraction used for committing the merged file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The computed checksum and optional metadata when the file is committed.</returns>
    public Task<Result<ChunkUploadCompleteResponse>> CompleteAsync(ChunkUploadCompleteRequest request, IStorage storage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(storage);

        return CompleteAsync(request.UploadId, request.KeepMergedFile, null, async (session, path, integrity, token) =>
        {
            BlobMetadata? metadata = null;
            if (request.CommitToStorage)
            {
                var options = new UploadOptions(request.FileName ?? session.FileName, request.Directory, request.ContentType, request.Metadata);
                var upload = await storage.UploadAsync(new FileInfo(path), options, token).ConfigureAwait(false);
                if (upload.IsFailed)
                    return Result<ChunkUploadCompleteResponse>.Fail(upload.Problem);
                metadata = upload.Value;
            }

            return Result<ChunkUploadCompleteResponse>.Succeed(new ChunkUploadCompleteResponse
            {
                Checksum = integrity.Checksum,
                Metadata = metadata
            });
        }, cancellationToken);
    }

    /// <summary>Accepts a chunk for the exact upload and length authorized by the application.</summary>
    public Task<Result> AppendAdmittedChunkAsync(
        string uploadId, StorageUploadSession admission, FileUploadPayload payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(payload);
        ValidateUploadId(uploadId);

        if (payload.Payload is not { } descriptor || descriptor.FileSize != admission.ContentLength ||
            !string.Equals(descriptor.UploadId, uploadId, StringComparison.Ordinal))
        {
            return Task.FromResult(Result.Fail(HttpStatusCode.BadRequest, "The chunk does not match the admitted upload."));
        }

        return AppendChunkAsync(payload, cancellationToken);
    }

    /// <summary>Verifies the merged upload before allowing the application to normalize or commit it.</summary>
    /// <remarks>A failed receipt leaves the staged chunks retryable until expiry. The application owns durable receipt replay.</remarks>
    public Task<Result<StorageChunkUploadReceipt<TReceipt>>> CompleteAdmittedAsync<TReceipt>(
        string uploadId, StorageUploadSession admission,
        Func<StorageUploadContent, CancellationToken, Task<Result<TReceipt>>> commit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(commit);

        return CompleteAsync(ValidateUploadId(uploadId), false, admission, async (_, path, integrity, token) =>
        {
            await using var content = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 64 * 1024, useAsync: true);
            var receipt = await admission.CommitAsync(content, integrity.Sha256, commit, token).ConfigureAwait(false);
            return receipt.IsFailed
                ? Result<StorageChunkUploadReceipt<TReceipt>>.Fail(receipt.Problem)
                : Result<StorageChunkUploadReceipt<TReceipt>>.Succeed(new StorageChunkUploadReceipt<TReceipt>(integrity.Checksum, receipt.Value));
        }, cancellationToken);
    }

    private async Task<Result<TReceipt>> CompleteAsync<TReceipt>(
        string uploadId, bool keepMergedFile, StorageUploadSession? admission,
        Func<ChunkUploadSession, string, ChunkUploadIntegrity, CancellationToken, Task<Result<TReceipt>>> complete,
        CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(uploadId, out var session))
            return Result<TReceipt>.Fail("Upload session not found");

        var acquired = false;
        try
        {
            await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            if (session.Closed)
                return Result<TReceipt>.Fail("Upload session is closed");
            if (TryExpireSession(session, DateTimeOffset.UtcNow))
                return Result<TReceipt>.Fail("Upload session has expired");
            if (admission is not null && session.ExpectedLength != admission.ContentLength)
                return Result<TReceipt>.FailBadRequest(StorageUploadSession.InvalidLength);

            session.Touch();
            session.EnsureAllChunksPresent();
            var orderedChunks = session.ChunkFiles.OrderBy(x => x.Key).Select(x => x.Value.Path).ToArray();
            var mergedFilePath = Path.Combine(session.WorkingDirectory, "merged.bin");
            var integrity = await ChunkUploadFiles.MergeChunksAsync(mergedFilePath, orderedChunks, session.ExpectedLength,
                admission is not null, cancellationToken).ConfigureAwait(false);

            var receipt = await complete(session, mergedFilePath, integrity, cancellationToken).ConfigureAwait(false);
            if (receipt.IsSuccess)
                CloseSession(session, keepMergedFile);

            return receipt;
        }
        catch (Exception error) when (admission is null || error is not OperationCanceledException)
        {
            return Result<TReceipt>.Fail(error);
        }
        finally
        {
            if (acquired)
                session.Gate.Release();
        }
    }

    /// <summary>
    /// Aborts and cleans up the specified upload session.
    /// </summary>
    /// <param name="uploadId">Upload identifier.</param>
    public void Abort(string uploadId)
    {
        if (!_sessions.TryGetValue(uploadId, out var session))
            return;

        session.Gate.Wait();
        try
        {
            if (!session.Closed)
                CloseSession(session);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private void CloseSession(ChunkUploadSession session, bool keepMergedFile = false)
    {
        session.Closed = true;
        try
        {
            session.Cleanup(keepMergedFile);
        }
        finally
        {
            _sessions.TryRemove(session.UploadId, out _);
        }
    }

    private static string ValidateUploadId(string uploadId)
    {
        if (string.IsNullOrWhiteSpace(uploadId))
            throw new ArgumentException("Upload ID cannot be null or empty", nameof(uploadId));

        if (uploadId.Length > 128 || uploadId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("Upload ID must contain at most 128 ASCII letters, digits, hyphens or underscores", nameof(uploadId));

        return uploadId;
    }

    private void RemoveExpiredSessions()
    {
        if (_options.SessionTtl <= TimeSpan.Zero)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var (_, session) in _sessions)
        {
            if (!session.Gate.Wait(0))
                continue;

            try
            {
                if (!session.Closed)
                    TryExpireSession(session, now);
            }
            finally
            {
                session.Gate.Release();
            }
        }
    }

    private bool TryExpireSession(ChunkUploadSession session, DateTimeOffset now)
    {
        var ttl = _options.SessionTtl;
        if (ttl <= TimeSpan.Zero || now - session.LastTouchedUtc < ttl)
            return false;

        CloseSession(session);
        return true;
    }
}
