using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TelegramBot.Core.Config;

namespace TelegramBot.Server.Services.Ai;

/// <summary>
/// Клиент chat-completions для OpenAI-совместимого endpoint. Содержимое вопросов и ответов
/// не логируется — только длины и латентность.
/// </summary>
public sealed class LlmClient(IOptions<LlmOptions> options, ILogger<LlmClient> logger)
{
    private const int MaxResponseChars = 1_000_000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly LlmOptions _options = options.Value;
    private readonly HttpClient _httpClient = CreateClient(options.Value);

    private static HttpClient CreateClient(LlmOptions options)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        return client;
    }

    /// <summary>Отвечает на вопрос пользователя. Бросает InvalidOperationException при ошибке сервиса.</summary>
    public async Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
    {
        object payload = new
        {
            model = _options.Model,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt },
            },
        };

        string requestJson = JsonSerializer.Serialize(payload, JsonOptions);
        var startedAt = Stopwatch.StartNew();

        string answer = string.Empty;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var content = new StringContent(requestJson, Encoding.UTF8, "application/json");
                using HttpResponseMessage response = await _httpClient.PostAsync(_options.Endpoint, content, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    logger.LogWarning("LLM call failed: status={Status}, attempt={Attempt}",
                        (int)response.StatusCode, attempt);

                    if ((int)response.StatusCode is 429 or >= 500 && attempt == 1)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2 * attempt), cancellationToken);
                        continue;
                    }

                    throw new InvalidOperationException($"Сервис ИИ недоступен (HTTP {(int)response.StatusCode}).");
                }

                answer = ParseAnswer(await ReadBoundedAsync(response, cancellationToken));
                break;
            }
            catch (HttpRequestException ex) when (attempt == 1)
            {
                logger.LogWarning("LLM transport error, retrying: error={Error}", ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }

        startedAt.Stop();
        logger.LogInformation("LLM answered: model={Model}, promptChars={PromptChars}, answerChars={AnswerChars}, elapsedMs={ElapsedMs}",
            _options.Model, requestJson.Length, answer.Length, startedAt.ElapsedMilliseconds);

        return answer;
    }

    private string ParseAnswer(string responseJson)
    {
        using JsonDocument document = JsonDocument.Parse(responseJson);

        if (!document.RootElement.TryGetProperty("choices", out JsonElement choices)
            || choices.GetArrayLength() == 0
            || !choices[0].TryGetProperty("message", out JsonElement message)
            || !message.TryGetProperty("content", out JsonElement content))
        {
            logger.LogWarning("LLM response has no answer payload");
            throw new InvalidOperationException("Сервис ИИ вернул пустой ответ.");
        }

        return content.GetString() ?? string.Empty;
    }

    private static async Task<string> ReadBoundedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var buffer = new char[MaxResponseChars + 1];
        var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
        if (read > MaxResponseChars)
        {
            throw new InvalidOperationException("Сервис ИИ вернул слишком большой ответ.");
        }

        return new string(buffer, 0, read);
    }
}
