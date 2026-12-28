using Microsoft.Extensions.Options;
using System.Diagnostics;
using System.Text;
using TelegramBot.Core.Config;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.BimLib.Services;
using TelegramBot.Data;
namespace TelegramBot.Worker.Services;

/// <summary>
/// Подготавливает команду к выполнению: валидация FilePath, резолвинг BIM-исполняемых файлов,
/// создание ProcessStartInfo.
/// </summary>
public sealed class CommandPreparer(
    IOptions<WorkerOptions> workerOptions,
    IOptions<FileSystemOptions> fileSystemOptions,
    CommandTaskFileStore taskFileStore,
    RevitVersionDetector versionDetector,
    MergeDwgCommandPreparer mergeDwgPreparer,
    CommandDataService commandDataService,
    ILogger<CommandPreparer> logger)
{
    private readonly WorkerOptions _workerOptions = workerOptions.Value;
    private readonly FileSystemOptions _fileSystemOptions = fileSystemOptions.Value;
    // Двух кругов выгрузки NWC хватает на разовую пропажу; дальше повторы только зря запускают Revit.
    private const int NwcRequeueRetryLimit = 2;
    private const string RevitRussianLanguageArguments = "/language RUS";
    private const string RevitVersionDetectionError =
        "Не удалось определить версию Revit для файла. Проверьте целостность файла или обратитесь к администратору.";
    private const string RevitElevatedWorkerError =
        "Worker запущен с повышенными правами: Revit не увидит сетевые диски и потеряет связи. Переустановите Worker (задача без повышенных прав) или обратитесь к администратору.";

    /// <summary>
    /// Проверяет команду: тип, файл, BIM-исполняемый файл.
    /// Если подготовка не удалась — возвращает причину. Запись терминального статуса остаётся
    /// обязанностью CommandOutcome, чтобы она была атомарна с session-completed уведомлением.
    /// Для CLASH может поставить выгрузки NWC и бросить <see cref="IOException"/>, чтобы команда повторилась.
    /// </summary>
    public async Task<CommandPreparationResult> PrepareAsync(PendingCommand cmd, bool usesMergeDwg, CancellationToken ct)
    {
        if (!_workerOptions.Commands.TryGetValue(cmd.CommandText, out var commandCfg))
        {
            logger.LogWarning("Cmd fail: id={Id}, corr={CorrelationId}, cmd={Cmd}, reason=unknown",
                cmd.CommandId, cmd.CorrelationId, cmd.CommandText);
            return CommandPreparationResult.Failed($"Unknown command type: {cmd.CommandText}");
        }

        if (!ValidateFilePath(cmd, commandCfg))
        {
            ThrowIfRootUnreachable(cmd);
            logger.LogWarning("Cmd fail: id={Id}, corr={CorrelationId}, cmd={Cmd}, reason=invalid_file",
                cmd.CommandId, cmd.CorrelationId, cmd.CommandText);
            return CommandPreparationResult.Failed($"File validation failed for path: {cmd.FilePath}");
        }

        if (cmd.CommandText == CommandCodes.Clash)
        {
            // Без списка моделей плагин проверил бы весь проект.
            if (string.IsNullOrWhiteSpace(cmd.ModelPaths))
            {
                return CommandPreparationResult.Failed("Не выбрано ни одной модели.");
            }

            if (cmd.HasFailedNwc)
            {
                return CommandPreparationResult.Failed(
                    "Выгрузка NWC не выполнена, проверка коллизий не запускалась.");
            }
        }

        if (usesMergeDwg)
        {
            var mergeResult = mergeDwgPreparer.Prepare(cmd, commandCfg);
            if (!mergeResult.IsReady)
            {
                ThrowIfRootUnreachable(cmd);
            }

            return mergeResult;
        }

        if (ExportPathResolver.TryGetExportFolderName(cmd.CommandText, out _)
            && ExportOutputFreshness.TryGetFreshOutput(
                cmd.CommandText, cmd.FilePath!, GetRootPath(cmd), out var outputPath, out var exportFolder))
        {
            logger.LogInformation(
                "Output already up-to-date, skipping Revit launch: id={Id}, corr={CorrelationId}, cmd={Cmd}, path={Path}",
                cmd.CommandId, cmd.CorrelationId, cmd.CommandText, outputPath);
            return CommandPreparationResult.UpToDate(exportFolder);
        }

        var (resolvedPath, resolutionError) = CommandTraits.RequiresRevit(cmd.CommandText)
            ? ResolveRevitPath(cmd, cmd.CommandText, ct)
            : (commandCfg.ExecutablePath, null);
        if (resolvedPath is not null && !CommandTraits.RequiresRevit(cmd.CommandText) && !File.Exists(resolvedPath))
        {
            resolutionError = $"Executable not found: {resolvedPath}";
            resolvedPath = null;
        }

        if (resolvedPath == null)
        {
            ThrowIfRootUnreachable(cmd);
            logger.LogWarning("Cmd fail: id={Id}, corr={CorrelationId}, cmd={Cmd}, reason=exe_not_found, err={Error}",
                cmd.CommandId, cmd.CorrelationId, cmd.CommandText, resolutionError);
            return CommandPreparationResult.Failed(
                resolutionError ?? "Executable path could not be resolved.");
        }

        // Последней: выгрузки ставятся, только когда Navisworks уже готов к запуску.
        if (cmd.CommandText == CommandCodes.Clash && await RecheckNwcAsync(cmd) is { } refusal)
        {
            return refusal;
        }

        return CommandPreparationResult.Ready(
            commandCfg.WithResolved(resolvedPath, commandCfg.ArgumentsTemplate));
    }

    // Повторная проверка NWC перед Navisworks, правила — Docs/ExecutionAlgorithm.md §1. null — все NWC годятся.
    private async Task<CommandPreparationResult?> RecheckNwcAsync(PendingCommand cmd)
    {
        var rootPath = GetRootPath(cmd);
        var stale = cmd.ModelPaths!.Split('\n')
            .Where(path => !ExportOutputFreshness.TryGetFreshOutput(CommandCodes.Nwc, path, rootPath, out _, out _)
                && !ExportOutputFreshness.TryGetFreshOutput(CommandCodes.Nwc, path, cmd.CreatedAt, rootPath, out _, out _))
            .ToArray();
        if (stale.Length == 0)
        {
            return null;
        }

        // После проверки: при обрыве сети «устаревшими» окажутся все.
        ThrowIfRootUnreachable(cmd);

        var names = string.Join(", ", stale.Select(Path.GetFileNameWithoutExtension));

        // shortcut: RetryCount общий со сбоями Navisworks, отдельный счётчик — если они начнут мешать друг другу.
        if (cmd.RetryCount >= NwcRequeueRetryLimit)
        {
            return CommandPreparationResult.Failed($"Нет актуальных NWC, лимит повторов исчерпан: {names}.");
        }

        await commandDataService.RequeueNwcAsync(cmd, stale);
        // IOException — retry: claim не выдаст CLASH, пока эти выгрузки не закончатся.
        throw new IOException($"NWC отсутствуют или устарели, поставлены на выгрузку: {names}.");
    }

    // При обрыве сети File.Exists и чтение версии молча дают «нет файла»: это retry, а не permanent fail.
    // В тексте не должно быть фраз из CommandOutcome.PermanentFailurePatterns.
    private void ThrowIfRootUnreachable(PendingCommand cmd)
    {
        var rootPath = GetRootPath(cmd);
        if (!string.IsNullOrWhiteSpace(rootPath) && !Directory.Exists(rootPath))
        {
            throw new IOException("Сетевая папка проекта недоступна.");
        }
    }

    private string? GetRootPath(PendingCommand cmd)
    {
        return string.IsNullOrWhiteSpace(cmd.RootPath) ? _fileSystemOptions.RootPath : cmd.RootPath;
    }

    /// <summary>Валидация FilePath: существование файла, расширение, path traversal.</summary>
    public bool ValidateFilePath(PendingCommand cmd, CommandConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cmd.FilePath))
        {
            logger.LogWarning("Validation: empty path for cmd {Cmd} ({Id})",
                cmd.CommandText, cmd.CommandId);
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(cmd.FilePath);
            if (fullPath != cmd.FilePath && !fullPath.Equals(cmd.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Validation: path traversal '{File}' ({Id})",
                    cmd.FilePath, cmd.CommandId);
                return false;
            }

            var rootPath = GetRootPath(cmd);
            if (!FileSystemOptions.IsPathWithinRoot(rootPath ?? string.Empty, fullPath))
            {
                logger.LogWarning("Validation: path outside root '{File}' ({Id}), root='{Root}'",
                    cmd.FilePath, cmd.CommandId, rootPath);
                return false;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Validation: invalid path '{File}' ({Id})",
                cmd.FilePath, cmd.CommandId);
            return false;
        }

        // FilePath у CLASH — папка проекта, у остальных команд — файл RVT.
        var exists = cmd.CommandText == CommandCodes.Clash
            ? Directory.Exists(Path.Combine(cmd.FilePath, _fileSystemOptions.ProjectDirectoryName))
            : File.Exists(cmd.FilePath);
        if (!exists)
        {
            logger.LogWarning("Validation: file not found '{File}' ({Cmd}, {Id})",
                cmd.FilePath, cmd.CommandText, cmd.CommandId);
            return false;
        }

        try
        {
            if (File.GetAttributes(cmd.FilePath).HasFlag(FileAttributes.ReparsePoint))
            {
                logger.LogWarning("Validation: reparse point '{File}' ({Id})",
                    cmd.FilePath, cmd.CommandId);
                return false;
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Validation: cant read attributes '{File}' ({Id})",
                cmd.FilePath, cmd.CommandId);
            return false;
        }

        if (cfg.AllowedExtensions is not { Count: > 0 })
        {
            return true;
        }

        var ext = Path.GetExtension(cmd.FilePath);
        if (!cfg.AllowedExtensions.Contains(ext ?? "", StringComparer.OrdinalIgnoreCase))
        {
            logger.LogWarning("Validation: ext '{Ext}' not allowed ({Cmd}, {Id}). Allowed: {Allowed}",
                ext, cmd.CommandText, cmd.CommandId, string.Join(", ", cfg.AllowedExtensions));
            return false;
        }

        return true;
    }

    /// <summary>Резолвит путь к Revit.exe через BimLib.</summary>
    private (string? resolvedPath, string? errorMessage) ResolveRevitPath(
        PendingCommand cmd, string commandText, CancellationToken ct)
    {
        // ADR-014: Revit наследует токен Worker.
        if (Environment.IsPrivilegedProcess)
        {
            return (null, RevitElevatedWorkerError);
        }

        try
        {
            var version = versionDetector.DetectVersion(cmd.FilePath!, ct);
            if (version?.ExecutablePath != null)
            {
                logger.LogDebug("{Cmd} via BimLib: {Path} (Revit {Year})",
                    commandText, version.ExecutablePath, version.Year);
                return (version.ExecutablePath, null);
            }

            if (version != null)
            {
                var msg = $"Revit {version.Year} не установлен на сервере. Пожалуйста, установите Revit {version.Year} или обратитесь к администратору.";
                logger.LogWarning("Resolve fail: {Cmd}: {Msg}", commandText, msg);
                return (null, msg);
            }

            logger.LogWarning("Resolve fail: {Cmd}: {Msg}", commandText, RevitVersionDetectionError);
            return (null, RevitVersionDetectionError);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("Сетевая папка проекта недоступна.", ex);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "BimLib detect fail for {Cmd}", commandText);
            return (null, RevitVersionDetectionError);
        }
    }

    /// <summary>Создаёт ProcessStartInfo из конфигурации команды.</summary>
    public ProcessStartInfo CreateProcessStartInfo(PendingCommand cmd, CommandConfig cfg, bool usesMergeDwg)
    {
        var (resultFilePath, taskFilePath) = usesMergeDwg
            ? default
            : taskFileStore.GetPaths(cmd.CommandId, cmd.FilePath ?? string.Empty);
        var isRevitCommand = CommandTraits.RequiresRevit(cmd.CommandText);
        var args = (isRevitCommand, usesMergeDwg) switch
        {
            (true, _) => RevitRussianLanguageArguments,
            (_, true) => cfg.ArgumentsTemplate,
            _ => cfg.ArgumentsTemplate
                .Replace("{CommandText}", cmd.CommandText)
                .Replace("{FilePath}", cmd.FilePath)
                .Replace("{CommandId}", cmd.CommandId.ToString())
                .Replace("{TaskFilePath}", taskFilePath)
                .Replace("{ResultFilePath}", resultFilePath),
        };

        var workingDir = cfg.WorkingDirectory switch
        {
            null or "" => Path.GetDirectoryName(cmd.FilePath),
            "." => Environment.CurrentDirectory,
            var dir => dir
        } ?? Environment.CurrentDirectory;

        var startInfo = new ProcessStartInfo
        {
            FileName = cfg.ExecutablePath,
            Arguments = args,
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // CP1251, не UTF-8: системные ошибки Win32/Chromium (Revit) на ru-RU Windows
            // пишутся в ANSI-кодировке локали, UTF-8-декодер превращал их в "????" в логах.
            StandardOutputEncoding = Encoding.GetEncoding(1251),
            StandardErrorEncoding = Encoding.GetEncoding(1251)
        };

        if (isRevitCommand)
        {
            startInfo.Environment[WorkerOptions.RevitTaskFileEnvironmentVariable] = Path.GetFullPath(taskFilePath!);
        }
        else if (cmd.CommandText == CommandCodes.Clash)
        {
            startInfo.Environment[WorkerOptions.ClashTaskFileEnvironmentVariable] = Path.GetFullPath(taskFilePath!);
        }

        return startInfo;
    }

}
