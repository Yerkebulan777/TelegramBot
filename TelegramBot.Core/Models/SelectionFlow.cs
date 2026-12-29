using TelegramBot.Core.Config;
using TelegramBot.Core.Constants;

namespace TelegramBot.Core.Models;

/// <summary>Элемент текущего экрана выбора: папка проекта/раздела/подпапка или файл.</summary>
public readonly record struct SelectionEntry(string Path, bool IsDirectory);

/// <summary>Снимок содержимого текущего экрана выбора для переключения и «Выбрать все» без повторного обхода SMB.</summary>
public sealed record SelectionScreenSnapshot(
    string Path,
    SelectionFlow.Level Level,
    IReadOnlyList<SelectionEntry> Entries);

/// <summary>
/// Состояние и переходы потока выбора задания (selection flow): выбор команд → проект →
/// разделы → файлы → подтверждение. Чистый модуль: не знает про Telegram, БД и файловую
/// систему; токены путей разрешает вызывающий. Логика уровней навигации реализована
/// здесь один раз. Переходы вызываются под per-user блокировкой (ADR-007).
/// </summary>
public sealed class SelectionFlow
{
    /// <summary>Уровень навигации в дереве RootPath → 01_PROJECT → разделы.</summary>
    public enum Level
    {
        /// <summary>Список проектов (текущий путь — корень).</summary>
        Project,

        /// <summary>Список разделов внутри 01_PROJECT.</summary>
        Sections,

        /// <summary>Список файлов внутри раздела.</summary>
        Files
    }

    /// <summary>Итог перехода <see cref="Confirm"/>.</summary>
    public enum ConfirmOutcomeKind
    {
        /// <summary>На уровне проектов ничего не выбрано — отправка заблокирована.</summary>
        BlockedNoProject,

        /// <summary>Файлы не выбраны — отправка заблокирована.</summary>
        BlockedNoFiles,

        /// <summary>На уровне разделов ничего не выбрано — переход заблокирован.</summary>
        BlockedNoSections,

        /// <summary>Переход глубже: открыт проект (01_PROJECT) или следующий раздел очереди.</summary>
        Advanced,

        /// <summary>Сформирована заявка на отправку в очередь.</summary>
        ReadyToSubmit
    }

    /// <summary>Снимок заявки: коды команд × пути файлов. Модуль в БД не пишет.</summary>
    public sealed record JobSubmission(IReadOnlyList<string> Commands, IReadOnlyList<string> Files);

    /// <summary>Результат перехода подтверждения.</summary>
    public sealed record ConfirmOutcome(
        ConfirmOutcomeKind Kind, JobSubmission? Submission = null, Action? UndoNavigation = null);

    private readonly HashSet<string> _selectedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _selectedSections = new(StringComparer.OrdinalIgnoreCase);
    private string[] _sections = [];
    private int _sectionIndex = -1;
    private readonly List<string> _pendingCommands = [];
    private readonly string _projectDirectoryName;
    private readonly string _rvtDirectoryName;
    private string _rootPath;

    public SelectionFlow(string? rootPath = null, string projectDirectoryName = "01_PROJECT", string rvtDirectoryName = "01_RVT")
    {
        _rootPath = rootPath ?? Directory.GetCurrentDirectory();
        _projectDirectoryName = projectDirectoryName;
        _rvtDirectoryName = rvtDirectoryName;
        CurrentPath = _rootPath;
    }

    /// <summary>Текущая папка навигации.</summary>
    public string CurrentPath { get; private set; }

    /// <summary>Коды выбранных команд в порядке выбора.</summary>
    public IReadOnlyList<string> PendingCommands => _pendingCommands;

    /// <summary>Выбранные файлы.</summary>
    public IReadOnlySet<string> SelectedFiles => _selectedFiles;

    /// <summary>Отмеченные на уровне разделов папки разделов.</summary>
    public IReadOnlySet<string> SelectedSections => _selectedSections;

    /// <summary>
    /// Подпись кнопки подтверждения: пока впереди есть разделы очереди, она ведёт в следующий
    /// («Далее (n/m)»), иначе отправляет задание.
    /// </summary>
    public string ConfirmButtonText =>
        HasNextSection ? $"➡️ Далее ({_sectionIndex + 1}/{_sections.Length})" : ButtonTexts.Confirm;

    /// <summary>Текущий уровень навигации.</summary>
    public Level CurrentLevel => GetLevel(CurrentPath, _rootPath, _projectDirectoryName);

    /// <summary>Определяет уровень навигации для произвольного пути.</summary>
    public static Level GetLevel(string path, string rootPath, string projectDirectoryName)
    {
        var normalized = Normalize(path);
        var normalizedRoot = Normalize(rootPath);
        if (normalized == normalizedRoot)
        {
            return Level.Project;
        }

        if (string.Equals(Path.GetFileName(normalized), projectDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            return Level.Sections;
        }

        // Check if current path is inside projectDirectoryName (including deeper subfolders)
        var current = normalized;
        while (current != null && current != normalizedRoot)
        {
            var folderName = Path.GetFileName(current);
            if (string.Equals(folderName, projectDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                return Level.Files;
            }

            current = Path.GetDirectoryName(current);
        }

        return Level.Project;
    }

    // ────────────────────────── Команды ──────────────────────────

    /// <summary>Переключает выбор команды. True — команда теперь выбрана.</summary>
    public bool ToggleCommand(string code)
    {
        if (_pendingCommands.Remove(code))
        {
            return false;
        }

        _pendingCommands.Add(code);
        return true;
    }

    /// <summary>Ставит или снимает выбор команды — целевое состояние, которое несёт кнопка.</summary>
    public void SetCommandSelected(string code, bool selected)
    {
        if (selected != _pendingCommands.Contains(code))
        {
            _ = ToggleCommand(code);
        }
    }

    /// <summary>Применяет выбранные команды и начинает выбор файлов с корня. False — команд нет.</summary>
    public bool ApplyCommands()
    {
        if (_pendingCommands.Count == 0)
        {
            return false;
        }

        CurrentPath = _rootPath;
        return true;
    }

    /// <summary>Выбирает единственную команду и начинает выбор файлов с корня.</summary>
    public void SelectSingleCommand(string code)
    {
        _pendingCommands.Clear();
        _pendingCommands.Add(code);
        CurrentPath = _rootPath;
    }

    // ────────────────────────── Навигация ──────────────────────────

    /// <summary>
    /// Открывает папку по уже разрешённому пути (только навигация). С уровня проектов — одиночный выбор:
    /// предыдущий выбор файлов и разделов сбрасывается, путь углубляется в 01_PROJECT.
    /// Возвращает функцию отката при сбое отрисовки.
    /// </summary>
    public Action OpenFolder(string newPath)
    {
        var previousPath = CurrentPath;
        if (CurrentLevel == Level.Project)
        {
            var previousFiles = _selectedFiles.ToArray();
            var previousSections = _selectedSections.ToArray();
            _selectedFiles.Clear();
            _selectedSections.Clear();
            CurrentPath = Path.Combine(newPath, _projectDirectoryName);
            return () =>
            {
                CurrentPath = previousPath;
                _selectedFiles.Clear();
                _selectedFiles.UnionWith(previousFiles);
                _selectedSections.Clear();
                _selectedSections.UnionWith(previousSections);
            };
        }

        CurrentPath = newPath;
        return () => CurrentPath = previousPath;
    }

    /// <summary>Уровень разделов: переключает отметку раздела; в разделы заходит <see cref="Confirm"/> по очереди. Возвращает функцию отката.</summary>
    public Action ToggleSection(string sectionPath)
    {
        if (_selectedSections.Remove(sectionPath))
        {
            // Снятый раздел не должен незаметно уйти в отправку файлами, выбранными в нём раньше.
            var prefix = sectionPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var removedFiles = new List<string>();
            _ = _selectedFiles.RemoveWhere(file =>
            {
                if (!file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                removedFiles.Add(file);
                return true;
            });
            return () =>
            {
                _ = _selectedSections.Add(sectionPath);
                _selectedFiles.UnionWith(removedFiles);
            };
        }

        _ = _selectedSections.Add(sectionPath);
        return () => _ = _selectedSections.Remove(sectionPath);
    }

    /// <summary>Добавляет разделы к выбору («Выбрать все» на уровне разделов). Возвращает функцию отката.</summary>
    public Action AddSections(IEnumerable<string> sectionPaths)
    {
        var added = sectionPaths.Where(_selectedSections.Add).ToArray();
        return () => _selectedSections.ExceptWith(added);
    }

    /// <summary>
    /// Шаг назад: с уровня файлов — в папку раздела (или вверх из подпапки 01_RVT), сбросив очередь разделов;
    /// иначе — на корень, сбросив отметки разделов. Возвращает функцию отката.
    /// </summary>
    public Action GoBack()
    {
        var previousPath = CurrentPath;
        var previousSections = _selectedSections.ToArray();
        var previousQueue = _sections;
        var previousIndex = _sectionIndex;

        if (CurrentLevel == Level.Files)
        {
            var parent = Path.GetDirectoryName(CurrentPath) ?? _rootPath;
            var parentFileName = Path.GetFileName(parent);

            // If parent is a RVT folder (like 01_RVT), go up one more level to get the section folder
            if (string.Equals(parentFileName, _rvtDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                parent = Path.GetDirectoryName(parent) ?? _rootPath;
            }

            // Назад из очереди разделов возвращает к списку разделов; очередь строится заново.
            ClearQueue();
            CurrentPath = parent;
        }
        else
        {
            _selectedSections.Clear();
            CurrentPath = _rootPath;
        }

        return () =>
        {
            CurrentPath = previousPath;
            _selectedSections.Clear();
            _selectedSections.UnionWith(previousSections);
            _sections = previousQueue;
            _sectionIndex = previousIndex;
        };
    }

    // ────────────────────────── Файлы ──────────────────────────

    /// <summary>
    /// Переключает выбор файла. На уровне проектов — одиночный выбор (сброс + выбор),
    /// на уровнях разделов/файлов — обычный тоггл. Возвращает функцию отката.
    /// </summary>
    public Action ToggleFile(string filePath)
    {
        if (CurrentLevel == Level.Project)
        {
            var previousFiles = _selectedFiles.ToArray();
            _selectedFiles.Clear();
            _selectedFiles.Add(filePath);
            return () =>
            {
                _selectedFiles.Clear();
                _selectedFiles.UnionWith(previousFiles);
            };
        }

        if (_selectedFiles.Remove(filePath))
        {
            return () => _ = _selectedFiles.Add(filePath);
        }

        _selectedFiles.Add(filePath);
        return () => _ = _selectedFiles.Remove(filePath);
    }

    /// <summary>Добавляет файлы к выбору («Выбрать все»). Возвращает функцию отката.</summary>
    public Action AddFiles(IEnumerable<string> filePaths)
    {
        var added = filePaths.Where(_selectedFiles.Add).ToArray();
        return () => _selectedFiles.ExceptWith(added);
    }

    /// <summary>Снимает выбор с файлов (кнопка группы). Возвращает функцию отката.</summary>
    public Action RemoveFiles(IEnumerable<string> filePaths)
    {
        var removed = filePaths.Where(_selectedFiles.Remove).ToArray();
        return () => _selectedFiles.UnionWith(removed);
    }

    // ────────────────────────── Подтверждение ──────────────────────────

    /// <summary>
    /// Кнопка подтверждения. На уровне проектов — продвижение в 01_PROJECT выбранного
    /// проекта; на уровне разделов — очередь из отмеченных разделов и переход в первый; на уровне
    /// файлов — переход в следующий раздел очереди, а когда очередь пуста — заявка на отправку
    /// (снимок команд × файлов). Запись в БД выполняет вызывающий.
    /// </summary>
    public ConfirmOutcome Confirm()
    {
        if (CurrentLevel == Level.Project)
        {
            var selectedProject = _selectedFiles.FirstOrDefault();
            if (selectedProject == null)
            {
                return new ConfirmOutcome(ConfirmOutcomeKind.BlockedNoProject);
            }

            var previousPath = CurrentPath;
            CurrentPath = Path.Combine(selectedProject, _projectDirectoryName);
            _selectedFiles.Clear();
            return new ConfirmOutcome(ConfirmOutcomeKind.Advanced, UndoNavigation: () =>
            {
                CurrentPath = previousPath;
                _selectedFiles.Add(selectedProject);
            });
        }

        if (CurrentLevel == Level.Sections)
        {
            if (_selectedSections.Count == 0)
            {
                return new ConfirmOutcome(ConfirmOutcomeKind.BlockedNoSections);
            }

            // Разделы проходим по одному в алфавитном порядке; один раздел — просто открывается.
            _sections = _selectedSections.Order(StringComparer.OrdinalIgnoreCase).ToArray();
            _sectionIndex = -1;
            return AdvanceToNextSection();
        }

        // Раздел без выбранных файлов в очереди пропускается; файлы копятся в одном наборе на все разделы.
        if (HasNextSection)
        {
            return AdvanceToNextSection();
        }

        if (_selectedFiles.Count == 0)
        {
            return new ConfirmOutcome(ConfirmOutcomeKind.BlockedNoFiles);
        }

        return new ConfirmOutcome(
            ConfirmOutcomeKind.ReadyToSubmit,
            new JobSubmission(_pendingCommands.ToArray(), _selectedFiles.ToArray()));
    }

    private bool HasNextSection => _sectionIndex + 1 < _sections.Length;

    private void ClearQueue()
    {
        _sections = [];
        _sectionIndex = -1;
    }

    private ConfirmOutcome AdvanceToNextSection()
    {
        var previousPath = CurrentPath;
        var previousIndex = _sectionIndex;
        _sectionIndex++;
        CurrentPath = _sections[_sectionIndex];
        return new ConfirmOutcome(ConfirmOutcomeKind.Advanced, UndoNavigation: () =>
        {
            CurrentPath = previousPath;
            _sectionIndex = previousIndex;
            if (previousIndex < 0)
            {
                ClearQueue();
            }
        });
    }

    // ────────────────────────── Сброс ──────────────────────────

    /// <summary>Полный сброс потока выбора: команды, файлы и путь.</summary>
    public void Reset(string? rootPath = null)
    {
        if (rootPath != null)
        {
            _rootPath = string.IsNullOrWhiteSpace(rootPath)
                ? string.Empty
                : Normalize(rootPath);
        }

        _pendingCommands.Clear();
        _selectedFiles.Clear();
        _selectedSections.Clear();
        ClearQueue();
        CurrentPath = _rootPath;
    }

    private static string Normalize(string path) => FileSystemOptions.NormalizePath(path);
}
