namespace ForzaOverlay.Tools.Selftest;

using ForzaOverlay.Core.Update;

/// <summary>
/// C4：更新下载的源解析（代理前缀归一化 / 候选构造 / digest 解析）。
/// <para>
/// 这些函数原本长在 <c>App/Services/UpdateService</c> 里，而自检工程只引 Core ——
/// 测不到就等于没测。按 <c>testing.md</c>「测不到就先让它可测」的规矩下沉到 Core，
/// 这里直接钉住三条契约：
/// </para>
/// <list type="number">
/// <item><c>null</c>（老配置没有这个键）拿默认代理；空白字符串表示「只用直连」，**不能被回填成默认值**。</item>
/// <item>代理是 URL <b>前缀式</b>：候选必须是 <c>前缀 + 原始完整地址</c>；<c>#</c> 形式不合法（fragment 不发给服务器）。</item>
/// <item>digest 只认 <c>sha256:&lt;64 位 hex&gt;</c>，其余一律 null（调用方退回只比大小）。</item>
/// </list>
/// </summary>
internal static class UpdateSourceTests
{
    /// <summary>2026-12-11 发版后从 Releases 拿到的真实资产地址，用作拼接夹具。</summary>
    private const string RealAssetUrl =
        "https://github.com/FatFishNet/forza-fatfish-hud/releases/download/v1.2.6/ForzaFatFishHUD-v1.2.6-win64.zip";

    /// <summary>同一次发版 API 返回的 digest（已与本地 zip 实算值比对一致）。</summary>
    private const string RealDigest =
        "29ed682c23d6bf4f41ae0bd5a3df7056f494538c3189af4ab28a5b5fd5fb6ebd";

    public static void RunAll()
    {
        Harness.Case("C4 下载源：null 拿默认代理、空白表示只用直连", NullAndBlankPrefix);
        Harness.Case("C4 下载源：缺尾斜杠补 /、无协议的写法回退默认", PrefixNormalization);
        Harness.Case("C4 下载源：候选 = 代理在前 + 直连在后（真实资产地址逐字比对）", RealAssetCandidates);
        Harness.Case("C4 下载源：前缀为空只给直连、空地址返回空列表", EmptyCases);
        Harness.Case("C4 下载源：digest 解析只认 sha256:64 位 hex", DigestParsing);
    }

    private static void NullAndBlankPrefix()
    {
        Harness.True(
            "null（老配置缺键）→ 默认代理",
            string.Equals(DownloadSource.NormalizeProxyPrefix(null), DownloadSource.DefaultProxyPrefix, StringComparison.Ordinal));

        Harness.True(
            "空串 → 空串（只走直连）",
            DownloadSource.NormalizeProxyPrefix(string.Empty).Length == 0);

        Harness.True(
            "纯空白 → 空串（只走直连）",
            DownloadSource.NormalizeProxyPrefix("   ").Length == 0);
    }

    private static void PrefixNormalization()
    {
        Harness.True(
            "缺尾斜杠自动补 /",
            string.Equals(
                DownloadSource.NormalizeProxyPrefix("https://gh-proxy.org"),
                "https://gh-proxy.org/",
                StringComparison.Ordinal));

        Harness.True(
            "已有尾斜杠保持不变",
            string.Equals(
                DownloadSource.NormalizeProxyPrefix("  https://gh-proxy.org/  "),
                "https://gh-proxy.org/",
                StringComparison.Ordinal));

        Harness.True(
            "无协议（gh-proxy.org）回退默认",
            string.Equals(
                DownloadSource.NormalizeProxyPrefix("gh-proxy.org"),
                DownloadSource.DefaultProxyPrefix,
                StringComparison.Ordinal));

        Harness.True(
            "http:// 也接受",
            string.Equals(
                DownloadSource.NormalizeProxyPrefix("http://127.0.0.1:8080"),
                "http://127.0.0.1:8080/",
                StringComparison.Ordinal));
    }

    private static void RealAssetCandidates()
    {
        IReadOnlyList<string> candidates = DownloadSource.BuildCandidates(RealAssetUrl, DownloadSource.DefaultProxyPrefix);

        Harness.True("候选恰好两条", candidates.Count == 2);

        // 与用户 2026-12-13 从 gh-proxy 网页转换器里实际拿到的地址逐字一致。
        Harness.True(
            "代理候选 = 前缀 + 原始地址",
            string.Equals(
                candidates[0],
                "https://gh-proxy.org/https://github.com/FatFishNet/forza-fatfish-hud/releases/download/v1.2.6/ForzaFatFishHUD-v1.2.6-win64.zip",
                StringComparison.Ordinal));

        Harness.True("直连候选 = 原始地址", string.Equals(candidates[1], RealAssetUrl, StringComparison.Ordinal));

        // 防止有人 «贴浏览器地址» 把 # 形式写进代码：fragment 不会发给服务器。
        Harness.False("候选里不允许出现 #", candidates[0].Contains('#'));
    }

    private static void EmptyCases()
    {
        IReadOnlyList<string> directOnly = DownloadSource.BuildCandidates(RealAssetUrl, string.Empty);
        Harness.True("前缀为空 → 只有直连一条", directOnly.Count == 1);
        Harness.True("直连一条就是原地址", string.Equals(directOnly[0], RealAssetUrl, StringComparison.Ordinal));

        Harness.True("空地址 → 空列表（不构造畸形 URL）", DownloadSource.BuildCandidates("   ", "https://gh-proxy.org/").Count == 0);
    }

    private static void DigestParsing()
    {
        Harness.True(
            "真实 digest 解析正确",
            string.Equals(DownloadSource.ParseDigest("sha256:" + RealDigest), RealDigest, StringComparison.Ordinal));

        Harness.True(
            "大写 hex 归一成小写",
            string.Equals(
                DownloadSource.ParseDigest("sha256:" + RealDigest.ToUpperInvariant()),
                RealDigest,
                StringComparison.Ordinal));

        Harness.True("缺 sha256: 前缀 → null", DownloadSource.ParseDigest(RealDigest) is null);
        Harness.True("长度不对 → null", DownloadSource.ParseDigest("sha256:abc123") is null);
        Harness.True("含非 hex 字符 → null", DownloadSource.ParseDigest("sha256:" + new string('z', 64)) is null);
        Harness.True("null / 空白 → null", DownloadSource.ParseDigest(null) is null && DownloadSource.ParseDigest("  ") is null);
        Harness.True("其他算法（sha512:）→ null", DownloadSource.ParseDigest("sha512:" + RealDigest) is null);
    }
}