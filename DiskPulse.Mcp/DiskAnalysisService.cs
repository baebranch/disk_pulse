using DiskPulse.Core;

namespace DiskPulse.Mcp;

public enum ScanSessionState { Running, Completed, Cancelled, Failed }

/// <summary>Raised for problems a client can act on. The message is returned verbatim as a tool error.</summary>
public sealed class McpToolException(string message) : Exception(message);

/// <summary>One scan started through MCP, or the read-only snapshot restored from DiskPulse's saved scans.</summary>
public sealed class ScanSession
{
    private volatile ScanSessionState _state = ScanSessionState.Running;

    public required string Id { get; init; }
    public required IReadOnlyList<string> Paths { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required bool IncludeHidden { get; init; }
    public required long MinimumBytes { get; init; }
    public required ScanNode Root { get; init; }
    public required ScanSummary Summary { get; init; }
    /// <summary>Lock that must be held while reading <see cref="Root"/> (the scanner's SyncRoot for live scans).</summary>
    public required object Gate { get; init; }
    public bool IsSavedSnapshot { get; init; }
    public CancellationTokenSource? Cancellation { get; init; }

    public ScanSessionState State { get => _state; set => _state = value; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Error { get; set; }
    /// <summary>Set when a completed scan could not be written to the saved-scan cache.</summary>
    public string? SaveError { get; set; }
    /// <summary>True once a completed scan has been written to the saved-scan cache.</summary>
    public bool Saved { get; set; }
}

/// <summary>Owns scan sessions for the MCP server and resolves which result a tool call operates on.</summary>
public sealed class DiskAnalysisService
{
    private const int MaxSessions = 5;
    private const int MaxPathsPerScan = 8;
    private static readonly TimeSpan SavedSnapshotLifetime = TimeSpan.FromSeconds(60);
    private const string SavedPrefix = "saved:";

    private readonly object _gate = new();
    private readonly List<ScanSession> _sessions = [];
    private readonly Dictionary<string, (ScanSession? Session, DateTimeOffset LoadedAt)> _savedCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<McpServerOptions> _options;
    private int _nextId;

    public DiskAnalysisService(Func<McpServerOptions> options) => _options = options;

    /// <summary>Scans started through MCP during this run (newest first).</summary>
    public IReadOnlyList<ScanSession> ListSessions()
    {
        lock (_gate) return _sessions.OrderByDescending(s => s.StartedAt).ToList();
    }

    /// <summary>Scans saved to disk by DiskPulse, including ones from earlier runs. Reads only the small index.</summary>
    public IReadOnlyList<SavedScanInfo> ListSavedScans() =>
        ScanCacheStore.LoadIndex().Roots.OrderByDescending(r => r.ScannedAt).ToList();

    /// <summary>
    /// Resolves a scan id. Without an id the newest scan from this run wins, then the most recent saved
    /// batch. <c>saved</c> is that batch; <c>saved:&lt;path&gt;</c> is one saved root (see list_scans).
    /// </summary>
    public ScanSession Resolve(string? scanId)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(scanId))
            {
                if (string.Equals(scanId, "saved", StringComparison.OrdinalIgnoreCase))
                    return LoadSavedBatch() ?? throw new McpToolException("DiskPulse has no saved scan results yet.");
                if (scanId.StartsWith(SavedPrefix, StringComparison.OrdinalIgnoreCase))
                    return LoadSavedRoot(scanId[SavedPrefix.Length..])
                        ?? throw new McpToolException($"No readable saved scan for '{scanId[SavedPrefix.Length..]}'. Use list_scans to see saved scans.");
                return _sessions.FirstOrDefault(s => string.Equals(s.Id, scanId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new McpToolException($"Unknown scanId '{scanId}'. Use list_scans to see available scans.");
            }

            return _sessions.OrderByDescending(s => s.StartedAt).FirstOrDefault()
                ?? LoadSavedBatch()
                ?? throw new McpToolException("No scan results are available. Call start_scan first.");
        }
    }

    public ScanSession StartScan(IReadOnlyList<string> paths, bool includeHidden, long minimumBytes)
    {
        var options = _options();
        if (!options.AllowStartScans)
            throw new McpToolException("Starting scans over MCP is disabled in DiskPulse settings. Existing results can still be queried.");
        if (paths.Count is 0 or > MaxPathsPerScan)
            throw new McpToolException($"Provide between 1 and {MaxPathsPerScan} paths.");

        var fullPaths = new List<string>();
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw))
                throw new McpToolException($"'{raw}' is not a fully qualified path (for example C:\\ or C:\\Users).");
            string full;
            try { full = Path.GetFullPath(raw); }
            catch (Exception ex) { throw new McpToolException($"'{raw}' is not a valid path: {ex.Message}"); }
            if (!Directory.Exists(full) && !File.Exists(full))
                throw new McpToolException($"Path does not exist or is not accessible: {full}");
            if (!IsAllowed(full, options.ScanRoots))
                throw new McpToolException($"Scanning '{full}' is not permitted by the allowed scan folders in DiskPulse settings.");
            fullPaths.Add(full);
        }

        lock (_gate)
        {
            if (_sessions.FirstOrDefault(s => s.State == ScanSessionState.Running) is { } running)
                throw new McpToolException($"Scan '{running.Id}' is still running. Wait for it or call cancel_scan first.");

            var scanner = new DiskScanner();
            var cancellation = new CancellationTokenSource();
            LiveScan live;
            try { live = scanner.StartScan(fullPaths, new ScanOptions(includeHidden, Math.Max(0, minimumBytes)), cancellation.Token); }
            catch (Exception ex) { throw new McpToolException($"Could not start scan: {ex.Message}"); }

            var session = new ScanSession
            {
                Id = $"scan-{++_nextId}",
                Paths = fullPaths,
                StartedAt = DateTimeOffset.Now,
                IncludeHidden = includeHidden,
                MinimumBytes = Math.Max(0, minimumBytes),
                Root = live.Root,
                Summary = live.Summary,
                Gate = scanner.SyncRoot,
                Cancellation = cancellation
            };
            _sessions.Add(session);
            while (_sessions.Count > MaxSessions)
            {
                var oldest = _sessions.Where(s => s.State != ScanSessionState.Running).OrderBy(s => s.StartedAt).FirstOrDefault();
                if (oldest is null) break;
                _sessions.Remove(oldest);
            }

            _ = ObserveAsync(session, live);
            return session;
        }
    }

    public ScanSession CancelScan(string? scanId)
    {
        var session = scanId is null
            ? ListSessions().FirstOrDefault(s => s.State == ScanSessionState.Running)
                ?? throw new McpToolException("No scan is currently running.")
            : Resolve(scanId);
        if (session.State != ScanSessionState.Running)
            throw new McpToolException($"Scan '{session.Id}' is not running (state: {session.State}).");
        session.Cancellation?.Cancel();
        return session;
    }

    /// <summary>Cancels any running scan; used when the server stops.</summary>
    public void CancelAll()
    {
        lock (_gate)
            foreach (var session in _sessions.Where(s => s.State == ScanSessionState.Running))
                session.Cancellation?.Cancel();
    }

    private static async Task ObserveAsync(ScanSession session, LiveScan live)
    {
        try
        {
            await live.Completion.ConfigureAwait(false);
            session.State = ScanSessionState.Completed;
        }
        catch (OperationCanceledException) { session.State = ScanSessionState.Cancelled; } // DiskScanner logs it
        catch (Exception ex)
        {
            AppLog.Error("Mcp", $"MCP scan {session.Id} failed", ex);
            session.Error = ex.Message;
            session.State = ScanSessionState.Failed;
        }
        finally { session.FinishedAt = DateTimeOffset.Now; }

        // Only complete scans are persisted; a cancelled or failed scan must not replace good saved results.
        if (session.State == ScanSessionState.Completed)
            await Task.Run(() => Persist(session)).ConfigureAwait(false);
    }

    /// <summary>Writes each scanned root to the shared saved-scan cache so results survive a restart
    /// and are visible to the DiskPulse app. Failures are recorded on the session, not thrown.</summary>
    private static void Persist(ScanSession session)
    {
        try
        {
            var scannedAt = session.FinishedAt ?? DateTimeOffset.Now;
            IReadOnlyList<ScanNode> roots;
            lock (session.Gate) roots = session.Root.IsAggregateRoot ? session.Root.Children.ToList() : [session.Root];
            foreach (var root in roots)
                ScanCacheStore.SaveRoot(root, session.Gate, scannedAt, session.IncludeHidden,
                    session.Summary.FilesVisited, session.Summary.DirectoriesVisited, session.Summary.InaccessibleEntries);
            session.Saved = true;
        }
        catch (Exception ex)
        {
            AppLog.Error("Mcp", $"MCP scan {session.Id} completed but could not be saved", ex);
            session.SaveError = ex.Message;
        }
    }

    private ScanSession? LoadSavedBatch()
    {
        if (TryGetCached("batch", out var cached)) return cached;

        var roots = ScanCacheStore.LoadIndex().Roots;
        if (roots.Count == 0) return Cache("batch", null);

        // Roots saved by one scan share a timestamp, so the newest batch is the most recent scan as a whole.
        var newest = roots.Max(r => r.ScannedAt);
        var infos = roots.Where(r => newest - r.ScannedAt <= TimeSpan.FromSeconds(2)).ToList();
        return Cache("batch", BuildSavedSession("saved", infos));
    }

    private ScanSession? LoadSavedRoot(string path)
    {
        string normalized;
        try { normalized = TreeQueries.TrimPath(Path.GetFullPath(path)); }
        catch (Exception ex)
        {
            AppLog.Info("Mcp", $"Saved scan lookup for invalid path '{path}': {ex.Message}");
            return null;
        }

        var key = SavedPrefix + normalized;
        if (TryGetCached(key, out var cached)) return cached;
        var info = ScanCacheStore.LoadIndex().Roots.FirstOrDefault(r =>
            string.Equals(TreeQueries.TrimPath(r.RootPath), normalized, StringComparison.OrdinalIgnoreCase));
        return Cache(key, info is null ? null : BuildSavedSession(SavedPrefix + info.RootPath, [info]));
    }

    private ScanSession? BuildSavedSession(string id, IReadOnlyList<SavedScanInfo> infos)
    {
        var loaded = infos.Select(ScanCacheStore.LoadRoot).Where(l => l is not null).Cast<LoadedScan>().ToList();
        if (loaded.Count == 0) return null;

        var stamp = loaded.Max(l => l.Info.ScannedAt);
        return new ScanSession
        {
            Id = id,
            Paths = loaded.Select(l => l.Info.RootPath).ToList(),
            StartedAt = stamp,
            FinishedAt = stamp,
            IncludeHidden = loaded.All(l => l.Info.IncludeHidden),
            MinimumBytes = 0,
            Root = ScanCacheStore.CreateAggregate(loaded.Select(l => l.Root).ToList()),
            Summary = new ScanSummary
            {
                FilesVisited = loaded.Sum(l => l.Info.FilesVisited),
                DirectoriesVisited = loaded.Sum(l => l.Info.DirectoriesVisited),
                InaccessibleEntries = loaded.Sum(l => l.Info.InaccessibleEntries)
            },
            Gate = new object(),
            IsSavedSnapshot = true,
            Saved = true,
            State = ScanSessionState.Completed,
            Error = loaded.Any(l => l.FromPrevious)
                ? "The newest saved file was unreadable, so an earlier saved scan is shown for at least one location."
                : null
        };
    }

    private bool TryGetCached(string key, out ScanSession? session)
    {
        // Saved trees can be large, so keep them only briefly after the last request.
        foreach (var expired in _savedCache.Where(e => DateTimeOffset.Now - e.Value.LoadedAt > SavedSnapshotLifetime)
                     .Select(e => e.Key).ToList())
            _savedCache.Remove(expired);

        if (_savedCache.TryGetValue(key, out var entry)) { session = entry.Session; return true; }
        session = null;
        return false;
    }

    private ScanSession? Cache(string key, ScanSession? session)
    {
        _savedCache[key] = (session, DateTimeOffset.Now);
        return session;
    }

    private static bool IsAllowed(string fullPath, string[] allowedRoots)
    {
        if (allowedRoots.Length == 0) return true;
        foreach (var allowed in allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(allowed)) continue;
            string root;
            try { root = Path.GetFullPath(allowed); }
            catch (Exception ex)
            {
                AppLog.Warn("Mcp", $"Ignoring invalid allowed scan folder '{allowed}' in MCP settings", ex);
                continue;
            }
            if (TreeQueries.IsSameOrUnder(fullPath, root)) return true;
        }
        return false;
    }
}
