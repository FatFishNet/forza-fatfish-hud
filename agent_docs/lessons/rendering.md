# 渲染与绘制教训（HUD）

> 触发场景：改 `src/ForzaOverlay.App/Rendering/**`、新增仪表场景、调任何 Direct2D 绘制。
> 上游规格见 `docs/HUD模块开发说明.md`；工具用法见 `tools/README.md`。

## Rect 是 (x,y,w,h)，RawRectF 才是 (l,t,r,b)

- 触发：在 `FillRect` / `DrawRect` 里构造矩形参数
- 错误做法：`FillRect(x, y, w, h)` 里传 `new Vortice.Mathematics.Rect(x, y, x + w, y + h)`，把右下角坐标当宽高
- 正确做法：填充一律用 `RawRectF(left, top, right, bottom)`（`using Vortice;`，**不是** `Vortice.Mathematics`）；`DrawText` 那边用的才是 `Rect(x, y, w, h)`，两者别混
- 验证：真机 `tools/verify` 截图；错写时表现为「表盘下方拖出半透明矩形直延伸到屏幕底边」，`snapshot` 因画布小反而看不出
- 状态：active
- 最后复核：2026-12-01

## PushLayer + GeometricMask 会让整层画不出来

- 触发：想把绘制裁进圆形区域内
- 错误做法：用 `PushLayer` + `GeometricMask` 裁圆
- 正确做法：逐元素算边界 —— 圆形用 `FillEllipse`（天然是圆的），矩形按「该列/该行在圆内的弦长」逐列/逐行收窄（范例：`TokyoNeonScene.DrawBackdrop`）
- 验证：出图非全透明。实测诊断日志确认 `FillEllipse` 执行了、画刷 alpha=1、颜色正确，出图却全是 alpha=0
- 状态：active
- 最后复核：2026-12-01

## D2D 径向渐变没有内半径参数

- 触发：照抄 HTML 原型 `createRadialGradient(x, y, r0, x, y, r1)` 做径向渐变
- 错误做法：把原型 Center 位置直接搬过来（离盘心 124px），并把色标 alpha 当成亮度调节旋钮
- 正确做法：`RadialGradientBrushProperties` 的**内半径恒为 0**，Center 必须放到渐变亮区能覆盖主体的位置（东京霓虹改用 `Cy + DialR×0.28`、半径 `DialR×1.15`）
- 验证：量盘面亮度。照抄时盘心落在渐变 0.81 处≈透明，且改 alpha 几乎无效（0.375→0.62 只涨 9）
- 状态：active
- 最后复核：2026-12-01

## D2D 画刷与几何缓存禁用 using

- 触发：拿到 `GetBrush(target)` / `GetGeometry(target)` 这类缓存对象
- 错误做法：用 `using` 包住
- 正确做法：直接返回、不包 `using`；缓存在帧末统一释放
- 验证：编译不报错，但**下一帧崩**
- 状态：active
- 最后复核：2026-12-01

## 每帧新建原生几何会抬高工作集

- 触发：逐帧创建 `PathGeometry` 等 D2D COM 对象
- 错误做法：每帧建-销，认为「句柄不涨就是没泄漏」
- 正确做法：把稳定段按角度缓存几何（范例 `ShiftTreePanel._arcCache`），只现建真正随数值变化的那段
- 验证：`tools/verify` 长跑看工作集是否抬到一档就不回落；逐帧建-销不算泄漏但会让分配器碎片化
- 状态：active
- 最后复核：2026-12-01

## 判 COM 包装对象身份要比 NativePointer

- 触发：缓存里判断「工厂/对象换没换」
- 错误做法：用 `ReferenceEquals`
- 正确做法：比 `NativePointer`（`GetHashCode` 也相同）。`target.Factory` 每次访问都新建包装实例，引用必然不同
- 验证：拿引用判断会导致缓存每帧被清空重建，性能零改善；对比改动前后帧耗时
- 状态：active
- 最后复核：2026-12-01

## 角度制两套勿混

- 触发：写指针角度、刻度角度、圆弧起止角
- 错误做法：混用两套约定
- 正确做法：咬地鲨 / ES / 极简弧环 / 漂移锁链用 `cos/sin`（0°=正右）；仿NFS19 / SHIFT TREE 用 `sin/-cos`（0°=正上）。沿弧排文字、字顶朝圆心用 `θ = a − 90°`
- 验证：出图看指针整体朝向；混用时**编译零错误**，只有比对图能发现
- 状态：active
- 最后复核：2026-12-01

## Matrix3x2 行向量约定：A * B = 先 A 后 B

- 触发：绕某点旋转
- 错误做法：写成 `R * T(-P) * T(+P)` 或漏掉平移
- 正确做法：`T(-P) * R * T(+P)`
- 验证：写反会把对象甩出画布；ES 指针曾整根消失，扫描才发现 0 像素
- 状态：active
- 最后复核：2026-12-01

## 缩放系数与画布坐标分开算

- 触发：从原型（HTML/SVG）搬到 D2D
- 错误做法：把圆心也乘缩放系数，或凭肉眼判断缩放是否对
- 正确做法：半径/字号乘系数，**圆心不乘**。ES 真实系数 0.47（`.wrap` 只占 94%），圆心写死 `BaseWidth * 0.5`
- 验证：量**非透明像素包围盒中心与外径**，不要靠肉眼
- 状态：active
- 最后复核：2026-12-01

## HTML 原型必须渲染出来比对，不能只读源码推算

- 触发：拿到新设计稿
- 错误做法：只读 HTML/JS 源码推算几何
- 正确做法：`python tools/render.py --shot` 出图，再用 `neon_probe.py` 等反向量图
- 验证：出图后与实现图同尺寸叠加比对
- 状态：active
- 最后复核：2026-12-01

## 原型写死值是配它那份固定量程的，别当常量搬

- 触发：从原型搬刻度数、标签数、分段数、红区位置
- 错误做法：直接写死原型里的数字
- 正确做法：量程自适应后，所有量程派生的数量都要按实际量程现算
- 验证：换 `--max-rpm` 出图，看刻度/标签是否跟着变
- 状态：active
- 最后复核：2026-12-02

> **同一类错误已经犯过四次**（2026-12-02 一天之内前三次）：
> ① Rally King / 东京霓虹刻度数字写死 `0..9`（配原型死量程 9000，量程自适应后 10000 的表底只标到 9）；
> ② 大刻度写死 18 格（数字变成 11 个后大刻度仍 10 个，**逐级错开**，表现为「刻度和数字有点歪」）；
> ③ 分段环红段起点写死 `i >= 23`（= 82.14%，而学习红区实际在 85.5%，
> 表现为「Rally King 红区比其他带刻度的仪表提前点亮」，早约 340 转）；
> ④ **峠道 JDM 的 `TickCount = 18` 漏改**（②修了 Rally King / 东京霓虹，却漏了这一款；
> 用户实机截图报「数字和刻度对不上」）。**修 A 款时必须扫全部 Scene**：
> `Get-ChildItem src\ForzaOverlay.App\Rendering\*Scene.cs | Select-String 'TickCount\s*=|tickCount\s*=|SegmentCount\s*='`。
>
> **共同特征**：原型是**死量程 + 死红区**，搬到自适应实现后，凡是「由量程或红区派生的数量/位置」都不能留原型常量。
> 排查手法：搜 `private const int` / `private const float`，逐个问「这个值是不是该由量程/红区现算」。
>
> **红区类**（③）的正确写法是**段内精确分色**，不是取整到段边界 ——
> 见 `RallyKingScene.DrawSegmentRing`：算出红区起点角度 `redAngle`，
> 每段被点亮的部分用 `Math.Min(aEnd, redAngle)` / `Math.Max(a0, redAngle)` 劈成两截。
> 取整会让红区**晚**最多一整个段粒度（Rally King 是 357 转），比早亮更难察觉。
>
> **刻度类**（①②④）的正确写法是**与数字同源**：
> `int top = Math.Max(1, (int)Math.Round(spanRpm / 1000f)); int steps = top * TickMajorEvery;`
> 两边都从 `spanRpm` 现算，绝不各写各的常量。验证靠像素测量：
> 21 格应产出 11 个大刻度，且每个数字的角度与最近大刻度偏差 < 2.5°（实测 ≤0.15°）。

## SVG 转 D2D 的文字补偿

- 触发：从 SVG 搬文字（字号、居中、字间距）
- 错误做法：直接照抄字号与坐标
- 正确做法：`SetCharacterSpacing` 单位与文档不符（咬地鲨 22 号字实测 1 单位≈0.844px，随字号变，改字号要重标）；SVG 的 `y` 是基线而 `CenteredText` 按行高居中，差约半个行高（见 `TachoUnitBaselineFix`）；走旋转矩阵的 `DrawDialText` 不偏
- 验证：叠加比对基线位置
- 状态：active
- 最后复核：2026-12-01

## 搬运大段绘制代码后逐行比对 CreateFormat

- 触发：复制粘贴别的场景的绘制代码
- 错误做法：只改数值不改格式参数
- 正确做法：逐行核对 `SemiBold` / `Bold`、`TextAlignment`、`ParagraphAlignment`
- 验证：编译器一律查不出，只能比对图
- 状态：active
- 最后复核：2026-12-01

## Boost 负值只在增压车上成立

- 触发：绘制增压表 / 读数
- 错误做法 ①：一律 clamp 到 0 —— 增压车收油滑行的真空是真实物理量，掐掉就错了
- 错误做法 ②：**不判断有没有增压车就直接画** —— 自吸车游戏填的是越界垃圾值
- 正确做法：先判「这台车有没有增压」（`BoostPresence.HasBoost`），
  有 → 负值照实画（进气歧管真空）；**没有 → 增压恒为 0.00**
- 判据（2026-12-09 实测）：自吸车收油滑行给出 **−1.01 bar ≈ −14.65 psi**，
  而绝对真空才 −14.7 psi —— 越过物理上限，不可能是真读数。
  官方 `F32 Boost` 的定义是「Turbo/supercharger boost (PSI above atmospheric)」，
  语义本身就是增压器压力，自吸车不该有值
- 验证：`snapshot --boost none` 出图（应显示 `+0.00`）；`--boost -0.35` 出图（增压车应画出负压）
- 与实测的冲突记录：曾以为「自吸车会填漂移值」，但翻遍 perf/run 日志、
  `temp/` 抓包、归档库都**没有一条实测数据**支持这个前提 —— 该模块最初是照猜测写的。
  真正站得住的只是「自吸车的值是越界的」，不需要知道它是不是漂移
- 状态：active
- 最后复核：2026-12-09

## 帧率掉到 19 帧先查 WaitFor 的单位

- 触发：用户反馈「HUD 只有 19 帧」，而 `perf` 日志里 `draw_p99` 只有 2.5ms
- 错误做法：去查渲染、场景复杂度、GPU 占用 —— 绘制根本不是瓶颈
- 正确做法：**先算 `draw + present` 与 `frame_p50` 的差**。差得多就是「在睡觉」，
  去看 `GpuOverlayWindow.WaitFor`
- 这次的两个真坑（2026-12-09 连修两处）：
  1. `Math.Min(remaining, 0.050) * 10_000_000` —— `remaining` 单位是**毫秒**却被当秒，
     `Math.Min` 恒取 0.050，于是任何等待都被拉成整整 **50ms** → 19.5fps。
     正确是 `Math.Min(remaining, 50.0) * 10_000`（毫秒 × 10_000 = 100ns）
  2. deadline 用 `Environment.TickCount64` 算 —— 它在本机是 **15.6ms 一跳**，
     拿它算 16.5ms 的等待会在 15.6 / 16.5 / 31.2 间跳变，算成 31.2 就多睡一帧，
     表现为 **60fps 与 33.3ms 之间随机摆动**，而掉帧时 `draw_p99` 仍是 2.7ms。
     必须换 `Stopwatch.GetTimestamp()`
- 验证：`perf-*.csv` 的 `frame_p50` 列。修前 51.5ms（19.4fps），修后 15.4~17.4ms
- 教训：**验收只看 CPU/GPU/alloc 会漏掉帧率**。19.5fps 反而让 CPU 从 0.66% 降到 0.30%，
  看着像优化成功，实际上是渲染线程在睡觉
- 状态：active
- 最后复核：2026-12-09


## 量亮度必须避开大号文字

- 触发：量盘面背景亮度判断底光够不够
- 错误做法：对整块区域取均值
- 正确做法：取文字两侧的空隙
- 验证：实测曾量出「盘内中部 201.5」以为是底光不够，其实那是数字的白光；顺着这个错方向把底光一路调亮，完全走反
- 状态：active
- 最后复核：2026-12-01

## 量圆弧先确认那个角度在不在弧上

- 触发：在圆周某方向量刻度/弧段
- 错误做法：想当然按 0/90/180/270 取样
- 正确做法：先算弧的起止角。东京霓虹 `StartAngleDeg=135` + 扫掠 270° → 刻度角 135→180→270→0→45，**90° 正下方是缺口**
- 验证：在 90° 量会得到「实现全空」的假结论
- 状态：active
- 最后复核：2026-12-01

## 比透明 PNG 必须先 flatten

- 触发：比对透明 PNG 的亮度和颜色
- 错误做法：`Image.convert("RGB")` 直接读，或启发式猜 alpha 是否预乘
- 正确做法：`alpha_composite` 到原型底色 `#07080d` 再量；需要时显式 `--premultiplied`
- 验证：`convert("RGB")` 会丢 alpha，预乘的 `(0,229,255)` 被当实色 → 误判「外环亮 483，设计稿 132，亮 3.6 倍」，实际 alpha 只有 69/255
- 状态：active
- 最后复核：2026-12-01

## snapshot 掩盖不了透明叠层的问题

- 触发：设计稿有底色、HUD 是透明叠层
- 错误做法：只 flatten 到深色底上看效果就下结论
- 正确做法：必须跑 `tools/verify` 看真机叠在游戏画面上的效果
- 验证：snapshot 输出透明 PNG，flatten 到 `#07080d` 上看着有城市剪影；真机上半透明剪影**根本看不见**
- 状态：active
- 最后复核：2026-12-01

## snapshot 用的是它自己 bin 下的 App.dll

- 触发：改完绘制代码用 `--no-build` 出图
- 错误做法：只重建 `.sln` 就以为出图是新代码
- 正确做法：`dotnet build tools/snapshot` 或去掉 `--no-build`
- 验证：实测改 `DiscBaseAlpha` 1.0→0.7 后两张 PNG **字节数完全相同、逐像素 0 差异**，差点误判成「改动没生效」
- 状态：active
- 最后复核：2026-12-01

## 改底色不透明度先想清楚谁在透过它

- 触发：调整带实底仪表的背景 alpha
- 错误做法：只 flatten 到原型深色底上看一眼，觉得「还能看见」就通过
- 正确做法：`alpha_composite` 到几个不同亮度的假游戏画面（建议 30 / 120 / 200）上，对楼块带做**逐行横向亮度标准差**，比对「楼和天空还分不分得开」
- 验证：东京霓虹 1.0→0.7 实测 σ 从 44.05 掉到 34.61（−21%）；亮底 200 时从 62.53 掉到 46.32（−26%）
- 状态：active
- 最后复核：2026-12-01

## 渐变画刷绝不能每帧新建（NFS19 独占高占用的根因）

- 触发：在 `Draw*` 路径里写 `target.CreateLinearGradientBrush(...)` / `CreateRadialGradientBrush(...)`，用 `using` 包住「用完即弃」
- 错误做法：认为「反正每帧都 Dispose 了，不算泄漏」。**建-销本身才是开销**——微软 Direct2D 官方性能文档原文：`Resource creation and deletion on hardware are expensive operations because they require lots of overhead for communicating with the video card`，并明确要求 `Reuse resources when possible`
- 正确做法：**实例字段 + 惰性创建 + `Dispose()` 释放**三件套——`private ID2D1LinearGradientBrush? _xxxBrush;` 配 `GetXxxBrush(target)` 先查字段再建；`GradientStopCollection` 一起缓存（画刷持有它）。**不能做成 `static`**：D2D 画刷绑定具体 `ID2D1RenderTarget`，`GpuOverlayWindow.ReleaseD3D` 重建后就是野引用
- 验证（2026-12-08 实测）：`Nfs19Scene` 的 `DrawNeedle` / `DrawBoostNeedle` / `DrawLcdWindow` 每帧建 **6 组 stops + 6 个渐变画刷 = 12 个资源对象**，60fps 下约 **720 次/秒**。用户实机反馈「13 款仪表里**只有仿NFS19** 让 GPU 和 CPU 同时升高，而其他仪表里还有比它更复杂的」——复杂度不是原因，这个写法才是。改成字段缓存后用户实机确认**明显下降、已接近其他仪表水平**；`snapshot` 逐像素比对 **306,560 像素 0 差异**（视觉零退化）
- 定位方法：**同类实现横向对比**。`AltezzaScene.GetFaceBrush` / `EsScene` / `TokyoNeonScene` 早就把渐变存成字段，只有 NFS19 漏了。新做仪表时照抄这一步就不会重犯
- 状态：active
- 最后复核：2026-12-08

## D2D 画刷与 render target 绑定，跨 target 复用会崩进程

- 触发：在一个 `ID2D1RenderTarget` 上建画刷存进字段，之后又拿它去画**另一个** target（典型场景：`CreateCompatibleRenderTarget` 离屏烘焙）
- 错误做法：只作废纯色画刷缓存（`_brushCache`），**以为渐变画刷是另算的、不用管**
- 正确做法：切 target 前后各调一次**全量作废**——纯色 + 渐变一起 Dispose 并置 null，让对方 target 重新建自己的。`Nfs19Scene.InvalidateAllBrushes()` 是现成范例。**渐变和纯色的处置必须同进同出**
- 验证（2026-12-08 实测崩溃）：`BakeStaticContent(bake, ...)` 调 `GetNeedleBodyBrush(bake)` 把画刷缓存进字段（绑定烘焙 target），每帧 `DrawNeedleBody(target)` 又读同一字段拿到**烘焙 target 的画刷** → 设备错误 → **切到 NFS19 一会儿进程自动退出**。同类字段共 8 个（`_needleHalo/Body/Core`、`_boostNeedleHalo/Brush`、`_lcdBacklight/Shade/Rim`）
- 排查提示：这类崩溃**单帧出图完全正常**（`snapshot` 看不出来），只有连续渲染才炸
- 状态：active
- 最后复核：2026-12-08

## 缓存键用「代际计数」而不是数值

- 触发：给离屏位图/几何这类昂贵重建的缓存定失效条件
- 错误做法：用**连续变化的数值**做键（如 `redlineRpm` 红区转速）。红区随驾驶持续微调，只要抖动超过阈值就**每帧重建**
- 正确做法：用**离散信号**做键。已有 `EnsureGeometry` 按 `(spanRpm, redlineRpm)` 重建，那就在重建处 `_geometryGeneration++`，静态层用 `(代际, scale)` 做键——**与几何重建严格同频**，抖动问题从根上消失
- 验证（2026-12-08 实测崩溃）：静态层初版键含 `redlineRpm` 数值 → 每帧重建 `compatible target` + `bitmap` → 资源 churn 拖垮设备，表现为**「没过一会程序自动退出」**。改代际键后稳定
- 补充：`scale` 必须留在键里。位图不是矢量，按错的 scale 出图放大后会糊
- 状态：active
- 最后复核：2026-12-08

## 离屏烘焙失败要能退回逐帧绘制

- 触发：用 `CreateCompatibleRenderTarget` 做静态层烘焙（官方「Full scene caching using a color bitmap」）
- 错误做法：让烘焙/贴图的异常冒到渲染循环外层，或烘焙失败就什么都不画
- 正确做法：`EnsureStaticLayer` / `TryDrawStaticLayer` 内部一律 `catch`，失败返回 false；调用方收到 false 就**走原来的逐帧全量绘制分支**。设备重建、尺寸变化、显存不足时画面只会「慢一点」，不会缺内容、不会崩
- 验证：`Nfs19Scene.Draw` 里 `if (TryDrawStaticLayer(...)) { 只画动态部分 } else { DrawMainDtr + DrawBoostGauge 全量 }`
- 状态：active
- 最后复核：2026-12-08

## 静态层烘焙的贴图变换只平移、不再缩放

- 触发：把「设计坐标 × scale」烘焙出来的位图贴回屏幕
- 错误做法：贴图时又乘一次 `1/scale` 或 `scale`（下意识觉得「位图和屏幕单位不同」）
- 正确做法：烘焙变换已含 scale，位图像素坐标 `q` 与屏幕坐标的关系就是 `q + (left, top)`——**只平移**
- 验证（2026-12-08 实测）：多乘一次 `1/scale` 导致静态层缩小约一倍、与动态部分错位，逐像素比对 **25.6% 像素差**；改成纯平移后降到 **0.002%**（仅 6 个像素、max diff 12，位图插值舍入，肉眼不可见）
- 状态：active
- 最后复核：2026-12-08

## 默认位置先问清映射再推导

- 触发：装饰表要落一个「默认指针位置」
- 错误做法：把量表两端的中点当某个具体数值
- 正确做法：先问清 C–H 两端各代表多少。水温表曾把 C–H 中点当 100℃ 写死，实际 C=0℃ / H=180℃
- 验证：按两端线性映射反算，推导式写成常量并注释
- 状态：active
- 最后复核：2026-12-01
