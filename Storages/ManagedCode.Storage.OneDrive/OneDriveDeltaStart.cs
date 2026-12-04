namespace ManagedCode.Storage.OneDrive;

/// <summary>Whether to enumerate the current drive before consuming future changes.</summary>
public enum OneDriveDeltaStart
{
    FromNow,
    FullEnumeration
}
