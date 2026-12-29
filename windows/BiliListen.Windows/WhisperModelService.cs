using System.IO;
using System.Net.Http;

namespace BiliListen.Windows;

internal sealed class WhisperModelService
{
    private const string ModelName = "ggml-large-v3-turbo.bin";
    private const long MinimumModelSize = 1_000_000_000;
    private static readonly HttpClient Client = new()
    {
        Timeout = Timeout.InfiniteTimeSpan
    };
    private static readonly SemaphoreSlim DownloadLock = new(1, 1);

    internal static string ModelPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BiliListen", "models", ModelName);

    internal static bool IsModelAvailable =>
        File.Exists(ModelPath) && new FileInfo(ModelPath).Length >= MinimumModelSize;

    internal async Task<string> EnsureModelAsync(
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (IsModelAvailable)
            return ModelPath;

        await DownloadLock.WaitAsync(cancellationToken);
        try
        {
            if (IsModelAvailable)
                return ModelPath;

            var directory = Path.GetDirectoryName(ModelPath)
                ?? throw new InvalidOperationException("无法确定语音模型存放目录。");
            Directory.CreateDirectory(directory);
            Exception? lastError = null;
            foreach (var url in GetDownloadUrls())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var partialPath = ModelPath + ".partial";
                try
                {
                    File.Delete(partialPath);
                    await DownloadAsync(url, partialPath, progress, cancellationToken);
                    if (new FileInfo(partialPath).Length < MinimumModelSize)
                        throw new InvalidDataException("下载的离线识别模型不完整。");
                    File.Move(partialPath, ModelPath, overwrite: true);
                    progress?.Report(1);
                    return ModelPath;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
                {
                    lastError = ex;
                    File.Delete(partialPath);
                }
            }

            throw new HttpRequestException("离线识别模型下载失败，请检查网络后重试。", lastError);
        }
        finally
        {
            DownloadLock.Release();
        }
    }

    private static async Task DownloadAsync(
        string url,
        string destination,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("BiliListen-Windows/0.1");
        using var response = await Client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var totalBytes = response.Content.Headers.ContentLength;
        if (totalBytes is > 0 and < MinimumModelSize)
            throw new InvalidDataException("模型服务器返回的文件小于预期大小。");

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(
            destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[1024 * 1024];
        long downloaded = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                break;
            downloaded += read;
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            if (totalBytes is > 0)
                progress?.Report((double)downloaded / totalBytes.Value);
        }

        if (totalBytes is > 0 && downloaded != totalBytes.Value)
            throw new InvalidDataException("离线识别模型下载未完整完成。");
    }

    private static IEnumerable<string> GetDownloadUrls()
    {
        yield return $"https://hf-mirror.com/ggerganov/whisper.cpp/resolve/main/{ModelName}";
        yield return $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/{ModelName}";
    }
}
