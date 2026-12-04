using System.Collections.Generic;

namespace ManagedCode.Storage.OneDrive;

/// <summary>One native delta page, a terminal checkpoint, or a request to resynchronize.</summary>
public sealed record OneDriveDeltaPage(
    IReadOnlyList<OneDriveItemChange> Items, OneDriveDeltaCursor? Continuation,
    OneDriveDeltaCursor? Checkpoint, OneDriveDeltaReset? Reset);
