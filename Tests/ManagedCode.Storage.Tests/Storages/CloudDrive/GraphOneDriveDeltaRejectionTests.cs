using System;
using System.Net;
using System.Threading.Tasks;
using ManagedCode.Storage.OneDrive;
using Shouldly;
using Xunit;

namespace ManagedCode.Storage.Tests.Storages.CloudDrive;

public partial class GraphOneDriveClientTests
{
    [Fact]
    public async Task OneDriveDeltaRequiresTheRootAndValidGrantAndNativeIdentifiersAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var cursor = new OneDriveDeltaCursor(grant, "drive", "root", LatestPosition);
        var transport = new DeltaTransport();
        using var root = CreateDeltaStorage(transport);
        using var folder = CreateDeltaStorage(transport, "/scoped-folder");

        var start = await root.StartDeltaAsync(Guid.Empty, OneDriveDeltaStart.FromNow, cancellation);
        var unknownMode = await root.StartDeltaAsync(grant, (OneDriveDeltaStart)int.MaxValue, cancellation);
        var folderStart = await folder.StartDeltaAsync(grant, OneDriveDeltaStart.FullEnumeration, cancellation);
        var invalidGrant = await root.ReadDeltaPageAsync(Guid.Empty, cursor, cancellation);
        var invalidDrive = await root.ReadDeltaPageAsync(grant, cursor with { DriveId = "drive/other" }, cancellation);
        var invalidRoot = await root.ReadDeltaPageAsync(grant, cursor with { RootItemId = ".." }, cancellation);
        var folderRead = await folder.ReadDeltaPageAsync(grant, cursor, cancellation);
        foreach (var rejected in new[] { start, unknownMode, folderStart, invalidGrant, invalidDrive, invalidRoot, folderRead })
        {
            rejected.IsFailed.ShouldBeTrue();
            rejected.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.BadRequest);
        }

        transport.ScopeReads.ShouldBe(0);
        transport.DeltaRequests.ShouldBeEmpty();
        var accepted = await root.ReadDeltaPageAsync(grant, cursor, cancellation);
        accepted.IsSuccess.ShouldBeTrue();
        accepted.Value.Continuation.ShouldNotBeNull().ProviderLink.ShouldBe(EmptyContinuation);
        transport.DeltaRequests.ShouldBe(new[] { LatestPosition });
    }

    [Theory]
    [InlineData(null, "root", 1)]
    [InlineData("other-drive", "root", 1)]
    [InlineData("drive", null, 2)]
    public async Task OneDriveDeltaCannotStartWithoutTheCurrentDriveAndRootAsync(string? drive, string? root, int expectedScopeReads)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new DeltaTransport { CurrentDrive = drive, CurrentRoot = root };
        using var storage = CreateDeltaStorage(transport);

        var missing = await storage.StartDeltaAsync(grant, OneDriveDeltaStart.FromNow, cancellation);
        missing.IsFailed.ShouldBeTrue();
        missing.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.NotFound);
        transport.ScopeReads.ShouldBe(expectedScopeReads);
        transport.DeltaRequests.ShouldBeEmpty();

        transport.CurrentDrive = "drive";
        transport.CurrentRoot = "root";
        var restored = await storage.StartDeltaAsync(grant, OneDriveDeltaStart.FromNow, cancellation);
        restored.IsSuccess.ShouldBeTrue();
        restored.Value.Checkpoint.ShouldBe(new OneDriveDeltaCursor(grant, "drive", "root", LatestPosition));
        transport.DeltaRequests.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"value":[]}""")]
    [InlineData($$$"""{"@odata.deltaLink":"{{{LatestPosition}}}"}""")]
    [InlineData($$$"""{"value":[{"id":"old"}],"@odata.deltaLink":"{{{LatestPosition}}}"}""")]
    [InlineData($$$"""{"value":[],"@odata.nextLink":"{{{EmptyContinuation}}}","@odata.deltaLink":"{{{LatestPosition}}}"}""")]
    public async Task OneDriveDeltaCannotStartFromAnIncompleteLatestCheckpointAsync(string? response)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var transport = new DeltaTransport { LatestResponse = response, OmitLatestPage = response is null };
        using var storage = CreateDeltaStorage(transport);

        var rejected = await storage.StartDeltaAsync(grant, OneDriveDeltaStart.FromNow, cancellation);
        rejected.IsFailed.ShouldBeTrue();
        rejected.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.BadGateway);
        transport.DeltaRequests.Count.ShouldBe(1);
        var requested = transport.DeltaRequests[0];

        transport.LatestResponse = null;
        transport.OmitLatestPage = false;
        var retry = await storage.StartDeltaAsync(grant, OneDriveDeltaStart.FromNow, cancellation);
        retry.IsSuccess.ShouldBeTrue();
        retry.Value.Checkpoint.ShouldBe(new OneDriveDeltaCursor(grant, "drive", "root", LatestPosition));
        transport.DeltaRequests.ShouldBe(new[] { requested, requested });
    }

    [Theory]
    [InlineData($$$"""{"value":[{"id":"first"},{"file":{}}],"@odata.deltaLink":"{{{TerminalPosition}}}"}""")]
    [InlineData($$$"""{"@odata.deltaLink":"{{{TerminalPosition}}}"}""")]
    [InlineData("""{"value":[],"@odata.deltaLink":"https://other.invalid/v1.0/me/drive/root/delta?token=wrong"}""")]
    [InlineData($$$"""{"value":[],"@odata.nextLink":"{{{EmptyContinuation}}}","@odata.deltaLink":"{{{TerminalPosition}}}"}""")]
    public async Task OneDriveDeltaRejectsAnIncompletePageBeforePublishingChangesAsync(string response)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var grant = Guid.NewGuid();
        var cursor = new OneDriveDeltaCursor(grant, "drive", "root", LatestPosition);
        var transport = new DeltaTransport { CheckpointResponse = response };
        using var storage = CreateDeltaStorage(transport);

        var rejected = await storage.ReadDeltaPageAsync(grant, cursor, cancellation);
        rejected.IsFailed.ShouldBeTrue();
        rejected.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.BadGateway);

        transport.CheckpointResponse = $$$"""{"value":[{"id":"first"}],"@odata.deltaLink":"{{{TerminalPosition}}}"}""";
        var retry = await storage.ReadDeltaPageAsync(grant, cursor, cancellation);
        retry.IsSuccess.ShouldBeTrue();
        retry.Value.Items.ShouldBe(new[] { new OneDriveItemChange("first", null, false) });
        retry.Value.Checkpoint.ShouldBe(cursor with { ProviderLink = TerminalPosition });
        transport.DeltaRequests.ShouldBe(new[] { LatestPosition, LatestPosition });
    }
}
