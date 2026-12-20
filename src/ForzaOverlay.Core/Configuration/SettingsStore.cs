using System.Text.Json;
using ForzaOverlay.Core.Logging;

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

    public static AppSettings Load(string? path = null)
    {
        path ??= GetConfigFilePath();
        try
        {
            if (!File.Exists(path))
            {
                return new AppSettings();
            }

            return LoadFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            Diagnostics.Write($"配置加载失败，将尝试备份恢复: {path}；{ex.Message}");
            string? corruptPath = AtomicFileWriter.BackupCorruptFile(path);
            if (corruptPath is not null)
            {
                Diagnostics.Write($"损坏配置已备份: {corruptPath}");
            }

            string backupPath = path + ".bak";
            if (!File.Exists(backupPath))
            {
                return new AppSettings();
            }

            try
            {
                AppSettings restored = LoadFile(backupPath);
                Diagnostics.Write($"配置已从备份恢复: {backupPath}");
                return restored;
            }
            catch (Exception backupException) when (backupException is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                string? corruptBackup = AtomicFileWriter.BackupCorruptFile(backupPath);
                Diagnostics.Write($"配置备份也无法读取，回落默认值: {backupPath}；{backupException.Message}"
                    + (corruptBackup is null ? string.Empty : $"；损坏备份已另存: {corruptBackup}"));
                return new AppSettings();
            }
        }
    }

    private static AppSettings LoadFile(string path)
    {
        string json = File.ReadAllText(path);
        AppSettings settings = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions) ?? new AppSettings();
        Normalize(settings);
        return settings;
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
    /// 显式 <c>null</c> 补默认值，枚举/数值越界夹回合法范围；不碰用户真实的布局与数值设置 ——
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
        // JSON 显式写 null 会绕过属性初始化器；归一化把整棵配置树补回默认值。
        // 反射遍历让以后新增的 Profile / 模块自动纳入，不必再补一长串判空。
        AppSettings defaults = new();
        foreach (System.Reflection.PropertyInfo property in typeof(AppSettings).GetProperties())
        {
            if (!property.CanWrite)
            {
                continue; // ActiveLayout 是只读投影，由下面的 Profile 归一自然得到正确值。
            }

            if (property.PropertyType == typeof(HudLayoutProfile))
            {
                RestoreProfileIfNull(property, settings, defaults);
            }
            else if (property.PropertyType == typeof(string))
            {
                property.SetValue(settings, (string?)property.GetValue(settings)
                    ?? (string?)property.GetValue(defaults));
            }
        }

        // 已废弃的 1（原 Vtec）与任何未定义值统一归到 Off。
        if (settings.ShiftHintStyle is not (HudShiftHintStyle.Off or HudShiftHintStyle.Rgb3))
        {
            settings.ShiftHintStyle = HudShiftHintStyle.Off;
        }

        // 按键可视化样式越界（含存量配置里的 0 / 1）统一归到霓虹。
        if (!Enum.IsDefined(settings.KeyVizStyle))
        {
            settings.KeyVizStyle = HudKeyVizStyle.Neon;
        }

        // 虚拟键码只接受 0~255；0 表示未绑定，越界会让按键读取查错键。
        settings.KeyVizUpKey = Math.Clamp(settings.KeyVizUpKey, 0, 255);
        settings.KeyVizDownKey = Math.Clamp(settings.KeyVizDownKey, 0, 255);

        // 仪表样式越界（含已废弃的 5 / 未来版本用了 9+ 又回退）一律回落经典，别让下拉框空着。
        if (!Enum.IsDefined(settings.InstrumentStyle))
        {
            settings.InstrumentStyle = HudInstrumentStyle.Classic;
        }

        // 宽高比索引越界会让 ActiveLayout 之外的代码取不到 Profile。
        settings.HudAspectRatio = Math.Clamp(settings.HudAspectRatio, 0, 5);

        // 代理前缀：null 走默认、空白表示「只用直连」、非 http(s) 回退默认（见 DownloadSource）。
        settings.UpdateProxyPrefix = Update.DownloadSource.NormalizeProxyPrefix(settings.UpdateProxyPrefix);
    }

    private static void RestoreProfileIfNull(
        System.Reflection.PropertyInfo property,
        AppSettings settings,
        AppSettings defaults)
    {
        var profile = (HudLayoutProfile?)property.GetValue(settings)
            ?? (HudLayoutProfile?)property.GetValue(defaults)
            ?? throw new InvalidOperationException($"默认配置缺少 {property.Name}");
        property.SetValue(settings, profile);

        // 即使 Profile 本身非 null，JSON 里的单个模块也可能显式写成 null；
        // 因此每个 Profile 都必须继续检查子模块，不能只在整份 Profile 缺失时处理。
        HudLayoutProfile defaultProfile = new();
        foreach (System.Reflection.PropertyInfo moduleProperty in typeof(HudLayoutProfile).GetProperties())
        {
            if (moduleProperty.PropertyType == typeof(HudModuleLayout))
            {
                RestoreModuleIfNull(moduleProperty, profile, defaultProfile);
            }
        }
    }

    private static void RestoreModuleIfNull(
        System.Reflection.PropertyInfo moduleProperty,
        HudLayoutProfile profile,
        HudLayoutProfile defaultProfile)
    {
        if (moduleProperty.GetValue(profile) is null)
        {
            moduleProperty.SetValue(profile, moduleProperty.GetValue(defaultProfile));
        }
    }

    public static bool Save(AppSettings settings, string? path = null)
    {
        try
        {
            path ??= GetConfigFilePath();
            string json = JsonSerializer.Serialize(settings, SerializerOptions);
            AtomicFileWriter.WriteAllText(path, json);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Diagnostics.Write("配置保存失败: " + ex.Message);
            return false;
        }
    }
}
