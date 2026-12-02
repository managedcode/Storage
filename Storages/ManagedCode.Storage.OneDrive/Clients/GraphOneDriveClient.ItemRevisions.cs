using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using ManagedCode.Storage.Core.Primitives;
using Microsoft.Graph.Models;

namespace ManagedCode.Storage.OneDrive.Clients;

public partial class GraphOneDriveClient
{
    private static readonly string[] RevisionFields =
        ["id", "eTag", "name", "size", "file", "folder", "package", "deleted", "malware", "remoteItem", "parentReference"];

    internal async Task<Result<OneDriveItemRevision>> GetItemRevisionAsync(
        string configuredDriveId, string root, string itemId, CancellationToken cancellationToken)
    {
        var drive = await ResolveDriveIdAsync(configuredDriveId, cancellationToken).ConfigureAwait(false);
        var revision = await ReadRevisionAsync(drive, root, itemId, cancellationToken).ConfigureAwait(false);
        return revision is null ? MissingItem<OneDriveItemRevision>() : Result<OneDriveItemRevision>.Succeed(revision);
    }

    internal async Task<Result<Stream>> ReadItemRevisionAsync(
        string configuredDriveId, string root, OneDriveItemRead request, CancellationToken cancellationToken)
    {
        var drive = await ResolveDriveIdAsync(configuredDriveId, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(drive, request.DriveId, StringComparison.Ordinal))
        {
            return MissingItem<Stream>();
        }

        var revision = await ReadRevisionAsync(drive, root, request.ItemId, cancellationToken).ConfigureAwait(false);
        if (revision is null)
        {
            return MissingItem<Stream>();
        }

        if (!string.Equals(revision.ETag, request.ExpectedETag, StringComparison.Ordinal) || revision.Length != request.ExpectedLength)
        {
            return ChangedRevision();
        }

        return await ReadContentAsync(revision, root, request.ExpectedSha256, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result<Stream>> ReadContentAsync(OneDriveItemRevision expected, string root, string sha256,
        CancellationToken cancellationToken)
    {
        Stream? snapshot = null;
        try
        {
            var item = _graphServiceClient.Drives[expected.DriveId].Items[expected.ItemId];
            await using (var remote = await item.Content.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                if (remote is null)
                {
                    return MissingItem<Stream>();
                }

                snapshot = await VerifiedContentSnapshot.CreateAsync(remote, expected.Length, sha256.ToLowerInvariant(),
                    cancellationToken).ConfigureAwait(false);
            }

            if (snapshot is null)
            {
                return ChangedRevision();
            }

            var current = await ReadRevisionAsync(expected.DriveId, root, expected.ItemId, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return MissingItem<Stream>();
            }

            if (current != expected)
            {
                return ChangedRevision();
            }

            var result = Result<Stream>.Succeed(snapshot);
            snapshot = null;
            return result;
        }
        finally
        {
            if (snapshot is not null)
            {
                await snapshot.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<OneDriveItemRevision?> ReadRevisionAsync(string driveId, string root, string itemId, CancellationToken cancellationToken)
    {
        var item = await _graphServiceClient.Drives[driveId].Items[itemId].GetAsync(request =>
        {
            request.QueryParameters.Select = RevisionFields;
            request.Headers.Add("Cache-Control", "no-cache");
        }, cancellationToken).ConfigureAwait(false);

        if (item is not
            {
                File: { } file, Size: >= 0 and { } length, Name: { Length: > 0 } name, ETag: { Length: > 0 } etag,
                Folder: null, Package: null, Deleted: null, Malware: null, RemoteItem: null, ParentReference: { } parent
            } ||
            !string.Equals(item.Id, itemId, StringComparison.Ordinal) ||
            !string.Equals(parent.DriveId, driveId, StringComparison.Ordinal) || !IsWithinRoot(parent, root))
        {
            return null;
        }

        return new OneDriveItemRevision(driveId, itemId, etag, name, length, file.MimeType);
    }

    private static bool IsWithinRoot(ItemReference parent, string root)
    {
        if (root.Length == 0)
        {
            return true;
        }

        const string separator = ":/";
        var path = parent.Path;
        var pathStart = path?.IndexOf(separator, StringComparison.Ordinal) ?? -1;
        if (path is null || pathStart < 0)
        {
            return false;
        }

        var relative = Uri.UnescapeDataString(path[(pathStart + separator.Length)..]).Trim('/');
        return !relative.Contains('\\') && !relative.Split('/').Any(static part => part is "." or "..") &&
               (string.Equals(relative, root, StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static Result<T> MissingItem<T>() => Result<T>.FailNotFound("The OneDrive item is not available.");

    private static Result<Stream> ChangedRevision() =>
        Result<Stream>.Fail("OneDrive revision changed", "The OneDrive item differs from the requested revision.", System.Net.HttpStatusCode.Conflict);
}
