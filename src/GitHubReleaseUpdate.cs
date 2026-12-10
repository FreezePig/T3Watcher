using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace T3Watcher;

internal enum GitHubUpdateStatus { Available, Current, Failed }

internal sealed record GitHubUpdateResult(
    GitHubUpdateStatus Status, Version? LatestVersion, Uri? ReleasePage, string Message);

internal sealed class GitHubReleaseUpdate : IDisposable
{
    private static readonly Uri LatestReleaseApi = new("https://api.github.com/repos/FreezePig/T3Watcher/releases/latest");
    internal static Uri ReleasesPage { get; } = new("https://github.com/FreezePig/T3Watcher/releases");
    internal static Version CurrentVersion { get; } = typeof(GitHubReleaseUpdate).Assembly.GetName().Version ?? new(0, 0);

    private readonly HttpClient client;

    internal GitHubReleaseUpdate(HttpMessageHandler? handler = null)
    {
        client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 1024 * 1024,
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("T3Watcher", FormatVersion(CurrentVersion)));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2026-03-10");
    }

    internal async Task<GitHubUpdateResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await client.GetAsync(LatestReleaseApi, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Failure(response.StatusCode switch
                {
                    HttpStatusCode.NotFound => "GitHub 暂无正式发布版本。",
                    HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => "GitHub 暂时限制了更新查询，请稍后重试。",
                    _ => "GitHub 更新服务暂不可用，请稍后重试。",
                });

            using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
            var release = json.RootElement;
            if (release.ValueKind != JsonValueKind.Object ||
                !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !release.TryGetProperty("prerelease", out var prerelease) || prerelease.ValueKind != JsonValueKind.False ||
                !release.TryGetProperty("tag_name", out var tagField) || tagField.ValueKind != JsonValueKind.String)
                return Failure("GitHub 未返回可识别的正式版本。");

            var tag = tagField.GetString();
            var latest = ParseStableTag(tag);
            if (latest is null) return Failure("GitHub 的版本标签格式无法识别。");

            var link = new Uri($"{ReleasesPage}/tag/{tag}");
            int comparison = Normalize(latest).CompareTo(Normalize(CurrentVersion));
            if (comparison > 0)
                return new(GitHubUpdateStatus.Available, latest, link, $"发现新版 v{FormatVersion(latest)}。");

            var current = $"v{FormatVersion(CurrentVersion)}";
            var message = comparison == 0 ? $"当前已是最新版本 {current}。"
                : $"当前版本 {current} 高于 GitHub 最新正式版 v{FormatVersion(latest)}。";
            return new(GitHubUpdateStatus.Current, latest, link, message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure("检查更新超时，请稍后重试。");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return Failure("无法连接 GitHub，请检查网络后重试。");
        }
        catch (JsonException)
        {
            return Failure("无法读取 GitHub 的版本信息。");
        }
    }

    private static Version? ParseStableTag(string? tag)
    {
        if (string.IsNullOrEmpty(tag)) return null;
        var value = tag.AsSpan();
        if (value[0] is 'v' or 'V') value = value[1..];
        foreach (char character in value)
            if (!char.IsAsciiDigit(character) && character != '.') return null;
        return Version.TryParse(value, out var parsed) ? parsed : null;
    }

    private static Version Normalize(Version version) => new(version.Major, version.Minor,
        Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

    internal static string FormatVersion(Version version)
    {
        var normalized = Normalize(version);
        return normalized.ToString(normalized.Revision == 0 ? 3 : 4);
    }

    private static GitHubUpdateResult Failure(string message) => new(GitHubUpdateStatus.Failed, null, null, message);

    public void Dispose() => client.Dispose();
}
