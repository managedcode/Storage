using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using ManagedCode.Storage.Core.Helpers;
using ManagedCode.Storage.Core.Models;
using ManagedCode.Storage.Server.Models;
using Shouldly;
using Xunit;

namespace ManagedCode.Storage.Tests.AspNetTests.Runtime;

public sealed class AdmittedUploadRuntimeTests(StorageHttpRuntimeHost host) : IClassFixture<StorageHttpRuntimeHost>
{
    private const string Root = "runtime/admitted-upload/";

    [Fact]
    public async Task SingleUpload_VerifiesBytesBeforeApplicationValidationAndPersistsOnlyNormalizedContent()
    {
        var token = TestContext.Current.CancellationToken;
        var name = NewId() + ".txt";
        var bytes = "  Verified Text  "u8.ToArray();
        var correct = ContentQuery(bytes, bytes.Length);
        var wrongHash = ContentQuery("  Rejected Text  "u8.ToArray(), bytes.Length);

        (await SendSingleAsync(name + wrongHash, bytes, token)).Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.Conflict);
        (await SendSingleAsync(name + ContentQuery(bytes, bytes.Length - 1), bytes, token)).Problem.ShouldNotBeNull().StatusCode
            .ShouldBe((int)HttpStatusCode.RequestEntityTooLarge);
        (await SendSingleAsync(name + ContentQuery(bytes, bytes.Length + 1), bytes, token)).Problem.ShouldNotBeNull().StatusCode
            .ShouldBe((int)HttpStatusCode.Conflict);
        var spaces = "   "u8.ToArray();
        (await SendSingleAsync(name + ContentQuery(spaces, spaces.Length), spaces, token)).Problem.ShouldNotBeNull().StatusCode
            .ShouldBe((int)HttpStatusCode.UnprocessableEntity);
        (await host.Storage.ExistsAsync(name, token)).Value.ShouldBeFalse();

        (await SendSingleAsync(name + correct, bytes, token)).IsSuccess.ShouldBeTrue();
        (await SendSingleAsync(name + wrongHash, bytes, token)).IsFailed.ShouldBeTrue();
        await AssertStoredAsync(name, "verified text", token);
    }

    [Fact]
    public async Task ChunkedUpload_BindsAdmissionAndRetriesCompletionWithoutCommittingRejectedBytes()
    {
        var token = TestContext.Current.CancellationToken;
        var uploadId = NewId();
        var name = NewId() + ".txt";
        var bytes = "  CHUNKED  "u8.ToArray();
        var query = ContentQuery(bytes, bytes.Length);
        var differentDigest = ContentQuery("not the same bytes"u8.ToArray(), bytes.Length);

        (await StageAsync(uploadId, NewId(), bytes.Length, bytes, token)).Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.BadRequest);
        (await CompleteAsync(uploadId, name, query, token)).IsFailed.ShouldBeTrue();
        (await StageAsync(uploadId, uploadId, bytes.Length, bytes, token)).IsSuccess.ShouldBeTrue();
        (await CompleteAsync(uploadId, name, differentDigest, token)).Problem.ShouldNotBeNull().StatusCode.ShouldBe((int)HttpStatusCode.Conflict);
        (await host.Storage.ExistsAsync(name, token)).Value.ShouldBeFalse();

        var accepted = await CompleteAsync(uploadId, name, query, token);
        accepted.IsSuccess.ShouldBeTrue();
        accepted.Value!.Checksum.ShouldBe(Crc32Helper.Calculate(bytes));
        await AssertStoredAsync(name, "chunked", token);

        (await CompleteAsync(uploadId, name, query, token)).IsFailed.ShouldBeTrue();
        await AssertStoredAsync(name, "chunked", token);
    }

    [Fact]
    public async Task MultipartUpload_RejectsWrongMetadataAndTrailingPartsBeforeCommit()
    {
        var token = TestContext.Current.CancellationToken;
        var name = NewId() + ".txt";
        var source = "    STORED FILE    "u8.ToArray();
        using (var foreign = await SendMultipartAsync(name, NewId(), source, false, token))
            foreign.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using (var trailing = await SendMultipartAsync(name, name, source, true, token))
            trailing.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await host.Storage.ExistsAsync(name, token)).Value.ShouldBeFalse();

        using var accepted = await SendMultipartAsync(name, name, source, false, token);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync(token));
        var receipt = await accepted.Content.ReadFromJsonAsync<Result<BlobMetadata>>(cancellationToken: token);
        receipt.IsSuccess.ShouldBeTrue();
        await AssertStoredAsync(name, "stored file", token);
    }

    private async Task<HttpResponseMessage> SendMultipartAsync(
        string name, string metadata, byte[] bytes, bool extraSection, CancellationToken token)
    {
        using var body = new MultipartFormDataContent();
        body.Add(new StringContent(metadata), "metadata");
        body.Add(new ByteArrayContent(bytes), "attachment", name);
        if (extraSection)
            body.Add(new StringContent("extra"), "unexpected");
        return await host.Client.PostAsync(Root + "multipart/" + name + ContentQuery(bytes, bytes.Length), body, token);
    }

    private async Task<Result<BlobMetadata>> SendSingleAsync(string path, byte[] bytes, CancellationToken token)
    {
        using var payload = new ByteArrayContent(bytes);
        using var response = await host.Client.PostAsync(Root + path, payload, token);
        return await response.Content.ReadFromJsonAsync<Result<BlobMetadata>>(cancellationToken: token);
    }

    private async Task<Result> StageAsync(
        string admittedId, string payloadId, int length, byte[] bytes, CancellationToken token)
    {
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new ByteArrayContent(bytes), "File", "content.txt");
        multipart.Add(new StringContent(payloadId), "Payload.UploadId");
        multipart.Add(new StringContent("content.txt"), "Payload.FileName");
        multipart.Add(new StringContent(length.ToString(CultureInfo.InvariantCulture)), "Payload.FileSize");
        multipart.Add(new StringContent("1"), "Payload.ChunkIndex");
        multipart.Add(new StringContent(length.ToString(CultureInfo.InvariantCulture)), "Payload.ChunkSize");
        multipart.Add(new StringContent("1"), "Payload.TotalChunks");
        using var response = await host.Client.PostAsync(
            Root + "chunks/" + admittedId + "?length=" + length.ToString(CultureInfo.InvariantCulture), multipart, token);
        return await response.Content.ReadFromJsonAsync<Result>(cancellationToken: token);
    }

    private async Task<Result<StorageChunkUploadReceipt<BlobMetadata>>> CompleteAsync(
        string uploadId, string name, string query, CancellationToken token)
    {
        using var response = await host.Client.PostAsync(Root + "chunks/" + uploadId + "/complete/" + name + query, null, token);
        return await response.Content.ReadFromJsonAsync<Result<StorageChunkUploadReceipt<BlobMetadata>>>(cancellationToken: token);
    }

    private async Task AssertStoredAsync(string name, string expected, CancellationToken token)
    {
        var stored = await host.Storage.DownloadAsync(name, token);
        stored.IsSuccess.ShouldBeTrue();
        await using var file = stored.Value.ShouldNotBeNull();
        (await file.ReadAllTextAsync(token)).ShouldBe(expected);
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    private static string ContentQuery(byte[] hashedBytes, int contentLength) =>
        "?length=" + contentLength.ToString(CultureInfo.InvariantCulture) + "&sha256=" +
        Convert.ToHexStringLower(SHA256.HashData(hashedBytes));
}
