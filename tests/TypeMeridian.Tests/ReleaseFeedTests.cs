using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using TypeMeridian.App;
using static TypeMeridian.Tests.Program;

namespace TypeMeridian.Tests;

internal static class ReleaseFeedTests
{
    internal static async Task Run(string output)
    {
        const string repository = "sample/TypeMeridian";
        const string name = "TypeMeridian-v0.2-win-x64.zip";
        const string download = $"https://github.com/{repository}/releases/download/v0.2/{name}";
        var bytes = new byte[128 * 1024];
        bytes[^1] = 19;
        string Metadata(bool draft = false, bool prerelease = false, string url = download) =>
            JsonSerializer.Serialize(new
            {
                tag_name = "v0.2", draft, prerelease, body = "新版说明", published_at = "2026-12-22T10:00:00Z",
                assets = new object[]
                {
                    new { name = "Source.zip" },
                    new { name, size = bytes.Length, browser_download_url = url }
                }
            });

        string metadata = Metadata();
        byte[] payload = bytes;
        int requests = 0;
        using var client = new HttpClient(new SimulatedGitHub(request =>
        {
            requests++;
            if (request.RequestUri!.AbsoluteUri == download)
            {
                var body = new ByteArrayContent(payload);
                // 模拟响应头已到达，但下载流在中途断开。
                body.Headers.ContentLength = bytes.Length;
                return body;
            }
            Check(request.RequestUri.AbsoluteUri == $"https://api.github.com/repos/{repository}/releases/latest" &&
                  request.Headers.UserAgent.Count > 0, "应读取 GitHub 最新正式版");
            return new StringContent(metadata);
        }));
        var current = new Version(0, 1);
        var offline = new ReleaseFeed("", client);
        Check(!offline.Configured && await offline.CheckAsync(current, default) == null && requests == 0,
            "未配置仓库时不应联网");

        var feed = new ReleaseFeed(repository, client);
        var release = await feed.CheckAsync(current, default) ?? throw new InvalidOperationException("未找到新版");
        Check(release.Version == new Version(0, 2) && release.Notes == "新版说明" &&
              release.Download.AbsoluteUri == download && release.Size == bytes.Length, "未选中对应便携包");
        Check(await feed.CheckAsync(new Version(0, 2, 0, 0), default) == null &&
              await feed.CheckAsync(new Version(0, 3), default) == null &&
              ReleaseFeed.Compare(new Version(0, 2, 0), new Version(0, 2)) == 0, "误报同版或低版");
        metadata = Metadata(prerelease: true);
        Check(await feed.CheckAsync(current, default) == null, "不应推荐预发行版");
        metadata = Metadata(draft: true);
        Check(await feed.CheckAsync(current, default) == null, "不应推荐草稿");
        metadata = Metadata(url: "https://example.org/unrelated.zip");
        try { await feed.CheckAsync(current, default); throw new InvalidOperationException("接受了其他来源的更新包"); }
        catch (InvalidDataException) { }

        var path = Path.Combine(output, "download.zip");
        var progress = new TransferProgress();
        await feed.DownloadAsync(release, path, progress, default);
        Check(progress.Value == 1 && File.ReadAllBytes(path).SequenceEqual(bytes), "更新包下载或进度错误");
        File.Delete(path);

        using var cancel = new CancellationTokenSource();
        try { await feed.DownloadAsync(release, path, new TransferProgress(cancel), cancel.Token); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(cancel.IsCancellationRequested && !File.Exists(path), "取消下载后仍有临时文件");
        payload = bytes[..2048];
        try { await feed.DownloadAsync(release, path, progress, default); }
        catch (InvalidDataException) { }
        Check(!File.Exists(path), "下载中断后仍有临时文件");
        Console.WriteLine("模拟 GitHub 检查通过，未配置不联网，正式版筛选、取消、下载中断清理正常");
    }

    private sealed class SimulatedGitHub(Func<HttpRequestMessage, HttpContent> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = respond(request) });
    }

    private sealed class TransferProgress(CancellationTokenSource? cancel = null) : IProgress<double>
    {
        public double Value { get; private set; }
        public void Report(double value)
        {
            Value = value;
            cancel?.Cancel();
        }
    }
}
