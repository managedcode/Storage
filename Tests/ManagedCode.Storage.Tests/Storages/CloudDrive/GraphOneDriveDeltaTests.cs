using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Storage.OneDrive;
using ManagedCode.Storage.OneDrive.Clients;
using ManagedCode.Storage.OneDrive.Options;
using Shouldly;
using Xunit;

namespace ManagedCode.Storage.Tests.Storages.CloudDrive;

public partial class GraphOneDriveClientTests
{
    private const string GraphBase = "https://graph.microsoft.com/v1.0";
    private const string DeltaRoot = "/drives/drive/items/root/delta";
    private const string FullEnumerationPosition = GraphBase + DeltaRoot + "()";
    private const string LatestPosition = GraphBase + "/me/drive/root/delta?token=issued%2Bcheckpoint";
    private const string EmptyContinuation = GraphBase + "/me/drive/delta(token=empty-page)";
    private const string TerminalPosition = GraphBase + DeltaRoot + "?token=terminal";
    private const string RestartPosition = GraphBase + "/drives/drive/root/delta?token=restart";

    [Theory]
    [InlineData("drive")]
    [InlineData("me")]
    public async Task DelegatedDeltaUsesProviderContinuationAndRetainsChangeOrderAsync(string driveId)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new DeltaTransport();
        using var storage = CreateDeltaStorage(transport, driveId: driveId);
        var latest = await storage.StartDeltaAsync(grant, OneDriveDeltaStart.FromNow, cancellation);
        latest.IsSuccess.ShouldBeTrue();
        latest.Value.Items.ShouldBeEmpty();
        latest.Value.Continuation.ShouldBeNull();
        var checkpoint = latest.Value.Checkpoint.ShouldNotBeNull();
        checkpoint.ShouldBe(new OneDriveDeltaCursor(grant, "drive", "root", LatestPosition));

        var empty = await storage.ReadDeltaPageAsync(grant, checkpoint, cancellation);
        empty.IsSuccess.ShouldBeTrue();
        empty.Value.Items.ShouldBeEmpty();
        empty.Value.Checkpoint.ShouldBeNull();
        var continuation = empty.Value.Continuation.ShouldNotBeNull();
        continuation.ProviderLink.ShouldBe(EmptyContinuation);

        var updates = await storage.ReadDeltaPageAsync(grant, continuation, cancellation);
        updates.IsSuccess.ShouldBeTrue();
        updates.Value.Checkpoint.ShouldBe(checkpoint with { ProviderLink = TerminalPosition });
        updates.Value.Continuation.ShouldBeNull();
        updates.Value.Reset.ShouldBeNull();
        updates.Value.Items.ShouldBe(new[]
        {
            new OneDriveItemChange("native-item", "first", false),
            new OneDriveItemChange("native-item", "second", false),
            new OneDriveItemChange("native-deleted", null, true)
        });
        transport.DeltaRequests.Count.ShouldBe(3);
        transport.DeltaRequests[1].ShouldBe(LatestPosition);
        transport.DeltaRequests[2].ShouldBe(EmptyContinuation);
    }

    [Fact]
    public async Task DelegatedDeltaRejectsWrongGrantDriveRootAndForeignReadBeforeForwardingAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new DeltaTransport();
        using var storage = CreateDeltaStorage(transport);
        var cursor = new OneDriveDeltaCursor(grant, "drive", "root", LatestPosition);

        var wrongGrant = await storage.ReadDeltaPageAsync(Guid.NewGuid(), cursor, cancellation);
        wrongGrant.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.NotFound);
        transport.ScopeReads.ShouldBe(0);
        foreach (var untrusted in new[]
        {
            cursor with { RootItemId = "other" },
            cursor with { ProviderLink = GraphBase + "/drives/another/root/delta?token=issued" },
            cursor with { ProviderLink = "https://other.invalid/v1.0/me/drive/root/delta?token=issued" },
            cursor with { ProviderLink = GraphBase + "/drives/drive/items/private/content?token=issued" }
        })
        {
            var denied = await storage.ReadDeltaPageAsync(grant, untrusted, cancellation);
            denied.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.NotFound);
        }

        transport.CurrentDrive = "another";
        var oldAccount = await storage.ReadDeltaPageAsync(grant, cursor, cancellation);
        oldAccount.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.NotFound);
        transport.DeltaRequests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(RestartPosition, false, true)]
    [InlineData("https://other.invalid/v1.0/me/drive/root/delta?token=restart", false, false)]
    [InlineData(LatestPosition, false, false)]
    [InlineData(RestartPosition, true, false)]
    [InlineData(null, false, false)]
    public async Task ExpiredOneDrivePositionRequiresExplicitResynchronizationAsync(string? providerLocation, bool repeatedLocation, bool forwardsRestart)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new DeltaTransport { Expired = true, RestartLocation = providerLocation, RepeatedRestartLocation = repeatedLocation };
        using var storage = CreateDeltaStorage(transport);
        var cursor = new OneDriveDeltaCursor(grant, "drive", "root", LatestPosition);

        var expired = await storage.ReadDeltaPageAsync(grant, cursor, cancellation);
        expired.IsSuccess.ShouldBeTrue();
        expired.Value.Items.ShouldBeEmpty();
        expired.Value.Continuation.ShouldBeNull();
        expired.Value.Checkpoint.ShouldBeNull();
        var restart = expired.Value.Reset.ShouldNotBeNull().Restart;
        transport.DeltaRequests.ShouldBe(new[] { LatestPosition });
        if (forwardsRestart)
        {
            restart.ShouldBe(cursor with { ProviderLink = RestartPosition });
        }
        else
        {
            restart.ShouldBeNull();
        }

        var resync = restart is not null
            ? await storage.ReadDeltaPageAsync(grant, restart, cancellation)
            : await storage.StartDeltaAsync(grant, OneDriveDeltaStart.FullEnumeration, cancellation);
        resync.IsSuccess.ShouldBeTrue();
        resync.Value.Items.ShouldBe(new[] { new OneDriveItemChange("current-item", "current", false) });
        resync.Value.Checkpoint.ShouldBe(cursor with { ProviderLink = TerminalPosition });
        transport.DeltaRequests.Count.ShouldBe(2);
        transport.DeltaRequests[1].ShouldBe(forwardsRestart ? RestartPosition : FullEnumerationPosition);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, null, HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.OK, "https://other.invalid/v1.0/me/drive/root/delta?token=issued", HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.OK, LatestPosition, HttpStatusCode.BadGateway)]
    public async Task DeniedOrUnsafeOneDrivePageDoesNotAdvanceThePositionAsync(
        HttpStatusCode providerStatus, string? next, HttpStatusCode expectedStatus)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new DeltaTransport { ReadStatus = providerStatus, ReadContinuation = next };
        using var storage = CreateDeltaStorage(transport);
        var cursor = new OneDriveDeltaCursor(grant, "drive", "root", LatestPosition);

        var denied = await storage.ReadDeltaPageAsync(grant, cursor, cancellation);
        denied.IsFailed.ShouldBeTrue();
        denied.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)expectedStatus);
        transport.ReadStatus = HttpStatusCode.OK;
        transport.ReadContinuation = EmptyContinuation;
        var retry = await storage.ReadDeltaPageAsync(grant, cursor, cancellation);
        retry.IsSuccess.ShouldBeTrue();
        retry.Value.Continuation.ShouldNotBeNull().ProviderLink.ShouldBe(EmptyContinuation);
        transport.DeltaRequests.ShouldBe(new[] { LatestPosition, LatestPosition });
    }

    private static OneDriveStorage CreateDeltaStorage(DeltaTransport transport, string rootPath = "/", string driveId = "drive") =>
        new(new OneDriveStorageOptions { GraphClient = CreateGraphClient(transport), DriveId = driveId, RootPath = rootPath });

    private sealed class DeltaTransport : HttpMessageHandler
    {
        public List<string> DeltaRequests { get; } = [];
        public int ScopeReads { get; private set; }
        public string? CurrentDrive { get; set; } = "drive";
        public string? CurrentRoot { get; set; } = "root";
        public bool Expired { get; set; }
        public string? RestartLocation { get; set; }
        public bool RepeatedRestartLocation { get; set; }
        public bool OmitLatestPage { get; set; }
        public string? LatestResponse { get; set; }
        public string? CheckpointResponse { get; set; }
        public HttpStatusCode ReadStatus { get; set; } = HttpStatusCode.OK;
        public string? ReadContinuation { get; set; } = EmptyContinuation;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            request.Method.ShouldBe(HttpMethod.Get);
            var target = request.RequestUri.ShouldNotBeNull();
            target.Host.ShouldBe("graph.microsoft.com");
            request.Headers.CacheControl.ShouldNotBeNull().NoCache.ShouldBeTrue();
            if (target.AbsolutePath is "/v1.0/me/drive" or "/v1.0/drives/drive/root")
            {
                ScopeReads++;
                Uri.UnescapeDataString(target.Query).ShouldContain("$select=id");
                var id = target.AbsolutePath == "/v1.0/me/drive" ? CurrentDrive : CurrentRoot;
                var body = id is null ? "{}" : $$$"""{"id":"{{{id}}}"}""";
                return Task.FromResult(Json(HttpStatusCode.OK, body));
            }

            DeltaRequests.Add(target.OriginalString);
            return Task.FromResult(AnswerDelta(target));
        }

        private HttpResponseMessage AnswerDelta(Uri target)
        {
            if (Uri.UnescapeDataString(target.AbsolutePath).StartsWith("/v1.0" + DeltaRoot + "(token=", StringComparison.Ordinal))
            {
                target.AbsolutePath.ShouldContain("latest");
                return LatestResponse is null && OmitLatestPage
                    ? new HttpResponseMessage(HttpStatusCode.NoContent)
                    : Json(HttpStatusCode.OK, LatestResponse ?? $$$"""{"value":[],"@odata.deltaLink":"{{{LatestPosition}}}"}""");
            }

            return target.OriginalString switch
            {
                LatestPosition => AnswerCheckpoint(),
                EmptyContinuation => Json(HttpStatusCode.OK, $$$"""
                    {"value":[{"id":"native-item","eTag":"first","file":{}},
                        {"id":"native-item","eTag":"second","file":{}},
                        {"id":"native-deleted","deleted":{}},
                        {"id":"shared-placeholder","remoteItem":{"id":"foreign-item"},"file":{}},
                        {"id":"other-drive-item","parentReference":{"driveId":"elsewhere"},"file":{}}],
                        "@odata.deltaLink":"{{{TerminalPosition}}}"}
                    """),
                RestartPosition or FullEnumerationPosition => Json(HttpStatusCode.OK, $$$"""
                    {"value":[{"id":"current-item","eTag":"current","file":{}}],"@odata.deltaLink":"{{{TerminalPosition}}}"}
                    """),
                _ => throw new InvalidOperationException("Unexpected Microsoft Graph delta position.")
            };
        }

        private HttpResponseMessage AnswerCheckpoint()
        {
            if (Expired)
            {
                var response = Json(HttpStatusCode.Gone, """{"error":{"code":"resyncChangesApplyDifferences","message":"Expired"}}""");
                if (RestartLocation is { } location)
                {
                    if (RepeatedRestartLocation)
                    {
                        response.Headers.TryAddWithoutValidation("Location", new[] { location, location }).ShouldBeTrue();
                    }
                    else
                    {
                        response.Headers.Location = new Uri(location);
                    }
                }
                return response;
            }

            return ReadStatus == HttpStatusCode.OK
                ? Json(ReadStatus, CheckpointResponse ?? $$$"""{"value":[],"@odata.nextLink":"{{{ReadContinuation}}}"}""")
                : Json(ReadStatus, """{"error":{"code":"accessDenied","message":"Grant withdrawn"}}""");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
