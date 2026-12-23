using System.Diagnostics;
using System.Text.Json;
using AgyDesk.Core.Agent;
using AgyDesk.Core.Agy;
using AgyDesk.Core.Models;
using AgyDesk.Core.Storage;
using Xunit;

namespace AgyDesk.Core.Tests;

public sealed class AgyCliAndAcpTests
{
    [Fact]
    public void AgyCliBinaryService_ParseOfficialManifest_ValidatesSha512LengthAndUrl()
    {
        var validSha512 = new string('a', 128);
        var downloadUrl = "http://localhost:8080/manifests/agy-windows-amd64.exe";
        var json = $$"""
            {
              "version": "1.6.2",
              "url": "{{downloadUrl}}",
              "sha512": "{{validSha512}}"
            }
            """;

        var parsed = AgyCliBinaryService.ParseOfficialManifest(json);
        Assert.NotNull(parsed);
        Assert.Equal("1.6.2", parsed.Value.Version);
        Assert.Equal(downloadUrl, parsed.Value.DownloadUrl);
        Assert.Equal(validSha512, parsed.Value.Sha512);

        // SHA-512 pendek harus ditolak
        var invalidJson = """{"version":"1.6.2","url":"http://localhost:8080/agy.exe","sha512":"deadbeef"}""";
        Assert.Null(AgyCliBinaryService.ParseOfficialManifest(invalidJson));
    }

    [Fact]
    public void AgyCliBinaryService_ParseLoginStatusOutput_ExtractsEmailAndAuthState()
    {
        var signedIn = AgyCliBinaryService.ParseLoginStatusOutput(0, "Signed in as dev.account@gmail.com (Google AI Pro)\n");
        Assert.True(signedIn.IsAuthenticated);
        Assert.Equal("dev.account@gmail.com", signedIn.AccountLabel);

        var signedOut = AgyCliBinaryService.ParseLoginStatusOutput(1, "Not signed in. Run `agy login` to authenticate.");
        Assert.False(signedOut.IsAuthenticated);
        Assert.Contains("Not signed in", signedOut.AccountLabel);
    }

    [Fact]
    public void AgyCliBinaryService_ParseModelsCliOutput_SupportsJsonAndPlainText()
    {
        var jsonOut = """{"models":[{"id":"gemini-3-pro"},{"id":"claude-sonnet-4-5"}]}""";
        var fromJson = AgyCliBinaryService.ParseModelsCliOutput(jsonOut);
        Assert.Equal(["gemini-3-pro", "claude-sonnet-4-5"], fromJson);

        var textOut = """
            Available models:
            * gemini-3-pro        (default)
            - gemini-2.5-flash    fast
            - claude-sonnet-4-5   reasoning
            """;
        var fromText = AgyCliBinaryService.ParseModelsCliOutput(textOut);
        Assert.Equal(["gemini-3-pro", "gemini-2.5-flash", "claude-sonnet-4-5"], fromText);
    }

    [Fact]
    public void AgyUsageService_ParseUsageJson_ParsesAgy16CommandDataGroups()
    {
        var futureWeekly = DateTimeOffset.UtcNow.AddDays(5).AddHours(11).AddMinutes(10).ToString("O");
        var future5h = DateTimeOffset.UtcNow.AddHours(4).ToString("O");
        var json = $$"""
            {
              "status": "SUCCESS",
              "command": {
                "name": "usage",
                "data": {
                  "groups": [
                    {
                      "name": "Gemini Models",
                      "buckets": [
                        { "id": "gemini-weekly", "name": "Weekly Limit Remaining", "window": "weekly", "remaining_fraction": 0.1169, "reset_time": "{{futureWeekly}}" },
                        { "id": "gemini-5h", "name": "Five Hour Limit Remaining", "window": "5h", "remaining_fraction": 1, "reset_time": "{{future5h}}" }
                      ]
                    },
                    {
                      "name": "Claude and GPT models",
                      "buckets": [
                        { "id": "3p-weekly", "name": "Weekly Limit Remaining", "window": "weekly", "remaining_fraction": 0.0203, "reset_time": "{{futureWeekly}}" },
                        { "id": "3p-5h", "name": "Five Hour Limit Remaining", "window": "5h", "remaining_fraction": 1 }
                      ]
                    }
                  ]
                }
              }
            }
            """;

        var info = AgyUsageService.ParseUsageJson(json);
        Assert.NotNull(info);
        Assert.True(info.HasQuota);
        Assert.Equal(2, info.Groups.Count);
        Assert.Equal("Gemini Models", info.Groups[0].Name);
        Assert.Equal(2, info.Groups[0].Buckets.Count);
        Assert.Equal("Weekly limit", info.Groups[0].Buckets[0].Label);
        Assert.Equal("12% left", info.Groups[0].Buckets[0].RemainingText);
        Assert.StartsWith("Resets in 5d 11h", info.Groups[0].Buckets[0].ResetLabel);
        Assert.Equal("5h limit", info.Groups[0].Buckets[1].Label);
        Assert.Equal("100% left", info.Groups[0].Buckets[1].RemainingText);
        Assert.Equal(string.Empty, info.Groups[0].Buckets[1].ResetLabel);

        Assert.Equal("Claude and GPT models", info.Groups[1].Name);
        Assert.Equal("2% left", info.Groups[1].Buckets[0].RemainingText);
        Assert.Equal("#f87171", info.Groups[1].Buckets[0].RingColorHex);
        Assert.Equal("#34d399", info.Groups[1].Buckets[1].RingColorHex);
    }

    [Fact]
    public void AgyUsageService_ParseUsageJson_ParsesLegacyQuotasArrayAndPicksMostConstrained()
    {
        var json = """
            {
              "plan": "pro",
              "email": "user@example.com",
              "quotas": [
                { "modelGroup": "Gemini Flash", "window": "5h", "remainingFraction": 0.92, "resetsIn": "3h 10m" },
                { "modelGroup": "Gemini Pro", "window": "5h", "remainingPercent": 35.5, "resetsIn": "1h 45m" }
              ]
            }
            """;

        var info = AgyUsageService.ParseUsageJson(json);
        Assert.NotNull(info);
        Assert.True(info.HasQuota);
        Assert.Equal("Antigravity Pro", info.PlanLabel);
        Assert.Equal("user@example.com", info.AccountEmail);
        Assert.Equal(2, info.Buckets.Count);
        Assert.Equal(35.5, info.PrimaryPercentRemaining);
        Assert.Equal(64.5, info.PrimaryPercentUsed);
        Assert.Contains("Gemini Pro", info.PrimarySummary);
        Assert.Equal("36% left", info.PrimaryPercentText);
        Assert.Contains("1h 45m", info.ResetLabel);
    }

    [Fact]
    public void AgyUsageService_ParseUsageText_SupportsTsvAndPlainFallback()
    {
        var tsv = "Gemini Models\tWeekly Limit Remaining\t12%\t\nGemini Models\tFive Hour Limit Remaining\t100%\t\nClaude and GPT models\tWeekly Limit Remaining\t2%\t\n";
        var fromTsv = AgyUsageService.ParseUsageText(tsv);
        Assert.Equal(2, fromTsv.Groups.Count);
        Assert.Equal(3, fromTsv.Buckets.Count);
        Assert.Equal(2.0, fromTsv.PrimaryPercentRemaining);

        var raw = """
            Gemini Pro (5h)    72% remaining   Resets in 2h 15m
            Claude & GPT (5h)  40% used        Resets in 4h 00m
            """;

        var info = AgyUsageService.ParseUsageText(raw);
        Assert.True(info.HasQuota);
        Assert.Equal(2, info.Buckets.Count);
        Assert.Equal(60.0, info.PrimaryPercentRemaining);
        Assert.Equal(40.0, info.PrimaryPercentUsed);
    }

    [Fact]
    public void AgyUsageService_FormatResetTime_FormatsRelativeDuration()
    {
        var now = new DateTimeOffset(2026, 12, 21, 18, 0, 0, TimeSpan.Zero);
        Assert.Equal("Resets in 5d 11h", AgyUsageService.FormatResetTime("2026-12-27T05:14:17Z", now));
        Assert.Equal("Resets in 1d 12h", AgyUsageService.FormatResetTime("2026-12-23T06:52:18Z", now));
        Assert.Equal("Resets in 3h 20m", AgyUsageService.FormatResetTime("2026-12-21T21:20:00Z", now));
    }

    [Fact]
    public void AgyAcpClient_BuildServerArguments_RespectsFlagsAndGeminiDir()
    {
        Assert.Equal(["acp"], AgyAcpClient.BuildServerArguments(false, false, false));
        Assert.Equal(
            ["acp", "--sandbox", "--disable-telemetry", "--dangerously-skip-permissions"],
            AgyAcpClient.BuildServerArguments(true, true, true));
        Assert.Equal(
            ["acp", "--gemini-dir", @"C:\portable\data\agy-apikey-gemini", "--sandbox"],
            AgyAcpClient.BuildServerArguments(true, false, false, @"C:\portable\data\agy-apikey-gemini"));
    }

    [Fact]
    public void AgyAcpClient_EnsureApiKeyGeminiConfig_WritesModelProviderGemini()
    {
        var temp = Path.Combine(Path.GetTempPath(), "agydesk_apikey_" + Guid.NewGuid().ToString("N"));
        try
        {
            AgyAcpClient.EnsureApiKeyGeminiConfig(temp);
            var settingsFile = Path.Combine(temp, "antigravity-cli", "settings.json");
            Assert.True(File.Exists(settingsFile));
            var json = File.ReadAllText(settingsFile);
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("gemini", doc.RootElement.GetProperty("modelProvider").GetString());
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void AgyAcpClient_ParseConfigCurrentValue_ExtractsConfirmedModelAndThoughtLevel()
    {
        var respJson = """
            {
              "configOptions": [
                { "id": "model", "category": "model", "currentValue": "gemini-4-carbon" },
                { "id": "thought_level", "category": "thought_level", "currentValue": "low" }
              ]
            }
            """;
        using var doc = JsonDocument.Parse(respJson);
        Assert.Equal("gemini-4-carbon", AgyAcpClient.ParseConfigCurrentValue(doc.RootElement, "model"));
        Assert.Equal("low", AgyAcpClient.ParseConfigCurrentValue(doc.RootElement, "thought_level"));
    }

    [Fact]
    public void ModelEffortDetector_LocksOrchestratorToStandardMode()
    {
        var orch = new ModelDescriptor
        {
            Id = "gemini-pro-orchestrator-neon",
            DisplayName = "Orchestrator (Neon)",
            ProviderKind = ProviderKind.AntigravityCli
        };
        AgyDesk.Core.Providers.ModelEffortDetector.Apply(orch);
        Assert.False(orch.SupportsReasoning);
        Assert.Equal([ThinkingEffort.Standard], orch.SupportedEfforts);
        Assert.Equal(ThinkingEffort.Standard, AgyDesk.Core.Providers.ModelEffortDetector.ResolveEffort(orch, ThinkingEffort.Low));
    }

    [Fact]
    public void AgyAcpClient_ParsesSessionNewModelsWithoutDuplicateEffortsAndDetectsPerModelEffortsAndTier()
    {
        var sessionNewJson = """
            {
              "sessionId": "sess-123",
              "models": {
                "currentModelId": "gemini-4-neon-high",
                "availableModels": [
                  { "modelId": "gemini-4-neon-low", "name": "Gemini Neon (Low)" },
                  { "modelId": "gemini-4-neon-medium", "name": "Gemini Neon (Medium)" },
                  { "modelId": "gemini-4-neon-high", "name": "Gemini Neon (High)" },
                  { "modelId": "gemini-4-neon-xhigh", "name": "Gemini Neon (XHigh)" },
                  { "modelId": "gemini-4-carbon-low", "name": "Gemini Carbon (Low)" },
                  { "modelId": "gemini-4-carbon-medium", "name": "Gemini Carbon (Medium)" },
                  { "modelId": "gemini-4-carbon-high", "name": "Gemini Carbon (High)" },
                  { "modelId": "gemini-pro-orchestrator-neon", "name": "Orchestrator (Neon)" }
                ]
              },
              "modes": {
                "availableModes": [
                  { "id": "default" },
                  { "id": "accept-edits" },
                  { "id": "auto" },
                  { "id": "plan" }
                ]
              },
              "configOptions": [
                {
                  "id": "model",
                  "category": "model",
                  "options": [
                    { "value": "gemini-4-neon", "name": "Gemini Neon" },
                    { "value": "gemini-4-carbon", "name": "Gemini Carbon" },
                    { "value": "gemini-pro-orchestrator-neon", "name": "Orchestrator (Neon)" }
                  ]
                },
                {
                  "id": "thought_level",
                  "options": [
                    { "value": "low" },
                    { "value": "medium" },
                    { "value": "high" },
                    { "value": "xhigh" }
                  ]
                }
              ],
              "_meta": {
                "antigravity": {
                  "tier": { "name": "Google AI Pro", "id": "g1-pro-tier" }
                }
              }
            }
            """;

        using var doc = JsonDocument.Parse(sessionNewJson);
        var models = AgyAcpClient.ParseNewSessionModels(doc.RootElement);
        Assert.Equal(3, models.Count);
        Assert.Equal("gemini-4-neon", models[0].Id);
        Assert.Equal("Gemini Neon", models[0].DisplayName);
        Assert.Equal("gemini-4-carbon", models[1].Id);
        Assert.Equal("Gemini Carbon", models[1].DisplayName);
        Assert.Equal("gemini-pro-orchestrator-neon", models[2].Id);

        var perModelEfforts = AgyAcpClient.ParsePerModelEfforts(doc.RootElement);
        Assert.Equal([ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High, ThinkingEffort.ExtraHigh], perModelEfforts["gemini-4-neon"]);
        Assert.Equal([ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High], perModelEfforts["gemini-4-carbon"]);
        Assert.False(perModelEfforts.ContainsKey("gemini-pro-orchestrator-neon"));

        Assert.Equal("Google AI Pro", AgyAcpClient.ParseTierName(doc.RootElement));

        var thoughts = AgyAcpClient.ParseConfigOptionValues(doc.RootElement, "thought_level");
        Assert.Equal(["low", "medium", "high", "xhigh"], thoughts);

        var modes = AgyAcpClient.ParseAvailableModes(doc.RootElement);
        Assert.Equal(["default", "accept-edits", "auto", "plan"], modes);
    }

    [Fact]
    public void AgyAcpClient_ParseSessionUpdate_HandlesTextThoughtAndToolCall()
    {
        using var textDoc = JsonDocument.Parse("""{"update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hello Agy"}}}""");
        var text = AgyAcpClient.ParseSessionUpdate(textDoc.RootElement);
        Assert.Equal("text", text.Kind);
        Assert.Equal("Hello Agy", text.Text);

        using var thoughtDoc = JsonDocument.Parse("""{"update":{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"Analyzing..."}}}""");
        var thought = AgyAcpClient.ParseSessionUpdate(thoughtDoc.RootElement);
        Assert.Equal("thought", thought.Kind);
        Assert.Equal("Analyzing...", thought.Text);

        using var toolDoc = JsonDocument.Parse("""{"update":{"sessionUpdate":"tool_call","toolCallId":"tc-1","title":"Read Program.cs","kind":"read","status":"completed","rawInput":{"path":"Program.cs"},"rawOutput":"ok"}}""");
        var tool = AgyAcpClient.ParseSessionUpdate(toolDoc.RootElement);
        Assert.Equal("tool", tool.Kind);
        Assert.Equal("tc-1", tool.ToolId);
        Assert.Equal("Read Program.cs", tool.ToolTitle);
        Assert.Equal("completed", tool.ToolStatus);
    }

    [Fact]
    public void AgyCliBinaryService_PortableIsolation_PreparesHomeSetsEnvAndCleansSessionMarkers()
    {
        var temp = Path.Combine(Path.GetTempPath(), "agydesk_iso_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new PortablePaths(temp);
            paths.EnsureDirectories();

            Assert.Equal(Path.Combine(paths.DataDirectory, "agy-home"), paths.AgyHomeDirectory);
            Assert.Equal(Path.Combine(paths.AgyHomeDirectory, ".gemini"), paths.AgyGeminiDirectory);
            Assert.True(Directory.Exists(paths.AgyHomeDirectory));
            Assert.True(Directory.Exists(paths.AgyGeminiDirectory));

            // Simulasikan marker unified session dan token file di dalam folder portable
            var unifiedMarker = Path.Combine(paths.AgyGeminiDirectory, "antigravity-unified-session");
            var cliDir = Path.Combine(paths.AgyGeminiDirectory, "antigravity-cli");
            Directory.CreateDirectory(cliDir);
            var oauthToken = Path.Combine(cliDir, "antigravity-oauth-token");
            var unifiedToken = Path.Combine(cliDir, "antigravity-oauth-token-unified");
            File.WriteAllText(unifiedMarker, string.Empty);
            File.WriteAllText(oauthToken, "mock-token");
            File.WriteAllText(unifiedToken, "mock-unified-token");

            // EnsurePortableHomePrepared harus menghapus marker unified-session tapi membiarkan token file portable
            AgyCliBinaryService.EnsurePortableHomePrepared(paths);
            Assert.False(File.Exists(unifiedMarker));
            Assert.True(File.Exists(oauthToken));

            // ApplyPortableAuthEnvironment memaksa file token storage, mematikan unified login, mengisolasi USERPROFILE/HOME, dan membersihkan env Gemini API key
            var psi = new ProcessStartInfo("agy.exe") { UseShellExecute = false };
            psi.Environment["GEMINI_API_KEY"] = "AIzaSy-should-be-removed";
            psi.Environment["GOOGLE_GEMINI_BASE_URL"] = "https://custom.invalid";
            AgyCliBinaryService.ApplyPortableAuthEnvironment(psi, paths.AgyHomeDirectory);

            Assert.Equal("1", psi.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]);
            Assert.Equal("0", psi.Environment["AGY_UNIFIED_LOGIN"]);
            Assert.Equal("1", psi.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]);
            Assert.Equal(Path.GetFullPath(paths.AgyHomeDirectory), psi.Environment["USERPROFILE"]);
            Assert.Equal(Path.GetFullPath(paths.AgyHomeDirectory), psi.Environment["HOME"]);
            Assert.False(psi.Environment.ContainsKey("GEMINI_API_KEY"));
            Assert.False(psi.Environment.ContainsKey("GOOGLE_GEMINI_BASE_URL"));

            // CleanupPortableSessionTokens menghapus semua file token & marker saat sign-out
            File.WriteAllText(unifiedMarker, string.Empty);
            AgyCliBinaryService.CleanupPortableSessionTokens(paths.AgyGeminiDirectory);
            Assert.False(File.Exists(unifiedMarker));
            Assert.False(File.Exists(oauthToken));
            Assert.False(File.Exists(unifiedToken));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void AgyAcpClient_TryFormatQuotaError_FormatsFreeTierZeroLimitClearly()
    {
        const string raw429 = "Error 429, Message: You exceeded your current quota... Quota exceeded for metric: generativelanguage.googleapis.com/generate_content_free_tier_requests, limit: 0, model: gemini-4-neon, description: Free Tier. Status: RESOURCE_EXHAUSTED";
        Assert.True(AgyAcpClient.TryFormatQuotaError(raw429, "gemini-4-neon", AgyAuthMode.GeminiApiKey, out var formatted));
        Assert.Contains("limit: 0", formatted);
        Assert.Contains("gemini-4-neon", formatted);
        Assert.Contains("Free Tier", formatted);

        // Non-429 errors should pass through unchanged
        Assert.False(AgyAcpClient.TryFormatQuotaError("Network timeout", "gemini-4-neon", AgyAuthMode.GeminiApiKey, out _));
    }

    [Fact]
    public void AgyCliBinaryService_PathAndVersionHelpers_DetectExistingPathAppendSafelyAndCompareVersions()
    {
        const string dir = @"D:\Aplikasi\AgyDesk\data\bin";
        const string initialPath = @"C:\Windows\System32;C:\Tools\";

        Assert.False(AgyCliBinaryService.PathContainsDirectory(initialPath, dir));

        var appended = AgyCliBinaryService.AppendDirectoryToPath(initialPath, dir);
        Assert.True(AgyCliBinaryService.PathContainsDirectory(appended, dir));
        Assert.True(AgyCliBinaryService.PathContainsDirectory(appended, dir + @"\"));
        Assert.True(AgyCliBinaryService.PathContainsDirectory(appended, dir.ToLowerInvariant()));

        // Tidak menggandakan entri bila sudah ada di PATH
        var appendedAgain = AgyCliBinaryService.AppendDirectoryToPath(appended, dir + @"\");
        Assert.Equal(appended, appendedAgain);

        // Deteksi versi update SemVer
        Assert.True(AgyCliBinaryService.IsNewerVersion("1.6.2", "1.6.1"));
        Assert.False(AgyCliBinaryService.IsNewerVersion("1.6.1", "1.6.1"));
        Assert.False(AgyCliBinaryService.IsNewerVersion("1.6.0", "1.6.1"));
        Assert.False(AgyCliBinaryService.IsNewerVersion("", "1.6.1"));
    }

    [Fact]
    public void ConversationRewindHelper_RewindsMultiTurnHistoryRestoresEarliestFilesDeletesNewAndBlocksTraversal()
    {
        var temp = Path.Combine(Path.GetTempPath(), "agydesk_rewind_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var appFile = Path.Combine(temp, "app.cs");
            var newFile = Path.Combine(temp, "created.cs");
            var binFile = Path.Combine(temp, "logo.png");
            File.WriteAllText(appFile, "v2");
            File.WriteAllText(newFile, "generated");
            File.WriteAllBytes(binFile, [0x89, 0x50, 0x4E, 0x47]);

            var user1 = new ChatMessage { Id = "u1", Role = "user", Content = "First prompt" };
            var asst1 = new ChatMessage
            {
                Id = "a1",
                Role = "assistant",
                Content = "Updated app.cs to v1",
                FileDiffs =
                [
                    new FileDiffRecord { RelativePath = "app.cs", BeforeContent = "v0", AfterContent = "v1", UnifiedDiff = "@@ -1 +1 @@\n-v0\n+v1", IsNewFile = false }
                ]
            };
            var user2 = new ChatMessage
            {
                Id = "u2",
                Role = "user",
                Content = string.Empty,
                Attachments = [new ContextAttachment { Kind = AttachmentKind.Image, Label = "screen.png", Path = "attachments/screen.png" }]
            };
            var asst2 = new ChatMessage
            {
                Id = "a2",
                Role = "assistant",
                Content = "Updated app.cs to v2 and added created.cs",
                FileDiffs =
                [
                    new FileDiffRecord { RelativePath = "app.cs", BeforeContent = "v1", AfterContent = "v2", UnifiedDiff = "@@ -1 +1 @@\n-v1\n+v2", IsNewFile = false },
                    new FileDiffRecord { RelativePath = "created.cs", BeforeContent = string.Empty, AfterContent = "generated", UnifiedDiff = "@@ -0,0 +1 @@\n+generated", IsNewFile = true },
                    new FileDiffRecord { RelativePath = "logo.png", UnifiedDiff = "--- binary file changed ---", IsNewFile = false },
                    new FileDiffRecord { RelativePath = "../outside.txt", BeforeContent = "evil", AfterContent = "evil2", UnifiedDiff = "@@ -1 +1 @@", IsNewFile = false }
                ]
            };

            var conv = new ConversationRecord { Messages = [user1, asst1, user2, asst2] };

            var checkpoints = ConversationRewindHelper.BuildCheckpoints(conv);
            Assert.Equal(2, checkpoints.Count);
            // Terbaru di indeks 0
            Assert.Equal(2, checkpoints[0].TurnNumber);
            Assert.Equal("(attached media · 1)", checkpoints[0].PromptPreview);
            Assert.Equal(2, checkpoints[0].MessagesToRemove);
            Assert.Equal(1, checkpoints[0].BinaryFileCount);

            // Turn 1 mencakup app.cs (earliest v0), created.cs, ../outside.txt (3 non-binary) + logo.png (1 binary)
            Assert.Equal(1, checkpoints[1].TurnNumber);
            Assert.Equal("First prompt", checkpoints[1].PromptPreview);
            Assert.Equal(4, checkpoints[1].MessagesToRemove);
            Assert.Equal(3, checkpoints[1].RevertibleFileCount);
            Assert.Equal(1, checkpoints[1].BinaryFileCount);

            Assert.Equal(2, ConversationRewindHelper.FindPrecedingUserMessageIndex(conv, "a2"));
            Assert.Equal(0, ConversationRewindHelper.FindPrecedingUserMessageIndex(conv, "a1"));

            // Rewind ke Turn 1 harus mengembalikan app.cs ke v0 (bukan v1!), menghapus created.cs, melewati binary, dan menolak traversal ../outside.txt
            var res = ConversationRewindHelper.Rewind(conv, checkpoints[1].MessageIndex, revertWorkspaceFiles: true, workspaceRoot: temp);
            Assert.True(res.Success);
            Assert.Equal("First prompt", res.RestoredPrompt);
            Assert.Equal(4, res.RemovedMessageCount);
            Assert.Empty(conv.Messages);
            Assert.Equal(1, res.RestoredFilesCount);
            Assert.Equal(1, res.DeletedFilesCount);
            Assert.Equal(1, res.SkippedBinaryCount);
            Assert.Single(res.FailedFiles);
            Assert.Contains("../outside.txt", res.FailedFiles[0]);
            Assert.Equal("v0", File.ReadAllText(appFile));
            Assert.False(File.Exists(newFile));
            Assert.True(File.Exists(binFile));
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void AgyCliBinaryService_And_AgyAcpClient_PreserveTsvDisplayNamesAndHealRawCachedNames()
    {
        // Output TSV asli dari `agy models` v1.6.3
        var tsvOut = """
            gemini-4-neon-high	Gemini Neon (High)
            gemini-4-neon-xhigh	Gemini Neon (XHigh)
            gemini-4-neon-medium	Gemini Neon (Medium)
            gemini-4-neon-low	Gemini Neon (Low)
            gemini-4-carbon-medium	Gemini Carbon (Medium)
            gemini-4-carbon-high	Gemini Carbon (High)
            gemini-4-carbon-low	Gemini Carbon (Low)
            gemini-pro-orchestrator-neon	Orchestrator (Neon)
            gemini-pro-orchestrator	Orchestrator (Carbon)
            claude-opus-5-5-low	Claude Opus 5.5 (Low)
            claude-opus-5-5-medium	Claude Opus 5.5 (Medium)
            claude-opus-5-5-high	Claude Opus 5.5 (High)
            """;

        var entries = AgyCliBinaryService.ParseModelEntriesCliOutput(tsvOut);
        Assert.Equal(12, entries.Count);
        Assert.Equal(("gemini-4-neon-high", "Gemini Neon (High)"), entries[0]);
        Assert.Equal(("gemini-pro-orchestrator-neon", "Orchestrator (Neon)"), entries[7]);
        Assert.Equal(("gemini-pro-orchestrator", "Orchestrator (Carbon)"), entries[8]);
        Assert.Equal(("claude-opus-5-5-low", "Claude Opus 5.5 (Low)"), entries[9]);

        var collapsed = AgyAcpClient.CollapseFlatModelVariants(entries);
        Assert.Equal(5, collapsed.BaseModels.Count);
        Assert.Equal(("gemini-4-neon", "Gemini Neon"), collapsed.BaseModels[0]);
        Assert.Equal(("gemini-4-carbon", "Gemini Carbon"), collapsed.BaseModels[1]);
        Assert.Equal(("gemini-pro-orchestrator-neon", "Orchestrator (Neon)"), collapsed.BaseModels[2]);
        Assert.Equal(("gemini-pro-orchestrator", "Orchestrator (Carbon)"), collapsed.BaseModels[3]);
        Assert.Equal(("claude-opus-5-5", "Claude Opus 5.5"), collapsed.BaseModels[4]);

        Assert.Equal([ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High, ThinkingEffort.ExtraHigh], collapsed.EffortsByBaseId["gemini-4-neon"]);
        Assert.Equal([ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High], collapsed.EffortsByBaseId["gemini-4-carbon"]);
        Assert.Equal([ThinkingEffort.Low, ThinkingEffort.Medium, ThinkingEffort.High], collapsed.EffortsByBaseId["claude-opus-5-5"]);
        Assert.False(collapsed.EffortsByBaseId.ContainsKey("gemini-pro-orchestrator-neon"));

        // Fallback tanpa DisplayName harus memformat dari baseId (tanpa suffix level dobel)
        var fallbackCollapsed = AgyAcpClient.CollapseFlatModelVariants(
        [
            ("gemini-4-hydrogen-high", string.Empty),
            ("claude-sonnet-5-5-low", string.Empty),
            ("gemini-pro-orchestrator-neon", string.Empty),
            ("gemini-pro-orchestrator", string.Empty)
        ]);
        Assert.Equal(("gemini-4-hydrogen", "Gemini 4 Hydrogen"), fallbackCollapsed.BaseModels[0]);
        Assert.Equal(("claude-sonnet-5-5", "Claude Sonnet 5.5"), fallbackCollapsed.BaseModels[1]);
        Assert.Equal(("gemini-pro-orchestrator-neon", "Orchestrator (Neon)"), fallbackCollapsed.BaseModels[2]);
        Assert.Equal(("gemini-pro-orchestrator", "Orchestrator (Carbon)"), fallbackCollapsed.BaseModels[3]);

        // Pemulihan otomatis nama cache lama yang tercemar huruf kecil + suffix dobel
        Assert.Equal("Gemini 4 Neon", AgyAcpClient.NormalizeModelDisplayName("gemini-4-neon", "gemini 4 neon high"));
        Assert.Equal("Claude Opus 5.5", AgyAcpClient.NormalizeModelDisplayName("claude-opus-5-5", "claude opus 5 5 low"));
        Assert.Equal("Orchestrator (Neon)", AgyAcpClient.NormalizeModelDisplayName("gemini-pro-orchestrator-neon", "gemini pro orchestrator neon"));
        Assert.Equal("Orchestrator (Carbon)", AgyAcpClient.NormalizeModelDisplayName("gemini-pro-orchestrator", "gemini pro orchestrator"));
        // Nama resmi tetap dipertahankan apa adanya
        Assert.Equal("Gemini Neon", AgyAcpClient.NormalizeModelDisplayName("gemini-4-neon", "Gemini Neon"));
        Assert.Equal("Orchestrator (Neon)", AgyAcpClient.NormalizeModelDisplayName("gemini-pro-orchestrator-neon", "Orchestrator (Neon)"));
    }
}
