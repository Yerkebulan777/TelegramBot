using System.Threading.Channels;

namespace TelegramBot.Core.Helpers;

/// <summary>
/// Ограничивает ожидание и число одновременных SMB-операций (<see cref="File.Exists"/>, проверка свежести экспорта).
/// </summary>
public static class FileExistence
{
    private const int MaxConcurrentChecks = 8;
    private const int QueueCapacity = 80;
    private static readonly ChannelWriter<Action> _checks = StartChecks();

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

    /// <summary>Проверяет наличие файлов и за один SMB-вызов читает их <c>LastWriteTimeUtc</c>.</summary>
    public static async Task<List<(string Path, DateTime LastWriteTimeUtc)>> ExistingPathsWithWriteTimesUtcAsync(
        IEnumerable<string> paths, TimeSpan perPathTimeout, CancellationToken cancellationToken)
    {
        var pathList = paths.ToArray();
        var writeTimes = new DateTime?[pathList.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, pathList.Length),
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentChecks, CancellationToken = cancellationToken },
            async (index, ct) => writeTimes[index] = await RunWithinAsync(
                () => TryGetExistingWriteTimeUtc(pathList[index]),
                perPathTimeout,
                fallbackOnTimeout: null,
                ct));

        var existing = new List<(string Path, DateTime LastWriteTimeUtc)>();
        for (var i = 0; i < pathList.Length; i++)
        {
            if (writeTimes[i] is { } writeTimeUtc)
            {
                existing.Add((pathList[i], writeTimeUtc));
            }
        }

        return existing;
    }

    public static Task<bool> ExistsWithinAsync(
        string path, TimeSpan timeout, CancellationToken cancellationToken) =>
        RunWithinAsync(() => File.Exists(path), timeout, fallbackOnTimeout: false, cancellationToken);

    /// <summary>Выполняет синхронную SMB-операцию в общем ограниченном пуле воркеров.</summary>
    public static async Task<T> RunWithinAsync<T>(
        Func<T> operation, TimeSpan timeout, T fallbackOnTimeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var token = timeoutCts.Token;
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => completion.TrySetCanceled(token));

        void Execute()
        {
            if (completion.Task.IsCompleted)
            {
                return;
            }

            try
            {
                // Тайм-аут завершает ожидание, но следующий элемент берём только после возврата SMB-вызова.
                _ = completion.TrySetResult(operation());
            }
            catch (Exception ex)
            {
                _ = completion.TrySetException(ex);
            }
        }

        try
        {
            token.ThrowIfCancellationRequested();
            if (!_checks.TryWrite(Execute))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return fallbackOnTimeout;
            }

            return await completion.Task;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return fallbackOnTimeout;
        }
    }

    private static DateTime? TryGetExistingWriteTimeUtc(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.LastWriteTimeUtc : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ChannelWriter<Action> StartChecks()
    {
        var queue = Channel.CreateBounded<Action>(QueueCapacity);
        for (var i = 0; i < MaxConcurrentChecks; i++)
        {
            _ = RunChecksAsync(queue.Reader);
        }

        return queue.Writer;
    }

    private static async Task RunChecksAsync(ChannelReader<Action> reader)
    {
        await foreach (var work in reader.ReadAllAsync())
        {
            work();
        }
    }
}
