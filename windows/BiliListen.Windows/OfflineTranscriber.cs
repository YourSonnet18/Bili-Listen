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
    private const double OverlapSeconds = 3;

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
        double priorityTime,
        string modelPath,
        IProgress<string>? progress,
        IProgress<IReadOnlyList<TimedLyric>>? partialProgress,
        CancellationToken cancellationToken)
    {
        var cachePath = GetCachePath(bvid, cid);
        var chunkCachePath = cachePath + ".chunks";
        if (File.Exists(cachePath))
        {
            try
            {
                await using var cacheStream = File.OpenRead(cachePath);
                var cached = await JsonSerializer.DeserializeAsync<TimedLyric[]>(
                    cacheStream, JsonOptions, cancellationToken);
                if (cached is { Length: > 0 })
                {
                    progress?.Report("已加载本机识别缓存");
                    partialProgress?.Report(cached);
                    return cached;
                }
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
                using var reader = new MediaFoundationReader(audioPath);
                var totalDuration = reader.TotalTime.TotalSeconds > 0
                    ? reader.TotalTime.TotalSeconds
                    : duration;
                if (!double.IsFinite(totalDuration) || totalDuration <= 0)
                    throw new InvalidDataException("无法确定 B 站音频时长，不能开始分段识别。");

                var chunks = TranscriptionChunkPlanner.Create(totalDuration, priorityTime);
                var cache = await ReadChunkCacheAsync(
                    chunkCachePath, totalDuration, cancellationToken);
                var linesByChunk = cache.Chunks;
                var lines = Flatten(linesByChunk);
                partialProgress?.Report(lines);
                progress?.Report(FormatProgress(linesByChunk.Count, chunks.Count));

                using var factory = WhisperFactory.FromPath(modelPath);
                using var processor = factory.CreateBuilder()
                    .WithLanguage("zh")
                    .WithNoContext()
                    .WithThreads(Math.Clamp(Environment.ProcessorCount - 1, 2, 8))
                    .WithoutSuppressBlank()
                    .Build();

                for (var completed = 0; completed < chunks.Count; completed++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var chunk = chunks[completed];
                    if (linesByChunk.ContainsKey(chunk.Index))
                        continue;

                    progress?.Report(FormatProgress(
                        linesByChunk.Count, chunks.Count, chunk));
                    using var waveStream = CreateChunkWave(reader, chunk, totalDuration);
                    var chunkLines = await RecognizeChunkAsync(
                        processor, waveStream, chunk, cancellationToken);
                    linesByChunk[chunk.Index] = chunkLines.ToArray();
                    var completedCount = linesByChunk.Count;
                    lines = Flatten(linesByChunk);
                    await WriteChunkCacheAsync(
                        chunkCachePath, totalDuration, linesByChunk, cancellationToken);
                    partialProgress?.Report(lines);
                    progress?.Report(FormatProgress(completedCount, chunks.Count));
                }

                if (lines.Length == 0)
                    throw new InvalidDataException("离线识别没有检测到清晰的人声歌词。");

                Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
                await using var cacheStream = new FileStream(
                    cachePath, FileMode.Create, FileAccess.Write, FileShare.None,
                    81920, FileOptions.Asynchronous);
                await JsonSerializer.SerializeAsync(cacheStream, lines, JsonOptions, cancellationToken);
                TryDelete(chunkCachePath);
                progress?.Report("本机识别完成");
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

    private static MemoryStream CreateChunkWave(
        MediaFoundationReader reader,
        TranscriptionChunk chunk,
        double totalDuration)
    {
        var decodeStart = Math.Max(0, chunk.Start - OverlapSeconds);
        var decodeEnd = Math.Min(totalDuration, chunk.End + OverlapSeconds);
        reader.CurrentTime = TimeSpan.FromSeconds(decodeStart);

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
        var limited = new OffsetSampleProvider(resampled)
        {
            Take = TimeSpan.FromSeconds(decodeEnd - decodeStart)
        };
        var waveStream = new MemoryStream();
        WaveFileWriter.WriteWavFileToStream(waveStream, limited.ToWaveProvider16());
        waveStream.Position = 0;
        return waveStream;
    }

    private static async Task<IReadOnlyList<TimedLyric>> RecognizeChunkAsync(
        WhisperProcessor processor,
        Stream audio,
        TranscriptionChunk chunk,
        CancellationToken cancellationToken)
    {
        var lines = new List<TimedLyric>();
        await foreach (var segment in processor.ProcessAsync(audio)
            .WithCancellation(cancellationToken))
        {
            var text = segment.Text.Trim();
            if (text.Length < 2)
                continue;
            var start = Math.Max(0, chunk.Start - OverlapSeconds) + segment.Start.TotalSeconds;
            var end = Math.Max(0, chunk.Start - OverlapSeconds) + segment.End.TotalSeconds;
            var midpoint = (start + end) / 2;
            if (double.IsFinite(start) &&
                midpoint >= chunk.Start &&
                midpoint < chunk.End)
                lines.Add(new TimedLyric(start, text));
        }

        return lines
            .OrderBy(line => line.Start)
            .GroupBy(line => Math.Round(line.Start, 1))
            .Select(group => group.First())
            .ToArray();
    }

    internal static string FormatProgress(
        int completed,
        int total,
        TranscriptionChunk? currentChunk = null)
    {
        var percentage = total == 0 ? 100 : Math.Clamp(completed * 100 / total, 0, 100);
        var status = currentChunk is null
            ? "识别已完成"
            : $"正在识别第 {currentChunk.Index + 1} 段（{FormatTime(currentChunk.Start)}）";
        return $"正在用 Whisper 在本机识别（已完成 {Math.Clamp(completed, 0, total)}/{total} 段，{percentage}%），{status}…";
    }

    private static string FormatTime(double seconds) =>
        TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"h\:mm\:ss");

    private static TimedLyric[] Flatten(Dictionary<int, TimedLyric[]> chunks) =>
        chunks.OrderBy(pair => pair.Key)
            .SelectMany(pair => pair.Value)
            .OrderBy(line => line.Start)
            .GroupBy(line => Math.Round(line.Start, 1))
            .Select(group => group.First())
            .ToArray();

    private static async Task<ChunkCache> ReadChunkCacheAsync(
        string path,
        double duration,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            return new ChunkCache(duration);

        try
        {
            await using var stream = File.OpenRead(path);
            var cache = await JsonSerializer.DeserializeAsync<ChunkCache>(
                stream, JsonOptions, cancellationToken);
            if (cache is { Version: 1, Chunks: not null } &&
                Math.Abs(cache.Duration - duration) < 1)
                return cache;
        }
        catch (JsonException)
        {
        }

        return new ChunkCache(duration);
    }

    private static async Task WriteChunkCacheAsync(
        string path,
        double duration,
        Dictionary<int, TimedLyric[]> chunks,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("无法确定识别缓存目录。");
        Directory.CreateDirectory(directory);
        var partialPath = path + ".partial";
        try
        {
            await using (var stream = new FileStream(
                partialPath, FileMode.Create, FileAccess.Write, FileShare.None,
                81920, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(
                    stream, new ChunkCache(duration, chunks), JsonOptions, cancellationToken);
            }
            File.Move(partialPath, path, overwrite: true);
        }
        finally
        {
            TryDelete(partialPath);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string GetCachePath(string bvid, long cid)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{bvid}:{cid}")));
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BiliListen", "transcripts", $"{key}.json");
    }

    private sealed record ChunkCache(
        double Duration,
        Dictionary<int, TimedLyric[]> Chunks,
        int Version = 1)
    {
        public ChunkCache(double duration) : this(duration, [])
        {
        }
    }
}
