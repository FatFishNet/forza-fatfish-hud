using ForzaOverlay.App.Rendering;
using ForzaOverlay.Core.Configuration;
using ForzaOverlay.Core.Learning;
using ForzaOverlay.Core.Telemetry;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace ForzaOverlay.Tools.Snapshot;

/// <summary>
/// 把某一种仪表渲染到离屏 D3D11 纹理，读回内存后存成 PNG。
/// <para>
/// 为什么要有它：HUD 的正确性（齿环渐变、字标镂空、指针出界）编译器查不出来，
/// 只能看图。没有这个工具时看图必须启动游戏，改成「改一行 → 出一张图 → 量一遍」。
/// </para>
/// <para>
/// 技术路线（不新增 NuGet 包）：D3D11 纹理 → 复制到 staging → Map 读回 → PNG。
/// 未用 Vortice.WIC，因为那需要新增包。
/// </para>
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        SnapshotOptions options;
        try
        {
            options = SnapshotOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine();
            SnapshotOptions.PrintUsage();
            return 2;
        }

        if (options.ShowHelp)
        {
            SnapshotOptions.PrintUsage();
            return 0;
        }

        try
        {
            bool deterministic = Run(options);

            // --repeat 发现出图不确定时返回非零，脚本据此决定「要不要重新跑」。
            // 其它模式一律 0。
            return deterministic ? 0 : 3;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
            or System.IO.IOException
            or InvalidOperationException
            or ObjectDisposedException
            or ArgumentException)
        {
            Console.Error.WriteLine("快照失败: " + ex);
            return 1;
        }
    }

    /// <returns>
    /// 仅 <c>--repeat</c> 模式有返回值：true 表示 N 次完全一致，false 表示出图不确定。
    /// 其它模式恒 true。
    /// </returns>
    private static bool Run(SnapshotOptions options)
    {
        if (!string.IsNullOrEmpty(options.Preset))
        {
            RunPreset(options);
            return true;
        }

        if (options.Repeat > 1)
        {
            return RunRepeat(options);
        }

        RenderOne(options, options.BuildPacket(), options.OutputPath);
        return true;
    }

    /// <summary>
    /// 确定性自检：同一状态连渲 N 次，逐字节比对。
    /// <para>
    /// 存在的理由（2026-12-09）：NFS19 同参数连跑会随机产出两种结果，逐像素只差
    /// 1 个像素（D2D 抗锯齿抖动）。没有这个功能时，「改完代码复跑快照发现差异」
    /// 无法区分是自己改的、还是工具抖的，只能靠碰运气重跑。
    /// </para>
    /// <para>
    /// 每次都新建 D3D 设备与 RenderTarget，模拟「另一次运行」而不是「同一进程内重画」——
    /// 抖动恰恰来自跨实例的抗锯齿状态，复用设备会掩盖它。
    /// </para>
    /// </summary>
    private static bool RunRepeat(SnapshotOptions options)
    {
        int count = options.Repeat;
        var hashes = new List<string>(count);
        var firstPixelsByHash = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var firstIndexByHash = new Dictionary<string, int>(StringComparer.Ordinal);

        for (int i = 0; i < count; i++)
        {
            byte[] pixels = RenderToPixels(options, options.BuildPacket());
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels));
            hashes.Add(hash);

            if (!firstPixelsByHash.ContainsKey(hash))
            {
                firstPixelsByHash[hash] = pixels;
                firstIndexByHash[hash] = i + 1;
            }
        }

        System.IO.FileInfo info = new(options.OutputPath);
        if (info.Directory is not null)
        {
            System.IO.Directory.CreateDirectory(info.Directory.FullName);
        }

        // 写第一张，供肉眼查看
        PngWriter.Save(options.OutputPath, firstPixelsByHash[hashes[0]], options.Width, options.Height);

        Console.WriteLine($"样式 {options.Style}：连渲 {count} 次");
        Console.WriteLine($"  已写出首张：{options.OutputPath}");
        Console.WriteLine();

        if (firstPixelsByHash.Count == 1)
        {
            Console.WriteLine($"  结果：{count}/{count} 完全一致");
            Console.WriteLine("        → 这一次全部一致；抖动是概率性的，要更可靠就把 N 加大（如 16）");
            return true;
        }

        byte[] reference = firstPixelsByHash[hashes[0]];
        Console.WriteLine($"  ⚠️ 结果：出现 {firstPixelsByHash.Count} 种不同输出 —— 该样式出图**不确定**");
        Console.WriteLine();

        foreach (string hash in firstPixelsByHash.Keys)
        {
            int hits = hashes.Count(h => h == hash);
            (int diffPixels, int maxDelta) = ComparePixels(firstPixelsByHash[hash], reference);
            Console.WriteLine(
                $"    {hash[..12]}  出现 {hits}/{count} 次（首次第 {firstIndexByHash[hash]} 次）" +
                $"  与首帧差 {diffPixels} 像素 / 最大通道差 {maxDelta}");
        }

        Console.WriteLine();
        Console.WriteLine("  说明：差异只有几个像素、通道差为 1 时，通常是 D2D 抗锯齿抖动，");
        Console.WriteLine("        不是渲染逻辑回归 —— 请改用 judge.py（带容差）判定，不要逐字节比。");
        return false;
    }

    /// <summary>逐像素统计两个 RGBA 缓冲的差异，返回 (差异像素数, 最大通道差)。</summary>
    private static (int DiffPixels, int MaxDelta) ComparePixels(byte[] a, byte[] b)
    {
        int diffPixels = 0;
        int maxDelta = 0;

        for (int p = 0; p < a.Length && p + 3 < b.Length; p += 4)
        {
            int d0 = Math.Abs(a[p] - b[p]);
            int d1 = Math.Abs(a[p + 1] - b[p + 1]);
            int d2 = Math.Abs(a[p + 2] - b[p + 2]);
            int d3 = Math.Abs(a[p + 3] - b[p + 3]);
            int delta = Math.Max(Math.Max(d0, d1), Math.Max(d2, d3));

            if (delta == 0)
            {
                continue;
            }

            diffPixels++;
            if (delta > maxDelta)
            {
                maxDelta = delta;
            }
        }

        return (diffPixels, maxDelta);
    }

    /// <summary>渲染一次并只返回像素，不落盘。</summary>
    private static byte[] RenderToPixels(SnapshotOptions options, ForzaOverlay.Core.Telemetry.ForzaDataPacket packet)
    {
        using ID3D11Device device = CreateDevice();
        using ID3D11Texture2D texture = CreateColorTexture(device, options.Width, options.Height);
        using IDXGISurface surface = texture.QueryInterface<IDXGISurface>();
        using ID2D1RenderTarget target = CreateRenderTarget(surface);
        using Vortice.DirectWrite.IDWriteFactory dwrite = CreateDWriteFactory();

        DrawFrame(target, dwrite, options, options.Width, options.Height, packet);

        return ReadBack(device, texture, options.Width, options.Height);
    }

    private static ID3D11Texture2D CreateColorTexture(ID3D11Device device, int width, int height)
    {
        Texture2DDescription desc = new()
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget,
            CPUAccessFlags = CpuAccessFlags.None,
        };

        return device.CreateTexture2D(desc);
    }

    private static ID2D1RenderTarget CreateRenderTarget(IDXGISurface surface)
    {
        using ID2D1Factory factory = D2D1.D2D1CreateFactory<ID2D1Factory>();
        ID2D1RenderTarget target = factory.CreateDxgiSurfaceRenderTarget(
            surface,
            new RenderTargetProperties
            {
                PixelFormat = new Vortice.DCommon.PixelFormat(
                    Format.B8G8R8A8_UNorm,
                    Vortice.DCommon.AlphaMode.Premultiplied),
                Type = RenderTargetType.Hardware,
            });

        target.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        return target;
    }

    private static Vortice.DirectWrite.IDWriteFactory CreateDWriteFactory()
    {
        return Vortice.DirectWrite.DWrite.DWriteCreateFactory<Vortice.DirectWrite.IDWriteFactory>(
            Vortice.DirectWrite.FactoryType.Shared);
    }

    private static void DrawFrame(
        ID2D1RenderTarget target,
        Vortice.DirectWrite.IDWriteFactory dwrite,
        SnapshotOptions options,
        int width,
        int height,
        ForzaOverlay.Core.Telemetry.ForzaDataPacket packet)
    {
        target.BeginDraw();
        try
        {
            target.Clear(new Color4(0f, 0f, 0f, 0f));
            DrawScene(target, options, dwrite, width, height, packet);
        }
        finally
        {
            target.EndDraw();
        }
    }

    /// <summary>
    /// 预设批量模式：把所有边界用例各渲一张图，输出到同一目录。
    /// 这样一次就能覆盖速度极值、档位边界、增压正负端等容易画错的情况。
    /// </summary>
    private static void RunPreset(SnapshotOptions options)
    {
        System.IO.Directory.CreateDirectory(options.OutputDirectory);

        Console.WriteLine($"预设 {options.Preset}：共 {SnapshotOptions.ExtremesCases.Count} 个用例 → {options.OutputDirectory}");

        foreach (SnapshotCase item in SnapshotOptions.ExtremesCases)
        {
            string path = System.IO.Path.Combine(options.OutputDirectory, item.Name + ".png");
            Console.WriteLine($"  {item.Name}  {item.Description}");
            RenderOne(options, SnapshotOptions.BuildPacket(item, options), path);
        }

        Console.WriteLine("全部完成。可用 tools/measure.py 或 read_image 逐张检查。");
    }

    private static void RenderOne(SnapshotOptions options, ForzaOverlay.Core.Telemetry.ForzaDataPacket packet, string outputPath)
    {
        int width = options.Width;
        int height = options.Height;

        // 视口就是输出画布本身：这样 widthRatio=1 时 scale 恰好等于 1，
        // 面板按基准尺寸 1:1 落在画布上，量出来的像素直接就是设计坐标。
        using ID3D11Device device = CreateDevice();
        using ID3D11Texture2D colorTexture = CreateColorTexture(device, width, height);
        using IDXGISurface surface = colorTexture.QueryInterface<IDXGISurface>();
        using ID2D1RenderTarget target = CreateRenderTarget(surface);
        using Vortice.DirectWrite.IDWriteFactory dwrite = CreateDWriteFactory();

        DrawFrame(target, dwrite, options, width, height, packet);

        byte[] bgra = ReadBack(device, colorTexture, width, height);
        PngWriter.Save(outputPath, bgra, width, height);
        Console.WriteLine($"已输出 {outputPath}  ({width}x{height})");
    }

    private static ID3D11Device CreateDevice()
    {
        Vortice.Direct3D.FeatureLevel[] levels =
        [
            (Vortice.Direct3D.FeatureLevel)45312, // 11.1
            (Vortice.Direct3D.FeatureLevel)45056, // 11.0
        ];

        var result = D3D11.D3D11CreateDevice(
            null,
            Vortice.Direct3D.DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            levels,
            out ID3D11Device? device,
            out _,
            out ID3D11DeviceContext? context);

        context?.Dispose();

        if (result.Failure || device is null)
        {
            throw new InvalidOperationException("D3D11CreateDevice 失败: " + result);
        }

        return device;
    }

    private static void DrawScene(
        ID2D1RenderTarget target,
        SnapshotOptions options,
        Vortice.DirectWrite.IDWriteFactory dwrite,
        int viewportWidth,
        int viewportHeight,
        ForzaDataPacket packet)
    {
        // 布局参数直接铺满视口，避免快照图里带位置偏移干扰测量
        HudModuleLayout layout = new() { X = 0, Y = 0, WidthRatio = 1.0 };

        // 学习器只读不写：传一个临时目录，避免污染程序目录下的 data\
        using ShiftPointLearner learner = new(
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "forza-snapshot-learner"));

        // 增压是否「存在」由调用方决定：预设里 -3bar 也是有效值（真空），
        // 只有显式给 --boost none 时才当作无增压车辆
        bool hasBoost = !options.NoBoost;

        // 内置字体集合（D-DIN + Orbitron + Rajdhani）：RingScene 靠它找 Rajdhani。
        // 快照工具的 bin 目录下有 Assets/Fonts（主程序 csproj 的复制项会带过来）。
        using Vortice.DirectWrite.IDWriteFontCollection1? customFonts = LoadEmbeddedFonts(dwrite);

        switch (options.Style)
        {
            case "altezza":
            {
                using AltezzaScene scene = new(dwrite);
                scene.Draw(
                    target,
                    layout,
                    packet,
                    hasPacket: true,
                    learner,
                    options.MaxRpm,
                    hasBoost: options.Boost is not null,
                    useLearnedRedline: false,
                    viewportX: 0,
                    viewportY: 0,
                    viewportWidth: viewportWidth,
                    viewportHeight: viewportHeight);
                break;
            }

            case "nfs19":
            {
                using Nfs19Scene scene = new(dwrite);
                scene.Draw(
                    target,
                    layout,
                    packet,
                    hasPacket: true,
                    learner,
                    options.MaxRpm,
                    hasBoost: options.Boost is not null,
                    viewportX: 0,
                    viewportY: 0,
                    viewportWidth: viewportWidth,
                    viewportHeight: viewportHeight);
                break;
            }

            case "es":
            {
                using EsScene scene = new(dwrite);
                scene.Draw(
                    target,
                    layout,
                    packet,
                    hasPacket: true,
                    learner,
                    options.MaxRpm,
                    useLearnedRedline: false,
                    viewportX: 0,
                    viewportY: 0,
                    viewportWidth: viewportWidth,
                    viewportHeight: viewportHeight);
                break;
            }

            case "ring":
            {
                using RingScene scene = new(dwrite, customFonts);
                scene.Draw(
                    target,
                    layout,
                    packet,
                    hasPacket: true,
                    learner,
                    options.MaxRpm,
                    hasBoost: options.Boost is not null,
                    useLearnedRedline: false,
                    viewportX: 0,
                    viewportY: 0,
                    viewportWidth: viewportWidth,
                    viewportHeight: viewportHeight,
                    deltaSeconds: 0);
                break;
            }

            case "driftchain":
            {
                using DriftChainScene scene = new(dwrite, customFonts);
                scene.Draw(
                    target,
                    layout,
                    packet,
                    hasPacket: true,
                    learner,
                    options.MaxRpm,
                    hasBoost: options.Boost is not null,
                    useLearnedRedline: false,
                    viewportX: 0,
                    viewportY: 0,
                    viewportWidth: viewportWidth,
                    viewportHeight: viewportHeight,
                    deltaSeconds: 0);
                break;
            }

            case "neon":
            {
                using TokyoNeonScene scene = new(dwrite, customFonts);
                scene.Draw(
                    target,
                    layout,
                    packet,
                    hasPacket: true,
                    learner,
                    options.MaxRpm,
                    useLearnedRedline: false,
                    viewportX: 0,
                    viewportY: 0,
                    viewportWidth: viewportWidth,
                    viewportHeight: viewportHeight,
                    deltaSeconds: 0);
                break;
            }

            case "rally":
            {
                using RallyKingScene scene = new(dwrite, customFonts);
                scene.Draw(
                    target,
                    layout,
                    packet,
                    hasPacket: true,
                    learner,
                    options.MaxRpm,
                    hasBoost: options.Boost is not null,
                    useLearnedRedline: false,
                    viewportX: 0,
                    viewportY: 0,
                    viewportWidth: viewportWidth,
                    viewportHeight: viewportHeight,
                    deltaSeconds: 0);
                break;
            }

            case "touge":
            {
                using TougeJdmScene scene = new(dwrite, customFonts);
                scene.Draw(
                    target,
                    layout,
                    packet,
                    hasPacket: true,
                    learner,
                    options.MaxRpm,
                    hasBoost: options.Boost is not null,
                    useLearnedRedline: false,
                    viewportX: 0,
                    viewportY: 0,
                    viewportWidth: viewportWidth,
                    viewportHeight: viewportHeight);
                break;
            }

            case "timeattack" or "attack":
            {
                using TimeAttackScene scene = new(dwrite, customFonts);
                scene.Draw(
                    target,
                    layout,
                    packet,
                    hasPacket: true,
                    learner,
                    options.MaxRpm,
                    useLearnedRedline: false,
                    viewportX: 0,
                    viewportY: 0,
                    viewportWidth: viewportWidth,
                    viewportHeight: viewportHeight,
                    // 虚线环要一个确定的相位才能出稳定图；固定 0 便于逐像素比对。
                    deltaSeconds: 0);
                break;
            }

            case "gridarray" or "grid":
            {
                using GridArrayScene scene = new(dwrite, customFonts);
                scene.Draw(
                    target,
                    layout,
                    packet,
                    hasPacket: true,
                    learner,
                    options.MaxRpm,
                    hasBoost: options.Boost is not null,
                    useLearnedRedline: false,
                    viewportX: 0,
                    viewportY: 0,
                    viewportWidth: viewportWidth,
                    viewportHeight: viewportHeight,
                    // 档位框闪烁按确定相位出图；固定 0 便于逐像素比对。
                    deltaSeconds: 0);
                break;
            }

            default:
                throw new ArgumentException($"不支持的样式：{options.Style}（可用：altezza / nfs19 / es / ring / driftchain / neon / rally / touge / timeattack / gridarray）");
        }
    }

    /// <summary>
    /// 把内置字体装进一个自定义集合，供 RingScene 找 Rajdhani。
    /// 与主程序 <c>HudScene.LoadEmbeddedFonts</c> 同一套做法；找不到字体文件时返回 null，
    /// 场景会回退到系统字体栈（不会崩，只是字形和原型对不上）。
    /// </summary>
    private static Vortice.DirectWrite.IDWriteFontCollection1? LoadEmbeddedFonts(
        Vortice.DirectWrite.IDWriteFactory factory)
    {
        try
        {
            string[] files = ["D-DIN-Bold.ttf", "Orbitron-Bold.ttf", "Rajdhani-SemiBold.ttf"];
            string dir = System.IO.Path.Combine(System.AppContext.BaseDirectory, "Assets", "Fonts");

            using Vortice.DirectWrite.IDWriteFactory5 factory5 =
                factory.QueryInterface<Vortice.DirectWrite.IDWriteFactory5>();
            using Vortice.DirectWrite.IDWriteFontSetBuilder1 builder = factory5.CreateFontSetBuilder();

            int added = 0;
            foreach (string name in files)
            {
                string path = System.IO.Path.Combine(dir, name);
                if (!System.IO.File.Exists(path))
                {
                    continue;
                }

                using Vortice.DirectWrite.IDWriteFontFile fontFile = factory.CreateFontFileReference(path, null);
                builder.AddFontFile(fontFile);
                added++;
            }

            if (added == 0)
            {
                return null;
            }

            using Vortice.DirectWrite.IDWriteFontSet fontSet = builder.CreateFontSet();
            using Vortice.DirectWrite.IDWriteFactory3 factory3 =
                factory.QueryInterface<Vortice.DirectWrite.IDWriteFactory3>();
            return factory3.CreateFontCollectionFromFontSet(fontSet);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
            or System.IO.IOException
            or ArgumentException)
        {
            Console.Error.WriteLine("内置字体加载失败（将回退系统字体）: " + ex.Message);
            return null;
        }
    }

    /// <summary>把渲染结果从显存读回 CPU 内存（BGRA 排列，每像素 4 字节）。</summary>
    private static byte[] ReadBack(ID3D11Device device, ID3D11Texture2D source, int width, int height)
    {
        Texture2DDescription stagingDesc = new()
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None,
        };

        using ID3D11Texture2D staging = device.CreateTexture2D(stagingDesc);

        // ImmediateContext 是设备自己的对象，不要 Dispose，否则会把设备的上下文释放掉
        ID3D11DeviceContext context = device.ImmediateContext;
        context.CopyResource(staging, source);

        MappedSubresource mapped = context.Map(staging, 0, MapMode.Read);
        try
        {
            byte[] pixels = new byte[width * height * 4];
            int rowBytes = width * 4;

            for (int y = 0; y < height; y++)
            {
                IntPtr srcRow = mapped.DataPointer + (y * (int)mapped.RowPitch);
                System.Runtime.InteropServices.Marshal.Copy(srcRow, pixels, y * rowBytes, rowBytes);
            }

            return pixels;
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }
}
