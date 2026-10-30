namespace Overreach;

/// <summary>Boundary checks for filesystem tools. Blocks symlinks/junctions/mount-point reparse paths.</summary>
public sealed class PathGuard
{
    private readonly List<FolderRule> rules;
    private readonly string dataRoot;
    public static readonly StringComparison Cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public static readonly StringComparer Comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public PathGuard(AgentSettings settings, string dataDirectory)
    {
        rules = settings.Folders;
        dataRoot = Path.GetFullPath(dataDirectory);
    }

    public static bool IsWithin(string path, string root)
    {
        string r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return path.Equals(r, Cmp) || path.StartsWith(
            Path.EndsInDirectorySeparator(r) ? r : r + Path.DirectorySeparatorChar, Cmp);
    }

    public static AccessLevel AccessAt(string path, IEnumerable<FolderRule> rules) => rules
        .Where(r => IsWithin(path, r.Path)).OrderByDescending(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Path)).Length)
        .Select(r => r.Access).FirstOrDefault();

    public string Check(string requested, bool requireExists = true, AccessLevel access = AccessLevel.Read)
    {
        if (string.IsNullOrWhiteSpace(requested) || !Path.IsPathFullyQualified(requested))
            throw new UnauthorizedAccessException("An absolute path is required.");
        string full = Path.GetFullPath(requested);
        if (OperatingSystem.IsWindows() && (full.StartsWith(@"\\") || full[2..].Contains(':') || full.Contains('~') || full.Split('\\').Any(s => s.EndsWith('.') || s.EndsWith(' '))))
            throw new UnauthorizedAccessException("Device, UNC, alternate stream, short-name and ambiguous paths are blocked.");
        if (IsWithin(full, dataRoot))
            throw new UnauthorizedAccessException("Agent settings and credentials are not accessible through MCP.");
        if (AccessAt(full, rules) < access)
            throw new UnauthorizedAccessException("This connection does not have the required folder permission.");

        // Also check any existing parent components. Relative path traversal is removed by GetFullPath.
        // Reparse points could otherwise lead from an authorized directory to an unauthorized directory.
        string? current = Path.GetPathRoot(full);
        if (current is null) throw new UnauthorizedAccessException("Invalid drive.");
        string relative = Path.GetRelativePath(current, full);
        if (relative != ".")
        {
            foreach (string component in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, component);
                if (File.Exists(current) || Directory.Exists(current))
                {
                    var attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        throw new UnauthorizedAccessException("Symlinks, junctions and reparse points are blocked.");
                }
            }
        }
        if (requireExists && !File.Exists(full) && !Directory.Exists(full))
            throw new FileNotFoundException("Path does not exist.", full);
        return full;
    }
}
