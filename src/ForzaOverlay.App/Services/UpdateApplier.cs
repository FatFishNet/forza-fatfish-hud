using System.Diagnostics;
using System.IO;
using System.Windows;

namespace ForzaOverlay.App.Services;

public static class UpdateApplier
{
    private static string _preparedZipPath = string.Empty;
    private static string _preparedExtractDirectory = string.Empty;

    /// <summary>检测程序目录是否可写；只读目录（如 Program Files）无法自动替换。</summary>
    public static bool CanWriteAppDirectory()
    {
        try
        {
            string probe = Path.Combine(AppContext.BaseDirectory, ".write-test");
            File.WriteAllText(probe, "test");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string PrepareApplyScript(string zipPath, string extractDirectory)
    {
        _preparedZipPath = zipPath;
        _preparedExtractDirectory = extractDirectory;
        string scriptPath = Path.Combine(UpdateService.GetTempDirectory(), "apply-update.ps1");

        // 路径只通过 ArgumentList 传入，绝不插值进脚本正文。
        string script = """
            param(
                [Parameter(Mandatory = $true)][string]$appDir,
                [Parameter(Mandatory = $true)][string]$exe,
                [Parameter(Mandatory = $true)][string]$zip,
                [Parameter(Mandatory = $true)][string]$tmp
            )

            $ErrorActionPreference = 'Stop'
            $failureLog = Join-Path ([System.IO.Path]::GetTempPath()) 'ForzaFatFishHUD\update-failure.log'
            $protectedNames = @('config', 'data', 'logs', 'app-work')
            $appliedFiles = [System.Collections.Generic.List[string]]::new()
            $succeeded = $false
            $backupReady = $false

            function Get-ApplicationEntries([string]$root) {
                Get-ChildItem -LiteralPath $root -Force |
                    Where-Object { $protectedNames -notcontains $_.Name }
            }

            function Copy-ApplicationTree([string]$source, [string]$destination, [switch]$TrackChanges) {
                New-Item -ItemType Directory -Path $destination -Force | Out-Null
                foreach ($entry in Get-ApplicationEntries $source) {
                    $target = Join-Path $destination $entry.Name
                    if ($entry.PSIsContainer) {
                        Copy-ApplicationTree $entry.FullName $target -TrackChanges:$TrackChanges
                    }
                    else {
                        if ($TrackChanges) {
                            $appliedFiles.Add($target.Substring($appDir.Length + 1))
                        }
                        Copy-Item -LiteralPath $entry.FullName -Destination $target -Force
                    }
                }
            }

            function Restore-ApplicationFile([string]$relativePath) {
                $target = Join-Path $appDir $relativePath
                $backupFile = Join-Path $backupDir $relativePath
                if (Test-Path -LiteralPath $backupFile -PathType Leaf) {
                    Copy-Item -LiteralPath $backupFile -Destination $target -Force
                }
                elseif (Test-Path -LiteralPath $target -PathType Leaf) {
                    Remove-Item -LiteralPath $target -Force
                }
            }

            Start-Sleep -Seconds 2
            $appDir = [System.IO.Path]::GetFullPath($appDir)
            $tmp = [System.IO.Path]::GetFullPath($tmp)
            $zip = [System.IO.Path]::GetFullPath($zip)
            $exe = [System.IO.Path]::GetFullPath($exe)
            $appPrefix = $appDir.TrimEnd('\') + '\'

            try {
                # 临时目录若落在程序目录内，清理它会危及用户数据，直接拒绝。
                if ($tmp -eq $appDir -or $tmp.StartsWith($appPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                    throw "Update staging directory must be outside the application directory: $tmp"
                }
                if (-not (Test-Path -LiteralPath $appDir -PathType Container)) {
                    throw "Application directory does not exist: $appDir"
                }
                if (-not $exe.StartsWith($appPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                    throw "Executable must be inside the application directory: $exe"
                }
                if (-not (Test-Path -LiteralPath $zip -PathType Leaf)) {
                    throw "Update package does not exist: $zip"
                }
            }
            catch {
                "$(Get-Date -Format o)`n$_" | Out-File -LiteralPath $failureLog -Encoding utf8 -Append
                if ((Test-Path -LiteralPath $exe -PathType Leaf) -and
                    $exe.StartsWith($appPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
                    Start-Process -FilePath $exe
                }
                exit 1
            }

            # 备份只含程序文件；config/data/logs/app-work 不备份、不覆盖、不回滚。
            $backupDir = Join-Path ([System.IO.Path]::GetTempPath()) ('ForzaFatFishHUD\update-backup-' + [guid]::NewGuid().ToString('N'))
            try {
                New-Item -ItemType Directory -Path (Split-Path -Parent $backupDir) -Force | Out-Null
                Copy-ApplicationTree $appDir $backupDir
                if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
                    throw "Backup verification failed: executable is missing"
                }
            }
            catch {
                "$(Get-Date -Format o)`nBackup failed; no application files were changed`n$_" |
                    Out-File -LiteralPath $failureLog -Encoding utf8 -Append
                Start-Process -FilePath $exe
                exit 1
            }

            try {
                $backupReady = $true
                if (Test-Path -LiteralPath $tmp) {
                    Remove-Item -LiteralPath $tmp -Recurse -Force
                }
                Expand-Archive -LiteralPath $zip -DestinationPath $tmp -Force

                $exeRelativePath = $exe.Substring($appPrefix.Length)
                $newExe = Join-Path $tmp $exeRelativePath
                if (-not (Test-Path -LiteralPath $newExe -PathType Leaf)) {
                    throw "Update package does not contain the application executable: $newExe"
                }

                foreach ($entry in Get-ApplicationEntries $tmp) {
                    if ($entry.PSIsContainer) {
                        Copy-ApplicationTree $entry.FullName (Join-Path $appDir $entry.Name) -TrackChanges
                    }
                    else {
                        $target = Join-Path $appDir $entry.Name
                        $appliedFiles.Add($entry.Name)
                        Copy-Item -LiteralPath $entry.FullName -Destination $target -Force
                    }
                }
                $succeeded = $true
            }
            catch {
                "$(Get-Date -Format o)`n$_" | Out-File -LiteralPath $failureLog -Encoding utf8 -Append
                try {
                    # 只恢复本次实际写过的文件；新增文件删除，原有文件从备份覆盖。
                    if ($backupReady) {
                        foreach ($relativePath in $appliedFiles) {
                            Restore-ApplicationFile $relativePath
                        }
                    }
                }
                catch {
                    "$(Get-Date -Format o)`nRollback failed; backup retained at $backupDir`n$_" |
                        Out-File -LiteralPath $failureLog -Encoding utf8 -Append
                }
                throw
            }
            finally {
                try {
                    # 即使新 exe 缺失或替换失败，也先把旧 exe 放回去再启动。
                    if ($backupReady -and -not (Test-Path -LiteralPath $exe -PathType Leaf)) {
                        $exeRelativePath = $exe.Substring($appPrefix.Length)
                        $backupExe = Join-Path $backupDir $exeRelativePath
                        Copy-Item -LiteralPath $backupExe -Destination $exe -Force
                    }
                    Start-Process -FilePath $exe
                }
                catch {
                    "$(Get-Date -Format o)`nRestart failed; backup retained at $backupDir`n$_" |
                        Out-File -LiteralPath $failureLog -Encoding utf8 -Append
                }
            }

            if ($succeeded -and (Test-Path -LiteralPath $exe -PathType Leaf)) {
                # 只清理本脚本创建的暂存目录、压缩包与程序文件备份，绝不清理用户目录。
                Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
                Remove-Item -LiteralPath $zip -Force -ErrorAction SilentlyContinue
                Remove-Item -LiteralPath $backupDir -Recurse -Force -ErrorAction SilentlyContinue
            }
            Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue
            """;

        File.WriteAllText(scriptPath, script);
        return scriptPath;
    }

    public static void LaunchAndExit(string scriptPath)
    {
        ProcessStartInfo startInfo = new()
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        string appDirectory = AppContext.BaseDirectory.TrimEnd('\\');
        startInfo.ArgumentList.Add(appDirectory);
        startInfo.ArgumentList.Add(Environment.ProcessPath ?? Path.Combine(appDirectory, "ForzaFatFishHUD.exe"));
        startInfo.ArgumentList.Add(string.IsNullOrEmpty(_preparedZipPath)
            ? Path.Combine(UpdateService.GetTempDirectory(), "apply-update.zip")
            : _preparedZipPath);
        startInfo.ArgumentList.Add(string.IsNullOrEmpty(_preparedExtractDirectory)
            ? Path.Combine(UpdateService.GetTempDirectory(), "apply-update")
            : _preparedExtractDirectory);

        Process.Start(startInfo);

        Application.Current.Shutdown();
    }
}
