using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Drive.v3.Data;
using ManagedCode.Communication;

namespace ManagedCode.Storage.GoogleDrive.Clients;

public partial class GoogleDriveClient
{
    private const int MaximumChangesTokenLength = 16 * 1024;
    private const int MaximumChangesItemIdLength = 256;
    private const string FileChangeType = "file";
    private const string DriveChangeType = "drive";

    internal async Task<Result<GoogleDriveChangesCursor>> GetChangesCursorAsync(
        Guid grantId, bool supportsAllDrives, CancellationToken cancellationToken)
    {
        var accountPermissionId = await ReadChangesAccountAsync(cancellationToken).ConfigureAwait(false);
        var request = _driveService.Changes.GetStartPageToken();
        request.SupportsAllDrives = supportsAllDrives;
        request.Fields = "startPageToken";
        request.ModifyRequest = RequireFreshChangeRead;
        var token = (await request.ExecuteAsync(cancellationToken).ConfigureAwait(false))?.StartPageTokenValue;
        if (!IsChangesToken(token))
        {
            throw new InvalidDataException("Google Drive returned no start token.");
        }

        return Result<GoogleDriveChangesCursor>.Succeed(new GoogleDriveChangesCursor(
            grantId, accountPermissionId, supportsAllDrives, token!));
    }

    internal async Task<Result<GoogleDriveChangesPage>> ReadChangesPageAsync(
        GoogleDriveChangesCursor cursor, int pageSize, CancellationToken cancellationToken)
    {
        var accountPermissionId = await ReadChangesAccountAsync(cancellationToken).ConfigureAwait(false);
        if (!string.Equals(accountPermissionId, cursor.AccountPermissionId, StringComparison.Ordinal))
        {
            return Result<GoogleDriveChangesPage>.FailNotFound("The Google Drive change cursor is unavailable.");
        }

        var request = _driveService.Changes.List(cursor.PageToken);
        request.SupportsAllDrives = cursor.IncludesSharedDriveItems;
        request.IncludeItemsFromAllDrives = cursor.IncludesSharedDriveItems;
        request.IncludeRemoved = true;
        request.IncludeCorpusRemovals = true;
        request.PageSize = pageSize;
        request.Fields = "nextPageToken,newStartPageToken,changes(changeType,fileId,removed,file(id,version,trashed))";
        request.ModifyRequest = RequireFreshChangeRead;
        var page = await request.ExecuteAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Google Drive returned no change page.");
        var next = page.NextPageToken;
        var checkpoint = page.NewStartPageToken;
        if ((next is null) == (checkpoint is null) ||
            (next is not null && (!IsChangesToken(next) || string.Equals(next, cursor.PageToken, StringComparison.Ordinal))) ||
            (checkpoint is not null && !IsChangesToken(checkpoint)) || page.Changes?.Count > pageSize)
        {
            throw new InvalidDataException("Google Drive returned an invalid change position.");
        }

        List<GoogleDriveFileChange> files = [];
        foreach (var change in page.Changes ?? [])
        {
            if (string.Equals(change?.ChangeType, DriveChangeType, StringComparison.Ordinal))
            {
                continue;
            }

            files.Add(DecodeFileChange(change));
        }

        return Result<GoogleDriveChangesPage>.Succeed(new GoogleDriveChangesPage(
            files, next is null ? null : cursor with { PageToken = next },
            checkpoint is null ? null : cursor with { PageToken = checkpoint }));
    }

    internal static bool IsChangesToken(string? value) =>
        value is { Length: > 0 and <= MaximumChangesTokenLength } && !value.Any(char.IsControl) &&
        !string.IsNullOrWhiteSpace(value);

    private async Task<string> ReadChangesAccountAsync(CancellationToken cancellationToken)
    {
        var request = _driveService.About.Get();
        request.Fields = "user(permissionId)";
        request.ModifyRequest = RequireFreshChangeRead;
        var accountPermissionId = (await request.ExecuteAsync(cancellationToken).ConfigureAwait(false))?.User?.PermissionId;
        if (string.IsNullOrWhiteSpace(accountPermissionId))
        {
            throw new InvalidDataException("Google Drive returned no account identity.");
        }

        return accountPermissionId;
    }

    private static void RequireFreshChangeRead(HttpRequestMessage request) =>
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

    private static GoogleDriveFileChange DecodeFileChange(Change? change)
    {
        if (change is null || !string.Equals(change.ChangeType, FileChangeType, StringComparison.Ordinal) ||
            change.FileId is not { Length: > 0 and <= MaximumChangesItemIdLength } fileId ||
            !fileId.All(static value => char.IsAsciiLetterOrDigit(value) || value is '-' or '_') ||
            (change.File?.Id is { } nestedId && !string.Equals(fileId, nestedId, StringComparison.Ordinal)))
        {
            throw new InvalidDataException("Google Drive returned an invalid file change.");
        }

        if (change.Removed == true || change.File?.Trashed == true)
        {
            return new GoogleDriveFileChange(fileId, null, true);
        }

        if (change.File is { Id: not null, Version: > 0 } file)
        {
            return new GoogleDriveFileChange(fileId, file.Version, false);
        }

        throw new InvalidDataException("Google Drive returned a file change without its revision.");
    }
}
