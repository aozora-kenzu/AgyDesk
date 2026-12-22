using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using AgyDesk.Core.Agy;
using AgyDesk.Core.Models;
using AgyDesk.Core.Security;
using AgyDesk.Core.Storage;
using AgyDesk.Core.SystemServices;

namespace AgyDesk.Core.Mcp;

// Client JSON-RPC 2.0 MCP (Stdio & HTTP) untuk discovery dan pemanggilan plugin tools
public sealed class McpClientService
{
    private readonly HttpClient _http;
    private readonly AppLogService _log;
    private readonly SecretRedactor? _redactor;

    public McpClientService(HttpClient http, AppLogService log, SecretRedactor? redactor = null)
    {
        _http = http;
        _log = log;
        _redactor = redactor;
    }

    public async Task<(bool Success, List<McpToolDefinition> Tools, string Status)> DiscoverToolsAsync(
        McpPluginConfig plugin,
        CancellationToken cancellationToken = default)
    {
        try
        {
            RegisterPluginEnvSecrets(plugin);
            if (plugin.Transport == McpTransport.Http)
            {
                return await DiscoverHttpAsync(plugin, cancellationToken);
            }
            return await DiscoverStdioAsync(plugin, cancellationToken);
        }
        catch (Exception ex)
        {
            _log.Warn("MCP", $"Plugin '{plugin.Name}' discovery failed: {ex.Message}");
            return (false, [], ex.Message);
        }
    }

    public async Task<(bool IsError, string Output)> CallToolAsync(
        McpPluginConfig plugin,
        string toolName,
        string argumentsJson,
        CancellationToken cancellationToken = default)
    {
        try
        {
            RegisterPluginEnvSecrets(plugin);

            JsonNode? argsNode;
            if (string.IsNullOrWhiteSpace(argumentsJson))
            {
                argsNode = new JsonObject();
            }
            else
            {
                try
                {
                    argsNode = JsonNode.Parse(argumentsJson);
                    if (argsNode is not JsonObject)
                    {
                        return (true, "MCP error: tool arguments must be a JSON object.");
                    }
                }
                catch (Exception parseEx)
                {
                    return (true, $"MCP error: invalid tool arguments JSON ({parseEx.Message}).");
                }
            }

            var callReq = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = toolName,
                    ["arguments"] = argsNode
                }
            };

            if (plugin.Transport == McpTransport.Http)
            {
                var respNode = await PostHttpJsonRpcAsync(plugin.EndpointUrl, callReq, cancellationToken);
                return ExtractToolCallResult(respNode);
            }

            using var proc = StartStdioProcess(plugin);
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
                using var killReg = timeoutCts.Token.Register(() =>
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                });

                var initErr = await SendInitializeAsync(proc, timeoutCts.Token);
                if (initErr is not null)
                {
                    return (true, $"MCP initialize error: {initErr}");
                }

                await proc.StandardInput.WriteLineAsync(callReq.ToJsonString());
                await proc.StandardInput.FlushAsync(timeoutCts.Token);

                var respLine = await ReadJsonResponseAsync(proc.StandardOutput, 2, timeoutCts.Token);
                if (respLine is null) return (true, "MCP server closed without returning tool result.");
                return ExtractToolCallResult(JsonNode.Parse(respLine));
            }
            finally
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            }
        }
        catch (Exception ex)
        {
            return (true, $"MCP error: {ex.Message}");
        }
    }

    private async Task<(bool, List<McpToolDefinition>, string)> DiscoverStdioAsync(McpPluginConfig plugin, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(plugin.Command))
        {
            return (false, [], "Command is required for Stdio transport.");
        }

        using var proc = StartStdioProcess(plugin);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
            using var killReg = timeoutCts.Token.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            var initErr = await SendInitializeAsync(proc, timeoutCts.Token);
            if (initErr is not null)
            {
                return (false, [], $"Initialize failed: {initErr}");
            }

            var listReq = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/list",
                ["params"] = new JsonObject()
            };
            await proc.StandardInput.WriteLineAsync(listReq.ToJsonString());
            await proc.StandardInput.FlushAsync(timeoutCts.Token);

            var line = await ReadJsonResponseAsync(proc.StandardOutput, 2, timeoutCts.Token);
            if (line is null)
            {
                return (false, [], "No tools/list response received from MCP server.");
            }

            var node = JsonNode.Parse(line);
            var rpcErr = ExtractJsonRpcError(node);
            if (rpcErr is not null)
            {
                return (false, [], $"MCP error: {rpcErr}");
            }

            var tools = ParseToolsList(node);
            return (true, tools, $"Connected ({tools.Count} tools)");
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    private async Task<(bool, List<McpToolDefinition>, string)> DiscoverHttpAsync(McpPluginConfig plugin, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(plugin.EndpointUrl))
        {
            return (false, [], "Endpoint URL is required for HTTP transport.");
        }

        var listReq = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/list",
            ["params"] = new JsonObject()
        };
        var respNode = await PostHttpJsonRpcAsync(plugin.EndpointUrl, listReq, ct);
        if (respNode is null)
        {
            return (false, [], "Empty JSON-RPC response from MCP HTTP server.");
        }

        var rpcErr = ExtractJsonRpcError(respNode);
        if (rpcErr is not null)
        {
            return (false, [], $"MCP error: {rpcErr}");
        }

        var tools = ParseToolsList(respNode);
        return (true, tools, $"Connected ({tools.Count} tools)");
    }

    private async Task<JsonNode?> PostHttpJsonRpcAsync(string url, JsonObject payload, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);
    }

    internal static ProcessStartInfo BuildStdioStartInfo(McpPluginConfig plugin)
    {
        var command = (plugin.Command ?? string.Empty).Trim();
        var parsedArgs = AgyAcpClient.SplitCommandLineArguments(plugin.Arguments);
        var isBatch = command.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                      command.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo(isBatch ? "cmd.exe" : command)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (isBatch)
        {
            psi.Arguments = AgyAcpClient.BuildCmdBatchArguments(command, parsedArgs);
        }
        else
        {
            foreach (var arg in parsedArgs)
            {
                psi.ArgumentList.Add(arg);
            }
        }

        foreach (var kv in plugin.EnvironmentVariables)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key))
            {
                psi.Environment[kv.Key.Trim()] = kv.Value ?? string.Empty;
            }
        }

        return psi;
    }

    private Process StartStdioProcess(McpPluginConfig plugin)
    {
        var psi = BuildStdioStartInfo(plugin);
        var proc = new Process { StartInfo = psi };
        // Kuras stderr secara asinkron agar pipe OS tidak penuh dan menyebabkan deadlock JSON-RPC
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                _log.Warn("MCP", $"[{plugin.Name}] {e.Data}");
            }
        };
        proc.Start();
        proc.StandardInput.NewLine = "\n";
        proc.BeginErrorReadLine();
        return proc;
    }

    private void RegisterPluginEnvSecrets(McpPluginConfig plugin)
    {
        if (_redactor is null) return;
        var secrets = new List<string>();
        foreach (var kv in plugin.EnvironmentVariables)
        {
            if (string.IsNullOrWhiteSpace(kv.Value)) continue;
            var k = kv.Key ?? string.Empty;
            if (k.Contains("KEY", StringComparison.OrdinalIgnoreCase) ||
                k.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) ||
                k.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
                k.Contains("PASS", StringComparison.OrdinalIgnoreCase) ||
                k.Contains("AUTH", StringComparison.OrdinalIgnoreCase))
            {
                secrets.Add(kv.Value);
            }
        }
        var scope = string.IsNullOrWhiteSpace(plugin.Id) ? $"mcp:{plugin.Name}" : $"mcp:{plugin.Id}";
        _redactor.SetScopedSecrets(scope, secrets);
    }

    private static async Task<string?> SendInitializeAsync(Process proc, CancellationToken ct)
    {
        var init = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "AgyDesk", ["version"] = GitHubUpdateService.CurrentVersion }
            }
        };
        await proc.StandardInput.WriteLineAsync(init.ToJsonString());
        await proc.StandardInput.FlushAsync(ct);

        var initRespLine = await ReadJsonResponseAsync(proc.StandardOutput, 1, ct);
        if (initRespLine is null)
        {
            return "MCP server closed without responding to initialize.";
        }

        var initNode = JsonNode.Parse(initRespLine);
        var initErr = ExtractJsonRpcError(initNode);
        if (initErr is not null)
        {
            return initErr;
        }

        var notify = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" };
        await proc.StandardInput.WriteLineAsync(notify.ToJsonString());
        await proc.StandardInput.FlushAsync(ct);
        return null;
    }

    private static string? ExtractJsonRpcError(JsonNode? node)
    {
        var err = node?["error"];
        if (err is null) return null;
        var msg = err["message"]?.ToString();
        return string.IsNullOrWhiteSpace(msg) ? err.ToJsonString() : msg;
    }

    private static async Task<string?> ReadJsonResponseAsync(StreamReader reader, int expectedId, CancellationToken ct)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{'))
            {
                continue;
            }
            try
            {
                var node = JsonNode.Parse(line);
                var idNode = node?["id"];
                if (idNode is JsonValue jv)
                {
                    if ((jv.TryGetValue<int>(out var intId) && intId == expectedId) ||
                        (jv.TryGetValue<string>(out var strId) && int.TryParse(strId, out var parsedId) && parsedId == expectedId))
                    {
                        return line;
                    }
                }
            }
            catch { /* abaikan baris bukan JSON-RPC */ }
        }
        return null;
    }

    private static List<McpToolDefinition> ParseToolsList(JsonNode? node)
    {
        var list = new List<McpToolDefinition>();
        var arr = node?["result"]?["tools"]?.AsArray();
        if (arr is null) return list;

        foreach (var item in arr)
        {
            var name = item?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new McpToolDefinition
            {
                Name = name,
                Description = item?["description"]?.GetValue<string>() ?? string.Empty,
                InputSchemaJson = item?["inputSchema"]?.ToJsonString() ?? "{\"type\":\"object\",\"properties\":{}}"
            });
        }
        return list;
    }

    private static (bool IsError, string Output) ExtractToolCallResult(JsonNode? node)
    {
        if (node is null) return (true, "Empty response from MCP server.");
        var err = node["error"];
        if (err is not null)
        {
            return (true, err["message"]?.ToString() ?? err.ToJsonString());
        }

        var result = node["result"];
        var isErr = result?["isError"]?.GetValue<bool>() == true;
        var content = result?["content"]?.AsArray();
        if (content is not null)
        {
            var sb = new StringBuilder();
            foreach (var c in content)
            {
                var txt = c?["text"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(txt)) sb.AppendLine(txt);
            }
            return (isErr, sb.ToString().Trim());
        }

        return (isErr, result?.ToJsonString() ?? string.Empty);
    }
}
