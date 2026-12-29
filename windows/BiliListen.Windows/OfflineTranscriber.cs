using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Whisper.net;

namespace BiliListen.Windows;

internal sealed class OfflineTranscriber
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly BiliVideoService _videoService;
    private readonly WhisperModelService _modelService = new();

    internal OfflineTranscriber(BiliVideoService videoService)
    {
        _videoService = videoService;
    }

    internal Task<string> EnsureModelAsync(
        IProgress<double>? progress, CancellationToken cancellationToken) =>
        _modelService.EnsureModelAsync(progress, cancellationToken);

    internal async Task<IReadOnlyList<TimedLyric>> TranscribeAsync(
        string bvid,
        long cid,
        double duration,
        string modelPath,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var cachePath = GetCachePath(bvid, cid);
        if (File.Exists(cachePath))
        {
            try
            {
                await using var cacheStream = File.OpenRead(cachePath);
                var cached = await JsonSerializer.DeserializeAsync<TimedLyric[]>(
                    cacheStream, JsonOptions, cancellationToken);
                if (cached is { Length: > 0 })
                    return cached;
            }
            catch (JsonException)
            {
            }
        }

        progress?.Report("正在获取 B 站音频…");
        var audioPath = await _videoService.DownloadAudioAsync(bvid, cid, cancellationToken);
        try
        {
            try
            {
                progress?.Report("正在准备音频…");
                using var reader = new MediaFoundationReader(audioPath);
                ISampleProvider samples = reader.ToSampleProvider();
                if (samples.WaveFormat.Channels == 2)
                {
                    samples = new StereoToMonoSampleProvider(samples)
                    {
                        LeftVolume = 0.5f,
                        RightVolume = 0.5f
                    };
                }
                else if (samples.WaveFormat.Channels != 1)
                {
                    throw new InvalidDataException(
                        $"无法处理 {samples.WaveFormat.Channels} 声道的 B 站音频。");
                }

                var resampled = new WdlResamplingSampleProvider(samples, 16000);
                using var waveStream = new MemoryStream();
                WaveFileWriter.WriteWavFileToStream(waveStream, resampled.ToWaveProvider16());
                waveStream.Position = 0;

                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report("正在用 Whisper 在本机识别…");
                var lines = await RecognizeAsync(modelPath, waveStream, duration, cancellationToken);
                if (lines.Count == 0)
                    throw new InvalidDataException("离线识别没有检测到清晰的人声歌词。");

                Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                await using var cacheStream = new FileStream(
                    cachePath, FileMode.Create, FileAccess.Write, FileShare.None,
                    81920, FileOptions.Asynchronous);
                await JsonSerializer.SerializeAsync(cacheStream, lines, JsonOptions, cancellationToken);
                return lines;
            }
            catch (COMException ex)
            {
                throw new InvalidDataException("Windows 无法解码下载的 B 站音频。", ex);
            }
        }
        finally
        {
            try
            {
                File.Delete(audioPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static async Task<IReadOnlyList<TimedLyric>> RecognizeAsync(
        string modelPath,
        Stream audio,
        double duration,
        CancellationToken cancellationToken)
    {
        using var factory = WhisperFactory.FromPath(modelPath);
        using var processor = factory.CreateBuilder()
            .WithLanguage("zh")
            .WithNoContext()
            .WithThreads(Math.Clamp(Environment.ProcessorCount - 1, 2, 8))
            .WithoutSuppressBlank()
            .Build();

        var lines = new List<TimedLyric>();
        await foreach (var segment in processor.ProcessAsync(audio)
            .WithCancellation(cancellationToken))
        {
            var text = segment.Text.Trim();
            if (text.Length < 2)
                continue;
            var start = segment.Start.TotalSeconds;
            if (double.IsFinite(start) && start >= 0 && (duration <= 0 || start <= duration + 2))
                lines.Add(new TimedLyric(start, text));
        }

        return lines
            .OrderBy(line => line.Start)
            .GroupBy(line => line.Start)
            .Select(group => group.First())
            .ToArray();
    }

    private static string GetCachePath(string bvid, long cid)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{bvid}:{cid}")));
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BiliListen", "transcripts", $"{key}.json");
    }
}
