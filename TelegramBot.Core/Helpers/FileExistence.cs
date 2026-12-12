namespace TelegramBot.Core.Helpers;

/// <summary>
/// <see cref="File.Exists"/> по UNC может зависнуть на SMB. Ограничиваем ожидание, не удерживая слот обработки.
/// </summary>
public static class FileExistence
{
    public static async Task<List<string>> ExistingPathsAsync(
        IEnumerable<string> paths, TimeSpan perPathTimeout, CancellationToken cancellationToken)
    {
        var pathList = paths.ToArray();
        var existingFlags = new bool[pathList.Length];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, pathList.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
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
        try
        {
            return await Task.Run(() => File.Exists(path), timeoutCts.Token).WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
