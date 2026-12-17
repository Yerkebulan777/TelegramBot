using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Diagnostics;
using TelegramBot.Core.Config;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Models;
using TelegramBot.Data;
using TelegramBot.Worker.Helpers;

namespace TelegramBot.Worker.Services;

/// <summary>
/// Управляет запуском, ожиданием и остановкой внешних процессов.
/// </summary>
public sealed class ProcessRunner(
    CommandHandoff commandHandoff,
    CommandOutcome commandOutcome,
    ProcessLaunchGate launchGate,
    OutputCollector outputCollector,
    CommandDataService commandDataService,
    IOptions<WorkerOptions> workerOptions,
    ILogger<ProcessRunner> logger)
{
    private readonly WorkerOptions _workerOptions = workerOptions.Value;

    private sealed class TrackedCommand(long lease)
    {
        private volatile Process? _process;

        public long Lease { get; } = lease;
        public Process? Process { get => _process; set => _process = value; }
    }

    private readonly ConcurrentDictionary<int, TrackedCommand> _tracked = new();
    private const int PerProcessKillTimeoutSeconds = 10;
    private const int StreamDrainTimeoutMs = 10_000;
    private const int ShutdownLeaseRetryDelaySeconds = 15;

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
        if (!_tracked.TryAdd(cmd.CommandId, new TrackedCommand(cmd.Lease)))
        {
            logger.LogError("Duplicate run for tracked command: id={CommandId}, corr={CorrelationId}", cmd.CommandId, cmd.CorrelationId);
            return;
        }

        // Таймаут процесса стартует после фактического Process.Start (см. ниже):
        // подготовка и очередь gate не должны съедать бюджет выполнения.
        var timeoutToken = ct;

        var outcomeWritten = false;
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
                    outcomeWritten = await commandOutcome.ApplyCommandResultAsync(cmd, previousResult, sw);
                    return;
                }

                var preparation = await handoff.PrepareAsync(timeoutToken);
                if (preparation.IsUpToDate)
                {
                    outcomeWritten = await commandOutcome.CompleteCommandAsync(
                        cmd, Statuses.Done, exportFolder: preparation.ExportFolder, isUpToDate: true);
                    return;
                }

                if (preparation.StartInfo is null)
                {
                    outcomeWritten = await commandOutcome.CompleteCommandAsync(cmd, Statuses.Failed, preparation.ErrorMessage);
                    return;
                }

                var started = await StartProcessAsync(cmd, preparation.StartInfo, timeoutToken);
                if (started is null)
                {
                    return;
                }

                process = started.Value.Process;
                using var processTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                processTimeoutCts.CancelAfter(TimeSpan.FromMinutes(_workerOptions.ProcessTimeoutMinutes));
                outcomeWritten = await WaitAndHandleResultAsync(cmd, process, started.Value.Capture, handoff, sw, processTimeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Timeout — не shutdown
                outcomeWritten = await HandleTimeoutAsync(cmd, process, handoff, sw, ct);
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
                outcomeWritten = await commandOutcome.HandleFailureAsync(cmd, ex.Message, sw, ex: ex);
                return;
            }
        }
        catch (CommandPersistenceException ex)
        {
            logger.LogError(ex, "Persistence after BIM work: id={CommandId}, corr={CorrelationId}",
                cmd.CommandId, cmd.CorrelationId);
            await commandOutcome.ReleaseLeaseAfterPersistenceFailureAsync(cmd);
        }
        finally
        {
            CommandOutcome.CleanupArtifacts(handoff, outcomeWritten, ct);

            // На shutdown tracking держит CommandExecutionService (kill + release lease).
            if (!ct.IsCancellationRequested && _tracked.TryRemove(cmd.CommandId, out var tracked))
            {
                tracked.Process?.Dispose();
            }
        }
    }

    /// <summary>Запускает процесс по конфигурации команды и регистрирует его в tracking.</summary>
    private async Task<(Process Process, OutputCollector.ProcessOutputCapture Capture)?> StartProcessAsync(PendingCommand cmd, ProcessStartInfo startInfo, CancellationToken ct)
    {
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        OutputCollector.ProcessOutputCapture? capture = null;
        try
        {
            await StartAndTrackAsync(cmd, process, ct);

            logger.LogInformation(
                "Process started: cmd={Cmd}, id={Id}, corr={CorrelationId}, pid={Pid}, attempt={Attempt}",
                cmd.CommandText, cmd.CommandId, cmd.CorrelationId, process.Id, cmd.RetryCount + 1);

            // Начинаем дренировать вывод сразу: иначе запись PID в БД (до 5 с) оставит pipe без читателя.
            capture = new OutputCollector.ProcessOutputCapture(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch
        {
            capture?.Dispose();
            bool startedProcess;
            try { startedProcess = !process.HasExited; }
            catch { startedProcess = false; }

            if (startedProcess)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    _ = process.WaitForExit(5000);
                }
                catch (Exception killEx)
                {
                    logger.LogWarning(killEx, "Kill started process after start failure: id={CommandId}", cmd.CommandId);
                }
            }

            process.Dispose();
            throw;
        }

        using var sqlCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sqlCts.CancelAfter(TimeSpan.FromSeconds(5));
        var published = await commandDataService.MarkProcessStartedAndNotifyOnceAsync(
            cmd.CommandId, cmd.Lease, process.Id, sqlCts.Token);
        if (published != true)
        {
            logger.LogWarning("Process start rejected or unconfirmed: id={CommandId}, pid={ProcessId}", cmd.CommandId, process.Id);
            capture.Dispose();
            var killed = await ProcessKillHelper.KillAsync(process, TimeSpan.FromSeconds(PerProcessKillTimeoutSeconds), logger, cmd.CommandId);
            if (!killed)
            {
                logger.LogError("Rejected process could not be killed: id={CommandId}, pid={ProcessId}", cmd.CommandId, process.Id);
            }

            return null;
        }

        return (process, capture);
    }

    /// <summary>Ожидает завершения процесса, собирает stdout/stderr с ограничением размера.
    /// Использует потоковую обработку для предотвращения переполнения памяти.
    /// После выхода процесса пробует прочитать result-файл от плагина.
    /// </summary>
    private async Task<bool> WaitAndHandleResultAsync(
        PendingCommand cmd, Process process, OutputCollector.ProcessOutputCapture outputSubscription, CommandHandoff.Attempt handoff, Stopwatch sw, CancellationToken ct)
    {
        using var captureOwner = outputSubscription;

        try
        {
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
        return await commandOutcome.ApplyCommandResultAsync(cmd, commandResult, sw);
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

        var processKilled = true;
        if (process != null && !process.HasExited)
        {
            logger.LogWarning("Kill timeout: id={Id}, corr={CorrelationId}, pid={Pid}, elapsed={Elapsed:F1}s",
                cmd.CommandId, cmd.CorrelationId, process.Id, sw.Elapsed.TotalSeconds);
            processKilled = await ProcessKillHelper.KillAsync(process, TimeSpan.FromSeconds(PerProcessKillTimeoutSeconds), logger, cmd.CommandId);
        }

        // Плагин мог записать успех и зависнуть на закрытии. Без process ответ не от этого запуска.
        if (process is not null && await handoff.ReadResultAsync(null, sw, ct) is { IsSuccess: true } saved)
        {
            logger.LogWarning("Timeout after success, result applied: id={CommandId}, corr={CorrelationId}",
                cmd.CommandId, cmd.CorrelationId);
            return await commandOutcome.ApplyCommandResultAsync(cmd, saved, sw);
        }

        if (!processKilled)
        {
            // Процесс жив: не освобождаем partition под второй Revit. Lease/dead-process recovery закроет позже.
            logger.LogError("Timeout kill failed, command left processing: id={CommandId}, pid={ProcessId}", cmd.CommandId, process!.Id);
            return false;
        }

        logger.LogError("Timeout: id={CommandId}, cmd={Cmd}, corr={CorrelationId}, to={Timeout}m, elapsed={Elapsed:F1}s",
            cmd.CommandId, cmd.CommandText, cmd.CorrelationId, _workerOptions.ProcessTimeoutMinutes, sw.Elapsed.TotalSeconds);

        return await commandOutcome.CompleteCommandAsync(cmd, Statuses.Failed,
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
        var killed = await ProcessKillHelper.KillAsync(
            process,
            TimeSpan.FromSeconds(PerProcessKillTimeoutSeconds),
            logger,
            cmd.CommandId);
        if (!killed)
        {
            logger.LogError("Process output drain kill failed: id={CommandId}, pid={Pid}", cmd.CommandId, process.Id);
        }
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
        var killed = await ProcessKillHelper.KillAsync(
            process,
            TimeSpan.FromSeconds(PerProcessKillTimeoutSeconds),
            logger,
            commandId,
            cancellationToken);
        if (!killed)
        {
            logger.LogWarning("Tracked kill failed, will retry on next monitor cycle: id={CommandId}, pid={Pid}", commandId, process.Id);
        }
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
            bool stillAlive;
            int alivePid = -1;
            try
            {
                stillAlive = tracked.Process is not null && !tracked.Process.HasExited;
                if (stillAlive)
                {
                    alivePid = tracked.Process!.Id;
                }
            }
            catch { stillAlive = false; }

            if (stillAlive)
            {
                // Не освобождаем lease под живой процесс: следующему Worker его увидит dead-process recovery.
                logger.LogWarning("Shutdown lease not released, process still alive: id={CommandId}, pid={ProcessId}", commandId, alivePid);
                continue;
            }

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
}
