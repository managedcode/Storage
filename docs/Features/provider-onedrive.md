---
keywords: "OneDrive, Microsoft Graph, GraphServiceClient, Entra ID, OAuth, ManagedCode.Storage.OneDrive, IStorage, .NET"
---

# Feature: OneDrive Provider (`ManagedCode.Storage.OneDrive`)

## Purpose

Expose **OneDrive / Microsoft Graph** as `IStorage` so .NET apps can store files in a drive/folder via Graph using the same provider-agnostic upload/download/list/delete API as other backends:

- upload/download/list/delete through a consistent API
- keep auth concerns in the hosting app (you provide a `GraphServiceClient`), while still allowing a swap point for tests

## Main Flows

```mermaid
flowchart LR
  App --> OD[OneDriveStorage : IOneDriveStorage]
  OD --> Client[IOneDriveClient]
  Client --> Graph[Microsoft Graph]
```

## Components

- Storage:
  - `Storages/ManagedCode.Storage.OneDrive/OneDriveStorage.cs`
  - `Storages/ManagedCode.Storage.OneDrive/OneDriveStorageProvider.cs`
- Client wrapper:
  - `Storages/ManagedCode.Storage.OneDrive/Clients/GraphOneDriveClient.cs`
  - `Storages/ManagedCode.Storage.OneDrive/Clients/IOneDriveClient.cs`
- Options / DI:
  - `Storages/ManagedCode.Storage.OneDrive/Options/OneDriveStorageOptions.cs`
  - `Storages/ManagedCode.Storage.OneDrive/Extensions/ServiceCollectionExtensions.cs`

## DI Wiring

```bash
dotnet add package ManagedCode.Storage.OneDrive
dotnet add package Azure.Identity
```

```csharp
using Azure.Identity;
using ManagedCode.Storage.OneDrive.Extensions;
using Microsoft.Graph;

var credential = new ClientSecretCredential(
    tenantId: configuration["OneDrive:TenantId"]!,
    clientId: configuration["OneDrive:ClientId"]!,
    clientSecret: configuration["OneDrive:ClientSecret"]!);

var graphClient = new GraphServiceClient(credential, new[] { "https://graph.microsoft.com/.default" });

builder.Services.AddOneDriveStorageAsDefault(options =>
{
    options.GraphClient = graphClient;
    options.DriveId = "me";
    options.RootPath = "app-data";
});
```

## Current Behavior

- Downloads to a local path replace the destination's previous bytes in full.

- You can provide either:
  - `OneDriveStorageOptions.Client` (custom `IOneDriveClient` swap point, mainly for tests), or
  - `OneDriveStorageOptions.GraphClient` (official SDK client)
- Container deletion is not supported (drives/folders are account-managed).

## Read an exact item revision

Use `CaptureItemRevisionAsync(new OneDriveItemCapture(driveId, itemId, expectedETag, maximumBytes))`
for the first content read after selecting a revision with `GetItemRevisionAsync`.
The SDK uses the currently authorized Graph client, checks the configured drive and root, and
rejects an oversized item before opening its content. It reads exactly the metadata byte length,
computes a lowercase SHA-256 and confirms the same revision and current access again before
returning `OneDriveItemSnapshot`. Dispose the returned `Content` stream after use. This
operation requires live permission to download the bytes as well as read the metadata.

Use `IOneDriveStorage.GetItemRevisionAsync(itemId)` with the opaque native ID
of a selected file. The result includes its actual drive ID, item ID, ETag,
name, size, and media type from Microsoft Graph. IDs are verified against the
configured drive and root even when the file is requested by ID. Inspection
uses the configured credentials and does not create folders.

To read that revision, pass the recorded drive ID, item ID, opaque ETag,
length, and a trusted SHA-256 digest in a `OneDriveItemRead`. The library streams
the SDK download to a bounded verified snapshot, checks current metadata a
second time, and returns a stream owned by the caller. A changed ETag, length,
or digest returns a conflict. An inaccessible or out-of-scope item returns
not found. The SDK keeps download redirects internal to the read.

Metadata visibility does not establish download, copy, decryption, or indexing
rights. The host supplies the delegated Graph client when the read represents
a particular user. Graph enforces access when it opens content. The provider
does not interpret Microsoft Purview labels or return an authorization flag
inferred from a successful metadata response.

Microsoft Graph documents [item metadata](https://learn.microsoft.com/en-us/graph/api/driveitem-get?view=graph-rest-1.0)
and [content downloads](https://learn.microsoft.com/en-us/graph/api/driveitem-get-content?view=graph-rest-1.0).

## Tests

- HTTP/SDK-level fake:
  - `Tests/ManagedCode.Storage.Tests/Storages/CloudDrive/GraphOneDriveClientTests.cs`
  - `Tests/ManagedCode.Storage.Tests/Storages/CloudDrive/GraphOneDriveItemRevisionTests.cs`
    covers exact content and rejects changed or denied revisions through the official SDK.
    Hosted Graph credentials and tenant policy require separate verification.
- Storage behaviour via fake client:
  - `Tests/ManagedCode.Storage.Tests/Storages/CloudDrive/CloudDriveStorageTests.cs`
- DI + provider plumbing:
  - `Tests/ManagedCode.Storage.Tests/Storages/CloudDrive/CloudDriveDependencyInjectionTests.cs`
  - `Tests/ManagedCode.Storage.Tests/Storages/CloudDrive/CloudDriveStorageProviderTests.cs`

## Configuration Notes

See `docs/Development/credentials.md` and `README.md` for step-by-step instructions on Entra ID app registration and Graph auth.
