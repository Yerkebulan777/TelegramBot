using Microsoft.Extensions.Options;
using System.Buffers;
using System.Diagnostics;
using TelegramBot.Core.Config;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Data;

namespace TelegramBot.Worker.Services;

/// <summary>Применяет исход попытки к текущей lease и определяет, можно ли удалить файлы обмена.</summary>
public sealed class CommandOutcome(
    CommandDataService commandDataService,
    IOptions<WorkerOptions> workerOptions,
    ILogger<CommandOutcome> logger)
{
    private const int RevitOpenRetryDelaySeconds = 10;

    private readonly WorkerOptions _workerOptions = workerOptions.Value;

    internal async Task<bool> ApplyCommandResultAsync(
        PendingCommand cmd, ResultAnalyzer.CommandResult commandResult, Stopwatch sw)
    {
        if (commandResult.IsSuccess)
        {
            return await CompleteCommandAsync(
                cmd, Statuses.Done, errorMessage: commandResult.WarningMessage, exportFolder: commandResult.ExportFolder,
                outputFiles: commandResult.OutputFiles, summaryMessage: commandResult.SummaryMessage);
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

    /// <summary>
    /// Планирует retry (для ProcessCrashError) или помечает команду как Failed (для InvalidFileError).
    /// </summary>
    internal async Task<bool> HandleFailureAsync(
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
            var baseDelay = _workerOptions.RetryDelayBaseSeconds * (1 << Math.Min(cmd.RetryCount, 10));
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

    internal async Task<bool> CompleteCommandAsync(
        PendingCommand command, string status, string? errorMessage = null, string? exportFolder = null, bool isUpToDate = false,
        string? outputFiles = null, string? summaryMessage = null)
    {
        var (written, notified) = await commandDataService.CompleteCommandAndNotifyAsync(
            command, status, errorMessage: errorMessage, exportFolder: exportFolder, isUpToDate: isUpToDate,
            outputFiles: outputFiles, summaryMessage: summaryMessage);
        if (written)
        {
            logger.LogDebug(
                "Terminal command persisted: id={CommandId}, status={Status}, sessionCompletionNotified={SessionCompletionNotified}",
                command.CommandId, status, notified);
        }

        return written;
    }

    internal async Task ReleaseLeaseAfterPersistenceFailureAsync(PendingCommand cmd)
    {
        try
        {
            // Инкремент RetryCount + экспоненциальная пауза: иначе сбой записи крутит reclaim каждые 15 с бесконечно.
            var baseDelay = _workerOptions.RetryDelayBaseSeconds * (1 << Math.Min(cmd.RetryCount, 10));
            var jitterSeconds = Random.Shared.Next(0, _workerOptions.RetryDelayBaseSeconds);
            var nextRetryAt = DateTime.UtcNow.AddSeconds(baseDelay + jitterSeconds);
            var retryCount = await commandDataService.ScheduleRetryAsync(
                cmd.CommandId, cmd.Lease, nextRetryAt, "Command persistence failed");
            if (retryCount is not null)
            {
                logger.LogInformation("Released lease after persistence failure: id={CommandId}, retry={RetryCount}", cmd.CommandId, retryCount);
            }
            else
            {
                logger.LogWarning("Lease release after persistence failure rejected (lease mismatch): id={CommandId}", cmd.CommandId);
            }
        }
        catch (Exception releaseEx)
        {
            logger.LogWarning(releaseEx, "Lease release after persistence failure failed: id={CommandId}", cmd.CommandId);
        }
    }

    /// <summary>Удаляет файлы обмена только после записи исхода для текущей lease.</summary>
    internal static void CleanupArtifacts(
        CommandHandoff.Attempt handoff, bool outcomeWritten, CancellationToken stoppingToken)
    {
        if (outcomeWritten && !stoppingToken.IsCancellationRequested)
        {
            handoff.Cleanup();
        }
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
        "file not found",
        "cannot find the file specified",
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
        "file validation failed",
    ];

    // По исходной строке с OrdinalIgnoreCase — без аллокации ToLowerInvariant-копии сообщения.
    private static readonly SearchValues<string> PermanentFailureValues =
        SearchValues.Create(PermanentFailurePatterns, StringComparison.OrdinalIgnoreCase);

    private static bool IsPermanentFailure(string errorMessage, Exception? exception)
    {
        if (exception is FileNotFoundException or DirectoryNotFoundException or PathTooLongException)
        {
            return true;
        }

        return errorMessage.AsSpan().IndexOfAny(PermanentFailureValues) >= 0;
    }
}
