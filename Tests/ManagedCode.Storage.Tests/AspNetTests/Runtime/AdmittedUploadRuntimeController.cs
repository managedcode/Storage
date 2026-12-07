using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using ManagedCode.Storage.Core;
using ManagedCode.Storage.Core.Models;
using ManagedCode.Storage.Server.ChunkUpload;
using ManagedCode.Storage.Server.Controllers;
using ManagedCode.Storage.Server.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ManagedCode.Storage.Tests.AspNetTests.Runtime;

[Route("runtime/admitted-upload")]
public sealed class AdmittedUploadRuntimeController(IStorage storage, ChunkUploadService chunks) : ControllerBase
{
    [HttpPost("{name}")]
    public Task<Result<BlobMetadata>> UploadAsync(
        string name, [FromQuery] int length, [FromQuery] string sha256, CancellationToken token) =>
        new StorageUploadSession(length, sha256).ReceiveAsync(Request.Body,
            (content, cancellationToken) => NormalizeAndStoreAsync(name, content, cancellationToken), token);

    [HttpPost("multipart/{name}")]
    [DisableFormBinding]
    public async Task<IActionResult> MultipartAsync(string name, [FromQuery] int length, [FromQuery] string sha256, CancellationToken token)
    {
        try
        {
            var upload = await StorageMultipartUpload.ReadAsync<string>(Request, "metadata", "attachment", ReadMetadataAsync, length, token);
            if (upload.Metadata != name)
                return BadRequest();

            var received = await upload.ReceiveAsync(new StorageUploadSession(length, sha256),
                (content, cancellationToken) => NormalizeAndStoreAsync(name, content, cancellationToken), token);
            return Ok(received);
        }
        catch (BadHttpRequestException error)
        {
            return StatusCode(error.StatusCode, error.Message);
        }
    }

    private static async Task<string> ReadMetadataAsync(Stream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream, leaveOpen: true);
        return await reader.ReadToEndAsync(token);
    }

    [HttpPost("chunks/{uploadId}")]
    public Task<Result> AppendAsync(
        string uploadId, [FromQuery] int length, [FromForm(Name = "")] FileUploadPayload chunk, CancellationToken token) =>
        chunks.AppendAdmittedChunkAsync(uploadId, new StorageUploadSession(length), chunk, token);

    [HttpPost("chunks/{uploadId}/complete/{name}")]
    public Task<Result<StorageChunkUploadReceipt<BlobMetadata>>> CompleteAsync(
        string uploadId, string name, [FromQuery] int length, [FromQuery] string sha256, CancellationToken token) =>
        chunks.CompleteAdmittedAsync(uploadId, new StorageUploadSession(length, sha256),
            (content, cancellationToken) => NormalizeAndStoreAsync(name, content, cancellationToken), token);

    private async Task<Result<BlobMetadata>> NormalizeAndStoreAsync(string name, StorageUploadContent content, CancellationToken token)
    {
        using var reader = new StreamReader(content.Content, leaveOpen: true);
        var normalized = (await reader.ReadToEndAsync(token)).Trim().ToLowerInvariant();
        if (normalized.Length == 0)
            return Result<BlobMetadata>.Fail(HttpStatusCode.UnprocessableEntity, "Content must contain a word.");

        return await storage.UploadAsync(normalized, new UploadOptions(name), token);
    }
}
