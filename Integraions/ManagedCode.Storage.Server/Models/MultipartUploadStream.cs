using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace ManagedCode.Storage.Server.Models;

internal sealed class MultipartUploadStream(Stream source, Func<CancellationToken, Task>? complete = null) : Stream
{
    private const string MalformedBody = "The multipart request body is malformed.";

    private bool _completed;

    public override bool CanRead => source.CanRead;
    public override bool CanSeek => source.CanSeek;
    public override bool CanWrite => source.CanWrite;
    public override long Length => source.Length;
    public override long Position
    {
        get => source.Position;
        set => source.Position = value;
    }

    public override void Flush() => source.Flush();

    public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);

    public override void SetLength(long value) => source.SetLength(value);

    public override void Write(byte[] buffer, int offset, int count) => source.Write(buffer, offset, count);

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (complete is not null)
            throw new NotSupportedException();

        try
        {
            return source.Read(buffer);
        }
        catch (Exception error) when (IsMalformed(error))
        {
            throw Malformed(error);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read;
        try
        {
            read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && IsMalformed(error))
        {
            throw Malformed(error);
        }

        if (read == 0 && !buffer.IsEmpty && !_completed && complete is not null)
        {
            await complete(cancellationToken).ConfigureAwait(false);
            _completed = true;
        }

        return read;
    }

    internal static bool IsMalformed(Exception error) =>
        error is InvalidDataException or IOException and not BadHttpRequestException;

    internal static BadHttpRequestException Malformed(Exception error) => new(MalformedBody, error);
}
