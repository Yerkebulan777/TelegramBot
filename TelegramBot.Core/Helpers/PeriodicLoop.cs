namespace TelegramBot.Core.Helpers;

/// <summary>Общий цикл фоновых служб по <see cref="PeriodicTimer"/>.</summary>
public static class PeriodicLoop
{
    /// <summary>
    /// Выполняет <paramref name="cycle"/> каждые <paramref name="period"/> до остановки. Сбой цикла уходит
    /// в <paramref name="onError"/> и не прерывает расписание; остановка завершает метод без исключения.
    /// </summary>
    public static async Task RunAsync(
        TimeSpan period,
        Func<CancellationToken, Task> cycle,
        Action<Exception> onError,
        CancellationToken stoppingToken,
        bool runOnStart = true)
    {
        using var timer = new PeriodicTimer(period);
        try
        {
            if (!runOnStart)
            {
                _ = await timer.WaitForNextTickAsync(stoppingToken);
            }

            do
            {
                try
                {
                    await cycle(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    onError(ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
