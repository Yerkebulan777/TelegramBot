using TelegramBot.Core.Config;
using TelegramBot.Core.Models;
using TelegramBot.Server.Services.Infrastructure.Telegram;

namespace TelegramBot.Server.Services.Application.Handlers;

public abstract class CallbackHandlerBase(ILogger logger)
{
    protected readonly ILogger Logger = logger;

    public virtual HashSet<string> SupportedPrefixes { get; } = [];

    public abstract Task HandleAsync(CallbackContext context, CancellationToken cancellationToken = default);

    protected void LogInvalidInput(string fieldName, object? value, string? username, long userId)
    {
        Logger.LogWarning("Invalid {FieldName} '{Value}' from user {Username} ({UserId})", fieldName, value, username, userId);
    }

    /// <summary>
    /// Пытается распарсить положительный int из callback-аргумента.
    /// При неудаче логирует через LogInvalidInput и возвращает false.
    /// </summary>
    protected bool TryParseId(CallbackContext context, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out int id)
    {
        if (!int.TryParse(context.ParsedCallback.Argument, out id) || id <= 0)
        {
            LogInvalidInput("ID", context.ParsedCallback.Argument, context.Username, context.UserId);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Проверяет, что путь не выходит за пределы корневой директории.
    /// При нарушении логирует предупреждение; реакцию на отказ выбирает вызывающий код.
    /// </summary>
    protected bool ValidatePathWithinRoot(string rootPath, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? path, string action, CallbackContext context)
    {
        if (!string.IsNullOrEmpty(path) && FileSystemOptions.IsPathWithinRoot(rootPath, path))
        {
            return true;
        }

        Logger.LogWarning("Rejected {Action} outside root. User={Username} ({UserId}), Path={Path}",
            action, context.Username, context.UserId, path);
        return false;
    }

    /// <summary><see cref="ValidatePathWithinRoot"/> с готовым ответом пользователю. <c>true</c> — путь отклонён.</summary>
    protected async Task<bool> RejectOutsideRootAsync(
        TelegramOutputService outputService, CallbackContext context, string rootPath, string? path, string action)
    {
        if (ValidatePathWithinRoot(rootPath, path, action, context))
        {
            return false;
        }

        await outputService.AnswerCallbackAsync(context, "⚠ Недопустимый путь.");
        return true;
    }
}
