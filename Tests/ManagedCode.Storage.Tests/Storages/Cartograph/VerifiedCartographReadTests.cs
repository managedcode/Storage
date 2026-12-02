using System;
using System.Security.Cryptography;
using System.Threading.Tasks;
using ManagedCode.Storage.Core;
using Shouldly;
using Xunit;

namespace ManagedCode.Storage.Tests.Storages.Cartograph;

public sealed class VerifiedCartographReadTests
{
    [Fact]
    public async Task ReadVerifiedAsync_VerifiesMultiRecordAndEmptyArtifactEntries()
    {
        using var fixture = new CartographArtifactFixture();
        using IStorage storage = fixture.CreateStorage();
        var token = TestContext.Current.CancellationToken;
        foreach (var key in new[] { "reports/large.bin", "reports/empty.txt" })
        {
            await VerifiedStorageReadScenarios.VerifyExistingObjectAsync(storage, key, fixture.Files[key], token);
        }

        const string missingKey = "reports/missing.bin";
        var providerMissing = await storage.GetStreamAsync(missingKey, token);
        providerMissing.IsFailed.ShouldBeTrue();
        var missing = await storage.ReadVerifiedAsync(missingKey, 0, Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())), token);
        missing.IsFailed.ShouldBeTrue();
        missing.Problem.StatusCode.ShouldBe(providerMissing.Problem.StatusCode);
    }
}
