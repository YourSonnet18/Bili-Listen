namespace BiliListen.Windows;

internal sealed record TranscriptionChunk(int Index, double Start, double End);

internal static class TranscriptionChunkPlanner
{
    internal const double DefaultChunkSeconds = 100;

    internal static IReadOnlyList<TranscriptionChunk> Create(
        double duration,
        double priorityTime,
        double chunkSeconds = DefaultChunkSeconds)
    {
        if (!double.IsFinite(duration) || duration <= 0 ||
            !double.IsFinite(chunkSeconds) || chunkSeconds <= 0)
            return [];

        var chunkCount = checked((int)Math.Ceiling(duration / chunkSeconds));
        var priority = Math.Clamp(
            double.IsFinite(priorityTime) ? priorityTime : 0,
            0,
            duration);

        return Enumerable.Range(0, chunkCount)
            .Select(index => new TranscriptionChunk(
                index,
                index * chunkSeconds,
                Math.Min(duration, (index + 1) * chunkSeconds)))
            .OrderBy(chunk => chunk.End <= priority ? 1 : 0)
            .ThenBy(chunk => DistanceTo(chunk, priority))
            .ThenBy(chunk => chunk.Start)
            .ToArray();
    }

    private static double DistanceTo(TranscriptionChunk chunk, double time)
    {
        if (time < chunk.Start)
            return chunk.Start - time;
        if (time > chunk.End)
            return time - chunk.End;
        return 0;
    }
}
