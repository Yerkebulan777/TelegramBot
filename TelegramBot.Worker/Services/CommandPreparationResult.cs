using TelegramBot.Core.Config;

namespace TelegramBot.Worker.Services;

/// <summary>Explicit, mutually exclusive outcome of command preparation before a process starts.</summary>
public sealed class CommandPreparationResult
{
    private readonly CommandConfig? _configuration;

    public bool IsReady { get; }
    public bool IsUpToDate { get; }
    public string? ErrorMessage { get; }
    public string? ExportFolder { get; }

    private CommandPreparationResult(
        CommandConfig? configuration,
        string? errorMessage,
        bool isUpToDate = false,
        string? exportFolder = null)
    {
        _configuration = configuration;
        ErrorMessage = errorMessage;
        IsUpToDate = isUpToDate;
        ExportFolder = exportFolder;
        IsReady = configuration is not null;
    }

    public static CommandPreparationResult Ready(CommandConfig configuration) => new(configuration, null);

    public static CommandPreparationResult UpToDate(string? exportFolder) =>
        new(null, null, isUpToDate: true, exportFolder: exportFolder);

    public static CommandPreparationResult Failed(string errorMessage) => new(null, errorMessage);

    public CommandConfig GetConfiguration() => _configuration
        ?? throw new InvalidOperationException("Command preparation has no process configuration.");
}
