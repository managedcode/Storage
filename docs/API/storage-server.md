---
keywords: "storage API, ASP.NET controllers, SignalR hub, upload, download, streaming, chunked upload, ranged download, ManagedCode.Storage.Server"
---

# API: Storage Server (HTTP + SignalR)

This document describes the integration surface exposed by `Integraions/ManagedCode.Storage.Server`.

## Request Flow

```mermaid
flowchart LR
  Client --> Controller[StorageControllerBase / StorageController]
  Client --> Hub[StorageHubBase / StorageHub]
  Controller --> Storage[IStorage]
  Hub --> Storage
  Storage --> Provider[Concrete provider]
```

## HTTP API

Default controller: `Integraions/ManagedCode.Storage.Server/Controllers/StorageController.cs`

Base route:

- `/api/storage`

### Upload (multipart)

- `POST /api/storage/upload`
- Request: `multipart/form-data` with a single `IFormFile` field named `file`
- Response: `Result<BlobMetadata>`

Notes:

- If `StorageServerOptions.EnableFileSizeValidation` is enabled, the controller enforces `MaxFileSize`.

```mermaid
sequenceDiagram
  participant C as Client
  participant API as POST /api/storage/upload
  participant S as IStorage
  C->>API: multipart/form-data (IFormFile)
  API->>S: UploadAsync(stream, UploadOptions)
  S-->>API: Result<BlobMetadata>
  API-->>C: Result<BlobMetadata>
```

### Upload (stream)

- `POST /api/storage/upload/stream`
- Request: raw body stream (`Request.Body`)
- Required headers:
  - `X-File-Name`
- Optional headers:
  - `X-Content-Type`
  - `X-Directory`
- Response: `Result<BlobMetadata>`

```mermaid
sequenceDiagram
  participant C as Client
  participant API as POST /api/storage/upload/stream
  participant S as IStorage
  C->>API: Request.Body + headers (X-File-Name, X-Content-Type, X-Directory)
  API->>S: UploadAsync(Request.Body, UploadOptions)
  S-->>API: Result<BlobMetadata>
  API-->>C: Result<BlobMetadata>
```

### Download (file response)

- `GET /api/storage/download/{*path}`
- Response: `FileStreamResult` (`Content-Type` resolved via `MimeHelper`)
- Range requests:
  - enabled when `StorageServerOptions.EnableRangeProcessing = true`

### Stream (inline)

- `GET /api/storage/stream/{*path}`
- Response: `FileStreamResult` without a `fileDownloadName` (useful for inline streaming)
- Range requests:
  - enabled when `StorageServerOptions.EnableRangeProcessing = true`

### Download as bytes

- `GET /api/storage/download-bytes/{*path}`
- Response: `File(byte[])`

### Chunked upload

Chunk payload model: `Integraions/ManagedCode.Storage.Server/Models/FileUploadPayload.cs`

- `POST /api/storage/upload-chunks/upload`
  - Request: `multipart/form-data`
  - Response: `Result`
- `POST /api/storage/upload-chunks/complete`
  - Request: JSON (`ChunkUploadCompleteRequest`)
  - Response: `Result<ChunkUploadCompleteResponse>`
- `DELETE /api/storage/upload-chunks/{uploadId}`
  - Response: `204 No Content`

```mermaid
sequenceDiagram
  participant C as Client
  participant API as Chunk endpoints
  participant Ch as ChunkUploadService
  participant S as IStorage
  loop For each chunk
    C->>API: POST /upload-chunks/upload (multipart)
    API->>Ch: AppendChunkAsync(...)
    Ch-->>API: Result
    API-->>C: Result
  end
  C->>API: POST /upload-chunks/complete (JSON)
  API->>Ch: CompleteAsync(...)
  Ch->>S: UploadAsync(mergedStream, UploadOptions) [CommitToStorage=true]
  S-->>Ch: Result<BlobMetadata>
  Ch-->>API: Result<ChunkUploadCompleteResponse>
  API-->>C: Result<ChunkUploadCompleteResponse>
```

## Application-authorized HTTP transfers

Download filenames are display metadata. ASP.NET writes the sanitized ASCII
name and RFC 5987 encoded name in `Content-Disposition`. The display name
never participates in selecting a storage path or a revision.

The application authorizes the caller and resolves its own upload attempt or
download revision before invoking these capabilities. Its controller owns the
route and returns the product's receipt. Storage owns byte verification, staging,
range processing and HTTP response streaming.

| Capability | Server contract |
| --- | --- |
| Single-request upload | `StorageUploadSession.ReceiveAsync` verifies an exact length and optional SHA-256 using the Core snapshot. The application callback receives the verified input and its digest, then performs product validation, normalization and commit. |
| Typed multipart upload | `StorageMultipartUpload.ReadAsync<TMetadata>` reads one typed metadata part and one file header. The application can authorize from those values before `ReceiveAsync` reads the file. The callback runs only after byte verification and confirmation that the file is the last part. |
| Admitted chunked upload | `AppendAdmittedChunkAsync` checks the authorized ID and length. `CompleteAdmittedAsync` verifies the merged bytes, computes CRC32 and SHA-256 during the same merge, and invokes the commit callback. A failed result keeps the original chunks available for retry until expiry. The application records terminal receipts for retries after completion. |
| Exact object download | Return `StorageDownloadSessionResult` from MVC or a minimal endpoint after resolving the exact `IObjectStorage` path and opaque revision ETag. Reads are conditional, including non-seekable provider ranges. The result supports GET, HEAD, HTTP ETags, a single byte range and inline or attachment presentation. A mismatched provider ETag yields 412 before bytes are written. |
| Prepared or generated download | Return `StorageContentDownloadResult` with an authorized snapshot or an asynchronous producer. The result owns the response stream and file disposition. A generated archive can write entries incrementally without buffering the archive in memory. |

For unchanged files, `WriteIfAbsentOrSameAsync` on the parsed multipart upload
streams the file directly into immutable provider staging. It checks the length,
digest, and closing boundary before committing the object. An identical retry
returns the existing exact revision. Use the callback-based `ReceiveAsync`
when the application needs to inspect or normalize the content before writing.

For MVC streaming multipart actions, apply `DisableFormBinding` so model
binding leaves the body available for the transfer reader. An admitted body
that is too short or has a different digest returns 409. Excess bytes return
413. The application can map these failures to its public error contract.

Verified upload content remains available for the duration of the commit
callback. The application returns its own typed receipt, including validation
failures. The package disposes the snapshot and propagates cancellation.

```mermaid
sequenceDiagram
    participant Client as HTTP client
    participant App as Application controller
    participant Storage as Storage Server
    participant Owner as Product owner
    Client->>App: Upload under the product grant
    App->>Owner: Authorize exact attempt and metadata
    App->>Storage: Receive admitted file
    Storage->>Storage: Verify length and digest
    Storage->>Owner: Validate, normalize and commit verified input
    Owner-->>Client: Product receipt via application
    Client->>App: Request authorized download or range
    App->>Owner: Resolve the allowed revision
    App->>Storage: Execute exact revision download
    Storage-->>Client: Conditional response
```

[Server implementation](https://github.com/managed-code-hub/Storage/tree/main/Integraions/ManagedCode.Storage.Server)

## SignalR Hub API

Default hub:

- `Integraions/ManagedCode.Storage.Server/Hubs/StorageHub.cs`
- Default route mapping: `Integraions/ManagedCode.Storage.Server/Extensions/StorageEndpointRouteBuilderExtensions.cs`
  - `/hubs/storage`

Key hub methods (base implementation in `StorageHubBase<TStorage>`):

- `Task<string> BeginUploadStreamAsync(UploadStreamDescriptor descriptor)`
- `IAsyncEnumerable<TransferStatus> UploadStreamContentAsync(string transferId, IAsyncEnumerable<byte[]> stream, CancellationToken ct)`
- `IAsyncEnumerable<byte[]> DownloadStreamAsync(string blobName, CancellationToken ct)`
- `Task<TransferStatus?> GetStatusAsync(string transferId)`
- `Task CancelTransferAsync(string transferId)`

Progress events emitted to the caller:

- `TransferProgress`
- `TransferCompleted`
- `TransferCanceled`
- `TransferFaulted`

Event names are defined in `Integraions/ManagedCode.Storage.Server/Hubs/StorageHubBase.cs` (`StorageHubEvents`).

```mermaid
sequenceDiagram
  participant C as Client
  participant Hub as /hubs/storage
  participant S as IStorage
  C->>Hub: BeginUploadStreamAsync(descriptor)
  Hub-->>C: transferId
  C->>Hub: UploadStreamContentAsync(transferId, byteStream)
  Hub->>S: UploadAsync(tempFileStream, UploadOptions)
  S-->>Hub: Result<BlobMetadata>
  Hub-->>C: TransferStatus progress/completed events
```
