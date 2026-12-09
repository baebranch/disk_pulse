# Changelog

All notable changes to DiskPulse are documented here. Versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [1.3.0] - 2026-12-09

### Added
- Completion notifications are now Windows toast notifications. They show DiskPulse's name and icon, stay in Notification Center until cleared, follow Windows notification settings, and bring DiskPulse to the front when clicked while it is running. They replace the legacy tray balloon, so DiskPulse no longer adds an icon to the system tray.
- A loading spinner covers the chart while a saved scan is read from disk, so a large drive no longer looks unresponsive.
- The Duplicate Finder's location list has the same filter box as the Disk Scanner.

### Changed
- All text fields share one style with placeholder hints, and search fields show a search icon.
- The File Sync history field and the MCP port field accept digits only, whether typed or pasted.
- Windows shows the app as "DiskPulse" in Start, search and Task Manager instead of "DiskPulse.App".
- The button for removing an added folder in the Duplicate Finder is a quiet icon button that matches the rest of the app.
- The app targets the Windows 10 SDK (`net10.0-windows10.0.19041.0`) for toast notifications. It still runs on Windows 10 version 1809 and later.

### Fixed
- Search and filter fields no longer clip the bottom of their text.

## [1.2.0] - 2026-12-08

### Added
- Duplicate Finder mode. Check drives and add folders, then group files with exactly the same size and the same file extension (names may differ). A group can be opened to compare its files side by side with previews that load only for rows on screen. The latest two results are saved and reopen with the view.
- **Verify contents** option for the Duplicate Finder. It proves duplicates byte-for-byte using a partial and then a full SHA-256 hash, matching any name or extension. Hard links to one physical file are ignored. Cloud-only files are skipped rather than downloaded. Files that cannot be read are counted and logged.
- Diagnostic log for the app, CLI and MCP server in `%LOCALAPPDATA%\DiskPulse\logs`, opened with **Help → Open log** and **Open log folder**. It records every caught exception with its stack trace and every refused or ignored action with its reason. It also records inaccessible paths, settings and cache problems, WPF binding errors and unobserved task exceptions. Logs are kept for 14 days.
- Scan and File Sync progress is shown on the Windows taskbar button.
- Scans started through the MCP server are saved, and can still be queried after restarting DiskPulse. `list_scans` shows them as `saved:<path>`.

### Changed
- The MCP server no longer uses an access token. It still listens on `127.0.0.1` only and rejects non-loopback Host and Origin headers. While it is running, any program on this computer can connect to it.
- **Start scan** is disabled while a scan is running, and **Cancel** is enabled only while there is a scan to stop.
- Saved scans are stored as one streamed file per location, and the previous scan of each location is kept. Older caches are migrated automatically.
- Pushing or merging to `main` publishes a release when the version in `Directory.Build.props` has no tag yet. The workflow creates the tag after the build and tests pass.

### Fixed
- Saved scans now persist for very large drives. Previously a multi-million-file scan, such as a 900 GB system drive, ran out of memory while saving. The failure was silent, and it stopped every selected drive from being saved. Save failures are now shown in the status bar and the diagnostic log.
- Failures that were previously silent are now visible. File Sync diagnostics were compiled out of release builds and are now logged. Elevated restart problems, settings that fell back to defaults, and unreadable saved scans are now logged too.
- Declining the administrator prompt no longer reports "No scan was started" while a normal scan starts anyway.
- List rows no longer produce WPF binding errors for item types without an `IsSelected` property.

## [1.1.0] - 2026-12-05

### Added
- File Sync mode for streaming, versioned source-to-destination mirrors.
- Change previews, SHA-256 copy verification, destination free-space checks, configurable retention, and recoverable History runs.
- Cooperative pause, resume, cancellation, bounded concurrent file workers, whole-sync progress, and a bounded newest-first event panel.
- Safe handling for reparse points, inaccessible paths, locked or changing source files, and interrupted-run retry through fresh reconciliation.
- Built-in MCP server (off by default, loopback-only, token-protected) with read-only tools to start scans, find what uses space, and search scanned files; `diskpulse mcp` serves the same tools over stdio.
- Settings and Help title-bar menus, including MCP enable/disable, MCP server settings, client configuration copy, and an About window.
- Refresh control for disk scanner locations and regression test projects for sync and WPF behavior.

### Changed
- Disk scanner navigation refreshes the connected tree, and scanner panels are resizable.
- Scanner panel headings use sentence capitalization.
- The custom title bar uses the standard 32 px height and the window has rounded corners on Windows 11 when not maximized.
- Release workflow now runs the full test suite before packaging assets.

### Fixed
- WPF startup, error-reporting, progress-binding, activity-list refresh, and file-panel header issues.
- Sync no longer stops for an individual source file that becomes unavailable or changes while it is being synchronized; the file is skipped safely and reported in the event summary.

## [1.0.0] - 2026-08-15

### Added
- Interactive radial disk-usage map with multi-drive support and used/free capacity visualization.
- Live scanning with progress, elapsed time, cancellation, filtering, navigation, and scoped refresh.
- Administrator backup-mode scanning for protected Windows files and directories.
- Light, dark, and system themes with native Windows title-bar integration.
- Directory tooltips, click navigation, and a right-click action to open ring segments in File Explorer.
- Per-location compressed scan snapshots restored across application restarts.
- JSON CLI commands for drive discovery, scans, and refresh operations.
- Self-contained, single-file `win-x64` publishing task and GitHub release workflow.

### Changed
- Multi-drive charts render actual root contents without a redundant used-space ring.
- Small chart entries are grouped into `Other items` instead of being omitted.
- Drive usage is reconciled against physical used capacity after successful scans.

### Fixed
- Corrected incremental size propagation and eliminated duplicate aggregation.
- Preserved partially enumerated directory contents when Windows enumeration fails late.
- Enabled backup privilege and native backup-intent enumeration for protected data.
- Included safe cloud reparse directories while continuing to avoid symbolic-link and junction cycles.
- Prevented stale chart hit targets from opening paths from a previously displayed root.
