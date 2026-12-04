using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using Microsoft.Graph.Drives.Item.Items.Item.Delta;
using Microsoft.Graph.Models;
using Microsoft.Kiota.Abstractions;

namespace ManagedCode.Storage.OneDrive.Clients;

public partial class GraphOneDriveClient
{
    private const string EmptyDeltaFunction = "()";
    private const string LatestDeltaToken = "latest";
    private const string ResyncLocationHeader = "Location";

    internal async Task<Result<OneDriveDeltaPage>> StartDeltaAsync(
        string configuredDriveId, Guid grantId, OneDriveDeltaStart start, CancellationToken cancellationToken)
    {
        var scope = await ReadDeltaScopeAsync(configuredDriveId, cancellationToken).ConfigureAwait(false);
        if (scope is null)
        {
            return MissingDeltaScope();
        }

        if (start == OneDriveDeltaStart.FromNow)
        {
            var latest = await _graphServiceClient.Drives[scope.DriveId].Items[scope.RootItemId]
                .DeltaWithToken(LatestDeltaToken).GetAsDeltaWithTokenGetResponseAsync(
                    config => config.Headers.Add("Cache-Control", "no-cache"), cancellationToken)
                .ConfigureAwait(false);
            if (latest is not { Value.Count: 0, OdataNextLink: null, OdataDeltaLink: { } latestCheckpoint })
            {
                throw new InvalidDataException("Microsoft Graph returned no latest delta checkpoint.");
            }

            return BuildDeltaPage(scope, grantId, latest.Value, null, latestCheckpoint, null);
        }

        var first = await scope.Builder.GetAsDeltaGetResponseAsync(
            config => config.Headers.Add("Cache-Control", "no-cache"), cancellationToken).ConfigureAwait(false);
        return BuildDeltaPage(scope, grantId, first?.Value, first?.OdataNextLink, first?.OdataDeltaLink, null);
    }

    internal async Task<Result<OneDriveDeltaPage>> ReadDeltaPageAsync(
        string configuredDriveId, OneDriveDeltaCursor cursor, CancellationToken cancellationToken)
    {
        var scope = await ReadDeltaScopeAsync(configuredDriveId, cancellationToken).ConfigureAwait(false);
        if (scope is null || !string.Equals(scope.DriveId, cursor.DriveId, StringComparison.Ordinal) ||
            !string.Equals(scope.RootItemId, cursor.RootItemId, StringComparison.Ordinal) ||
            !IsDeltaLink(scope, cursor.ProviderLink))
        {
            return MissingDeltaScope();
        }

        try
        {
            var page = await scope.Builder.WithUrl(cursor.ProviderLink).GetAsDeltaGetResponseAsync(
                config => config.Headers.Add("Cache-Control", "no-cache"), cancellationToken).ConfigureAwait(false);
            return BuildDeltaPage(scope, cursor.GrantId, page?.Value, page?.OdataNextLink, page?.OdataDeltaLink, cursor.ProviderLink);
        }
        catch (ApiException error) when (error.ResponseStatusCode == (int)HttpStatusCode.Gone)
        {
            var locations = error.ResponseHeaders?.Where(header => string.Equals(header.Key, ResyncLocationHeader, StringComparison.OrdinalIgnoreCase))
                .SelectMany(static header => header.Value)
                .Take(2)
                .ToArray();
            var restart = locations is { Length: 1 } && IsDeltaLink(scope, locations[0]) &&
                !string.Equals(locations[0], cursor.ProviderLink, StringComparison.Ordinal)
                ? cursor with { ProviderLink = locations[0] }
                : null;
            return Result<OneDriveDeltaPage>.Succeed(new OneDriveDeltaPage([], null, null, new OneDriveDeltaReset(restart)));
        }
    }

    private async Task<GraphDeltaScope?> ReadDeltaScopeAsync(string configuredDriveId, CancellationToken cancellationToken)
    {
        // The delegated default drive proves both the current owner's drive and the meaning of Graph's /me aliases.
        var drive = await _graphServiceClient.Me.Drive.GetAsync(config =>
        {
            config.QueryParameters.Select = ["id"];
            config.Headers.Add("Cache-Control", "no-cache");
        }, cancellationToken).ConfigureAwait(false);
        if (drive?.Id is not { Length: > 0 } driveId ||
            (!string.Equals(configuredDriveId, "me", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(configuredDriveId, driveId, StringComparison.Ordinal)))
        {
            return null;
        }

        var root = await _graphServiceClient.Drives[driveId].Root.GetAsync(config =>
        {
            config.QueryParameters.Select = ["id"];
            config.Headers.Add("Cache-Control", "no-cache");
        }, cancellationToken).ConfigureAwait(false);
        if (root?.Id is not { Length: > 0 } rootId)
        {
            return null;
        }

        var builder = _graphServiceClient.Drives[driveId].Items[rootId].Delta;
        var operation = builder.ToGetRequestInformation().URI;
        var baseUrl = _graphServiceClient.RequestAdapter.BaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new InvalidDataException("Microsoft Graph requires a configured base URL.");
        }

        var baseUri = new Uri(baseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        return new GraphDeltaScope(driveId, rootId, builder, operation,
            new Uri(baseUri, $"drives/{Uri.EscapeDataString(driveId)}/root/delta").AbsolutePath,
            new Uri(baseUri, "me/drive/root/delta").AbsolutePath,
            new Uri(baseUri, "me/drive/delta").AbsolutePath);
    }

    private static Result<OneDriveDeltaPage> BuildDeltaPage(
        GraphDeltaScope scope, Guid grantId, IReadOnlyList<DriveItem>? items, string? next, string? checkpoint, string? inputLink)
    {
        if (items is null || (next is null) == (checkpoint is null) ||
            (next is not null && (!IsDeltaLink(scope, next) || string.Equals(inputLink, next, StringComparison.Ordinal))) ||
            (checkpoint is not null && !IsDeltaLink(scope, checkpoint)))
        {
            throw new InvalidDataException("Microsoft Graph returned an invalid delta page.");
        }

        List<OneDriveItemChange> changes = [];
        foreach (var item in items)
        {
            if (item?.Id is not { Length: > 0 } itemId)
            {
                throw new InvalidDataException("Microsoft Graph returned a delta item without an ID.");
            }

            if (item.RemoteItem is not null ||
                (item.ParentReference?.DriveId is { } parentDrive &&
                 !string.Equals(parentDrive, scope.DriveId, StringComparison.Ordinal)))
            {
                continue;
            }

            changes.Add(new OneDriveItemChange(itemId, item.ETag, item.Deleted is not null));
        }

        return Result<OneDriveDeltaPage>.Succeed(new OneDriveDeltaPage(
            changes, next is null ? null : new OneDriveDeltaCursor(grantId, scope.DriveId, scope.RootItemId, next),
            checkpoint is null ? null : new OneDriveDeltaCursor(grantId, scope.DriveId, scope.RootItemId, checkpoint),
            null));
    }

    private static bool IsDeltaLink(GraphDeltaScope scope, string link) =>
        TryGetGraphContinuation(link, scope.Operation, out var target) &&
        (IsDeltaOperation(target!.AbsolutePath, scope.Operation.AbsolutePath) ||
         IsDeltaOperation(target.AbsolutePath, scope.DriveRootPath) ||
         IsDeltaOperation(target.AbsolutePath, scope.CurrentDriveRootPath) ||
         IsDeltaOperation(target.AbsolutePath, scope.CurrentDrivePath));

    private static bool IsDeltaOperation(string path, string operation)
    {
        // The SDK request template uses delta(), and Graph also issues plain delta links.
        var operationPath = operation.EndsWith(EmptyDeltaFunction, StringComparison.Ordinal)
            ? operation[..^EmptyDeltaFunction.Length]
            : operation;
        if (string.Equals(path, operationPath, StringComparison.Ordinal) ||
            string.Equals(path, operationPath + EmptyDeltaFunction, StringComparison.Ordinal))
        {
            return true;
        }

        const string tokenParameter = "(token=";
        var openingLength = operationPath.Length + tokenParameter.Length;
        return path.StartsWith(operationPath + tokenParameter, StringComparison.Ordinal) &&
            path.EndsWith(')') && path.Length > openingLength + 1 &&
            path.AsSpan(openingLength, path.Length - openingLength - 1).IndexOfAny('/', '(', ')') < 0;
    }

    private static Result<OneDriveDeltaPage> MissingDeltaScope() =>
        Result<OneDriveDeltaPage>.FailNotFound("The OneDrive delta scope is unavailable.");

    private sealed record GraphDeltaScope(
        string DriveId, string RootItemId, DeltaRequestBuilder Builder, Uri Operation,
        string DriveRootPath, string CurrentDriveRootPath, string CurrentDrivePath);
}
