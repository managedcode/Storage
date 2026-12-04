namespace ManagedCode.Storage.GoogleDrive;

/// <summary>An item identity observed by the current grant. Unavailable includes removal from that grant's view.</summary>
public sealed record GoogleDriveFileChange(string FileId, long? Version, bool Unavailable);
