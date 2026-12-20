namespace ForzaOverlay.Tools.Selftest;

using System.Text.Json;
using ForzaOverlay.Core.Configuration;

/// <summary>
/// C2：老配置升级兼容性。
/// <para>
/// 用户 2026-12-01 提出的原话：「给老用户升级时的配置保留和新增的数据会不会影响他们使用，
/// 毕竟我们新增了一些东西。」这不是猜出来的担忧 —— 本程序每加一个仪表就往
/// <see cref="HudLayoutProfile"/> 里塞一个 `XxxLayout`，每加一个功能就往
/// <see cref="AppSettings"/> 里塞字段，而老用户的 <c>config.json</c> 里**一个都没有**。
/// </para>
/// <para>
/// 真正要钉的契约是：**少字段不炸、老值不丢、新字段拿默认**。
/// 这三条目前只靠「属性有初始化器」这个语言特性兜着 —— 哪天有人把某个属性改成
/// `public HudModuleLayout RingLayout { get; set; }`（去掉 `= XxxDefault()`），
/// 老配置加载后它就是 null，然后在绘制线程里 NullReferenceException，
/// 而编译器一个字都不会说。
/// </para>
/// <para>
/// 序列化口径必须与 <c>SettingsStore</c> 完全一致（同一套 <see cref="JsonSerializerOptions"/>），
/// 否则测的是另一条路径。
/// </para>
/// </summary>
internal static class ConfigCompatTests
{
    /// <summary>与 <c>SettingsStore.SerializerOptions</c> 保持一致的序列化口径。</summary>
    private static readonly JsonSerializerOptions StoreOptions = new() { WriteIndented = true };

    public static void RunAll()
    {
        Harness.Case("C2 配置：2026-11-30 老配置（17 字段无 Profile）加载不崩、老值保留", LegacyConfigLoadsWithoutLoss);
        Harness.Case("C2 配置：老配置缺的新字段全部拿到默认值", LegacyConfigFillsNewDefaults);
        Harness.Case("C2 配置：配置里缺 Profile / 子模块时不会出现 null", MissingProfilesNeverNull);
        Harness.Case("C2 配置：坏 JSON 抛出由 SettingsStore 捕获", BrokenJsonFallsBack);
        Harness.Case("C2 配置：json 字面量 null 时靠 ?? 兜底成新对象", NullLiteralFallsBack);
        Harness.Case("C2 配置：空 json 对象不崩、全部走默认", EmptyObjectFillsDefaults);
        Harness.Case("C2 配置：未知字段（未来版本回退）不崩", UnknownFieldsIgnored);
        Harness.Case("C2 配置：废弃的 ShiftHintStyle=1(Vtec) 归一成 Off", LegacyVtecNormalized);
        Harness.Case("C2 配置：越界的 InstrumentStyle / HudAspectRatio 被夹回", OutOfRangeEnumsClamped);
        Harness.Case("C2 配置：显式 null 的字符串 / Profile / 子模块归一为默认值", ExplicitNullsNormalized);
        Harness.Case("C2 配置：原子写保留旧文件与 .bak，目标不存在也可写", AtomicWritePreservesPrevious);
        Harness.Case("C2 配置：原子替换失败不损坏旧文件且返回 false", AtomicWriteFailureKeepsOldFile);
        Harness.Case("C2 配置：坏 JSON 留档并优先回落 .bak", BrokenJsonRestoresBackup);
    }

    private static string CreateTestDirectory()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "work", "config-compat", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>
    /// 真实老配置原文。取自 2026-11-30 实机跑出来的 <c>config.json</c>（472 字节）。
    /// <para>
    /// ⚠️ **不要凭记忆手写「旧格式」**：这条 json 是从真实运行目录复制来的，
    /// 字段集合代表那一刻的线上形态。手写的版本会漏掉当时真实存在的字段组合。
    /// 这里面刻意没有 `Profile16By9` 等六个 Profile —— 那是更早版本才有的形态，
    /// 正好覆盖「整个 Profile 都缺失」这一档。
    /// </para>
    /// </summary>
    private const string LegacyConfigJson = """
    {
      "TelemetryIp": "127.0.0.1",
      "TelemetryPort": 23333,
      "HotkeyText": "F3",
      "ShowPerformancePanel": true,
      "InstrumentStyle": 4,
      "EnableRedlineCalibration": true,
      "ShiftHintStyle": 0,
      "ShowTirePanel": true,
      "ShowPerfPanel": false,
      "PerfLogEnabled": true,
      "EnableOverspeedSound": false,
      "BasicPanelBackgroundOpacity": 30,
      "HudRefreshRate": 0,
      "AlwaysShowHud": true,
      "HudAspectRatio": 0,
      "CustomAspectWidth": 3440,
      "CustomAspectHeight": 1440
    }
    """;

    private static AppSettings LoadLegacy()
    {
        // 用 `?? throw` 而不是 `if (x is null) throw` + 返回：
        // 后者编译器**仍认为返回值的变量可能为 null**（实测 CS8602 会留在所有解引用处）；
        // `?? throw` 是流分析的显式收窄点，收窄后下游 `s.Xxx` 一律不再告警。
        // 注意这**不是**为了消警告而消警告 —— 这里的 null 确实应该让用例失败而不是继续跑。
        return JsonSerializer.Deserialize<AppSettings>(LegacyConfigJson, StoreOptions)
            ?? throw new InvalidOperationException("老配置反序列化成了 null");
    }

    /// <summary>反序列化并强制非 null；null 视为用例失败而不是静默继续。</summary>
    private static AppSettings DeserializeOrThrow(string json)
    {
        return JsonSerializer.Deserialize<AppSettings>(json, StoreOptions)
            ?? throw new InvalidOperationException("配置反序列化成了 null：" + json);
    }

    /// <summary>
    /// 老用户升级后**最核心的诉求**：他原来设的东西不许变。
    /// <para>
    /// 这里钉的是「用户能感知的配置」—— 选中的仪表、端口、热键、性能日志开关。
    /// 只要有一条漂了，用户升级完就会觉得「我的设置被重置了」。
    /// </para>
    /// </summary>
    private static void LegacyConfigLoadsWithoutLoss()
    {
        AppSettings s = LoadLegacy();

        Harness.Equal("选中的仪表（4 = 咬地鲨）", (int)s.InstrumentStyle, (int)HudInstrumentStyle.Altezza);
        Harness.Equal("遥测端口", s.TelemetryPort, 23333);
        Harness.True("热键", s.HotkeyText == "F3");
        Harness.True("红区校正开关", s.EnableRedlineCalibration);
        Harness.True("轮胎面板开关", s.ShowTirePanel);
        Harness.False("性能面板开关", s.ShowPerfPanel);
        Harness.True("性能日志开关", s.PerfLogEnabled);
        Harness.False("超速提示音开关", s.EnableOverspeedSound);
        Harness.Equal("面板底色不透明度", s.BasicPanelBackgroundOpacity, 30);
        Harness.True("常驻显示", s.AlwaysShowHud);
        Harness.Equal("宽高比索引", s.HudAspectRatio, 0);
        Harness.Equal("自定义宽", s.CustomAspectWidth, 3440);
        Harness.Equal("自定义高", s.CustomAspectHeight, 1440);
    }

    /// <summary>
    /// 老配置里**没有**的字段，必须拿到代码里声明的默认值。
    /// <para>
    /// 这份 json 缺 `OverspeedSpeedKmh` / `OverspeedSoundCount` / `OverspeedSoundPath` 等
    /// 后来才加的超速音字段。缺了它们如果拿到 0 而不是 200，用户升级后满速就一直响。
    /// </para>
    /// </summary>
    private static void LegacyConfigFillsNewDefaults()
    {
        AppSettings s = LoadLegacy();
        AppSettings fresh = new();

        Harness.Equal("超速阈值应取默认 200", s.OverspeedSpeedKmh, fresh.OverspeedSpeedKmh);
        Harness.Equal("提示音次数应取默认", s.OverspeedSoundCount, fresh.OverspeedSoundCount);
        Harness.Equal("提示音延迟应取默认", s.OverspeedSoundDelayMs, fresh.OverspeedSoundDelayMs);
        Harness.Equal("提示音音量应取默认", s.OverspeedSoundVolume, fresh.OverspeedSoundVolume);
        Harness.True("提示音路径应取默认", s.OverspeedSoundPath == fresh.OverspeedSoundPath);

        // 六个 Profile 在老配置里完全缺席，必须全部等于默认布局。
        // ⚠️ 判空断言一律放到**解引用之后**：`Harness.True(..., s.Profile16By9 is not null)`
        //    会让编译器记住「这里可能为 null」，从而给后面 `s.Profile16By9.X` 报 CS8602。
        //    Harness.True 为假时只记一条失败、并不会中止用例，所以流分析不认为它收窄了类型。
        HudModuleLayout expect = HudLayoutDefaults.TokyoNeonDefault();
        HudModuleLayout actual = s.Profile16By9.TokyoNeonLayout;
        HudModuleLayout ring = s.Profile16By9.RingLayout;
        HudModuleLayout drift = s.Profile16By9.DriftChainLayout;

        Harness.Equal("新增 TokyoNeonLayout.X 应是默认值", actual.X, expect.X);
        Harness.Equal("新增 TokyoNeonLayout.Y 应是默认值", actual.Y, expect.Y);
        Harness.Equal("新增 TokyoNeonLayout.WR 应是默认值", actual.WidthRatio, expect.WidthRatio);

        HudModuleLayout expectRing = HudLayoutDefaults.RingDefault();
        Harness.Equal("新增 RingLayout.X 应是默认值", ring.X, expectRing.X);

        HudModuleLayout expectDrift = HudLayoutDefaults.DriftChainDefault();
        Harness.Equal("新增 DriftChainLayout.X 应是默认值", drift.X, expectDrift.X);

        Harness.True("Profile16By9 不应为 null", s.Profile16By9 is not null);
        Harness.True("Profile16By10 不应为 null", s.Profile16By10 is not null);
        Harness.True("Profile21By9 不应为 null", s.Profile21By9 is not null);
        Harness.True("Profile32By9 不应为 null", s.Profile32By9 is not null);
        Harness.True("Profile48By9 不应为 null", s.Profile48By9 is not null);
        Harness.True("ProfileCustom 不应为 null", s.ProfileCustom is not null);
    }

    /// <summary>
    /// **每个 Profile 下的每个模块都不能是 null**。
    /// <para>
    /// 这是最容易漏、后果最严重的一条：这些模块在渲染线程里被直接读 `.X`，
    /// 一旦为 null 就是 NullReferenceException，而且只在「老用户 + 刚好切到那个宽高比」时炸，
    /// 本地开发环境（配置文件是新的）永远复现不出来。
    /// </para>
    /// <para>
    /// 遍历用反射而不是手点：将来新增模块时**自动纳入**，不用记得回来补一条断言。
    /// </para>
    /// </summary>
    private static void MissingProfilesNeverNull()
    {
        AppSettings s = LoadLegacy();

        List<string> broken = [];
        foreach (System.Reflection.PropertyInfo profileProp in typeof(AppSettings).GetProperties())
        {
            if (profileProp.PropertyType != typeof(HudLayoutProfile))
            {
                continue;
            }

            object? profile = profileProp.GetValue(s);
            if (profile is null)
            {
                broken.Add($"{profileProp.Name} 为 null");
                continue;
            }

            foreach (System.Reflection.PropertyInfo moduleProp in typeof(HudLayoutProfile).GetProperties())
            {
                if (moduleProp.PropertyType != typeof(HudModuleLayout))
                {
                    continue;
                }

                if (moduleProp.GetValue(profile) is null)
                {
                    broken.Add($"{profileProp.Name}.{moduleProp.Name} 为 null");
                }
            }
        }

        Harness.True(
            broken.Count == 0 ? "所有 Profile 与模块均非 null" : "发现了 null：" + string.Join("；", broken),
            broken.Count == 0);
    }

    /// <summary>
    /// 配置文件损坏时（用户手改坏、断电写一半）必须回落全新默认，而不是崩在启动路径。
    /// <para>
    /// <c>SettingsStore.Load()</c> 的 catch 目前吞掉所有异常 —— 这条用例就是钉住
    /// 「吞掉之后确实给出了可用的对象」。注意 <c>JsonSerializer</c> 对**语法错误**抛异常，
    /// 对**未知字段**不抛，两者行为不同，下面分别测。
    /// </para>
    /// </summary>
    private static void BrokenJsonFallsBack()
    {
        // 语法错误 → 反序列化抛 JsonException → SettingsStore 的 catch 会接住
        bool threw = false;
        try
        {
            _ = JsonSerializer.Deserialize<AppSettings>("{ 这不是合法 json ", StoreOptions);
        }
        catch (JsonException)
        {
            threw = true;
        }

        Harness.True("语法错误的 json 应抛 JsonException（由 SettingsStore 捕获后回落默认）", threw);
    }

    /// <summary>
    /// json 字面量是 <c>null</c> 时，<c>JsonSerializer</c> **不抛异常**、直接返回 null。
    /// <para>
    /// 这条和上一条是两种不同的坑：上一条靠 <c>SettingsStore</c> 的 catch 兜，
    /// 这一条靠 <c>Deserialize(...) ?? new AppSettings()</c> 的 `??` 兜。
    /// 如果有人把那个 `??` 删掉（看着像多余的），配置内容是 `null` 的用户启动就崩。
    /// 所以这里直接断言「返回 null」，把 `??` 的必要性钉死。
    /// </para>
    /// </summary>
    private static void NullLiteralFallsBack()
    {
        AppSettings? s = JsonSerializer.Deserialize<AppSettings>("null", StoreOptions);
        Harness.True("字面量 null 应反序列化成 null（这正是 SettingsStore 里 ?? 的用处）", s is null);

        // 复刻 SettingsStore.Load() 的兜底写法，确认它给出的对象可用。
        // 同样不要加 `Harness.True(..., loaded is not null)` 再解引用，原因见上面那条注释。
        AppSettings loaded = s ?? new AppSettings();
        Harness.Equal("?? 之后端口取默认", loaded.TelemetryPort, 23333);
        Harness.True("?? 之后 Profile16By9 不应为 null", loaded.Profile16By9 is not null);
    }

    /// <summary>
    /// 完全空的对象 `{}` —— 用户/脚本清空过配置时可能长这样。
    /// 每个字段都必须走默认值，不能出现 null 字符串。
    /// </summary>
    private static void EmptyObjectFillsDefaults()
    {
        AppSettings s = DeserializeOrThrow("{}");
        AppSettings fresh = new();

        // 顺序有讲究：先做**解引用**的断言，再把「不为 null」的断言放到最后。
        // 反过来写会让编译器认为 s 可能为 null，从而给下面每一行都报 CS8602（实测踩过）。
        Harness.Equal("端口取默认", s.TelemetryPort, fresh.TelemetryPort);
        Harness.Equal("仪表取默认", (int)s.InstrumentStyle, (int)fresh.InstrumentStyle);
        Harness.True("TelemetryIp 不应为 null", s.TelemetryIp is not null);
        Harness.True("HotkeyText 不应为 null", s.HotkeyText is not null);
        Harness.True("OverspeedSoundPath 不应为 null", s.OverspeedSoundPath is not null);
        Harness.True("Profile16By9 不应为 null", s.Profile16By9 is not null);
    }

    /// <summary>
    /// 未来版本写进去、当前版本不认识的字段，读取时必须**忽略而不报错**。
    /// <para>
    /// 场景：用户先用新版跑过（配置里多了新字段），又回退到旧版。
    /// <c>System.Text.Json</c> 默认忽略未知字段，这条把这个默认行为钉住 ——
    /// 哪天有人给 <see cref="JsonSerializerOptions"/> 加上
    /// <c>UnmappedMemberHandling = Disallow</c>，回退场景会直接崩。
    /// </para>
    /// </summary>
    private static void UnknownFieldsIgnored()
    {
        const string json = """
        { "TelemetryPort": 30000, "SomeFutureField": 123, "AnotherNewOne": "x" }
        """;

        AppSettings s = DeserializeOrThrow(json);
        Harness.Equal("已知字段照常读取", s.TelemetryPort, 30000);
        Harness.True("未知字段不应导致反序列化失败", s is not null);
    }

    /// <summary>
    /// **废弃枚举值的迁移**：老用户配置里可能写着 `"ShiftHintStyle": 1`（原 `Vtec`）。
    /// <para>
    /// 该枚举值 2026-12-01 已删除（下拉里从来没有它的位置，全项目也无绘制引用）。
    /// 但磁盘上的 1 不会自己消失 —— 必须由 <see cref="SettingsStore.Normalize"/> 归一成 `Off`。
    /// </para>
    /// <para>
    /// ⚠️ **第一版这里是空断言**：当时 `Normalize` 是 private、`Load()` 又依赖
    /// `Environment.ProcessPath` 无法注入，用例只能断言「1 不是已定义枚举值」，
    /// 把 `Normalize` 的实现整个改坏（改成不生效）照样全绿。现在 `Normalize` 已公开，
    /// 直接调它、直接验结果。
    /// </para>
    /// </summary>
    private static void LegacyVtecNormalized()
    {
        // 1 已不是任何样式的合法值。
        Harness.False("1 不应再是已定义的 ShiftHintStyle", Enum.IsDefined(typeof(HudShiftHintStyle), 1));
        Harness.Equal("Rgb3 的值必须保持 2", (int)HudShiftHintStyle.Rgb3, 2);
        Harness.Equal("Off 的值必须保持 0", (int)HudShiftHintStyle.Off, 0);

        // 反序列化一个写着 1 的老配置：JsonSerializer 会原样给出 1（枚举允许未定义值）。
        const string json = """{ "ShiftHintStyle": 1 }""";
        AppSettings raw = DeserializeOrThrow(json);
        Harness.Equal("反序列化后仍是 1（未定义枚举值会被原样接受）", (int)raw.ShiftHintStyle, 1);

        // 关键断言：归一化之后必须变成 Off。
        SettingsStore.Normalize(raw);
        Harness.Equal("Normalize 后应归一到 Off", (int)raw.ShiftHintStyle, (int)HudShiftHintStyle.Off);

        // 合法的 Rgb3 不能被误伤。
        var keep = new AppSettings { ShiftHintStyle = HudShiftHintStyle.Rgb3 };
        SettingsStore.Normalize(keep);
        Harness.Equal("Rgb3 是合法值，Normalize 不应改动它", (int)keep.ShiftHintStyle, (int)HudShiftHintStyle.Rgb3);
    }

    /// <summary>
    /// 越界的枚举与数值必须被夹回合法范围。
    /// <para>
    /// 场景：用户先用新版本跑（`InstrumentStyle = 99`），再回退到不认识 99 的旧版本。
    /// 若不夹回，设置页下拉框会没有选中项，布局也会取错 Profile。
    /// </para>
    /// <para>
    /// ⚠️ 与上一条同样的问题：第一版只断言「99 不是合法枚举值」，没有真的调用
    /// <see cref="SettingsStore.Normalize"/>，变异存活。
    /// </para>
    /// </summary>
    private static void OutOfRangeEnumsClamped()
    {
        const string json = """
        { "InstrumentStyle": 99, "HudAspectRatio": 42 }
        """;

        AppSettings raw = DeserializeOrThrow(json);

        // 反序列化本身不报错，越界值原样进来 —— 所以 Normalize 必须存在。
        Harness.Equal("越界的 InstrumentStyle 反序列化后是 99", (int)raw.InstrumentStyle, 99);
        Harness.Equal("越界的 HudAspectRatio 反序列化后是 42", raw.HudAspectRatio, 42);

        SettingsStore.Normalize(raw);
        Harness.Equal("越界仪表样式应回落经典", (int)raw.InstrumentStyle, (int)HudInstrumentStyle.Classic);
        Harness.Equal("越界宽高比应夹到 5（自定义）", raw.HudAspectRatio, 5);

        // 5 原为 ES，2026-12-20 随样式移除；老配置里的 5 必须回落经典，不能流进界面或绘制。
        var deprecated = new AppSettings { InstrumentStyle = (HudInstrumentStyle)5 };
        SettingsStore.Normalize(deprecated);
        Harness.Equal("已废弃的 5（原 ES）应回落经典", (int)deprecated.InstrumentStyle, (int)HudInstrumentStyle.Classic);

        // 合法值不能被误伤 —— 否则就是「为了消警告把功能改坏」。
        var keep = new AppSettings { InstrumentStyle = HudInstrumentStyle.TokyoNeon, HudAspectRatio = 3 };
        SettingsStore.Normalize(keep);
        Harness.Equal("东京霓虹是合法样式，不应被改", (int)keep.InstrumentStyle, (int)HudInstrumentStyle.TokyoNeon);
        Harness.Equal("合法宽高比 3 不应被改", keep.HudAspectRatio, 3);

        // 负数也要夹回下界。
        var neg = new AppSettings { HudAspectRatio = -7 };
        SettingsStore.Normalize(neg);
        Harness.Equal("负的宽高比应夹到 0", neg.HudAspectRatio, 0);
    }

    private static void ExplicitNullsNormalized()
    {
        const string json = """
        {
          "TelemetryIp": null,
          "HotkeyText": null,
          "OverspeedSoundPath": null,
          "Profile16By9": null,
          "Profile16By10": {
            "RingLayout": null,
            "PerformanceLayout": { "X": 123.5 }
          },
          "ProfileCustom": { "RingLayout": null }
        }
        """;

        AppSettings settings = DeserializeOrThrow(json);
        SettingsStore.Normalize(settings);
        AppSettings defaults = new();

        Harness.True("显式 null 的 TelemetryIp 应取默认", settings.TelemetryIp == defaults.TelemetryIp);
        Harness.True("显式 null 的 HotkeyText 应取默认", settings.HotkeyText == defaults.HotkeyText);
        Harness.True("显式 null 的提示音路径应取默认", settings.OverspeedSoundPath == defaults.OverspeedSoundPath);
        HudLayoutProfile profile = settings.Profile16By9
            ?? throw new InvalidOperationException("Profile16By9 未归一");
        Harness.True("整份 Profile 为 null 时全部子模块应补齐", AllModulesNonNull(profile));

        HudLayoutProfile partial = settings.Profile16By10
            ?? throw new InvalidOperationException("Profile16By10 未归一");
        HudModuleLayout ring = partial.RingLayout
            ?? throw new InvalidOperationException("RingLayout 未归一");
        HudModuleLayout performance = partial.PerformanceLayout
            ?? throw new InvalidOperationException("PerformanceLayout 缺失");
        HudModuleLayout defaultsRing = defaults.Profile16By10.RingLayout;
        Harness.Equal("单个子模块为 null 应取该模块默认 X", ring.X, defaultsRing.X);
        Harness.Equal("单个子模块为 null 应取该模块默认 Y", ring.Y, defaultsRing.Y);
        Harness.Equal("单个子模块为 null 应取该模块默认 WR", ring.WidthRatio, defaultsRing.WidthRatio);
        Harness.Equal("非 null 子模块的用户坐标不能被默认值覆盖", performance.X, 123.5);
        Harness.True("部分子模块为 null 时其它模块也应补齐", AllModulesNonNull(partial));
        Harness.True("自定义比例的显式 null 子模块也应归一", AllModulesNonNull(
            settings.ProfileCustom ?? throw new InvalidOperationException("ProfileCustom 未归一")));

        // 同一份显式 null JSON 走真实 LoadFile 路径，保证不是只在测试里手工补默认。
        string directory = CreateTestDirectory();
        string path = Path.Combine(directory, "config.json");
        File.WriteAllText(path, json);
        AppSettings loaded = SettingsStore.Load(path);
        Harness.True("真实加载路径也应把显式 null 字符串归一", loaded.TelemetryIp == defaults.TelemetryIp);
        Harness.True("真实加载路径也应把显式 null Profile 归一", AllModulesNonNull(
            loaded.Profile16By9 ?? throw new InvalidOperationException("Load 后 Profile16By9 仍为 null")));
    }

    private static bool AllModulesNonNull(HudLayoutProfile profile)
    {
        foreach (System.Reflection.PropertyInfo property in typeof(HudLayoutProfile).GetProperties())
        {
            if (property.PropertyType == typeof(HudModuleLayout) && property.GetValue(profile) is null)
            {
                return false;
            }
        }

        return true;
    }

    private static void AtomicWritePreservesPrevious()
    {
        string directory = CreateTestDirectory();
        string path = Path.Combine(directory, "config.json");

        Harness.True("目标不存在时首次保存应成功", SettingsStore.Save(
            new AppSettings { TelemetryPort = 30001 }, path));
        Harness.Equal("首次保存内容应落盘", ReadPort(path), 30001);
        Harness.True("首次保存不需要 .bak", !File.Exists(path + ".bak"));
        Harness.True("首次保存不留下临时文件", Directory.GetFiles(directory, "*.tmp").Length == 0);

        Harness.True("覆盖已有配置应成功", SettingsStore.Save(
            new AppSettings { TelemetryPort = 30002 }, path));
        Harness.Equal("覆盖后应读到新内容", ReadPort(path), 30002);
        Harness.True("覆盖后应保留 .bak", File.Exists(path + ".bak"));
        Harness.Equal(".bak 应保留上一版端口", ReadPort(path + ".bak"), 30001);
        Harness.True("覆盖后不留下临时文件", Directory.GetFiles(directory, "*.tmp").Length == 0);
    }

    private static void AtomicWriteFailureKeepsOldFile()
    {
        string directory = CreateTestDirectory();
        string path = Path.Combine(directory, "config.json");
        File.WriteAllText(path, """{ "TelemetryPort": 30003 }""");

        // 用同名目录占住目标，让 File.Replace 在替换阶段失败（临时文件写入本身成功）。
        string blockedPath = Path.Combine(directory, "blocked.json");
        Directory.CreateDirectory(blockedPath);
        Harness.False("替换失败时 Save 应返回 false", SettingsStore.Save(
            new AppSettings { TelemetryPort = 30004 }, blockedPath));

        // 对真实旧文件制造替换失败：把 .bak 占成目录，File.Replace 无法生成备份。
        string backupBlockedPath = Path.Combine(directory, "backup-blocked.json");
        File.WriteAllText(backupBlockedPath, """{ "TelemetryPort": 30005 }""");
        Directory.CreateDirectory(backupBlockedPath + ".bak");
        Harness.False(".bak 无法创建时 Save 应返回 false", SettingsStore.Save(
            new AppSettings { TelemetryPort = 30006 }, backupBlockedPath));
        Harness.Equal("替换失败不能截断旧文件", ReadPort(backupBlockedPath), 30005);
        Harness.True("替换失败后旧文件仍在", File.Exists(backupBlockedPath));
        Harness.True("替换失败不留下临时文件", Directory.GetFiles(directory, "*.tmp").Length == 0);
    }

    private static void BrokenJsonRestoresBackup()
    {
        string directory = CreateTestDirectory();
        string path = Path.Combine(directory, "config.json");
        File.WriteAllText(path, "{ 坏 JSON ");
        File.WriteAllText(path + ".bak", """{ "TelemetryPort": 30007, "HotkeyText": "F7" }""");

        AppSettings restored = SettingsStore.Load(path);
        Harness.Equal("坏 JSON 应优先从 .bak 恢复端口", restored.TelemetryPort, 30007);
        Harness.True("坏 JSON 应优先从 .bak 恢复热键", restored.HotkeyText == "F7");
        string[] corruptFiles = Directory.GetFiles(directory, "config.json.corrupt-*");
        Harness.True("坏 JSON 应留档为 .corrupt-时间戳", corruptFiles.Length == 1);
        Harness.True("坏 JSON 留档应保留原始损坏内容", corruptFiles.Length == 1
            && File.ReadAllText(corruptFiles[0]) == "{ 坏 JSON ");

        string noBackup = Path.Combine(directory, "no-backup.json");
        File.WriteAllText(noBackup, "{ 另一个坏 JSON ");
        AppSettings fallback = SettingsStore.Load(noBackup);
        AppSettings defaults = new();
        Harness.Equal("无可用 .bak 时坏 JSON 回落默认端口", fallback.TelemetryPort, defaults.TelemetryPort);
        Harness.True("无可用 .bak 时仍应留档坏文件", Directory.GetFiles(directory, "no-backup.json.corrupt-*").Length == 1);
    }

    private static int ReadPort(string path)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("TelemetryPort").GetInt32();
    }
}
