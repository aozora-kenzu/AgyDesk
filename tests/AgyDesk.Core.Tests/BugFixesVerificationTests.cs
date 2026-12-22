using System.Diagnostics;
using System.Text.Json.Nodes;
using AgyDesk.Core.Agent;
using AgyDesk.Core.Agy;
using AgyDesk.Core.Automations;
using AgyDesk.Core.Markdown;
using AgyDesk.Core.Mcp;
using AgyDesk.Core.Models;
using AgyDesk.Core.Security;
using AgyDesk.Core.Storage;
using AgyDesk.Core.SystemServices;
using Xunit;

namespace AgyDesk.Core.Tests;

public sealed class BugFixesVerificationTests
{
    [Fact]
    public async Task WorkspaceTools_RejectsPathsEscapingWorkspaceRoot()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_wsroot_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            Assert.True(WorkspaceTools.TryResolveWithinWorkspace(temp, "src/file.txt", out var validPath, out _));
            Assert.StartsWith(Path.GetFullPath(temp), validPath, StringComparison.OrdinalIgnoreCase);

            Assert.True(WorkspaceTools.TryResolveWithinWorkspace(temp, Path.Combine(temp, "nested", "a.txt"), out _, out _));

            // Traversal ../ keluar workspace harus ditolak
            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(temp, "../outside.txt", out _, out var err1));
            Assert.Contains("outside", err1, StringComparison.OrdinalIgnoreCase);

            // Absolute path keluar workspace harus ditolak
            var outsideAbs = Path.GetFullPath(Path.Combine(temp, "..", "system-secret.txt"));
            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(temp, outsideAbs, out _, out _));

            // Jebakan sibling prefix (mis. C:\tmp\proj vs C:\tmp\proj2\x.txt) harus ditolak
            var siblingPrefix = temp.TrimEnd(Path.DirectorySeparatorChar) + "2" + Path.DirectorySeparatorChar + "x.txt";
            Assert.False(WorkspaceTools.TryResolveWithinWorkspace(temp, siblingPrefix, out _, out _));

            var tools = new WorkspaceTools(new SecretRedactor());
            var readRes = await tools.ExecuteAsync("read_file", """{"path":"../outside.txt"}""", temp, HostMode.Local, null, CancellationToken.None);
            Assert.True(readRes.IsError);
            Assert.Equal("Access denied", readRes.Summary);

            var writeRes = await tools.ExecuteAsync("write_file", """{"path":"../pwned.txt","content":"nope"}""", temp, HostMode.Local, null, CancellationToken.None);
            Assert.True(writeRes.IsError);
            Assert.Equal("Access denied", writeRes.Summary);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task GitHubUpdateService_RejectsUpdateWhenSha256AssetIsMissing()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_upd_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            var log = new AppLogService(paths, new SecretRedactor());
            using var http = new HttpClient();
            var updater = new GitHubUpdateService(http, paths, log);

            var info = new UpdateInfo
            {
                CurrentVersion = "1.0.0",
                LatestVersion = "1.1.0",
                IsUpdateAvailable = true,
                ExeDownloadUrl = "https://example.invalid/AgyDesk.exe",
                Sha256DownloadUrl = string.Empty
            };

            var result = await updater.DownloadAndPrepareUpdateAsync(info);
            Assert.False(result.Success);
            Assert.Null(result.ScriptPath);
            Assert.Contains("sha256", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.EnumerateFiles(paths.UpdatesDirectory));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, "~")]
    [InlineData("", "~")]
    [InlineData("~", "~")]
    [InlineData("~/my project", "~/'my project'")]
    [InlineData("/var/my app/dir", "'/var/my app/dir'")]
    [InlineData("/opt/it's here", "'/opt/it'\"'\"'s here'")]
    public void WorkspaceTools_QuotePosixRemotePath_HandlesSpacesAndQuotes(string? input, string expected)
    {
        Assert.Equal(expected, WorkspaceTools.QuotePosixRemotePath(input));
    }

    [Fact]
    public void WorkspaceTools_BuildSshStartInfo_UsesArgumentListWithSafeQuoting()
    {
        var host = new SshHostConfig
        {
            Host = "example.com",
            Username = "dev",
            Port = 2222,
            IdentityFile = "C:/keys/my key.pem",
            DefaultRemotePath = "/srv/my app"
        };

        var psi = WorkspaceTools.BuildSshStartInfo(host, "ls -la");
        Assert.Equal("ssh", psi.FileName);
        Assert.Contains("-i", psi.ArgumentList);
        Assert.Contains("C:/keys/my key.pem", psi.ArgumentList);
        Assert.Contains("dev@example.com", psi.ArgumentList);
        Assert.Equal("cd '/srv/my app' && ls -la", psi.ArgumentList[^1]);
    }

    [Fact]
    public async Task WorkspaceTools_SearchFiles_RegexTimeoutPreventsHanging()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_regex_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            // Pola backtracking berat (a+)+$ terhadap baris panjang tanpa akhiran 'a'
            var file = Path.Combine(temp, "sample.txt");
            File.WriteAllText(file, new string('a', 60) + "!");

            var tools = new WorkspaceTools(new SecretRedactor());
            var sw = Stopwatch.StartNew();
            var res = await tools.ExecuteAsync("search_files", """{"query":"(a+)+$","is_regex":true}""", temp, HostMode.Local, null, CancellationToken.None);
            sw.Stop();

            Assert.False(res.IsError);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Regex search took too long: {sw.Elapsed}");
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task McpClientService_DrainsLargeStderrWithoutDeadlock()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_mcp_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            var log = new AppLogService(paths, new SecretRedactor());
            using var http = new HttpClient();
            var mcp = new McpClientService(http, log);

            // Tulis >24 KB ke stderr sebelum merespons JSON-RPC initialize & tools/list
            var script = """
                [Console]::Error.WriteLine(('E' * 24576))
                $null = [Console]::In.ReadLine()
                [Console]::Out.WriteLine('{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2024-11-05","capabilities":{},"serverInfo":{"name":"test","version":"1.0"}}}')
                $null = [Console]::In.ReadLine()
                $null = [Console]::In.ReadLine()
                [Console]::Out.WriteLine('{"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"ping","description":"ok","inputSchema":{"type":"object"}}]}}')
                """;
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));

            var plugin = new McpPluginConfig
            {
                Name = "stderr-test",
                Transport = McpTransport.Stdio,
                Command = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -EncodedCommand {encoded}"
            };

            var (ok, tools, _) = await mcp.DiscoverToolsAsync(plugin);
            Assert.True(ok);
            Assert.Single(tools);
            Assert.Equal("ping", tools[0].Name);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void AgyAcpClient_BuildMcpServersPayload_PreservesQuotedArgsAndEnv()
    {
        var args = AgyAcpClient.SplitCommandLineArguments("--config \"C:\\My Folder\\cfg.json\" --note 'hello world' --flag");
        Assert.Equal(["--config", @"C:\My Folder\cfg.json", "--note", "hello world", "--flag"], args);

        var plugin = new McpPluginConfig
        {
            Name = "custom-mcp",
            Enabled = true,
            Transport = McpTransport.Stdio,
            Command = "node",
            Arguments = "\"C:\\My Tools\\server.js\" --mode 'strict'",
            EnvironmentVariables = new Dictionary<string, string>
            {
                ["API_TOKEN"] = "secret-val",
                ["LOG_LEVEL"] = "debug"
            }
        };

        var payload = AgyAcpClient.BuildMcpServersPayload([plugin]);
        Assert.Single(payload);
        var entry = payload[0]!.AsObject();
        var argsArr = entry["args"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal([@"C:\My Tools\server.js", "--mode", "strict"], argsArr);

        var envArr = entry["env"]!.AsArray().Select(n => n!.AsObject()).ToList();
        Assert.Equal(2, envArr.Count);
        Assert.Contains(envArr, e => e["name"]!.GetValue<string>() == "API_TOKEN" && e["value"]!.GetValue<string>() == "secret-val");
        Assert.Contains(envArr, e => e["name"]!.GetValue<string>() == "LOG_LEVEL" && e["value"]!.GetValue<string>() == "debug");
    }

    [Fact]
    public void McpClientService_BuildStdioStartInfo_UsesArgumentListWithParsedQuotedArguments()
    {
        var plugin = new McpPluginConfig
        {
            Name = "fs-mcp",
            Transport = McpTransport.Stdio,
            Command = "node",
            Arguments = "server.js --config \"C:\\My Tools\\config.json\" --root \"C:\\My Dir\\\" --mode 'strict mode'",
            EnvironmentVariables = new Dictionary<string, string>
            {
                ["MCP_TOKEN"] = "token-123456"
            }
        };

        var psi = McpClientService.BuildStdioStartInfo(plugin);
        Assert.Equal("node", psi.FileName);
        Assert.Equal(string.Empty, psi.Arguments);
        Assert.Equal(
            ["server.js", "--config", @"C:\My Tools\config.json", "--root", @"C:\My Dir\", "--mode", "strict mode"],
            psi.ArgumentList);
        Assert.Equal("token-123456", psi.Environment["MCP_TOKEN"]);

        // Batch wrapper (.cmd/.bat) tetap memakai cmd.exe /d /v:off /c secara aman
        var batchPlugin = new McpPluginConfig
        {
            Name = "batch-mcp",
            Transport = McpTransport.Stdio,
            Command = @"C:\Tools\My MCP\server.cmd",
            Arguments = "--dir \"C:\\My Work\""
        };
        var batchPsi = McpClientService.BuildStdioStartInfo(batchPlugin);
        Assert.Equal("cmd.exe", batchPsi.FileName);
        Assert.Empty(batchPsi.ArgumentList);
        Assert.StartsWith("/d /v:off /c \"", batchPsi.Arguments);
        Assert.Contains("\"C:\\Tools\\My MCP\\server.cmd\"", batchPsi.Arguments);
        Assert.Contains("\"C:\\My Work\"", batchPsi.Arguments);
    }

    private static void TryDeleteDirectory(string path)
    {
        for (var i = 0; i < 5; i++)
        {
            if (!Directory.Exists(path)) return;
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i == 4) return;
                Thread.Sleep(40);
            }
        }
    }

    [Fact]
    public async Task GitService_RunGitAsync_KillsProcessAndReturnsCleanlyOnCancellation()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_gitcancel_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var (code, _, stderr) = await AgyDesk.Core.Git.GitService.RunGitAsync(temp, "status", cts.Token);
            Assert.Equal(-1, code);
            Assert.Contains("cancelled", stderr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Fact]
    public async Task WorkspaceTools_ExecuteGitAsync_ReturnsCleanErrorOnCancellation()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_wsgitcancel_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var tools = new WorkspaceTools(new SecretRedactor());
            var outcome = await tools.ExecuteAsync("git_status", "{}", temp, HostMode.Local, null, cts.Token);
            Assert.True(outcome.IsError);
            Assert.Contains("cancelled", outcome.Output, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Fact]
    public async Task WorkspaceTools_RemoteWriteAbortsWhenReadReturnsPermissionError()
    {
        var fakeSsh = new FakeSshClient
        {
            ReadResult = (Handled: true, Exists: true, Content: string.Empty, Error: "Permission denied")
        };
        using var tools = new WorkspaceTools(new SecretRedactor(), fakeSsh);
        var sshHost = new SshHostConfig { Name = "prod", Host = "example.test", Username = "ubuntu" };

        var outcome = await tools.ExecuteAsync(
            "write_file",
            """{"path":"config.yml","content":"overwritten"}""",
            string.Empty,
            HostMode.Ssh,
            sshHost,
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("Aborted write", outcome.Output);
        Assert.False(fakeSsh.WriteCalled);
    }

    [Fact]
    public async Task WorkspaceTools_SshModeNeverFallsBackToLocalWorkspaceFiles()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_ssh_nofb_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var localFile = Path.Combine(temp, "secret.txt");
            File.WriteAllText(localFile, "LOCAL_CONTENT");

            var fakeSsh = new FakeSshClient
            {
                ReadResult = (Handled: false, Exists: false, Content: string.Empty, Error: string.Empty),
                WriteResult = (Handled: false, Error: string.Empty),
                ListResult = (Handled: false, Items: [], Error: string.Empty)
            };
            using var tools = new WorkspaceTools(new SecretRedactor(), fakeSsh);
            var sshHost = new SshHostConfig { Name = "remote-box", Host = "remote.example.test", Username = "dev" };

            var readRes = await tools.ExecuteAsync("read_file", """{"path":"secret.txt"}""", temp, HostMode.Ssh, sshHost, CancellationToken.None);
            var writeRes = await tools.ExecuteAsync("write_file", """{"path":"secret.txt","content":"MUTATED"}""", temp, HostMode.Ssh, sshHost, CancellationToken.None);
            var editRes = await tools.ExecuteAsync("edit_file", """{"path":"secret.txt","target":"LOCAL","replacement":"HACKED"}""", temp, HostMode.Ssh, sshHost, CancellationToken.None);
            var listRes = await tools.ExecuteAsync("list_directory", "{}", temp, HostMode.Ssh, sshHost, CancellationToken.None);
            var searchRes = await tools.ExecuteAsync("search_files", """{"query":"LOCAL"}""", temp, HostMode.Ssh, sshHost, CancellationToken.None);

            Assert.True(readRes.IsError);
            Assert.True(writeRes.IsError);
            Assert.True(editRes.IsError);
            Assert.True(listRes.IsError);
            Assert.True(searchRes.IsError);
            Assert.Equal("LOCAL_CONTENT", File.ReadAllText(localFile));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void UnifiedDiffBuilder_DoesNotCountPhantomLineForTrailingNewline()
    {
        var created = UnifiedDiffBuilder.Build("new.txt", "/tmp/new.txt", string.Empty, "line1\nline2\n", isNewFile: true);
        Assert.Equal(2, created.AddedLines);
        Assert.Equal(0, created.RemovedLines);

        var deleted = UnifiedDiffBuilder.Build("old.txt", "/tmp/old.txt", "line1\n", string.Empty, isNewFile: false);
        Assert.Equal(0, deleted.AddedLines);
        Assert.Equal(1, deleted.RemovedLines);
    }

    [Fact]
    public void GitHubUpdateService_CleanupLeftoverBackups_RemovesBakAndStaleArtifacts()
    {
        var temp = Path.Combine(Path.GetTempPath(), "kryon_cleanup_" + Guid.NewGuid().ToString("N"));
        var updatesDir = Path.Combine(temp, "data", "updates");
        Directory.CreateDirectory(updatesDir);
        try
        {
            var fakeExe = Path.Combine(temp, "AgyDesk.exe");
            var fakeBak = fakeExe + ".bak";
            var staleScript = Path.Combine(updatesDir, "apply-update.ps1");
            File.WriteAllText(fakeExe, "new");
            File.WriteAllText(fakeBak, "old");
            File.WriteAllText(staleScript, "# script");
            File.SetLastWriteTimeUtc(staleScript, DateTime.UtcNow.AddMinutes(-10));

            GitHubUpdateService.CleanupLeftoverBackups(fakeExe, updatesDir);

            Assert.True(File.Exists(fakeExe));
            Assert.False(File.Exists(fakeBak));
            Assert.False(File.Exists(staleScript));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void AgentActivityFormatter_FormatsDurationCleanFileNameAndCommands()
    {
        Assert.Equal("5.9s", AgentActivityFormatter.FormatDuration(5.9));
        Assert.Equal("1m", AgentActivityFormatter.FormatDuration(60));
        Assert.Equal("4m 5s", AgentActivityFormatter.FormatDuration(245.1));

        var rawJson = """{"path":"C:\\EnvStackUI\\www\\apps_build\\AgyDesk\\src\\AgyDesk.Core\\Providers\\ResilientHttpHandler.cs"}""";
        var summary = AgentActivityFormatter.CleanStepSummary("Viewing ryonDesk.Core/Providers/ResilientHttpHandler.cs", AgentStepKind.Read, rawJson);
        Assert.Equal("Viewing ResilientHttpHandler.cs", summary);

        Assert.Equal("Checked git diff", AgentActivityFormatter.CleanStepSummary("git --no-pager diff -- src/AgyDesk.Core/Agent/UnifiedDiffBuilder.cs", AgentStepKind.Git));
        Assert.Equal("Ran dotnet test", AgentActivityFormatter.CleanStepSummary("Set-Location 'C:\\proj'; dotnet test --nologo", AgentStepKind.Command));
    }

    [Fact]
    public void AgyUsageService_ParseUsageJson_HandlesLogPrefixAndClampsOverflowFraction()
    {
        var raw = """
            [INFO] Fetching usage quota...
            {"plan":"pro","quotas":[{"modelGroup":"Gemini","window":"5h","remaining_fraction":1.05},{"modelGroup":"Claude","window":"weekly","used_fraction":1.2}]}
            [INFO] Done
            """;

        var info = AgyUsageService.ParseUsageJson(raw);
        Assert.NotNull(info);
        Assert.Equal(2, info.Buckets.Count);
        Assert.Equal(100.0, info.Buckets[0].PercentRemaining);
        Assert.Equal(0.0, info.Buckets[0].PercentUsed);
        Assert.Equal(100.0, info.Buckets[1].PercentUsed);
        Assert.Equal(0.0, info.Buckets[1].PercentRemaining);
    }

    [Fact]
    public void MarkdownParser_KeepsExternalLinksAsLink_CapsRecursion_AndExtractsNonParagraphInlines()
    {
        var inlines = MarkdownParser.ParseInlines("See [README.md](https://example.org/docs/README.md) and https://example.org/config.json");
        var links = inlines.Where(i => i.Kind == MdInlineKind.Link || i.Kind == MdInlineKind.FileRef).ToList();
        Assert.Equal(2, links.Count);
        Assert.All(links, l =>
        {
            Assert.Equal(MdInlineKind.Link, l.Kind);
            Assert.True(l.IsLink);
            Assert.False(l.IsFileRef);
        });

        var headingInlines = MarkdownParser.ParseInlines("# Heading with **bold**\n- list item");
        Assert.Contains(headingInlines, i => i.IsBold && i.Text == "bold");
        Assert.Contains(headingInlines, i => i.Text.Contains("list item", StringComparison.Ordinal));

        // Nested quotes > 80 level tidak boleh memicu StackOverflowException
        var deepNested = string.Concat(Enumerable.Repeat("> ", 90)) + "deep text";
        var blocks = MarkdownParser.ParseBlocks(deepNested);
        Assert.NotEmpty(blocks);
    }

    [Fact]
    public void WindowStateService_ClampToMonitors_HandlesDeadZoneDpiAndMinimizedSentinel()
    {
        var monitors = new List<MonitorWorkArea>
        {
            new(0, 0, 1920, 1080, Scaling: 1.5, IsPrimary: true),
            new(1920, 0, 1920, 1440, Scaling: 1.0, IsPrimary: false)
        };

        // Koordinat minimized (-32000, -32000) harus pulih ke monitor utama dengan skala DPI 1.5x (maks DIP = 1280x720)
        var minimized = new WindowState { X = -32000, Y = -32000, Width = 1360, Height = 840 };
        var recovered = WindowStateService.ClampToMonitors(minimized, monitors);
        Assert.InRange(recovered.X, 0, 1920);
        Assert.InRange(recovered.Y, 0, 1080);
        Assert.True(recovered.Width <= 1280);
        Assert.True(recovered.Height <= 720);

        // Dead-zone L-shaped (di bawah monitor kiri pada Y = 1200) harus jatuh ke monitor terdekat yang valid
        var deadZone = new WindowState { X = 200, Y = 1250, Width = 1000, Height = 700 };
        var clamped = WindowStateService.ClampToMonitors(deadZone, monitors);
        Assert.True(clamped.Y + (clamped.Height * 1.5) <= 1080 + 1 || clamped.X >= 1920);
    }

    [Fact]
    public void ChatScrollVisibilityHelper_UnpinsWhenUserScrollsUpDuringSimultaneousLayoutGrowth()
    {
        var res = ChatScrollVisibilityHelper.UpdateAutoScrollPin(
            currentlyPinned: true,
            offsetY: 320,
            extentHeight: 1320,
            viewportHeight: 600,
            offsetDeltaY: -80,
            extentDeltaY: 120,
            viewportDeltaY: 0);

        Assert.False(res.IsPinned);
        Assert.True(res.IsManualUserScroll);
    }

    [Fact]
    public void ComposerListHelper_IncrementsLargeOrderedNumbersWithoutOverflow()
    {
        var input = "2147483647. max int item";
        var (handled, newText, _) = ComposerListHelper.HandleShiftEnter(input, input.Length);
        Assert.True(handled);
        Assert.Equal("2147483647. max int item\n2147483648. ", newText);
    }

    [Fact]
    public void Models_PluginAndAutomation_RaisePropertyChangedForUiBindings()
    {
        var plugin = new McpPluginConfig { Name = "Test" };
        var pluginProps = new List<string>();
        plugin.PropertyChanged += (_, e) => { if (e.PropertyName is not null) pluginProps.Add(e.PropertyName); };
        plugin.Enabled = true;
        plugin.LastStatus = "Testing...";
        plugin.Transport = McpTransport.Http;
        plugin.EndpointUrl = "https://example.org/mcp";

        Assert.Contains(nameof(McpPluginConfig.Enabled), pluginProps);
        Assert.Contains(nameof(McpPluginConfig.LastStatus), pluginProps);
        Assert.Contains(nameof(McpPluginConfig.Transport), pluginProps);
        Assert.Contains(nameof(McpPluginConfig.DisplayTarget), pluginProps);
        Assert.Equal("https://example.org/mcp", plugin.DisplayTarget);

        var task = new AutomationTask { Name = "Daily" };
        var taskProps = new List<string>();
        task.PropertyChanged += (_, e) => { if (e.PropertyName is not null) taskProps.Add(e.PropertyName); };
        task.Enabled = true;
        task.LastStatus = "Succeeded";

        Assert.Contains(nameof(AutomationTask.Enabled), taskProps);
        Assert.Contains(nameof(AutomationTask.LastStatus), taskProps);
    }

    [Fact]
    public void CoreSecurityAndHelpers_VerifySshSandboxSemVerCronSecretsDiffAndFormatter()
    {
        // H5: SshSessionPool tilde & sandbox
        Assert.True(SshSessionPool.TryResolveRemotePath("~", "src/app.cs", "/home/dev", out var okRemote, out _));
        Assert.Equal("/home/dev/src/app.cs", okRemote);
        Assert.False(SshSessionPool.TryResolveRemotePath("~", "/etc/shadow", "/home/dev", out _, out _));
        Assert.False(SshSessionPool.TryResolveRemotePath("/srv/app", "../../etc/passwd", "/home/dev", out _, out _));

        // H10: SemVer prerelease, version sanitization, trusted URL (strict repo + CDN redirect)
        Assert.True(GitHubUpdateService.CompareSemVer("1.2.0", "1.2.0-beta.1") > 0);
        Assert.DoesNotContain("..", GitHubUpdateService.SanitizeVersionForFileName("../../1.2.0"));
        var ghHost = "github" + ".com";
        var repoPath = $"{GitHubUpdateService.RepoOwner}/{GitHubUpdateService.RepoName}";
        Assert.False(GitHubUpdateService.IsTrustedUpdateUrl($"http://{ghHost}/{repoPath}/releases/download/v1.0.0/AgyDesk.exe"));
        Assert.False(GitHubUpdateService.IsTrustedUpdateUrl($"https://{ghHost}/other-org/other-repo/releases/download/v1.0.0/AgyDesk.exe"));
        Assert.True(GitHubUpdateService.IsTrustedUpdateUrl($"https://{ghHost}/{repoPath}/releases/download/v1.0.0/AgyDesk.exe"));
        Assert.False(GitHubUpdateService.IsTrustedUpdateUrl("https://objects.githubusercontent.com/asset", allowRedirectCdn: false));
        Assert.True(GitHubUpdateService.IsTrustedUpdateUrl("https://objects.githubusercontent.com/asset", allowRedirectCdn: true));

        // H12: New cron task anchored to CreatedAt does not misfire immediately
        var createdAt = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var cronTask = new AutomationTask { Enabled = true, Prompt = "audit", CronExpression = "0 10 * * *", CreatedAt = createdAt };
        Assert.False(AutomationSchedulerService.IsDue(cronTask, createdAt, TimeZoneInfo.Utc));

        // M15: SecretRedactor covers OAuth/JWT/headers/JSON fields
        var redactor = new SecretRedactor();
        Assert.Contains(SecretRedactor.Replacement, redactor.Redact("token=ya29.a0AfH6SMC1234567890abcdefg"));
        Assert.Contains(SecretRedactor.Replacement, redactor.Redact("refresh=1//0gAbCdEfGhIjKlMnOpQrStUvWx"));
        Assert.Contains(SecretRedactor.Replacement, redactor.Redact("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature123456"));
        Assert.Contains(SecretRedactor.Replacement, redactor.Redact("x-goog-api-key: supersecretkey123456"));
        Assert.Contains(SecretRedactor.Replacement, redactor.Redact("{\"access_token\":\"secret-value-123456\"}"));

        // M7 & M8: UnifiedDiffBuilder hunk 0,0 and --/++ lines inside hunk
        var newDiff = UnifiedDiffBuilder.Build("a.cs", "a.cs", string.Empty, "--comment\n++inc\n", isNewFile: true);
        Assert.Contains("@@ -0,0 +1,2 @@", newDiff.UnifiedDiff);
        var rich = UnifiedDiffBuilder.BuildRichDiffLines(newDiff);
        Assert.Contains(rich, l => l.Prefix == "+" && l.Text == "++inc");

        // M2 & L8: AgentActivityFormatter non-numeric view_range & POSIX file://
        var (details, _) = AgentActivityFormatter.FormatToolDetails("""{"path":"a.cs","view_range":["bad",10]}""", null, AgentStepKind.Read);
        Assert.Contains("a.cs", details);
        Assert.Equal("/etc/hosts", AgentActivityFormatter.NormalizePathString("file:///etc/hosts"));
    }

    [Fact]
    public void SecretRedactor_ScopedRegistration_PreservesMcpSecretsAcrossWorkspaceStoreSync()
    {
        var temp = Path.Combine(Path.GetTempPath(), "agydesk_redactor_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            var redactor = new SecretRedactor();
            using var store = new WorkspaceStore(paths, redactor);

            const string mcpSecret = "mcp-super-secret-token-99887766";
            redactor.SetScopedSecrets("mcp:plug-1", [mcpSecret]);

            // Memuat & menyimpan settings/providers di setiap turn tidak boleh menghapus secret scope MCP
            var settings = store.LoadSettings();
            store.SaveSettings(settings);
            var providers = store.LoadProviders();
            store.SaveProviders(providers);

            var redacted = redactor.Redact($"Authorization value={mcpSecret}");
            Assert.Contains(SecretRedactor.Replacement, redacted);
            Assert.DoesNotContain(mcpSecret, redacted);

            // Secret env plugin yang tersimpan di WorkspaceStore juga otomatis teregistrasi
            const string storedPluginSecret = "plugin-stored-token-11223344";
            store.SavePlugins([new McpPluginConfig
            {
                Id = "p1",
                Name = "Demo",
                EnvironmentVariables = new Dictionary<string, string> { ["API_TOKEN"] = storedPluginSecret }
            }]);
            Assert.Contains(SecretRedactor.Replacement, redactor.Redact($"leak={storedPluginSecret}"));
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Fact]
    public void AgyAcpClient_BuildCmdBatchArguments_UsesSafeFlagsAndRejectsMetacharacters()
    {
        var safe = AgyAcpClient.BuildCmdBatchArguments(@"C:\Tools\My Dir\agy.cmd", ["acp", "--gemini-dir", @"C:\Data\dir (1)"]);
        Assert.StartsWith("/d /v:off /c \"", safe);
        Assert.Contains("\"C:\\Tools\\My Dir\\agy.cmd\"", safe);
        Assert.Contains("\"C:\\Data\\dir (1)\"", safe);

        Assert.Throws<ArgumentException>(() => AgyAcpClient.BuildCmdBatchArguments(@"C:\agy.cmd", ["%PATH%"]));
        Assert.Throws<ArgumentException>(() => AgyAcpClient.BuildCmdBatchArguments(@"C:\agy.cmd", ["bad\"quote"]));
        Assert.Throws<ArgumentException>(() => AgyAcpClient.BuildCmdBatchArguments(@"C:\agy.cmd", ["line1\nline2"]));
    }

    [Fact]
    public void SshSessionPool_VerifyHostKeyAgainstKnownHosts_ValidatesFingerprintKnownHostsAndRevoked()
    {
        var temp = Path.Combine(Path.GetTempPath(), "agydesk_kh_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var hostKey = System.Text.Encoding.UTF8.GetBytes("mock-ssh-ed25519-public-key-bytes-123456");
            var hostKeyB64 = Convert.ToBase64String(hostKey);
            var sha256B64 = "SHA256:" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(hostKey)).TrimEnd('=');

            // 1. Fingerprint eksplisit cocok / tidak cocok
            Assert.True(SshSessionPool.VerifyHostKeyAgainstKnownHosts("prod.example.test", 22, "ssh-ed25519", hostKey, sha256B64));
            Assert.False(SshSessionPool.VerifyHostKeyAgainstKnownHosts("prod.example.test", 22, "ssh-ed25519", hostKey, "SHA256:wrongfingerprint"));

            // 2. Fail-closed bila file known_hosts tidak ada
            var missingKh = Path.Combine(temp, "missing_known_hosts");
            Assert.False(SshSessionPool.VerifyHostKeyAgainstKnownHosts("prod.example.test", 22, "ssh-ed25519", hostKey, null, missingKh));

            // 3. Cocok dengan known_hosts biasa & port kustom, dan tolak @revoked
            var khPath = Path.Combine(temp, "known_hosts");
            File.WriteAllLines(khPath,
            [
                $"prod.example.test ssh-ed25519 {hostKeyB64}",
                $"[alt.example.test]:2222 ssh-ed25519 {hostKeyB64}",
                $"@revoked revoked.example.test ssh-ed25519 {hostKeyB64}"
            ]);

            Assert.True(SshSessionPool.VerifyHostKeyAgainstKnownHosts("prod.example.test", 22, "ssh-ed25519", hostKey, null, khPath));
            Assert.True(SshSessionPool.VerifyHostKeyAgainstKnownHosts("alt.example.test", 2222, "ssh-ed25519", hostKey, null, khPath));
            Assert.False(SshSessionPool.VerifyHostKeyAgainstKnownHosts("alt.example.test", 22, "ssh-ed25519", hostKey, null, khPath));
            Assert.False(SshSessionPool.VerifyHostKeyAgainstKnownHosts("revoked.example.test", 22, "ssh-ed25519", hostKey, null, khPath));
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Fact]
    public void AgyCliBinaryService_ParseLoginStatusOutput_DetectsSignedOutEvenOnZeroExitCode()
    {
        var status = AgyCliBinaryService.ParseLoginStatusOutput(0, "Status: Not signed in. Run `agy login` to authenticate.");
        Assert.False(status.IsAuthenticated);
        Assert.False(status.CheckFailed);

        var loggedOut = AgyCliBinaryService.ParseLoginStatusOutput(0, "User is currently logged out.");
        Assert.False(loggedOut.IsAuthenticated);
    }

    [Fact]
    public void ImageAttachmentHelper_SaveImageBytes_RejectsInvalidMagicBytes()
    {
        var temp = Path.Combine(Path.GetTempPath(), "agydesk_img_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var fakeBytes = System.Text.Encoding.UTF8.GetBytes("not a real png file");
            Assert.Throws<InvalidDataException>(() => ImageAttachmentHelper.SaveImageBytes(temp, fakeBytes, "image/png", "fake.png"));
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Fact]
    public async Task SingleInstanceGuard_ReleaseFromDifferentThread_AllowsImmediateReacquire()
    {
        var temp = Path.Combine(Path.GetTempPath(), "agydesk_sig_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var guard1 = new SingleInstanceGuard(temp);
            Assert.True(guard1.IsPrimaryInstance);

            // Lepas dari thread ThreadPool yang berbeda dari pembuat guard1
            await Task.Run(() => guard1.Dispose());

            using var guard2 = new SingleInstanceGuard(temp);
            Assert.True(guard2.IsPrimaryInstance);
        }
        finally
        {
            TryDeleteDirectory(temp);
        }
    }

    [Fact]
    public void AppLogEntry_DisplayLine_IncludesTimestampLevelCategoryAndMessage()
    {
        var entry = new AppLogEntry
        {
            Timestamp = new DateTimeOffset(2026, 12, 22, 8, 30, 15, TimeSpan.Zero),
            Level = "WARN",
            Category = "Updater",
            Message = "Checksum mismatch"
        };

        Assert.Contains("[WARN]", entry.DisplayLine);
        Assert.Contains("[Updater]", entry.DisplayLine);
        Assert.Contains("Checksum mismatch", entry.DisplayLine);
    }

    private sealed class FakeSshClient : ISshSessionClient
    {
        public (bool Handled, bool Exists, string Content, string Error) ReadResult { get; set; }
        public (bool Handled, string Error) WriteResult { get; set; } = (true, string.Empty);
        public (bool Handled, List<string> Items, string Error) ListResult { get; set; } = (true, [], string.Empty);
        public bool WriteCalled { get; private set; }

        public Task<(bool Handled, int ExitCode, string StdOut, string StdErr)> TryRunCommandAsync(SshHostConfig host, string command, CancellationToken ct = default)
            => Task.FromResult((false, -1, string.Empty, string.Empty));

        public Task<(bool Handled, bool Exists, string Content, string Error)> TryReadFileAsync(SshHostConfig host, string remotePath, CancellationToken ct = default)
            => Task.FromResult(ReadResult);

        public Task<(bool Handled, string Error)> TryWriteFileAsync(SshHostConfig host, string remotePath, string content, CancellationToken ct = default)
        {
            WriteCalled = true;
            return Task.FromResult(WriteResult);
        }

        public Task<(bool Handled, List<string> Items, string Error)> TryListDirectoryAsync(SshHostConfig host, string remotePath, CancellationToken ct = default)
            => Task.FromResult(ListResult);

        public void Dispose() { }
    }
}
