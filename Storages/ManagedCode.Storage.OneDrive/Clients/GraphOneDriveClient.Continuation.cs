using System;
using System.IO;

namespace ManagedCode.Storage.OneDrive.Clients;

public partial class GraphOneDriveClient
{
    private const int MaximumContinuationLength = 16 * 1024;

    private static bool TryGetGraphContinuation(string? value, Uri operationUri, out Uri? continuation)
    {
        continuation = null;
        if (value is not { Length: > 0 and <= MaximumContinuationLength } ||
            !Uri.TryCreate(value, UriKind.Absolute, out var link) ||
            !string.Equals(link.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) ||
            !string.Equals(link.IdnHost, operationUri.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            link.Port != operationUri.Port || link.UserInfo.Length != 0 || link.Fragment.Length != 0)
        {
            return false;
        }

        continuation = link;
        return true;
    }

    private static Uri RequireChildrenContinuation(string value, Uri operationUri)
    {
        if (!TryGetGraphContinuation(value, operationUri, out var link) ||
            !string.Equals(link!.AbsolutePath, operationUri.AbsolutePath, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Microsoft Graph returned a continuation outside the current folder.");
        }

        return link!;
    }
}
