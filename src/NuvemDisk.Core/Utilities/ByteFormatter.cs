namespace NuvemDisk.Core.Utilities;

public static class ByteFormatter
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        double value = bytes;
        int unitIndex = 0;
        while (value >= 1024.0 && unitIndex < Units.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{bytes} B"
            : $"{value:0.##} {Units[unitIndex]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0) return "0 B/s";
        return $"{FormatBytes((long)bytesPerSecond)}/s";
    }

    public static string FormatEta(TimeSpan? eta)
    {
        if (!eta.HasValue || eta.Value <= TimeSpan.Zero)
            return "—";
        var t = eta.Value;
        if (t.TotalHours >= 1)
            return $"{(int)t.TotalHours}h {t.Minutes:D2}m";
        if (t.TotalMinutes >= 1)
            return $"{t.Minutes}m {t.Seconds:D2}s";
        return $"{Math.Max(1, t.Seconds)}s";
    }
}

public static class PathHelper
{
    public static string NormalizeVirtualPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "/";

        var normalized = path.Replace('\\', '/').Trim();
        if (!normalized.StartsWith('/'))
            normalized = "/" + normalized;

        while (normalized.Contains("//", StringComparison.Ordinal))
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);

        if (normalized.Length > 1 && normalized.EndsWith('/'))
            normalized = normalized.TrimEnd('/');

        return normalized;
    }

    public static (string ParentPath, string Name) SplitPath(string virtualPath)
    {
        var norm = NormalizeVirtualPath(virtualPath);
        if (norm == "/")
            return ("/", string.Empty);

        var idx = norm.LastIndexOf('/');
        if (idx <= 0)
            return ("/", norm[1..]);

        return (norm[..idx], norm[(idx + 1)..]);
    }

    public static string CombineVirtualPath(string parentPath, string name)
    {
        var normParent = NormalizeVirtualPath(parentPath);
        var cleanName = name.Trim('/', '\\');
        return normParent == "/" ? $"/{cleanName}" : $"{normParent}/{cleanName}";
    }
}
