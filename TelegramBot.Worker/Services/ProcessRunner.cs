using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Diagnostics;
using TelegramBot.Core.Config;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Data;
using TelegramBot.Worker.Helpers;

namespace TelegramBot.Worker.Services;

/// <summary>
/// Координирует запуск, ожидание и обработку результатов внешних процессов.
/// </summary>
public sealed class ProcessRunner(
    CommandHandoff commandHandoff,
    ProcessLaunchGate launchGate,
    OutputCollector outputCollector,
    CommandDataService commandDataService,
    IOptions<WorkerOptions> workerOptions,
    ILogger<ProcessRunner> logger)
{
    private readonly WorkerOptions _workerOptions = workerOptions.Value;

    private sealed class TrackedCommand(long lease)
    {
        public long Lease { get; } = lease;
        public Process? Process { get; set; }
    }

    private readonly ConcurrentDictionary<int, TrackedCommand> _tracked = new();
    private const int PerProcessKillTimeoutSeconds = 10;
    private const int StreamDrainTimeoutMs = 10_000;
    private const int ShutdownLeaseRetryDelaySeconds = 15;
    private const int RevitOpenRetryDelaySeconds = 10;

    /// <summary>Снимок запущенных процессов для health-мониторинга и shutdown kill.</summary>
    public IEnumerable<KeyValuePair<int, Process>> ActiveProcesses
    {
        get
        {
            foreach (var (commandId, tracked) in _tracked)
            {
                if (tracked.Process is { } process)
                {
                    yield return new KeyValuePair<int, Process>(commandId, process);
                }
            }
        }
    }

    /// <summary>Все команды, которыми владеет живой RunAsync — от claim до закрытия, с процессом или без.</summary>
    public IEnumerable<int> TrackedCommandIds => _tracked.Keys;

    /// <summary>
    /// Полный цикл выполнения одной команды: подготовка → запуск → ожидание → retry/fail.
    /// </summary>
    public async Task RunAsync(PendingCommand cmd, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var handoff = commandHandoff.ForCommand(cmd);
        Process? process = null;
        _tracked[cmd.CommandId] = new TrackedCommand(cmd.Lease);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(_workerOptions.ProcessTimeoutMinutes));
        var timeoutToken = timeoutCts.Token;

        var removeArtifacts = false;
        try
        {
            try
            {
                var previousResult = await handoff.ReadResultAsync(null, sw, timeoutToken);
                if (previousResult is not null)
                {
                    logger.LogInformation(
                        "Applying saved plugin result without relaunch: id={CommandId}, corr={CorrelationId}",
                        cmd.CommandId, cmd.CorrelationId);
                    removeArtifacts = await ApplyCommandResultAsync(cmd, previousResult, sw);
                    return;
                }

                var (startInfo, preparationError) = await handoff.PrepareAsync(timeoutToken);
                if (startInfo is null)
                {
                    removeArtifacts = await CompleteCommandAsync(cmd, Statuses.Failed, preparationError);
                    return;
                }

                process = await StartProcessAsync(cmd, startInfo, timeoutToken);
                if (process is null)
                {
                    return;
                }

                removeArtifacts = await WaitAndHandleResultAsync(cmd, process, handoff, sw, timeoutToken);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Timeout — не shutdown
                removeArtifacts = await HandleTimeoutAsync(cmd, process, handoff, sw, ct);
                return;
            }
            catch (OperationCanceledException)
            {
                // Shutdown: tracking остаётся, пока CommandExecutionService не убьёт процессы и не отпустит lease.
                throw;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not CommandPersistenceException)
            {
                // Для исключения при запуске процесса передаём exitCode = null — классификация по типу исключения
                removeArtifacts = await HandleFailureAsync(cmd, ex.Message, sw, ex: ex);
                return;
            }
        }
        catch (CommandPersistenceException ex)
        {
            logger.LogError(ex, "Persistence after BIM work: id={CommandId}, corr={CorrelationId}",
                cmd.CommandId, cmd.CorrelationId);
            await ReleaseLeaseAfterPersistenceFailureAsync(cmd);
        }
        finally
        {
            if (removeArtifacts && !ct.IsCancellationRequested)
            {
                handoff.Cleanup();
            }

            // На shutdown tracking держит CommandExecutionService (kill + release lease).
            if (!ct.IsCancellationRequested && _tracked.TryRemove(cmd.CommandId, out var tracked))
            {
                tracked.Process?.Dispose();
            }
        }
    }

    /// <summary>Запускает процесс по конфигурации команды и регистрирует его в tracking.</summary>
    private async Task<Process?> StartProcessAsync(PendingCommand cmd, ProcessStartInfo startInfo, CancellationToken ct)
    {
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            await StartAndTrackAsync(cmd, process, ct);

            logger.LogInformation(
                "Process started: cmd={Cmd}, id={Id}, corr={CorrelationId}, pid={Pid}, attempt={Attempt}",
                cmd.CommandText, cmd.CommandId, cmd.CorrelationId, process.Id, cmd.RetryCount + 1);
        }
        catch
        {
            process.Dispose();
            throw;
        }

        using var sqlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sqlCts.CancelAfter(TimeSpan.FromSeconds(5));
        var published = await commandDataService.MarkProcessStartedAndNotifyOnceAsync(
            cmd.CommandId, cmd.Lease, process.Id, sqlCts.Token);
        if (published is false)
        {
            logger.LogWarning("Process start rejected by lease: id={CommandId}, pid={ProcessId}", cmd.CommandId, process.Id);
            _ = await ProcessKillHelper.KillAsync(process, TimeSpan.FromSeconds(PerProcessKillTimeoutSeconds), logger, cmd.CommandId);
            return null;
        }

        return process;
    }

    /// <summary>Ожидает завершения процесса, собирает stdout/stderr с ограничением размера.
    /// Использует потоковую обработку для предотвращения переполнения памяти.
    /// После выхода процесса пробует прочитать result-файл от плагина.
    /// </summary>
    private async Task<bool> WaitAndHandleResultAsync(
        PendingCommand cmd, Process process, CommandHandoff.Attempt handoff, Stopwatch sw, CancellationToken ct)
    {
        using var outputSubscription = new OutputCollector.ProcessOutputCapture(process);

        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(ct);
            await DrainRedirectedOutputAsync(cmd, process);
        }
        finally
        {
            outputSubscription.Dispose();
        }

        sw.Stop();
        outputCollector.LogOutput(cmd, outputSubscription.Output, outputSubscription.Error, outputSubscription.OutputTruncated, outputSubscription.ErrorTruncated);

        var commandResult = await handoff.ReadResultAsync(process, sw, ct)
            ?? throw new InvalidOperationException("A finished process must have an outcome.");
        return await ApplyCommandResultAsync(cmd, commandResult, sw);
    }

    /// <summary>
    /// Обрабатывает таймаут процесса: убивает процесс; сохранённый успех плагина → Done, иначе Failed.
    /// </summary>
    /// <remarks>
    /// Таймаут intentionally идёт в Failed напрямую, минуя классификатор и retry-механизм
    /// (в отличие от crash-исключения, который ретраится). Причина: <see cref="WorkerOptions.ProcessTimeoutMinutes"/>
    /// по умолчанию 180 минут (3 ч) — повтор такой задачи ещё 5 раз обойдётся в 15 часов CPU.
    /// Типичные причины таймаута (зависший сетевой диск, modal dialog) классифицируются как transient,
    /// но стоимость retry непропорциональна выгоде. Если потребуется retry-семантика для таймаута —
    /// пускать эту ветку через HandleFailureAsync (isPermanent: false).
    /// </remarks>
    private async Task<bool> HandleTimeoutAsync(
        PendingCommand cmd, Process? process, CommandHandoff.Attempt handoff, Stopwatch sw, CancellationToken ct)
    {
        sw.Stop();

        if (process != null && !process.HasExited)
        {
            logger.LogWarning("Kill timeout: id={Id}, corr={CorrelationId}, pid={Pid}, elapsed={Elapsed:F1}s",
                cmd.CommandId, cmd.CorrelationId, process.Id, sw.Elapsed.TotalSeconds);
            _ = await ProcessKillHelper.KillAsync(process, TimeSpan.FromSeconds(PerProcessKillTimeoutSeconds), logger, cmd.CommandId);
        }

        // Плагин мог записать успех и зависнуть на закрытии. Без process ответ не от этого запуска.
        if (process is not null && await handoff.ReadResultAsync(null, sw, ct) is { IsSuccess: true } saved)
        {
            logger.LogWarning("Timeout after success, result applied: id={CommandId}, corr={CorrelationId}",
                cmd.CommandId, cmd.CorrelationId);
            return await ApplyCommandResultAsync(cmd, saved, sw);
        }

        logger.LogError("Timeout: id={CommandId}, cmd={Cmd}, corr={CorrelationId}, to={Timeout}m, elapsed={Elapsed:F1}s",
            cmd.CommandId, cmd.CommandText, cmd.CorrelationId, _workerOptions.ProcessTimeoutMinutes, sw.Elapsed.TotalSeconds);

        return await CompleteCommandAsync(cmd, Statuses.Failed,
            errorMessage: $"Process timed out after {_workerOptions.ProcessTimeoutMinutes} min");
    }

    /// <summary>
    /// Sync WaitForExit после WaitForExitAsync дочитывает redirected stdout/stderr.
    /// Без timeout дочерние процессы могут держать pipe бесконечно.
    /// </summary>
    private async Task DrainRedirectedOutputAsync(PendingCommand cmd, Process process)
    {
        if (process.WaitForExit(StreamDrainTimeoutMs))
        {
            return;
        }

        logger.LogWarning(
            "Process output drain timed out: id={CommandId}, pid={Pid}",
            cmd.CommandId, process.Id);
        _ = await ProcessKillHelper.KillAsync(
            process,
            TimeSpan.FromSeconds(PerProcessKillTimeoutSeconds),
            logger,
            cmd.CommandId);
        if (!process.WaitForExit(StreamDrainTimeoutMs))
        {
            logger.LogWarning(
                "Process output drain still blocked after kill: id={CommandId}",
                cmd.CommandId);
        }
    }

    /// <summary>Убивает tracked-процесс команды (диалоги, которые DialogDismisser не закрыл).</summary>
    public async Task KillTrackedProcessAsync(int commandId, CancellationToken cancellationToken = default)
    {
        if (!_tracked.TryGetValue(commandId, out var tracked) || tracked.Process is not { } process)
        {
            return;
        }

        if (process.HasExited)
        {
            return;
        }

        logger.LogWarning("Kill tracked process: id={CommandId}, pid={Pid}", commandId, process.Id);
        _ = await ProcessKillHelper.KillAsync(
            process,
            TimeSpan.FromSeconds(PerProcessKillTimeoutSeconds),
            logger,
            commandId,
            cancellationToken);
    }

    /// <summary>Параллельно убивает все tracked-процессы. Ошибка одного PID не отменяет остальные.</summary>
    public async Task KillAllTrackedAsync(CancellationToken cancellationToken)
    {
        var commandIds = _tracked.Keys.ToArray();
        logger.LogInformation("Shutdown kill: tracked={Count}", commandIds.Length);
        if (commandIds.Length == 0)
        {
            return;
        }

        await Task.WhenAll(commandIds.Select(async commandId =>
        {
            try
            {
                await KillTrackedProcessAsync(commandId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Kill error: id={CommandId}", commandId);
            }
        }));
    }

    /// <summary>
    /// После kill на shutdown возвращает оставшиеся claimed команды в pending без инкремента RetryCount.
    /// </summary>
    public async Task ReleaseClaimedLeasesOnShutdownAsync()
    {
        var nextRetryAt = DateTime.UtcNow.AddSeconds(ShutdownLeaseRetryDelaySeconds);
        foreach (var (commandId, tracked) in _tracked.ToArray())
        {
            try
            {
                var released = await commandDataService.ReleaseClaimedLeaseAsync(
                    commandId, tracked.Lease, nextRetryAt, "Worker shutdown");
                if (released)
                {
                    logger.LogInformation("Shutdown released lease: id={CommandId}", commandId);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Shutdown lease release failed: id={CommandId}", commandId);
            }
            finally
            {
                if (_tracked.TryRemove(commandId, out var removed))
                {
                    removed.Process?.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Планирует retry (для ProcessCrashError) или помечает команду как Failed (для InvalidFileError).
    /// </summary>
    private async Task<bool> HandleFailureAsync(
        PendingCommand cmd,
        string errorMessage,
        Stopwatch sw,
        int? exitCode = null,
        Exception? ex = null,
        ResultAnalyzer.CommandResult.FailureDisposition failureDisposition = ResultAnalyzer.CommandResult.FailureDisposition.Classify)
    {
        sw.Stop();

        if (failureDisposition == ResultAnalyzer.CommandResult.FailureDisposition.RetryRevitOpenOnce)
        {
            if (cmd.RetryCount == 0)
            {
                DateTime nextRetryAt = DateTime.UtcNow.AddSeconds(RevitOpenRetryDelaySeconds);
                var newRetryCount = await TryScheduleRetryAsync(cmd, nextRetryAt, errorMessage);
                if (newRetryCount is null)
                {
                    return false;
                }
                logger.LogWarning(
                    "Revit open retry scheduled: cmd={Cmd}, id={Id}, corr={CorrelationId}, attempt={Attempt}, retryAt={Next:O}, ms={ElapsedMs}, err={Msg}",
                    cmd.CommandText, cmd.CommandId, cmd.CorrelationId, newRetryCount, nextRetryAt, sw.ElapsedMilliseconds, errorMessage);
                return true;
            }

            const string retryFailureSuffix = " Автоматическая повторная попытка открытия модели также завершилась неудачей.";
            string finalErrorMessage = errorMessage + retryFailureSuffix;
            logger.LogError(
                "Revit open retry exhausted: cmd={Cmd}, id={Id}, corr={CorrelationId}, attempt={Attempt}, ms={ElapsedMs}, err={Msg}",
                cmd.CommandText, cmd.CommandId, cmd.CorrelationId, cmd.RetryCount + 1, sw.ElapsedMilliseconds, finalErrorMessage);
            return await CompleteCommandAsync(cmd, Statuses.Failed, errorMessage: finalErrorMessage);
        }

        if (failureDisposition == ResultAnalyzer.CommandResult.FailureDisposition.PermanentPlugin)
        {
            // Валидный result.xml status=Failed — плагин осознанно записал ошибку: permanent, retry бессмысленен.
            logger.LogInformation("Plugin permanent fail (no retry): cmd={Cmd}, id={Id}, corr={CorrelationId}, ms={ElapsedMs}, err={Msg}",
                cmd.CommandText, cmd.CommandId, cmd.CorrelationId, sw.ElapsedMilliseconds, errorMessage);
            return await CompleteCommandAsync(cmd, Statuses.Failed, errorMessage: errorMessage);
        }

        var isPermanent = IsPermanentFailure(errorMessage, ex);

        // Лог решения классификатора — развилка retry/Failed: по exitCode, типу исключения или паттерну текста.
        logger.LogInformation("Classify: cmd={Cmd}, id={Id}, corr={CorrelationId}, attempt={Attempt}/{Max}, exit={ExitCode}, permanent={IsPermanent}, err={Msg}",
            cmd.CommandText, cmd.CommandId, cmd.CorrelationId, cmd.RetryCount + 1, _workerOptions.MaxRetries, ExitCodeFormatter.Format(exitCode), isPermanent, errorMessage);

        if (isPermanent)
        {
            var written = await CompleteCommandAsync(cmd, Statuses.Failed, errorMessage: errorMessage);
            logger.LogError(ex, "Permanent fail: cmd={Cmd}, id={Id}, corr={CorrelationId}, exit={ExitCode}, ms={ElapsedMs}, err={Msg}",
                cmd.CommandText, cmd.CommandId, cmd.CorrelationId, ExitCodeFormatter.Format(exitCode), sw.ElapsedMilliseconds, errorMessage);
            return written;
        }
        else if (cmd.RetryCount < _workerOptions.MaxRetries)
        {
            var baseDelay = _workerOptions.RetryDelayBaseSeconds * (1 << cmd.RetryCount);
            var jitterSeconds = Random.Shared.Next(0, _workerOptions.RetryDelayBaseSeconds);
            var nextRetryAt = DateTime.UtcNow.AddSeconds(baseDelay + jitterSeconds);
            var newRetryCount = await TryScheduleRetryAsync(cmd, nextRetryAt, errorMessage);
            if (newRetryCount is null)
            {
                return false;
            }
            logger.LogWarning(ex, "Retry: cmd={Cmd}, id={Id}, corr={CorrelationId}, attempt={Attempt}/{Max}, retryAt={Next:O}, exit={ExitCode}, ms={ElapsedMs}, err={Msg}",
                cmd.CommandText, cmd.CommandId, cmd.CorrelationId, newRetryCount, _workerOptions.MaxRetries,
                nextRetryAt, ExitCodeFormatter.Format(exitCode), sw.ElapsedMilliseconds, errorMessage);
            return true;
        }
        else
        {
            var written = await CompleteCommandAsync(cmd, Statuses.Failed, errorMessage: errorMessage);
            logger.LogError(ex, "Fail after retries: cmd={Cmd}, id={Id}, corr={CorrelationId}, attempt={Attempt}, exit={ExitCode}, ms={ElapsedMs}, err={Msg}",
                cmd.CommandText, cmd.CommandId, cmd.CorrelationId, cmd.RetryCount + 1, ExitCodeFormatter.Format(exitCode), sw.ElapsedMilliseconds, errorMessage);
            return written;
        }
    }

    private async Task<bool> CompleteCommandAsync(
        PendingCommand command, string status, string? errorMessage = null, string? exportFolder = null)
    {
        var (written, notified) = await commandDataService.CompleteCommandAndNotifyAsync(
            command, status, errorMessage: errorMessage, exportFolder: exportFolder);
        if (written)
        {
            logger.LogDebug(
                "Terminal command persisted: id={CommandId}, status={Status}, sessionCompletionNotified={SessionCompletionNotified}",
                command.CommandId, status, notified);
        }

        return written;
    }

    private void TrackStartedProcess(int commandId, Process process)
    {
        if (_tracked.TryGetValue(commandId, out var tracked))
        {
            tracked.Process = process;
        }
    }

    private async Task StartAndTrackAsync(PendingCommand cmd, Process process, CancellationToken ct)
    {
        void Start()
        {
            _ = process.Start();
            TrackStartedProcess(cmd.CommandId, process);
        }

        var gate = CommandTraits.GetLaunchGate(cmd.CommandText);
        if (gate == ProcessLaunchGateKind.None)
        {
            Start();
            return;
        }

        await launchGate.StartAsync(gate, cmd.CommandId, ct, Start);
    }

    private async Task ReleaseLeaseAfterPersistenceFailureAsync(PendingCommand cmd)
    {
        try
        {
            var released = await commandDataService.ReleaseClaimedLeaseAsync(
                cmd.CommandId,
                cmd.Lease,
                DateTime.UtcNow.AddSeconds(ShutdownLeaseRetryDelaySeconds),
                "Command persistence failed");
            if (released)
            {
                logger.LogInformation("Released lease after persistence failure: id={CommandId}", cmd.CommandId);
            }
        }
        catch (Exception releaseEx)
        {
            logger.LogWarning(releaseEx, "Lease release after persistence failure failed: id={CommandId}", cmd.CommandId);
        }
    }

    private async Task<bool> ApplyCommandResultAsync(
        PendingCommand cmd, ResultAnalyzer.CommandResult commandResult, Stopwatch sw)
    {
        if (commandResult.IsSuccess)
        {
            return await CompleteCommandAsync(
                cmd, Statuses.Done, errorMessage: commandResult.WarningMessage, exportFolder: commandResult.ExportFolder);
        }

        if (commandResult.IsCancelled)
        {
            return await CompleteCommandAsync(cmd, Statuses.Failed, errorMessage: commandResult.ErrorMessage);
        }

        if (commandResult.IsFailure)
        {
            return await HandleFailureAsync(
                cmd,
                commandResult.ErrorMessage!,
                sw,
                commandResult.ExitCode,
                failureDisposition: commandResult.Disposition);
        }

        return false;
    }

    private async Task<int?> TryScheduleRetryAsync(PendingCommand cmd, DateTime nextRetryAt, string errorMessage)
    {
        var retryCount = await commandDataService.ScheduleRetryAsync(
            cmd.CommandId, cmd.Lease, nextRetryAt, errorMessage);
        if (retryCount is null)
        {
            logger.LogWarning(
                "Retry not scheduled: id={CommandId} (lease mismatch or not processing)",
                cmd.CommandId);
        }

        return retryCount;
    }

    // ACL/UNC/access denied — transient retry, не этот список и не UnauthorizedAccessException.
    private static readonly string[] PermanentFailurePatterns =
    [
        "not found",
        "no such file",
        "invalid file",
        "file does not exist",
        "unsupported command:",
        "notimplemented:",
        "no such directory",
        "файл не найден",
        "не удается найти указанный файл",
        "не удаётся найти указанный файл",
        "путь не найден",
        "недопустимый файл",
        "неверный формат файла",
    ];

    private static bool IsPermanentFailure(string errorMessage, Exception? exception)
    {
        if (exception is FileNotFoundException or DirectoryNotFoundException or PathTooLongException)
        {
            return true;
        }

        var message = errorMessage.ToLowerInvariant();
        return PermanentFailurePatterns.Any(message.Contains);
    }

}
