namespace ManagedCode.Storage.OneDrive;

/// <summary>The current provider metadata for an exact OneDrive file.</summary>
public sealed record OneDriveItemRevision(string DriveId, string ItemId, string ETag, string Name, long Length, string? ContentType);

/// <summary>Identifies the permitted OneDrive item and the bytes expected from that revision.</summary>
public sealed record OneDriveItemRead(string DriveId, string ItemId, string ExpectedETag, long ExpectedLength, string ExpectedSha256);
