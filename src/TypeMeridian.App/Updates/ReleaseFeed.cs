using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace TypeMeridian.App;

internal sealed record UpdateRelease(Version Version, string Notes, DateTimeOffset Published, long Size, Uri Download);

internal sealed class ReleaseFeed(string repository, HttpClient http)
{
    // 分支发行版应改成自己的 GitHub 仓库，或留空以仅使用本地更新包。
    private const string Repository = "cfgjf/TypeMeridian";
    internal static readonly ReleaseFeed Default = new(Repository, new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    });
    internal bool Configured => repository.Length > 0;

    private sealed record Asset(string Name, long Size, string BrowserDownloadUrl);
    private sealed record Release(string TagName, string? Body, DateTimeOffset PublishedAt,
        bool Draft, bool Prerelease, Asset[] Assets);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    // Windows 文件版本会把省略的段补零，0.1、0.1.0、0.1.0.0 应视为同一版。
    internal static int Compare(Version left, Version right)
    {
        static Version Full(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
        return Full(left).CompareTo(Full(right));
    }

    internal async Task<UpdateRelease?> CheckAsync(Version current, CancellationToken token)
    {
        if (!Configured) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd($"TypeMeridian/{current}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        Release? release;
        try { release = JsonSerializer.Deserialize<Release>(bytes, Json); }
        catch (JsonException ex) { throw new InvalidDataException("无法读取 GitHub 发布信息。", ex); }
        if (release is not null && (release.Draft || release.Prerelease)) return null;
        if (release?.TagName is not ['v', ..] || !Version.TryParse(release.TagName[1..], out var version) ||
            release.TagName != $"v{version}" || release.PublishedAt == default)
            throw new InvalidDataException("发布信息缺少有效的版本号或日期。");
        if (Compare(version, current) <= 0) return null;

        // GitHub 还可能列出源码、其他平台和其他版本的文件，只接受本仓库对应标签下的便携包。
        string name = $"TypeMeridian-v{version}-win-x64.zip";
        var asset = release.Assets?.FirstOrDefault(a => a?.Name == name);
        if (asset == null) throw new InvalidDataException($"该版本缺少 {name}。");
        string url = $"https://github.com/{repository}/releases/download/v{version}/{name}";
        if (!string.Equals(asset.BrowserDownloadUrl, url, StringComparison.OrdinalIgnoreCase) ||
            asset.Size is <= 0 or > 64 * 1024 * 1024)
            throw new InvalidDataException("更新包地址或大小异常。");
        return new UpdateRelease(version, release.Body?.Trim() ?? "", release.PublishedAt, asset.Size, new Uri(url));
    }

    internal async Task DownloadAsync(UpdateRelease release, string destination, IProgress<double> progress,
        CancellationToken token)
    {
        // ResponseHeadersRead 下 HttpClient 的超时只覆盖响应头，正文也要能超时或取消。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var response = await http.GetAsync(release.Download, HttpCompletionOption.ResponseHeadersRead,
            timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != release.Size)
            throw new InvalidDataException("下载大小与发布信息不符。");
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
        try
        {
            await using var file = output;
            byte[] buffer = new byte[65536];
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > release.Size) throw new InvalidDataException("下载内容超过更新包大小。");
                await file.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                progress.Report((double)total / release.Size);
            }
            if (total != release.Size) throw new InvalidDataException("更新包下载不完整。");
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }
}
