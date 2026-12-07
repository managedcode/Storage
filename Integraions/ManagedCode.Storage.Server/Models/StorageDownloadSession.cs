using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Storage.Core.Primitives;
using Microsoft.Net.Http.Headers;

namespace ManagedCode.Storage.Server.Models;

/// <summary>An application-authorized object revision and its presentation for this download.</summary>
public sealed class StorageDownloadSession
{
    private readonly IObjectStorage _storage;
    private readonly string _path;
    private readonly string _etag;

    public StorageDownloadSession(IObjectStorage storage, string path, string etag, long length, string contentType,
        string? fileName = null, bool attachment = true, bool enableRanges = true, DateTimeOffset? lastModified = null)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(etag);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (!MediaTypeHeaderValue.TryParse(contentType, out _))
        {
            throw new ArgumentException("A valid download media type is required.", nameof(contentType));
        }

        if (fileName is not null && (string.IsNullOrWhiteSpace(fileName) ||
                                     fileName.AsSpan().ContainsAny('/', '\\', '\u007f') ||
                                     fileName.AsSpan().ContainsAnyInRange('\u0000', '\u001f')))
        {
            throw new ArgumentException("A download file name must be a single valid name.", nameof(fileName));
        }

        _storage = storage;
        _path = path;
        _etag = etag;
        Length = length;
        ContentType = contentType;
        FileName = fileName;
        Attachment = attachment;
        EnableRanges = enableRanges;
        LastModified = lastModified;
        EntityTag = ParseStrongEntityTag(etag);
    }

    public long Length { get; }
    public string ContentType { get; }
    public string? FileName { get; }
    public bool Attachment { get; }
    public bool EnableRanges { get; }
    public DateTimeOffset? LastModified { get; }
    internal EntityTagHeaderValue EntityTag { get; }

    /// <summary>Opens the authorized full revision. The caller owns the returned stream.</summary>
    public Task<Stream> OpenReadAsync(CancellationToken cancellationToken = default) =>
        OpenReadAsync(0, null, cancellationToken);

    internal Task<Stream> OpenReadAsync(long offset, long? length, CancellationToken cancellationToken) =>
        _storage.OpenObjectReadAsync(_path, new StorageReadOptions { IfMatch = _etag, Offset = offset, Length = length },
            cancellationToken);

    private static EntityTagHeaderValue ParseStrongEntityTag(string etag)
    {
        if ((!EntityTagHeaderValue.TryParse(etag, out var value) &&
             !EntityTagHeaderValue.TryParse(string.Concat("\"", etag, "\""), out value)) ||
            value.IsWeak || value.Equals(EntityTagHeaderValue.Any))
        {
            throw new ArgumentException("A strong object version is required.", nameof(etag));
        }

        return value;
    }
}
