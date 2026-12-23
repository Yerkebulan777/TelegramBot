namespace TelegramBot.Core.Config;

public sealed class LlmOptions
{
    public const string SectionName = "Llm";

    /// <summary>Полный URL chat-completions (OpenAI-совместимый endpoint).</summary>
    public string Endpoint { get; init; } = string.Empty;
    public string ApiKey { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public int TimeoutSeconds { get; init; } = 60;

    /// <summary>Максимальный размер контекста DATA-экспорта (символы), передаваемого модели.</summary>
    public int MaxContextChars { get; init; } = 40_000;
    public int MaxQuestionsPerUserPerDay { get; init; } = 20;
}
