using System.Globalization;
using System.Text;

namespace ForzaOverlay.Core.Configuration;

/// <summary>
/// 同目录临时文件 + 原子替换；目标已存在时把上一版保留到 <c>.bak</c>。
/// 临时文件使用唯一名字，写盘失败不会截断旧文件。
/// </summary>
public static class AtomicFileWriter
{
    public static void WriteAllText(string path, string contents)
    {
        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (directory is not null)
        {
            Directory.CreateDirectory(directory);
        }

        string temporaryPath = fullPath + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            // 先落盘再 flush，避免进程崩溃时只替换了仍在系统缓存里的内容。
            using (FileStream stream = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(contents);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(fullPath))
            {
                File.Replace(temporaryPath, fullPath, fullPath + ".bak");
            }
            else
            {
                File.Move(temporaryPath, fullPath);
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    /// <summary>尽量把损坏的源文件留档；备份本身失败不能阻断加载回落。</summary>
    public static string? BackupCorruptFile(string path)
    {
        string corruptPath = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        try
        {
            File.Copy(path, corruptPath);
            return corruptPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
