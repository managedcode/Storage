using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ManagedCode.Communication;
using ManagedCode.Storage.Core;
using ManagedCode.Storage.Core.Models;
using Shouldly;

namespace ManagedCode.Storage.Tests.Storages;

internal static class VerifiedStorageReadScenarios
{
    internal static async Task VerifyMutableProviderAsync(IStorage storage, string key, CancellationToken token)
    {
        byte[] original = [0x00, 0x7F, 0x80, 0xFF, 0x34, 0x56];
        byte[] replacement = [0x00, 0x7F, 0x80, 0xFE, 0x34, 0x56];
        var options = new UploadOptions(key);
        try
        {
            var uploaded = await storage.UploadAsync(original, options, token);
            uploaded.IsSuccess.ShouldBeTrue(uploaded.Problem?.ToString());

            await using var oldSnapshot = await OpenVerifiedAsync(storage, key, original, token);
            await VerifyInvalidMetadataAsync(storage, key, original, token);

            var overwritten = await storage.UploadAsync(replacement, options, token);
            overwritten.IsSuccess.ShouldBeTrue(overwritten.Problem?.ToString());
            await AssertConflictAsync(storage, key, original.LongLength, Digest(original), token);
            await AssertBytesAsync(oldSnapshot, original, token);
            await VerifyCancellationAndReadbackAsync(storage, key, replacement, token);
        }
        finally
        {
            await storage.DeleteAsync(key, CancellationToken.None);
        }
    }

    internal static async Task VerifyExistingObjectAsync(IStorage storage, string key, byte[] bytes, CancellationToken token)
    {
        await VerifyInvalidMetadataAsync(storage, key, bytes, token);
        await VerifyCancellationAndReadbackAsync(storage, key, bytes, token);
    }

    internal static async Task VerifyCancellationAndReadbackAsync(IStorage storage, string key, byte[] bytes, CancellationToken token)
    {
        var canceledToken = new CancellationToken(canceled: true);
        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            // Dispose any result that erroneously returned a stream, while still failing the cancellation assertion.
            var result = await storage.ReadVerifiedAsync(key, bytes.LongLength, Digest(bytes), canceledToken);
            if (result.IsSuccess)
            {
                await result.Value.DisposeAsync();
            }
        });

        await using var verified = await OpenVerifiedAsync(storage, key, bytes, token);
        await AssertBytesAsync(verified, bytes, token);
    }

    private static async Task VerifyInvalidMetadataAsync(IStorage storage, string key, byte[] bytes, CancellationToken token)
    {
        await AssertConflictAsync(storage, key, bytes.LongLength, Digest("a different object"u8), token);
        await AssertConflictAsync(storage, key, bytes.LongLength + 1, Digest(bytes), token);
        if (bytes.Length != 0)
        {
            await AssertConflictAsync(storage, key, bytes.LongLength - 1, Digest(bytes.AsSpan(0, bytes.Length - 1)), token);
        }

        var malformedDigest = await storage.ReadVerifiedAsync(key, bytes.LongLength, "invalid", token);
        AssertRejected(malformedDigest, HttpStatusCode.BadRequest);
    }

    private static async Task AssertConflictAsync(IStorage storage, string key, long length, string digest, CancellationToken token)
    {
        var mismatch = await storage.ReadVerifiedAsync(key, length, digest, token);
        AssertRejected(mismatch, HttpStatusCode.Conflict);
    }

    private static void AssertRejected(Result<Stream> result, HttpStatusCode status)
    {
        using var unexpectedStream = result.IsSuccess ? result.Value : null;
        result.IsFailed.ShouldBeTrue();
        result.Problem.StatusCode.ShouldBe((int)status);
    }

    private static async Task<Stream> OpenVerifiedAsync(IStorage storage, string key, byte[] bytes, CancellationToken token)
    {
        var result = await storage.ReadVerifiedAsync(key, bytes.LongLength, Digest(bytes), token);
        result.IsSuccess.ShouldBeTrue(result.Problem?.ToString());
        return result.Value.ShouldNotBeNull();
    }

    private static async Task AssertBytesAsync(Stream verified, byte[] expected, CancellationToken token)
    {
        verified.CanSeek.ShouldBeTrue();
        verified.Position.ShouldBe(0);
        verified.Length.ShouldBe(expected.LongLength);
        var actual = new byte[expected.Length];
        await verified.ReadExactlyAsync(actual, token);
        actual.ShouldBe(expected);
        verified.ReadByte().ShouldBe(-1);
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
