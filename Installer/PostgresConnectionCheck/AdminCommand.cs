using System.Text;
using System.Text.Json.Nodes;

namespace TelegramBot.Installer;

/// <summary>Узнаёт Telegram ID администратора во время установки: тот пишет боту, а мы читаем getUpdates.</summary>
internal static class AdminCommand
{
    // Старые сообщения (до 24 ч в очереди Telegram) могли прислать посторонние.
    private static readonly TimeSpan MaxMessageAge = TimeSpan.FromMinutes(10);

    /// <summary>Пишет в <paramref name="outputPath"/> ID и имя отправителя, при неудаче — причину.</summary>
    internal static async Task<int> FindAsync(string serverDirectory, string outputPath)
    {
        try
        {
            var token = ApplicationSettings.TryGetLocalToken(serverDirectory)
                ?? throw new InvalidOperationException("Токен бота не найден в appsettings.Local.json.");
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var response = await client.GetAsync($"https://api.telegram.org/bot{token}/getUpdates");
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"Telegram ответил HTTP {(int)response.StatusCode}. Проверьте токен и повторите через несколько секунд.");
            }

            // Время берём у Telegram: часы этого ПК могут спешить.
            var sender = PickSender(await response.Content.ReadAsStringAsync(), response.Headers.Date ?? DateTimeOffset.UtcNow)
                ?? throw new InvalidOperationException("Свежих личных сообщений боту нет. Отправьте ему сообщение и повторите.");
            await File.WriteAllLinesAsync(outputPath, [sender.Id.ToString(), sender.Name], Encoding.UTF8);
            return 0;
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(outputPath, ex.Message, Encoding.UTF8);
            return 1;
        }
    }

    /// <summary>Отправитель последнего свежего личного сообщения или <c>null</c>.</summary>
    private static (long Id, string Name)? PickSender(string updatesJson, DateTimeOffset now)
    {
        var message = (JsonNode.Parse(updatesJson)?["result"]?.AsArray() ?? [])
            .Select(update => update?["message"])
            .LastOrDefault(m => (string?)m?["chat"]?["type"] == "private"
                && (bool?)m["from"]?["is_bot"] == false
                && now - DateTimeOffset.FromUnixTimeSeconds((long)m["date"]!) < MaxMessageAge);
        if (message?["from"] is not { } from)
        {
            return null;
        }

        var name = $"{(string?)from["first_name"]} {(string?)from["last_name"]}".Trim();
        if ((string?)from["username"] is { } username)
        {
            name += $" (@{username})";
        }

        return ((long)from["id"]!, name);
    }
}
