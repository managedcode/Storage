using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using ManagedCode.Storage.Core.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace ManagedCode.Storage.Server.Models;

/// <summary>Reads one application metadata field followed by one file from a multipart upload.</summary>
public sealed class StorageMultipartUpload<TMetadata>
{
    private const string ExtraSection = "The multipart request must contain only metadata and one file.";
    private const string AlreadyReceived = "This multipart request has already been received.";

    private readonly MultipartReader _reader;
    private readonly Stream _content;
    private readonly long? _expectedLength;
    private int _received;

    internal StorageMultipartUpload(MultipartReader reader, Stream content, long? expectedLength,
        TMetadata metadata, string fileName, string? contentType)
    {
        _reader = reader;
        _content = content;
        _expectedLength = expectedLength;
        Metadata = metadata;
        FileName = fileName;
        ContentType = contentType;
    }

    /// <summary>Gets the metadata decoded by the application.</summary>
    public TMetadata Metadata { get; }

    /// <summary>Gets the declared file name. The application validates whether to admit it.</summary>
    public string FileName { get; }

    /// <summary>Gets the file's declared media type, when supplied.</summary>
    public string? ContentType { get; }

    /// <summary>Verifies the admitted content and end of the multipart body before invoking the application commit.</summary>
    /// <remarks>Each multipart request can be received once. The request owns its source stream.</remarks>
    public Task<Result<TReceipt>> ReceiveAsync<TReceipt>(
        StorageUploadSession session, Func<StorageUploadContent, CancellationToken, Task<Result<TReceipt>>> commit,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(commit);
        BeginReceive(session);

        return session.ReceiveAsync(_content, async (content, token) =>
        {
            await RequireEndAsync(token).ConfigureAwait(false);
            return await commit(content, token).ConfigureAwait(false);
        }, cancellationToken);
    }

    /// <summary>Stages an unchanged upload directly to object storage and commits it only after the entire request is valid.</summary>
    public Task<VerifiedObjectUploadResult> WriteIfAbsentOrSameAsync(
        StorageUploadSession session, IObjectStorage storage, string path,
        StorageWriteOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        BeginReceive(session);

        var content = new MultipartUploadStream(_content, RequireEndAsync);
        return session.ExpectedSha256 is { } expectedSha256
            ? storage.WriteIfAbsentOrSameAsync(path, content, session.ContentLength, expectedSha256, options, cancellationToken)
            : storage.WriteIfAbsentOrSameAsync(path, content, session.ContentLength, options, cancellationToken);
    }

    private void BeginReceive(StorageUploadSession session)
    {
        if (_expectedLength is { } expectedLength && expectedLength != session.ContentLength)
            throw new BadHttpRequestException(StorageUploadSession.InvalidLength);
        if (Interlocked.Exchange(ref _received, 1) != 0)
            throw new InvalidOperationException(AlreadyReceived);
    }

    private async Task RequireEndAsync(CancellationToken cancellationToken)
    {
        if (await StorageMultipartUpload.ReadSectionAsync(_reader, cancellationToken).ConfigureAwait(false) is not null)
            throw new BadHttpRequestException(ExtraSection);
    }
}

/// <summary>Reads the multipart request framing and passes metadata decoding to the application.</summary>
public static class StorageMultipartUpload
{
    private const string MultipartMediaType = "multipart/form-data";
    private const string FormDisposition = "form-data";
    private const string MissingBoundary = "A multipart request with a valid boundary is required.";
    private const string InvalidMetadata = "The first multipart section must contain the requested metadata field.";
    private const string InvalidFile = "The second multipart section must contain the requested file field.";
    private const string RequestTooLarge = "The multipart request exceeds the admitted size.";
    private const int MultipartSectionCount = 2;
    private const int MultipartBoundaryOverheadCount = 4;

    /// <summary>Reads the application metadata and file headers without staging the file body.</summary>
    /// <param name="request">The HTTP request that owns the multipart body.</param>
    /// <param name="metadataField">The name required on the first, non-file part.</param>
    /// <param name="fileField">The name required on the second, file part.</param>
    /// <param name="readMetadata">The application decoder for the metadata body.</param>
    /// <param name="expectedLength">The exact admitted file length, if known before decoding the metadata.</param>
    /// <param name="cancellationToken">The cancellation token for reading this request.</param>
    public static async Task<StorageMultipartUpload<TMetadata>> ReadAsync<TMetadata>(
        HttpRequest request, string metadataField, string fileField,
        Func<Stream, CancellationToken, Task<TMetadata>> readMetadata,
        long? expectedLength = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadataField);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileField);
        ArgumentNullException.ThrowIfNull(readMetadata);

        var options = request.HttpContext.RequestServices.GetRequiredService<IOptions<FormOptions>>().Value;
        var boundary = ReadBoundary(request, options.MultipartBoundaryLengthLimit);
        ApplyRequestBound(request, options, expectedLength);
        var reader = new MultipartReader(boundary, request.Body)
        {
            HeadersCountLimit = options.MultipartHeadersCountLimit,
            HeadersLengthLimit = options.MultipartHeadersLengthLimit,
            BodyLengthLimit = options.ValueLengthLimit
        };
        var metadata = await ReadSectionAsync(reader, cancellationToken).ConfigureAwait(false);
        if (metadata is null || !TryReadDisposition(metadata, metadataField, out var metadataDisposition) ||
            ReadFileName(metadataDisposition).HasValue)
        {
            throw new BadHttpRequestException(InvalidMetadata);
        }

        var decoded = await readMetadata(new MultipartUploadStream(metadata.Body), cancellationToken).ConfigureAwait(false);
        reader.BodyLengthLimit = null;
        var file = await ReadSectionAsync(reader, cancellationToken).ConfigureAwait(false);
        if (file is null || !TryReadDisposition(file, fileField, out var disposition) ||
            ReadFileName(disposition).Value is not { } name || string.IsNullOrWhiteSpace(name) ||
            !string.IsNullOrEmpty(file.ContentType) && !MediaTypeHeaderValue.TryParse(file.ContentType, out _))
        {
            throw new BadHttpRequestException(InvalidFile);
        }

        return new StorageMultipartUpload<TMetadata>(reader, new MultipartUploadStream(file.Body), expectedLength,
            decoded, name, file.ContentType);
    }

    private static string ReadBoundary(HttpRequest request, int maximumLength)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
            !string.Equals(mediaType.MediaType.Value, MultipartMediaType, StringComparison.OrdinalIgnoreCase) ||
            HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value is not { Length: > 0 } boundary ||
            boundary.Length > maximumLength)
        {
            throw new BadHttpRequestException(MissingBoundary);
        }

        return boundary;
    }

    private static void ApplyRequestBound(HttpRequest request, FormOptions options, long? expectedLength)
    {
        if (expectedLength is not { } fileLength)
            return;

        ArgumentOutOfRangeException.ThrowIfNegative(fileLength, nameof(expectedLength));
        var overhead = (long)options.ValueLengthLimit +
            (long)MultipartSectionCount * options.MultipartHeadersLengthLimit +
            (long)MultipartBoundaryOverheadCount * options.MultipartBoundaryLengthLimit;
        var allowed = fileLength > long.MaxValue - overhead ? long.MaxValue : fileLength + overhead;
        var feature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (feature?.MaxRequestBodySize is { } hostLimit)
            allowed = Math.Min(allowed, hostLimit);
        if (request.ContentLength > allowed)
            throw new BadHttpRequestException(RequestTooLarge, StatusCodes.Status413PayloadTooLarge);
        if (feature is { IsReadOnly: false })
            feature.MaxRequestBodySize = allowed;
    }

    private static bool TryReadDisposition(MultipartSection section, string field, out ContentDispositionHeaderValue? disposition) =>
        ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out disposition) &&
        string.Equals(disposition.DispositionType.Value, FormDisposition, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(HeaderUtilities.RemoveQuotes(disposition.Name).Value, field, StringComparison.Ordinal);

    private static Microsoft.Extensions.Primitives.StringSegment ReadFileName(ContentDispositionHeaderValue? disposition) =>
        disposition is null ? default :
            HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName);

    internal static async Task<MultipartSection?> ReadSectionAsync(MultipartReader reader, CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadNextSectionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && MultipartUploadStream.IsMalformed(error))
        {
            throw MultipartUploadStream.Malformed(error);
        }
    }
}
