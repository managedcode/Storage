using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Google;
using ManagedCode.Communication;
using ManagedCode.Storage.GoogleDrive.Clients;

namespace ManagedCode.Storage.GoogleDrive;

public partial class GoogleDriveStorage
{
    private const int MaximumChangesPageSize = 1000;

    public Task<Result<GoogleDriveChangesCursor>> GetChangesCursorAsync(
        Guid currentGrantId, CancellationToken cancellationToken = default)
    {
        if (currentGrantId == Guid.Empty)
        {
            return Task.FromResult(Result<GoogleDriveChangesCursor>.FailBadRequest("A current Google Drive grant is required."));
        }

        return ReadChangesWithSdkAsync(client => client.GetChangesCursorAsync(
            currentGrantId, StorageOptions.SupportsAllDrives, cancellationToken), cancellationToken);
    }

    public Task<Result<GoogleDriveChangesPage>> ReadChangesPageAsync(
        Guid currentGrantId, GoogleDriveChangesCursor cursor, int pageSize, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        if (currentGrantId == Guid.Empty || !GoogleDriveClient.IsChangesToken(cursor.PageToken) ||
            pageSize is < 1 or > MaximumChangesPageSize)
        {
            return Task.FromResult(Result<GoogleDriveChangesPage>.FailBadRequest("The Google Drive change request is invalid."));
        }

        if (cursor.GrantId != currentGrantId || cursor.IncludesSharedDriveItems != StorageOptions.SupportsAllDrives)
        {
            return Task.FromResult(Result<GoogleDriveChangesPage>.FailNotFound("The Google Drive change cursor is unavailable."));
        }

        return ReadChangesWithSdkAsync(
            client => client.ReadChangesPageAsync(cursor, pageSize, cancellationToken), cancellationToken);
    }

    private async Task<Result<T>> ReadChangesWithSdkAsync<T>(
        Func<GoogleDriveClient, Task<Result<T>>> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (StorageClient is not GoogleDriveClient client || !string.Equals(StorageOptions.RootFolderId, "root", StringComparison.Ordinal))
        {
            return Result<T>.FailBadRequest("The Google Drive change feed requires the SDK client and account root.");
        }

        try
        {
            return await read(client).ConfigureAwait(false);
        }
        catch (GoogleApiException error)
        {
            return ChangesFailure<T>(error.HttpStatusCode);
        }
        catch (HttpRequestException error)
        {
            return ChangesFailure<T>(error.StatusCode);
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            return ChangesFailure<T>(null);
        }
    }

    private static Result<T> ChangesFailure<T>(HttpStatusCode? status) => status switch
    {
        HttpStatusCode.BadRequest => Result<T>.FailBadRequest("Google Drive rejected the change cursor."),
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound =>
            Result<T>.FailNotFound("The Google Drive change feed is unavailable."),
        _ => Result<T>.Fail("Google Drive change read failed.", "Google Drive could not complete the change read.",
            (int)status.GetValueOrDefault() is >= 400 and <= 599 ? status.GetValueOrDefault() : HttpStatusCode.BadGateway)
    };
}
