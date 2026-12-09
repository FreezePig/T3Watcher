using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace T3Watcher;

internal sealed record OAuthGrant(string AccessToken, DateTimeOffset ExpiresAt);

internal static class LocalMcp
{
    public const string ReadScope = "orchestration:read";
    private const string CallbackPath = "/oauth/callback";
    private const string DefaultEndpoint = "http://127.0.0.1:3773/mcp";

    public static Uri ParseEndpoint(string input)
    {
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) ||
            uri.Host is not ("127.0.0.1" or "localhost" or "[::1]") ||
            uri.Scheme is not ("http" or "https") || uri.AbsolutePath != "/mcp" ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new IOException("请输入本机 T3 Code 的 MCP URL，例如 http://127.0.0.1:3773/mcp。");
        return uri;
    }

    public static string DiscoverEndpoint()
    {
        var home = Environment.GetEnvironmentVariable("T3CODE_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3");
        try
        {
            using var runtime = JsonDocument.Parse(File.ReadAllText(Path.Combine(home, "userdata", "server-runtime.json")));
            var origin = McpConnection.Text(runtime.RootElement, "origin");
            if (origin != null) return ParseEndpoint(origin.TrimEnd('/') + "/mcp").AbsoluteUri;
            if (runtime.RootElement.TryGetProperty("port", out var port) && port.TryGetInt32(out int number) && number is > 0 and <= 65535)
                return new UriBuilder("http", "127.0.0.1", number, "/mcp").Uri.AbsoluteUri;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        return DefaultEndpoint;
    }

    public static HttpClient NewHttpClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    }) { Timeout = TimeSpan.FromSeconds(15) };

    public static async Task<OAuthGrant> AuthorizeAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        using var http = NewHttpClient();
        using var authTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        authTimeout.CancelAfter(TimeSpan.FromMinutes(10));
        var token = authTimeout.Token;
        var metadata = await DiscoverAuthorizationAsync(http, endpoint, token);

        var callback = new TcpListener(IPAddress.Loopback, 0);
        callback.Start();
        try
        {
            var redirect = new UriBuilder("http", "127.0.0.1", ((IPEndPoint)callback.LocalEndpoint).Port, CallbackPath).Uri;
            using var registration = await http.PostAsJsonAsync(metadata.RegistrationEndpoint, new
            {
                client_name = "T3Watcher (Read only)",
                redirect_uris = new[] { redirect.AbsoluteUri },
                grant_types = new[] { "authorization_code" },
                response_types = new[] { "code" },
                token_endpoint_auth_method = "none",
                scope = ReadScope,
            }, token);
            using var client = await ReadJsonAsync(registration, "注册只读客户端", token);
            string clientId = RequiredText(client.RootElement, "client_id");
            string verifier = RandomUrlText();
            string state = RandomUrlText();
            string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            var authorization = WithQuery(metadata.AuthorizationEndpoint, new Dictionary<string, string>
            {
                ["response_type"] = "code",
                ["client_id"] = clientId,
                ["redirect_uri"] = redirect.AbsoluteUri,
                ["scope"] = ReadScope,
                ["resource"] = endpoint.AbsoluteUri,
                ["state"] = state,
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256",
            });

            using var browser = Process.Start(new ProcessStartInfo(authorization.AbsoluteUri) { UseShellExecute = true });
            string code = await WaitForAuthorizationCodeAsync(callback, redirect, metadata.Issuer, state, token);
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = clientId,
                ["redirect_uri"] = redirect.AbsoluteUri,
                ["resource"] = endpoint.AbsoluteUri,
                ["code_verifier"] = verifier,
            });
            using var response = await http.PostAsync(metadata.TokenEndpoint, form, token);
            using var issued = await ReadJsonAsync(response, "兑换只读授权", token);
            var grant = issued.RootElement;
            string accessToken = RequiredText(grant, "access_token");
            if (!string.Equals(McpConnection.Text(grant, "token_type"), "Bearer", StringComparison.OrdinalIgnoreCase))
                throw new IOException("T3 Code 返回了未识别的令牌类型。");
            var scopes = RequiredText(grant, "scope").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (scopes.Length != 1 || scopes[0] != ReadScope)
            {
                // Immediately release a grant made at the wrong access level.
                if (metadata.RevocationEndpoint is { } revoke)
                {
                    using var values = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["token"] = accessToken,
                        ["client_id"] = clientId,
                    });
                    using var _ = await http.PostAsync(revoke, values, token);
                }
                throw new IOException("授权范围超过只读。请重新连接并选择 Read only。");
            }
            if (!grant.TryGetProperty("expires_in", out var expiry) || !expiry.TryGetInt32(out int lifetime) || lifetime <= 0)
                throw new IOException("T3 Code 返回了无效的授权有效期。");
            return new(accessToken, DateTimeOffset.UtcNow.AddSeconds(lifetime));
        }
        finally
        {
            callback.Stop();
        }
    }

    private static async Task<AuthorizationMetadata> DiscoverAuthorizationAsync(HttpClient http, Uri endpoint, CancellationToken token)
    {
        using var challenge = await http.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, token);
        var bearer = challenge.Headers.WwwAuthenticate.FirstOrDefault(h => h.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase));
        var match = Regex.Match(bearer?.Parameter ?? "", "(?:^|,\\s*)resource_metadata=\"([^\"]+)\"", RegexOptions.CultureInvariant);
        if (challenge.StatusCode != HttpStatusCode.Unauthorized || !match.Success)
            throw new IOException("该地址没有提供 T3 Code 的 MCP OAuth 授权信息。");

        using var resourceResponse = await http.GetAsync(LocalUri(endpoint, match.Groups[1].Value), token);
        using var resourceDoc = await ReadJsonAsync(resourceResponse, "读取 MCP 资源信息", token);
        var resource = resourceDoc.RootElement;
        if (LocalUri(endpoint, RequiredText(resource, "resource")) != endpoint)
            throw new IOException("MCP 授权资源与填写的端点不一致。");
        if (!resource.TryGetProperty("authorization_servers", out var advertised) || advertised.ValueKind != JsonValueKind.Array)
            throw new IOException("T3 Code 没有公布 OAuth 服务器。");
        var first = advertised.EnumerateArray().FirstOrDefault();
        var issuer = LocalUri(endpoint, first.ValueKind == JsonValueKind.String ? first.GetString() : null);
        var location = new Uri(issuer, "/.well-known/oauth-authorization-server");
        using var serverResponse = await http.GetAsync(location, token);
        using var serverDoc = await ReadJsonAsync(serverResponse, "读取 OAuth 服务器信息", token);
        var server = serverDoc.RootElement;
        if (LocalUri(endpoint, RequiredText(server, "issuer")) != issuer)
            throw new IOException("OAuth 签发服务器与 MCP 公布地址不一致。");
        return new(
            issuer,
            LocalUri(endpoint, RequiredText(server, "registration_endpoint")),
            LocalUri(endpoint, RequiredText(server, "authorization_endpoint")),
            LocalUri(endpoint, RequiredText(server, "token_endpoint")),
            McpConnection.Text(server, "revocation_endpoint") is { } revoke ? LocalUri(endpoint, revoke) : null);
    }

    private static async Task<string> WaitForAuthorizationCodeAsync(TcpListener listener, Uri redirect, Uri issuer, string state, CancellationToken token)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            await using var stream = client.GetStream();
            using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            requestTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var request = await ReadCallbackRequestAsync(stream, redirect, requestTimeout.Token);
                bool authorizedCallback = request.TryGetValue("state", out string? receivedState) && receivedState == state;
                if (!authorizedCallback)
                {
                    await RespondAsync(stream, "400 Bad Request", "This request does not match the authorization.", requestTimeout.Token);
                    continue;
                }
                if (request.TryGetValue("error", out _))
                {
                    await RespondAsync(stream, "200 OK", "Authorization stopped. Return to T3Watcher.", requestTimeout.Token);
                    throw new InvalidOperationException("授权未完成，可在小窗重试。");
                }
                if (!request.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code) ||
                    !request.TryGetValue("iss", out var callbackIssuer) || !Uri.TryCreate(callbackIssuer, UriKind.Absolute, out var callbackUri) || callbackUri != issuer)
                {
                    await RespondAsync(stream, "400 Bad Request", "Unexpected authorization response.", requestTimeout.Token);
                    continue;
                }
                await RespondAsync(stream, "200 OK", "Authorization received. Return to T3Watcher.", requestTimeout.Token);
                return code;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (IOException) when (!token.IsCancellationRequested) { }
        }
    }

    private static async Task<Dictionary<string, string>> ReadCallbackRequestAsync(NetworkStream stream, Uri redirect, CancellationToken token)
    {
        // Read a bounded single HTTP request on the private loopback callback.
        byte[] buffer = new byte[16 * 1024];
        int used = 0;
        while (used < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(used), token);
            if (read == 0) return [];
            used += read;
            if (buffer.AsSpan(0, used).IndexOf("\r\n\r\n"u8) < 0) continue;
            int end = buffer.AsSpan(0, used).IndexOf("\r\n"u8);
            string[] firstLine = Encoding.ASCII.GetString(buffer, 0, end).Split(' ');
            if (firstLine.Length != 3 || firstLine[0] != "GET" || !firstLine[1].StartsWith(CallbackPath + "?", StringComparison.Ordinal) ||
                !Uri.TryCreate(redirect, firstLine[1], out var callback) || callback.AbsolutePath != CallbackPath)
                return [];
            Dictionary<string, string> query = new(StringComparer.Ordinal);
            foreach (var parameter in callback.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = parameter.Split('=', 2);
                if (pair.Length == 2 && !query.TryAdd(WebUtility.UrlDecode(pair[0]), WebUtility.UrlDecode(pair[1]))) return [];
            }
            return query;
        }
        return [];
    }

    private static async Task RespondAsync(NetworkStream stream, string status, string message, CancellationToken token)
    {
        var content = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {message.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n{message}");
        await stream.WriteAsync(content, token);
    }

    private static Uri LocalUri(Uri endpoint, string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.GetLeftPart(UriPartial.Authority) != endpoint.GetLeftPart(UriPartial.Authority) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new IOException("授权端点与本机 MCP 地址不一致。");
        return uri;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, string action, CancellationToken token)
    {
        if (!response.IsSuccessStatusCode) throw new IOException($"{action}失败（HTTP {(int)response.StatusCode}）。");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
    }

    private static string RequiredText(JsonElement json, string key) => McpConnection.Text(json, key) is { Length: > 0 } value
        ? value : throw new IOException($"T3 Code 授权响应缺少 {key}。");

    private static Uri WithQuery(Uri uri, Dictionary<string, string> values) => new UriBuilder(uri)
    {
        Query = string.Join('&', values.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}")),
    }.Uri;

    private static string RandomUrlText() => Base64Url(RandomNumberGenerator.GetBytes(32));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record AuthorizationMetadata(Uri Issuer, Uri RegistrationEndpoint, Uri AuthorizationEndpoint, Uri TokenEndpoint, Uri? RevocationEndpoint);
}
