# DiskPulse

DiskPulse is a native Windows disk-space analyzer built with WPF and .NET 10. It visualizes files and folders as an interactive radial map, supports multiple drives, and includes a JSON CLI for automation and LLM workflows.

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

## Saved scans and privacy

Completed scans are compressed and stored per Windows user at:

```text
%LOCALAPPDATA%\DiskPulse\scans-v1.json.gz
```

The cache contains scanned filesystem paths and size metadata. It remains local and is not transmitted anywhere. Delete the file to clear saved scan history.

## Accuracy and safety

Elevated scans enable Windows backup privilege and use backup-intent handles to read protected metadata without changing ownership or ACLs. Symbolic links and mount-point junctions are not followed to avoid cycles and duplicate accounting. Small amounts of filesystem metadata may not map to ordinary files or folders.

DiskPulse only analyzes storage; it does not delete or modify scanned files.

## Repository layout

- `DiskPulse.App` — WPF desktop application
- `DiskPulse.Core` — scanner, models, and saved-scan storage
- `DiskPulse.Cli` — JSON command-line interface
- `tools/IconGen` — reproducible application icon generator

## Releases

Pushing a version tag in `vMAJOR.MINOR.PATCH` format, such as `v1.0.0`, runs the GitHub release workflow. It validates and builds the full solution, then publishes these assets. If a release was created manually first, run the workflow from the Actions tab with that existing tag; generated assets are replaced without deleting the release or its notes:

- `DiskPulse.App.exe` — the standalone, self-contained `win-x64` desktop application
- `DiskPulse-win-x64.zip` — the executable together with the MIT license
- `SHA256SUMS.txt` — SHA-256 checksums for the executable and ZIP
- `LICENSE` — the MIT license notice

The executable is unsigned; verify its checksum after downloading and expect Windows SmartScreen to potentially show a warning.

## License

See the [changelog](CHANGELOG.md) for release history.

DiskPulse is available under the [MIT License](LICENSE).
