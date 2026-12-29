using System.IO;

namespace BiliListen.Windows;

internal static class ErrorLog
{
    internal static string PathName =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BiliListen", "logs", "errors.log");

    internal static string Write(Exception exception)
    {
        try
        {
            var path = PathName;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(
                path,
                $"[{DateTimeOffset.Now:O}]{Environment.NewLine}{exception}{Environment.NewLine}{Environment.NewLine}");
            return path;
        }
        catch (Exception logException) when (
            logException is IOException or UnauthorizedAccessException)
        {
            return $"无法写入日志：{logException.Message}";
        }
    }
}
