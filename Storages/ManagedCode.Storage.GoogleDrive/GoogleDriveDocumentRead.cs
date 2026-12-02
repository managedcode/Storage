namespace ManagedCode.Storage.GoogleDrive;

/// <summary>A read of one Google Docs file selected by its exact Drive ID.</summary>
public sealed record GoogleDriveDocumentRead(string FileId, long? ExpectedVersion, bool IncludeText, int MaximumUtf8Bytes)
{
    public const int MaximumExportUtf8Bytes = 10 * 1024 * 1024;
}

/// <summary>Current metadata and optional text from the same authorized Drive version.</summary>
public sealed record GoogleDriveDocumentSnapshot(string FileId, long Version, string Name, string? Text);
