using System;

namespace ManagedCode.Storage.OneDrive;

/// <summary>A provider-issued position for one current delegated grant, drive and root.</summary>
/// <remarks>Retain this cursor on the server. Treat the provider link as opaque.</remarks>
public sealed record OneDriveDeltaCursor(Guid GrantId, string DriveId, string RootItemId, string ProviderLink);
