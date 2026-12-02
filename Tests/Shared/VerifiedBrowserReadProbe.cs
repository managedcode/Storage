using ManagedCode.Storage.Core;

namespace ManagedCode.Storage.StorageBrowserFixtures;

internal static class VerifiedBrowserReadProbe
{
    internal static async Task<(string Status, string Content)> ReadAsync(IStorage storage, string key, long length, string digest,
        bool cancelBeforeRead)
    {
        try
        {
            var token = new CancellationToken(canceled: cancelBeforeRead);
            var result = await storage.ReadVerifiedAsync(key, length, digest, token);
            if (result.IsFailed)
            {
                return ($"verified-rejected:{result.Problem.StatusCode}", string.Empty);
            }

            await using var snapshot = result.Value;
            using var reader = new StreamReader(snapshot, leaveOpen: true);
            return ("verified-read", await reader.ReadToEndAsync(token));
        }
        catch (OperationCanceledException) when (cancelBeforeRead)
        {
            return ("verified-canceled", string.Empty);
        }
    }
}
