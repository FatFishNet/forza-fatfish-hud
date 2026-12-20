using System.IO;
using System.Numerics;
using System.Windows.Media.Imaging;
using ForzaOverlay.Core.Configuration;
using ForzaOverlay.Core.Telemetry;
using Vortice;
using Vortice.Direct2D1;
using Vortice.Mathematics;
using D2DPixelFormat = Vortice.DCommon.PixelFormat;
using WpfPixelFormats = System.Windows.Media.PixelFormats;

namespace ForzaOverlay.App.Rendering;

/// <summary>
/// 按键可视化 · 大肥鱼：淡鲸蓝键帽 + 8 张社区二创表情包（原型 <c>design/panels/按键可视化-大肥鱼.html</c>）。
/// 表情包从项目资源 PNG 解码为预乘 BGRA，再建 D2D 位图缓存；设备失效时重建位图。
/// </summary>
internal sealed class KeyVizBigFishScene : IDisposable
{
    private const float BaseWidth = KeyVizShared.BaseWidth;
    private const float KeyScaleDown = 0.95f;
    private const float CapStrokeWidth = 2.5f;
    private const float BubbleStrokeWidth = 1.6f;
    private const float IdleOpacity = 0.8f;

    private static readonly Color4 CapFill = new(0xC9 / 255f, 0xD5 / 255f, 0xF7 / 255f, 1f);
    private static readonly Color4 CapDownFill = new(0xAE / 255f, 0xBE / 255f, 0xEB / 255f, 1f);
    private static readonly Color4 Blue = new(0x4D / 255f, 0x6B / 255f, 0xFE / 255f, 1f);
    private static readonly Color4 BubbleStroke = new(0x9D / 255f, 0xB8 / 255f, 0xFF / 255f, 1f);

    private readonly record struct ImageRect(float X, float Y, float W, float H);

    private static readonly ImageRect[] ImageRects =
    [
        new(39.4f, 41.0f, 101.1f, 66.0f),
        new(186.3f, 41.0f, 75.4f, 66.0f),
        new(322.2f, 41.0f, 71.6f, 66.0f),
        new(530.3f, 41.0f, 75.4f, 66.0f),
        new(185.5f, 147.0f, 77.1f, 66.0f),
        new(436.7f, 147.0f, 74.6f, 66.0f),
        new(530.7f, 147.0f, 74.6f, 66.0f),
        new(624.7f, 147.0f, 74.6f, 66.0f),
    ];

    private static readonly string[] ImageFiles =
    [
        "clutch.png",
        "up.png",
        "down.png",
        "arrow-up.png",
        "handbrake.png",
        "arrow-left.png",
        "arrow-down.png",
        "arrow-right.png",
    ];

    private static readonly (float X, float Y, float R)[] HandbrakeBubbles =
    [
        (120f, 196f, 5f),
        (136f, 180f, 3f),
        (108f, 168f, 2f),
        (326f, 166f, 4f),
        (340f, 182f, 2.5f),
        (322f, 200f, 2f),
    ];

    private sealed class ImageData(byte[] pixels, int width, int height, int stride)
    {
        public byte[] Pixels { get; } = pixels;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public int Stride { get; } = stride;
    }

    private readonly ImageData?[] _images = new ImageData?[ImageFiles.Length];
    private readonly ID2D1Bitmap?[] _bitmaps = new ID2D1Bitmap?[ImageFiles.Length];
    private readonly HudBrushCache _brushes = new();
    private ID2D1Layer? _layer;
    private bool _bitmapAttempted;
    private bool _disposed;

    internal KeyVizBigFishScene()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "Assets", "Images", "KeyViz", "BigFish");
        for (int i = 0; i < ImageFiles.Length; i++)
        {
            _images[i] = TryLoadImage(Path.Combine(directory, ImageFiles[i]));
        }
    }

    private static ImageData? TryLoadImage(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using FileStream stream = File.OpenRead(path);
            BitmapDecoder decoder = BitmapDecoder.Create(
                stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            FormatConvertedBitmap converted = new(decoder.Frames[0], WpfPixelFormats.Pbgra32, null, 0);
            int width = converted.PixelWidth;
            int height = converted.PixelHeight;
            if (width <= 0 || height <= 0)
            {
                return null;
            }

            int stride = width * 4;
            byte[] pixels = new byte[stride * height];
            converted.CopyPixels(pixels, stride, 0);
            return new ImageData(pixels, width, height, stride);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    internal void Draw(
        ID2D1RenderTarget target,
        HudModuleLayout layout,
        in ForzaDataPacket packet,
        bool hasPacket,
        bool upKeyDown,
        bool downKeyDown,
        int viewportX,
        int viewportY,
        int viewportWidth,
        int viewportHeight)
    {
        if (_disposed)
        {
            return;
        }

        EnsureBitmaps(target);

        float widthRatio = layout.WidthRatio > 0 ? (float)layout.WidthRatio : 0.30f;
        float scale = Math.Clamp(widthRatio * viewportWidth / BaseWidth, 0.05f, 20f);
        float left = viewportX + (float)(layout.X * viewportWidth);
        float top = viewportY + (float)(layout.Y * viewportHeight);
        Matrix3x2 baseTransform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(left, top);
        KeyVizKeyState state = KeyVizShared.ReadState(packet, hasPacket, upKeyDown, downKeyDown);

        target.Transform = baseTransform;
        bool hasIdleKey = false;
        for (int i = 0; i < KeyVizShared.Keys.Length; i++)
        {
            if (!state[i])
            {
                hasIdleKey = true;
                break;
            }
        }

        if (hasIdleKey)
        {
            // 默认（未按下）状态整体 80% 不透明度；按下键仍按原样 100% 绘制。
            // 层边界用模块自身的局部坐标（PushLayer 的 ContentBounds 不随当前变换换算），
            // 收紧到模块范围，避免整屏离屏层带来的额外 GPU 开销。
            RawRectF layerBounds = new(
                -16f,
                -16f,
                BaseWidth + 16f,
                KeyVizShared.BaseHeight + 16f);
            target.PushLayer(
                new LayerParameters
                {
                    ContentBounds = layerBounds,
                    MaskTransform = Matrix3x2.Identity,
                    Opacity = IdleOpacity,
                },
                GetLayer(target));

            for (int i = 0; i < KeyVizShared.Keys.Length; i++)
            {
                if (!state[i])
                {
                    DrawKey(target, i, false);
                }
            }

            target.PopLayer();
        }

        for (int i = 0; i < KeyVizShared.Keys.Length; i++)
        {
            if (!state[i])
            {
                continue;
            }

            target.Transform = KeyScaleTransform(KeyVizShared.Keys[i], baseTransform);
            DrawKey(target, i, true);
        }

        target.Transform = baseTransform;
    }

    private void DrawKey(ID2D1RenderTarget target, int index, bool down)
    {
        KeyVizKeyRect key = KeyVizShared.Keys[index];
        RoundedRectangle cap = new(
            new System.Drawing.RectangleF(key.X, key.Y, key.W, key.H), 10f, 10f);
        target.FillRoundedRectangle(cap, GetBrush(target, down ? CapDownFill : CapFill));
        target.DrawRoundedRectangle(cap, GetBrush(target, Blue), CapStrokeWidth);

        if (_bitmaps[index] is ID2D1Bitmap bitmap && _images[index] is ImageData image)
        {
            ImageRect rect = ImageRects[index];
            float fit = Math.Min(rect.W / image.Width, rect.H / image.Height);
            float drawWidth = image.Width * fit;
            float drawHeight = image.Height * fit;
            float x = rect.X + ((rect.W - drawWidth) / 2f);
            float y = rect.Y + ((rect.H - drawHeight) / 2f);
            target.DrawBitmap(
                bitmap,
                new RawRectF(x, y, x + drawWidth, y + drawHeight),
                1f,
                BitmapInterpolationMode.Linear,
                null);
        }

        if (index == 4)
        {
            ID2D1SolidColorBrush bubbleBrush = GetBrush(target, down ? Blue : BubbleStroke);
            foreach ((float x, float y, float r) in HandbrakeBubbles)
            {
                target.DrawEllipse(new Ellipse(new Vector2(x, y), r, r), bubbleBrush, BubbleStrokeWidth);
            }
        }
    }

    private ID2D1Layer GetLayer(ID2D1RenderTarget target)
        => _layer ??= target.CreateLayer(null);

    private static Matrix3x2 KeyScaleTransform(KeyVizKeyRect key, Matrix3x2 baseTransform)
    {
        Vector2 center = new(key.X + (key.W / 2f), key.Y + (key.H / 2f));
        return Matrix3x2.CreateTranslation(-center) * Matrix3x2.CreateScale(KeyScaleDown) * Matrix3x2.CreateTranslation(center) * baseTransform;
    }

    private void EnsureBitmaps(ID2D1RenderTarget target)
    {
        if (_bitmapAttempted)
        {
            return;
        }

        _bitmapAttempted = true;
        BitmapProperties properties = new(
            new D2DPixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96f,
            96f);

        for (int i = 0; i < _images.Length; i++)
        {
            if (_images[i] is not ImageData image)
            {
                continue;
            }

            unsafe
            {
                fixed (byte* pixels = image.Pixels)
                {
                    _bitmaps[i] = target.CreateBitmap(
                        new SizeI(image.Width, image.Height),
                        (nint)pixels,
                        (uint)image.Stride,
                        properties);
                }
            }
        }
    }

    private ID2D1SolidColorBrush GetBrush(ID2D1RenderTarget target, Color4 color)
        => _brushes.Get(target, color);

    internal void InvalidateDeviceResources()
    {
        _brushes.Dispose();
        _layer?.Dispose();
        _layer = null;
        DisposeBitmaps();
    }

    private void DisposeBitmaps()
    {
        for (int i = 0; i < _bitmaps.Length; i++)
        {
            _bitmaps[i]?.Dispose();
            _bitmaps[i] = null;
        }

        _bitmapAttempted = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _brushes.Dispose();
        _layer?.Dispose();
        _layer = null;
        DisposeBitmaps();
    }
}
