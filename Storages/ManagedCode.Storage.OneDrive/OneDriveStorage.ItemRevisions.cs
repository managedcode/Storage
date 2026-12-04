using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using ManagedCode.Storage.OneDrive.Clients;
using Microsoft.Kiota.Abstractions;

namespace ManagedCode.Storage.OneDrive;

public partial class OneDriveStorage
{
    private const int Sha256HexLength = 64;
    private const int MaximumIdentifierLength = 512;

    public Task<Result<OneDriveItemRevision>> GetItemRevisionAsync(string itemId, CancellationToken cancellationToken = default)
    {
        if (!IsValidNativeIdentifier(itemId))
        {
            return Task.FromResult(Result<OneDriveItemRevision>.FailBadRequest("A OneDrive item ID is required."));
        }

        return ReadGraphAsync((client, drive, root) => client.GetItemRevisionAsync(drive, root, itemId, cancellationToken), cancellationToken);
    }

    public Task<Result<OneDriveItemSnapshot>> CaptureItemRevisionAsync(
        OneDriveItemCapture request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsValidNativeIdentifier(request.DriveId) || !IsValidNativeIdentifier(request.ItemId) ||
            string.IsNullOrWhiteSpace(request.ExpectedETag) || request.MaximumBytes <= 0)
        {
            return Task.FromResult(Result<OneDriveItemSnapshot>.FailBadRequest(
                "An exact OneDrive drive, item, ETag, and positive maximum byte length are required."));
        }

        return ReadGraphAsync((client, drive, root) => client.CaptureItemRevisionAsync(drive, root, request, cancellationToken), cancellationToken);
    }

    public Task<Result<Stream>> ReadItemRevisionAsync(OneDriveItemRead request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsValidNativeIdentifier(request.DriveId) || !IsValidNativeIdentifier(request.ItemId) ||
            string.IsNullOrWhiteSpace(request.ExpectedETag) || request.ExpectedLength < 0 ||
            request.ExpectedSha256 is not { Length: Sha256HexLength } || !request.ExpectedSha256.All(char.IsAsciiHexDigit))
        {
            return Task.FromResult(Result<Stream>.FailBadRequest("An exact OneDrive drive, item, ETag, length, and SHA-256 are required."));
        }

        return ReadGraphAsync((client, drive, root) => client.ReadItemRevisionAsync(drive, root, request, cancellationToken), cancellationToken);
    }

    private async Task<Result<T>> ReadGraphAsync<T>(
        Func<GraphOneDriveClient, string, string, Task<Result<T>>> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (StorageClient is not GraphOneDriveClient graph)
        {
            return Result<T>.FailBadRequest("Exact OneDrive reads require the Microsoft Graph SDK client.");
        }

        try
        {
            return await read(graph, StorageOptions.DriveId, NormalizeRelativePath(StorageOptions.RootPath)).ConfigureAwait(false);
        }
        catch (ApiException error)
        {
            return GraphReadFailure<T>((HttpStatusCode)error.ResponseStatusCode);
        }
        catch (HttpRequestException error)
        {
            return GraphReadFailure<T>(error.StatusCode);
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            return GraphReadFailure<T>(null);
        }
    }

    private static Result<T> GraphReadFailure<T>(HttpStatusCode? status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound =>
            Result<T>.FailNotFound("The OneDrive item is not available."),
        _ => Result<T>.Fail("The OneDrive read failed.", "Microsoft Graph could not complete the exact item read.",
            (int)status.GetValueOrDefault() is >= 400 and <= 599 ? status.GetValueOrDefault() : HttpStatusCode.BadGateway)
    };

    private static bool IsValidNativeIdentifier(string? value) =>
        value is { Length: > 0 and <= MaximumIdentifierLength } && value is not "." and not ".." &&
        value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '!' or '.' or '~');
}
