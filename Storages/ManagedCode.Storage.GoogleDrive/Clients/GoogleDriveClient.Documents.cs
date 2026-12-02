using System;
using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Drive.v3;
using Google.Apis.Http;
using Google.Apis.Services;

namespace ManagedCode.Storage.GoogleDrive.Clients;

public partial class GoogleDriveClient
{
    private const string DocumentMimeType = "application/vnd.google-apps.document";
    private const string PlainTextMimeType = "text/plain";
    private const string DocumentFields = "id,name,version,mimeType,trashed,capabilities(canCopy,canDownload)";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static GoogleDriveClient WithTransport(HttpMessageHandler transport) => new(new DriveService(new BaseClientService.Initializer
    {
        ApplicationName = "ManagedCode.Storage",
        GZipEnabled = false,
        HttpClientFactory = new HttpClientFromMessageHandlerFactory(_ =>
            new HttpClientFromMessageHandlerFactory.ConfiguredHttpMessageHandler(transport, false, false))
    }), ownsService: true);

    internal async Task<GoogleDriveDocumentSnapshot?> ReadDocumentAsync(GoogleDriveDocumentRead request,
        bool supportsAllDrives, CancellationToken cancellationToken)
    {
        var before = await ReadAuthorizedDocumentAsync(request.FileId, request.ExpectedVersion, supportsAllDrives, cancellationToken).ConfigureAwait(false);
        if (before is null || !request.IncludeText)
        {
            return before;
        }

        var export = _driveService.Files.Export(request.FileId, PlainTextMimeType);
        using var exportRequest = export.CreateRequest();
        using var exportResponse = await _driveService.HttpClient.SendAsync(exportRequest, HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        exportResponse.EnsureSuccessStatusCode();
        await using var stream = await exportResponse.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var text = await ReadExportAsync(stream, request.MaximumUtf8Bytes, cancellationToken).ConfigureAwait(false);

        var after = await ReadAuthorizedDocumentAsync(request.FileId, before.Version, supportsAllDrives, cancellationToken).ConfigureAwait(false);
        return after is null ? null : after with { Text = text };
    }

    private async Task<GoogleDriveDocumentSnapshot?> ReadAuthorizedDocumentAsync(string fileId, long? expectedVersion,
        bool supportsAllDrives, CancellationToken cancellationToken)
    {
        var query = _driveService.Files.Get(fileId);
        query.Fields = DocumentFields;
        query.SupportsAllDrives = supportsAllDrives;
        var file = await query.ExecuteAsync(cancellationToken).ConfigureAwait(false);
        return file is
        {
            Trashed: false, MimeType: DocumentMimeType, Version: > 0,
            Capabilities: { CanDownload: true, CanCopy: true }
        } &&
            file.Id == fileId && !string.IsNullOrWhiteSpace(file.Name) &&
            (expectedVersion is null || file.Version == expectedVersion)
            ? new GoogleDriveDocumentSnapshot(fileId, file.Version.Value, file.Name, null)
            : null;
    }

    private static async Task<string> ReadExportAsync(Stream source, int maximumBytes, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(maximumBytes + 1);
        try
        {
            var read = await source.ReadAtLeastAsync(buffer.AsMemory(0, maximumBytes + 1), maximumBytes + 1,
                false, cancellationToken).ConfigureAwait(false);
            if (read > maximumBytes)
            {
                throw new InvalidDataException("The Google document export exceeds the requested byte budget.");
            }
            return StrictUtf8.GetString(buffer, 0, read);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
