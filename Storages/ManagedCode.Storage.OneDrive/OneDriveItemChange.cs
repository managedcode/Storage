namespace ManagedCode.Storage.OneDrive;

/// <summary>An item identity in the scoped drive. An ETag is present only when Graph provides it.</summary>
public sealed record OneDriveItemChange(string ItemId, string? ETag, bool Deleted);
