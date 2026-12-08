using System.Globalization;
using System.Text;

namespace ForzaOverlay.Core.Logging;

public static class Diagnostics
{
    private const int RetainDays = 7;

    private static readonly object Gate = new();
    private static readonly string LogDirectory = Path.Combine(AppContext.BaseDirectory, "logs");

    private static string? _currentFile;

    public static string LogDirectoryPath => LogDirectory;

    public static void BeginRun()
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                PruneOldFiles();

                _currentFile = Path.Combine(
                    LogDirectory,
                    "run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log");
                File.WriteAllText(_currentFile, string.Empty);
                AppendLine("===== 程序启动 =====");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // 日志目录不可写时保持启动流程继续；没有可递归写入的日志目标。
            }
        }
    }

    public static void Write(string message)
    {
        lock (Gate)
        {
            AppendLine(message);
        }
    }

    public static void WriteException(string context, Exception exception)
    {
        StringBuilder builder = new();
        builder.Append('[').Append(context).Append("] ")
            .Append(exception.GetType().Name).Append(": ").Append(exception.Message);

        if (!string.IsNullOrWhiteSpace(exception.StackTrace))
        {
            builder.AppendLine();
            builder.Append(exception.StackTrace);
        }

        for (Exception? inner = exception.InnerException; inner is not null; inner = inner.InnerException)
        {
            builder.AppendLine();
            builder.Append("  -> ").Append(inner.GetType().Name).Append(": ").Append(inner.Message);
        }

        Write(builder.ToString());
    }
    public static string ReadTail(int maxLines)
    {
        lock (Gate)
        {
            try
            {
                if (_currentFile is null || !File.Exists(_currentFile))
                {
                    return string.Empty;
                }

                using FileStream stream = new(_currentFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using StreamReader reader = new(stream);
                Queue<string> lines = new(maxLines);

                while (reader.ReadLine() is { } line)
                {
                    lines.Enqueue(line);
                    if (lines.Count > maxLines)
                    {
                        lines.Dequeue();
                    }
                }

                return string.Join(Environment.NewLine, lines);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                return string.Empty;
            }
        }
    }

    private static void AppendLine(string message)
    {
        try
        {
            if (_currentFile is null)
            {
                return;
            }

            File.AppendAllText(
                _currentFile,
                DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)
                    + " " + message + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // 日志是诊断出口，写入失败时不能反过来再把程序拖垮；只容可预期的文件系统边界。
        }
    }

    private static void PruneOldFiles()
    {
        DateTime threshold = DateTime.Now.AddDays(-RetainDays);

        foreach (string file in Directory.GetFiles(LogDirectory, "*.log"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < threshold)
                {
                    File.Delete(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // 日志目录不可写时保持启动流程继续；没有可递归写入的日志目标。
            }
        }
    }
}
