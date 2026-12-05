namespace Jalium.Works.Engine;

internal static class TextPictureLinks
{
    internal static string? Normalize(string? target)
    {
        if (target is not { Length: > 0 and <= 4096 } ||
            target != target.Trim() || target[0] is '#' or '?' || target.Any(char.IsControl))
            return null;

        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute))
        {
            if (absolute.IsFile)
                return absolute.AbsoluteUri;
            if (absolute.Scheme is "http" or "https" && absolute.Host.Length != 0 && absolute.UserInfo.Length == 0)
                return absolute.AbsoluteUri;
            return null;
        }

        var relative = target.Replace('\\', '/');
        if (relative.StartsWith("//", StringComparison.Ordinal) || relative.Contains(':') ||
            !Uri.TryCreate(relative, UriKind.Relative, out _))
            return null;
        return relative.Replace(" ", "%20", StringComparison.Ordinal);
    }

    internal static Uri? Resolve(string target, string? documentPath)
    {
        if (Normalize(target) is not { } normalized) return null;
        if (Uri.TryCreate(normalized, UriKind.Absolute, out var absolute)) return absolute;
        if (documentPath is null || !Path.IsPathFullyQualified(documentPath)) return null;

        // Resolving against an implicit Windows file URI treats an escaped relative path as literal text.
        var baseUri = new Uri(new Uri(documentPath).AbsoluteUri, UriKind.Absolute);
        return Uri.TryCreate(baseUri, normalized, out var resolved) ? resolved : null;
    }
}
