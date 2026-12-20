namespace ForzaOverlay.Core.Update;

/// <summary>
/// 更新下载的源解析：代理前缀归一化、候选地址构造、GitHub <c>digest</c> 解析。
/// <para>
/// 全部是纯函数、不做任何 IO —— 这样 <c>tools/selftest</c>（只引 Core）就能直接断言。
/// 代理是 URL 前缀式（<c>前缀 + 原始完整地址</c>）；<b>不能用 <c>#</c> 形式</b>，
/// fragment 不会发给服务器（那是网页版的 hash 路由，程序请求只会拿到首页 HTML）。
/// </para>
/// </summary>
public static class DownloadSource
{
    /// <summary>
    /// 默认加速代理前缀。<c>gh-proxy.org</c> 与 <c>gh-proxy.com</c> 是同一服务，取其一即可；
    /// 不要同时把两个域名当两档，服务级故障时会一起挂。
    /// </summary>
    public const string DefaultProxyPrefix = "https://gh-proxy.org/";

    /// <summary>
    /// 归一化用户填写的代理前缀。
    /// <para>
    /// <c>null</c>（配置里没有这个键）→ 默认值；空白字符串 → 空串（表示「只用直连」）；
    /// 不是 http/https 开头 → 回退默认值；有值则去掉首尾空白并补齐末尾 <c>/</c>。
    /// </para>
    /// </summary>
    public static string NormalizeProxyPrefix(string? raw)
    {
        if (raw is null)
        {
            return DefaultProxyPrefix;
        }

        string trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return DefaultProxyPrefix;
        }

        return trimmed.EndsWith('/') ? trimmed : trimmed + "/";
    }

    /// <summary>
    /// 构造下载候选：代理在前、直连在后（顺序回退时按此顺序；竞速时由调用方决定错峰）。
    /// 前缀为空则只返回直连地址一次。
    /// </summary>
    public static IReadOnlyList<string> BuildCandidates(string downloadUrl, string? proxyPrefix)
    {
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            return [];
        }

        string prefix = NormalizeProxyPrefix(proxyPrefix);
        if (prefix.Length == 0)
        {
            return [downloadUrl];
        }

        string proxied = prefix + downloadUrl;
        return string.Equals(proxied, downloadUrl, StringComparison.OrdinalIgnoreCase)
            ? [downloadUrl]
            : [proxied, downloadUrl];
    }

    /// <summary>
    /// 解析 GitHub Release asset 的 <c>digest</c> 字段（形如 <c>sha256:&lt;64 位十六进制&gt;</c>）。
    /// 返回小写十六进制；格式不认识则返回 <c>null</c>（调用方退回「只比对大小」）。
    /// </summary>
    public static string? ParseDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        const string Scheme = "sha256:";
        string text = digest.Trim();
        if (!text.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string hex = text[Scheme.Length..].Trim();
        if (hex.Length != 64)
        {
            return null;
        }

        foreach (char c in hex)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return null;
            }
        }

        return hex.ToLowerInvariant();
    }
}
