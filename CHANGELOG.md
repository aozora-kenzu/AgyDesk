# Changelog

All notable changes to **AgyDesk** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.0.4] - 2026-12-23
Fix agy v1.6.3 model naming fallback and Orchestrator submenu layout.

### Fixed
- **Official Display Names in `agy models` Fallback (`AgyCliBinaryService`, `AgyAcpClient`):** Preserved `<id>\t<Display Name>` TSV pairs and JSON display names in `TryListModelEntriesCliAsync` / `ParseModelEntriesCliOutput`, hardened `CollapseFlatModelVariants`, `StripDisplayNameEffortSuffix`, and `FormatModelName` to format from `baseId` without duplicate lowercase effort suffixes (e.g. `gemini 4 hydrogen high Low` or `claude opus 5 5 low Low`), and logged a warning when `agy acp` returns zero models before falling back.
- **Automatic Cache Healing & Orchestrator Submenu Clipping (`AgyAcpClient`, `MainWindowViewModel`, `ChatView.axaml`):** Added `NormalizeModelDisplayName` to auto-heal raw cached names in `providers.json` on load, kept Orchestrator sub-models cleanly summarized (`Gemini Neon`, `Gemini Carbon`), widened `OrchestratorHoverPopup` to `250px`, and added `CharacterEllipsis` trimming so sub-model labels never clip mid-word.

## [1.0.3] - 2026-12-22
Add Reverse Infinite Scroll and Sliding Window for long chat sessions.

### Added
- **Reverse Infinite Scroll & Scroll Anchoring (`ChatMessageWindowHelper`, `MainWindowViewModel`, `ChatView`):** Long conversations now render the latest 30 messages on open or rewind and incrementally prepend 20 earlier messages on upward scroll (or via the top `Load earlier messages (N more)` header pill with `OrbitingDotsLoader`), preserving exact reading position via extent-delta scroll anchoring while keeping full `SessionDiffFiles` available in the Side Panel.
- **Active Sliding Window (`MainWindowViewModel`, `ChatView`):** Automatically trims the oldest UI message items back to 30 when active messages exceed 45 while pinned to the bottom (or upon sending a new prompt / clicking Scroll to Bottom) without deleting conversation history, disposing attachment thumbnails on trim/clear.

## [1.0.2] - 2026-12-22
Fix composer Project, SSH Host, and Git Branch flyout selection.

### Fixed
- **Composer Project, SSH Host & Git Branch Flyout Selection (`ChatView.axaml`, `ChatView.axaml.cs`):** Read bound `Tag` / `DataContext` values before calling `Flyout.Hide()` so Avalonia does not clear the binding before executing the selection command, and wrapped the Project, Git Branch, and SSH Host flyout lists in bounded `ScrollViewer` containers with ellipsis trimming.

## [1.0.1] - 2026-12-22
Fix chat auto-scroll jumping up during AI streaming and reply completion.

### Fixed
- **Stable Sticky Auto-Scroll in Chat (`ChatView.axaml`, `ChatView.axaml.cs`, `ChatScrollVisibilityHelper`):** Replaced `VirtualizingStackPanel` in the chat message list with `StackPanel` to eliminate estimated-height re-anchoring jumps when assistant replies expand or finalize.
- **Explicit User Scroll Input Tracking:** Tracked real user scroll gestures (mouse wheel, scrollbar drag, navigation keys) so layout reflows during streaming or `FinishStreaming` never falsely unpin auto-scroll, while manual upward scrolling still unpins immediately.
- **Child Bring-Into-View Suppression & Post-Layout Pin:** Suppressed unexpected `RequestBringIntoViewEvent` bubbling from child controls (`MarkdownView`, `AvaloniaEdit`, action bar) while auto-scroll is pinned, added a post-layout bottom pin pass, and ensured cancel/error turn completions keep the latest message in view.

## [1.0.0] - 2026-12-22
Initial portable Windows desktop workspace dedicated to Antigravity CLI (agy).

### Added
- **Dedicated Google Antigravity CLI (`agy acp`) Engine:** Native JSON-RPC 2.0 NDJSON client (`AgyAcpClient`) supporting streaming replies, reasoning (`thought_level`: `Standard`, `Low`, `Medium`, `High`, `Extra`, `Max`), execution modes (`default`, `accept-edits`, `auto`, `plan`), optional `--sandbox` and `--disable-telemetry` flags, `AGY_CLI_DISABLE_AUTO_UPDATE=1` control, tool activity timeline, inline tool approval cards, MCP stdio server forwarding, multimodal image attachments, friendly HTTP 429 Free Tier quota guidance, and per-turn workspace diff tracking.
- **Portable `agy.exe` Manager (`Install`, `Update`, `Add PATH`):** Automatically detects `agy.exe` across custom path, portable `data/bin/agy.exe`, Windows default `%LOCALAPPDATA%\agy\bin\agy.exe`, and system `PATH`. Provides state-aware **Install** (portable `data/bin/`), **Update** (official Google manifest check + mandatory **SHA-512** checksum verification), and **Add PATH** (Windows User `PATH` registration) actions.
- **Isolated Portable Authentication (Google Account & Gemini API Key):** Isolates `agy login` / `agy logout` / `agy login --status` / `agy usage` into `data/agy-home/.gemini/` using `AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1`, `AGY_UNIFIED_LOGIN=0`, and `--gemini-dir` so sessions never collide with Antigravity App or Windows Credential Manager; also supports DPAPI-encrypted **Gemini API Key** authentication in isolated `data/agy-apikey-gemini/`.
- **Conversation Rewind & Undo (`/rewind`, `/undo`, `Esc`×2):** Interactive Rewind modal accessible via slash commands, message action bar, or double-`Esc` when idle — restoring the selected turn's prompt and attachments to the composer and optionally rolling back multi-turn workspace file edits and newly created files safely within the workspace root.
- **Live Model Quota Monitor (`AgyUsageService`):** Parses `agy usage --json` (with plain-text fallback) to surface remaining model group percentages and reset countdowns in both the Model Picker `View Usage` hover card and the Settings `Token Usage` tab.
- **Antigravity Dark (OLED) Desktop Shell:** Native `.NET 10` + `Avalonia UI 12.2.1` + `CommunityToolkit.Mvvm` workspace with embedded `IoskeleyMono` typography, custom geometric `A` icon, Hugeicons SVGs, frameless titlebar, collapsible 3-level `Projects` tree, smooth 60 FPS streaming pacer, top-center in-app toast notifications, `AvaloniaEdit 12` + `TextMateSharp` code blocks, `DiffPlex` word-level side panel diffs, `SQLite FTS5` quick search (`Ctrl+K`), `Cronos` Automations scheduler, MCP plugin manager (with `ProcessStartInfo.ArgumentList` quoted-argument parsing), and native Windows toast notifications.
- **100% Portable Single-File Distribution:** Self-contained `win-x64` executable (`AgyDesk.exe`) storing all application state in `data/` next to the binary, zero Registry writes, `asInvoker` manifest, cross-thread-safe named Mutex single-instance guard, `ForceSmoothAnimations` override, and GitHub Releases auto-updater with `.sha256` verification.

### Security
- Mandatory **SHA-512** verification against the official Google Antigravity CLI manifest before installing or updating `agy.exe`.
- Mandatory **SHA-256** verification and strict repository/CDN host allowlisting before staging or applying `AgyDesk.exe` updates.
- Scoped secret redaction (`SecretRedactor`) across live UI logs and daily log files, fail-closed SSH host-key verification (`known_hosts` / fingerprint), magic-byte validation for image attachments, safe `cmd.exe` batch quoting (`/d /v:off /c`), idempotent-only HTTP auto-retries, strict workspace root containment, and safe subprocess cancellation cleanup.
