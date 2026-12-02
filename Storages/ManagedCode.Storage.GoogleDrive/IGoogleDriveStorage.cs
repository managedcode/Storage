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
}
