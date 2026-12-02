using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Shouldly;
using static Microsoft.Playwright.Assertions;

namespace ManagedCode.Storage.Tests.Storages.Browser;

internal static class BrowserVerifiedStorageScenarios
{
    internal static async Task ReadVerifiedAsync_UsesCurrentOpfsBytesAsync(BrowserPlaywrightHostFixtureBase fixture)
    {
        const string original = "alpha";
        const string updated = "bravo";
        const string fileName = "verified.txt";
        var directory = $"verified-{Guid.NewGuid():N}";
        var key = $"{directory}/{fileName}";
        await using var context = await fixture.CreateContextAsync();
        var page = await context.NewPageAsync();
        await BrowserStoragePage.OpenPlaygroundAsync(page);
        await BrowserStoragePage.FillInputsAsync(page, directory, fileName, original);
        await SaveAsync(page, key);
        (await BrowserStoragePage.ReadPayloadStoreAsync(page, fixture, key)).ShouldBe("opfs");

        await SetExpectedAsync(page, original);
        await ReadAndAssertAsync(page, "verified-read", original);

        await SetExpectedAsync(page, original[..^1]);
        await ReadAndAssertAsync(page, "verified-rejected:409", string.Empty);

        await page.FillAsync("#content-input", updated);
        await SaveAsync(page, key);
        await SetExpectedAsync(page, original);
        await ReadAndAssertAsync(page, "verified-rejected:409", string.Empty);

        await SetExpectedAsync(page, updated);
        await page.ClickAsync("#cancel-verified-button");
        await Expect(page.Locator("#status-output")).ToHaveTextAsync("verified-canceled");
        await Expect(page.Locator("#loaded-output")).ToHaveTextAsync(string.Empty);
        await ReadAndAssertAsync(page, "verified-read", updated);
    }

    private static async Task SetExpectedAsync(IPage page, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        await page.FillAsync("#verified-length-input", bytes.LongLength.ToString(CultureInfo.InvariantCulture));
        await page.FillAsync("#verified-digest-input", Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static async Task SaveAsync(IPage page, string key)
    {
        await page.ClickAsync("#save-text-button");
        await Expect(page.Locator("#status-output")).ToHaveTextAsync($"saved:{key}");
    }

    private static async Task ReadAndAssertAsync(IPage page, string status, string content)
    {
        await page.ClickAsync("#load-verified-button");
        await Expect(page.Locator("#status-output")).ToHaveTextAsync(status);
        await Expect(page.Locator("#loaded-output")).ToHaveTextAsync(content);
    }
}
