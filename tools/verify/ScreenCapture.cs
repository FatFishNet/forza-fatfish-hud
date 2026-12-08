using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ForzaOverlay.Tools.Verify;

/// <summary>
/// 抓取当前屏幕存成 PNG。
/// <para>
/// 为什么用 `BitBlt` 抓整个屏幕而不是 `PrintWindow` 抓 HUD 窗口：
/// HUD 是 DirectComposition 的透明置顶窗口，`PrintWindow` 对 DComp 内容经常返回空白
/// （它走 WM_PRINT 路径，DComp 不参与）。抓屏幕拿到的是合成后的最终像素，
/// 也就是「用户实际看到的样子」。
/// </para>
/// <para>
/// PNG 编码用 WPF 自带的 <see cref="PngBitmapEncoder"/>，不引入新 NuGet ——
/// 项目本来就 `UseWPF`，System.Drawing.Common 反而是额外依赖（AGENTS §5 不允许）。
/// </para>
/// <para>
/// 已知局限：屏幕上有别的窗口挡住 HUD 会把遮挡物拍进去。
/// 本工具起的模拟游戏窗口是空白的，恰好提供了干净背景。
/// </para>
/// </summary>
internal static class ScreenCapture
{
    private const int Srccopy = 0x00CC0020;

    /// <summary>CAPTUREBLT：让分层窗口（DComp HUD 就是）也进画面，不加基本抓不到。</summary>
    private const int CaptureBlt = 0x40000000;

    public static bool CaptureToPng(string path, out string detail)
    {
        int left = GetSystemMetrics(SmXVirtualScreen);
        int top = GetSystemMetrics(SmYVirtualScreen);
        int width = GetSystemMetrics(SmCxVirtualScreen);
        int height = GetSystemMetrics(SmCyVirtualScreen);

        if (width <= 0 || height <= 0)
        {
            detail = $"屏幕尺寸非法：{width}×{height}";
            return false;
        }

        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            detail = "GetDC(NULL) 失败";
            return false;
        }

        IntPtr memoryDc = IntPtr.Zero;
        IntPtr bitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;

        try
        {
            memoryDc = CreateCompatibleDC(screenDc);
            bitmap = CreateCompatibleBitmap(screenDc, width, height);
            oldBitmap = SelectObject(memoryDc, bitmap);

            bool copied = BitBlt(memoryDc, 0, 0, width, height, screenDc, left, top, Srccopy | CaptureBlt);
            if (!copied)
            {
                detail = $"BitBlt 失败，GetLastError={Marshal.GetLastWin32Error()}";
                return false;
            }

            // HBITMAP → BitmapSource 必须走 CreateBitmapSourceFromHBitmap，
            // 不能把 HBITMAP 当 IntPtr buffer 塞进 BitmapSource.Create（那会读到无效内存）。
            BitmapSource source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                bitmap,
                IntPtr.Zero,
                System.Windows.Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());

            PngBitmapEncoder encoder = new();
            encoder.Frames.Add(BitmapFrame.Create(source));

            string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            using FileStream stream = new(path, FileMode.Create);
            encoder.Save(stream);

            detail = $"{width}×{height}";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException
            or ArgumentException or NotSupportedException)
        {
            detail = ex.Message;
            return false;
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero)
            {
                SelectObject(memoryDc, oldBitmap);
            }

            if (bitmap != IntPtr.Zero)
            {
                DeleteObject(bitmap);
            }

            if (memoryDc != IntPtr.Zero)
            {
                DeleteDC(memoryDc);
            }

            _ = ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>
    /// 判断截图里有没有「非背景内容」，用于识别「HUD 根本没画出来」的空图。
    /// <para>
    /// 为什么需要它：抢前台在部分机器上不稳定，HUD 不进显示态时截出来就是一张桌面，
    /// 而工具只看「PNG 文件是否生成」会把它判成通过 —— 实测 shifttree 那次就是这样，
    /// 9 张图全存成功、全是通过，但画面里一个仪表都没有。
    /// </para>
    /// <para>
    /// 判据：统计屏幕**中央区域**（HUD 布局常见位置）里与背景色差异明显的像素占比。
    /// 不做精确比对（那会被抗锯齿和桌面壁纸干扰），只求「有没有东西」。
    /// </para>
    /// </summary>
    public static bool HasContent(string pngPath, out string detail)
    {
        try
        {
            using FileStream stream = new(pngPath, FileMode.Open, FileAccess.Read);
            BitmapFrame frame = BitmapFrame.Create(
                stream,
                BitmapCreateOptions.None,
                BitmapCacheOption.OnLoad);

            int width = frame.PixelWidth;
            int height = frame.PixelHeight;

            // 只查中央 60% 区域：HUD 多数布局在中间偏下，四周常是桌面图标。
            int x0 = (int)(width * 0.20);
            int x1 = (int)(width * 0.80);
            int y0 = (int)(height * 0.20);
            int y1 = (int)(height * 0.80);

            int stride = (x1 - x0) * 4;
            byte[] buffer = new byte[stride * (y1 - y0)];
            frame.CopyPixels(new System.Windows.Int32Rect(x0, y0, x1 - x0, y1 - y0), buffer, stride, 0);

            // 「亮像素」= 任一通道 > 40。黑窗口背景几乎全 0，仪表文字/弧线会明显更亮。
            int bright = 0;
            int total = (x1 - x0) * (y1 - y0);
            for (int i = 0; i < buffer.Length; i += 4)
            {
                if (buffer[i] > 40 || buffer[i + 1] > 40 || buffer[i + 2] > 40)
                {
                    bright++;
                }
            }

            double ratio = total == 0 ? 0 : (double)bright / total;
            detail = $"亮像素 {ratio:P2}";

            // 阈值 0.5%：只要有仪表画出来就远超这个值，纯黑/纯桌面通常远低于它。
            if (ratio < 0.005)
            {
                detail += "（过少，疑似 HUD 未绘制）";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException
            or ArgumentException or NotSupportedException)
        {
            detail = "内容检查失败：" + ex.Message;
            return false;
        }
    }

    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(
        IntPtr hdcDest,
        int xDest,
        int yDest,
        int width,
        int height,
        IntPtr hdcSrc,
        int xSrc,
        int ySrc,
        int rop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);
}
