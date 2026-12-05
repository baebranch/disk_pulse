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
}

/// <summary>Owns scan sessions for the MCP server and resolves which result a tool call operates on.</summary>
public sealed class DiskAnalysisService
{
    private const int MaxSessions = 5;
    private const int MaxPathsPerScan = 8;
    private static readonly TimeSpan SavedSnapshotLifetime = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly List<ScanSession> _sessions = [];
    private readonly Func<McpServerOptions> _options;
    private ScanSession? _saved;
    private DateTimeOffset _savedLoadedAt;
    private int _nextId;

    public DiskAnalysisService(Func<McpServerOptions> options) => _options = options;

    public IReadOnlyList<ScanSession> ListSessions()
    {
        lock (_gate)
        {
            var sessions = _sessions.OrderByDescending(s => s.StartedAt).ToList();
            if (LoadSavedSnapshot() is { } saved) sessions.Add(saved);
            return sessions;
        }
    }

    /// <summary>Resolves a scan id; with no id, the newest MCP scan wins, then the app's saved scan.</summary>
    public ScanSession Resolve(string? scanId)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(scanId))
            {
                if (string.Equals(scanId, "saved", StringComparison.OrdinalIgnoreCase))
                    return LoadSavedSnapshot() ?? throw new McpToolException("DiskPulse has no saved scan results yet.");
                return _sessions.FirstOrDefault(s => string.Equals(s.Id, scanId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new McpToolException($"Unknown scanId '{scanId}'. Use list_scans to see available scans.");
            }

            return _sessions.OrderByDescending(s => s.StartedAt).FirstOrDefault()
                ?? LoadSavedSnapshot()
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
        catch (OperationCanceledException) { session.State = ScanSessionState.Cancelled; }
        catch (Exception ex)
        {
            session.Error = ex.Message;
            session.State = ScanSessionState.Failed;
        }
        finally { session.FinishedAt = DateTimeOffset.Now; }
    }

    private ScanSession? LoadSavedSnapshot()
    {
        if (_saved is not null && DateTimeOffset.Now - _savedLoadedAt < SavedSnapshotLifetime) return _saved;
        var state = ScanCacheStore.Load();
        if (state.Roots.Count == 0) return _saved = null;

        var selected = state.LastSelectedPaths.Length == 0
            ? state.Roots
            : state.Roots.Where(r => state.LastSelectedPaths.Contains(r.RootPath, StringComparer.OrdinalIgnoreCase)).ToList();
        if (selected.Count == 0) selected = state.Roots;

        var roots = selected.Select(r => r.Root.Restore()).ToList();
        _savedLoadedAt = DateTimeOffset.Now;
        return _saved = new ScanSession
        {
            Id = "saved",
            Paths = selected.Select(r => r.RootPath).ToList(),
            StartedAt = selected.Max(r => r.ScannedAt),
            FinishedAt = selected.Max(r => r.ScannedAt),
            IncludeHidden = selected.All(r => r.IncludeHidden),
            MinimumBytes = 0,
            Root = ScanCacheStore.CreateAggregate(roots),
            Summary = new ScanSummary
            {
                FilesVisited = selected.Sum(r => r.FilesVisited),
                DirectoriesVisited = selected.Sum(r => r.DirectoriesVisited),
                InaccessibleEntries = selected.Sum(r => r.InaccessibleEntries)
            },
            Gate = new object(),
            IsSavedSnapshot = true,
            State = ScanSessionState.Completed
        };
    }

    private static bool IsAllowed(string fullPath, string[] allowedRoots)
    {
        if (allowedRoots.Length == 0) return true;
        foreach (var allowed in allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(allowed)) continue;
            string root;
            try { root = Path.GetFullPath(allowed); } catch { continue; }
            if (TreeQueries.IsSameOrUnder(fullPath, root)) return true;
        }
        return false;
    }
}
