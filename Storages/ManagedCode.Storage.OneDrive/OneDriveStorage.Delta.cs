using System;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;

namespace ManagedCode.Storage.OneDrive;

public partial class OneDriveStorage
{
    public Task<Result<OneDriveDeltaPage>> StartDeltaAsync(
        Guid currentGrantId, OneDriveDeltaStart start, CancellationToken cancellationToken = default)
    {
        if (currentGrantId == Guid.Empty || start is not (OneDriveDeltaStart.FromNow or OneDriveDeltaStart.FullEnumeration) ||
            NormalizeRelativePath(StorageOptions.RootPath).Length != 0)
        {
            return Task.FromResult(Result<OneDriveDeltaPage>.FailBadRequest(
                "OneDrive delta requires a current delegated grant and a drive root."));
        }

        return ReadGraphAsync((client, drive, _) => client.StartDeltaAsync(drive, currentGrantId, start, cancellationToken),
            cancellationToken);
    }

    public Task<Result<OneDriveDeltaPage>> ReadDeltaPageAsync(
        Guid currentGrantId, OneDriveDeltaCursor cursor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        if (currentGrantId == Guid.Empty || !IsValidNativeIdentifier(cursor.DriveId) ||
            !IsValidNativeIdentifier(cursor.RootItemId) || NormalizeRelativePath(StorageOptions.RootPath).Length != 0)
        {
            return Task.FromResult(Result<OneDriveDeltaPage>.FailBadRequest("The OneDrive delta request is invalid."));
        }

        if (cursor.GrantId != currentGrantId)
        {
            return Task.FromResult(Result<OneDriveDeltaPage>.FailNotFound("The OneDrive delta cursor is unavailable."));
        }

        return ReadGraphAsync((client, drive, _) => client.ReadDeltaPageAsync(drive, cursor, cancellationToken),
            cancellationToken);
    }
}
