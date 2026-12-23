<p align="center">
  <img src="src/AgyDesk.App/Assets/appicon.png" width="96" alt="AgyDesk Icon" />
</p>

<h1 align="center">AgyDesk v1 (v1.0.4)</h1>

<p align="center">
  Portable Windows desktop workspace dedicated to Google Antigravity CLI (<code>agy acp</code>), built with .NET 10, Avalonia UI 12, and CommunityToolkit.Mvvm.
</p>

<p align="center">
  <a href="https://github.com/aozora-kenzu/AgyDesk/actions/workflows/ci.yml"><img src="https://badges.botsec.dev/github/actions/workflow/status/aozora-kenzu/AgyDesk/ci.yml?logo=githubactions&amp;logoColor=white" alt="CI" /></a>
  <a href="https://github.com/aozora-kenzu/AgyDesk/actions/workflows/release.yml"><img src="https://badges.botsec.dev/github/actions/workflow/status/aozora-kenzu/AgyDesk/release.yml?logo=githubactions&amp;label=release&amp;logoColor=white" alt="Release build" /></a>
  <a href="https://github.com/aozora-kenzu/AgyDesk/releases"><img src="https://badges.botsec.dev/github/v/release/aozora-kenzu/AgyDesk?logo=github&amp;logoColor=white" alt="Release" /></a>
  <a href="https://github.com/aozora-kenzu/AgyDesk/commits/main"><img src="https://badges.botsec.dev/github/last-commit/aozora-kenzu/AgyDesk?logo=github&amp;logoColor=white" alt="Last commit" /></a>
</p>
<p align="center">
  <a href="LICENSE"><img src="https://badges.botsec.dev/github/license/aozora-kenzu/AgyDesk?logo=github&amp;logoColor=white" alt="License" /></a>
  <a href="https://github.com/aozora-kenzu/AgyDesk/releases"><img src="https://badges.botsec.dev/github/downloads/aozora-kenzu/AgyDesk/total?logo=github&amp;logoColor=white" alt="Total downloads" /></a>
  <img src="https://badges.botsec.dev/badge/Windows-10%2F11-0078D4" alt="Windows 10/11" />
  <img src="https://badges.botsec.dev/badge/.NET-10-512BD4?logo=dotnet&amp;logoColor=white" alt=".NET 10" />
  <img src="https://badges.botsec.dev/badge/Avalonia-12.2-3fb950?logo=avaloniaui&amp;logoColor=white" alt="Avalonia 12.2" />
</p>
<p align="center">
  <a href="https://t.me/AozoraKZ"><img src="https://badges.botsec.dev/badge/Telegram-2CA5E0?logo=telegram&amp;logoColor=white" alt="Telegram" /></a>
  <a href="mailto:aozora@botsec.dev"><img src="https://badges.botsec.dev/badge/Email-D14836?logo=gmail&amp;logoColor=white" alt="Email" /></a>
  <a href="https://botsec.dev"><img src="https://badges.botsec.dev/badge/Website-58a6ff?logo=googlechrome&amp;logoColor=white" alt="Website" /></a>
</p>

<p align="center">
  <img src="docs/screenshots/hero-workspace.png" width="100%" alt="AgyDesk Active Antigravity CLI Workspace" />
</p>

---

> [!IMPORTANT]
> **Unofficial Application Disclaimer:** **AgyDesk** is an **unofficial**, independent, open-source third-party desktop workspace for **Google Antigravity CLI (`agy`)**. It is **not affiliated with, endorsed by, sponsored by, or officially connected to Google LLC, Google Antigravity, Gemini, or Anthropic.** All product names, logos, and trademarks (`Google`, `Antigravity`, `Gemini`, `Claude`) belong to their respective owners.

## Overview

**AgyDesk** is a 100% portable single-file Windows desktop workspace built exclusively for **Google Antigravity CLI (`agy acp`)** under an **Antigravity Dark (OLED)** interface using embedded `IoskeleyMono` typography and Hugeicons SVGs. It runs with zero Windows Registry writes, zero `%AppData%` pollution, and zero administrator elevation (`asInvoker`), isolating Google OAuth sessions inside portable `data/agy-home/.gemini/` (via file-based token storage and `AGY_UNIFIED_LOGIN=0`) so they never collide with Antigravity App or Windows Credential Manager, alongside an optional DPAPI-encrypted **Gemini API Key** mode (`data/agy-apikey-gemini/`).

## Screenshots

| Home & Empty State | Antigravity CLI Model Picker |
| :---: | :---: |
| ![Home & Empty State](docs/screenshots/home-empty.png) | ![Antigravity CLI Model Picker](docs/screenshots/model-picker.png) |
| **Active Workspace & Diff Review** | **Rewind / Undo Conversation** |
| ![Active Workspace & Diff Review](docs/screenshots/hero-workspace.png) | ![Rewind / Undo Conversation](docs/screenshots/rewind-modal.png) |
| **Antigravity CLI Configuration** | **About & Portable Updater** |
| ![Antigravity CLI Configuration](docs/screenshots/settings-providers.png) | ![About & Portable Updater](docs/screenshots/about-updater.png) |

## Highlights

- **Dedicated Antigravity CLI (`agy acp`) Runtime:** Native JSON-RPC 2.0 NDJSON integration over stdio with dynamic model discovery, `thought_level` reasoning variants (`Standard`, `Low`, `Medium`, `High`, `Extra`, `Max`), execution mode sync (`default`, `accept-edits`, `auto`, `plan`), optional `--sandbox` & `--disable-telemetry` flags, `AGY_CLI_DISABLE_AUTO_UPDATE=1` control, and safe MCP stdio server forwarding.
- **Portable `agy.exe` Manager & Isolated Dual Authentication:** Automatically detects `agy.exe` across custom path, portable `data/bin/agy.exe`, Windows default `%LOCALAPPDATA%\agy\bin`, and system `PATH`. Features three state-aware actions (**`Install`** portable into `data/bin/`, **`Update`** from Google's official manifest with mandatory **SHA-512** verification when a newer CLI version is available, and **`Add PATH`** to register the CLI in Windows User `PATH`), plus isolated **Google Account** login (`data/agy-home/.gemini/`, separate from Antigravity App) and DPAPI-encrypted **Gemini API Key** authentication (`data/agy-apikey-gemini/`).
- **Conversation Rewind / Undo (`/rewind`, `/undo`, `Esc`×2):** Jump back to any earlier user turn via slash commands, the message action bar, or double-`Esc` when idle — restoring the selected prompt (and attachments) to the composer and optionally rolling back multi-turn workspace file edits and newly created files safely within the workspace root.
- **Live Quota & Floating Composer:** Real-time model group quotas from `agy usage --json` in both the Model Picker `View Usage` hover card and Settings `Token Usage` tab, paired with Project & Git branch/worktree selectors, `+ Add Context`, clipboard screenshot paste (`Ctrl+V`), drag-and-drop image attachments with thumbnails & lightbox preview, `Agent` / `Chat-only` toggle, Local Permissions (`Request Review`, `Auto`, `Turbo`), 60 FPS smooth streaming pacer, top-center in-app toast notifications, and **Tiktoken (`o200k_base`)** context ring.
- **Interleaved Agentic Timeline & Diff Side Panel:** Chronological narration and collapsible `Worked for ...` activity blocks, file-type badges, minimalist `Thought process` toggle, stable sticky auto-scroll with **Reverse Infinite Scroll + Sliding Window** in Chat (`VirtualizingStackPanel` virtualization across Review Diff and Live Logs), **`AvaloniaEdit 12`** code blocks with background **TextMateSharp** syntax highlighting, and per-turn `N files changed +N -M` summary cards opening **DiffPlex** word-level diffs in the resizable Side Panel.
- **Productivity, Security & Portability:** Resizable auto-fit sidebar, 3-level collapsible `Projects` tree, right-click `Rename Conversation`, instant **SQLite FTS5** search (`Ctrl+K`), **Open IDE** targeting **Zed IDE**, MCP plugin manager (with `ProcessStartInfo.ArgumentList` quoted-argument parsing), **Cronos** Automations scheduler, fail-closed SSH `known_hosts`/fingerprint host-key verification, scoped `SecretRedactor` log sanitization, native Windows toast notifications with custom sound, `ForceSmoothAnimations` override, cross-thread-safe single-instance named Mutex guard, and GitHub Releases updater with strict repo/CDN checks and `.sha256` verification.

## Supported Capabilities

- Native `agy acp` JSON-RPC 2.0 NDJSON streaming (`agent_message_chunk`, `agent_thought_chunk`, `tool_call`, `tool_call_update`, `session/request_permission`) with `AGY_CLI_DISABLE_AUTO_UPDATE=1`
- In-app portable `agy.exe` management (**`Install`**, **`Update`**, **`Add PATH`**) with automatic enable/disable states and mandatory **SHA-512** manifest verification
- Portable isolated Google account sign-in/sign-out (`data/agy-home/.gemini/` via `AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1` and `AGY_UNIFIED_LOGIN=0`), DPAPI-encrypted Gemini API Key mode (`data/agy-apikey-gemini/`), and live quota parsing (`agy usage --json`)
- Conversation `/rewind` & `/undo` modal (also triggered via message action bar or double-`Esc`) with prompt/attachment restoration and multi-turn workspace file rollback
- Dynamic model catalog & `thought_level` hover selector (`Standard`, `Low`, `Medium`, `High`, `Extra`, `Max`)
- MCP plugin support (Stdio via `ProcessStartInfo.ArgumentList` with quoted argument & environment forwarding to `agy acp`, plus HTTP JSON-RPC discovery)
- `@` file mentions and `/` slash commands (`/rewind`, `/undo`, `/clear`, `/diff`, `/git`, `/usage`, `/settings`, `/review`, `/help`)
- Native CommonMark & GFM Markdown rendering (**Markdig 1.8.0** + **`AvaloniaEdit 12`** + **TextMateSharp** 60+ languages)
- Multimodal vision & screenshot paste (`Ctrl+V` / `Shift+Insert`, drag-and-drop, PNG/JPG/WebP/GIF/BMP with magic-byte validation and BMP-to-PNG conversion) stored portably in `data/attachments/`
- Per-turn workspace diff tracking (**DiffPlex**) with word-level emphasis and collapsible per-turn file change cards
- **SQLite FTS5** instant conversation search (`data/search-index.db`), **Cronos** 5-field cron Automations, and **Microsoft.ML.Tokenizers** (`o200k_base`) context counting

## Portable Setup & Directory Layout

Download `AgyDesk.exe` (or extract `AgyDesk-v1.0.4-win-x64-portable.zip`) into any writable folder and run it directly:

```text
AgyDesk/
|-- AgyDesk.exe
`-- data/
    |-- settings.json        (workspace prefs, auth mode, encrypted Gemini API key, ACP flags)
    |-- providers.json       (cached Antigravity CLI models)
    |-- projects.json
    |-- ssh-hosts.json
    |-- automations.json
    |-- plugins.json
    |-- usage.json
    |-- window-state.json
    |-- search-index.db      (SQLite FTS5 full-text search index)
    |-- agy-home/
    |   `-- .gemini/         (isolated portable Google OAuth session for agy)
    |-- agy-apikey-gemini/   (isolated portable config directory for Gemini API Key mode)
    |-- attachments/         (portable pasted screenshots & attached images)
    |-- bin/                 (portable agy.exe installed/updated in-app)
    |-- conversations/
    |-- logs/
    `-- updates/
```

## Build, Test & Publish from Source

Requirements: **.NET 10 SDK** on Windows (`win-x64`).

```bat
build.bat --no-pause
```

This runs all xUnit tests and outputs:
- `dist\win-x64\AgyDesk.exe`
- `dist\win-x64\AgyDesk.exe.sha256`

## Solution Architecture

```text
AgyDesk/
|-- src/
|   |-- AgyDesk.Core/       (Agy CLI/ACP/Usage, Agent, Git, MCP, Automations, Markdown, Security, Storage, Updater)
|   `-- AgyDesk.App/        (Avalonia 12 UI, Antigravity Dark OLED theme, ViewModels, Views, Controls, Services, Assets)
|-- tests/
|   `-- AgyDesk.Core.Tests/ (xUnit test suite)
|-- docs/
|   `-- screenshots/        (README hero & feature screenshots)
|-- scripts/                (publish.ps1, capture-screenshots.ps1, generate-icon.ps1)
|-- .github/workflows/      (ci.yml, release.yml)
`-- build.bat
```

## Support & Links

- **Developer:** Aozora Kenzu
- **Organization:** AKZ Team
- **Email:** [aozora@botsec.dev](mailto:aozora@botsec.dev)
- **Website:** [https://botsec.dev](https://botsec.dev)
- **Telegram:** [@AozoraKZ](https://t.me/AozoraKZ)
- **Repository:** [https://github.com/aozora-kenzu/AgyDesk](https://github.com/aozora-kenzu/AgyDesk)

## Disclaimer

**AgyDesk** is an **unofficial** third-party desktop client created by the community. It is **not an official product of, nor affiliated with, endorsed by, or sponsored by Google LLC, Google Antigravity, Gemini, or Anthropic.**

This application acts as a local portable GUI client that communicates with the official **Google Antigravity CLI (`agy acp`)** binary on your computer inside isolated portable directories (`data/agy-home/` and `data/agy-apikey-gemini/`). All trademarks, logos, brand names, and AI services belong to their respective owners (`Google LLC` / `Anthropic PBC`).

## License

MIT License — Copyright (c) 2026 Aozora Kenzu / AKZ Team. See [LICENSE](LICENSE).
