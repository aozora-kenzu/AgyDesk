# AGENTS.md — AgyDesk

Spesifikasi dan override lokal untuk project **AgyDesk**. File ini melengkapi aturan global dan **menimpa (override) Bagian 4 (Layout & Palet Warna)** agar sesuai gaya **Antigravity Dark (OLED)**.

## 1. Identitas Project
- **Nama Aplikasi:** `AgyDesk`
- **Repository:** `aozora-kenzu/AgyDesk`
- **Developer / Org:** `Aozora Kenzu` / `AKZ Team` (`aozora@botsec.dev`)
- **Lisensi:** MIT (`Copyright (c) 2026 Aozora Kenzu / AKZ Team`)
- **Domain:** Portable Windows desktop AI workspace khusus **Google Antigravity CLI (`agy acp`)** dengan in-app installer `agy.exe` (SHA-512 verified dari manifest resmi), manajemen login/logout akun Google terpisah dari Antigravity App, kuota model realtime (`agy usage --json`), thinking effort (`thought_level`), Git branch/worktree, MCP plugins, diff review, dan automations.

## 2. Arsitektur & Stack (Ikut Standar Global)
- **Stack:** `.NET 10` + `Avalonia UI 12.2.1` + `CommunityToolkit.Mvvm 8.4.2` (tanpa WebView2/Electron/Tauri/Wails).
- **Portabilitas:** Single-file self-contained `win-x64` (`AgyDesk.exe`), seluruh state/config/log/cache/biner `agy.exe` dan sesi OAuth `agy` portable di `<ExeDir>/data/` (`data/agy-home/.gemini/` & `data/agy-apikey-gemini/`). Zero Registry, zero `%AppData%`, `level="asInvoker"`, named Mutex single-instance.
- **Engine Utama:** `AgyCliBinaryService` (deteksi `data/bin/agy.exe`, `%LOCALAPPDATA%\agy\bin\agy.exe`, `PATH`, atau custom path + in-app installer resmi SHA-512), `AgyAcpClient` (JSON-RPC 2.0 NDJSON via `agy acp`), dan `AgyUsageService` (`agy usage --json`).
- **Font:** `IoskeleyMono` (`avares://AgyDesk/Assets/Fonts#Ioskeley Mono`) untuk **seluruh** UI, chat, kode, dan log.
- **Ikon:** Hugeicons SVG di `Assets/Icons/` (embedded `AvaloniaResource`, tanpa CDN, tanpa path lokal hardcoded).
- **Keamanan:** Redaksi otomatis secret/token di seluruh log UI & file log; verifikasi SHA-512 saat mengunduh binary `agy.exe` dan SHA-256 saat auto-update `AgyDesk.exe`.
- **Bahasa:** UI, log, kode, `README.md`, `CHANGELOG.md` → **Inggris**. Chat & komentar kode → **Indonesia**.
- **Struktur:** `src/AgyDesk.Core`, `src/AgyDesk.App`, `tests/AgyDesk.Core.Tests`, `scripts/`, `docs/screenshots/`, `.github/workflows/`, `build.bat`.

## 3. Override Bagian 4 — Tema & Layout Antigravity Dark (OLED)
Mengabaikan layout Zed.dev dan palet GitHub Dark global, AgyDesk mempertahankan tema dan layout **Antigravity Dark (OLED)** identik dengan KryonDesk:
- **Kanvas Utama:** `#000000` (pure black)
- **Sidebar:** `#0e0e10`
- **Floating Composer & Kartu:** `#141417`
- **Popover / Modal / Dropdown:** `#16161a`
- **Hover Surface:** `#1e1e24`
- **Border:** `#24242a` (redup), `#2f2f38` (utama)
- **Teks:** `#f3f4f6` (utama), `#9a9aa6` (sekunder), `#666672` (redup)
- **Aksen Semantik:**
  - Info / Primary: `#60a5fa` / `#3b82f6`
  - Sukses / Added (`+`): `#34d399`
  - Error / Removed (`-`) / Destruktif: `#f87171`
  - Peringatan: `#fbbf24`
  - Reasoning / MCP / Purple: `#a78bfa`
  - Primary CTA & Send button: `#2563eb` (hover `#3b82f6`) dengan teks/ikon `#ffffff`
- **Layout:** Custom frameless titlebar, collapsible left sidebar (`+ New Conversation`, `Automations`, `Plugins`, `Projects` tree, `Conversations`, `Settings`), center empty/chat canvas dengan floating rounded composer (Host, Project, Branch/Worktree, `+ Add Context`, Agy Model + Thinking Effort + Hover Usage, Mode, Local Permissions, Context Ring, Send/Stop), optional right drawer (`Review Diff` / `Live Logs`), in-app toast & custom dark modals (tanpa `MessageBox` OS).
- **Modal About & Force Smooth Animations:** Mengikuti standar global dengan styling **Antigravity Dark (OLED)** dan `ForceSmoothAnimations` default `true`.
