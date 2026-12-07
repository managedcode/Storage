using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Storage.Azure;
using ManagedCode.Storage.Core.Primitives;
using ManagedCode.Storage.Server.Controllers;
using ManagedCode.Storage.Server.Models;
using ManagedCode.Storage.Tests.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace ManagedCode.Storage.Tests.AspNetTests.Runtime;

[Collection(nameof(StorageTestApplication))]
public sealed class StorageDownloadSessionRuntimeTests(StorageTestApplication application)
{
    private static readonly byte[] Content = "0123456789"u8.ToArray();
    private const string MediaType = "application/pdf";

    [Theory]
    [InlineData("Résumé.pdf")]
    [InlineData("Résumé\t\r\n.pdf")]
    public async Task OpensExactRevisionAndReturnsMetadataForHeadAndDispositionForGet(string fileName)
    {
        var token = TestContext.Current.CancellationToken;
        var (id, info) = await SeedAsync(token);
        using var client = application.CreateClient();
        var address = Address(id, info, fileName: fileName);
        using var head = new HttpRequestMessage(HttpMethod.Head, address);
        head.Headers.Range = new RangeHeaderValue(2, 4);
        using var metadata = await client.SendAsync(head, token);
        metadata.StatusCode.ShouldBe(HttpStatusCode.OK);
        metadata.Content.Headers.ContentLength.ShouldBe(info.Length);
        metadata.Content.Headers.ContentRange.ShouldBeNull();
        metadata.Headers.ETag!.Tag.ShouldBe(info.ETag);
        (await metadata.Content.ReadAsByteArrayAsync(token)).ShouldBeEmpty();

        using var full = await client.GetAsync(address, token);
        full.StatusCode.ShouldBe(HttpStatusCode.OK);
        full.Content.Headers.ContentType!.MediaType.ShouldBe(MediaType);
        full.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("attachment");
        full.Content.Headers.ContentDisposition!.FileNameStar.ShouldBe(fileName);
        var header = full.Content.Headers.GetValues("Content-Disposition").Single();
        header.Contains('\r').ShouldBeFalse();
        header.Contains('\n').ShouldBeFalse();
        header.Contains('\t').ShouldBeFalse();
        (await full.Content.ReadAsByteArrayAsync(token)).ShouldBe(Content);

        using var inline = await client.GetAsync(Address(id, info, attachment: false), token);
        inline.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");
        (await inline.Content.ReadAsByteArrayAsync(token)).ShouldBe(Content);

        var session = new StorageDownloadSession(Storage, id.ToString("N"), info.ETag, info.Length, MediaType);
        await using var exact = await session.OpenReadAsync(token);
        using var captured = new MemoryStream();
        await exact.CopyToAsync(captured, token);
        captured.ToArray().ShouldBe(Content);
    }

    [Theory]
    [InlineData("bytes=2-5", 2, 5)]
    [InlineData("bytes=8-20", 8, 9)]
    [InlineData("bytes=6-", 6, 9)]
    [InlineData("bytes=-3", 7, 9)]
    [InlineData("bytes=-20", 0, 9)]
    public async Task BoundsNativeByteRangesToTheExactRevision(string range, int start, int end)
    {
        var token = TestContext.Current.CancellationToken;
        var (id, info) = await SeedAsync(token);
        using var client = application.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, Address(id, info));
        request.Headers.Range = RangeHeaderValue.Parse(range);
        request.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue(info.ETag));
        using var response = await client.SendAsync(request, token);
        response.StatusCode.ShouldBe(HttpStatusCode.PartialContent);
        response.Headers.AcceptRanges.ShouldContain("bytes");
        response.Headers.ETag!.Tag.ShouldBe(info.ETag);
        response.Content.Headers.ContentRange!.From.ShouldBe(start);
        response.Content.Headers.ContentRange!.To.ShouldBe(end);
        response.Content.Headers.ContentRange!.Length.ShouldBe(info.Length);
        response.Content.Headers.ContentLength.ShouldBe(end - start + 1);
        (await response.Content.ReadAsByteArrayAsync(token)).ShouldBe(Content[start..(end + 1)]);
    }

    [Fact]
    public async Task InvalidRangesAndStaleIfRangeHaveExplicitHttpOutcomes()
    {
        var token = TestContext.Current.CancellationToken;
        var (id, info) = await SeedAsync(token);
        using var client = application.CreateClient();
        var address = Address(id, info);
        using var unsatisfiable = new HttpRequestMessage(HttpMethod.Get, address);
        unsatisfiable.Headers.Range = new RangeHeaderValue(info.Length, null);
        using var missingRange = await client.SendAsync(unsatisfiable, token);
        missingRange.StatusCode.ShouldBe(HttpStatusCode.RequestedRangeNotSatisfiable);
        missingRange.Content.Headers.ContentRange!.Length.ShouldBe(info.Length);
        missingRange.Content.Headers.ContentRange!.From.ShouldBeNull();
        (await missingRange.Content.ReadAsByteArrayAsync(token)).ShouldBeEmpty();

        using var changedRange = new HttpRequestMessage(HttpMethod.Get, address);
        changedRange.Headers.Range = new RangeHeaderValue(3, 5);
        changedRange.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue("\"different\""));
        using var full = await client.SendAsync(changedRange, token);
        full.StatusCode.ShouldBe(HttpStatusCode.OK);
        full.Content.Headers.ContentRange.ShouldBeNull();
        (await full.Content.ReadAsByteArrayAsync(token)).ShouldBe(Content);

        using var cached = new HttpRequestMessage(HttpMethod.Get, address);
        cached.Headers.IfNoneMatch.ParseAdd(info.ETag);
        using var unchanged = await client.SendAsync(cached, token);
        unchanged.StatusCode.ShouldBe(HttpStatusCode.NotModified);
        (await unchanged.Content.ReadAsByteArrayAsync(token)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, "bytes=0-1,4-5")]
    [InlineData(true, "bytes=-")]
    [InlineData(false, "bytes=2-5")]
    public async Task UnsupportedOrDisabledRangeReturnsTheExactFullRepresentation(bool enableRanges, string header)
    {
        var token = TestContext.Current.CancellationToken;
        var (id, info) = await SeedAsync(token);
        using var client = application.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, Address(id, info, enableRanges: enableRanges));
        request.Headers.TryAddWithoutValidation("Range", header).ShouldBeTrue();
        using var response = await client.SendAsync(request, token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.AcceptRanges.Contains("bytes").ShouldBe(enableRanges);
        response.Content.Headers.ContentRange.ShouldBeNull();
        (await response.Content.ReadAsByteArrayAsync(token)).ShouldBe(Content);
    }

    [Fact]
    public async Task ReplacedOrMissingRevisionNeverReturnsCurrentBytesOrSuccessHeaders()
    {
        var token = TestContext.Current.CancellationToken;
        var (id, previous) = await SeedAsync(token);
        using var replacement = new MemoryStream("abcdefghij"u8.ToArray());
        var current = await Storage.WriteObjectAsync(id.ToString("N"), replacement,
            new StorageWriteOptions { IfMatch = previous.ETag, ContentType = MediaType }, token);
        current.ETag.ShouldNotBe(previous.ETag);

        using var client = application.CreateClient();
        var staleAddress = Address(id, previous);
        using var staleRange = new HttpRequestMessage(HttpMethod.Get, staleAddress);
        staleRange.Headers.Range = new RangeHeaderValue(1, 4);
        using var failedRange = await client.SendAsync(staleRange, token);
        await AssertEmptyFailureAsync(failedRange, HttpStatusCode.PreconditionFailed, token);
        using var staleHead = new HttpRequestMessage(HttpMethod.Head, staleAddress);
        using var failedHead = await client.SendAsync(staleHead, token);
        await AssertEmptyFailureAsync(failedHead, HttpStatusCode.PreconditionFailed, token);

        var missingId = Guid.NewGuid();
        (await Storage.ObjectExistsAsync(missingId.ToString("N"), token)).ShouldBeFalse();
        using var missing = await client.GetAsync(Address(missingId, previous, concealUnavailability: true), token);
        await AssertEmptyFailureAsync(missing, HttpStatusCode.NotFound, token);
        using var exact = await client.GetAsync(Address(id, current), token);
        exact.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await exact.Content.ReadAsByteArrayAsync(token)).ShouldBe("abcdefghij"u8.ToArray());
    }

    private IObjectStorage Storage => application.Services.GetRequiredService<IAzureStorage>().RequireObjectStorage();

    private async Task<(Guid Id, StorageObjectInfo Info)> SeedAsync(CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        await Storage.CreatePrivateContainerAsync(cancellationToken: cancellationToken);
        using var content = new MemoryStream(Content);
        var info = await Storage.WriteObjectAsync(id.ToString("N"), content, new StorageWriteOptions
        {
            IfAbsent = true,
            ContentType = MediaType
        }, cancellationToken);
        return (id, info);
    }

    private static string Address(Guid id, StorageObjectInfo info, bool attachment = true, bool enableRanges = true,
        bool concealUnavailability = false, string fileName = "Résumé.pdf") =>
        QueryHelpers.AddQueryString($"{ExactDownloadSessionTestController.RoutePath}/{id:D}", new Dictionary<string, string?>
        {
            ["etag"] = info.ETag,
            ["length"] = info.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["fileName"] = fileName,
            ["attachment"] = attachment ? "true" : "false",
            ["enableRanges"] = enableRanges ? "true" : "false",
            ["concealUnavailability"] = concealUnavailability ? "true" : "false"
        });

    private static async Task AssertEmptyFailureAsync(HttpResponseMessage response, HttpStatusCode status,
        CancellationToken cancellationToken)
    {
        response.StatusCode.ShouldBe(status);
        response.Headers.ETag.ShouldBeNull();
        response.Content.Headers.ContentRange.ShouldBeNull();
        (await response.Content.ReadAsByteArrayAsync(cancellationToken)).ShouldBeEmpty();
    }
}

[ApiController]
[Route(RoutePath)]
public sealed class ExactDownloadSessionTestController(IAzureStorage storage) : ControllerBase
{
    internal const string RoutePath = "/azure/exact-download-session";

    [HttpGet("{id:guid}")]
    [HttpHead("{id:guid}")]
    public IActionResult Read(Guid id, [FromQuery] string etag, [FromQuery] long length, [FromQuery] bool attachment,
        [FromQuery] bool enableRanges, [FromQuery] bool concealUnavailability, [FromQuery] string fileName) =>
        new StorageDownloadSessionResult(new StorageDownloadSession(storage.RequireObjectStorage(), id.ToString("N"),
            etag, length, "application/pdf", fileName, attachment, enableRanges),
            concealUnavailability ? static _ => Microsoft.AspNetCore.Http.Results.NotFound() : null);
}
