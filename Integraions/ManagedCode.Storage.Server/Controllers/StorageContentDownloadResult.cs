using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace ManagedCode.Storage.Server.Controllers;

/// <summary>Delivers application-authorized prepared or generated content through ASP.NET.</summary>
public sealed class StorageContentDownloadResult : IResult, IActionResult
{
    private readonly Stream? _content;
    private readonly Func<Stream, CancellationToken, Task>? _generate;
    private readonly string _contentType;
    private readonly ContentDispositionHeaderValue? _disposition;
    private readonly bool _enableRanges;
    private readonly DateTimeOffset? _lastModified;
    private readonly EntityTagHeaderValue? _entityTag;

    /// <summary>Transfers ownership of the prepared stream to the HTTP result.</summary>
    public StorageContentDownloadResult(Stream content, string contentType, string? fileName = null,
        bool attachment = true, bool enableRanges = false, DateTimeOffset? lastModified = null,
        EntityTagHeaderValue? entityTag = null)
        : this(contentType, fileName, attachment, lastModified, entityTag)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (!content.CanRead)
        {
            throw new ArgumentException("Prepared download content must be readable.", nameof(content));
        }

        _content = content;
        _enableRanges = enableRanges;
    }

    /// <summary>Generates content into the response stream. ASP.NET owns the response stream.</summary>
    public StorageContentDownloadResult(Func<Stream, CancellationToken, Task> generate, string contentType,
        string? fileName = null, bool attachment = true, DateTimeOffset? lastModified = null,
        EntityTagHeaderValue? entityTag = null)
        : this(contentType, fileName, attachment, lastModified, entityTag)
    {
        _generate = generate ?? throw new ArgumentNullException(nameof(generate));
    }

    private StorageContentDownloadResult(string contentType, string? fileName, bool attachment,
        DateTimeOffset? lastModified, EntityTagHeaderValue? entityTag)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out _))
        {
            throw new ArgumentException("A valid download media type is required.", nameof(contentType));
        }

        _contentType = contentType;
        _disposition = CreateDisposition(fileName, attachment);
        _lastModified = lastModified;
        _entityTag = entityTag;
    }

    public Task ExecuteResultAsync(ActionContext context) => ExecuteAsync(context.HttpContext);

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        httpContext.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        if (_disposition is not null)
        {
            httpContext.Response.GetTypedHeaders().ContentDisposition = _disposition;
        }

        var result = _content is { } content
            ? Results.Stream(content, _contentType, lastModified: _lastModified, entityTag: _entityTag,
                enableRangeProcessing: _enableRanges && content.CanSeek)
            : Results.Stream(_ => WriteGeneratedContentAsync(httpContext), _contentType, lastModified: _lastModified,
                entityTag: _entityTag);
        return result.ExecuteAsync(httpContext);
    }

    private async Task WriteGeneratedContentAsync(HttpContext context)
    {
        await using var target = context.Response.BodyWriter.AsStream(leaveOpen: true);
        await _generate!(target, context.RequestAborted).ConfigureAwait(false);
    }

    private static ContentDispositionHeaderValue? CreateDisposition(string? fileName, bool attachment)
    {
        if (fileName is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(fileName) || fileName.AsSpan().ContainsAny('/', '\\', '\u007f') ||
            fileName.AsSpan().ContainsAnyInRange('\u0000', '\u001f'))
        {
            throw new ArgumentException("A download file name must be a single valid name.", nameof(fileName));
        }

        var disposition = new ContentDispositionHeaderValue(attachment ? "attachment" : "inline");
        disposition.SetHttpFileName(fileName);
        return disposition;
    }
}
