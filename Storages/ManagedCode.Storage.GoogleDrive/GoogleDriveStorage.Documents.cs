using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google;
using ManagedCode.Communication;
using ManagedCode.Storage.GoogleDrive.Clients;
using ManagedCode.Storage.GoogleDrive.Options;

namespace ManagedCode.Storage.GoogleDrive;

public partial class GoogleDriveStorage
{
    private const int MaximumFileIdLength = 256;

    /// <summary>Creates a storage instance that owns the supplied non-shared HTTP handler.</summary>
    public static IGoogleDriveStorage FromTransport(HttpMessageHandler transport, bool supportsAllDrives = false)
    {
        ArgumentNullException.ThrowIfNull(transport);
        return new GoogleDriveStorage(new GoogleDriveStorageOptions
        {
            Client = GoogleDriveClient.WithTransport(transport),
            SupportsAllDrives = supportsAllDrives
        });
    }

    public async Task<Result<GoogleDriveDocumentSnapshot>> ReadDocumentAsync(
        GoogleDriveDocumentRead request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.FileId is not { Length: > 0 and <= MaximumFileIdLength } ||
            !request.FileId.All(static value => char.IsAsciiLetterOrDigit(value) || value is '-' or '_') ||
            request.ExpectedVersion is <= 0 ||
            request.MaximumUtf8Bytes is <= 0 or > GoogleDriveDocumentRead.MaximumExportUtf8Bytes)
        {
            return Result<GoogleDriveDocumentSnapshot>.FailBadRequest("The Google Drive document read is invalid.");
        }
        if (StorageClient is not GoogleDriveClient drive)
        {
            return Result<GoogleDriveDocumentSnapshot>.FailBadRequest("The configured Google Drive client cannot read native documents.");
        }

        try
        {
            var result = await drive.ReadDocumentAsync(request, StorageOptions.SupportsAllDrives, cancellationToken).ConfigureAwait(false);
            return result is null ? MissingDocument() : Result<GoogleDriveDocumentSnapshot>.Succeed(result);
        }
        catch (GoogleApiException error) when (IsMissing(error.HttpStatusCode))
        {
            return MissingDocument();
        }
        catch (HttpRequestException error) when (IsMissing(error.StatusCode))
        {
            return MissingDocument();
        }
        catch (InvalidDataException error)
        {
            return Result<GoogleDriveDocumentSnapshot>.Fail("Google Drive export exceeds the read limit", error.Message,
                HttpStatusCode.RequestEntityTooLarge);
        }
        catch (Exception error) when (error is GoogleApiException or HttpRequestException or IOException or DecoderFallbackException)
        {
            return Result<GoogleDriveDocumentSnapshot>.Fail(error);
        }
    }

    private static bool IsMissing(HttpStatusCode? status) =>
        status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;

    private static Result<GoogleDriveDocumentSnapshot> MissingDocument() =>
        Result<GoogleDriveDocumentSnapshot>.FailNotFound("The Google document and requested version are not available for export.");
}
