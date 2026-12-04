namespace ManagedCode.Storage.OneDrive;

/// <summary>Graph expired a position. A provider restart link may be available for full enumeration.</summary>
public sealed record OneDriveDeltaReset(OneDriveDeltaCursor? Restart);
