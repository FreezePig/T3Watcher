using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace T3Watcher;

internal sealed class McpAuthorizationRequiredException() : IOException("请重新为小窗授予 Read only 权限。");

internal sealed class McpConnection(Uri endpoint, OAuthGrant grant) : IDisposable
{
    private const string RequestedProtocol = "2025-06-18";
    private static readonly HashSet<string> ReadOnlyTools = new(StringComparer.Ordinal)
    {
        "t3_thread_list", "t3_project_list", "orchestrator_capabilities",
        "t3_environment_read", "t3_thread_read", "list_scheduled_tasks",
    };

    private readonly HttpClient http = LocalMcp.NewHttpClient();
    private string? sessionId;
    private string? protocol;
    private int requestId;

    // Each monitor reader serializes its own MCP session.
    public async Task<JsonElement> CallAsync(string name, object args, CancellationToken cancellationToken)
    {
        if (!ReadOnlyTools.Contains(name))
            throw new InvalidOperationException("该工具不在监视器的只读工具列表中。");
        if (grant.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new McpAuthorizationRequiredException();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await InitializeAsync(token);
        JsonElement result;
        try
        {
            result = await RequestAsync("tools/call", new { name, arguments = args }, token);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound && sessionId != null)
        {
            sessionId = protocol = null;
            await InitializeAsync(token);
            result = await RequestAsync("tools/call", new { name, arguments = args }, token);
        }

        if (result.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True)
            throw new IOException($"T3 Code 的 {name} 查询失败。请检查只读授权和本机环境。");
        if (result.TryGetProperty("structuredContent", out var structure) && structure.ValueKind == JsonValueKind.Object)
        {
            if (structure.TryGetProperty("error", out _))
                throw new IOException($"T3 Code 的 {name} 查询返回了错误。");
            return structure;
        }
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (Text(block, "type") != "text" || Text(block, "text") is not { } data) continue;
                try
                {
                    using var parsed = JsonDocument.Parse(data);
                    if (parsed.RootElement.ValueKind == JsonValueKind.Object && !parsed.RootElement.TryGetProperty("error", out _))
                        return parsed.RootElement.Clone();
                }
                catch (JsonException) { }
            }
        }
        throw new IOException($"T3 Code 未返回 {name} 的结构化数据。");
    }

    private async Task InitializeAsync(CancellationToken token)
    {
        if (protocol != null) return;
        try
        {
            var result = await RequestAsync("initialize", new
            {
                protocolVersion = RequestedProtocol,
                capabilities = new { },
                clientInfo = new { name = "T3Watcher", version = "1.0.0" },
            }, token);
            var negotiated = Text(result, "protocolVersion");
            if (negotiated is not ("2025-06-18" or "2025-11-25"))
                throw new IOException("T3 Code 返回了监视器不支持的 MCP 协议版本。");

            protocol = negotiated;
            using var request = MakeRequest(new { jsonrpc = "2.0", method = "notifications/initialized" });
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            CheckStatus(response);
        }
        catch
        {
            sessionId = protocol = null;
            throw;
        }
    }

    private HttpRequestMessage MakeRequest(object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.AccessToken);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (protocol != null) request.Headers.Add("MCP-Protocol-Version", protocol);
        if (sessionId != null) request.Headers.Add("Mcp-Session-Id", sessionId);
        return request;
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken token)
    {
        int id = ++requestId;
        using var request = MakeRequest(new { jsonrpc = "2.0", id, method, @params = parameters });
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        CheckStatus(response);
        if (method == "initialize" && response.Headers.TryGetValues("Mcp-Session-Id", out var values))
        {
            var value = values.FirstOrDefault();
            if (value is not null && value.Length > 0 && value.All(c => c is >= '!' and <= '~')) sessionId = value;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(token);
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            return ReadResult(document.RootElement, id) ?? throw new IOException("MCP 响应与请求编号不匹配。");
        }
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new IOException("本机端点没有返回 MCP 响应。");

        using var reader = new StreamReader(stream);
        List<string> data = [];
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal)) data.Add(line[5..].TrimStart());
            if (line.Length != 0 || data.Count == 0) continue;
            using var document = JsonDocument.Parse(string.Join('\n', data));
            if (ReadResult(document.RootElement, id) is { } result) return result;
            data.Clear();
        }
        throw new IOException("T3 Code 在返回查询结果前关闭了事件流。");
    }

    private static JsonElement? ReadResult(JsonElement response, int id)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("id", out var responseId) ||
            responseId.ValueKind != JsonValueKind.Number || !responseId.TryGetInt32(out int receivedId) || receivedId != id)
            return null;
        if (response.TryGetProperty("error", out var error))
        {
            var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var errorCode) &&
                errorCode.ValueKind == JsonValueKind.Number ? errorCode.ToString() : "未知";
            throw new IOException($"T3 Code 拒绝了 MCP 请求（{code}）。");
        }
        if (response.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object) return result.Clone();
        throw new IOException("T3 Code 返回的 MCP 响应缺少结果。");
    }

    private static void CheckStatus(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new McpAuthorizationRequiredException();
        if (response.StatusCode == HttpStatusCode.Forbidden) throw new IOException("T3 Code 拒绝访问，请检查 Read only 授权。");
        response.EnsureSuccessStatusCode();
    }

    internal static string? Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;

    public void Dispose() => http.Dispose();
}
