using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Diagnostics;
using TelegramBot.BimLib.Config;
using TelegramBot.BimLib.Helpers;
using TelegramBot.BimLib.Models;
using TelegramBot.BimLib.Native;

namespace TelegramBot.BimLib.Monitor;

/// <summary>
/// Автоматическое закрытие диалоговых окон Revit (#32770).
/// Закрытие — 3 стратегии:
/// <list type="number">
///   <item>Клик известной кнопки по тексту (CloseButtonTexts) среди Button-контролов</item>
///   <item>WM_CLOSE + WM_SYSCOMMAND + SC_CLOSE</item>
///   <item>Запрос kill tracked-процесса через ProcessRunner (после MaxDismissAttempts)</item>
/// </list>
/// </summary>
public sealed class DialogDismisser(ILogger<DialogDismisser> logger, IOptions<DialogDismisserOptions> optionsAccessor)
{
    private readonly ILogger<DialogDismisser> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly DialogDismisserOptions _options = optionsAccessor.Value;
    private readonly ConcurrentDictionary<int, int> _dismissAttempts = new();

    private const string _dialogWindowClass = "#32770";
    private static readonly TimeSpan CloseVerificationDelay = TimeSpan.FromMilliseconds(500);
    private static readonly string[] ChangesNotSavedButtons = ["Do not save the project", "Don't Save", "No guardar el proyecto", "Не сохранять проект", "Не сохранять"];
    private static readonly string[] SaveFileButtons = ["No", "Нет"];
    private static readonly string[] CloseWithoutSavingButtons = ["Relinquish all elements and worksets", "Relinquish elements and worksets", "Освободить все элементы и рабочие наборы"];
    private static readonly string[] LocalChangesButtons = ["Close the local file", "Закрыть локальный файл"];
    private static readonly string[] CloseOrOkButtons = ["Close", "OK", "Закрыть", "ОК"];

    /// <summary>
    /// Проверяет и закрывает диалоговые окна tracked-команды.
    /// Счётчик попыток — по CommandId (PID на Windows переиспользуется).
    /// Возвращает true, если ProcessRunner должен убить tracked-процесс.
    /// </summary>
    public async Task<bool> NeedsProcessKillAfterDismissAsync(int commandId, uint processId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var dialogs = FindDialogs(processId);
        if (dialogs.Count == 0)
        {
            _ = _dismissAttempts.TryRemove(commandId, out _);
            return false;
        }

        var debugEnabled = _logger.IsEnabled(LogLevel.Debug);
        var dismissed = false;
        var hasActionableDialog = false;

        foreach (var hwndDlg in dialogs)
        {
            var info = WindowInfo.FromHandle(hwndDlg);
            if (debugEnabled)
            {
                _logger.LogDebug("Dialog: {Info}", info);
            }

            if (IsExcluded(info.WindowTitle))
            {
                _logger.LogDebug("Dialog excluded: '{Title}'", info.WindowTitle);
                continue;
            }

            hasActionableDialog = true;

            if (await TryClickKnownDialogButtonAsync(hwndDlg, info.WindowTitle, ct) is { } dialogButton)
            {
                _logger.LogInformation("Dialog dismissed: title='{Title}', btn='{Button}', pid={Pid}, strategy=title",
                    info.WindowTitle, dialogButton, processId);
                dismissed = true;
                continue;
            }

            // Стратегия 1: поиск и клик по известному тексту кнопки
            if (await TryClickButtonAsync(hwndDlg, _options.CloseButtonTexts, ct) is { } knownButton)
            {
                _logger.LogInformation("Dialog dismissed: title='{Title}', btn='{Button}', pid={Pid}", info.WindowTitle, knownButton, processId);
                dismissed = true;
                continue;
            }

            // Стратегия 2: WM_CLOSE + WM_SYSCOMMAND + SC_CLOSE
            if (await TryCloseDialogViaWindowMessageAsync(hwndDlg, ct))
            {
                _logger.LogInformation("Dialog dismissed: title='{Title}', pid={Pid}, strategy=WM_CLOSE", info.WindowTitle, processId);
                dismissed = true;
            }
            else
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning("Cannot dismiss dialog: {Info}, content={Content}", info, DescribeDialogContent(hwndDlg));
                }
                if (debugEnabled)
                {
                    WindowUtil.LogAllChildWindows(_logger, hwndDlg, $"DialogDismisser PID={processId}");
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        if (dismissed)
        {
            _ = _dismissAttempts.TryRemove(commandId, out _);
        }
        else if (hasActionableDialog && _options.MaxDismissAttempts > 0)
        {
            var attempts = _dismissAttempts.AddOrUpdate(commandId, 1, (_, count) => count + 1);
            _logger.LogWarning("Dismiss fail: id={CommandId}, pid={ProcessId} (attempt {Attempts}/{Max})",
                commandId, processId, attempts, _options.MaxDismissAttempts);

            if (attempts >= _options.MaxDismissAttempts)
            {
                _logger.LogWarning(
                    "Dismiss fail limit: id={CommandId}, pid={ProcessId} after {Max} attempts; requesting tracked kill",
                    commandId, processId, _options.MaxDismissAttempts);
                _ = _dismissAttempts.TryRemove(commandId, out _);
                return true;
            }
        }
        else if (hasActionableDialog)
        {
            _logger.LogWarning("Dismiss fail: id={CommandId}, pid={ProcessId} (auto-kill off)", commandId, processId);
        }

        return false;
    }

    /// <summary>Убирает счётчики команд, которых уже нет в tracking.</summary>
    public void PruneInactiveCommands(IReadOnlySet<int> activeCommandIds)
    {
        foreach (var commandId in _dismissAttempts.Keys)
        {
            if (!activeCommandIds.Contains(commandId))
            {
                _ = _dismissAttempts.TryRemove(commandId, out _);
            }
        }
    }

    /// <summary>
    /// Ищет enabled Revit-диалоги класса #32770 для указанного процесса.
    /// </summary>
    private static List<IntPtr> FindDialogs(uint processId)
    {
        var mainWindow = GetMainWindowHandle(processId);

        return WindowUtil.GetTopLevelWindows(
            className: _dialogWindowClass,
            processId: processId)
            .Where(hwnd => hwnd != mainWindow)
            .Where(User32.IsWindowEnabledSafe)
            .OrderBy(WindowUtil.GetWindowTitle)
            .ToList();
    }

    /// <summary>Получает handle главного окна процесса. Возвращает IntPtr.Zero при ошибке.</summary>
    private static IntPtr GetMainWindowHandle(uint processId)
    {
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.MainWindowHandle;
        }
        catch (Exception ex)
        {
            WinApiHelper.LogError(nameof(GetMainWindowHandle), ex, $"processId={processId}");
            return IntPtr.Zero;
        }
    }

    /// <summary>Проверяет, исключён ли заголовок диалога из автозакрытия.</summary>
    private bool IsExcluded(string title)
    {
        return _options.ExclusionDialogTitles.Any(ex => title.Contains(ex, StringComparison.OrdinalIgnoreCase));
    }

    private Task<string?> TryClickKnownDialogButtonAsync(IntPtr hwndDlg, string title, CancellationToken ct)
    {
        string[]? buttons = title switch
        {
            var t when ContainsAny(t, "Changes Not Saved", "Cambios no guardados") => ChangesNotSavedButtons,
            var t when ContainsAny(t, "Save File") => SaveFileButtons,
            var t when ContainsAny(t, "Close Project Without Saving", "Editable Elements") => CloseWithoutSavingButtons,
            var t when ContainsAny(t, "Local Changes Not Synchronized with Central") => LocalChangesButtons,
            var t when ContainsAny(t, "Elements Lost on Import", "Navisworks NWC Exporter") => CloseOrOkButtons,
            _ => null
        };

        return buttons == null ? Task.FromResult<string?>(null) : TryClickButtonAsync(hwndDlg, buttons, ct);
    }

    private static bool ContainsAny(string value, params ReadOnlySpan<string> needles)
    {
        foreach (var needle in needles)
        {
            if (value.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Ищет кнопку с известным текстом среди Button-контролов.
    /// Для найденного контрола применяет BM_CLICK + WM_COMMAND + BN_CLICKED.
    /// </summary>
    private async Task<string?> TryClickButtonAsync(IntPtr hwndDlg, IEnumerable<string> buttonTexts, CancellationToken ct)
    {
        var buttons = WindowUtil.EnumerateChildWindows(hwndDlg, "Button");
        if (buttons.Count == 0)
        {
            return null;
        }

        var enabledButtons = new List<(IntPtr Handle, string CleanText)>(buttons.Count);
        foreach (var button in buttons)
        {
            if (User32.IsWindowEnabledSafe(button))
            {
                enabledButtons.Add((button, WindowUtil.GetWindowTitle(button).Replace("&", "").Trim()));
            }
        }

        if (enabledButtons.Count == 0)
        {
            return null;
        }

        foreach (var name in buttonTexts)
        {
            foreach (var (button, cleanText) in enabledButtons)
            {
                if (!string.Equals(cleanText, name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!User32.IsWindowEnabledSafe(button))
                {
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                _logger.LogDebug("Known button: text='{Text}', hwnd={Hwnd}, class='{Class}'", cleanText, button, cleanText);

                WindowUtil.SendButtonClick(button);
                WindowUtil.SendButtonCommandClick(hwndDlg, button);

                // PostMessage лишь ставит клик в очередь: клик засчитан, только если диалог реально закрылся.
                await Task.Delay(CloseVerificationDelay, ct);
                if (!HasDialogClosed(hwndDlg))
                {
                    _logger.LogDebug("Button click unverified (dialog still present): text='{Text}'", cleanText);
                    continue;
                }

                return cleanText;
            }
        }

        return null;
    }

    /// <summary>
    /// Краткое содержимое диалога: тексты дочерних контролов (static-текст сообщения, кнопки),
    /// склеенные через " | ", максимум 300 символов. Даёт понять, ЧТО показал Revit,
    /// даже когда заголовок диалога пуст.
    /// </summary>
    private static string DescribeDialogContent(IntPtr hwndDlg)
    {
        const int maxLength = 300;
        var parts = new List<string>();
        var total = 0;

        foreach (var child in WindowUtil.EnumerateChildWindows(hwndDlg))
        {
            var text = WindowUtil.GetWindowTitle(child);
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var clean = text.Replace("&", "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            parts.Add(clean);
            total += clean.Length + 3;
            if (total >= maxLength)
            {
                parts.Add("...");
                break;
            }
        }

        return parts.Count == 0 ? "<empty>" : string.Join(" | ", parts);
    }

    private static bool HasDialogClosed(IntPtr hwndDlg) =>
        !User32.IsWindowEnabledSafe(hwndDlg) && !User32.IsWindowVisibleSafe(hwndDlg);

    /// <summary>
    /// Закрывает диалог через отправку WM_CLOSE и WM_SYSCOMMAND + SC_CLOSE.
    /// Используется как последняя попытка перед запросом kill через ProcessRunner.
    /// </summary>
    private static async Task<bool> TryCloseDialogViaWindowMessageAsync(IntPtr hwndDlg, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            // Сначала пробуем WM_CLOSE
            _=User32.PostMessageSafe(hwndDlg, Win32Consts.WmClose, IntPtr.Zero, IntPtr.Zero);

            // Затем WM_SYSCOMMAND + SC_CLOSE (закрытие через системное меню)
            _=User32.PostMessageSafe(hwndDlg, Win32Consts.WmSysCommand,
                new IntPtr(Win32Consts.ScClose), IntPtr.Zero);

            // Ждём немного, чтобы проверить, закрылось ли окно
            await Task.Delay(CloseVerificationDelay, ct);

            // Если окно всё ещё существует — считаем что не закрылось
            return HasDialogClosed(hwndDlg);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            WinApiHelper.LogError(nameof(TryCloseDialogViaWindowMessageAsync), ex,
                $"hWnd={hwndDlg}");
            return false;
        }
    }
}
