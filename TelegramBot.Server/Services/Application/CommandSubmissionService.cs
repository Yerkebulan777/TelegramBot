using Microsoft.Extensions.Options;
using TelegramBot.Core.Config;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Data;
using TelegramBot.Server.Helpers;

namespace TelegramBot.Server.Services.Application;

public sealed class CommandSubmissionService(
    SessionDataService sessionDataService,
    CommandDataService commandDataService,
    IOptions<RateLimitOptions> rateLimitOptions)
{
    private const int FreshnessCheckParallelism = 8;
    private static readonly TimeSpan FreshnessCheckTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FreshnessBudgetTimeout = TimeSpan.FromSeconds(15);

    internal abstract record SelectionResult
    {
        internal sealed record NoFilesFound : SelectionResult;

        internal sealed record AllUpToDate(
            IReadOnlyList<UpToDateExport> UpToDateExports,
            IReadOnlyList<string> MissingFiles) : SelectionResult;

        internal sealed record Submitted(
            SessionCreateResult Session,
            string CorrelationId,
            int RequestedFileCount,
            IReadOnlyList<string> QueuedCommands,
            IReadOnlyList<string> QueuedFiles,
            IReadOnlyList<UpToDateExport> UpToDateExports,
            IReadOnlyList<string> MissingFiles) : SelectionResult;
    }

    internal abstract record RerunResult
    {
        internal sealed record Unavailable : RerunResult;
        internal sealed record MixedSettings : RerunResult;
        internal sealed record Attempted(SessionCreateResult Session, int SourceCommandId, int SourceCount, string CorrelationId) : RerunResult;
    }

    internal async Task<SelectionResult> SubmitSelectionAsync(
        long userId, string username, SelectionFlow.JobSubmission selection, string rootPath,
        string projectPath, string projectName, CancellationToken cancellationToken)
    {
        var existing = await FileExistence.ExistingPathsWithWriteTimesUtcAsync(
            selection.Files, FreshnessCheckTimeout, cancellationToken);
        var uniqueExisting = existing.DistinctBy(item => item.Path, StringComparer.Ordinal).ToArray();
        if (uniqueExisting.Length == 0)
        {
            return new SelectionResult.NoFilesFound();
        }

        var existingFilePaths = uniqueExisting.Select(item => item.Path).ToArray();
        var writeTimesByFile = uniqueExisting.ToDictionary(
            item => item.Path, item => item.LastWriteTimeUtc, StringComparer.Ordinal);
        // CLASH сначала обновляет NWC выбранных файлов: как обычный экспорт, свежие пропускаются.
        var hasClash = selection.Commands.Contains(CommandCodes.Clash);
        var commands = selection.Commands
            .Select(command => command == CommandCodes.Clash ? CommandCodes.Nwc : command)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var candidatePairs = commands
            .SelectMany(command => existingFilePaths.Select(
                filePath => new CommandQueueItem(command, filePath, CommandTraits.GetPriority(command))))
            .ToArray();

        var freshFlags = new bool[candidatePairs.Length];
        if (commands.Any(command => ExportPathResolver.TryGetExportFolderName(command, out _)))
        {
            // Команды с активным заданием в очереди не пропускаем по актуальности (иначе гонка с недописанным/rerun-файлом).
            var activeFilePaths = await commandDataService.GetActiveFilePathsAsync(existingFilePaths);
            // Для /ask нужна строка Done DATA с ExportFolder у текущего пользователя: если её нет, пропустит Worker.
            var readyDataFilePaths = commands.Contains(CommandCodes.Data, StringComparer.Ordinal)
                ? await commandDataService.GetUserReadyDataFilePathsAsync(userId, existingFilePaths)
                : [];

            freshFlags = await FindUpToDateFlagsAsync(
                candidatePairs, writeTimesByFile, activeFilePaths, readyDataFilePaths, rootPath, cancellationToken);
        }

        var upToDateExports = new List<UpToDateExport>();
        var stalePairs = new List<CommandQueueItem>();

        for (var i = 0; i < candidatePairs.Length; i++)
        {
            var pair = candidatePairs[i];
            if (freshFlags[i])
            {
                upToDateExports.Add(new UpToDateExport(pair.CommandText, pair.FilePath));
            }
            else
            {
                stalePairs.Add(pair);
            }
        }

        if (hasClash)
        {
            stalePairs.Add(new CommandQueueItem(
                CommandCodes.Clash, projectPath, CommandTraits.GetPriority(CommandCodes.Clash), string.Join('\n', existingFilePaths)));
        }

        var existingSet = existingFilePaths.ToHashSet(StringComparer.Ordinal);
        var missingFiles = selection.Files.Where(file => !existingSet.Contains(file)).ToArray();
        if (stalePairs.Count == 0)
        {
            return new SelectionResult.AllUpToDate(upToDateExports, missingFiles);
        }

        var (session, correlationId) = await QueueAsync(userId, username, rootPath, projectName, stalePairs);

        string[] queuedCommands = [];
        string[] queuedFiles = [];
        if (session.Status == SessionCreateStatus.Created)
        {
            var skipped = session.SkippedPairs.Select(pair => (pair.Command, pair.FilePath)).ToHashSet();
            var queuedPairs = stalePairs
                .Where(pair => !skipped.Contains((pair.CommandText, pair.FilePath)))
                .ToArray();
            queuedCommands = queuedPairs.Select(pair => pair.CommandText).Distinct(StringComparer.Ordinal).ToArray();
            queuedFiles = queuedPairs
                .SelectMany(pair => pair.ModelPaths?.Split('\n') ?? [pair.FilePath])
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        var requestedFileCount = stalePairs.Select(pair => pair.FilePath).Distinct(StringComparer.Ordinal).Count();
        return new SelectionResult.Submitted(
            session, correlationId, requestedFileCount, queuedCommands, queuedFiles, upToDateExports, missingFiles);
    }

    internal async Task<RerunResult> SubmitRerunCommandsAsync(
        long userId, string username, int[] commandIds, int? sessionId = null, string? commandFilter = null)
    {
        if (commandIds.Length == 0)
        {
            return new RerunResult.Unavailable();
        }

        var sources = await commandDataService.GetCommandRerunSnapshotsAsync(commandIds, userId, sessionId, commandFilter);
        return sources.Count != commandIds.Length
            ? new RerunResult.Unavailable()
            : await SubmitRerunSnapshotsAsync(userId, username, sources);
    }

    internal async Task<RerunResult> SubmitRerunSessionAsync(
        long userId, string username, int sessionId, string? commandFilter = null)
    {
        var sources = await commandDataService.GetSessionRerunSnapshotsAsync(sessionId, userId, commandFilter);
        return sources.Count == 0
            ? new RerunResult.Unavailable()
            : await SubmitRerunSnapshotsAsync(userId, username, sources);
    }

    private async Task<RerunResult> SubmitRerunSnapshotsAsync(
        long userId, string username, List<CommandRerunSnapshot> sources)
    {
        var first = sources[0];
        if (sources.Any(source => source.RootPath != first.RootPath))
        {
            return new RerunResult.MixedSettings();
        }

        var pairs = sources
            .SelectMany(source => (source.ModelPaths?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [])
                .Select(path => new CommandQueueItem(CommandCodes.Nwc, path, CommandTraits.GetPriority(CommandCodes.Nwc)))
                .Append(new CommandQueueItem(source.CommandText, source.FilePath, source.Priority, source.ModelPaths)))
            .ToArray();
        var (session, correlationId) = await QueueAsync(userId, username, first.RootPath, first.ProjectName, pairs);
        return new RerunResult.Attempted(session, first.SourceCommandId, sources.Count, correlationId);
    }

    private async Task<(SessionCreateResult Session, string CorrelationId)> QueueAsync(
        long userId, string username, string rootPath, string? projectName, IReadOnlyList<CommandQueueItem> commandPairs)
    {
        var correlationId = Guid.NewGuid().ToString("N");
        var session = await sessionDataService.CreateSessionWithCommandsAsync(
            commandPairs, userId, username, rootPath, projectName, correlationId, rateLimitOptions.Value.MaxFilesPerUserPerDay);
        return (session, correlationId);
    }

    private static async Task<bool[]> FindUpToDateFlagsAsync(
        CommandQueueItem[] candidatePairs,
        Dictionary<string, DateTime> writeTimesByFile,
        HashSet<string> activeFilePaths,
        HashSet<string> readyDataFilePaths,
        string rootPath,
        CancellationToken cancellationToken)
    {
        var flags = new bool[candidatePairs.Length];
        using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budgetCts.CancelAfter(FreshnessBudgetTimeout);

        try
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, candidatePairs.Length),
                new ParallelOptions { MaxDegreeOfParallelism = FreshnessCheckParallelism, CancellationToken = budgetCts.Token },
                async (index, ct) =>
                {
                    var pair = candidatePairs[index];
                    if (!ExportPathResolver.TryGetExportFolderName(pair.CommandText, out _)
                        || activeFilePaths.Contains(pair.FilePath)
                        || (pair.CommandText == CommandCodes.Data && !readyDataFilePaths.Contains(pair.FilePath)))
                    {
                        return;
                    }

                    var sourceWriteUtc = writeTimesByFile[pair.FilePath];
                    flags[index] = await FileExistence.RunWithinAsync(
                        () => ExportOutputFreshness.TryGetFreshOutput(
                            pair.CommandText, pair.FilePath, sourceWriteUtc, rootPath, out _, out _),
                        FreshnessCheckTimeout,
                        fallbackOnTimeout: false,
                        ct);
                });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Бюджет 15 с исчерпан — непроверенные пары уйдут в очередь к Worker без пропуска.
        }

        return flags;
    }
}
