namespace LanDrive.Core.Remote;

/// <summary>Helpers for '/'-separated remote paths.</summary>
public static class RemotePath
{
    public const string Root = "/";

    /// <summary>Converts "\a\\b\" or "a/b/" to "/a/b"; resolves "." and ".." without leaving the root.</summary>
    public static string Normalize(string? path)
    {
        if (string.IsNullOrEmpty(path)) return Root;
        var parts = new List<string>();
        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return parts.Count == 0 ? Root : "/" + string.Join('/', parts);
    }

    public static string Combine(string directory, string name)
    {
        directory = Normalize(directory);
        return directory == Root ? "/" + name.Trim('/') : directory + "/" + name.Trim('/');
    }

    /// <summary>Parent directory; the parent of the root is the root.</summary>
    public static string GetParent(string path)
    {
        path = Normalize(path);
        int i = path.LastIndexOf('/');
        return i <= 0 ? Root : path[..i];
    }

    public static string GetName(string path)
    {
        path = Normalize(path);
        return path == Root ? "" : path[(path.LastIndexOf('/') + 1)..];
    }

    public static bool IsRoot(string path) => Normalize(path) == Root;

    /// <summary>Joins a server-side base folder (as entered by the user) with a path relative to it.</summary>
    public static string Join(string? basePath, string path)
    {
        string b = string.IsNullOrWhiteSpace(basePath) ? "" : basePath.Replace('\\', '/').TrimEnd('/');
        string p = Normalize(path);
        if (b.Length == 0) return p;
        if (!b.StartsWith('/') && !b.StartsWith('~')) b = "/" + b;
        return p == Root ? (b.Length == 0 ? Root : b) : b + p;
    }

    /// <summary>True if <paramref name="path"/> equals <paramref name="directory"/> or lies inside it.</summary>
    public static bool IsSameOrInside(string path, string directory)
    {
        path = Normalize(path);
        directory = Normalize(directory);
        if (directory == Root) return true;
        return string.Equals(path, directory, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase);
    }
}
