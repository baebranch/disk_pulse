# DiskPulse

DiskPulse is a native Windows disk-space analyzer and versioned file mirror built with WPF and .NET 10. It visualizes files and folders as an interactive radial map, supports multiple drives, provides safe source-to-destination synchronization, and includes a JSON CLI for automation and LLM workflows.

![DiskPulse multi-drive radial map](docs/image.png)

## Features

- Interactive radial storage map with used/free capacity
- Multiple drives and session-only custom folders
- Live scan updates, cancellation, progress, and elapsed time
- Administrator backup-mode scanning for protected Windows data
- Light, dark, and system themes with a native title bar
- Click segments to navigate; right-click directories to open them in File Explorer
- Saved per-location scan snapshots restored at startup
- Current-directory refresh, filtering, and sortable results
- Versioned File Sync with preview or direct streaming sync, bounded activity events, and whole-sync progress
- Recoverable History for replaced and destination-only content, configurable retention, and SHA-256 verification
- Pause, resume, cancel, and fresh reconciliation after interruption; unavailable or changing source files are skipped safely and summarized
- JSON CLI for drive discovery and scripted scans

## Requirements

- 64-bit Windows 10 or later
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) to build from source

The self-contained `win-x64` release executable includes the .NET runtime. DiskPulse starts normally and requests UAC elevation only when a protected scan is requested.

## Build and run

```powershell
dotnet build DiskPulse.slnx --configuration Release
DiskPulse.App\bin\Release\net10.0-windows\DiskPulse.App.exe
```

In Kiro or VS Code, run **Tasks: Run Build Task** and choose Debug or Release.

## Create the release executable

Run the task **publish DiskPulse (single-file win-x64)**, or use:

```powershell
dotnet publish DiskPulse.App\DiskPulse.App.csproj --configuration Release --runtime win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false --output artifacts\release\win-x64
```

The GitHub-ready executable is generated at:

```text
artifacts\release\win-x64\DiskPulse.App.exe
```

The executable is currently unsigned, so Windows SmartScreen may show a warning until releases are code-signed.

## CLI

The JSON CLI is currently available when building or running from source; the prebuilt GitHub release contains the desktop application.

```powershell
dotnet run --project DiskPulse.Cli -- drives
dotnet run --project DiskPulse.Cli -- scan C:\Data --depth 2 --top 20
dotnet run --project DiskPulse.Cli -- refresh C:\Data --depth 2 --top 20
```

CLI results are written as JSON to standard output; errors are JSON on standard error.

## MCP server

DiskPulse includes a [Model Context Protocol](https://modelcontextprotocol.io) server so AI assistants can start scans and ask what is using space. Turn it on from **Settings → Enable MCP server**, or configure it under **Settings → MCP server settings…** (port, access token, whether clients may start scans, and optional allowed scan folders). **Copy MCP client configuration** produces a ready-to-paste snippet:

```json
{
  "mcpServers": {
    "diskpulse": {
      "url": "http://127.0.0.1:38475/mcp",
      "headers": { "Authorization": "Bearer <your token>" }
    }
  }
}
```

The server is off by default, listens on `127.0.0.1` only, requires a bearer token by default, and checks the Host and Origin headers. All tools are read-only; they never modify or delete files. Tools: `list_drives`, `start_scan`, `get_scan_status`, `cancel_scan`, `list_scans`, `get_space_summary`, `find_space_hogs`, `list_directory`, `find_largest`, `search_files` (substring, glob or regex), and `summarize_by_extension`. Without a running MCP scan, queries use the last scan saved by the app.

When building from source, the CLI can serve the same tools over stdio for clients that launch a local command: `dotnet run --project DiskPulse.Cli -- mcp [--read-only]`.

Settings are stored in `%LOCALAPPDATA%\DiskPulse\mcp-settings.json`, including the access token, so treat that file as private.

## Saved scans and privacy

Completed scans are compressed and stored per Windows user at:

```text
%LOCALAPPDATA%\DiskPulse\scans-v1.json.gz
```

The cache contains scanned filesystem paths and size metadata. It remains local and is not transmitted anywhere. Delete the file to clear saved scan history.

## Accuracy and safety

Elevated scans enable Windows backup privilege and use backup-intent handles to read protected metadata without changing ownership or ACLs. Symbolic links and mount-point junctions are not followed to avoid cycles and duplicate accounting. Small amounts of filesystem metadata may not map to ordinary files or folders.

DiskPulse only analyzes storage; it does not delete or modify scanned files.

## File Sync safety

File Sync stages every copy beside its final destination and commits it only after the source remains stable and, when enabled, SHA-256 verification succeeds. Replaced and destination-only content is moved to managed History rather than deleted. Reparse points are not followed.

Source files that are locked, unavailable, or change while being synchronized are skipped safely: the matching destination item is preserved, the sync continues, and the event panel summarizes any skipped files. Destination-write, History, structural, and verification failures stop the run because continuing could compromise the mirror. A restarted sync rechecks the filesystem, skips files already committed and still matching, and recopies only unmatched files from the beginning.

## Repository layout

- `DiskPulse.App` — WPF desktop application and File Sync UI
- `DiskPulse.Core` — scanner, models, and saved-scan storage
- `DiskPulse.Sync` — versioned mirror engine, History retention, and sync models
- `DiskPulse.Mcp` — MCP server (HTTP and stdio transports) and scan query tools
- `DiskPulse.Cli` — JSON command-line interface
- `DiskPulse.App.Tests`, `DiskPulse.Core.Tests`, and `DiskPulse.Sync.Tests` — regression test projects
- `tools/IconGen` — reproducible application icon generator

## Releases

Every push or merge to `main` runs the **Release** workflow. It reads the version from `VersionPrefix` in `Directory.Build.props`; if that version's tag does not exist yet, it builds and tests the full solution, then creates the annotated `vMAJOR.MINOR.PATCH` tag (for example `v1.1.0`) and the GitHub Release. If the tag already exists, the push does nothing, so bump `VersionPrefix` to cut a new release. No tag is created if the build or tests fail. Running the workflow manually or pushing a version tag yourself also works, and an existing tag has its generated assets replaced without deleting the release or its notes. The published assets are:

- `DiskPulse.App.exe` — the standalone, self-contained `win-x64` desktop application
- `DiskPulse-win-x64.zip` — the executable together with the MIT license
- `SHA256SUMS.txt` — SHA-256 checksums for the executable and ZIP
- `LICENSE` — the MIT license notice

The executable is unsigned; verify its checksum after downloading and expect Windows SmartScreen to potentially show a warning.

## License

See the [changelog](CHANGELOG.md) for release history.

DiskPulse is available under the [MIT License](LICENSE).
