<#
.SYNOPSIS
    Captures DPI-aware runtime screenshots of AgyDesk into docs\screenshots\
    for README documentation using isolated showcase data (zero personal credentials).
#>
param(
    [int]$StartupDelaySeconds = 4
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Security
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

Add-Type @"
using System;
using System.Runtime.InteropServices;

public static class AgyDeskScreenCapture
{
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;

    public static void ClickAt(int x, int y)
    {
        SetCursorPos(x, y);
        System.Threading.Thread.Sleep(60);
        mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(40);
        mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
    }

    public static IntPtr FindLargestVisibleWindow(int processId)
    {
        IntPtr bestHwnd = IntPtr.Zero;
        long bestArea = 0;

        EnumWindows((hWnd, lParam) =>
        {
            if (!IsWindowVisible(hWnd))
                return true;

            uint winPid;
            GetWindowThreadProcessId(hWnd, out winPid);
            if ((int)winPid != processId)
                return true;

            if (GetWindowTextLength(hWnd) <= 0)
                return true;

            RECT rect;
            if (!GetWindowRect(hWnd, out rect))
                return true;

            long w = rect.Right - rect.Left;
            long h = rect.Bottom - rect.Top;
            if (w <= 200 || h <= 200)
                return true;

            long area = w * h;
            if (area > bestArea)
            {
                bestArea = area;
                bestHwnd = hWnd;
            }
            return true;
        }, IntPtr.Zero);

        return bestHwnd;
    }
}
"@

# DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
[void][AgyDeskScreenCapture]::SetProcessDpiAwarenessContext([IntPtr](-4))

$rootDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$distDir = Join-Path $rootDir 'dist\win-x64'
$exePath = Join-Path $distDir 'AgyDesk.exe'
$dataDir = Join-Path $distDir 'data'
$outDir = Join-Path $rootDir 'docs\screenshots'

if (-not (Test-Path $exePath)) {
    throw "Executable not found: $exePath. Run build.bat --no-pause first."
}

$hadExistingData = Test-Path $dataDir
$backupDataDir = $null
if ($hadExistingData) {
    $backupDataDir = Join-Path $distDir ("data.screenshot-bak-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
    Move-Item -Path $dataDir -Destination $backupDataDir -Force
}

New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $dataDir 'conversations') | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $dataDir 'bin') | Out-Null
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

function Stop-DistAgyDesk {
    $targetFull = [System.IO.Path]::GetFullPath($exePath)
    Get-Process -Name 'AgyDesk' -ErrorAction SilentlyContinue | ForEach-Object {
        try {
            if ($_.MainModule -and ([System.IO.Path]::GetFullPath($_.MainModule.FileName) -ieq $targetFull)) {
                $_ | Stop-Process -Force -ErrorAction SilentlyContinue
            }
        }
        catch {
            $_ | Stop-Process -Force -ErrorAction SilentlyContinue
        }
    }
    Start-Sleep -Milliseconds 700
}

function Protect-DemoSecret([string]$plain) {
    $raw = [System.Text.Encoding]::UTF8.GetBytes($plain)
    $entropy = [System.Text.Encoding]::UTF8.GetBytes('AgyDesk.Portable.Secret.v1')
    $enc = [System.Security.Cryptography.ProtectedData]::Protect($raw, $entropy, [System.Security.Cryptography.DataProtectionScope]::CurrentUser)
    return 'dpapi:' + [Convert]::ToBase64String($enc)
}

function Write-Utf8NoBom([string]$path, [string]$content) {
    [System.IO.File]::WriteAllText($path, $content, [System.Text.UTF8Encoding]::new($false))
}

function Seed-ShowcaseData {
    # Copy portable agy.exe binary only (never copy personal agy-home credentials)
    $agyCandidates = @(
        'D:\Aplikasi\AgyDesk\data\bin\agy.exe',
        (Join-Path $env:LOCALAPPDATA 'agy\bin\agy.exe')
    )
    foreach ($cand in $agyCandidates) {
        if (Test-Path $cand) {
            Copy-Item -Path $cand -Destination (Join-Path $dataDir 'bin\agy.exe') -Force
            break
        }
    }

    $now = [DateTimeOffset]::UtcNow
    $demoEncryptedKey = Protect-DemoSecret 'AIzaSyDemoShowcaseKeyForScreenshots0000'

    $windowState = [ordered]@{
        x = 80
        y = 40
        width = 1360
        height = 840
        isMaximized = $false
    }
    Write-Utf8NoBom (Join-Path $dataDir 'window-state.json') ($windowState | ConvertTo-Json -Depth 4)

    $settings = [ordered]@{
        displayName = 'AKZ'
        defaultProviderId = 'antigravity-cli'
        defaultModelId = 'gemini-4-carbon'
        defaultThinkingEffort = 'High'
        modelEfforts = [ordered]@{
            'antigravity-cli:gemini-4-carbon' = 'High'
            'antigravity-cli:gemini-4-neon' = 'Medium'
            'antigravity-cli:claude-opus-5-5' = 'High'
        }
        defaultWorkspaceMode = 'Agent'
        defaultPermissionMode = 'Auto'
        preferredIdeCommand = 'zed'
        agyExecutablePath = ''
        agyPlanLabel = 'Google AI Pro'
        agyAuthMode = 'GeminiApiKey'
        encryptedGeminiApiKey = $demoEncryptedKey
        geminiBaseUrl = ''
        agyUseSandbox = $false
        agyDisableTelemetry = $true
        forceSmoothAnimations = $true
        reducedMotion = $false
        autoCheckUpdates = $false
        maxAgentSteps = 15
        systemPromptOverride = ''
        sidebarVisible = $true
        sidebarWidth = 262
        rightPanelVisible = $false
        rightPanelWidth = 460
        enableDesktopNotifications = $true
        enableNotificationSound = $false
        notifyOnlyWhenUnfocused = $true
    }
    Write-Utf8NoBom (Join-Path $dataDir 'settings.json') ($settings | ConvertTo-Json -Depth 6)

    $providers = @(
        [ordered]@{
            id = 'antigravity-cli'
            name = 'Antigravity CLI'
            kind = 'AntigravityCli'
            baseUrl = 'Antigravity CLI (agy acp)'
            encryptedApiKey = ''
            organizationId = ''
            customHeaders = [ordered]@{}
            defaultModel = 'gemini-4-carbon'
            enabled = $true
            createdAt = $now.AddDays(-5).ToString('o')
            cachedModels = @(
                [ordered]@{
                    id = 'auto'; displayName = 'Auto'; providerId = 'antigravity-cli'; providerName = 'Antigravity CLI'; providerKind = 'AntigravityCli'
                    contextWindow = 1000000; supportsTools = $true; supportsReasoning = $false; badge = 'Auto'
                    supportedEfforts = @('Standard'); supportedParameters = @()
                    effortDetectionNote = 'Auto mode — Antigravity CLI selects the best available model.'
                },
                [ordered]@{
                    id = 'gemini-pro-orchestrator-carbon'; displayName = 'Orchestrator (Carbon)'; providerId = 'antigravity-cli'; providerName = 'Antigravity CLI'; providerKind = 'AntigravityCli'
                    contextWindow = 1000000; supportsTools = $true; supportsReasoning = $true; badge = 'Orchestrator'
                    supportedEfforts = @('Standard'); supportedParameters = @()
                },
                [ordered]@{
                    id = 'gemini-pro-orchestrator-neon'; displayName = 'Orchestrator (Neon)'; providerId = 'antigravity-cli'; providerName = 'Antigravity CLI'; providerKind = 'AntigravityCli'
                    contextWindow = 1000000; supportsTools = $true; supportsReasoning = $true; badge = 'Orchestrator'
                    supportedEfforts = @('Standard'); supportedParameters = @()
                },
                [ordered]@{
                    id = 'gemini-4-carbon'; displayName = 'Gemini Carbon'; providerId = 'antigravity-cli'; providerName = 'Antigravity CLI'; providerKind = 'AntigravityCli'
                    contextWindow = 1000000; supportsTools = $true; supportsReasoning = $true; badge = 'agy'
                    supportedEfforts = @('Low', 'Medium', 'High', 'ExtraHigh'); supportedParameters = @('thought_level')
                },
                [ordered]@{
                    id = 'gemini-4-neon'; displayName = 'Gemini Neon'; providerId = 'antigravity-cli'; providerName = 'Antigravity CLI'; providerKind = 'AntigravityCli'
                    contextWindow = 1000000; supportsTools = $true; supportsReasoning = $true; badge = 'agy'
                    supportedEfforts = @('Low', 'Medium', 'High', 'ExtraHigh'); supportedParameters = @('thought_level')
                },
                [ordered]@{
                    id = 'gemini-helium'; displayName = 'Gemini Helium'; providerId = 'antigravity-cli'; providerName = 'Antigravity CLI'; providerKind = 'AntigravityCli'
                    contextWindow = 1000000; supportsTools = $true; supportsReasoning = $true; badge = 'agy'
                    supportedEfforts = @('Low', 'Medium', 'High', 'ExtraHigh'); supportedParameters = @('thought_level')
                },
                [ordered]@{
                    id = 'claude-opus-5-5'; displayName = 'Claude Opus 5.5'; providerId = 'antigravity-cli'; providerName = 'Antigravity CLI'; providerKind = 'AntigravityCli'
                    contextWindow = 200000; supportsTools = $true; supportsReasoning = $true; badge = 'agy'
                    supportedEfforts = @('Low', 'Medium', 'High', 'ExtraHigh'); supportedParameters = @('thought_level')
                },
                [ordered]@{
                    id = 'claude-sonnet-5-5'; displayName = 'Claude Sonnet 5.5'; providerId = 'antigravity-cli'; providerName = 'Antigravity CLI'; providerKind = 'AntigravityCli'
                    contextWindow = 200000; supportsTools = $true; supportsReasoning = $true; badge = 'agy'
                    supportedEfforts = @('Low', 'Medium', 'High', 'ExtraHigh'); supportedParameters = @('thought_level')
                }
            )
        }
    )
    Write-Utf8NoBom (Join-Path $dataDir 'providers.json') (ConvertTo-Json -InputObject $providers -Depth 8)

    $projects = @(
        [ordered]@{
            id = 'proj-agydesk'
            name = 'AgyDesk'
            localPath = $rootDir
            hostMode = 'Local'
            sshHostId = $null
            isPinned = $true
            lastOpenedAt = $now.AddMinutes(-3).ToString('o')
        }
    )
    Write-Utf8NoBom (Join-Path $dataDir 'projects.json') (ConvertTo-Json -InputObject $projects -Depth 5)

    $beforeMcp = @"
    private Process StartStdioProcess(McpPluginConfig plugin)
    {
        var psi = new ProcessStartInfo(plugin.Command, plugin.Arguments)
        {
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        return Process.Start(psi)!;
    }
"@
    $afterMcp = @"
    internal static ProcessStartInfo BuildStdioStartInfo(McpPluginConfig plugin)
    {
        var command = (plugin.Command ?? string.Empty).Trim();
        var parsedArgs = AgyAcpClient.SplitCommandLineArguments(plugin.Arguments);
        var psi = new ProcessStartInfo(command)
        {
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        foreach (var arg in parsedArgs)
        {
            psi.ArgumentList.Add(arg);
        }
        return psi;
    }
"@
    $unifiedMcp = @"
--- a/src/AgyDesk.Core/Mcp/McpClientService.cs
+++ b/src/AgyDesk.Core/Mcp/McpClientService.cs
@@ -225,8 +225,16 @@
-    private Process StartStdioProcess(McpPluginConfig plugin)
+    internal static ProcessStartInfo BuildStdioStartInfo(McpPluginConfig plugin)
     {
-        var psi = new ProcessStartInfo(plugin.Command, plugin.Arguments)
+        var command = (plugin.Command ?? string.Empty).Trim();
+        var parsedArgs = AgyAcpClient.SplitCommandLineArguments(plugin.Arguments);
+        var psi = new ProcessStartInfo(command)
         {
             RedirectStandardInput = true,
             UseShellExecute = false,
-            CreateNoWindow = true
+            CreateNoWindow = true,
+            WindowStyle = ProcessWindowStyle.Hidden
         };
-        return Process.Start(psi)!;
+        foreach (var arg in parsedArgs)
+        {
+            psi.ArgumentList.Add(arg);
+        }
+        return psi;
     }
"@

    $beforeAgy = @"
        psi.Environment["NO_COLOR"] = "1";
"@
    $afterAgy = @"
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] = "1";
        psi.Environment["AGY_UNIFIED_LOGIN"] = "0";
        psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "1";
"@
    $unifiedAgy = @"
--- a/src/AgyDesk.Core/Agy/AgyAcpClient.cs
+++ b/src/AgyDesk.Core/Agy/AgyAcpClient.cs
@@ -1135,1 +1135,4 @@
         psi.Environment["NO_COLOR"] = "1";
+        psi.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"] = "1";
+        psi.Environment["AGY_UNIFIED_LOGIN"] = "0";
+        psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "1";
"@

    $convHero = [ordered]@{
        id = 'conv-hero-01'
        projectId = 'proj-agydesk'
        title = 'Portable agy Isolation & MCP Hardening'
        hostMode = 'Local'
        sshHostId = $null
        gitBranch = 'main'
        providerId = 'antigravity-cli'
        modelId = 'gemini-4-carbon'
        thinkingEffort = 'High'
        workspaceMode = 'Agent'
        permissionMode = 'Auto'
        isPinned = $true
        createdAt = $now.AddMinutes(-18).ToString('o')
        updatedAt = $now.AddMinutes(-2).ToString('o')
        messages = @(
            [ordered]@{
                id = 'm-user-1'
                role = 'user'
                content = 'Isolate agy Google OAuth into portable data/agy-home/ so it never collides with Antigravity App, and switch MCP STDIO arguments to ProcessStartInfo.ArgumentList.'
                timestamp = $now.AddMinutes(-12).ToString('o')
            },
            [ordered]@{
                id = 'm-asst-1'
                role = 'assistant'
                modelDisplay = 'Gemini Carbon'
                providerName = 'Antigravity CLI'
                durationSeconds = 6.4
                timestamp = $now.AddMinutes(-11).ToString('o')
                reasoningContent = 'Checked AgyCliBinaryService, AgyAcpClient, and McpClientService. Using AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1 with AGY_UNIFIED_LOGIN=0 and --gemini-dir keeps tokens in data/agy-home/.gemini/ while preserving system USERPROFILE for workspace tools.'
                usage = [ordered]@{
                    promptTokens = 2940
                    completionTokens = 1880
                    totalTokens = 4820
                    estimatedCostUsd = 0.0
                }
                steps = @(
                    [ordered]@{ id = 's1'; kind = 'Read'; summary = 'Analyzed AgyCliBinaryService.cs'; targetPath = 'src/AgyDesk.Core/Agy/AgyCliBinaryService.cs'; lineRange = '#L234-315'; status = 'Completed'; durationMs = 110 },
                    [ordered]@{ id = 's2'; kind = 'Edit'; summary = 'Edited AgyAcpClient.cs'; targetPath = 'src/AgyDesk.Core/Agy/AgyAcpClient.cs'; addedLines = 3; removedLines = 0; status = 'Completed'; durationMs = 240 },
                    [ordered]@{ id = 's3'; kind = 'Edit'; summary = 'Edited McpClientService.cs'; targetPath = 'src/AgyDesk.Core/Mcp/McpClientService.cs'; addedLines = 12; removedLines = 4; status = 'Completed'; durationMs = 290 },
                    [ordered]@{ id = 's4'; kind = 'Command'; summary = 'Ran dotnet test --no-build'; status = 'Completed'; durationMs = 1420 }
                )
                content = @"
Portable isolation and MCP STDIO argument hardening are now in place:

1. **Portable OAuth Isolation (`data/agy-home/.gemini/`):** `AgyCliBinaryService` and `AgyAcpClient` now pass `AGY_CLI_FORCE_FILE_TOKEN_STORAGE=1`, `AGY_UNIFIED_LOGIN=0`, and `AGY_CLI_DISABLE_AUTO_UPDATE=1` alongside `--gemini-dir`, keeping AgyDesk sessions completely separate from Antigravity App and Windows Credential Manager.
2. **Safe MCP STDIO Arguments:** `McpClientService.BuildStdioStartInfo()` splits quoted paths via `AgyAcpClient.SplitCommandLineArguments(...)` and populates `ProcessStartInfo.ArgumentList`:

```csharp
var parsedArgs = AgyAcpClient.SplitCommandLineArguments(plugin.Arguments);
foreach (var arg in parsedArgs)
{
    psi.ArgumentList.Add(arg);
}
```

All **171 xUnit tests** pass with zero warnings.
"@
                fileDiffs = @(
                    [ordered]@{
                        relativePath = 'src/AgyDesk.Core/Agy/AgyAcpClient.cs'
                        fullPath = (Join-Path $rootDir 'src\AgyDesk.Core\Agy\AgyAcpClient.cs')
                        beforeContent = $beforeAgy
                        afterContent = $afterAgy
                        unifiedDiff = $unifiedAgy
                        addedLines = 3
                        removedLines = 0
                        isNewFile = $false
                    },
                    [ordered]@{
                        relativePath = 'src/AgyDesk.Core/Mcp/McpClientService.cs'
                        fullPath = (Join-Path $rootDir 'src\AgyDesk.Core\Mcp\McpClientService.cs')
                        beforeContent = $beforeMcp
                        afterContent = $afterMcp
                        unifiedDiff = $unifiedMcp
                        addedLines = 12
                        removedLines = 4
                        isNewFile = $false
                    }
                )
            },
            [ordered]@{
                id = 'm-user-2'
                role = 'user'
                content = 'Verify /rewind rollback across multi-turn edits and confirm double-Esc opens the Rewind modal.'
                timestamp = $now.AddMinutes(-4).ToString('o')
            },
            [ordered]@{
                id = 'm-asst-2'
                role = 'assistant'
                modelDisplay = 'Gemini Carbon'
                providerName = 'Antigravity CLI'
                durationSeconds = 3.1
                timestamp = $now.AddMinutes(-3).ToString('o')
                usage = [ordered]@{
                    promptTokens = 1420
                    completionTokens = 640
                    totalTokens = 2060
                    estimatedCostUsd = 0.0
                }
                steps = @(
                    [ordered]@{ id = 's5'; kind = 'Command'; summary = 'Ran dotnet test --filter ConversationRewindHelper'; status = 'Completed'; durationMs = 950 }
                )
                content = 'Verified `/rewind` and `/undo`: rolling back to Turn #1 restores the earliest pre-turn content, deletes newly created files, skips binary diffs safely, blocks `../` path traversal, and restores the original prompt to the composer.'
                fileDiffs = @()
            }
        )
    }
    Write-Utf8NoBom (Join-Path $dataDir 'conversations\conv-hero-01.json') ($convHero | ConvertTo-Json -Depth 10)

    $convSecond = [ordered]@{
        id = 'conv-sec-02'
        projectId = 'proj-agydesk'
        title = 'SSH Known Hosts & Secret Redactor Audit'
        hostMode = 'Local'
        gitBranch = 'main'
        providerId = 'antigravity-cli'
        modelId = 'claude-opus-5-5'
        thinkingEffort = 'High'
        workspaceMode = 'Agent'
        permissionMode = 'RequestReview'
        isPinned = $false
        createdAt = $now.AddHours(-3).ToString('o')
        updatedAt = $now.AddHours(-2).ToString('o')
        messages = @(
            [ordered]@{ id = 'm-s-1'; role = 'user'; content = 'Audit SSH host key verification and scoped secret redaction.'; timestamp = $now.AddHours(-3).ToString('o') },
            [ordered]@{ id = 'm-s-2'; role = 'assistant'; modelDisplay = 'Claude Opus 5.5'; providerName = 'Antigravity CLI'; durationSeconds = 4.2; content = 'Implemented fail-closed known_hosts verification and scoped SecretRedactor storage.'; timestamp = $now.AddHours(-2).ToString('o') }
        )
    }
    Write-Utf8NoBom (Join-Path $dataDir 'conversations\conv-sec-02.json') ($convSecond | ConvertTo-Json -Depth 8)

    $usageSummary = [ordered]@{
        entries = @(
            [ordered]@{ timestamp = $now.AddMinutes(-11).ToString('o'); providerName = 'Antigravity CLI'; modelId = 'gemini-4-carbon'; promptTokens = 2940; completionTokens = 1880; estimatedCostUsd = 0.0 },
            [ordered]@{ timestamp = $now.AddHours(-2).ToString('o'); providerName = 'Antigravity CLI'; modelId = 'claude-opus-5-5'; promptTokens = 4120; completionTokens = 2150; estimatedCostUsd = 0.0 }
        )
    }
    Write-Utf8NoBom (Join-Path $dataDir 'usage.json') ($usageSummary | ConvertTo-Json -Depth 6)
}

function Focus-Window([IntPtr]$hwnd) {
    [void][AgyDeskScreenCapture]::ShowWindow($hwnd, 9)
    [void][AgyDeskScreenCapture]::SetWindowPos($hwnd, [IntPtr](-1), 0, 0, 0, 0, 0x0043)
    [void][AgyDeskScreenCapture]::SetForegroundWindow($hwnd)
    Start-Sleep -Milliseconds 350
}

function Capture-WindowPng([IntPtr]$hwnd, [string]$fileName) {
    Focus-Window $hwnd
    Start-Sleep -Milliseconds 450

    $rect = New-Object AgyDeskScreenCapture+RECT
    [void][AgyDeskScreenCapture]::GetWindowRect($hwnd, [ref]$rect)
    $w = $rect.Right - $rect.Left
    $h = $rect.Bottom - $rect.Top
    if ($w -le 0 -or $h -le 0) {
        throw "Invalid window bounds (${w}x${h}) for $fileName."
    }

    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $gfx = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $gfx.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bmp.Size)
        $target = Join-Path $outDir $fileName
        $bmp.Save($target, [System.Drawing.Imaging.ImageFormat]::Png)
        $kb = [Math]::Round(((Get-Item $target).Length / 1KB), 1)
        Write-Host "Captured $fileName (${w}x${h}, ${kb} KB)"
    }
    finally {
        $gfx.Dispose()
        $bmp.Dispose()
    }
}

function Find-UiaElement([System.Windows.Automation.AutomationElement]$root, [string]$nameContains, [System.Windows.Automation.ControlType]$controlType = $null) {
    $cond = if ($null -ne $controlType) {
        New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, $controlType)
    } else {
        [System.Windows.Automation.Condition]::TrueCondition
    }
    $all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
    for ($i = 0; $i -lt $all.Count; $i++) {
        $el = $all.Item($i)
        $n = $el.Current.Name
        if (-not [string]::IsNullOrEmpty($n) -and $n.IndexOf($nameContains, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
            $r = $el.Current.BoundingRectangle
            if (-not $r.IsEmpty -and $r.Width -gt 2 -and $r.Height -gt 2) {
                return $el
            }
        }
    }
    return $null
}

function Click-UiaElement([System.Windows.Automation.AutomationElement]$root, [string]$nameContains, [System.Windows.Automation.ControlType]$controlType = $null, [int]$waitMs = 700) {
    $el = Find-UiaElement -root $root -nameContains $nameContains -controlType $controlType
    if ($null -eq $el) {
        Write-Warning "UI element not found: '$nameContains'"
        return $false
    }
    $r = $el.Current.BoundingRectangle
    $cx = [int]($r.Left + ($r.Width / 2))
    $cy = [int]($r.Top + ($r.Height / 2))
    [AgyDeskScreenCapture]::ClickAt($cx, $cy)
    Start-Sleep -Milliseconds $waitMs
    return $true
}

$proc = $null
$hwnd = [IntPtr]::Zero
try {
    Stop-DistAgyDesk
    Seed-ShowcaseData

    $proc = Start-Process -FilePath $exePath -WorkingDirectory $distDir -PassThru
    Start-Sleep -Seconds $StartupDelaySeconds

    for ($i = 0; $i -lt 30; $i++) {
        $proc.Refresh()
        if ($proc.HasExited) {
            throw "AgyDesk exited early with code $($proc.ExitCode)."
        }
        $hwnd = [AgyDeskScreenCapture]::FindLargestVisibleWindow($proc.Id)
        if ($hwnd -ne [IntPtr]::Zero) { break }
        Start-Sleep -Milliseconds 300
    }
    if ($hwnd -eq [IntPtr]::Zero) {
        throw 'Could not find visible AgyDesk window.'
    }

    Focus-Window $hwnd
    Start-Sleep -Milliseconds 1200
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)

    # 1. Home & Empty State
    Capture-WindowPng -hwnd $hwnd -fileName 'home-empty.png'

    # 2. Model Picker Popover (click model selector button containing 'Gemini Carbon')
    $clickedModel = Click-UiaElement -root $root -nameContains 'Gemini Carbon' -controlType ([System.Windows.Automation.ControlType]::Button) -waitMs 900
    if (-not $clickedModel) {
        [void](Click-UiaElement -root $root -nameContains 'Auto' -controlType ([System.Windows.Automation.ControlType]::Button) -waitMs 900)
    }
    Capture-WindowPng -hwnd $hwnd -fileName 'model-picker.png'
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Start-Sleep -Milliseconds 450

    # 3. Active Workspace (Hero) with Diff Review Side Panel open
    $rect = New-Object AgyDeskScreenCapture+RECT
    [void][AgyDeskScreenCapture]::GetWindowRect($hwnd, [ref]$rect)
    $scale = ($rect.Right - $rect.Left) / 1360.0

    # Expand Projects -> This Computer in sidebar so the 3-level project tree is visible
    [void](Click-UiaElement -root $root -nameContains 'Projects' -controlType $null -waitMs 450)
    [void](Click-UiaElement -root $root -nameContains 'This Computer' -controlType $null -waitMs 450)

    # Open 'Portable agy Isolation & MCP Hardening' deterministically via Quick Search (Ctrl+K)
    Focus-Window $hwnd
    [System.Windows.Forms.SendKeys]::SendWait('^k')
    Start-Sleep -Milliseconds 650
    $searchCenterX = [int]($rect.Left + (($rect.Right - $rect.Left) / 2))
    $searchFirstRowY = [int]($rect.Top + (165 * $scale))
    [AgyDeskScreenCapture]::ClickAt($searchCenterX, $searchFirstRowY)
    Start-Sleep -Milliseconds 1100

    # Open Diff Review side panel via titlebar Diff icon button immediately to the right of 'Open IDE'
    $openIdeBtn = Find-UiaElement -root $root -nameContains 'Open IDE' -controlType $null
    if ($null -ne $openIdeBtn) {
        $ideRect = $openIdeBtn.Current.BoundingRectangle
        $diffBtnX = [int]($ideRect.Right + (22 * $scale))
        $diffBtnY = [int]($ideRect.Top + ($ideRect.Height / 2))
        [AgyDeskScreenCapture]::ClickAt($diffBtnX, $diffBtnY)
        Start-Sleep -Milliseconds 1100
    }
    Capture-WindowPng -hwnd $hwnd -fileName 'hero-workspace.png'

    # 4. Rewind / Undo Conversation Modal (double-Esc or /rewind fallback)
    [AgyDeskScreenCapture]::ClickAt([int]($rect.Left + (460 * $scale)), [int]($rect.Top + (240 * $scale)))
    Start-Sleep -Milliseconds 250
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Start-Sleep -Milliseconds 140
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Start-Sleep -Milliseconds 700

    $rewindHeader = Find-UiaElement -root $root -nameContains 'Rewind Conversation' -controlType $null
    if ($null -eq $rewindHeader) {
        # Fallback: focus prompt box and invoke /rewind
        $promptEl = Find-UiaElement -root $root -nameContains 'Ask anything' -controlType $null
        if ($null -ne $promptEl) {
            $pr = $promptEl.Current.BoundingRectangle
            [AgyDeskScreenCapture]::ClickAt([int]($pr.Left + 40), [int]($pr.Top + ($pr.Height / 2)))
        }
        else {
            [AgyDeskScreenCapture]::ClickAt([int]($rect.Left + (500 * $scale)), [int]($rect.Bottom - (110 * $scale)))
        }
        Start-Sleep -Milliseconds 300
        [System.Windows.Forms.SendKeys]::SendWait('/rewind')
        Start-Sleep -Milliseconds 250
        # Dismiss slash autocomplete popup first, then submit /rewind
        [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
        Start-Sleep -Milliseconds 200
        [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
        Start-Sleep -Milliseconds 850
        $rewindHeader = Find-UiaElement -root $root -nameContains 'Rewind Conversation' -controlType $null
    }
    Write-Host ("RewindModalVisible=" + ($null -ne $rewindHeader))
    Capture-WindowPng -hwnd $hwnd -fileName 'rewind-modal.png'
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Start-Sleep -Milliseconds 450

    # 5. Settings -> Antigravity CLI Configuration (switch tab to Google Account, wait for toast auto-dismiss for crisp shot)
    [void](Click-UiaElement -root $root -nameContains 'Settings' -controlType ([System.Windows.Automation.ControlType]::Button) -waitMs 850)
    [void](Click-UiaElement -root $root -nameContains 'Google Account' -controlType ([System.Windows.Automation.ControlType]::Button) -waitMs 4200)
    Capture-WindowPng -hwnd $hwnd -fileName 'settings-providers.png'
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Start-Sleep -Milliseconds 450

    # 6. About & Portable Updater Modal (open top-left AgyDesk menu -> About AgyDesk)
    $rect = New-Object AgyDeskScreenCapture+RECT
    [void][AgyDeskScreenCapture]::GetWindowRect($hwnd, [ref]$rect)
    # Top-left logo menu button in frameless titlebar
    [AgyDeskScreenCapture]::ClickAt($rect.Left + 26, $rect.Top + 19)
    Start-Sleep -Milliseconds 650
    $clickedAbout = Click-UiaElement -root ([System.Windows.Automation.AutomationElement]::RootElement) -nameContains 'About AgyDesk' -waitMs 900
    if (-not $clickedAbout) {
        # Fallback: click About menu item offset below logo menu
        [AgyDeskScreenCapture]::ClickAt($rect.Left + 80, $rect.Top + 135)
        Start-Sleep -Milliseconds 900
    }
    Capture-WindowPng -hwnd $hwnd -fileName 'about-updater.png'
}
finally {
    if ($hwnd -ne [IntPtr]::Zero) {
        [void][AgyDeskScreenCapture]::SetWindowPos($hwnd, [IntPtr](-2), 0, 0, 0, 0, 0x0043)
    }
    Stop-DistAgyDesk
    if (Test-Path $dataDir) {
        Remove-Item -Path $dataDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if ($backupDataDir -and (Test-Path $backupDataDir)) {
        Move-Item -Path $backupDataDir -Destination $dataDir -Force
    }
}
