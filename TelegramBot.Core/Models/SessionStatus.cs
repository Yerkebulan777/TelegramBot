namespace TelegramBot.Core.Models;

/// <summary>Детальный статус сессии.</summary>
public sealed class SessionStatus
{
    public string? ProjectName { get; set; }
    public DateTime CreatedAt { get; set; }
}
