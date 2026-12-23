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
        // PooledConnectionLifetime: долгоживущий клиент переустанавливает соединения при смене endpoint/DNS.
        var client = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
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
            using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attemptTimeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, _options.Endpoint)
                {
                    Content = new StringContent(requestJson, Encoding.UTF8, "application/json"),
                };
                using HttpResponseMessage response = await _httpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, attemptTimeout.Token);

                if (response.IsSuccessStatusCode)
                {
                    answer = ParseAnswer(await ReadBoundedAsync(response, attemptTimeout.Token));
                    break;
                }

                var status = (int)response.StatusCode;
                logger.LogWarning("LLM call failed: status={Status}, attempt={Attempt}", status, attempt);
                if (attempt != 1 || status is not (429 or >= 500))
                {
                    throw new InvalidOperationException($"Сервис ИИ недоступен (HTTP {status}).");
                }
            }
            catch (OperationCanceledException ex) when (attemptTimeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException("Истекло время ожидания ответа сервиса ИИ.", ex);
            }
            catch (Exception ex) when (attempt == 1 && (ex is HttpRequestException or IOException))
            {
                logger.LogWarning("LLM transport error, retrying: error={Error}", ex.Message);
            }
            catch (IOException ex)
            {
                throw new HttpRequestException("Не удалось прочитать ответ сервиса ИИ.", ex);
            }

            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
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
        using var reader = new StreamReader(stream, leaveOpen: true);
        var buffer = new char[4096];
        var result = new StringBuilder();

        while (true)
        {
            var remaining = MaxResponseChars - result.Length;
            // Один дополнительный символ отличает конец ответа на лимите от превышения.
            var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)), cancellationToken);
            if (read == 0)
            {
                return result.ToString();
            }
            if (read > remaining)
            {
                throw new InvalidOperationException("Сервис ИИ вернул слишком большой ответ.");
            }

            _ = result.Append(buffer, 0, read);
        }
    }
}
