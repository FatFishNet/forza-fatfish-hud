# 构建与编码教训

> 触发场景：编译、发布、改文件编码、跑命令行脚本。
> 完整编译发布流程见 AGENTS.md §3；验证工具链见 `tools/README.md`。

## 编译前先结束运行中的 ForzaFatFishHUD

- 触发：`dotnet build`
- 错误做法：程序还开着就编译
- 正确做法：先 `Get-Process -Name 'ForzaFatFishHUD' -ErrorAction SilentlyContinue | Stop-Process -Force`
- 验证：否则报 MSB3021 / MSB3027 文件占用
- 状态：active
- 最后复核：2026-12-01

## 编译后必须报告「N 警告 M 错误」，0 警告是交付标准

- 触发：任何编译
- 错误做法：只说「编译成功」；或统计时把日志开头的 .NET 引导提示当成警告
- 正确做法：统计 `warning` / `error` 行数，必须为 0；0 警告是交付标准
- 验证：`($out | Where-Object { $_ -match ': (warning|error) ' }).Count` 应为 0
- 状态：active
- 最后复核：2026-12-01

## 增量构建可能判定「已是最新」而不重写产物

- 触发：改完源码要确认二进制确实更新
- 错误做法：只看增量编译 exit 0 就下结论
- 正确做法：再跑一轮 `-t:Rebuild` 全量重建，或核对产物时间戳晚于源码
- 验证：实测增量轮产物时间戳仍是上一次的，重建后才刷新
- 状态：active
- 最后复核：2026-12-01

## Publish.bat 会 rd /s /q 整个 dist 目录

- 触发：发布前
- 错误做法：直接跑 `Publish.bat`
- 正确做法：先备份 `..\ForzaFatFishHUD-dist` 下的 `config\`、`data\`（学习数据）、`logs\`
- 验证：这三处会被全删
- 状态：active
- 最后复核：2026-12-01

## 不要把 Node/Python 脚本内联成 -e "...">

- 触发：临时跑一段 Node/Python 逻辑
- 错误做法：`python -e "..."` / `node -e "..."`
- 正确做法：先写成临时 `.py` / `.cjs` 文件再执行
- 验证：PowerShell 组装原生命令行会吃掉/错配引号，脚本没问题也报 `SyntaxError`
- 状态：active
- 最后复核：2026-12-01

## 读文件前先定编码

- 触发：读 JSON / 源码 / 批处理
- 错误做法：一律用默认编码
- 正确做法：读 JSON / 源码用 `-Encoding UTF8`；`Publish.bat`、`Start.bat`、`app-dist-template` 下的文件用 `-Encoding ansi`（GBK）
- 验证：GBK 文件按 UTF8 读会出乱码
- 状态：active
- 最后复核：2026-12-01

## 文件编码红线

- 触发：写任何文件
- 错误做法：用 `Set-Content` / `WriteAllLines` 默认写入（它们默认 CRLF，还会加 BOM）
- 正确做法：`.cs` / `.md` / `.py` 一律 **LF + 无 BOM**；例外：`AGENTS.md` 全 CRLF、`.ps1` 需 BOM、`Publish.bat` / `Start.bat` 是 GBK + CRLF。统一用 `[System.IO.File]::WriteAllText($p, $t, (New-Object System.Text.UTF8Encoding($false)))`
- 验证：
  ```powershell
  $b=[System.IO.File]::ReadAllBytes($p); $t=[System.Text.Encoding]::UTF8.GetString($b)
  "CRLF=$(([regex]::Matches($t,"`r`n")).Count) bareLF=$(([regex]::Matches($t,"(?<!`r)`n")).Count)"
  ```
- 状态：active
- 最后复核：2026-12-01

## 大输出先落盘再筛选

- 触发：账本、构建日志、长报告
- 错误做法：直接读进上下文
- 正确做法：先写文件，再 `grep` / `Select-Object -Last N` 筛选
- 验证：几万字内容进上下文会挤爆窗口
- 状态：active
- 最后复核：2026-12-01

## PowerShell 里 if 不能当表达式内联到 -f

- 触发：`'{0}' -f (if ($x) {'a'} else {'b'})` 这类写法
- 错误做法：把 `if` 当表达式用（PowerShell 5 不支持）
- 正确做法：先赋值给变量，或用 `$(...)` 子表达式包裹
- 验证：报「术语 'if' 不会被识别为 cmdlet」
- 状态：active
- 最后复核：2026-12-01

## 单引号字符串里的反引号不转义

- 触发：在 PowerShell 单引号字符串里写 `` `n `` / `` `r ``
- 错误做法：以为会被转义成换行
- 正确做法：用双引号，或用 `[Environment]::NewLine`；做字符串替换前先确认 `Replace` 真的命中了
- 验证：实测 `$s.Replace("...", "...")` 因锚点含未转义的 `` `n `` 而未命中，脚本「跑成功」但文件没变，被误当成证据
- 状态：active
- 最后复核：2026-12-01
