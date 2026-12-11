using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace T3Watcher;

internal enum GitHubUpdateStatus { Available, Current, Failed }

internal sealed record GitHubReleaseAsset(string Name, Uri DownloadUri, long Size, byte[] Sha256);

internal sealed record GitHubUpdateResult(
    GitHubUpdateStatus Status, Version? LatestVersion, Uri? ReleasePage, string Message, GitHubReleaseAsset? Asset = null);

internal sealed class GitHubReleaseUpdate : IDisposable
{
    private static readonly Uri LatestReleaseApi = new("https://api.github.com/repos/FreezePig/T3Watcher/releases/latest");
    internal const long MaximumPackageSize = 256 * 1024 * 1024;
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
    }

    internal async Task<GitHubUpdateResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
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
                return new(GitHubUpdateStatus.Available, latest, link,
                    $"发现新版 v{FormatVersion(latest)}。", FindWindowsAsset(release, tag!));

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

    private static GitHubReleaseAsset? FindWindowsAsset(JsonElement release, string tag)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        string name = $"T3Watcher-{tag}-win-x64.zip";
        var expectedUri = new Uri($"{ReleasesPage}/download/{tag}/{name}");
        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object ||
                ReadString(asset, "name") != name || ReadString(asset, "state") != "uploaded" ||
                ReadString(asset, "browser_download_url") != expectedUri.AbsoluteUri ||
                !asset.TryGetProperty("size", out var sizeField) || sizeField.ValueKind != JsonValueKind.Number ||
                !sizeField.TryGetInt64(out long size) || size is <= 0 or > MaximumPackageSize) continue;

            var digest = ReadString(asset, "digest");
            const string prefix = "sha256:";
            if (digest is null || !digest.StartsWith(prefix, StringComparison.Ordinal) || digest.Length != prefix.Length + 64)
                continue;
            var hash = digest[prefix.Length..];
            if (hash.All(char.IsAsciiHexDigit)) return new(name, expectedUri, size, Convert.FromHexString(hash));
        }
        return null;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal async Task DownloadAsync(GitHubReleaseAsset asset, string destination, IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using var response = await OpenDownloadAsync(asset.DownloadUri, timeout.Token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long length && length != asset.Size)
            throw new InvalidDataException("更新包的大小与 GitHub 发布记录不符。");

        await using (var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false))
            await CopyExactAsync(source, destination, asset.Size, progress, timeout.Token).ConfigureAwait(false);

        await using var package = File.OpenRead(destination);
        var digest = await SHA256.HashDataAsync(package, timeout.Token).ConfigureAwait(false);
        if (!digest.AsSpan().SequenceEqual(asset.Sha256))
            throw new InvalidDataException("更新包的 SHA-256 校验失败。");
    }

    private async Task<HttpResponseMessage> OpenDownloadAsync(Uri uri, CancellationToken cancellationToken)
    {
        for (int redirects = 0; redirects < 5; redirects++)
        {
            var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            var status = response.StatusCode;
            var location = response.Headers.Location;
            response.Dispose();
            if ((int)status is not (301 or 302 or 303 or 307 or 308))
                throw new HttpRequestException($"GitHub 下载失败（HTTP {(int)status}）。");
            if (location is null || !Uri.TryCreate(uri, location, out var next) ||
                next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.UserInfo.Length != 0 ||
                next.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException("GitHub 返回了无法验证的更新下载地址。");
            uri = next;
        }
        throw new InvalidDataException("GitHub 更新下载重定向过多。");
    }

    internal static async Task CopyExactAsync(Stream source, string destination, long size, IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[81920];
        long written = 0;
        int lastPercent = 0;
        int bytes;
        while ((bytes = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            written += bytes;
            if (written > size) throw new InvalidDataException("更新文件的大小超出发布记录。");
            await target.WriteAsync(buffer.AsMemory(0, bytes), cancellationToken).ConfigureAwait(false);
            int percent = (int)(written * 100 / size);
            if (progress is not null && percent != lastPercent)
            {
                lastPercent = percent;
                progress.Report(percent);
            }
        }
        if (written != size) throw new InvalidDataException("更新文件未完整下载或解压。");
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
