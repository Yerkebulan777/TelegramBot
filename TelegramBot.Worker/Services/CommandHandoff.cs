using System.Diagnostics;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Models;

namespace TelegramBot.Worker.Services;

/// <summary>Owns the request and response artifacts for one BIM command attempt.</summary>
public sealed class CommandHandoff(
    CommandPreparer preparer,
    CommandTaskFileStore files,
    ResultAnalyzer analyzer,
    RevitTemporaryDirectoryCleaner directoryCleaner)
{
    internal Attempt ForCommand(PendingCommand command) => new(command, preparer, files, analyzer, directoryCleaner);

    internal readonly record struct PreparationOutcome(
        ProcessStartInfo? StartInfo,
        string? ErrorMessage,
        bool IsUpToDate = false,
        string? ExportFolder = null);

    internal readonly struct Attempt(
        PendingCommand command,
        CommandPreparer preparer,
        CommandTaskFileStore files,
        ResultAnalyzer analyzer,
        RevitTemporaryDirectoryCleaner directoryCleaner)
    {
        private readonly bool _usesMergeDwg = command.CommandText == CommandCodes.MergeDwg;

        internal async Task<PreparationOutcome> PrepareAsync(CancellationToken ct)
        {
            var preparation = await preparer.PrepareAsync(command, _usesMergeDwg, ct);
            if (preparation.IsUpToDate)
            {
                return new PreparationOutcome(null, null, IsUpToDate: true, ExportFolder: preparation.ExportFolder);
            }

            if (!preparation.IsReady)
            {
                return new PreparationOutcome(null, preparation.ErrorMessage);
            }

            if (!_usesMergeDwg && !files.Create(command))
            {
                var (_, taskFilePath) = files.GetPaths(command.CommandId, command.FilePath ?? string.Empty);
                throw new IOException(
                    $"Failed to write task file in TaskDirectory '{taskFilePath}'. " +
                    "AddIn cannot proceed without the task file. Check FileSystem:TaskDirectory permissions, disk space, and antivirus.");
            }

            return new PreparationOutcome(
                preparer.CreateProcessStartInfo(command, preparation.GetConfiguration(), _usesMergeDwg),
                null);
        }

        internal async Task<ResultAnalyzer.CommandResult?> ReadResultAsync(Process? process, Stopwatch sw, CancellationToken ct)
        {
            var (result, temporaryDirectory) = await analyzer.ReadAsync(command, _usesMergeDwg, process, sw, ct);
            directoryCleaner.Schedule(temporaryDirectory, command.FilePath, command.CommandId);
            return result;
        }

        internal void Cleanup() => files.Cleanup(command.CommandId, command.FilePath ?? string.Empty, _usesMergeDwg);
    }
}
