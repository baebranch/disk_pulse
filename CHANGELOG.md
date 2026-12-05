# Changelog

All notable changes to DiskPulse are documented here. Versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Planned for 1.1.0

#### Added
- File Sync mode for streaming, versioned source-to-destination mirrors.
- Change previews, SHA-256 copy verification, destination free-space checks, configurable retention, and recoverable History runs.
- Cooperative pause, resume, cancellation, bounded concurrent file workers, whole-sync progress, and a bounded newest-first event panel.
- Safe handling for reparse points, inaccessible paths, locked or changing source files, and interrupted-run retry through fresh reconciliation.
- Refresh control for disk scanner locations and regression test projects for sync and WPF behavior.

#### Changed
- Disk scanner navigation refreshes the connected tree, and scanner panels are resizable.
- Scanner panel headings use sentence capitalization.
- Release workflow now runs the full test suite before packaging assets.

#### Fixed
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
