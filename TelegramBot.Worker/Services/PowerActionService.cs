using System.Diagnostics;
using System.Text;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Data;

namespace TelegramBot.Worker.Services;

/// <summary>
/// Выполняет действия над питанием машины Worker (<c>PowerActions</c>) через shutdown.exe — без повышения
/// прав: задача Планировщика идёт в залогиненной сессии, где право «Завершение работы системы» уже есть (ADR-018).
/// Пока идёт countdown, новые команды не забираются.
/// </summary>
public sealed class PowerActionService(
    PowerActionDataService powerActionDataService,
    ILogger<PowerActionService> logger)
{
    private const int ProcessTimeoutSeconds = 15;
    private const int MaxOutputChars = 300;

    // Коды выхода shutdown.exe — это Win32Error.
    private const int AccessDenied = 5;
    private const int NoShutdownInProgress = 1116;
    private const int ShutdownInProgress = 1190;
    private const int TimeoutExitCode = -1;
    private const int StartFailedExitCode = -2;

    // Planned, Application/Maintenance: в журнале Windows видно, кто и зачем перезагружал.
    private const string Reason = "/d p:4:1";

    private static readonly string ShutdownExePath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shutdown.exe");

    private DateTime? _countdownUntil;

    /// <summary>Идёт countdown перезагрузки: цикл очереди не забирает новые команды.</summary>
    public bool IsCountdownActive => _countdownUntil is { } until && DateTime.UtcNow < until;

    /// <summary>Забирает и выполняет не более одного действия над питанием.</summary>
    public async Task PollAsync(Func<CancellationToken, Task> drainAsync, CancellationToken cancellationToken)
    {
        if (_countdownUntil is { } until && DateTime.UtcNow >= until)
        {
            // Countdown прошёл, а Worker жив: перезагрузку отменили у компьютера или Windows её не выполнил.
            logger.LogInformation("Power countdown ended: resume claims");
            _countdownUntil = null;
        }

        var action = await powerActionDataService.ClaimPendingAsync(cancellationToken);
        if (action is null)
        {
            return;
        }

        switch (action.Kind)
        {
            case PowerActionKinds.Abort:
                await AbortAsync(action, cancellationToken);
                break;

            case PowerActionKinds.Reboot:
            case PowerActionKinds.Shutdown:
                await ShutdownAsync(action, drainAsync, cancellationToken);
                break;

            default:
                logger.LogWarning("Unknown power action kind: id={ActionId}, kind={Kind}", action.ActionId, action.Kind);
                await powerActionDataService.MarkFailedAsync(
                    action.ActionId, $"Неизвестное действие: {action.Kind}", cancellationToken);
                break;
        }
    }

    private async Task ShutdownAsync(
        PowerActionItem action, Func<CancellationToken, Task> drainAsync, CancellationToken cancellationToken)
    {
        var reboot = action.Kind == PowerActionKinds.Reboot;
        var what = reboot ? "Перезагрузка" : "Выключение";
        var (exitCode, output) = await RunShutdownAsync(
            $"{(reboot ? "/r" : "/s")} /t {PowerActionRules.CountdownSeconds} {Reason}", cancellationToken);
        if (exitCode != 0)
        {
            logger.LogWarning("Power action refused: id={ActionId}, kind={Kind}, exit={ExitCode}, output={Output}",
                action.ActionId, action.Kind, exitCode, output);
            await powerActionDataService.MarkFailedAsync(action.ActionId, DescribeFailure(exitCode, output), cancellationToken);
            return;
        }

        _countdownUntil = DateTime.UtcNow.AddSeconds(PowerActionRules.CountdownSeconds);

        // Итог пишем до drain: администратор получает кнопку отмены сразу, а drain обязан уложиться в countdown.
        await powerActionDataService.MarkDoneAsync(
            action.ActionId, $"{what} через {PowerActionRules.CountdownSeconds} с", cancellationToken);
        logger.LogInformation("Power countdown started: id={ActionId}, kind={Kind}, countdown={CountdownSeconds}s",
            action.ActionId, action.Kind, PowerActionRules.CountdownSeconds);

        try
        {
            await drainAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Windows перезагрузит и без drain: недоставшие lease закроет recovery после старта.
            logger.LogWarning(ex, "Power drain failed: id={ActionId}", action.ActionId);
        }
    }

    private async Task AbortAsync(PowerActionItem action, CancellationToken cancellationToken)
    {
        var (exitCode, output) = await RunShutdownAsync("/a", cancellationToken);
        if (exitCode == 0)
        {
            _countdownUntil = null;
            logger.LogInformation("Power countdown aborted: id={ActionId}", action.ActionId);
            await powerActionDataService.MarkDoneAsync(action.ActionId, "Отменено", cancellationToken);
            return;
        }

        if (exitCode == NoShutdownInProgress)
        {
            // Отменять нечего: раз Worker ещё ждал countdown, ждать дальше незачем.
            _countdownUntil = null;
        }

        logger.LogWarning("Power abort refused: id={ActionId}, exit={ExitCode}, output={Output}",
            action.ActionId, exitCode, output);
        await powerActionDataService.MarkFailedAsync(action.ActionId, DescribeFailure(exitCode, output), cancellationToken);
    }

    private async Task<(int ExitCode, string Output)> RunShutdownAsync(string arguments, CancellationToken cancellationToken)
    {
        // CP1251, не UTF-8: ошибки shutdown.exe на ru-RU Windows приходят в ANSI-кодировке локали (как у Revit).
        var startInfo = new ProcessStartInfo
        {
            FileName = ShutdownExePath,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.GetEncoding(1251),
            StandardErrorEncoding = Encoding.GetEncoding(1251),
            CreateNoWindow = true
        };

        using var process = new Process { StartInfo = startInfo };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(ProcessTimeoutSeconds));
        try
        {
            process.Start();
            // Оба потока читаем сразу и параллельно: иначе заполненная труба остановит сам shutdown.exe.
            var stdout = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);
            var text = string.Join(" ", (await stdout).Trim(), (await stderr).Trim()).Trim();
            return (process.ExitCode, TextTruncator.Truncate(text, MaxOutputChars, "…"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            KillQuietly(process);
            return (TimeoutExitCode, $"shutdown.exe не завершился за {ProcessTimeoutSeconds} с");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (StartFailedExitCode, $"shutdown.exe не запустился: {ex.Message}");
        }
    }

    private void KillQuietly(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            logger.LogWarning("shutdown.exe kill failed: {Error}", ex.Message);
        }
    }

    private static string DescribeFailure(int exitCode, string output) =>
        exitCode switch
        {
            AccessDenied => "Отказано в доступе: у учётки Worker нет права «Завершение работы системы».",
            ShutdownInProgress => "Перезагрузка или выключение уже запрошена.",
            NoShutdownInProgress => "Отменять нечего: перезагрузка не идёт.",
            TimeoutExitCode or StartFailedExitCode => output,
            _ => string.IsNullOrWhiteSpace(output) ? $"shutdown.exe завершился с кодом {exitCode}." : output
        };
}
