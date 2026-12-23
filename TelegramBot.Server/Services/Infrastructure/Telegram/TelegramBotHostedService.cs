using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using TelegramBot.Data;
using TelegramBot.Server.Services.Application;

namespace TelegramBot.Server.Services.Infrastructure.Telegram;

public sealed class TelegramBotHostedService(
    ITelegramBotClient botClient,
    CommandAppService commandAppService,
    SchemaReadyGate schemaReadyGate,
    IHostApplicationLifetime lifetime,
    ILogger<TelegramBotHostedService> logger,
    SessionManager sessionManager) : BackgroundService
{
    /// <summary>
    /// Максимальное количество обновлений Telegram, обрабатываемых параллельно.
    /// Значение 10 обеспечивает высокую пропускную способность при пиковой нагрузке,
    /// не перегружая при этом Telegram API (rate limits) и PostgreSQL.
    /// </summary>
    private const int MaxConcurrentUpdates = 10;

    /// <summary>
    /// Общий лимит принятых обновлений в канале, в цепочках и в обработке.
    /// </summary>
    private const int MaxOutstandingUpdates = 200;
    private readonly SemaphoreSlim _outstandingSlots = new(MaxOutstandingUpdates, MaxOutstandingUpdates);

    /// <summary>
    /// Канал для асинхронной очереди входящих обновлений.
    /// HandleUpdateAsync пишет, ProcessUpdatesAsync читает и обрабатывает параллельно.
    /// </summary>
    private readonly Channel<Update> _updateChannel = Channel.CreateBounded<Update>(
        new BoundedChannelOptions(MaxOutstandingUpdates)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });

    private const int MaxSeenUpdateIds = 4096;
    private readonly HashSet<long> _seenUpdateIds = [];
    private readonly Queue<long> _seenUpdateOrder = new();
    private readonly object _seenUpdateGate = new();

    private static readonly TimeSpan UpdateDrainTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan UpdateCancelGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan[] CommandSetupRetryBackoff =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await schemaReadyGate.WaitAsync(stoppingToken);

        BotCommand[] commands =
        [
            new() { Command = "export", Description = "Export to different formats" },
            new() { Command = "automation", Description = "Automation features" },
            new() { Command = "ask", Description = "Ask a question about model data" },
            new() { Command = "status", Description = "Check your command queue" },
            new() { Command = "help", Description = "Show help menu" }
        ];

        logger.LogInformation("Configuring bot commands: count={Count}", commands.Length);
        if (!await TryConfigureBotCommandsAsync(commands, stoppingToken))
        {
            return;
        }

        // Не linked к stoppingToken: иначе ReadAllAsync оборвётся сразу и буфер (до 200) пропадёт.
        using var processingCts = new CancellationTokenSource();
        var processingTask = ProcessUpdatesAsync(processingCts.Token);

        logger.LogInformation("Polling start: concurrency={MaxConcurrency}, capacity={Capacity}",
            MaxConcurrentUpdates, MaxOutstandingUpdates);

        var receiverOptions = new ReceiverOptions
        {
            AllowedUpdates = [UpdateType.Message, UpdateType.CallbackQuery]
        };

        var updateHandler = new DefaultUpdateHandler(
            updateHandler: HandleUpdateAsync,
            errorHandler: HandleErrorAsync
        );

        // StartReceiving использует stoppingToken — при shutdown SDK перестанет присылать новые обновления
        botClient.StartReceiving(updateHandler, receiverOptions, stoppingToken);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (TaskCanceledException)
        {
            // Expected when the host is stopping
        }

        // Complete writer, чтобы ReadAllAsync дочитал буфер. Cancel в finally — одна ветка
        // и для успешного drain (задача уже completed), и для зависших handlers.
        _ = _updateChannel.Writer.TryComplete();
        try
        {
            await processingTask.WaitAsync(UpdateDrainTimeout);
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "Update drain still running after {DrainSeconds}s, cancelling in-flight handlers",
                UpdateDrainTimeout.TotalSeconds);
        }
        finally
        {
            await processingCts.CancelAsync();
            try
            {
                await processingTask.WaitAsync(UpdateCancelGrace);
            }
            catch (TimeoutException)
            {
                logger.LogWarning("In-flight updates did not stop after cancel");
            }
            catch (Exception) when (processingTask.IsCompleted)
            {
                // Cancel или fault — CTS всё равно уйдёт в Dispose через using.
            }
        }

        logger.LogInformation("Polling stopped");
    }

    /// <summary>
    /// Регистрирует меню бота. Пока Telegram недоступен — retry, чтобы хост
    /// (и иконка в трее) остались живы, а не упали вместе с polling.
    /// </summary>
    private async Task<bool> TryConfigureBotCommandsAsync(BotCommand[] commands, CancellationToken stoppingToken)
    {
        var attempt = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await botClient.SetMyCommands(commands, cancellationToken: stoppingToken);
                logger.LogInformation("Bot commands configured");
                return true;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                attempt++;
                var delayIndex = Math.Min(attempt, CommandSetupRetryBackoff.Length) - 1;
                var delay = CommandSetupRetryBackoff[delayIndex];
                if (attempt == 1)
                {
                    logger.LogWarning(ex,
                        "Configure bot commands attempt {Attempt} failed, retrying in {Delay}s",
                        attempt, delay.TotalSeconds);
                }
                else if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(ex,
                        "Configure bot commands attempt {Attempt} failed, retrying in {Delay}s",
                        attempt, delay.TotalSeconds);
                }
                try
                {
                    await Task.Delay(delay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Фоновая задача: читает обновления из канала и ставит их в per-user цепочки.
    /// Глобальный семафор ограничивает число одновременно обрабатываемых обновлений,
    /// а цепочка гарантирует порядок одного пользователя, не занимая слоты его очередью.
    /// </summary>
    private async Task ProcessUpdatesAsync(CancellationToken ct)
    {
        using var globalSlots = new SemaphoreSlim(MaxConcurrentUpdates);
        var tailsByUser = new Dictionary<long, Task>();
        var tailsGate = new object();

        async Task RunChainedAsync(Update update, Task previous, CancellationToken token)
        {
#pragma warning disable VSTHRD003 // Предшественник цепочки запущен не в этом контексте намеренно.
            try { await previous; } catch { /* Предшественник уже залогировал свою ошибку. */ }
#pragma warning restore VSTHRD003

            try { await globalSlots.WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) when (token.IsCancellationRequested) { return; }

            try { await ProcessUpdateAsync(update, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Shutdown.
            }
            catch (OperationCanceledException)
            {
                logger.LogWarning("Update {UpdateId} cancelled", update.Id);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Update {UpdateId} error", update.Id);
            }
            finally
            {
                try { _ = globalSlots.Release(); } catch (ObjectDisposedException) { /* shutdown race */ }
            }
        }

        try
        {
            await foreach (var update in _updateChannel.Reader.ReadAllAsync(ct))
            {
                var userId = update.Message?.From?.Id ?? update.CallbackQuery?.From?.Id ?? 0;
                lock (tailsGate)
                {
                    _ = tailsByUser.TryGetValue(userId, out var previous);
                    var current = RunChainedAsync(update, previous ?? Task.CompletedTask, ct);
                    tailsByUser[userId] = current;
                    _ = current.ContinueWith((completed, state) =>
                    {
                        _ = _outstandingSlots.Release();
                        var (key, task) = ((long, Task))state!;
                        lock (tailsGate)
                        {
                            if (tailsByUser.TryGetValue(key, out var tail) && ReferenceEquals(tail, task))
                            {
                                _ = tailsByUser.Remove(key);
                            }
                        }
                    }, (userId, current), TaskScheduler.Default);
                }
            }

            Task[] pending;
            lock (tailsGate) { pending = [.. tailsByUser.Values]; }
            await Task.WhenAll(pending);
        }
        catch (OperationCanceledException)
        {
            // При остановке writer уже закрыт. Обновления из канала больше не попадут в цепочки.
            while (_updateChannel.Reader.TryRead(out _))
            {
                _ = _outstandingSlots.Release();
            }

            logger.LogDebug("Chained processing stopped (shutdown)");
        }
    }

    /// <summary>
    /// Обрабатывает одно обновление Telegram: маппинг, валидация, вызов бизнес-логики.
    /// Вызывается из <see cref="ProcessUpdatesAsync"/> параллельно для разных обновлений.
    /// Per-user блокировка через <see cref="SessionManager.AcquireUserLockAsync"/> гарантирует,
    /// что обновления одного пользователя обрабатываются последовательно.
    /// </summary>
    private async Task ProcessUpdateAsync(Update update, CancellationToken ct)
    {
        if (update.Message is { Text: not null, From: not null, Chat.Type: ChatType.Private } message)
        {
            logger.LogDebug("Update: id={UpdateId}, type={UpdateType}, input=Message", update.Id, update.Type);

            using (await sessionManager.AcquireUserLockAsync(message.From.Id, ct))
            {
                await commandAppService.HandleUserCommandAsync(message, ct);
            }

            return;
        }

        if (update.CallbackQuery is { } callback)
        {
            _ = callback.Message
                ?? throw new InvalidOperationException("CallbackQuery.Message is null.");

            if (callback.Message.Chat.Type != ChatType.Private)
            {
                logger.LogDebug("Callback in non-private chat ignored: id={UpdateId}", update.Id);
                return;
            }

            logger.LogDebug("Update: id={UpdateId}, type={UpdateType}, input=CallbackQuery", update.Id, update.Type);

            using (await sessionManager.AcquireUserLockAsync(callback.From.Id, ct))
            {
                await commandAppService.HandleCallbackAsync(callback, ct);
            }

            return;
        }

        logger.LogDebug("Update ignored: id={UpdateId}, type={UpdateType}", update.Id, update.Type);
    }

    /// <summary>
    /// Ставит обновление в очередь для параллельной обработки.
    /// SDK вызывает этот метод последовательно и ждёт свободного места при заполнении очереди.
    /// </summary>
    public async Task HandleUpdateAsync(ITelegramBotClient bot, Update update, CancellationToken token)
    {
        lock (_seenUpdateGate)
        {
            if (!_seenUpdateIds.Add(update.Id))
            {
                logger.LogDebug("Duplicate update dropped: id={UpdateId}", update.Id);
                return;
            }

            _seenUpdateOrder.Enqueue(update.Id);
            while (_seenUpdateOrder.Count > MaxSeenUpdateIds)
            {
                _seenUpdateIds.Remove(_seenUpdateOrder.Dequeue());
            }
        }

        var slotAcquired = false;
        try
        {
            await _outstandingSlots.WaitAsync(token);
            slotAcquired = true;
            await _updateChannel.Writer.WriteAsync(update, token);
            slotAcquired = false; // После записи место освобождает читатель.
        }
        catch (ChannelClosedException ex)
        {
            logger.LogWarning(ex,
                "Dropped update {UpdateId}: channel closed (shutdown); Telegram offset already advanced",
                update.Id);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning(
                "Dropped update {UpdateId}: enqueue cancelled (shutdown); Telegram offset already advanced",
                update.Id);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Enqueue update {UpdateId} fail", update.Id);
        }
        finally
        {
            if (slotAcquired)
            {
                _ = _outstandingSlots.Release();
            }
        }
    }

    private Task HandleErrorAsync(ITelegramBotClient client, Exception exception, CancellationToken token)
    {
        if (exception is ApiRequestException { ErrorCode: 409 })
        {
            logger.LogCritical(exception,
                "Polling conflict: another instance is using this bot token; stopping host");
            lifetime.StopApplication();
            return Task.CompletedTask;
        }

        logger.LogError(exception, "Polling error");
        return Task.CompletedTask;
    }
}
