using System.IO;

namespace ManagedCode.Storage.OneDrive;

/// <summary>The current provider metadata for an exact OneDrive file.</summary>
public sealed record OneDriveItemRevision(string DriveId, string ItemId, string ETag, string Name, long Length, string? ContentType);

/// <summary>Identifies the permitted OneDrive item and the bytes expected from that revision.</summary>
public sealed record OneDriveItemRead(string DriveId, string ItemId, string ExpectedETag, long ExpectedLength, string ExpectedSha256);

/// <summary>Identifies the permitted OneDrive item, selected revision and maximum capture size in bytes.</summary>
public sealed record OneDriveItemCapture(string DriveId, string ItemId, string ExpectedETag, long MaximumBytes);

/// <summary>The selected revision and its captured bytes and lowercase SHA-256.</summary>
/// <remarks>The caller owns and must dispose <see cref="Content"/>.</remarks>
public sealed record OneDriveItemSnapshot(OneDriveItemRevision Revision, string Sha256, Stream Content);
