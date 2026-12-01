using System.Text.Json;

namespace ForzaOverlay.Core.Configuration;

public static class SettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    public static string GetConfigFilePath()
    {
        return Path.Combine(GetExecutableDirectory(), "config", "config.json");
    }

    public static string GetExecutableDirectory()
    {
        string? exeDirectory = Path.GetDirectoryName(Environment.ProcessPath);
        if (string.IsNullOrEmpty(exeDirectory))
        {
            exeDirectory = AppContext.BaseDirectory;
        }

        return exeDirectory;
    }

    public static AppSettings Load()
    {
        try
        {
            string path = GetConfigFilePath();
            if (!File.Exists(path))
            {
                return new AppSettings();
            }

            string json = File.ReadAllText(path);
            AppSettings settings = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions) ?? new AppSettings();
            Normalize(settings);
            return settings;
        }
        catch (Exception)
        {
            return new AppSettings();
        }
    }

    /// <summary>
    /// 把反序列化出来的枚举/数值夹回合法范围，防止存量配置把界面推进非法状态。
    /// <para>
    /// 存在的理由（2026-12-01）：`HudShiftHintStyle` 曾有一个 `Vtec = 1`，
    /// 后来被删掉 —— 但老用户磁盘上可能还写着 `"ShiftHintStyle": 1`。
    /// 如果不归一化，这个值会原样流进绘制与设置页，而设置页的映射是
    /// `== Rgb3 ? 1 : 0`，于是它**静默显示成「关闭」**、却仍然被当成一个非零枚举
    /// 传给下游。同一个值在不同地方给出不同解释，正是 AGENTS §8 里
    /// `HasLearnedCut` / `GetCutInfo` 那次事故的同款结构。
    /// </para>
    /// <para>
    /// 只处理**枚举越界**这种确定错的值，不碰用户真实的布局与数值设置 ——
    /// 布局数据是用户手调的，任何「纠正」都算改用户的东西。
    /// </para>
    /// <para>
    /// **公开出来是为了可测**（2026-12-01）：它原本是 private，而 <see cref="Load"/>
    /// 依赖 <c>Environment.ProcessPath</c> 定位配置文件、无法在测试里注入，
    /// 导致「归一化到底有没有生效」根本测不到 —— 实测把实现整个改坏（改成不生效），
    /// 自检照样全绿，那两条用例就是空断言。改成 public 才能直接钉住行为。
    /// </para>
    /// </summary>
    public static void Normalize(AppSettings settings)
    {
        // 已废弃的 1（原 Vtec）与任何未定义值统一归到 Off。
        if (settings.ShiftHintStyle is not (HudShiftHintStyle.Off or HudShiftHintStyle.Rgb3))
        {
            settings.ShiftHintStyle = HudShiftHintStyle.Off;
        }

        // 仪表样式越界（例如未来版本用了 9+ 又回退）一律回落经典，别让下拉框空着。
        if (!Enum.IsDefined(settings.InstrumentStyle))
        {
            settings.InstrumentStyle = HudInstrumentStyle.Classic;
        }

        // 宽高比索引越界会让 ActiveLayout 之外的代码取不到 Profile。
        settings.HudAspectRatio = Math.Clamp(settings.HudAspectRatio, 0, 5);
    }

    public static bool Save(AppSettings settings)
    {
        try
        {
            string path = GetConfigFilePath();
            string? directory = Path.GetDirectoryName(path);
            if (directory is not null)
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(settings, SerializerOptions);
            File.WriteAllText(path, json);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
