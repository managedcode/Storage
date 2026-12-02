using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Storage.GoogleDrive;
using Shouldly;
using Xunit;

namespace ManagedCode.Storage.Tests.Storages.CloudDrive;

public sealed class GoogleDriveDocumentReadTests
{
    private const string FileId = "selected_file-1";
    private const string Text = "A confidential plan and його точні байти.";

    [Theory]
    [InlineData(true, 7L, true)]
    [InlineData(false, 7L, false)]
    [InlineData(true, 8L, false)]
    public async Task ExportsOnlyTheSelectedVersionWhileCopyAndDownloadRemainAllowedAsync(
        bool mayDownloadAfterExport, long versionAfterExport, bool allowed)
    {
        var transport = new DocumentTransport(mayDownloadAfterExport, versionAfterExport);
        using var storage = GoogleDriveStorage.FromTransport(transport, supportsAllDrives: true);
        var result = await storage.ReadDocumentAsync(new GoogleDriveDocumentRead(FileId, 7, true, 256),
            TestContext.Current.CancellationToken);

        result.IsSuccess.ShouldBe(allowed);
        if (allowed)
        {
            result.Value.ShouldBe(new GoogleDriveDocumentSnapshot(FileId, 7, "Field guide", Text));
        }
        else
        {
            result.Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.NotFound);
        }
        transport.Operations.ShouldBe(new[] { "metadata", "export", "metadata" });
    }

    [Fact]
    public async Task AnUnexpectedVersionNeverDownloadsAndMetadataOnlyDoesNotExportAsync()
    {
        var transport = new DocumentTransport(true, 7);
        using var storage = GoogleDriveStorage.FromTransport(transport, supportsAllDrives: true);
        var denied = await storage.ReadDocumentAsync(new GoogleDriveDocumentRead(FileId, 6, true, 256),
            TestContext.Current.CancellationToken);
        denied.IsFailed.ShouldBeTrue();
        denied.Problem.StatusCode.ShouldBe((int)HttpStatusCode.NotFound);

        var metadata = await storage.ReadDocumentAsync(new GoogleDriveDocumentRead(FileId, null, false, 256),
            TestContext.Current.CancellationToken);
        metadata.IsSuccess.ShouldBeTrue();
        metadata.Value.ShouldBe(new GoogleDriveDocumentSnapshot(FileId, 7, "Field guide", null));
        transport.Operations.ShouldBe(new[] { "metadata", "metadata" });
    }

    [Fact]
    public async Task AnExportOutsideTheByteBudgetReturnsNoDocumentAsync()
    {
        var transport = new DocumentTransport(true, 7);
        using var storage = GoogleDriveStorage.FromTransport(transport, supportsAllDrives: true);
        var result = await storage.ReadDocumentAsync(new GoogleDriveDocumentRead(FileId, 7, true, Encoding.UTF8.GetByteCount(Text) - 1),
            TestContext.Current.CancellationToken);
        result.IsFailed.ShouldBeTrue();
        result.Problem.StatusCode.ShouldBe((int)HttpStatusCode.RequestEntityTooLarge);
        transport.Operations.ShouldBe(new[] { "metadata", "export" });
    }

    [Fact]
    public async Task DeniedExportDoesNotReturnTheProviderErrorBodyAsDocumentTextAsync()
    {
        var transport = new DocumentTransport(true, 7, HttpStatusCode.Forbidden);
        using var storage = GoogleDriveStorage.FromTransport(transport, supportsAllDrives: true);
        var result = await storage.ReadDocumentAsync(new GoogleDriveDocumentRead(FileId, 7, true, 256),
            TestContext.Current.CancellationToken);
        result.IsFailed.ShouldBeTrue();
        result.Problem.StatusCode.ShouldBe((int)HttpStatusCode.NotFound);
        transport.Operations.ShouldBe(new[] { "metadata", "export" });
    }

    private sealed class DocumentTransport(bool mayDownloadAfterExport, long versionAfterExport,
        HttpStatusCode exportStatus = HttpStatusCode.OK) : HttpMessageHandler
    {
        private bool _exported;
        public List<string> Operations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            request.Method.ShouldBe(HttpMethod.Get);
            var target = request.RequestUri.ShouldNotBeNull();
            target.Host.ShouldBe("www.googleapis.com");
            var path = "/drive/v3/files/" + FileId;
            if (target.AbsolutePath == path + "/export")
            {
                Uri.UnescapeDataString(target.Query).ShouldContain("mimeType=text/plain");
                _exported = true;
                Operations.Add("export");
                return Task.FromResult(new HttpResponseMessage(exportStatus) { Content = new StringContent(Text) });
            }

            target.AbsolutePath.ShouldBe(path);
            Uri.UnescapeDataString(target.Query).ShouldContain("supportsAllDrives=true");
            Uri.UnescapeDataString(target.Query).ShouldContain("capabilities(canCopy,canDownload)");
            Operations.Add("metadata");
            var metadata = JsonSerializer.Serialize(new
            {
                id = FileId,
                name = "Field guide",
                mimeType = "application/vnd.google-apps.document",
                trashed = false,
                version = _exported ? versionAfterExport : 7L,
                capabilities = new { canCopy = true, canDownload = !_exported || mayDownloadAfterExport }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(metadata, Encoding.UTF8, "application/json")
            });
        }
    }
}
