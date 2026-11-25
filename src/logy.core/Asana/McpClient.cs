using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Logy.Core.Asana;

/// <summary>Calls one MCP tool and returns its JSON payload. Lets tests swap the real server for a fake.</summary>
public interface IAsanaTransport : IAsyncDisposable
{
    Task<JsonNode?> CallAsync(string tool, IReadOnlyDictionary<string, string> args, CancellationToken ct);
}

/// <summary>Raised when the MCP server cannot be started or answers with an error.</summary>
public sealed class AsanaException(string message) : Exception(message);

/// <summary>
/// Minimal MCP stdio client (JSON-RPC 2.0, one message per line) for enterprise-asana-mcp.
/// The server is started for one batch of calls and killed on dispose, so nothing outlives the click
/// that needed it. Login is the server's own (Midway), logy never sees a token.
/// </summary>
public sealed class McpClient : IAsanaTransport
{
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);

    private readonly Process _proc;
    private readonly StringBuilder _stderr = new();
    private int _id;

    private McpClient(Process proc)
    {
        _proc = proc;
    }

    /// <summary>Starts <paramref name="command"/> and does the MCP handshake.</summary>
    public static async Task<McpClient> StartAsync(string command, string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Environment.ExpandEnvironmentVariables(command), Environment.ExpandEnvironmentVariables(arguments))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };

        Process proc;
        try
        {
            proc = Process.Start(psi) ?? throw new AsanaException($"could not start {command}");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new AsanaException($"could not start the Asana server ({command}): {ex.Message}");
        }

        var client = new McpClient(proc);
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (client._stderr)
                {
                    if (client._stderr.Length < 4000)
                    {
                        client._stderr.AppendLine(e.Data);
                    }
                }
            }
        };
        proc.BeginErrorReadLine();

        try
        {
            await client.RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "logy", ["version"] = "1" },
            }, ct);
            await client.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, ct);
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }

        return client;
    }

    public async Task<JsonNode?> CallAsync(string tool, IReadOnlyDictionary<string, string> args, CancellationToken ct)
    {
        var a = new JsonObject();
        foreach (var (k, v) in args)
        {
            a[k] = v;
        }

        var result = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = a }, ct);
        return McpPayload.Unwrap(result, tool);
    }

    private async Task<JsonNode?> RequestAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        var id = ++_id;
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }, ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeout);
        while (true)
        {
            string? line;
            try
            {
                line = await _proc.StandardOutput.ReadLineAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AsanaException($"Asana server did not answer {method} in {CallTimeout.TotalSeconds:0}s");
            }

            if (line is null)
            {
                throw new AsanaException("Asana server stopped: " + FirstLine(StdErr()));
            }

            JsonNode? msg;
            try
            {
                msg = JsonNode.Parse(line);
            }
            catch (JsonException)
            {
                continue; // log lines on stdout
            }

            if (msg?["id"]?.GetValueKind() != JsonValueKind.Number || msg["id"]!.GetValue<int>() != id)
            {
                continue; // notifications, or answers to something else
            }

            if (msg["error"] is { } err)
            {
                throw new AsanaException(McpPayload.Friendly(err["message"]?.ToString() ?? err.ToJsonString()));
            }

            return msg["result"];
        }
    }

    private async Task SendAsync(JsonObject message, CancellationToken ct)
    {
        try
        {
            await _proc.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), ct);
            await _proc.StandardInput.FlushAsync(ct);
        }
        catch (IOException)
        {
            throw new AsanaException("Asana server stopped: " + FirstLine(StdErr()));
        }
    }

    private string StdErr()
    {
        lock (_stderr)
        {
            return _stderr.ToString();
        }
    }

    private static string FirstLine(string s)
    {
        var line = s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return string.IsNullOrEmpty(line) ? "no output" : line;
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (!_proc.HasExited)
            {
                _proc.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }

        _proc.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Turns a <c>tools/call</c> result into the Asana JSON it carries.</summary>
public static class McpPayload
{
    /// <summary>
    /// The server answers with <c>{content:[{type:"text",text:"…json…"}]}</c>; write tools wrap the Asana
    /// response again in <c>APIOutput.Response</c>. Returns the inner Asana object (with its <c>data</c>).
    /// </summary>
    public static JsonNode? Unwrap(JsonNode? result, string tool)
    {
        if (result is null)
        {
            return null;
        }

        var text = string.Concat((result["content"] as JsonArray ?? [])
            .Select(c => c?["text"]?.GetValue<string>() ?? ""));
        if (result["isError"]?.GetValueKind() == JsonValueKind.True)
        {
            throw new AsanaException(Friendly($"{tool}: {text}"));
        }

        JsonNode? node;
        try
        {
            node = text.Length == 0 ? null : JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new AsanaException(Friendly($"{tool}: {text}"));
        }

        return node?["APIOutput"]?["Response"] is { } inner ? inner : node;
    }

    /// <summary>Short, actionable text for the panel. A Midway failure says what to run.</summary>
    public static string Friendly(string message)
    {
        if (message.Contains("mwinit", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase))
        {
            return "Asana: Midway login expired, run mwinit and try again";
        }

        message = message.Trim();
        return message.Length > 200 ? message[..200] + "…" : message;
    }
}
