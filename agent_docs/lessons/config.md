# 配置与迁移教训

> 触发场景：改 `src/ForzaOverlay.Core/Configuration/**`、新增设置项或枚举值、
> 处理老用户配置升级与迁移。单测在 `tools/selftest/ConfigCompatTests.cs`。

## HudShiftHintStyle 的 Vtec=1 已删除，不要重新占用 1

- 触发：新增换挡提示样式
- 错误做法：从 1 开始编号，或把废弃的 1 分配给新样式
- 正确做法：新增样式**从 3 起编号**，并在设置下拉同步加项
- 验证：`Vtec = 1` 在下拉里从来没有对应项（只有「关闭」/「4灯提示」，映射 `== Rgb3 ? 1 : 0`），全项目无绘制引用，实测存量 47 份 config 里一个 1 都没有。老用户磁盘上若写着 `"ShiftHintStyle": 1`，新样式定义成 1 会让那些用户**静默变成新样式**
- 状态：automated
- 最后复核：2026-12-01

## SettingsStore.Normalize 负责配置归一，且必须是 public

- 触发：改配置加载、新增枚举值
- 错误做法：把 `Normalize` 设成 private（`Load()` 依赖 `Environment.ProcessPath`，测试无法注入 → 完全测不到）
- 正确做法：保持 public，并覆盖 `ShiftHintStyle`（废弃值归 `Off`）、`InstrumentStyle`（越界回落经典）、`HudAspectRatio`（`Clamp(0,5)`）
- 验证：实测把实现改坏、用例照样全绿，正是因为当时它不可注入。改成 public 后变异 4/4 全抓
- 状态：automated
- 最后复核：2026-12-01

## 老配置升级不崩，靠的是属性初始化器

- 触发：往 `AppSettings` / `HudLayoutProfile` 加字段
- 错误做法：声明成 `public HudModuleLayout XxxLayout { get; set; }`（去掉 `= XxxDefault()`）
- 正确做法：每个新增属性都必须带默认值初始化器
- 验证：老用户加载后该字段就是 null，然后在**渲染线程**崩，编译器一个字都不会说。实测 2026-11-30 的真实旧配置（17 字段、连 `Profile16By9` 都没有）加载后六个 Profile 与 12 个子模块均非 null。`tools/selftest` 的配置兼容那组用**反射遍历**钉住，新增模块自动纳入
- 状态：automated
- 最后复核：2026-12-01
