using System;
using System.Collections.Generic;
using System.IO;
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
    private const string ChildrenPath = "/v1.0/drives/drive/items/root/children";
    private const string ChildrenPageTwo = "https://graph.microsoft.com" + ChildrenPath + "?%24skiptoken=empty";
    private const string ChildrenPageThree = "https://graph.microsoft.com" + ChildrenPath + "?%24skiptoken=last";

    [Fact]
    public async Task OneDriveListKeepsItsFileProjectionAcrossEveryNativeChildPageAsync()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var transport = new ChildrenPagingTransport();
        using var storage = new OneDriveStorage(new OneDriveStorageOptions
        {
            GraphClient = CreateGraphClient(transport),
            DriveId = "drive"
        });
        var files = new List<string>();
        await foreach (var item in storage.GetBlobMetadataListAsync(cancellationToken: cancellation))
        {
            files.Add(item.FullName);
        }

        files.ShouldBe(new[] { "first.txt", "last.txt" });
        transport.ChildrenQueries.ShouldBe(new[] { "", "?%24skiptoken=empty", "?%24skiptoken=last" });
    }

    [Fact]
    public async Task ExistingOneDriveFolderOnLaterPageDoesNotRequireAnotherFolderAsync()
    {
        var transport = new ChildrenPagingTransport();
        var client = new GraphOneDriveClient(CreateGraphClient(transport));
        await client.EnsureRootAsync("drive", "saved", false, TestContext.Current.CancellationToken);

        transport.ChildrenQueries.ShouldBe(new[] { "", "?%24skiptoken=empty", "?%24skiptoken=last" });
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("/v1.0/drives/drive/items/root/children?%24skiptoken=relative", 1)]
    [InlineData("http://graph.microsoft.com/v1.0/drives/drive/items/root/children?%24skiptoken=insecure", 1)]
    [InlineData("https://graph.microsoft.com:444/v1.0/drives/drive/items/root/children?%24skiptoken=port", 1)]
    [InlineData("https://account@graph.microsoft.com/v1.0/drives/drive/items/root/children?%24skiptoken=identity", 1)]
    [InlineData("https://graph.microsoft.com/v1.0/drives/drive/items/root/children?%24skiptoken=fragment#part", 1)]
    [InlineData("https://other.invalid/v1.0/drives/drive/items/root/children?%24skiptoken=other", 1)]
    [InlineData("https://graph.microsoft.com/v1.0/drives/drive/items/other/children?%24skiptoken=other", 1)]
    [InlineData(ChildrenPageTwo, 2)]
    public async Task OneDriveListNeverFollowsForeignOrRepeatedChildLinksAsync(string next, int expectedRequests)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var transport = new ChildrenPagingTransport { RepeatedOrForeign = next };
        using var storage = new OneDriveStorage(new OneDriveStorageOptions
        {
            GraphClient = CreateGraphClient(transport),
            DriveId = "drive"
        });
        var files = new List<string>();
        await Should.ThrowAsync<InvalidDataException>(async () =>
        {
            await foreach (var item in storage.GetBlobMetadataListAsync(cancellationToken: cancellation))
            {
                files.Add(item.FullName);
            }
        });

        files.ShouldBe(new[] { "first.txt" });
        transport.ChildrenQueries.Count.ShouldBe(expectedRequests);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("", false)]
    [InlineData("?%24skiptoken=empty", true)]
    [InlineData("?%24skiptoken=empty", false)]
    public async Task OneDriveListFailsWhenAPageHasNoChildrenCollectionAsync(string invalidQuery, bool omitBody)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var transport = new ChildrenPagingTransport { InvalidPageQuery = invalidQuery, OmitInvalidPageBody = omitBody };
        using var storage = new OneDriveStorage(new OneDriveStorageOptions
        {
            GraphClient = CreateGraphClient(transport),
            DriveId = "drive"
        });
        var files = new List<string>();
        var missing = await Should.ThrowAsync<InvalidDataException>(ReadFilesAsync);
        missing.Message.ShouldBe("Microsoft Graph did not return a folder children collection.");
        files.ShouldBe(invalidQuery.Length == 0 ? Array.Empty<string>() : new[] { "first.txt" });
        transport.ChildrenQueries.ShouldBe(invalidQuery.Length == 0 ? new[] { "" } : new[] { "", invalidQuery });

        transport.InvalidPageQuery = null;
        transport.ChildrenQueries.Clear();
        files.Clear();
        await ReadFilesAsync();
        files.ShouldBe(new[] { "first.txt", "last.txt" });
        transport.ChildrenQueries.ShouldBe(new[] { "", "?%24skiptoken=empty", "?%24skiptoken=last" });

        async Task ReadFilesAsync()
        {
            await foreach (var item in storage.GetBlobMetadataListAsync(cancellationToken: cancellation))
            {
                files.Add(item.FullName);
            }
        }
    }

    private sealed class ChildrenPagingTransport : HttpMessageHandler
    {
        public string? RepeatedOrForeign { get; set; }
        public string? InvalidPageQuery { get; set; }
        public bool OmitInvalidPageBody { get; set; }
        public List<string> ChildrenQueries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            request.Method.ShouldBe(HttpMethod.Get);
            var target = request.RequestUri.ShouldNotBeNull();
            target.Host.ShouldBe("graph.microsoft.com");
            if (target.AbsolutePath == "/v1.0/drives/drive/root")
            {
                return Task.FromResult(Json("""{"id":"root","folder":{}}"""));
            }

            target.AbsolutePath.ShouldBe(ChildrenPath);
            ChildrenQueries.Add(target.Query);
            if (target.Query == InvalidPageQuery)
            {
                var next = target.Query.Length == 0 ? ChildrenPageTwo : ChildrenPageThree;
                return Task.FromResult(OmitInvalidPageBody
                    ? new HttpResponseMessage(HttpStatusCode.NoContent)
                    : Json($$$"""{"@odata.nextLink":"{{{next}}}"}"""));
            }

            return Task.FromResult(target.Query switch
            {
                "" => Json($$$"""
                    {"value":[{"id":"one","name":"first.txt","file":{"mimeType":"text/plain"}}],
                     "@odata.nextLink":"{{{RepeatedOrForeign ?? ChildrenPageTwo}}}"}
                    """),
                "?%24skiptoken=empty" => Json($$$"""{"value":[],"@odata.nextLink":"{{{RepeatedOrForeign ?? ChildrenPageThree}}}"}"""),
                "?%24skiptoken=last" => Json("""
                    {"value":[{"id":"last","name":"last.txt","file":{"mimeType":"text/plain"}},
                              {"id":"existing","name":"saved","folder":{}}]}
                    """),
                _ => throw new InvalidOperationException("Unexpected Microsoft Graph folder continuation.")
            });
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
