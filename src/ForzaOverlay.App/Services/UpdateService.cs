using System.Diagnostics.CodeAnalysis;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using ForzaOverlay.Core.Logging;
using ForzaOverlay.Core.Update;

namespace ForzaOverlay.App.Services;

public sealed record UpdateInfo(
    string Tag,
    string Version,
    string DownloadUrl,
    string ReleaseNotes,
    string AssetName,
    string? Sha256Hex = null,
    long? SizeBytes = null);

/// <summary>直连与加速代理都没能把更新包下下来。</summary>
public sealed class UpdateDownloadException(string message) : Exception(message);

/// <summary>下载完成但内容与 GitHub 给的摘要不一致；临时文件已删除。</summary>
public sealed class UpdateIntegrityException(string message) : Exception(message);

public static class UpdateService
{
    public const string Owner = "FatFishNet";
    public const string Repo = "forza-fatfish-hud";

    /// <summary>直连先跑这么久；期间没拿到响应头就同时拉起代理（Happy Eyeballs）。</summary>
    public const int ProxyStaggerMs = 300;

    /// <summary>单条下载线「拿到响应头」的时限；超时即判该线失败。</summary>
    private static readonly TimeSpan HeadersTimeout = TimeSpan.FromSeconds(15);

    /// <summary>整包读流的时限（与 1.2.5 一致）。</summary>
    private static readonly TimeSpan BodyTimeout = TimeSpan.FromMinutes(10);

    /// <summary>GitHub API 单次请求时限。</summary>
    private static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(20);

    /// <summary>下载专用客户端：超时由我们自己的 token 控制，所以不设 Timeout。</summary>
    private static readonly HttpClient DownloadClient = CreateClient(Timeout.InfiniteTimeSpan);

    public static string CurrentVersionText
    {
        get
        {
            string? text = typeof(UpdateService).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

            return string.IsNullOrWhiteSpace(text) ? "1.0.0" : text;
        }
    }

    public static Version CurrentVersion
    {
        get
        {
            string text = CurrentVersionText;
            int plus = text.IndexOf('+', StringComparison.Ordinal);
            if (plus >= 0)
            {
                text = text[..plus];
            }

            return Version.TryParse(text, out Version? version) ? version : new Version(1, 0, 0);
        }
    }

    /// <summary>
    /// 查询最新版本。
    /// <para>
    /// 走 <c>api.github.com</c>：**直连优先**，失败才用代理前缀重试。
    /// 之所以优先直连，是因为 asset 的 <c>digest</c>（SHA-256）由这里带回来；
    /// 经代理拿到时会在日志里标注「校验值经代理获取」。
    /// </para>
    /// </summary>
    public static async Task<UpdateInfo?> CheckAsync(string? proxyPrefix = null, CancellationToken cancellationToken = default)
    {
        string apiUrl = $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest";
        string prefix = DownloadSource.NormalizeProxyPrefix(proxyPrefix);

        List<string> candidates = [apiUrl];
        if (prefix.Length > 0)
        {
            candidates.Add(prefix + apiUrl);
        }

        foreach (string url in candidates)
        {
            bool viaProxy = !string.Equals(url, apiUrl, StringComparison.Ordinal);
            string? json = await TryReadStringAsync(url, cancellationToken).ConfigureAwait(false);
            if (json is null)
            {
                continue;
            }

            try
            {
                UpdateInfo? info = ParseLatest(json);
                if (info is null)
                {
                    continue;
                }

                if (viaProxy)
                {
                    Diagnostics.Write("检查更新：版本信息与校验值均经加速代理获取");
                }

                return info;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                Diagnostics.Write("检查更新：返回内容解析失败 → " + ex.Message);
            }
        }

        return null;
    }

    public static bool IsNewer(UpdateInfo info)
    {
        return Version.TryParse(info.Version, out Version? remote) && remote > CurrentVersion;
    }

    public static string GetTempDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "ForzaFatFishHUD");
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>
    /// 下载更新包。
    /// <para>
    /// **双线竞速**：直连先发起，<see cref="ProxyStaggerMs"/> 毫秒内没拿到响应头就把代理也拉起来，
    /// 谁先返回可用的响应头（2xx）就用谁；败者立刻取消，用户看不到切换过程。
    /// 直连本来就能通的情况下，代理请求根本不会发出（不白跑、不无谓地交给第三方）。
    /// </para>
    /// <para>
    /// 下载完成后按 <see cref="UpdateInfo.SizeBytes"/> / <see cref="UpdateInfo.Sha256Hex"/> 校验；
    /// 不符则删除文件并抛 <see cref="UpdateIntegrityException"/>。
    /// </para>
    /// </summary>
    public static async Task<string> DownloadAsync(
        UpdateInfo info,
        IProgress<double>? progress = null,
        string? proxyPrefix = null,
        CancellationToken cancellationToken = default)
    {
        string targetPath = Path.Combine(GetTempDirectory(), info.AssetName);
        string prefix = DownloadSource.NormalizeProxyPrefix(proxyPrefix);
        string directUrl = info.DownloadUrl;
        string? proxyUrl = prefix.Length == 0 ? null : prefix + directUrl;

        using CancellationTokenSource overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        List<DownloadAttempt> attempts = [];
        HttpResponseMessage? winner = null;

        try
        {
            attempts.Add(StartAttempt(directUrl, overall.Token));

            if (proxyUrl is not null)
            {
                Task first = await Task.WhenAny(
                    attempts[0].Task,
                    Task.Delay(ProxyStaggerMs, overall.Token)).ConfigureAwait(false);

                bool directReady = first == attempts[0].Task && attempts[0].Task.Result is not null;
                if (!directReady)
                {
                    attempts.Add(StartAttempt(proxyUrl, overall.Token));
                }
            }

            DownloadAttempt? winnerAttempt = null;
            List<Task<HttpResponseMessage?>> pending = [.. attempts.Select(static a => a.Task)];

            while (pending.Count > 0 && winner is null)
            {
                Task<HttpResponseMessage?> done = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(done);

                HttpResponseMessage? response;
                try
                {
                    response = await done.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
                {
                    response = null;
                }

                if (response is null)
                {
                    continue;
                }

                winner = response;
                winnerAttempt = attempts.First(a => a.Task == done);
                // 该线的「拿响应头」计时器已经用不上了，立刻关掉，免得它在读流期间把连接掐了。
                winnerAttempt.Cts.CancelAfter(Timeout.InfiniteTimeSpan);
            }

            if (winner is null || winnerAttempt is null)
            {
                throw new UpdateDownloadException(
                    "直连与加速代理都没能下载更新包。请到 GitHub Releases 手动下载。");
            }

            bool viaProxy = string.Equals(winnerAttempt.Url, directUrl, StringComparison.Ordinal) is false;
            if (viaProxy)
            {
                Diagnostics.Write("更新下载：本次经加速代理获取（内容仍会按 digest 校验）");
            }

            foreach (DownloadAttempt attempt in attempts)
            {
                if (!ReferenceEquals(attempt, winnerAttempt))
                {
                    attempt.Cts.Cancel();
                }
            }

            return await ReceiveAsync(winner, info, targetPath, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            winner?.Dispose();

            foreach (DownloadAttempt attempt in attempts)
            {
                attempt.Cts.Dispose();
            }
        }
    }

    private static async Task<string> ReceiveAsync(
        HttpResponseMessage response,
        UpdateInfo info,
        string targetPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource bodyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bodyCts.CancelAfter(BodyTimeout);

        long? total = response.Content.Headers.ContentLength;
        long received = 0;

        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        try
        {
            await using (Stream input = await response.Content.ReadAsStreamAsync(bodyCts.Token).ConfigureAwait(false))
            await using (FileStream output = File.Create(targetPath))
            {
                byte[] buffer = new byte[81920];
                int read;

                while ((read = await input.ReadAsync(buffer.AsMemory(), bodyCts.Token).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), bodyCts.Token).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, read);
                    received += read;

                    if (total is > 0)
                    {
                        progress?.Report((double)received / total.Value);
                    }
                }
            }

            string actualHex = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();

            if (info.SizeBytes is long expectedSize && received != expectedSize)
            {
                TryDelete(targetPath);
                throw new UpdateIntegrityException(
                    $"下载大小不符（收到 {received} 字节，应为 {expectedSize}）。文件已删除，请到 GitHub Releases 手动下载。");
            }

            if (info.Sha256Hex is string expectedHash
                && !string.Equals(expectedHash, actualHex, StringComparison.Ordinal))
            {
                TryDelete(targetPath);
                throw new UpdateIntegrityException(
                    "下载内容校验失败（SHA-256 不符）。文件已删除，请到 GitHub Releases 手动下载。");
            }

            if (info.Sha256Hex is null)
            {
                Diagnostics.Write("更新下载：本版本没有可用的 digest，仅比对了大小");
            }

            return targetPath;
        }
        catch
        {
            TryDelete(targetPath);
            throw;
        }
    }

    [SuppressMessage("Reliability", "CA2000",
        Justification = "CTS ownership is transferred to DownloadAttempt.Cts and released in DownloadAsync's finally for every attempt.")]
    private static DownloadAttempt StartAttempt(string url, CancellationToken outer)
    {
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        cts.CancelAfter(HeadersTimeout);

        try
        {
            return new DownloadAttempt(GetHeadersAsync(url, cts.Token), url, cts);
        }
        catch
        {
            cts.Dispose();
            throw;
        }
    }

    private static async Task<HttpResponseMessage?> GetHeadersAsync(string url, CancellationToken token)
    {
        try
        {
            // GET 没有请求体，ResponseHeadersRead 拿到响应头后这条请求消息就没有用处了；
            // 及时释放可以避免竞速里败者那条连接的消息对象一直挂着。
            using HttpRequestMessage request = new(HttpMethod.Get, url);
            HttpResponseMessage response = await DownloadClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                Diagnostics.Write($"更新下载：{url} 返回 {(int)response.StatusCode}");
                response.Dispose();
                return null;
            }

            return response;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            Diagnostics.Write($"更新下载：{url} 失败 → {ex.Message}");
            return null;
        }
    }

    private static async Task<string?> TryReadStringAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using HttpClient client = CreateClient(ApiTimeout);
            using HttpResponseMessage response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Diagnostics.Write($"检查更新：{url} 返回 {(int)response.StatusCode}");
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            Diagnostics.Write($"检查更新：请求失败（{url}）→ {ex.Message}");
            return null;
        }
    }

    private static UpdateInfo? ParseLatest(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;

        string tag = root.TryGetProperty("tag_name", out JsonElement tagElement)
            ? tagElement.GetString() ?? string.Empty
            : string.Empty;
        string version = tag.TrimStart('v', 'V');
        string notes = root.TryGetProperty("body", out JsonElement bodyElement)
            ? bodyElement.GetString() ?? string.Empty
            : string.Empty;

        string? downloadUrl = null;
        string assetName = string.Empty;
        string? sha256 = null;
        long? size = null;

        if (root.TryGetProperty("assets", out JsonElement assets))
        {
            foreach (JsonElement asset in assets.EnumerateArray())
            {
                string? name = asset.TryGetProperty("name", out JsonElement nameElement)
                    ? nameElement.GetString()
                    : null;

                if (name is null || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                downloadUrl = asset.TryGetProperty("browser_download_url", out JsonElement urlElement)
                    ? urlElement.GetString()
                    : null;
                assetName = name;

                // GitHub 自 2025 起在 asset 上带 digest（形如 sha256:hex），与二进制同源于官方，
                // 不需要我们再额外发布 .sha256 文件。
                sha256 = asset.TryGetProperty("digest", out JsonElement digestElement)
                    ? DownloadSource.ParseDigest(digestElement.GetString())
                    : null;

                size = asset.TryGetProperty("size", out JsonElement sizeElement)
                    && sizeElement.TryGetInt64(out long parsedSize)
                    ? parsedSize
                    : null;

                break;
            }
        }

        if (downloadUrl is null || string.IsNullOrEmpty(version))
        {
            return null;
        }

        return new UpdateInfo(tag, version, downloadUrl, notes, assetName, sha256, size);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Write($"更新下载：清理临时文件失败（{path}）→ {ex.Message}");
        }
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        HttpClient client = new()
        {
            Timeout = timeout,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ForzaFatFishHUD-Updater");
        return client;
    }

    private sealed class DownloadAttempt(Task<HttpResponseMessage?> task, string url, CancellationTokenSource cts)
    {
        public Task<HttpResponseMessage?> Task { get; } = task;

        public string Url { get; } = url;

        public CancellationTokenSource Cts { get; } = cts;
    }
}
