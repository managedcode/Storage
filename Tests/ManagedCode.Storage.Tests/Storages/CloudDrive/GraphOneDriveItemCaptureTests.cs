using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using ManagedCode.Storage.OneDrive;
using Shouldly;
using Xunit;

namespace ManagedCode.Storage.Tests.Storages.CloudDrive;

public partial class GraphOneDriveClientTests
{
    [Fact]
    public async Task CaptureItemRevisionAsync_CapturesTheSelectedGraphRevisionForSubsequentVerification()
    {
        using var provider = new RevisionGraphHandler();
        using IOneDriveStorage storage = RevisionStorage(provider);
        var token = TestContext.Current.CancellationToken;

        var metadata = await storage.GetItemRevisionAsync(RevisionItemId, token);
        metadata.IsSuccess.ShouldBeTrue();
        provider.ContentRequests.ShouldBe(0);
        var revision = metadata.Value;
        var request = new OneDriveItemCapture(revision.DriveId, revision.ItemId, revision.ETag, revision.Length);

        var captured = await storage.CaptureItemRevisionAsync(request, token);

        captured.IsSuccess.ShouldBeTrue();
        captured.Value.Revision.ShouldBe(revision);
        captured.Value.Sha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(RevisionBody))));
        await using var capturedContent = captured.Value.Content;
        using var captureReader = new StreamReader(capturedContent, leaveOpen: true);
        (await captureReader.ReadToEndAsync(token)).ShouldBe(RevisionBody);
        provider.ContentRequests.ShouldBe(1);
        provider.MetadataRequests.ShouldBe(3);

        var read = await storage.ReadItemRevisionAsync(
            new OneDriveItemRead(revision.DriveId, revision.ItemId, revision.ETag, revision.Length, captured.Value.Sha256), token);

        read.IsSuccess.ShouldBeTrue();
        await using var verifiedContent = read.Value;
        using var verifiedReader = new StreamReader(verifiedContent, leaveOpen: true);
        (await verifiedReader.ReadToEndAsync(token)).ShouldBe(RevisionBody);
        provider.ContentRequests.ShouldBe(2);
        provider.MetadataRequests.ShouldBe(5);
    }

    [Theory]
    [InlineData(RevisionFailure.WrongDrive, HttpStatusCode.NotFound, 0)]
    [InlineData(RevisionFailure.OutsideRoot, HttpStatusCode.NotFound, 0)]
    [InlineData(RevisionFailure.WrongItem, HttpStatusCode.NotFound, 0)]
    [InlineData(RevisionFailure.StaleTag, HttpStatusCode.Conflict, 0)]
    [InlineData(RevisionFailure.ContentDenied, HttpStatusCode.NotFound, 1)]
    [InlineData(RevisionFailure.ChangedAfterContent, HttpStatusCode.Conflict, 1)]
    [InlineData(RevisionFailure.RevokedAfterContent, HttpStatusCode.NotFound, 1)]
    [InlineData(RevisionFailure.TooManyBytes, HttpStatusCode.Conflict, 1)]
    public async Task CaptureItemRevisionAsync_DoesNotReturnContentAfterScopeAuthorityOrRevisionFailure(
        RevisionFailure failure, HttpStatusCode expectedStatus, int contentRequests)
    {
        using var provider = new RevisionGraphHandler { Failure = failure };
        using IOneDriveStorage storage = RevisionStorage(provider);
        var request = new OneDriveItemCapture(
            failure == RevisionFailure.WrongDrive ? "other-drive" : RevisionDriveId, RevisionItemId,
            failure == RevisionFailure.StaleTag ? SecondTag : FirstTag, Encoding.UTF8.GetByteCount(RevisionBody));

        var capture = await storage.CaptureItemRevisionAsync(request, TestContext.Current.CancellationToken);

        capture.IsFailed.ShouldBeTrue();
        capture.Problem.StatusCode.ShouldBe((int)expectedStatus);
        provider.ContentRequests.ShouldBe(contentRequests);
    }

    [Fact]
    public async Task CaptureItemRevisionAsync_RejectsAnOversizeRevisionBeforeOpeningContent()
    {
        using var provider = new RevisionGraphHandler();
        using IOneDriveStorage storage = RevisionStorage(provider);
        var request = new OneDriveItemCapture(RevisionDriveId, RevisionItemId, FirstTag, Encoding.UTF8.GetByteCount(RevisionBody) - 1);

        var captured = await storage.CaptureItemRevisionAsync(request, TestContext.Current.CancellationToken);

        captured.IsFailed.ShouldBeTrue();
        captured.Problem.StatusCode.ShouldBe((int)HttpStatusCode.RequestEntityTooLarge);
        provider.MetadataRequests.ShouldBe(1);
        provider.ContentRequests.ShouldBe(0);
    }
}
