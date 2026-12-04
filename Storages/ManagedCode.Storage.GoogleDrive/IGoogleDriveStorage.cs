using System;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using ManagedCode.Storage.Core;
using ManagedCode.Storage.GoogleDrive.Clients;
using ManagedCode.Storage.GoogleDrive.Options;

namespace ManagedCode.Storage.GoogleDrive;

public interface IGoogleDriveStorage : IStorage<IGoogleDriveClient, GoogleDriveStorageOptions>
{
    Task<Result<GoogleDriveDocumentSnapshot>> ReadDocumentAsync(GoogleDriveDocumentRead request, CancellationToken cancellationToken = default);

    /// <summary>Starts observing new changes in the current account under an already-authorized Google Drive grant.</summary>
    Task<Result<GoogleDriveChangesCursor>> GetChangesCursorAsync(Guid currentGrantId, CancellationToken cancellationToken = default);

    /// <summary>Reads one scoped account change page using the current grant and an existing provider position.</summary>
    Task<Result<GoogleDriveChangesPage>> ReadChangesPageAsync(
        Guid currentGrantId, GoogleDriveChangesCursor cursor, int pageSize, CancellationToken cancellationToken = default);
}
