# Architecture Overview

Goal: in ~5 minutes, understand what exists, where it lives, and how the storage modules interact.

This file is the primary start-here card for humans and AI agents.

Single source of truth: keep this doc navigational and coarse. Detailed behavior belongs in `docs/Features/*`; detailed decisions and invariants belong in `docs/ADR/*`.

## Summary

- **System:** ManagedCode.Storage is a .NET 10 storage platform with shared abstractions, provider packages, a virtual file system, ASP.NET delivery layers, client SDKs, Orleans grain persistence, browser storage with IndexedDB metadata and OPFS payloads, and end-to-end integration tests.
- **Where is the code:** core contracts in `ManagedCode.Storage.Core/`, providers in `Storages/`, transport and integration packages in `Integraions/`, VFS in `ManagedCode.Storage.VirtualFileSystem/`, end-to-end coverage in `Tests/ManagedCode.Storage.Tests/`, and browser-e2e verification in `Tests/ManagedCode.Storage.BrowserServerHost/` plus `Tests/ManagedCode.Storage.BrowserWasmHost/`.
- **Entry points:** DI extension methods, `IStorage` and `IStorageFactory`, ASP.NET controllers and hubs, HTTP and SignalR clients, Orleans `IGrainStorage`, and the xUnit test suite.
- **Dependencies:** providers implement the Core contracts; VFS and integrations consume `IStorage` or `IStorageFactory`; tests compose the real packages plus `ManagedCode.Storage.TestFakes/`.

Core composes two configured `IStorage` instances for
[cross-storage copy and move](Features/storage-core.md#3-copy-and-move-between-storages).

## Atomic object capabilities

`IStorage` retains its existing portable API. AzureStorage additionally implements
`IObjectStorage` and `IMultipartObjectStorage` from `ManagedCode.Storage.Core.Primitives`. Consumers acquire these
capabilities with `RequireObjectStorage` / `RequireMultipartStorage`; unsupported
providers fail explicitly rather than approximating atomic conditions. No Azure
SDK models appear in these capability contracts. `AzureStorageConnection.Create`
constructs scoped storage from a connection string or authenticated HTTPS origin.

```mermaid
flowchart LR
  Consumer["Consumer / VFS"] --> Core["IStorage / IObjectStorage / IMultipartObjectStorage"]
  Core --> Provider["AzureStorage"]
  Provider --> Operations["AzureObjectOperations"]
  Operations --> SDK["Azure Blob SDK"]
```

For immutable uploads, `WriteIfAbsentOrSameAsync` streams an expected-length request through SHA-256, retries a conflicting write by reading the current ETag-pinned object, and accepts only byte-identical content with matching content type, encoding, and metadata. It returns the stored ETag, digest, and whether the object was reused; a mismatch keeps the provider conflict. Neither input nor stored content is buffered as a whole.

Azure object ETags use the SDK header format across listing and properties reads, so the same revision has the same opaque token and can be compared before a conditional operation.

Object conditions (`IfAbsent`, `IfMatch`) are enforced by the service for writes,
metadata updates and reads. Read ranges use a fixed ETag and stream data without
loading the object into memory. Multipart part IDs are opaque base64 identifiers
of equal decoded length, and the supplied commit order determines the result;
callers persist their part IDs for recovery. Listings return one bounded page and
an opaque continuation token, or `null` after the final page (including empty listings). Container metadata writes do not support ETag
conditions because Azure does not offer that condition for this operation.
Provider failures become `StorageOperationException` with a status code; task
cancellation propagates normally. These optional streaming capabilities follow
the VFS exception model; existing `IStorage` result contracts are unchanged.
Azure metadata transport belongs exclusively to the provider. Native headers
carry nonempty printable ASCII values without surrounding spaces. Other
dictionaries use one versioned ASCII envelope decoded across all metadata reads. See the
[Azure provider](Features/provider-azure-blob.md#metadata-transport) for its
physical representation, collision handling and metadata-size constraints.
VFS metadata reads return absence only for a provider 404. Cancellation and other provider failures propagate to the caller and never populate missing-file metadata caches. A later uncancelled read remains able to read the retained file.
VFS writes persist zero-byte files and truncate existing files on empty overwrite.
`IVirtualFile.RefreshAsync` invalidates cached existence after refreshing provider metadata, so externally committed or deleted objects are visible to subsequent existence checks and reads.
`FileExistsAsync` remains a cached, best-effort convenience query. Consumers that
make conflict, authorization, or recovery decisions use
`IVirtualFileSystem.StorageFileExistsAsync`, which reads the backing provider and
propagates failures. `WriteBytesIfAbsentOrSameAsync` uses the optional atomic
`IObjectStorage` capability; the library VFS invalidates its existence and
metadata cache after a successful write or verified retry. Providers without
atomic object writes reject that operation rather than silently using a
check-then-upload sequence. `WriteIfAbsentOrSameAsync` is the VFS
streaming form: it delegates an expected-length stream to `VerifiedObjectUpload`
and invalidates the same cache entries. Every `IStorage` provider can read exact content by canonical name, accepted length and SHA-256 through `ReadVerifiedAsync`. Core owns `VerifiedContentSnapshot` for a
bounded, file-backed SHA-256 read and `VerifiedObjectUpload` for immutable
stream or byte writes with exact retry comparison, including reconciliation
after a write commits but its response is lost. `ObjectStorageBytes` adds in-memory
`WriteObjectAsync` and `StagePartAsync` overloads that write array-backed
memory in place, copying only memory without a backing array. Verified writes
accept an optional expected SHA-256 and throw `StorageUploadDigestException`
before commit when the staged content differs.

OneDrive initial revision capture uses the same bounded content snapshot to compute
SHA-256 between two checks of the selected Graph item and ETag. The verified read for
a revision with an independently known digest remains available.

The Google Drive and OneDrive providers also own their SDK change feeds and opaque
provider positions. The application owns the current OAuth grant and the durable
point at which it has finished applying an entire page. See
[Cloud drive change feeds](Features/cloud-drive-change-feeds.md).

## Application-authorized HTTP transfers

ASP.NET applications authorize their own upload attempts and download revisions.
The Server package verifies byte length and digest before invoking product
validation and commit. It also executes version-bound object reads and streams
application-authorized snapshots or generated downloads.

```mermaid
flowchart LR
  App["Application authorization and receipts"] --> Server["Storage Server transfer sessions"]
  Server --> Verified["Core verified snapshot"]
  Server --> Atomic["Conditional object reads"]
  Server --> HTTP["ASP.NET HTTP response"]
  Verified --> Commit["Application validation and commit"]
```

[Controller transfer contracts](API/storage-server.md#application-authorized-http-transfers)

## Cartograph artifact provider

`ManagedCode.Storage.Cartograph` is a separate provider for reading catalogued files
inside a local immutable `.ctg` artifact. Typed, default, keyed, and factory registrations
expose the existing `IStorage` contract. Each returned stream owns its mapped artifact
and reads one checksummed record at a time; catalog metadata supplies file lookup and
directory listings. Mutation operations fail explicitly. Core has no Cartograph dependency.

```mermaid
flowchart LR
  Consumer["Consumer / VFS / server"] --> Storage["CartographStorage : ICartographStorage"]
  Storage --> Reader["CartographArtifact / CartographReadStream"]
  Reader --> SDK["Cartograph.Catalog / Cartograph.Format"]
  SDK --> File["Immutable .ctg artifact"]
```

See [Cartograph provider](./Features/provider-cartograph.md) and its
[module](https://github.com/managedcode/Storage/tree/main/Storages/ManagedCode.Storage.Cartograph).

## Scoping (read first)

- **In scope:** storage abstractions, provider DI registration, transport integrations, VFS behavior, Orleans persistence wiring, and the test harnesses that prove those flows.
- **Out of scope:** external cloud-account provisioning, consumer application code outside the published integrations, and vendor SDK internals beyond the wrapper boundaries in provider projects.
- Pick impacted module(s) from the diagrams and navigation index below.
- Pick entry point(s): DI extension, provider implementation, HTTP controller, SignalR hub, VFS surface, Orleans adapter, or test harness.
- Read only the linked docs plus the specific entry-point files for the change.

## 2) Diagrams (Mermaid)

### 2.1 System / module map

```mermaid
flowchart LR
  Core["ManagedCode.Storage.Core"]
  Providers["Storages/ManagedCode.Storage.*"]
  Vfs["ManagedCode.Storage.VirtualFileSystem"]
  Server["Integraions/ManagedCode.Storage.Server"]
  HttpClient["Integraions/ManagedCode.Storage.Client"]
  SignalRClient["Integraions/ManagedCode.Storage.Client.SignalR"]
  Orleans["Integraions/ManagedCode.Storage.Orleans"]
  TestFakes["ManagedCode.Storage.TestFakes"]
  Tests["Tests/ManagedCode.Storage.Tests"]

  Core --> Providers
  Core --> Vfs
  Core --> Server
  Core --> HttpClient
  Core --> SignalRClient
  Core --> Orleans
  Providers --> Vfs
  Providers --> Server
  Providers --> Orleans
  HttpClient --> Server
  SignalRClient --> Server
  TestFakes --> Tests
  Providers --> Tests
  Vfs --> Tests
  Server --> Tests
  Orleans --> Tests
```

### 2.2 Interfaces / contracts map

VFS immutable writes carry the caller's portable object metadata without rewriting
its keys. A fresh `IVirtualFile.GetMetadataAsync` must return those fields as well
as legacy VFS-prefixed custom fields. VFS version, timestamps, attributes and
internal custom-state entries remain reserved and are excluded from this public
custom-metadata view. The same contract applies with caching enabled or disabled;
an immutable write invalidates previous absence and metadata cache entries.

```mermaid
flowchart LR
  Providers["Provider Packages"]
  IStorage(("IStorage"))
  Factory(("IStorageFactory"))
  Server["StorageController / StorageHub"]
  HttpClient["StorageClient"]
  SignalRClient["StorageSignalRClient"]
  Vfs["VirtualFileSystem"]
  Orleans["ManagedCodeGrainStorage"]

  Providers --> IStorage
  Providers --> Factory
  Factory --> Server
  Factory --> Vfs
  Factory --> Orleans
  Server --> IStorage
  Vfs --> IStorage
  Orleans --> IStorage
  HttpClient -- "HTTP controller contract" --> Server
  SignalRClient -- "SignalR event contract" --> Server
```

### 2.3 Key classes / types map

```mermaid
flowchart LR
  BaseStorage["BaseStorage<T, TOptions>"]
  IStorage["IStorage"]
  IStorageProvider["IStorageProvider"]
  StorageFactory["StorageFactory"]
  StorageController["StorageControllerBase / StorageController"]
  StorageHub["StorageHubBase / StorageHub"]
  VirtualFileSystem["VirtualFileSystem"]
  GrainStorage["ManagedCodeGrainStorage"]
  StorageClient["StorageClient"]
  StorageSignalRClient["StorageSignalRClient"]

  BaseStorage --> IStorage
  IStorageProvider --> StorageFactory
  StorageFactory --> IStorage
  StorageController --> IStorage
  StorageHub --> IStorage
  VirtualFileSystem --> IStorage
  GrainStorage --> IStorage
  StorageClient --> StorageController
  StorageSignalRClient --> StorageHub
```

## 3) Navigation Index

### 3.1 Modules

- `ManagedCode.Storage.Core` — code: [../ManagedCode.Storage.Core/](../ManagedCode.Storage.Core/); entry points: [../ManagedCode.Storage.Core/IStorage.cs](../ManagedCode.Storage.Core/IStorage.cs), [../ManagedCode.Storage.Core/Extensions/ServiceCollectionExtensions.cs](../ManagedCode.Storage.Core/Extensions/ServiceCollectionExtensions.cs); docs: [./README.md](../README.md), [./Development/setup.md](./Development/setup.md)
- `Storages/ManagedCode.Storage.*` — code: [../Storages/](../Storages/); entry points: provider `Extensions/ServiceCollectionExtensions.cs` files such as [../Storages/ManagedCode.Storage.Azure/Extensions/ServiceCollectionExtensions.cs](../Storages/ManagedCode.Storage.Azure/Extensions/ServiceCollectionExtensions.cs) and [../Storages/ManagedCode.Storage.FileSystem/Extensions/ServiceCollectionExtensions.cs](../Storages/ManagedCode.Storage.FileSystem/Extensions/ServiceCollectionExtensions.cs); docs: [./Features/index.md](./Features/index.md), [./README.md](../README.md)
- `Storages/ManagedCode.Storage.Browser` — code: [../Storages/ManagedCode.Storage.Browser/](../Storages/ManagedCode.Storage.Browser/); entry points: [../Storages/ManagedCode.Storage.Browser/BrowserStorage.cs](../Storages/ManagedCode.Storage.Browser/BrowserStorage.cs), [../Storages/ManagedCode.Storage.Browser/Extensions/ServiceCollectionExtensions.cs](../Storages/ManagedCode.Storage.Browser/Extensions/ServiceCollectionExtensions.cs), [../Storages/ManagedCode.Storage.Browser/Mvc/BrowserStorageStaticAssetPaths.cs](../Storages/ManagedCode.Storage.Browser/Mvc/BrowserStorageStaticAssetPaths.cs); docs: [./Features/provider-browser-storage.md](./Features/provider-browser-storage.md), [./README.md](../README.md)
- `ManagedCode.Storage.VirtualFileSystem` — code: [../ManagedCode.Storage.VirtualFileSystem/](../ManagedCode.Storage.VirtualFileSystem/); entry points: [../ManagedCode.Storage.VirtualFileSystem/Core/IVirtualFileSystem.cs](../ManagedCode.Storage.VirtualFileSystem/Core/IVirtualFileSystem.cs), [../ManagedCode.Storage.VirtualFileSystem/Extensions/ServiceCollectionExtensions.cs](../ManagedCode.Storage.VirtualFileSystem/Extensions/ServiceCollectionExtensions.cs); docs: [./Features/index.md](./Features/index.md)
- `Integraions/ManagedCode.Storage.Server` — code: [../Integraions/ManagedCode.Storage.Server/](../Integraions/ManagedCode.Storage.Server/); entry points: [../Integraions/ManagedCode.Storage.Server/Controllers/StorageControllerBase.cs](../Integraions/ManagedCode.Storage.Server/Controllers/StorageControllerBase.cs), [../Integraions/ManagedCode.Storage.Server/Hubs/StorageHub.cs](../Integraions/ManagedCode.Storage.Server/Hubs/StorageHub.cs), [../Integraions/ManagedCode.Storage.Server/Extensions/DependencyInjection/StorageServerBuilderExtensions.cs](../Integraions/ManagedCode.Storage.Server/Extensions/DependencyInjection/StorageServerBuilderExtensions.cs); docs: [./Features/index.md](./Features/index.md)
- `Integraions/ManagedCode.Storage.Client` — code: [../Integraions/ManagedCode.Storage.Client/](../Integraions/ManagedCode.Storage.Client/); entry points: [../Integraions/ManagedCode.Storage.Client/IStorageClient.cs](../Integraions/ManagedCode.Storage.Client/IStorageClient.cs), [../Integraions/ManagedCode.Storage.Client/StorageClient.cs](../Integraions/ManagedCode.Storage.Client/StorageClient.cs); docs: [./README.md](../README.md)
- `Integraions/ManagedCode.Storage.Client.SignalR` — code: [../Integraions/ManagedCode.Storage.Client.SignalR/](../Integraions/ManagedCode.Storage.Client.SignalR/); entry points: [../Integraions/ManagedCode.Storage.Client.SignalR/IStorageSignalRClient.cs](../Integraions/ManagedCode.Storage.Client.SignalR/IStorageSignalRClient.cs), [../Integraions/ManagedCode.Storage.Client.SignalR/StorageSignalRClient.cs](../Integraions/ManagedCode.Storage.Client.SignalR/StorageSignalRClient.cs); docs: [./README.md](../README.md)
- `Integraions/ManagedCode.Storage.Orleans` — code: [../Integraions/ManagedCode.Storage.Orleans/](../Integraions/ManagedCode.Storage.Orleans/); entry points: [../Integraions/ManagedCode.Storage.Orleans/Hosting/ManagedCodeStorageGrainStorageServiceCollectionExtensions.cs](../Integraions/ManagedCode.Storage.Orleans/Hosting/ManagedCodeStorageGrainStorageServiceCollectionExtensions.cs), [../Integraions/ManagedCode.Storage.Orleans/Storage/ManagedCodeGrainStorage.cs](../Integraions/ManagedCode.Storage.Orleans/Storage/ManagedCodeGrainStorage.cs); docs: [./Features/integration-orleans.md](./Features/integration-orleans.md)
- `ManagedCode.Storage.TestFakes` — code: [../ManagedCode.Storage.TestFakes/](../ManagedCode.Storage.TestFakes/); entry points: [../ManagedCode.Storage.TestFakes/FakeAzureStorage.cs](../ManagedCode.Storage.TestFakes/FakeAzureStorage.cs), [../ManagedCode.Storage.TestFakes/FakeGoogleStorage.cs](../ManagedCode.Storage.TestFakes/FakeGoogleStorage.cs); docs: [./Testing/index.md](./Testing/index.md)
- `Tests/ManagedCode.Storage.Tests` — code: [../Tests/ManagedCode.Storage.Tests/](../Tests/ManagedCode.Storage.Tests/); entry points: [../Tests/ManagedCode.Storage.Tests/Storages/](../Tests/ManagedCode.Storage.Tests/Storages/), [../Tests/ManagedCode.Storage.Tests/AspNetTests/](../Tests/ManagedCode.Storage.Tests/AspNetTests/), [../Tests/ManagedCode.Storage.Tests/VirtualFileSystem/](../Tests/ManagedCode.Storage.Tests/VirtualFileSystem/); docs: [./Testing/index.md](./Testing/index.md)
- `Tests/ManagedCode.Storage.BrowserServerHost` — code: [../Tests/ManagedCode.Storage.BrowserServerHost/](../Tests/ManagedCode.Storage.BrowserServerHost/); entry points: [../Tests/ManagedCode.Storage.BrowserServerHost/Program.cs](../Tests/ManagedCode.Storage.BrowserServerHost/Program.cs), [../Tests/ManagedCode.Storage.BrowserServerHost/Components/Pages/StoragePlayground.razor](../Tests/ManagedCode.Storage.BrowserServerHost/Components/Pages/StoragePlayground.razor); docs: [./Testing/index.md](./Testing/index.md)
- `Tests/ManagedCode.Storage.BrowserWasmHost` — code: [../Tests/ManagedCode.Storage.BrowserWasmHost/](../Tests/ManagedCode.Storage.BrowserWasmHost/); entry points: [../Tests/ManagedCode.Storage.BrowserWasmHost/Program.cs](../Tests/ManagedCode.Storage.BrowserWasmHost/Program.cs), [../Tests/ManagedCode.Storage.BrowserWasmHost/Pages/StoragePlayground.razor](../Tests/ManagedCode.Storage.BrowserWasmHost/Pages/StoragePlayground.razor); docs: [./Testing/index.md](./Testing/index.md)

### 3.2 Interfaces / contracts

- `IStorage` — source of truth: [../ManagedCode.Storage.Core/IStorage.cs](../ManagedCode.Storage.Core/IStorage.cs); producers: provider packages; consumers: VFS, server integrations, Orleans, and tests.
- `IStorageFactory` — source of truth: [../ManagedCode.Storage.Core/Providers/IStorageFactory.cs](../ManagedCode.Storage.Core/Providers/IStorageFactory.cs); producer: [../ManagedCode.Storage.Core/Extensions/ServiceCollectionExtensions.cs](../ManagedCode.Storage.Core/Extensions/ServiceCollectionExtensions.cs); consumers: VFS, server integrations, and Orleans.
- `HTTP storage controller contract` — source of truth: [../Integraions/ManagedCode.Storage.Server/Controllers/IStorageController.cs](../Integraions/ManagedCode.Storage.Server/Controllers/IStorageController.cs); producer: server package; consumer: [../Integraions/ManagedCode.Storage.Client/StorageClient.cs](../Integraions/ManagedCode.Storage.Client/StorageClient.cs).
- `SignalR storage event contract` — source of truth: [../Integraions/ManagedCode.Storage.Client.SignalR/StorageSignalREventNames.cs](../Integraions/ManagedCode.Storage.Client.SignalR/StorageSignalREventNames.cs); producer: server hub; consumer: [../Integraions/ManagedCode.Storage.Client.SignalR/StorageSignalRClient.cs](../Integraions/ManagedCode.Storage.Client.SignalR/StorageSignalRClient.cs).
- `Orleans grain persistence adapter` — source of truth: [../Integraions/ManagedCode.Storage.Orleans/Storage/ManagedCodeGrainStorage.cs](../Integraions/ManagedCode.Storage.Orleans/Storage/ManagedCodeGrainStorage.cs); producer: Orleans integration package; consumer: Orleans silo registrations and grain state flows.

### 3.3 Key classes / types

- `BaseStorage<T, TOptions>` — defined in: [../ManagedCode.Storage.Core/BaseStorage.cs](../ManagedCode.Storage.Core/BaseStorage.cs); used by: provider implementations.
- `StorageFactory` — defined in: [../ManagedCode.Storage.Core/Extensions/ServiceCollectionExtensions.cs](../ManagedCode.Storage.Core/Extensions/ServiceCollectionExtensions.cs); used by: server, VFS, and Orleans integrations.
- `StorageControllerBase` — defined in: [../Integraions/ManagedCode.Storage.Server/Controllers/StorageControllerBase.cs](../Integraions/ManagedCode.Storage.Server/Controllers/StorageControllerBase.cs); used by: ASP.NET consumers inheriting upload or download endpoints.
- `StorageHubBase<TStorage>` — defined in: [../Integraions/ManagedCode.Storage.Server/Hubs/StorageHubBase.cs](../Integraions/ManagedCode.Storage.Server/Hubs/StorageHubBase.cs); used by: SignalR streaming flows.
- `StorageClient` — defined in: [../Integraions/ManagedCode.Storage.Client/StorageClient.cs](../Integraions/ManagedCode.Storage.Client/StorageClient.cs); used by: HTTP consumers.
- `StorageSignalRClient` — defined in: [../Integraions/ManagedCode.Storage.Client.SignalR/StorageSignalRClient.cs](../Integraions/ManagedCode.Storage.Client.SignalR/StorageSignalRClient.cs); used by: SignalR consumers.
- `VirtualFileSystem` — defined in: [../ManagedCode.Storage.VirtualFileSystem/Implementations/VirtualFileSystem.cs](../ManagedCode.Storage.VirtualFileSystem/Implementations/VirtualFileSystem.cs); used by: higher-level file-system style flows over `IStorage`.
- `ManagedCodeGrainStorage` — defined in: [../Integraions/ManagedCode.Storage.Orleans/Storage/ManagedCodeGrainStorage.cs](../Integraions/ManagedCode.Storage.Orleans/Storage/ManagedCodeGrainStorage.cs); used by: Orleans persistent-state providers.

## 4) Dependency Rules

- Allowed dependencies: provider packages may depend on `ManagedCode.Storage.Core`; the browser-local provider additionally depends on `IJSRuntime` and ships one shared browser script contract for Blazor or MVC surfaces; integrations and VFS may depend on Core plus published provider abstractions; tests may depend on any package plus browser host projects.
- Forbidden dependencies: `ManagedCode.Storage.Core` must not depend on providers, integrations, or tests; provider packages must not depend on each other; production packages must not depend on `ManagedCode.Storage.TestFakes`.
- Integration style: shared library contracts plus DI, HTTP controllers, SignalR hubs, and the Orleans grain-storage adapter.
- Shared code policy: cross-provider abstractions belong in Core, transport-specific logic belongs in integrations, and vendor SDK wrappers stay inside the provider package that owns them.

## 5) Key Decisions (ADRs)

- No dedicated ADRs are published yet; use [./ADR/index.md](./ADR/index.md) as the catalog and add ADRs there when boundaries, dependencies, or standards change.

## 6) Where To Go Next

- Decisions: [./ADR/index.md](./ADR/index.md)
- Behavior specs: [./Features/index.md](./Features/index.md)
- API docs: [./API/index.md](./API/index.md)
- Setup and verification: [./Development/setup.md](./Development/setup.md), [./Testing/index.md](./Testing/index.md)

### HTTP client download destinations

`StorageClient.DownloadFile` allocates a unique temporary file when no destination path is provided. Same-named downloads retain independent contents and lifetimes. An explicit destination continues to use the caller-selected directory and filename. Callers dispose the returned `LocalFile` to remove temporary content.
