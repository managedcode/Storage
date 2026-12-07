Project: ManagedCode.Storage.Server
Owned by: ManagedCode.Storage maintainers

Parent: `../../AGENTS.md`

## Purpose

- Provides ASP.NET controllers, hubs, helpers, and DI extensions for exposing storage operations over HTTP and SignalR.
- Exists so consumers can inherit minimal base endpoints and host upload, download, and streaming flows without duplicating transport plumbing.

## Entry Points

- `Controllers/StorageControllerBase.cs`
- `Controllers/StorageController.cs`
- `Hubs/StorageHubBase.cs`
- `Hubs/StorageHub.cs`
- `Extensions/DependencyInjection/StorageServerBuilderExtensions.cs`

## Boundaries

- In scope: controller and hub contracts, upload or download helpers, chunked transfer wiring, and server-side DI setup
- Out of scope: provider SDK logic, HTTP client behavior, and Orleans grain persistence
- Protected or high-risk areas: base controller or hub extensibility, route surface, streaming behavior, and chunk-upload semantics

## Project Commands

- `build`: `dotnet build ManagedCode.Storage.Server.csproj`
- `test`: `dotnet test ../../Tests/ManagedCode.Storage.Tests/ManagedCode.Storage.Tests.csproj --configuration Release`
- `format`: `dotnet format ../../ManagedCode.Storage.slnx`
- Active test framework: `xUnit`
- Runner model: `VSTest`
- Analyzer severity lives in the repo-root `.editorconfig`.

## Applicable Skills

- `mcaf-dotnet`
- `mcaf-testing`
- `mcaf-dotnet-xunit`
- `mcaf-dotnet-quality-ci`
- `mcaf-solid-maintainability`

## Local Constraints

- Stricter maintainability limits: none; inherit the root defaults.
- Required local docs: `docs/Architecture.md`, `README.md`, and the nearest feature or ADR docs when public behavior changes.
- Local exception policy: inherit the root `exception_policy` and document any project-specific exception in the nearest ADR, feature doc, or local `AGENTS.md`.

## Local Rules

- Base controllers and hubs must stay minimal and customizable; do not hardcode routes, auth policy, or provider-specific behavior.
- Preserve streaming and chunked-upload paths as incremental flows; do not add whole-file buffering.
- Keep server contracts aligned with both HTTP and SignalR client packages.

## Chunk upload maintainability exception

- `ChunkUploadService` exceeds the inherited type limit. Existing chunk staging, expiry, abort and completion share one per-session gate and cleanup path. The admitted completion uses that same path. A separate lifecycle owner can remove the exception if it preserves admission, retry and cleanup under the same gate.

## Scoped Coverage Repair Maintainability Exception

- the existing `StorageControllerBase` source file already contain responsibilities above the inherited size limits. This repair keeps existing public contracts stable and limits implementation changes to directly tested defects. Do not expand unrelated behavior under this exception. Further decomposition must preserve provider/transport semantics and be reviewed as a separate change.
- The existing `StorageHubBase` type exceeds the type size limit because it contains both streaming iterators and their event contracts. Transfer registration and cancellation live in a separate registry. A future split of the iterators must preserve hub message shapes and transfer cleanup.
