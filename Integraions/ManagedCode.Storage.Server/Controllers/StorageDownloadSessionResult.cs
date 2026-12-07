using System;
using System.Linq;
using System.Threading.Tasks;
using ManagedCode.Storage.Core.Primitives;
using ManagedCode.Storage.Server.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Headers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace ManagedCode.Storage.Server.Controllers;

/// <summary>Streams an authorized exact revision from a minimal API or MVC action.</summary>
public sealed class StorageDownloadSessionResult(
    StorageDownloadSession session, Func<StorageOperationException, IResult>? onReadFailure = null) : IResult, IActionResult
{
    private readonly StorageDownloadSession _session = session ?? throw new ArgumentNullException(nameof(session));

    public Task ExecuteResultAsync(ActionContext context) => ExecuteAsync(context.HttpContext);

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var request = httpContext.Request;
        var response = httpContext.Response;
        var headers = request.GetTypedHeaders();
        var precondition = PreconditionStatus(headers, HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method));
        var range = precondition is null && HttpMethods.IsGet(request.Method) ? SelectRange(headers) : null;
        var count = range?.From is { } start && range.To is { } end ? end - start + 1 : _session.Length;

        try
        {
            await using var content = await _session.OpenReadAsync(range?.From ?? 0, range?.From is not null ? count : null,
                httpContext.RequestAborted).ConfigureAwait(false);
            if (WriteHeaders(response, precondition, range, count) && !HttpMethods.IsHead(request.Method))
            {
                await StreamCopyOperation.CopyToAsync(content, response.Body, count, httpContext.RequestAborted)
                    .ConfigureAwait(false);
            }
        }
        catch (StorageOperationException error) when (!response.HasStarted &&
            (onReadFailure is not null || error.IsNotFound || error.StatusCode == StatusCodes.Status412PreconditionFailed))
        {
            ClearDownloadHeaders(response);
            if (onReadFailure is null)
                response.StatusCode = error.StatusCode;
            else
                await onReadFailure(error).ExecuteAsync(httpContext).ConfigureAwait(false);
        }
    }

    private int? PreconditionStatus(RequestHeaders headers, bool retrieval)
    {
        var match = headers.IfMatch;
        if (match.Count > 0 && !match.Any(tag => Matches(tag, strong: true)))
        {
            return StatusCodes.Status412PreconditionFailed;
        }

        if (!headers.IfNoneMatch.Any(tag => Matches(tag, strong: false)))
        {
            return null;
        }

        return retrieval ? StatusCodes.Status304NotModified : StatusCodes.Status412PreconditionFailed;
    }

    private bool Matches(EntityTagHeaderValue tag, bool strong) =>
        tag.Equals(EntityTagHeaderValue.Any) || tag.Compare(_session.EntityTag, strong);

    private ContentRangeHeaderValue? SelectRange(RequestHeaders headers)
    {
        var requested = headers.Range;
        if (!_session.EnableRanges || requested is null || requested.Ranges.Count != 1 ||
            !string.Equals(requested.Unit.Value, "bytes", StringComparison.OrdinalIgnoreCase) ||
            !SatisfiesIfRange(headers.IfRange))
        {
            return null;
        }

        var range = requested.Ranges.Single();
        var length = _session.Length;
        var start = range.From ?? length - Math.Min(range.To.GetValueOrDefault(), length);
        if (start >= length)
        {
            return new ContentRangeHeaderValue(length);
        }

        var end = range.From.HasValue ? Math.Min(range.To ?? length - 1, length - 1) : length - 1;
        return new ContentRangeHeaderValue(start, end, length);
    }

    private bool SatisfiesIfRange(RangeConditionHeaderValue? condition)
    {
        if (condition is null)
        {
            return true;
        }

        if (condition.EntityTag is { } tag)
        {
            return tag.Compare(_session.EntityTag, useStrongComparison: true);
        }

        return _session.LastModified is { } lastModified && condition.LastModified is { } requestedDate &&
               lastModified.ToUnixTimeSeconds() == requestedDate.ToUnixTimeSeconds();
    }

    private static void ClearDownloadHeaders(HttpResponse response)
    {
        response.Headers.Remove(HeaderNames.ETag);
        response.Headers.Remove(HeaderNames.LastModified);
        response.Headers.Remove(HeaderNames.AcceptRanges);
        response.Headers.Remove(HeaderNames.ContentRange);
        response.Headers.Remove(HeaderNames.ContentDisposition);
        response.ContentType = null;
        response.ContentLength = null;
    }

    private bool WriteHeaders(HttpResponse response, int? precondition, ContentRangeHeaderValue? range, long count)
    {
        if (precondition == StatusCodes.Status412PreconditionFailed)
        {
            response.StatusCode = precondition.Value;
            return false;
        }

        var headers = response.GetTypedHeaders();
        headers.ETag = _session.EntityTag;
        headers.LastModified = _session.LastModified;
        if (_session.EnableRanges)
        {
            response.Headers[HeaderNames.AcceptRanges] = "bytes";
        }

        if (precondition == StatusCodes.Status304NotModified)
        {
            response.StatusCode = precondition.Value;
            return false;
        }

        headers.ContentRange = range;
        if (range is { From: null })
        {
            response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            return false;
        }

        response.StatusCode = range is null ? StatusCodes.Status200OK : StatusCodes.Status206PartialContent;
        response.ContentType = _session.ContentType;
        response.ContentLength = count;
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        if (_session.FileName is { } fileName)
        {
            var disposition = new ContentDispositionHeaderValue(_session.Attachment ? "attachment" : "inline");
            disposition.SetHttpFileName(fileName);
            headers.ContentDisposition = disposition;
        }

        return true;
    }
}
