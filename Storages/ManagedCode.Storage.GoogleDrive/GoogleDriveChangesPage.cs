using System.Collections.Generic;

namespace ManagedCode.Storage.GoogleDrive;

/// <summary>One native change page and its continuation or terminal checkpoint.</summary>
public sealed record GoogleDriveChangesPage(
    IReadOnlyList<GoogleDriveFileChange> Files, GoogleDriveChangesCursor? Continuation, GoogleDriveChangesCursor? Checkpoint);
