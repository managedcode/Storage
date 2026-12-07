using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using ManagedCode.Storage.Core;
using ManagedCode.Storage.Core.Models;
using ManagedCode.Storage.Server.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Shouldly;
using Xunit;

namespace ManagedCode.Storage.Tests.AspNetTests.Runtime;

public sealed class StorageContentDownloadRuntimeTests(StorageHttpRuntimeHost host) : IClassFixture<StorageHttpRuntimeHost>
{
    private static readonly byte[] Content = "0123456789"u8.ToArray();
    private const string Route = "/runtime/content-download";

    [Theory]
    [InlineData("Résumé.txt")]
    [InlineData("Résumé\t\r\n.txt")]
    public async Task PreparedFileUsesNativeRangesAndConditionalMetadata(string fileName)
    {
        var token = TestContext.Current.CancellationToken;
        var file = await SeedAsync(token);
        var address = QueryHelpers.AddQueryString($"{Route}/prepared/{file}", "fileName", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Range = new RangeHeaderValue(2, 5);
        using var ranged = await host.Client.SendAsync(request, token);
        ranged.StatusCode.ShouldBe(HttpStatusCode.PartialContent);
        ranged.Content.Headers.ContentRange!.ToString().ShouldBe("bytes 2-5/10");
        ranged.Content.Headers.ContentType!.MediaType.ShouldBe("text/plain");
        ranged.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");
        ranged.Content.Headers.ContentDisposition!.FileNameStar.ShouldBe(fileName);
        var header = ranged.Content.Headers.GetValues("Content-Disposition").Single();
        header.Contains('\r').ShouldBeFalse();
        header.Contains('\n').ShouldBeFalse();
        header.Contains('\t').ShouldBeFalse();
        ranged.Headers.GetValues("X-Content-Type-Options").ShouldContain("nosniff");
        (await ranged.Content.ReadAsByteArrayAsync(token)).ShouldBe(Content[2..6]);

        using var cached = new HttpRequestMessage(HttpMethod.Get, address);
        cached.Headers.IfNoneMatch.Add(ranged.Headers.ETag!);
        using var unchanged = await host.Client.SendAsync(cached, token);
        unchanged.StatusCode.ShouldBe(HttpStatusCode.NotModified);
        (await unchanged.Content.ReadAsByteArrayAsync(token)).ShouldBeEmpty();

        using var head = new HttpRequestMessage(HttpMethod.Head, address);
        using var metadata = await host.Client.SendAsync(head, token);
        metadata.StatusCode.ShouldBe(HttpStatusCode.OK);
        metadata.Content.Headers.ContentLength.ShouldBe(Content.LongLength);
        (await metadata.Content.ReadAsByteArrayAsync(token)).ShouldBeEmpty();
    }

    [Fact]
    public async Task GeneratedZipFinalizesThroughTheRealResponseWriter()
    {
        var token = TestContext.Current.CancellationToken;
        var file = await SeedAsync(token);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Route}/zip/{file}");
        request.Headers.Range = new RangeHeaderValue(0, 4);
        using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        response.Content.Headers.ContentRange.ShouldBeNull();
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        response.Content.Headers.ContentDisposition!.FileNameStar.ShouldBe("Téléchargement.zip");
        response.Headers.GetValues("X-Content-Type-Options").ShouldContain("nosniff");

        await using var download = await response.Content.ReadAsStreamAsync(token);
        using var zip = await ZipArchive.CreateAsync(download, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: null, cancellationToken: token);
        zip.Entries.Count.ShouldBe(1);
        var entry = zip.Entries[0];
        entry.FullName.ShouldBe("entries/content.txt");
        await using var input = entry.Open();
        var bytes = new byte[Content.Length];
        await input.ReadExactlyAsync(bytes, token);
        bytes.ShouldBe(Content);
        (await input.ReadAsync(bytes.AsMemory(0, 1), token)).ShouldBe(0);
    }

    private async Task<string> SeedAsync(CancellationToken cancellationToken)
    {
        var name = Guid.NewGuid().ToString("N") + ".txt";
        using var input = new MemoryStream(Content);
        var created = await host.Storage.UploadAsync(input, new UploadOptions(name), cancellationToken);
        created.IsSuccess.ShouldBeTrue();
        return name;
    }
}

[ApiController]
[Route("runtime/content-download")]
public sealed class ContentDownloadRuntimeTestController(IStorage storage) : ControllerBase
{
    [HttpGet("prepared/{file}")]
    [HttpHead("prepared/{file}")]
    public async Task<IActionResult> DownloadPreparedAsync(string file, [FromQuery] string fileName, CancellationToken cancellationToken)
    {
        var opened = await storage.GetStreamAsync(file, cancellationToken);
        opened.ThrowIfFail();
        return new StorageContentDownloadResult(opened.Value.ShouldNotBeNull(), "text/plain", fileName, attachment: false,
            enableRanges: true, entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue("\"prepared\""));
    }

    [HttpGet("zip/{file}")]
    public IActionResult DownloadArchive(string file) =>
        new StorageContentDownloadResult((output, token) => WriteZipAsync(file, output, token),
            "application/zip", "Téléchargement.zip");

    private async Task WriteZipAsync(string file, Stream output, CancellationToken cancellationToken)
    {
        var opened = await storage.GetStreamAsync(file, cancellationToken);
        opened.ThrowIfFail();
        await using var source = opened.Value.ShouldNotBeNull();
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        await using var entry = zip.CreateEntry("entries/content.txt").Open();
        await source.CopyToAsync(entry, cancellationToken);
    }
}
