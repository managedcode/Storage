using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Storage.OneDrive;
using ManagedCode.Storage.OneDrive.Options;
using Shouldly;
using Xunit;

namespace ManagedCode.Storage.Tests.Storages.CloudDrive;

public partial class GraphOneDriveClientTests
{
    private const string RevisionItemId = "selected!42";
    private const string RevisionDriveId = "drive!19";
    private const string FirstTag = "\"{selected},1\"";
    private const string SecondTag = "\"{selected},2\"";
    private const string RevisionBody = "verified OneDrive content";
    private const string NativeFileName = "current.txt";
    private const string ConfiguredRoot = "Team files";

    [Fact]
    public async Task ReadItemRevisionAsync_ReturnsTheExactVerifiedGraphFile()
    {
        using var provider = new RevisionGraphHandler();
        using IOneDriveStorage storage = RevisionStorage(provider);
        var token = TestContext.Current.CancellationToken;

        var metadata = await storage.GetItemRevisionAsync(RevisionItemId, token);
        metadata.IsSuccess.ShouldBeTrue();
        metadata.Value.ShouldBe(new OneDriveItemRevision(RevisionDriveId, RevisionItemId, FirstTag, NativeFileName,
            Encoding.UTF8.GetByteCount(RevisionBody), "text/plain"));
        provider.ContentRequests.ShouldBe(0);

        var read = await storage.ReadItemRevisionAsync(PinnedRead(), token);
        read.IsSuccess.ShouldBeTrue();
        await using var snapshot = read.Value;
        using var reader = new StreamReader(snapshot, leaveOpen: true);
        (await reader.ReadToEndAsync(token)).ShouldBe(RevisionBody);
        provider.ContentRequests.ShouldBe(1);
        provider.MetadataRequests.ShouldBe(3);
    }

    [Theory]
    [InlineData(RevisionFailure.WrongDrive, HttpStatusCode.NotFound, 0)]
    [InlineData(RevisionFailure.StaleTag, HttpStatusCode.Conflict, 0)]
    [InlineData(RevisionFailure.DifferentLength, HttpStatusCode.Conflict, 0)]
    [InlineData(RevisionFailure.ContentDenied, HttpStatusCode.NotFound, 1)]
    [InlineData(RevisionFailure.ChangedAfterContent, HttpStatusCode.Conflict, 1)]
    [InlineData(RevisionFailure.RevokedAfterContent, HttpStatusCode.NotFound, 1)]
    [InlineData(RevisionFailure.DifferentDigest, HttpStatusCode.Conflict, 1)]
    [InlineData(RevisionFailure.TooManyBytes, HttpStatusCode.Conflict, 1)]
    public async Task ReadItemRevisionAsync_RejectsScopeAuthorizationAndRevisionFailures(
        RevisionFailure failure, HttpStatusCode expectedStatus, int contentRequests)
    {
        using var provider = new RevisionGraphHandler { Failure = failure };
        using IOneDriveStorage storage = RevisionStorage(provider);
        var request = failure switch
        {
            RevisionFailure.WrongDrive => PinnedRead() with { DriveId = "other-drive" },
            RevisionFailure.StaleTag => PinnedRead() with { ExpectedETag = SecondTag },
            RevisionFailure.DifferentLength => PinnedRead() with { ExpectedLength = 1 },
            RevisionFailure.DifferentDigest => PinnedRead() with { ExpectedSha256 = new string('0', 64) },
            _ => PinnedRead()
        };

        var read = await storage.ReadItemRevisionAsync(request, TestContext.Current.CancellationToken);

        read.IsFailed.ShouldBeTrue();
        read.Problem.StatusCode.ShouldBe((int)expectedStatus);
        provider.ContentRequests.ShouldBe(contentRequests);
    }

    [Theory]
    [InlineData(RevisionFailure.OutsideRoot)]
    [InlineData(RevisionFailure.WrongItem)]
    [InlineData(RevisionFailure.RemoteItem)]
    [InlineData(RevisionFailure.NoTag)]
    [InlineData(RevisionFailure.WrongParentDrive)]
    [InlineData(RevisionFailure.Malware)]
    public async Task GetItemRevisionAsync_DoesNotDiscloseAnIneligibleGraphItem(RevisionFailure failure)
    {
        using var provider = new RevisionGraphHandler { Failure = failure };
        using IOneDriveStorage storage = RevisionStorage(provider);
        var token = TestContext.Current.CancellationToken;

        var metadata = await storage.GetItemRevisionAsync(RevisionItemId, token);
        var read = await storage.ReadItemRevisionAsync(PinnedRead(), token);

        metadata.IsFailed.ShouldBeTrue();
        metadata.Problem.StatusCode.ShouldBe((int)HttpStatusCode.NotFound);
        read.IsFailed.ShouldBeTrue();
        read.Problem.StatusCode.ShouldBe((int)HttpStatusCode.NotFound);
        provider.ContentRequests.ShouldBe(0);
    }

    private static OneDriveStorage RevisionStorage(HttpMessageHandler handler) =>
        new(new OneDriveStorageOptions { DriveId = RevisionDriveId, RootPath = ConfiguredRoot, GraphClient = CreateGraphClient(handler) });

    private static OneDriveItemRead PinnedRead()
    {
        var bytes = Encoding.UTF8.GetBytes(RevisionBody);
        return new OneDriveItemRead(RevisionDriveId, RevisionItemId, FirstTag, bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)));
    }

    public enum RevisionFailure
    {
        None,
        WrongDrive,
        StaleTag,
        DifferentLength,
        ContentDenied,
        ChangedAfterContent,
        RevokedAfterContent,
        DifferentDigest,
        TooManyBytes,
        OutsideRoot,
        WrongItem,
        RemoteItem,
        NoTag,
        WrongParentDrive,
        Malware
    }

    private sealed class RevisionGraphHandler : HttpMessageHandler
    {
        private static readonly string ItemPath = $"/v1.0/drives/{RevisionDriveId}/items/{RevisionItemId}";

        public RevisionFailure Failure { get; init; }
        public int ContentRequests { get; private set; }
        public int MetadataRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri is { } address ? Uri.UnescapeDataString(address.AbsolutePath) : null;
            if (request.Method != HttpMethod.Get)
            {
                return Task.FromResult(Error(HttpStatusCode.MethodNotAllowed));
            }

            return Task.FromResult(path == ItemPath ? Metadata() : path == ItemPath + "/content"
                ? Content() : Error(HttpStatusCode.NotFound));
        }

        private HttpResponseMessage Metadata()
        {
            MetadataRequests++;
            if (Failure == RevisionFailure.RevokedAfterContent && ContentRequests > 0)
            {
                return Error(HttpStatusCode.Forbidden);
            }

            return Json(HttpStatusCode.OK, new
            {
                id = Failure == RevisionFailure.WrongItem ? "different-file" : RevisionItemId,
                eTag = Failure == RevisionFailure.NoTag ? null
                    : Failure == RevisionFailure.ChangedAfterContent && ContentRequests > 0 ? SecondTag : FirstTag,
                name = NativeFileName,
                size = Encoding.UTF8.GetByteCount(RevisionBody),
                file = new { mimeType = "text/plain" },
                remoteItem = Failure == RevisionFailure.RemoteItem ? new { id = "shared-file" } : null,
                malware = Failure == RevisionFailure.Malware ? new { description = "malware" } : null,
                parentReference = new
                {
                    driveId = Failure == RevisionFailure.WrongParentDrive ? "other-drive" : RevisionDriveId,
                    path = Failure == RevisionFailure.OutsideRoot ? "/drive/root:/Team%20files-overflow" : "/drive/root:/Team%20files/Library"
                }
            });
        }

        private HttpResponseMessage Content()
        {
            ContentRequests++;
            if (Failure == RevisionFailure.ContentDenied)
            {
                return Error(HttpStatusCode.Forbidden);
            }

            var bytes = Encoding.UTF8.GetBytes(Failure == RevisionFailure.TooManyBytes ? RevisionBody + "!" : RevisionBody);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(bytes)
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream") }
                }
            };
        }

        private static HttpResponseMessage Error(HttpStatusCode status) =>
            Json(status, new { error = new { code = status == HttpStatusCode.Forbidden ? "accessDenied" : "itemNotFound", message = "Unavailable" } });

        private static HttpResponseMessage Json(HttpStatusCode status, object payload) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
    }
}
