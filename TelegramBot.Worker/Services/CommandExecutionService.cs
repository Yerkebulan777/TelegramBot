using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Diagnostics;
using TelegramBot.Core.Config;
using TelegramBot.Core.Helpers;
using TelegramBot.Data;
using TelegramBot.BimLib.Monitor;

namespace TelegramBot.Worker.Services;

/// <summary>
/// Единственный цикл очереди PostgreSQL; выполнение делегирует <see cref="CommandOrchestrator"/>.
/// Очистка lease предшествует claim; мониторинг процессов работает независимо.
/// </summary>
public sealed class CommandExecutionService(
    CommandDataService commandDataService,
    CommandOrchestrator orchestrator,
    ProcessRunner processRunner,
    PowerActionService powerActionService,
    SchemaReadyGate schemaReadyGate,
    IOptions<WorkerOptions> workerOptions,
    ILogger<CommandExecutionService> logger,
    DialogDismisser dialogDismisser,
    IHostApplicationLifetime lifetime) : BackgroundService
{
    private const int ShutdownBudgetSeconds = 30;
    private const int TaskWaitTimeoutSeconds = 15;
    private const int DefaultCleanupIntervalSeconds = 300;
    // Меньше countdown перезагрузки: drain обязан закончиться раньше, чем Windows закроет процессы.
    private const int PowerDrainBudgetSeconds = 25;

    private readonly ConcurrentDictionary<int, DateTime> _unresponsiveSince = new();

    private readonly WorkerOptions _workerOptions = workerOptions.Value;

    private CancellationTokenSource? _shutdownCts;
    private Task? _processMonitorTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pollSeconds = _workerOptions.FallbackPollingIntervalSeconds > 0
            ? _workerOptions.FallbackPollingIntervalSeconds : 1;
        logger.LogInformation("Worker start: maxC={MaxConcurrentCommands}, poll={PollSeconds}s",
            _workerOptions.MaxConcurrentCommands, pollSeconds);
        await schemaReadyGate.WaitAsync(stoppingToken);

        var workerLock = await commandDataService.TryAcquireWorkerProcessLockAsync(stoppingToken);
        if (workerLock is null)
        {
            logger.LogCritical("Another Worker instance already holds the database worker lock; stopping this instance");
            lifetime.StopApplication();
            return;
        }

        _shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _processMonitorTask = StartPeriodicBackgroundTaskAsync();

        var nextCleanup = DateTime.MinValue;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (DateTime.UtcNow >= nextCleanup)
                    {
                        await commandDataService.ReleaseExpiredLeasesAsync(_workerOptions.MaxRetries);
                        // Первый тик — сразу после schema gate: рестарт Worker не замораживает
                        // прерванные команды до lease-таймаута; повторы закрывают окно умирающего дерева /end.
                        await ReleaseDeadProcessLeasesAsync(stoppingToken);
                        nextCleanup = DateTime.UtcNow.AddSeconds(_workerOptions.CleanupIntervalSeconds > 0
                            ? _workerOptions.CleanupIntervalSeconds
                            : DefaultCleanupIntervalSeconds);
                    }

                    // Действие над питанием — до claim: пока идёт countdown перезагрузки, новые команды не забираются.
                    await powerActionService.PollAsync(DrainRunningCommandsAsync, stoppingToken);
                    if (!powerActionService.IsCountdownActive)
                    {
                        await orchestrator.TriggerDrainAsync(stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Queue poll failed: retry in {PollSeconds}s", pollSeconds);
                }

                // A delay after each attempt also bounds retries when PostgreSQL is unavailable.
                await Task.Delay(TimeSpan.FromSeconds(pollSeconds), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal host shutdown.
        }
        finally
        {
            await PerformGracefulShutdownAsync();
            await workerLock.DisposeAsync();
        }

        logger.LogInformation("Worker stop");
    }

    /// <summary>
    /// Мониторинг процессов на <see cref="PeriodicLoop"/>.
    /// </summary>
    private Task StartPeriodicBackgroundTaskAsync()
    {
        var ct = _shutdownCts!.Token;
        return Task.Run(async () =>
        {
            var intervalSeconds = _workerOptions.ProcessMonitorIntervalSeconds > 0
                ? RoundUpTo30Seconds(_workerOptions.ProcessMonitorIntervalSeconds) : 0;
            if (intervalSeconds <= 0)
            {
                logger.LogWarning("Process monitor disabled: interval={IntervalSeconds}s", intervalSeconds);
                return;
            }

            await PeriodicLoop.RunAsync(
                TimeSpan.FromSeconds(intervalSeconds),
                CheckProcessesHealthAsync,
                ex => logger.LogError(ex, "Error in {Cycle}", "process monitor"),
                ct,
                runOnStart: false);
        });
    }

    private async Task CheckProcessesHealthAsync(CancellationToken ct)
    {
        var thresholdSeconds = Math.Max(
            RoundUpTo30Seconds(_workerOptions.UnresponsiveThresholdSeconds),
            RoundUpTo30Seconds(_workerOptions.ProcessMonitorIntervalSeconds));

        // Чистим «висячие» записи: команда могла завершиться, пока числилась NotResponding, и
        // выйти из ActiveProcesses между тиками монитора — иначе запись остаётся в _unresponsiveSince навсегда.
        var activeIds = processRunner.ActiveProcesses.Select(p => p.Key).ToHashSet();
        foreach (var staleCommandId in _unresponsiveSince.Keys.Where(id => !activeIds.Contains(id)).ToList())
        {
            _ = _unresponsiveSince.TryRemove(staleCommandId, out _);
        }

        dialogDismisser.PruneInactiveCommands(activeIds);

        foreach (var (commandId, process) in processRunner.ActiveProcesses)
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                _ = _unresponsiveSince.TryRemove(commandId, out _);
                continue;
            }

            try
            {
                var responding = true;
                var memoryMb = 0L;
                var duration = TimeSpan.Zero;
                try
                {
                    responding = process.Responding;
                    memoryMb = process.WorkingSet64 / (1024 * 1024);
                    duration = DateTime.UtcNow - process.StartTime.ToUniversalTime();
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Health check fail: Command#{CommandId} pid={ProcessId}",
                        commandId, process.Id);
                }

                if (!responding)
                {
                    var since = _unresponsiveSince.GetOrAdd(commandId, _ => DateTime.UtcNow);
                    var stuckFor = DateTime.UtcNow - since;
                    if (stuckFor.TotalSeconds >= thresholdSeconds)
                    {
                        logger.LogWarning(
                            "Not responding: id={Id}, pid={Pid}, stuck={StuckFor}, mem={MemoryMb}MB, dur={Duration}",
                            commandId, process.Id, stuckFor, memoryMb, duration);
                    }
                }
                else if (_unresponsiveSince.TryRemove(commandId, out var since))
                {
                    logger.LogInformation(
                        "Responding again: id={Id}, pid={Pid}, stuck={StuckFor}",
                        commandId, process.Id, DateTime.UtcNow - since);
                }
                try
                {
                    if (await dialogDismisser.NeedsProcessKillAfterDismissAsync(commandId, (uint)process.Id, ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        await processRunner.KillTrackedProcessAsync(commandId, ct);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Dismiss dialogs fail: id={CommandId}", commandId);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Health fail: id={CommandId}", commandId);
            }
        }
    }

    private static int RoundUpTo30Seconds(int seconds) => Math.Max(30, ((seconds + 29) / 30) * 30);

    /// <summary>
    /// Команды в 'processing', чей BIM-процесс мёртв (жёсткий /end или crash), возвращаются в очередь
    /// немедленно, не дожидаясь lease-таймаута (185 мин). Живой процесс (осиротевший Revit) не трогаем —
    /// lease истечёт, команду закроет ResultFile. Собственные команды Worker исключаются: их процессы
    /// легально завершаются и закрываются ProcessRunner'ом, а HasExited в этот момент ещё true не говорит.
    /// </summary>
    private async Task ReleaseDeadProcessLeasesAsync(CancellationToken ct)
    {
        try
        {
            var processing = await commandDataService.GetProcessingLeasesAsync();
            // TrackedCommandIds (не ActiveProcesses): claim → Process.Start занимает до минуты
            // (подготовка + launch gate), и в этом окне команда обязана быть исключена из проверки.
            var trackedIds = processRunner.TrackedCommandIds.ToHashSet();
            foreach (var (commandId, lease, pid) in processing)
            {
                ct.ThrowIfCancellationRequested();
                if (trackedIds.Contains(commandId) || IsProcessAlive(pid))
                {
                    continue;
                }

                try
                {
                    var newRetryCount = await commandDataService.RecoverDeadProcessLeaseAsync(
                        commandId, lease, pid, _workerOptions.MaxRetries);
                    if (newRetryCount is not null)
                    {
                        logger.LogInformation(
                            "Startup lease release: id={CommandId}, pid={ProcessId}, retry={RetryCount}",
                            commandId, pid, newRetryCount);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Startup lease release fail: id={CommandId}", commandId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown до завершения recovery: остаток закроет lease-таймаут или следующий старт.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Startup lease recovery fail");
        }
    }

    // ProcessId машинно-локален: предполагается один Worker на БД (иначе PID с другой машины совпадёт с местным).
    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Exception)
        {
            // Недоступный процесс считаем живым: безопаснее дождаться lease-таймаута.
            return true;
        }
    }

    private async Task PerformGracefulShutdownAsync()
    {
        logger.LogInformation("Shutdown...");

        using var shutdownBudgetCts = new CancellationTokenSource(TimeSpan.FromSeconds(ShutdownBudgetSeconds));
        var shutdownStartedAt = DateTime.UtcNow;

        if (_shutdownCts != null)
        {
            await _shutdownCts.CancelAsync();
        }

        try
        {
            await processRunner.KillAllTrackedAsync(shutdownBudgetCts.Token);
        }
        catch (OperationCanceledException) when (shutdownBudgetCts.IsCancellationRequested)
        {
            logger.LogWarning("Shutdown kill >{BudgetSeconds}s", ShutdownBudgetSeconds);
        }

        int Remaining() => Math.Max(1, ShutdownBudgetSeconds - (int)(DateTime.UtcNow - shutdownStartedAt).TotalSeconds);
#pragma warning disable VSTHRD003
        await WaitForTasksAsync(_processMonitorTask, "Process monitor", shutdownBudgetCts.Token, Math.Min(TaskWaitTimeoutSeconds, Remaining()));
        await WaitForTasksAsync(null, "Running tasks", shutdownBudgetCts.Token, Math.Min(TaskWaitTimeoutSeconds, Remaining()));
#pragma warning restore VSTHRD003

        await processRunner.ReleaseClaimedLeasesOnShutdownAsync();

        _shutdownCts?.Dispose();

        logger.LogInformation("Shutdown done");
    }

    /// <summary>
    /// Останавливает текущие команды ради действия над питанием: kill деревьев, ожидание исходов, отпускание
    /// оставшихся lease — шаги shutdown, но без остановки хоста и монитора. Прерванные команды уходят в retry (§5)
    /// и запускаются снова после включения.
    /// </summary>
    private async Task DrainRunningCommandsAsync(CancellationToken cancellationToken)
    {
        var startedAt = DateTime.UtcNow;
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(TimeSpan.FromSeconds(PowerDrainBudgetSeconds));

        try
        {
            await processRunner.KillAllTrackedAsync(budgetCts.Token);
        }
        catch (OperationCanceledException) when (budgetCts.IsCancellationRequested)
        {
            logger.LogWarning("Power drain kill >{BudgetSeconds}s", PowerDrainBudgetSeconds);
        }

        var remaining = Math.Max(1, PowerDrainBudgetSeconds - (int)(DateTime.UtcNow - startedAt).TotalSeconds);
#pragma warning disable VSTHRD003
        await WaitForTasksAsync(null, "Running tasks", budgetCts.Token, Math.Min(TaskWaitTimeoutSeconds, remaining));
#pragma warning restore VSTHRD003
        await processRunner.ReleaseClaimedLeasesOnShutdownAsync();
        logger.LogInformation("Power drain done: elapsed={ElapsedSeconds}s", (int)(DateTime.UtcNow - startedAt).TotalSeconds);
    }

    private async Task WaitForTasksAsync(Task? single, string name, CancellationToken token, int timeoutSeconds)
    {
        if (token.IsCancellationRequested)
        {
            logger.LogWarning("{Name} skip: budget exhausted", name);
            return;
        }

        try
        {
            if (single != null)
            {
                await single.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds), token);
            }
            else
            {
                var tasks = orchestrator.SnapshotRunningTasks();

                if (tasks.Length == 0)
                {
                    return;
                }

                logger.LogInformation("Wait {Timeout}s for {Count} task(s)", timeoutSeconds, tasks.Length);
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(timeoutSeconds), token);
            }
        }
        catch (TimeoutException)
        {
            var unfinished = single != null
                ? !single.IsCompleted ? 1 : 0
                : orchestrator.RunningTaskCount;
            logger.LogWarning("{Name}: {Count} unfinished ({Timeout}s)", name, unfinished, timeoutSeconds);
        }
        catch (OperationCanceledException)
        {
            // штатное завершение
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Name} shutdown fail", name);
        }
    }
}
