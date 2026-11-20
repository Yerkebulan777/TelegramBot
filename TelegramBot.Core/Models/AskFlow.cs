namespace TelegramBot.Core.Models;

/// <summary>Модель с успешным экспортом DATA для потока /ask.</summary>
public sealed record AskModel(string FilePath, string ExportFolder);

/// <summary>
/// Состояние потока /ask: выбор модели из списка и ввод текста вопроса.
/// Активен, пока список моделей не пуст (аналог <see cref="UserSession.AwaitingRootPath"/>).
/// </summary>
public sealed class AskFlow
{
    private readonly List<AskModel> _models = [];

    public IReadOnlyList<AskModel> Models => _models;

    /// <summary>null — ждём номер модели; иначе — ждём текст вопроса.</summary>
    public int? SelectedIndex { get; private set; }

    public bool IsAwaiting => _models.Count > 0;

    public AskModel Selected => SelectedIndex.HasValue
        ? _models[SelectedIndex.Value]
        : throw new InvalidOperationException("Ask model is not selected yet.");

    public void Begin(IEnumerable<AskModel> models)
    {
        _models.Clear();
        _models.AddRange(models);
        SelectedIndex = null;
    }

    /// <summary>Выбор по номеру из списка (1-based). Возвращает false, если номер вне списка.</summary>
    public bool TrySelect(int oneBasedNumber)
    {
        if (oneBasedNumber < 1 || oneBasedNumber > _models.Count)
        {
            return false;
        }

        SelectedIndex = oneBasedNumber - 1;
        return true;
    }

    public void End()
    {
        _models.Clear();
        SelectedIndex = null;
    }
}
