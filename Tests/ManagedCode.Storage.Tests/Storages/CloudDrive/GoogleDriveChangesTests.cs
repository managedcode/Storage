using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Storage.GoogleDrive;
using Shouldly;
using Xunit;

namespace ManagedCode.Storage.Tests.Storages.CloudDrive;

public sealed class GoogleDriveChangesTests
{
    [Fact]
    public async Task CurrentGrantConsumesEmptyAndNonemptyPagesBeforeAdvancingCheckpointAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new ChangesTransport();
        using var storage = GoogleDriveStorage.FromTransport(transport, supportsAllDrives: true);

        var start = await storage.GetChangesCursorAsync(grant, cancellation);
        start.IsSuccess.ShouldBeTrue();
        start.Value.ShouldBe(new GoogleDriveChangesCursor(grant, "authorized-person", true, "start+opaque/position="));
        var empty = await storage.ReadChangesPageAsync(grant, start.Value, 50, cancellation);
        empty.IsSuccess.ShouldBeTrue();
        empty.Value.Files.ShouldBeEmpty();
        empty.Value.Checkpoint.ShouldBeNull();
        var continuation = empty.Value.Continuation.ShouldNotBeNull();
        continuation.PageToken.ShouldBe("next+opaque/position=");

        var complete = await storage.ReadChangesPageAsync(grant, continuation, 50, cancellation);
        complete.IsSuccess.ShouldBeTrue();
        complete.Value.Continuation.ShouldBeNull();
        complete.Value.Checkpoint.ShouldBe(start.Value with { PageToken = "terminal+opaque/position=" });
        complete.Value.Files.ShouldBe(new[]
        {
            new GoogleDriveFileChange("paper_123", 8, false),
            new GoogleDriveFileChange("removed_1", null, true),
            new GoogleDriveFileChange("trashed_1", null, true)
        });

        var retry = await storage.ReadChangesPageAsync(grant, continuation, 50, cancellation);
        retry.IsSuccess.ShouldBeTrue();
        retry.Value.Files.ShouldBe(complete.Value.Files);
        retry.Value.Checkpoint.ShouldBe(complete.Value.Checkpoint);
        transport.FeedTokens.ShouldBe(new string?[] { null, "start+opaque/position=", "next+opaque/position=", "next+opaque/position=" });
    }

    [Fact]
    public async Task ChangedGrantAndProviderAccountCannotReadRetainedGooglePositionAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new ChangesTransport();
        using var storage = GoogleDriveStorage.FromTransport(transport, supportsAllDrives: true);
        var opened = await storage.GetChangesCursorAsync(grant, cancellation);
        opened.IsSuccess.ShouldBeTrue();
        var start = opened.Value;

        var wrongGrant = await storage.ReadChangesPageAsync(Guid.NewGuid(), start, 50, cancellation);
        wrongGrant.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.NotFound);
        transport.AboutReads.ShouldBe(1);

        transport.AccountPermissionId = "different-person";
        var wrongAccount = await storage.ReadChangesPageAsync(grant, start, 50, cancellation);
        wrongAccount.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.NotFound);
        transport.AboutReads.ShouldBe(2);
        transport.FeedTokens.ShouldBe(new string?[] { null });
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "", HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest, "", HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.OK, """{"nextPageToken":"a","newStartPageToken":"b","changes":[]}""", HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.OK, """{"nextPageToken":"start+opaque/position=","changes":[]}""", HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.OK, """{"changes":[]}""", HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.OK, """{"newStartPageToken":"b","changes":[{"changeType":"file","fileId":"one","file":{"id":"another","version":"2"}}]}""",
        HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.OK, """{"newStartPageToken":"b","changes":[{"changeType":"file","fileId":"one","file":{"id":"one"}}]}""",
        HttpStatusCode.BadGateway)]
    public async Task DeniedOrInvalidGooglePageDoesNotAdvanceThePositionAsync(
        HttpStatusCode providerStatus, string body, HttpStatusCode expectedStatus)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new ChangesTransport { PageResponse = (providerStatus, body) };
        using var storage = GoogleDriveStorage.FromTransport(transport, supportsAllDrives: true);
        var opened = await storage.GetChangesCursorAsync(grant, cancellation);
        opened.IsSuccess.ShouldBeTrue();
        var start = opened.Value;

        var denied = await storage.ReadChangesPageAsync(grant, start, 50, cancellation);
        denied.IsFailed.ShouldBeTrue();
        denied.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)expectedStatus);

        transport.PageResponse = null;
        var retried = await storage.ReadChangesPageAsync(grant, start, 50, cancellation);
        retried.IsSuccess.ShouldBeTrue();
        retried.Value.Continuation.ShouldNotBeNull().PageToken.ShouldBe("next+opaque/position=");
        transport.FeedTokens.ShouldBe(new string?[] { null, "start+opaque/position=", "start+opaque/position=" });
    }

    [Fact]
    public async Task InvalidLocalPositionsAreRejectedBeforeGoogleReadsAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new ChangesTransport();
        using var storage = GoogleDriveStorage.FromTransport(transport, supportsAllDrives: true);

        var missingGrant = await storage.GetChangesCursorAsync(Guid.Empty, cancellation);
        missingGrant.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.BadRequest);
        transport.AboutReads.ShouldBe(0);
        transport.FeedTokens.ShouldBeEmpty();

        var opened = await storage.GetChangesCursorAsync(grant, cancellation);
        opened.IsSuccess.ShouldBeTrue();
        var cursor = opened.Value;
        var malformedToken = await storage.ReadChangesPageAsync(grant, cursor with { PageToken = "" }, 50, cancellation);
        malformedToken.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.BadRequest);
        var invalidPageSize = await storage.ReadChangesPageAsync(grant, cursor, 0, cancellation);
        invalidPageSize.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.BadRequest);
        var wrongDriveVisibility = await storage.ReadChangesPageAsync(grant,
            cursor with { IncludesSharedDriveItems = false }, 50, cancellation);
        wrongDriveVisibility.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.NotFound);
        transport.AboutReads.ShouldBe(1);
        transport.FeedTokens.ShouldBe(new string?[] { null });

        var accepted = await storage.ReadChangesPageAsync(grant, cursor, 50, cancellation);
        accepted.IsSuccess.ShouldBeTrue();
        accepted.Value.Continuation.ShouldNotBeNull().PageToken.ShouldBe("next+opaque/position=");
        transport.FeedTokens.ShouldBe(new string?[] { null, "start+opaque/position=" });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IncompleteGoogleStartEvidenceDoesNotIssueAPositionAsync(bool accountMissing)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new ChangesTransport
        {
            AccountPermissionId = accountMissing ? "" : "authorized-person",
            StartBody = "{}"
        };
        using var storage = GoogleDriveStorage.FromTransport(transport, supportsAllDrives: true);

        var rejected = await storage.GetChangesCursorAsync(grant, cancellation);
        rejected.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.BadGateway);
        transport.AboutReads.ShouldBe(1);
        transport.FeedTokens.Count.ShouldBe(accountMissing ? 0 : 1);

        transport.AccountPermissionId = "authorized-person";
        transport.StartBody = null;
        var recovered = await storage.GetChangesCursorAsync(grant, cancellation);
        recovered.IsSuccess.ShouldBeTrue();
        recovered.Value.ShouldBe(new GoogleDriveChangesCursor(grant, "authorized-person", true, "start+opaque/position="));
    }

    [Fact]
    public async Task InterruptedGoogleAccountReadLeavesTheCheckpointReusableAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new ChangesTransport();
        using var storage = GoogleDriveStorage.FromTransport(transport, supportsAllDrives: true);
        var opened = await storage.GetChangesCursorAsync(grant, cancellation);
        opened.IsSuccess.ShouldBeTrue();

        transport.AccountReadInterrupted = true;
        var denied = await storage.ReadChangesPageAsync(grant, opened.Value, 50, cancellation);
        denied.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.BadGateway);
        transport.FeedTokens.ShouldBe(new string?[] { null });

        transport.AccountReadInterrupted = false;
        var retried = await storage.ReadChangesPageAsync(grant, opened.Value, 50, cancellation);
        retried.IsSuccess.ShouldBeTrue();
        retried.Value.Continuation.ShouldNotBeNull().PageToken.ShouldBe("next+opaque/position=");
        transport.FeedTokens.ShouldBe(new string?[] { null, "start+opaque/position=" });
    }

    private sealed class ChangesTransport : HttpMessageHandler
    {
        public string AccountPermissionId { get; set; } = "authorized-person";
        public string? StartBody { get; set; }
        public bool AccountReadInterrupted { get; set; }
        public List<string?> FeedTokens { get; } = [];
        public int AboutReads { get; private set; }
        public (HttpStatusCode Status, string Body)? PageResponse { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            request.Method.ShouldBe(HttpMethod.Get);
            var target = request.RequestUri.ShouldNotBeNull();
            target.Host.ShouldBe("www.googleapis.com");
            request.Headers.CacheControl.ShouldNotBeNull().NoCache.ShouldBeTrue();
            if (target.AbsolutePath == "/drive/v3/about")
            {
                Uri.UnescapeDataString(target.Query).ShouldContain("fields=user(permissionId)");
                AboutReads++;
                if (AccountReadInterrupted)
                {
                    throw new HttpRequestException("The account transport was interrupted.");
                }
                return Task.FromResult(Json(HttpStatusCode.OK, $$$"""{"user":{"permissionId":"{{{AccountPermissionId}}}"}}"""));
            }

            var query = Uri.UnescapeDataString(target.Query);
            query.ShouldContain("supportsAllDrives=true");
            if (target.AbsolutePath == "/drive/v3/changes/startPageToken")
            {
                FeedTokens.Add(null);
                return Task.FromResult(Json(HttpStatusCode.OK,
                    StartBody ?? """{"startPageToken":"start+opaque/position="}"""));
            }

            target.AbsolutePath.ShouldBe("/drive/v3/changes");
            query.ShouldContain("includeItemsFromAllDrives=true");
            query.ShouldContain("includeCorpusRemovals=true");
            query.ShouldContain("pageSize=50");
            const string pageTokenParameter = "pageToken=";
            const string includeRemovedParameter = "includeRemoved=";
            var parameters = target.Query.TrimStart('?').Split('&');
            // The Google discovery contract enables removals when this parameter is absent.
            var removalParameter = Array.Find(parameters,
                value => value.StartsWith(includeRemovedParameter, StringComparison.Ordinal));
            (removalParameter ?? "includeRemoved=true").ShouldBe("includeRemoved=true");
            var tokenParameter = Array.Find(parameters,
                value => value.StartsWith(pageTokenParameter, StringComparison.Ordinal)).ShouldNotBeNull();
            var pageToken = Uri.UnescapeDataString(tokenParameter[pageTokenParameter.Length..]);
            FeedTokens.Add(pageToken);
            if (PageResponse is { } response)
            {
                return Task.FromResult(Json(response.Status, response.Body));
            }

            return Task.FromResult(pageToken switch
            {
                "start+opaque/position=" => Json(HttpStatusCode.OK, """{"nextPageToken":"next+opaque/position=","changes":[]}"""),
                "next+opaque/position=" => Json(HttpStatusCode.OK, """
                    {"newStartPageToken":"terminal+opaque/position=","changes":[
                       {"changeType":"file","fileId":"paper_123","file":{"id":"paper_123","version":"8"}},
                       {"changeType":"file","fileId":"removed_1","removed":true},
                       {"changeType":"file","fileId":"trashed_1","file":{"id":"trashed_1","version":"9","trashed":true}},
                       {"changeType":"drive","removed":true}]}
                    """),
                _ => throw new InvalidOperationException("Unexpected Google Drive position.")
            });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
