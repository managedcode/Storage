using System;
using System.IO;
using System.Linq;
using System.Net;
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

    internal async Task<Result<OneDriveItemSnapshot>> CaptureItemRevisionAsync(
        string configuredDriveId, string root, OneDriveItemCapture request, CancellationToken cancellationToken)
    {
        var pinned = await ReadPinnedRevisionAsync(configuredDriveId, root, request.DriveId, request.ItemId, request.ExpectedETag,
            cancellationToken).ConfigureAwait(false);
        if (pinned.IsFailed)
        {
            return Result<OneDriveItemSnapshot>.Fail(pinned.Problem);
        }

        if (pinned.Value.Length > request.MaximumBytes)
        {
            return Result<OneDriveItemSnapshot>.Fail("OneDrive item is too large", "The selected revision exceeds the requested byte limit.",
                HttpStatusCode.RequestEntityTooLarge);
        }

        return await CaptureContentAsync(pinned.Value, root, null, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<Result<Stream>> ReadItemRevisionAsync(
        string configuredDriveId, string root, OneDriveItemRead request, CancellationToken cancellationToken)
    {
        var pinned = await ReadPinnedRevisionAsync(configuredDriveId, root, request.DriveId, request.ItemId, request.ExpectedETag,
            cancellationToken).ConfigureAwait(false);
        if (pinned.IsFailed)
        {
            return Result<Stream>.Fail(pinned.Problem);
        }

        if (pinned.Value.Length != request.ExpectedLength)
        {
            return ChangedRevision<Stream>();
        }

        var captured = await CaptureContentAsync(pinned.Value, root, request.ExpectedSha256, cancellationToken).ConfigureAwait(false);
        return captured.IsFailed ? Result<Stream>.Fail(captured.Problem) : Result<Stream>.Succeed(captured.Value.Content);
    }

    private async Task<Result<OneDriveItemRevision>> ReadPinnedRevisionAsync(
        string configuredDriveId, string root, string driveId, string itemId, string expectedETag, CancellationToken cancellationToken)
    {
        var drive = await ResolveDriveIdAsync(configuredDriveId, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(drive, driveId, StringComparison.Ordinal))
        {
            return MissingItem<OneDriveItemRevision>();
        }

        var revision = await ReadRevisionAsync(drive, root, itemId, cancellationToken).ConfigureAwait(false);
        if (revision is null)
        {
            return MissingItem<OneDriveItemRevision>();
        }

        return string.Equals(revision.ETag, expectedETag, StringComparison.Ordinal)
            ? Result<OneDriveItemRevision>.Succeed(revision)
            : ChangedRevision<OneDriveItemRevision>();
    }

    private async Task<Result<OneDriveItemSnapshot>> CaptureContentAsync(
        OneDriveItemRevision expected, string root, string? expectedSha256, CancellationToken cancellationToken)
    {
        (Stream Content, string Sha256)? snapshot = null;
        try
        {
            var item = _graphServiceClient.Drives[expected.DriveId].Items[expected.ItemId];
            await using (var remote = await item.Content.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                if (remote is null)
                {
                    return MissingItem<OneDriveItemSnapshot>();
                }

                snapshot = await VerifiedContentSnapshot.CaptureExactAsync(remote, expected.Length, cancellationToken).ConfigureAwait(false);
            }

            if (snapshot is not { } captured || (expectedSha256 is not null &&
                !string.Equals(captured.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase)))
            {
                return ChangedRevision<OneDriveItemSnapshot>();
            }

            var current = await ReadRevisionAsync(expected.DriveId, root, expected.ItemId, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                return MissingItem<OneDriveItemSnapshot>();
            }

            if (current != expected)
            {
                return ChangedRevision<OneDriveItemSnapshot>();
            }

            cancellationToken.ThrowIfCancellationRequested();
            var result = Result<OneDriveItemSnapshot>.Succeed(new OneDriveItemSnapshot(expected, captured.Sha256, captured.Content));
            snapshot = null;
            return result;
        }
        finally
        {
            if (snapshot is { } unclaimed)
            {
                await unclaimed.Content.DisposeAsync().ConfigureAwait(false);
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

    private static Result<T> ChangedRevision<T>() =>
        Result<T>.Fail("OneDrive revision changed", "The OneDrive item differs from the requested revision.", HttpStatusCode.Conflict);
}
