using System.Diagnostics;
using System.Xml;
using System.Xml.Serialization;
using TelegramBot.Core.Config;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Worker.Helpers;
using TelegramBot.Worker.Schemas;

namespace TelegramBot.Worker.Services;

/// <summary>
/// Анализирует ResultFile, status JSON от AutoBIMFusion или exit code процесса.
/// </summary>
public sealed class ResultAnalyzer(CommandTaskFileStore taskFileStore, ILogger<ResultAnalyzer> logger)
{
    private const int MaxResultFileBytes = 1024 * 1024;

    private static readonly XmlSerializer ResultFileSerializer = new(typeof(ResultFile));

    /// <summary>
    /// Пробует прочитать result-файл и возвращает статус.
    /// </summary>
    private async Task<(ResultFileReadStatus Status, ResultFile? Result, string? ErrorMessage)> TryReadResultFileAsync(
        int commandId,
        string filePath,
        CancellationToken ct)
    {
        var (path, _) = taskFileStore.GetPaths(commandId, filePath);

        if (!File.Exists(path))
        {
            return (ResultFileReadStatus.NotFound, null, null);
        }

        for (var attempt = 0; attempt <= PluginOutputFileRead.RetryCount; attempt++)
        {
            try
            {
                var length = new FileInfo(path).Length;
                if (length > MaxResultFileBytes)
                {
                    logger.LogWarning("Plugin result file too large: id={CommandId}, bytes={Bytes}", commandId, length);
                    RenameToBadFile(path);
                    return (ResultFileReadStatus.Invalid, null, "Plugin result file exceeds size limit");
                }

                // Один проход по файлу: с сетевой папки читаем раз, валидация и десериализация идут из памяти.
                var content = new byte[length];
                await using (var stream = PluginOutputFileRead.Open(path))
                {
                    await stream.ReadExactlyAsync(content, ct);
                }

                using var buffer = new MemoryStream(content);
                using (var reader = XmlReader.Create(buffer))
                {
                    var validationErrors = XmlContractValidator.ValidateResultFile(reader);
                    if (validationErrors.Count > 0)
                    {
                        if (await PluginOutputFileRead.ShouldRetryAsync(attempt, ct))
                        {
                            continue;
                        }

                        logger.LogWarning(
                            "Plugin result file violates schema: id={CommandId}, errors={ErrorCount}",
                            commandId, validationErrors.Count);
                        RenameToBadFile(path);
                        return (ResultFileReadStatus.Invalid, null, "Plugin result file violates the BIM contract schema");
                    }
                }

                buffer.Position = 0;
                var result = (ResultFile)ResultFileSerializer.Deserialize(buffer)!;

                if (result.Status is ResultStatus.Done or ResultStatus.Failed or ResultStatus.Cancelled)
                {
                    // CommandOutcome allows cleanup after the outcome is persisted.
                    return (ResultFileReadStatus.Valid, result, null);
                }

                RenameToBadFile(path);
                return (ResultFileReadStatus.Invalid, null, $"Plugin result file has invalid status: {path}");
            }
            catch (Exception ex) when (ex is InvalidOperationException or XmlException)
            {
                if (await PluginOutputFileRead.ShouldRetryAsync(attempt, ct))
                {
                    continue;
                }

                RenameToBadFile(path);
                logger.LogWarning("Plugin result file contains invalid XML: id={CommandId}", commandId);
                return (ResultFileReadStatus.Invalid, null, "Plugin result file contains invalid XML");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (await PluginOutputFileRead.ShouldRetryAsync(attempt, ct))
                {
                    continue;
                }

                return (ResultFileReadStatus.Unreadable, null, $"Plugin result file cannot be read: {path}. {ex.Message}");
            }
        }

        return (ResultFileReadStatus.Unreadable, null, $"Plugin result file cannot be read: {path}");
    }

    /// <summary>
    /// Читает результат плагина. При восстановлении без процесса только валидный ответ закрывает команду.
    /// </summary>
    internal async Task<(CommandResult? Result, string? TemporaryDirectoryPath)> ReadAsync(
        PendingCommand cmd, bool usesMergeDwg, Process? process, Stopwatch sw, CancellationToken ct)
    {
        if (usesMergeDwg)
        {
            return (await AnalyzeMergeDwgStatusAsync(cmd, process?.ExitCode, sw, ct), null);
        }

        var (status, result, error) = await TryReadResultFileAsync(cmd.CommandId, cmd.FilePath ?? string.Empty, ct);
        if (status == ResultFileReadStatus.Valid && result is not null)
        {
            return (DeterminePluginResult(cmd, result, sw), result.TemporaryDirectoryPath);
        }

        return process is null ? default : (DetermineExitResult(cmd, status, error, process, sw), null);
    }

    private CommandResult DetermineExitResult(
        PendingCommand cmd,
        ResultFileReadStatus resultReadStatus,
        string? resultReadError,
        Process process,
        Stopwatch sw)
    {
        if (resultReadStatus == ResultFileReadStatus.Invalid)
        {
            return CommandResult.Failure(
                resultReadError ?? "Invalid plugin result file",
                null,
                CommandResult.FailureDisposition.PermanentPlugin);
        }

        if (resultReadStatus == ResultFileReadStatus.Unreadable)
        {
            return CommandResult.Failure(resultReadError ?? "Plugin result file cannot be read", null);
        }

        // Fallback по exit code
        if (process.ExitCode == 0 && !CommandTraits.RequiresResultFile(cmd.CommandText))
        {
            logger.LogWarning(
                "Exit=0 no result file: id={Id}, corr={CorrelationId}, cmd={Cmd}, ms={ElapsedMs}",
                cmd.CommandId, cmd.CorrelationId, cmd.CommandText, sw.ElapsedMilliseconds);

            return CommandResult.Success();
        }

        var requiresRevit = CommandTraits.RequiresRevit(cmd.CommandText);
        var errorMessage = process.ExitCode != 0
            ? $"Process exited with code {ExitCodeFormatter.Format(process.ExitCode)}"
            : requiresRevit
                ? "Revit exited without writing the required ResultFile"
                : "Navisworks завершился без отчёта о результате.";

        if (process.ExitCode < 0 && requiresRevit)
        {
            var processStartUtc = DateTime.UtcNow - sw.Elapsed;
            var journalEvidence = RevitJournalHelper.TryGetCrashEvidence(process.StartInfo.FileName, processStartUtc);
            if (journalEvidence != null)
            {
                logger.LogWarning("Journal evidence: id={Id}, corr={CorrelationId}\n{Evidence}",
                    cmd.CommandId, cmd.CorrelationId, journalEvidence);
            }
        }

        return CommandResult.Failure(errorMessage, process.ExitCode);
    }

    /// <summary>
    /// MERGEDWG отвечает status JSON, а не ResultFile: exit code 0 без ответа успехом не считается.
    /// Sharing violation ретраится как ResultFile; битый JSON — permanent fail.
    /// </summary>
    private async Task<CommandResult?> AnalyzeMergeDwgStatusAsync(
        PendingCommand cmd, int? exitCode, Stopwatch sw, CancellationToken ct)
    {
        var (_, statusPath) = taskFileStore.GetMergeDwgPaths(cmd.CommandId, cmd.FilePath ?? string.Empty);
        var read = await MergeDwgBatchProtocol.ReadStatusAsync(statusPath, ct);
        var status = read.Status;

        if (status is null)
        {
            if (exitCode is null)
            {
                return null;
            }

            logger.LogWarning(
                "MERGEDWG no status: id={Id}, corr={CorrelationId}, exit={ExitCode}, path={StatusPath}, err={Error}, ms={ElapsedMs}",
                cmd.CommandId, cmd.CorrelationId, exitCode, statusPath, read.ErrorMessage, sw.ElapsedMilliseconds);

            return CommandResult.Failure(
                $"{read.ErrorMessage} (AutoCAD exit code {ExitCodeFormatter.Format(exitCode)})",
                exitCode,
                failureDisposition: read.Kind == MergeDwgBatchProtocol.StatusReadKind.InvalidJson
                    ? CommandResult.FailureDisposition.PermanentPlugin
                    : CommandResult.FailureDisposition.Classify);
        }

        if (status.Success)
        {
            logger.LogInformation(
                "MERGEDWG done: id={Id}, corr={CorrelationId}, save={SavePath}, ms={ElapsedMs}",
                cmd.CommandId, cmd.CorrelationId, status.SavePath ?? "<none>", sw.ElapsedMilliseconds);
            return CommandResult.Success();
        }

        var failureMessage = string.IsNullOrWhiteSpace(status.Message)
            ? "AutoBIMFusion MERGEDWG_BATCH reported failure"
            : status.Message;

        logger.LogWarning(
            "MERGEDWG fail: id={Id}, corr={CorrelationId}, msg={Message}, log={LogPath}, ms={ElapsedMs}",
            cmd.CommandId, cmd.CorrelationId, failureMessage, status.LogPath ?? "<none>", sw.ElapsedMilliseconds);

        return CommandResult.Failure(
            failureMessage,
            exitCode,
            failureDisposition: CommandResult.FailureDisposition.PermanentPlugin);
    }

    /// <summary>
    /// <c>outputFiles</c> — одна строка: для DWG папка, для PDF/NWC/IFC/DATA файл (берём его каталог).
    /// CLASH пишет по отчёту в папку каждого шаблона; берём их общую папку.
    /// RESAVE ничего не экспортирует, поэтому его <c>outputFiles</c> игнорируется.
    /// </summary>
    private string? ResolveExportFolder(string commandText, string? outputFiles, string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(outputFiles)
            || string.Equals(commandText, CommandCodes.Resave, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = outputFiles.Trim();
        var folder = string.Equals(commandText, CommandCodes.Dwg, StringComparison.OrdinalIgnoreCase)
            ? path
            : string.Equals(commandText, CommandCodes.Clash, StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(Path.GetDirectoryName(path.Split('\n')[0]))
                : Path.GetDirectoryName(path);

        if (folder is not null
            && !string.IsNullOrWhiteSpace(rootPath)
            && !FileSystemOptions.IsPathWithinRoot(rootPath, folder))
        {
            logger.LogWarning("Plugin export folder outside root ignored: folder={Folder}", folder);
            return null;
        }

        return folder;
    }

    /// <summary>Исход валидного ResultFile без процесса — recovery после сбоя записи БД.</summary>
    private CommandResult DeterminePluginResult(PendingCommand cmd, ResultFile result, Stopwatch sw)
    {
        if (result.Status == ResultStatus.Done)
        {
            logger.LogInformation(
                "Plugin done: id={Id}, corr={CorrelationId}, cmd={Cmd}, status={Status}, out={OutputFiles}, pluginMs={PluginMs}, ms={ElapsedMs}",
                cmd.CommandId, cmd.CorrelationId, cmd.CommandText, result.Status, result.OutputFiles ?? "<none>",
                result.ExecutionTimeMilliseconds, sw.ElapsedMilliseconds);

            var warningMessage = string.IsNullOrWhiteSpace(result.WarningMessage)
                ? null
                : result.WarningMessage;

            if (warningMessage is not null)
            {
                logger.LogWarning(
                    "Plugin warning: id={Id}, corr={CorrelationId}, warn={Warning}",
                    cmd.CommandId, cmd.CorrelationId, warningMessage);
            }

            return CommandResult.Success(
                warningMessage,
                exportFolder: ResolveExportFolder(cmd.CommandText, result.OutputFiles, cmd.RootPath),
                outputFiles: cmd.CommandText == CommandCodes.Clash ? result.OutputFiles : null,
                summaryMessage: result.SummaryMessage);
        }

        if (result.Status == ResultStatus.Cancelled)
        {
            var cancellationMessage = result.ErrorMessage ?? "Plugin reported cancellation";
            logger.LogInformation(
                "Plugin cancelled: id={Id}, corr={CorrelationId}, cmd={Cmd}, pluginMs={PluginMs}, ms={ElapsedMs}, err={Error}",
                cmd.CommandId, cmd.CorrelationId, cmd.CommandText, result.ExecutionTimeMilliseconds,
                sw.ElapsedMilliseconds, cancellationMessage);

            return CommandResult.Cancelled(cancellationMessage);
        }

        // Failed
        logger.LogWarning(
            "Plugin fail: id={Id}, corr={CorrelationId}, cmd={Cmd}, status={Status}, pluginMs={PluginMs}, ms={ElapsedMs}, err={Error}",
            cmd.CommandId, cmd.CorrelationId, cmd.CommandText, result.Status, result.ExecutionTimeMilliseconds,
            sw.ElapsedMilliseconds, result.ErrorMessage ?? "Plugin reported failure");

        if (!string.IsNullOrWhiteSpace(result.ErrorDetails))
        {
            logger.LogDebug("Plugin errDetails: id={Id}: {Details}", cmd.CommandId, result.ErrorDetails);
        }

        bool isRetryableRevitOpenFailure = IsRetryableRevitOpenFailure(cmd, result.ErrorDetails);
        if (isRetryableRevitOpenFailure)
        {
            logger.LogWarning(
                "Revit open failure is retryable: id={Id}, corr={CorrelationId}, cmd={Cmd}, attempt={Attempt}",
                cmd.CommandId, cmd.CorrelationId, cmd.CommandText, cmd.RetryCount + 1);
        }

        return CommandResult.Failure(
            result.ErrorMessage ?? "Plugin reported failure",
            exitCode: null,
            failureDisposition: isRetryableRevitOpenFailure
                ? CommandResult.FailureDisposition.RetryRevitOpenOnce
                : CommandResult.FailureDisposition.PermanentPlugin);
    }

    private static bool IsRetryableRevitOpenFailure(PendingCommand cmd, string? errorDetails)
    {
        return CommandTraits.RequiresRevit(cmd.CommandText)
            && errorDetails?.Contains("Autodesk.Revit.Exceptions.InternalException", StringComparison.OrdinalIgnoreCase) == true
            && errorDetails.Contains("UIApplication.OpenAndActivateDocument", StringComparison.OrdinalIgnoreCase);
    }

    private void RenameToBadFile(string path)
    {
        try
        {
            File.Move(path, path + ".bad", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Rename to .bad fail: {Path}", path);
        }
    }

    private enum ResultFileReadStatus
    {
        NotFound,
        Valid,
        Invalid,
        Unreadable,
    }

    public sealed class CommandResult
    {
        public bool IsSuccess { get; }
        public bool IsFailure { get; }
        public bool IsCancelled { get; }
        public FailureDisposition Disposition { get; }
        public string? ErrorMessage { get; }
        public string? WarningMessage { get; }
        /// <summary>Папка экспорта (см. <c>ResolveExportFolder</c>); только при успехе.</summary>
        public string? ExportFolder { get; }
        /// <summary>Отчёты Excel проверки коллизий, по одному пути в строке.</summary>
        public string? OutputFiles { get; }
        public string? SummaryMessage { get; }
        public int? ExitCode { get; }

        private CommandResult(
            bool isSuccess,
            bool isFailure,
            bool isCancelled,
            string? errorMessage,
            int? exitCode,
            FailureDisposition disposition,
            string? warningMessage = null,
            string? exportFolder = null,
            string? outputFiles = null,
            string? summaryMessage = null)
        {
            IsSuccess = isSuccess;
            IsFailure = isFailure;
            IsCancelled = isCancelled;
            ErrorMessage = errorMessage;
            ExitCode = exitCode;
            Disposition = disposition;
            WarningMessage = warningMessage;
            ExportFolder = exportFolder;
            OutputFiles = outputFiles;
            SummaryMessage = summaryMessage;
        }

        public static CommandResult Success(
            string? warningMessage = null, string? exportFolder = null, string? outputFiles = null, string? summaryMessage = null)
        {
            // Whitespace-only warnings are treated as absent — never persist them as ErrorMessage.
            warningMessage = string.IsNullOrWhiteSpace(warningMessage) ? null : warningMessage;
            exportFolder = string.IsNullOrWhiteSpace(exportFolder) ? null : exportFolder.Trim();
            return new(true, false, false, null, null, FailureDisposition.Classify, warningMessage, exportFolder, outputFiles, summaryMessage);
        }

        public static CommandResult Failure(
            string errorMessage,
            int? exitCode,
            FailureDisposition failureDisposition = FailureDisposition.Classify)
        {
            return new(false, true, false, errorMessage, exitCode, failureDisposition);
        }

        public static CommandResult Cancelled(string errorMessage)
        {
            return new(false, false, true, errorMessage, null, FailureDisposition.Classify);
        }

        public enum FailureDisposition
        {
            Classify,
            PermanentPlugin,
            RetryRevitOpenOnce,
        }
    }
}
