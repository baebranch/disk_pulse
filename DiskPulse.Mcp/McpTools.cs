using DiskPulse.Core;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiskPulse.Mcp;

public sealed record McpTool(
    string Name,
    string Title,
    string Description,
    JsonObject InputSchema,
    bool ReadOnly,
    Func<ToolArguments, CancellationToken, Task<object>> Execute);

/// <summary>Typed accessors over a tool call's <c>arguments</c> object with range validation.</summary>
public readonly struct ToolArguments(JsonElement element)
{
    private bool TryGet(string name, out JsonElement value)
    {
        value = default;
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value) &&
               value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    }

    public string? String(string name) =>
        TryGet(name, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : throw Invalid(name, "a string")) : null;

    public string Required(string name) =>
        String(name) is { Length: > 0 } text ? text : throw new McpToolException($"'{name}' is required.");

    public bool Bool(string name, bool fallback) =>
        TryGet(name, out var v)
            ? v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : throw Invalid(name, "a boolean")
            : fallback;

    public long? Long(string name, long min = 0, long max = long.MaxValue)
    {
        if (!TryGet(name, out var v)) return null;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var number)) throw Invalid(name, "an integer");
        if (number < min || number > max) throw new McpToolException($"'{name}' must be between {min} and {max}.");
        return number;
    }

    public double Double(string name, double fallback, double min, double max)
    {
        if (!TryGet(name, out var v)) return fallback;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out var number)) throw Invalid(name, "a number");
        return number >= min && number <= max ? number : throw new McpToolException($"'{name}' must be between {min} and {max}.");
    }

    public int Int(string name, int fallback, int min, int max) => (int)(Long(name, min, max) ?? fallback);

    public string Choice(string name, string fallback, params string[] allowed)
    {
        var value = (String(name) ?? fallback).ToLowerInvariant();
        return allowed.Contains(value) ? value : throw new McpToolException($"'{name}' must be one of: {string.Join(", ", allowed)}.");
    }

    public IReadOnlyList<string> Strings(string name)
    {
        if (!TryGet(name, out var v)) return [];
        if (v.ValueKind == JsonValueKind.String) return [v.GetString()!];
        if (v.ValueKind != JsonValueKind.Array) throw Invalid(name, "an array of strings");
        return v.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : throw Invalid(name, "an array of strings"))
            .ToList();
    }

    private static McpToolException Invalid(string name, string expected) => new($"'{name}' must be {expected}.");
}

public static class McpToolRegistry
{
    private const int MaxResults = 500;

    public static IReadOnlyList<McpTool> Create(DiskAnalysisService service) =>
    [
        ListDrives(),
        StartScan(service),
        ScanStatus(service),
        CancelScan(service),
        ListScans(service),
        SpaceSummary(service),
        FindSpaceHogs(service),
        ListDirectory(service),
        FindLargest(service),
        SearchFiles(service),
        SummarizeByExtension(service)
    ];

    private static JsonObject Schema(string properties, params string[] required) =>
        JsonNode.Parse($$"""
        {"type":"object","properties":{{{properties}}},"required":{{JsonSerializer.Serialize(required)}},"additionalProperties":false}
        """)!.AsObject();

    private const string ScanId = """
        "scanId":{"type":"string","description":"Scan to query (see list_scans). Defaults to the newest scan from this run, or the most recent saved scan (also 'saved' or 'saved:<path>')."}
        """;
    private const string PathProp = """
        "path":{"type":"string","description":"Absolute path of a scanned folder to restrict the query to. Defaults to the scan root."}
        """;

    private static McpTool ListDrives() => new("list_drives", "List drives",
        "List mounted drives with total, used and free capacity. Use this first to decide what to scan.",
        Schema(""), true, (_, _) => Task.FromResult<object>(new
        {
            drives = DiskScanner.DiscoverDrives().Select(d => new
            {
                name = d.Name.TrimEnd('\\'), path = d.RootPath, format = d.Format, ready = d.IsReady,
                totalBytes = d.TotalBytes, usedBytes = Math.Max(0, d.TotalBytes - d.FreeBytes), freeBytes = d.FreeBytes,
                total = TreeQueries.ByteText(d.TotalBytes), used = TreeQueries.ByteText(Math.Max(0, d.TotalBytes - d.FreeBytes)),
                free = TreeQueries.ByteText(d.FreeBytes),
                percentUsed = d.TotalBytes > 0 ? Math.Round((d.TotalBytes - d.FreeBytes) * 100.0 / d.TotalBytes, 1) : 0
            })
        }));

    private static McpTool StartScan(DiskAnalysisService service) => new("start_scan", "Start a scan",
        "Start scanning one or more drives or folders in the background and return a scanId immediately. " +
        "Poll get_scan_status until the state is 'completed'; query tools also work on partial results while running. " +
        "Only one scan runs at a time. Scanning only measures sizes; it never modifies files.",
        Schema("""
            "paths":{"type":"array","items":{"type":"string"},"minItems":1,"maxItems":8,"description":"Absolute drive or folder paths, e.g. ['C:\\'] or ['D:\\Projects']."},
            "includeHidden":{"type":"boolean","description":"Include hidden and system files. Default true."},
            "minFileBytes":{"type":"integer","minimum":0,"description":"Omit files smaller than this from the stored tree (their size still counts toward folder totals). Default 0 keeps every file searchable."}
            """, "paths"),
        false, (args, _) =>
        {
            var session = service.StartScan(args.Strings("paths"), args.Bool("includeHidden", true), args.Long("minFileBytes") ?? 0);
            return Task.FromResult<object>(new
            {
                scanId = session.Id, state = session.State.ToString().ToLowerInvariant(), paths = session.Paths,
                note = "Scan started. Call get_scan_status with this scanId to follow progress."
            });
        });

    private static McpTool ScanStatus(DiskAnalysisService service) => new("get_scan_status", "Get scan status",
        "Report progress for a scan: state, elapsed time, files and folders visited, bytes counted so far and percent complete when scanning whole drives.",
        Schema(ScanId), true, (args, _) =>
        {
            var session = service.Resolve(args.String("scanId"));
            return Task.FromResult(StatusOf(session));
        });

    private static McpTool CancelScan(DiskAnalysisService service) => new("cancel_scan", "Cancel a scan",
        "Cancel the running scan. Results gathered so far remain queryable.",
        Schema(ScanId), false, (args, _) =>
        {
            var session = service.CancelScan(args.String("scanId"));
            return Task.FromResult<object>(new { scanId = session.Id, message = "Cancellation requested. Partial results remain available." });
        });

    private static McpTool ListScans(DiskAnalysisService service) => new("list_scans", "List scans",
        "List scans available to query: scans started in this run, plus every scan DiskPulse has saved to disk (from the app or earlier MCP runs). " +
        "Use a saved scan's scanId, such as 'saved:C:\\', or 'saved' for the most recent saved scan.",
        Schema(""), true, (_, _) => Task.FromResult<object>(new
        {
            scans = service.ListSessions().Select(StatusOf),
            savedScans = service.ListSavedScans().Select(s => new
            {
                scanId = "saved:" + s.RootPath,
                path = s.RootPath,
                scannedAt = s.ScannedAt,
                totalBytes = s.SizeBytes,
                total = TreeQueries.ByteText(s.SizeBytes),
                filesVisited = s.FilesVisited,
                directoriesVisited = s.DirectoriesVisited,
                inaccessibleEntries = s.InaccessibleEntries,
                includeHidden = s.IncludeHidden,
                hasPreviousScan = s.PreviousFile is not null
            })
        }));

    private static object StatusOf(ScanSession session)
    {
        long bytes, files, directories;
        double? percent = null;
        lock (session.Gate)
        {
            bytes = session.Root.SizeBytes; files = session.Root.FileCount; directories = session.Root.DirectoryCount;
            var roots = session.Root.IsAggregateRoot ? session.Root.Children : [session.Root];
            if (session.State == ScanSessionState.Running && roots.Count > 0 &&
                roots.All(r => r.DriveTotalBytes is > 0 && r.DriveFreeBytes is not null))
            {
                var used = roots.Sum(r => (double)Math.Max(0, r.DriveTotalBytes!.Value - r.DriveFreeBytes!.Value));
                if (used > 0) percent = Math.Round(Math.Clamp(bytes / used * 100, 0, 99), 1);
            }
        }
        if (session.State == ScanSessionState.Completed) percent = 100;
        var elapsed = (session.FinishedAt ?? DateTimeOffset.Now) - session.StartedAt;
        return new
        {
            scanId = session.Id,
            state = session.State.ToString().ToLowerInvariant(),
            source = session.IsSavedSnapshot ? "saved snapshot from the DiskPulse app" : "mcp",
            paths = session.Paths,
            startedAt = session.StartedAt,
            finishedAt = session.FinishedAt,
            elapsedSeconds = session.IsSavedSnapshot ? (double?)null : Math.Round(elapsed.TotalSeconds, 1),
            percentComplete = percent,
            totalBytes = bytes,
            total = TreeQueries.ByteText(bytes),
            files, directories,
            filesVisited = Interlocked.Read(ref session.Summary.FilesVisited),
            inaccessibleEntries = Interlocked.Read(ref session.Summary.InaccessibleEntries),
            includeHidden = session.IncludeHidden,
            backupModeEnabled = session.Summary.BackupPrivilegeEnabled,
            error = session.Error,
            savedToDisk = session.Saved,
            saveError = session.SaveError,
            partial = session.State is ScanSessionState.Running or ScanSessionState.Cancelled or ScanSessionState.Failed
        };
    }

    private static McpTool SpaceSummary(DiskAnalysisService service) => new("get_space_summary", "Space summary",
        "Summarize one scanned location: total size, file and folder counts, drive capacity when it is a whole drive, and its largest children.",
        Schema($$"""{{ScanId}},{{PathProp}},"top":{"type":"integer","minimum":1,"maximum":100,"description":"Number of largest children to list. Default 15."}"""),
        true, (args, token) =>
        {
            var session = service.Resolve(args.String("scanId"));
            var top = args.Int("top", 15, 1, 100);
            lock (session.Gate)
            {
                var node = TreeQueries.Find(session.Root, args.String("path"));
                var children = TreeQueries.TopBySize(node.Children, top);
                return Task.FromResult<object>(new
                {
                    scanId = session.Id, scanState = session.State.ToString().ToLowerInvariant(),
                    location = TreeQueries.Describe(node),
                    drive = node.DriveTotalBytes is { } total && node.DriveFreeBytes is { } free
                        ? new
                        {
                            totalBytes = total, freeBytes = free, usedBytes = Math.Max(0, total - free),
                            total = TreeQueries.ByteText(total), free = TreeQueries.ByteText(free),
                            percentUsed = total > 0 ? Math.Round((total - free) * 100.0 / total, 1) : 0
                        }
                        : null,
                    largestChildren = children.Select(c => TreeQueries.Describe(c, node.SizeBytes)),
                    childCount = node.Children.Count,
                    inaccessibleEntries = session.Summary.InaccessibleEntries,
                    note = session.State == ScanSessionState.Running ? "Scan still running; figures are partial." : null
                });
            }
        });

    private static McpTool FindSpaceHogs(DiskAnalysisService service) => new("find_space_hogs", "Find what is using space",
        "Drill down automatically to answer 'what is actually taking up space?'. From the starting folder it repeatedly follows " +
        "the largest child folder while that child holds at least dominanceThreshold of its parent, then lists the biggest items at the end of that trail.",
        Schema($$"""{{ScanId}},{{PathProp}},"dominanceThreshold":{"type":"number","minimum":0.1,"maximum":1,"description":"Fraction of the parent a child must hold to keep drilling. Default 0.5."},"top":{"type":"integer","minimum":1,"maximum":100,"description":"Items to list at the end of the trail. Default 10."}"""),
        true, (args, token) =>
        {
            var session = service.Resolve(args.String("scanId"));
            var threshold = args.Double("dominanceThreshold", 0.5, 0.1, 1);
            var top = args.Int("top", 10, 1, 100);
            lock (session.Gate)
            {
                var start = TreeQueries.Find(session.Root, args.String("path"));
                var trail = new List<object> { TreeQueries.Describe(start) };
                var node = start;
                while (trail.Count < 64)
                {
                    token.ThrowIfCancellationRequested();
                    var next = node.Children.Where(c => c.IsDirectory && !c.IsReconciliation)
                        .OrderByDescending(c => c.SizeBytes).FirstOrDefault();
                    if (next is null || node.SizeBytes <= 0 || next.SizeBytes < node.SizeBytes * threshold) break;
                    trail.Add(TreeQueries.Describe(next, node.SizeBytes));
                    node = next;
                }

                return Task.FromResult<object>(new
                {
                    scanId = session.Id,
                    trail,
                    heaviestLocation = node.FullPath,
                    largestItemsThere = TreeQueries.TopBySize(node.Children, top).Select(c => TreeQueries.Describe(c, node.SizeBytes)),
                    note = "The trail stops where space is spread across many items; use list_directory or find_largest to look closer."
                });
            }
        });

    private static McpTool ListDirectory(DiskAnalysisService service) => new("list_directory", "List a scanned folder",
        "List the direct children of a scanned folder with sizes, sorted and paged.",
        Schema($$"""{{ScanId}},{{PathProp}},"sortBy":{"type":"string","enum":["size","name","items"],"description":"Default size."},"descending":{"type":"boolean","description":"Default true for size and items, false for name."},"nameContains":{"type":"string","description":"Only include children whose name contains this text."},"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":500,"description":"Default 50."}"""),
        true, (args, token) =>
        {
            var session = service.Resolve(args.String("scanId"));
            var sortBy = args.Choice("sortBy", "size", "size", "name", "items");
            var descending = args.Bool("descending", sortBy != "name");
            var filter = args.String("nameContains");
            var offset = args.Int("offset", 0, 0, int.MaxValue);
            var limit = args.Int("limit", 50, 1, MaxResults);
            lock (session.Gate)
            {
                var node = TreeQueries.Find(session.Root, args.String("path"));
                IEnumerable<ScanNode> children = node.Children;
                if (!string.IsNullOrEmpty(filter))
                    children = children.Where(c => c.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
                Func<ScanNode, IComparable> key = sortBy switch
                {
                    "name" => c => c.Name.ToLowerInvariant(),
                    "items" => c => c.FileCount + c.DirectoryCount,
                    _ => c => c.SizeBytes
                };
                var ordered = (descending ? children.OrderByDescending(key) : children.OrderBy(key)).ToList();
                return Task.FromResult<object>(new
                {
                    scanId = session.Id, location = TreeQueries.Describe(node),
                    totalMatches = ordered.Count, offset,
                    items = ordered.Skip(offset).Take(limit).Select(c => TreeQueries.Describe(c, node.SizeBytes)),
                    hasMore = offset + limit < ordered.Count
                });
            }
        });

    private static McpTool FindLargest(DiskAnalysisService service) => new("find_largest", "Find largest files or folders",
        "Rank the largest files or folders anywhere below a location. Folder results overlap (a parent includes its children); use find_space_hogs for a de-duplicated trail.",
        Schema($$"""{{ScanId}},{{PathProp}},"kind":{"type":"string","enum":["file","directory"],"description":"Default file."},"top":{"type":"integer","minimum":1,"maximum":500,"description":"Default 25."},"minBytes":{"type":"integer","minimum":0},"extensions":{"type":"array","items":{"type":"string"},"description":"Only files with these extensions, e.g. ['iso','vhdx']."}"""),
        true, (args, token) =>
        {
            var session = service.Resolve(args.String("scanId"));
            var kind = args.Choice("kind", "file", "file", "directory");
            var top = args.Int("top", 25, 1, MaxResults);
            var minBytes = args.Long("minBytes") ?? 0;
            var extensions = TreeQueries.NormalizeExtensions(args.Strings("extensions"));
            lock (session.Gate)
            {
                var start = TreeQueries.Find(session.Root, args.String("path"));
                var candidates = TreeQueries.Descendants(start, token).Where(n =>
                    !n.IsReconciliation && n.SizeBytes >= minBytes &&
                    (kind == "directory" ? n.IsDirectory : !n.IsDirectory) &&
                    (extensions is null || (!n.IsDirectory && extensions.Contains(Path.GetExtension(n.Name)))));
                return Task.FromResult<object>(new
                {
                    scanId = session.Id, searchedUnder = start.FullPath, kind,
                    results = TreeQueries.TopBySize(candidates, top).Select(n => TreeQueries.Describe(n, start.SizeBytes))
                });
            }
        });

    private static McpTool SearchFiles(DiskAnalysisService service) => new("search_files", "Search scanned files",
        "Search the scanned file tree by name. Searches saved scan data, not the live disk, so run start_scan first if results may be stale. " +
        "Modes: substring (default), glob (* ? **), or regex.",
        Schema($$"""{{ScanId}},{{PathProp}},"query":{"type":"string","description":"Text, glob or regex to match."},"mode":{"type":"string","enum":["substring","glob","regex"],"description":"Default substring."},"matchOn":{"type":"string","enum":["name","path"],"description":"Match the item name or its full path. Default name."},"kind":{"type":"string","enum":["file","directory","any"],"description":"Default file."},"minBytes":{"type":"integer","minimum":0},"maxBytes":{"type":"integer","minimum":0},"extensions":{"type":"array","items":{"type":"string"} },"sortBy":{"type":"string","enum":["size","name","path"],"description":"Default size, largest first."},"maxResults":{"type":"integer","minimum":1,"maximum":500,"description":"Default 50."}""", "query"),
        true, (args, token) =>
        {
            var session = service.Resolve(args.String("scanId"));
            var query = args.Required("query");
            var matcher = TreeQueries.BuildMatcher(query, args.Choice("mode", "substring", "substring", "glob", "regex"));
            var matchPath = args.Choice("matchOn", "name", "name", "path") == "path";
            var kind = args.Choice("kind", "file", "file", "directory", "any");
            var minBytes = args.Long("minBytes") ?? 0;
            var maxBytes = args.Long("maxBytes") ?? long.MaxValue;
            var extensions = TreeQueries.NormalizeExtensions(args.Strings("extensions"));
            var sortBy = args.Choice("sortBy", "size", "size", "name", "path");
            var maxResults = args.Int("maxResults", 50, 1, MaxResults);
            lock (session.Gate)
            {
                var start = TreeQueries.Find(session.Root, args.String("path"));
                var matches = new List<ScanNode>();
                var totalMatches = 0;
                foreach (var node in TreeQueries.Descendants(start, token))
                {
                    if (node.IsReconciliation || node.SizeBytes < minBytes || node.SizeBytes > maxBytes) continue;
                    if (kind == "file" && node.IsDirectory || kind == "directory" && !node.IsDirectory) continue;
                    if (extensions is not null && (node.IsDirectory || !extensions.Contains(Path.GetExtension(node.Name)))) continue;
                    if (!matcher(matchPath ? node.FullPath : node.Name)) continue;
                    totalMatches++;
                    // Keep a bounded pool so a broad query cannot exhaust memory; sorting happens on the pool.
                    if (matches.Count < 20_000) matches.Add(node);
                }

                IEnumerable<ScanNode> sorted = sortBy switch
                {
                    "name" => matches.OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase),
                    "path" => matches.OrderBy(n => n.FullPath, StringComparer.OrdinalIgnoreCase),
                    _ => matches.OrderByDescending(n => n.SizeBytes)
                };
                var page = sorted.Take(maxResults).ToList();
                return Task.FromResult<object>(new
                {
                    scanId = session.Id, searchedUnder = start.FullPath, query, totalMatches,
                    returned = page.Count,
                    matchedBytes = matches.Sum(n => n.SizeBytes),
                    results = page.Select(n => TreeQueries.Describe(n)),
                    note = totalMatches > matches.Count ? "Very large match set; narrow the query for complete results." : null,
                    scanState = session.State == ScanSessionState.Running ? "running (results are partial)" : null
                });
            }
        });

    private static McpTool SummarizeByExtension(DiskAnalysisService service) => new("summarize_by_extension", "Space by file type",
        "Group files below a location by extension and report file counts and bytes, largest first. Shows which kinds of files use space.",
        Schema($$"""{{ScanId}},{{PathProp}},"top":{"type":"integer","minimum":1,"maximum":200,"description":"Default 20."}"""),
        true, (args, token) =>
        {
            var session = service.Resolve(args.String("scanId"));
            var top = args.Int("top", 20, 1, 200);
            lock (session.Gate)
            {
                var start = TreeQueries.Find(session.Root, args.String("path"));
                var groups = new Dictionary<string, (long Count, long Bytes)>(StringComparer.OrdinalIgnoreCase);
                foreach (var node in TreeQueries.Descendants(start, token))
                {
                    if (node.IsDirectory || node.IsReconciliation) continue;
                    var extension = Path.GetExtension(node.Name);
                    if (extension.Length == 0) extension = "(none)";
                    groups.TryGetValue(extension, out var current);
                    groups[extension] = (current.Count + 1, current.Bytes + node.SizeBytes);
                }

                var total = groups.Values.Sum(g => g.Bytes);
                return Task.FromResult<object>(new
                {
                    scanId = session.Id, searchedUnder = start.FullPath, distinctExtensions = groups.Count,
                    totalFileBytes = total, totalFiles = groups.Values.Sum(g => g.Count),
                    extensions = groups.OrderByDescending(g => g.Value.Bytes).Take(top).Select(g => new
                    {
                        extension = g.Key, files = g.Value.Count, sizeBytes = g.Value.Bytes,
                        size = TreeQueries.ByteText(g.Value.Bytes),
                        percentOfFiles = total > 0 ? Math.Round(g.Value.Bytes * 100.0 / total, 1) : 0
                    })
                });
            }
        });
}
