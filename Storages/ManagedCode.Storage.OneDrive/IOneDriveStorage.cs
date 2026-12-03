using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using ManagedCode.Storage.Core;
using ManagedCode.Storage.OneDrive.Clients;
using ManagedCode.Storage.OneDrive.Options;

namespace ManagedCode.Storage.OneDrive;

public interface IOneDriveStorage : IStorage<IOneDriveClient, OneDriveStorageOptions>
{
    /// <summary>Reads the current metadata of one file in the configured drive and root.</summary>
    Task<Result<OneDriveItemRevision>> GetItemRevisionAsync(string itemId, CancellationToken cancellationToken = default);

    /// <summary>Captures the selected revision within a byte limit and computes its SHA-256.</summary>
    /// <remarks>The caller must dispose the returned snapshot content.</remarks>
    Task<Result<OneDriveItemSnapshot>> CaptureItemRevisionAsync(OneDriveItemCapture request, CancellationToken cancellationToken = default);

    /// <summary>Reads verified bytes of one file using a previously observed drive, item and revision.</summary>
    /// <remarks>The returned stream belongs to the caller.</remarks>
    Task<Result<Stream>> ReadItemRevisionAsync(OneDriveItemRead request, CancellationToken cancellationToken = default);
}
