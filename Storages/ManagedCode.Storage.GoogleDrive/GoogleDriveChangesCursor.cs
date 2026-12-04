namespace ManagedCode.Storage.GoogleDrive;

/// <summary>A provider-issued position for one current grant and Google Drive account.</summary>
/// <remarks>Retain this cursor on the server. Treat the page token as opaque.</remarks>
public sealed record GoogleDriveChangesCursor(
    System.Guid GrantId, string AccountPermissionId, bool IncludesSharedDriveItems, string PageToken);
