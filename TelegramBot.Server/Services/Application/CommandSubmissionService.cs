using Microsoft.Extensions.Options;
using TelegramBot.Core.Config;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Data;

namespace TelegramBot.Server.Services.Application;

public sealed class CommandSubmissionService(
    SessionDataService sessionDataService,
    CommandDataService commandDataService,
    IOptions<RateLimitOptions> rateLimitOptions)
{
    internal sealed record SelectionResult(
        SessionCreateResult Session, string CorrelationId, int RequestedFileCount, IReadOnlyList<string> QueuedFiles,
        IReadOnlyList<string> MissingFiles);

    internal abstract record RerunResult
    {
        internal sealed record Unavailable : RerunResult;
        internal sealed record MixedSettings : RerunResult;
        internal sealed record Attempted(SessionCreateResult Session, int SourceCommandId, string CorrelationId) : RerunResult;
    }

    internal async Task<SelectionResult?> SubmitSelectionAsync(
        long userId, string username, SelectionFlow.JobSubmission selection, string rootPath,
        string projectName, CancellationToken cancellationToken)
    {
        var files = await FileExistence.ExistingPathsAsync(selection.Files, TimeSpan.FromSeconds(3), cancellationToken);
        if (files.Count == 0)
        {
            return null;
        }

        var commands = selection.Commands.Select(code => (code, CommandTraits.GetPriority(code))).ToArray();
        var (session, correlationId) = await QueueAsync(userId, username, rootPath, projectName, files, commands);

        string[] queuedFiles = [];
        if (session.Status == SessionCreateStatus.Created)
        {
            var skipped = session.SkippedPairs.Select(pair => (pair.Command, pair.FilePath)).ToHashSet();
            queuedFiles = files.Where(file => selection.Commands.Any(command => !skipped.Contains((command, file)))).ToArray();
        }

        return new SelectionResult(session, correlationId, files.Count, queuedFiles, selection.Files.Except(files).ToArray());
    }

    internal async Task<RerunResult> SubmitRerunAsync(
        long userId, string username, int[] commandIds, (int SessionId, string Filter)? selection = null)
    {
        var sources = await commandDataService.GetCommandRerunSnapshotsAsync(commandIds, selection?.SessionId, userId);
        if (sources.Count == 0 || sources.Count != commandIds.Length)
        {
            return new RerunResult.Unavailable();
        }

        var first = sources[0];
        var command = selection?.Filter ?? first.CommandText;
        if (sources.Any(source => source.CommandText != command))
        {
            return new RerunResult.Unavailable();
        }
        if (sources.Any(source => source.RootPath != first.RootPath || source.Priority != first.Priority))
        {
            return new RerunResult.MixedSettings();
        }

        var files = sources.Select(source => source.FilePath).ToArray();
        var (session, correlationId) = await QueueAsync(userId, username, first.RootPath, first.ProjectName, files,
            [(first.CommandText, first.Priority)]);
        return new RerunResult.Attempted(session, first.SourceCommandId, correlationId);
    }

    private async Task<(SessionCreateResult Session, string CorrelationId)> QueueAsync(
        long userId, string username, string rootPath, string? projectName, IReadOnlyList<string> files,
        IReadOnlyList<(string Code, int Priority)> commands)
    {
        var correlationId = Guid.NewGuid().ToString("N");
        var session = await sessionDataService.CreateSessionWithCommandsAsync(
            commands.Select(command => command.Code), files, userId, username, files.Count, rootPath, projectName,
            commands.Select(command => command.Priority), correlationId, rateLimitOptions.Value.MaxFilesPerUserPerDay);
        return (session, correlationId);
    }
}
