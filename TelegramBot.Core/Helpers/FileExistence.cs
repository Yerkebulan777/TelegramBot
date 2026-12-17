using System.Threading.Channels;

namespace TelegramBot.Core.Helpers;

/// <summary>
/// Ограничивает ожидание и число одновременных вызовов <see cref="File.Exists"/> по SMB.
/// </summary>
public static class FileExistence
{
    private const int MaxConcurrentChecks = 8;
    private const int QueueCapacity = 80;
    private static readonly ChannelWriter<(string Path, TaskCompletionSource<bool> Completion)> _checks = StartChecks();

    public static async Task<List<string>> ExistingPathsAsync(
        IEnumerable<string> paths, TimeSpan perPathTimeout, CancellationToken cancellationToken)
    {
        var pathList = paths.ToArray();
        var existingFlags = new bool[pathList.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, pathList.Length),
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentChecks, CancellationToken = cancellationToken },
            async (index, ct) => existingFlags[index] = await ExistsWithinAsync(pathList[index], perPathTimeout, ct));

        var existing = new List<string>();
        for (var i = 0; i < pathList.Length; i++)
        {
            if (existingFlags[i])
            {
                existing.Add(pathList[i]);
            }
        }

        return existing;
    }

    public static async Task<bool> ExistsWithinAsync(
        string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var token = timeoutCts.Token;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => completion.TrySetCanceled(token));

        try
        {
            token.ThrowIfCancellationRequested();
            if (!_checks.TryWrite((path, completion)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }

            return await completion.Task;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static ChannelWriter<(string Path, TaskCompletionSource<bool> Completion)> StartChecks()
    {
        var queue = Channel.CreateBounded<(string Path, TaskCompletionSource<bool> Completion)>(QueueCapacity);
        for (var i = 0; i < MaxConcurrentChecks; i++)
        {
            _ = RunChecksAsync(queue.Reader);
        }

        return queue.Writer;
    }

    private static async Task RunChecksAsync(
        ChannelReader<(string Path, TaskCompletionSource<bool> Completion)> reader)
    {
        await foreach (var (path, completion) in reader.ReadAllAsync())
        {
            if (completion.Task.IsCompleted)
            {
                continue;
            }

            try
            {
                // Тайм-аут завершает ожидание, но следующий путь берём только после возврата File.Exists.
                _ = completion.TrySetResult(File.Exists(path));
            }
            catch (Exception ex)
            {
                _ = completion.TrySetException(ex);
            }
        }
    }
}
