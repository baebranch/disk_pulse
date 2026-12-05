using DiskPulse.Core;
using System.Text.RegularExpressions;

namespace DiskPulse.Mcp;

/// <summary>Read-only helpers over a <see cref="ScanNode"/> tree. Callers must hold the session gate.</summary>
internal static class TreeQueries
{
    private const int CancellationCheckInterval = 4096;

    public static string TrimPath(string path)
    {
        var root = Path.GetPathRoot(path);
        return root is not null && path.Length == root.Length ? path : path.TrimEnd('\\', '/');
    }

    public static bool IsSameOrUnder(string path, string ancestor)
    {
        var p = TrimPath(path);
        var a = TrimPath(ancestor);
        if (p.Equals(a, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = a.EndsWith('\\') || a.EndsWith('/') ? a : a + Path.DirectorySeparatorChar;
        return p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Finds the scanned node for a path, or the root when no path is supplied.</summary>
    public static ScanNode Find(ScanNode root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return root;
        string target;
        try { target = TrimPath(Path.GetFullPath(path)); }
        catch (Exception ex) { throw new McpToolException($"'{path}' is not a valid path: {ex.Message}"); }

        var current = root;
        while (true)
        {
            if (current.FullPath.Length > 0 && TrimPath(current.FullPath).Equals(target, StringComparison.OrdinalIgnoreCase))
                return current;

            ScanNode? next = null;
            foreach (var child in current.Children)
            {
                if (child.FullPath.Length == 0) continue;
                if (IsSameOrUnder(target, child.FullPath)) { next = child; break; }
            }
            if (next is null)
                throw new McpToolException($"'{target}' was not found in this scan. It may be outside the scanned locations, " +
                                           "filtered out by minFileBytes, or not present when the scan ran.");
            current = next;
        }
    }

    /// <summary>Depth-first enumeration of every node below <paramref name="start"/>, excluding the start node.</summary>
    public static IEnumerable<ScanNode> Descendants(ScanNode start, CancellationToken token)
    {
        var stack = new Stack<ScanNode>();
        stack.Push(start);
        var visited = 0;
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            foreach (var child in node.Children)
            {
                if (++visited % CancellationCheckInterval == 0) token.ThrowIfCancellationRequested();
                yield return child;
                if (child.IsDirectory && child.Children.Count > 0) stack.Push(child);
            }
        }
    }

    public static string KindOf(ScanNode node) =>
        node.IsReconciliation ? "unaccounted" : node.IsInaccessible ? "inaccessible" : node.IsDirectory ? "directory" : "file";

    public static string ByteText(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return unit == 0 ? $"{value:N0} B" : $"{value:N1} {units[unit]}";
    }

    public static object Describe(ScanNode node, long? parentBytes = null) => new
    {
        name = node.Name,
        path = node.FullPath,
        type = KindOf(node),
        sizeBytes = node.SizeBytes,
        size = ByteText(node.SizeBytes),
        percentOfParent = parentBytes is > 0 ? Math.Round(node.SizeBytes * 100.0 / parentBytes.Value, 1) : (double?)null,
        files = node.IsDirectory ? node.FileCount : (long?)null,
        directories = node.IsDirectory ? node.DirectoryCount : (long?)null
    };

    public static HashSet<string>? NormalizeExtensions(IReadOnlyList<string> extensions)
    {
        if (extensions.Count == 0) return null;
        return extensions.Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => "." + e.Trim().TrimStart('.').ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Builds a name matcher for substring, glob (<c>*</c>, <c>?</c>, <c>**</c>) or regex queries.</summary>
    public static Func<string, bool> BuildMatcher(string query, string mode)
    {
        switch (mode)
        {
            case "substring":
                return text => text.Contains(query, StringComparison.OrdinalIgnoreCase);
            case "glob":
            {
                var pattern = new System.Text.StringBuilder("^");
                for (var i = 0; i < query.Length; i++)
                {
                    var c = query[i];
                    if (c == '*' && i + 1 < query.Length && query[i + 1] == '*') { pattern.Append(".*"); i++; }
                    else if (c == '*') pattern.Append(@"[^\\/]*");
                    else if (c == '?') pattern.Append(@"[^\\/]");
                    else pattern.Append(Regex.Escape(c.ToString()));
                }
                var regex = new Regex(pattern.Append('$').ToString(),
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
                return regex.IsMatch;
            }
            case "regex":
                try
                {
                    // NonBacktracking guarantees linear-time matching, so a hostile pattern cannot stall the app.
                    var regex = new Regex(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
                    return regex.IsMatch;
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    throw new McpToolException($"Invalid or unsupported regular expression (lookarounds and backreferences are not supported): {ex.Message}");
                }
            default:
                throw new McpToolException("mode must be 'substring', 'glob' or 'regex'.");
        }
    }

    /// <summary>Keeps the <paramref name="count"/> largest items from a sequence using a bounded min-heap.</summary>
    public static List<ScanNode> TopBySize(IEnumerable<ScanNode> nodes, int count)
    {
        var heap = new PriorityQueue<ScanNode, long>();
        foreach (var node in nodes)
        {
            if (heap.Count < count) heap.Enqueue(node, node.SizeBytes);
            else if (heap.TryPeek(out _, out var smallest) && node.SizeBytes > smallest)
                heap.EnqueueDequeue(node, node.SizeBytes);
        }
        var result = new List<ScanNode>(heap.Count);
        while (heap.TryDequeue(out var node, out _)) result.Add(node);
        result.Reverse();
        return result;
    }
}
