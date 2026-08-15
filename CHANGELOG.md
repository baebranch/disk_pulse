# Changelog

All notable changes to DiskPulse will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project follows [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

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
