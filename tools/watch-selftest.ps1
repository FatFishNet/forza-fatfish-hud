# 改动即验：完整编译 + 跑整套 tools/selftest，**输出结果后自己退出**。
#
# 规则写在 AGENTS.md「交付标准」：项目里任何内容改动（哪怕只改一个标点）都要跑一遍本脚本，
# 并把结果（N 通过 / M 失败）写进回复。不做常驻监听、不写 pid、不留后台进程。
#
# 用法：
#   pwsh -NoProfile -File .\tools\watch-selftest.ps1
#
# 退出码：0 = 编译 + 自检全过；1 = 编译失败或自检有失败。
param()

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

$env:DOTNET_CLI_HOME = Join-Path $env:TEMP 'dsh-dotnet-home'
$env:NUGET_PACKAGES = Join-Path $env:USERPROFILE '.nuget\packages'

$started = Get-Date
Push-Location $root

try {
    # ① 整包编译：.sln 不含 tools/，所以编译和自检是两步。
    $build = & dotnet build .\ForzaOverlay.sln -v minimal -m:1 2>&1
    $buildExit = $LASTEXITCODE
    $buildSummary = ($build | Select-String -Pattern '个警告|个错误|已成功生成|生成失败' |
        ForEach-Object { $_.Line.Trim() }) -join ' / '

    if ($buildExit -ne 0) {
        Write-Host "[编译] 失败（exit=$buildExit）：$buildSummary"
        ($build | Select-Object -Last 12) | ForEach-Object { Write-Host $_ }
        exit 1
    }
    Write-Host "[编译] 通过：$buildSummary"

    # ② 完整自检：所有用例都跑，不挑、不跳过。
    $test = & dotnet run --project .\tools\selftest -v quiet -m:1 2>&1
    $testExit = $LASTEXITCODE
    $summary = ($test | Select-String -Pattern '总计：' | Select-Object -Last 1).Line
    $failures = $test | Select-String -Pattern '\[FAIL\]'

    $elapsed = ((Get-Date) - $started).TotalSeconds

    if ($testExit -ne 0 -or $failures) {
        Write-Host "[自检] 失败：$summary"
        foreach ($f in $failures) { Write-Host ('       ' + $f.Line.Trim()) }
        foreach ($d in ($test | Select-String -Pattern '^\s{10,}' | Select-Object -First 20)) {
            Write-Host $d.Line
        }
        Write-Host ("[结论] 不通过（用时 {0:N1}s）" -f $elapsed)
        exit 1
    }

    Write-Host "[自检] 通过：$summary"
    Write-Host ("[结论] 全部通过（用时 {0:N1}s）" -f $elapsed)
}
finally {
    Pop-Location
}