using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Storage.Azure;
using ManagedCode.Storage.Core.Primitives;
using ManagedCode.Storage.Server.Controllers;
using ManagedCode.Storage.Server.Models;
using ManagedCode.Storage.Tests.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace ManagedCode.Storage.Tests.AspNetTests.Runtime;

[Collection(nameof(StorageTestApplication))]
public sealed class ImmutableMultipartRuntimeTests(StorageTestApplication application)
{
    [Fact]
    public async Task ExtraSectionAndWrongDigestDoNotCommitAndIdenticalRetryReusesTheVersion()
    {
        var token = TestContext.Current.CancellationToken;
        var storage = application.Services.GetRequiredService<IAzureStorage>().RequireObjectStorage();
        await storage.CreatePrivateContainerAsync(cancellationToken: token);
        var id = Guid.NewGuid();
        var address = $"{ImmutableMultipartTestController.TransferPath}/{id:D}";
        var objectPath = id.ToString("N");
        var content = "accepted"u8.ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData(content));
        using var client = application.CreateClient();

        using var extra = CreatePayload(content, digest);
        extra.Add(new StringContent("unexpected"), "extra");
        using var rejected = await client.PostAsync(address, extra, token);
        rejected.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await storage.ObjectExistsAsync(objectPath, token)).ShouldBeFalse();

        using var different = CreatePayload("rejected"u8.ToArray(), digest);
        using var mismatch = await client.PostAsync(address, different, token);
        mismatch.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await storage.ObjectExistsAsync(objectPath, token)).ShouldBeFalse();

        using var valid = CreatePayload(content, digest);
        using var accepted = await client.PostAsync(address, valid, token);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync(token));
        var written = (await accepted.Content.ReadFromJsonAsync<VerifiedObjectUploadResult>(cancellationToken: token))!;
        written.ReusedExisting.ShouldBeFalse();
        written.Sha256.ShouldBe(digest);

        using var repeated = CreatePayload(content, digest);
        using var replayed = await client.PostAsync(address, repeated, token);
        replayed.StatusCode.ShouldBe(HttpStatusCode.OK);
        var reused = (await replayed.Content.ReadFromJsonAsync<VerifiedObjectUploadResult>(cancellationToken: token))!;
        reused.ReusedExisting.ShouldBeTrue();
        reused.Info.ETag.ShouldBe(written.Info.ETag);
        await using var exact = await storage.OpenObjectReadAsync(objectPath, new StorageReadOptions { IfMatch = written.Info.ETag }, token);
        using var bytes = new MemoryStream();
        await exact.CopyToAsync(bytes, token);
        bytes.ToArray().ShouldBe(content);
    }

    private static MultipartFormDataContent CreatePayload(byte[] content, string digest)
    {
        var multipart = new MultipartFormDataContent();
        multipart.Add(JsonContent.Create(new ImmutableMultipartMetadata(content.Length, digest)), "metadata");
        multipart.Add(new ByteArrayContent(content), "attachment", "content.txt");
        return multipart;
    }
}

public sealed record ImmutableMultipartMetadata(long Length, string Sha256);

[Route(TransferPath)]
public sealed class ImmutableMultipartTestController(IAzureStorage storage) : ControllerBase
{
    internal const string TransferPath = "/azure/immutable-multipart";

    [HttpPost("{id:guid}")]
    [DisableFormBinding]
    public async Task<IActionResult> WriteAsync(Guid id, CancellationToken token)
    {
        try
        {
            var upload = await StorageMultipartUpload.ReadAsync(Request, "metadata", "attachment", ReadMetadataAsync, cancellationToken: token);
            var receipt = await upload.WriteIfAbsentOrSameAsync(new StorageUploadSession(upload.Metadata.Length, upload.Metadata.Sha256),
                storage.RequireObjectStorage(), id.ToString("N"), cancellationToken: token);
            return Ok(receipt);
        }
        catch (BadHttpRequestException error)
        {
            return StatusCode(error.StatusCode, error.Message);
        }
        catch (StorageUploadDigestException)
        {
            return Conflict();
        }
    }

    private static async Task<ImmutableMultipartMetadata> ReadMetadataAsync(Stream stream, CancellationToken token) =>
        await System.Text.Json.JsonSerializer.DeserializeAsync<ImmutableMultipartMetadata>(stream,
            System.Text.Json.JsonSerializerOptions.Web, token) ?? throw new BadHttpRequestException("Metadata is missing.");
}
