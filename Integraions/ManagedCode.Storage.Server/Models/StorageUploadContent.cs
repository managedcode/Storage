using System.IO;

namespace ManagedCode.Storage.Server.Models;

/// <summary>Verified input bytes before application-specific validation or normalization.</summary>
public sealed record StorageUploadContent(Stream Content, long ContentLength, string Sha256);

/// <summary>Application receipt and CRC32 of the uploaded bytes.</summary>
public sealed record StorageChunkUploadReceipt<TReceipt>(uint Checksum, TReceipt Receipt);
