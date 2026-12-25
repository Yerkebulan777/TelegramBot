using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Core.Config;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Server.Helpers;
using TelegramBot.Server.Models;

namespace TelegramBot.Server.Services.Infrastructure.FileSystem;

public sealed partial class FileSystemBrowser(IOptions<FileSystemOptions> options, ILogger<FileSystemBrowser> logger)
{
    private readonly FileSystemOptions _options = options.Value;
    private readonly Regex _folderRegex = new(options.Value.SectionFolderPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);

    [GeneratedRegex(@"(?:^|[_ -])[BSCPKITGM]+\d*[_ -][ASRPGJOVIK]+\d*", RegexOptions.IgnoreCase, "ru-RU")]
    private static partial Regex ValidRvtFilePattern();

    [GeneratedRegex(@"\.\d{3,5}$")]
    private static partial Regex RevitBackupFilePattern();

    private static readonly HashSet<string> _sectionAcronyms = new(StringComparer.OrdinalIgnoreCase)
    {
        "AR", "AS", "APT", "KJ", "KR", "KG", "OV", "VK", "EOM", "EM", "PS", "SS", "OViK"
    };

    private const long _rvtMinFileSizeBytes = 50L * 1024 * 1024;

    /// <summary>Бюджет одной операции с сетевой папкой при навигации: дольше — отказ без потери текущих кнопок.</summary>
    private static readonly TimeSpan ShareCallTimeout = TimeSpan.FromSeconds(15);
    private const int _projectButtonNameLength = 50;

    // shortcut: официально лимит кнопок не описан, 100 — запас; поднять, если Telegram принимает больше.
    private const int _maxKeyboardButtons = 100;

    private static readonly Regex _rvtSectionPattern = ValidRvtFilePattern();
    private static readonly Regex _rvtBackupFilePattern = RevitBackupFilePattern();

    private static readonly EnumerationOptions _enumOptions = new()
    {
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    /// <summary>
    /// Загружает снимок текущего экрана выбора в ограниченном пуле <see cref="FileExistence"/> с таймаутом.
    /// Возвращает <c>null</c> при таймауте или ошибке доступа к сетевой папке, чтобы не затирать текущие кнопки.
    /// </summary>
    public Task<SelectionScreenSnapshot?> LoadSelectionScreenAsync(
        string rootPath, string path, CancellationToken cancellationToken = default) =>
        FileExistence.RunWithinAsync(
            () => LoadSelectionScreen(rootPath, path),
            ShareCallTimeout,
            fallbackOnTimeout: null,
            cancellationToken);

    private SelectionScreenSnapshot? LoadSelectionScreen(string rootPath, string path)
    {
        var level = SelectionFlow.GetLevel(path, rootPath, _options.ProjectDirectoryName);
        return level switch
        {
            SelectionFlow.Level.Files => LoadFilesLevelSnapshot(path),
            SelectionFlow.Level.Sections => LoadDirectorySnapshot(path, SelectionFlow.Level.Sections, GetSectionFolders),
            _ => LoadDirectorySnapshot(path, SelectionFlow.Level.Project, GetProjectFolders)
        };
    }

    private SelectionScreenSnapshot? LoadDirectorySnapshot(
        string path, SelectionFlow.Level level, Func<string, List<string>?> loader)
    {
        var folders = loader(path);
        if (folders is null)
        {
            return null;
        }

        var entries = folders.Select(static dir => new SelectionEntry(dir, IsDirectory: true)).ToList();
        return new SelectionScreenSnapshot(path, level, entries);
    }

    public Task<InlineKeyboardMarkup?> BuildProjectKeyboardAsync(
        string path, string callbackPrefix, CancellationToken cancellationToken = default) =>
        FileExistence.RunWithinAsync(
            () =>
            {
                var folders = GetProjectFolders(path);
                if (folders is null)
                {
                    return null;
                }

                var entries = folders.Select(static dir => new SelectionEntry(dir, IsDirectory: true)).ToList();
                return BuildProjectKeyboard(entries, callbackPrefix, includeCancelIfEmpty: false);
            },
            ShareCallTimeout,
            fallbackOnTimeout: null,
            cancellationToken);

    /// <summary>
    /// Асинхронный резолв callback-токена в путь по свежему снимку папки.
    /// При таймауте или ошибке SMB возвращает <c>(null, true)</c>.
    /// </summary>
    public async Task<(string? Path, bool TimedOut)> ResolveSelectionPathAsync(
        string rootPath, string currentPath, string callbackArgument, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(callbackArgument))
        {
            return (null, false);
        }

        var snapshot = await LoadSelectionScreenAsync(rootPath, currentPath, cancellationToken);
        return snapshot is null
            ? (null, true)
            : (ResolveEntryPath(snapshot, callbackArgument), false);
    }

    public static string? ResolveEntryPath(SelectionScreenSnapshot snapshot, string callbackArgument)
    {
        if (string.IsNullOrWhiteSpace(callbackArgument))
        {
            return null;
        }

        return snapshot.Entries
            .Select(static entry => entry.Path)
            .FirstOrDefault(path =>
                string.Equals(CreateSelectionToken(path), callbackArgument, StringComparison.OrdinalIgnoreCase));
    }

    public static InlineKeyboardMarkup BuildSelectionKeyboard(UserSession session, SelectionScreenSnapshot snapshot) =>
        snapshot.Level switch
        {
            SelectionFlow.Level.Files => BuildFilesKeyboard(session, snapshot.Entries, snapshot.Path),
            SelectionFlow.Level.Sections => BuildSectionKeyboard(session, snapshot.Entries, snapshot.Path),
            _ => BuildProjectKeyboard(snapshot.Entries, CallbackPrefixes.OpenFolder, includeCancelIfEmpty: true)
        };

    private static InlineKeyboardMarkup BuildProjectKeyboard(
        IReadOnlyList<SelectionEntry> entries, string callbackPrefix, bool includeCancelIfEmpty)
    {
        if (entries.Count == 0 && includeCancelIfEmpty)
        {
            return new InlineKeyboardMarkup([
                [InlineKeyboardButton.WithCallbackData(ButtonTexts.Cancel, CallbackPrefixes.CancelFileSelection)]
            ]);
        }

        var buttons = new List<List<InlineKeyboardButton>>(entries.Count);

        foreach (var entry in entries)
        {
            var label = $"📁 {FormatProjectButtonName(Path.GetFileName(entry.Path))}";
            buttons.Add([InlineKeyboardButton.WithCallbackData(label, $"{callbackPrefix}{CreateSelectionToken(entry.Path)}")]);
        }

        return new InlineKeyboardMarkup(buttons);
    }

    private static string FormatProjectButtonName(string name)
    {
        const string suffix = "...";
        if (name.Length <= _projectButtonNameLength)
        {
            return name.PadRight(_projectButtonNameLength);
        }

        var prefixLength = _projectButtonNameLength - suffix.Length;
        if (char.IsHighSurrogate(name[prefixLength - 1]) && char.IsLowSurrogate(name[prefixLength]))
        {
            prefixLength--;
        }

        return name[..prefixLength].PadRight(_projectButtonNameLength - suffix.Length) + suffix;
    }

    private static InlineKeyboardMarkup BuildSectionKeyboard(
        UserSession session, IReadOnlyList<SelectionEntry> entries, string path)
    {
        var selected = session.Selection.SelectedSections;
        var buttons = new List<List<InlineKeyboardButton>>(entries.Count + 3)
        {
            new() { InlineKeyboardButton.WithCallbackData("⬅️ Назад", CallbackPrefixes.OpenFolder) }
        };

        foreach (var entry in entries)
        {
            var label = $"{(selected.Contains(entry.Path) ? "✅ " : "📁 ")}{Path.GetFileName(entry.Path)}";
            buttons.Add([InlineKeyboardButton.WithCallbackData(label, $"{CallbackPrefixes.OpenFolder}{CreateSelectionToken(entry.Path)}")]);
        }

        AddSelectionFooter(buttons, path);

        return new InlineKeyboardMarkup(buttons);
    }

    /// <summary>«Выбрать все» и «Подтвердить/Отмена» — общий низ экранов разделов и файлов.</summary>
    private static void AddSelectionFooter(
        List<List<InlineKeyboardButton>> buttons, string path, string confirmText = ButtonTexts.Confirm)
    {
        buttons.Add([InlineKeyboardButton.WithCallbackData("Выбрать все", CallbackPrefixes.SelectAll)]);
        buttons.Add(
        [
            InlineKeyboardButton.WithCallbackData(confirmText, CallbackPrefixes.ConfirmFileSelection + CreateSelectionToken(path)),
            InlineKeyboardButton.WithCallbackData(ButtonTexts.Cancel, CallbackPrefixes.CancelFileSelection)
        ]);
    }

    /// <summary>
    /// Список файлов раздела: та же механика выбора (чекбоксы + "Выбрать все"), что и у списка разделов.
    /// Если в целевой RVT-директории есть валидные подпапки (без '#', '*_backup', 'Revit_temp' и содержащие файлы .rvt)
    /// И файлы верхнего уровня, то отображаются кнопки подпапок (📁/✅) и кнопки файлов верхнего уровня (🔵/✅),
    /// иначе отображаются только файлы верхнего уровня или файлы из подпапки.
    /// </summary>
    private static InlineKeyboardMarkup BuildFilesKeyboard(
        UserSession session, IReadOnlyList<SelectionEntry> entries, string folderPath)
    {
        var selected = session.Selection.SelectedFiles;
        var buttons = new List<List<InlineKeyboardButton>>(entries.Count + 3)
        {
            new() { InlineKeyboardButton.WithCallbackData("⬅️ Назад", CallbackPrefixes.OpenFolder) }
        };

        foreach (var (path, isDirectory) in entries)
        {
            if (isDirectory)
            {
                var prefix = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var hasSelection = selected.Any(file => file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                var label = $"{(hasSelection ? "✅ " : "📁 ")}{Path.GetFileName(path)}";
                buttons.Add([InlineKeyboardButton.WithCallbackData(label, $"{CallbackPrefixes.OpenFolder}{CreateSelectionToken(path)}")]);
            }
            else
            {
                var label = $"{(selected.Contains(path) ? "✅ " : "🔵 ")}{Path.GetFileName(path)}";
                buttons.Add([InlineKeyboardButton.WithCallbackData(label, $"{CallbackPrefixes.File}{CreateSelectionToken(path)}")]);
            }
        }

        // Группы — удобство: они не должны делать клавиатуру слишком большой. 3 — кнопки низа.
        foreach (var group in FileNameGrouping.Group(entries).Take(_maxKeyboardButtons - buttons.Count - 3))
        {
            var allSelected = group.All(selected.Contains);
            var label = $"{(allSelected ? "✅" : "🔵")} Все «{group.Key}…» ({group.Count()})";
            var target = allSelected ? CommandCatalog.DeselectArgument : CommandCatalog.SelectArgument;
            var token = CreateGroupToken(folderPath, group.Key);
            buttons.Add([InlineKeyboardButton.WithCallbackData(label, $"{CallbackPrefixes.FileGroup}{target}:{token}")]);
        }

        AddSelectionFooter(buttons, folderPath, session.Selection.ConfirmButtonText);

        return new InlineKeyboardMarkup(buttons);
    }

    /// <summary>
    /// Разбирает аргумент кнопки группы «цель:токен». <c>null</c>, если аргумент неверен или такой группы на экране нет.
    /// </summary>
    public static (bool Select, IReadOnlyList<string> Files)? ResolveFileGroup(
        SelectionScreenSnapshot snapshot, string argument)
    {
        if (argument.Split(':') is not
            [(CommandCatalog.SelectArgument or CommandCatalog.DeselectArgument) and var target, var token])
        {
            return null;
        }

        var files = FileNameGrouping.Group(snapshot.Entries)
            .FirstOrDefault(group => CreateGroupToken(snapshot.Path, group.Key) == token)?
            .ToList();
        return files is null ? null : (target == CommandCatalog.SelectArgument, files);
    }

    // «*» не бывает в имени: токен не совпадёт с токеном файла, а нормализация пути не срежет точку в конце.
    private static string CreateGroupToken(string folderPath, string prefix) =>
        CreateSelectionToken(Path.Combine(folderPath, prefix + "*"));

    /// <summary>SHA256 от нормализованного пути; не зависит от содержимого ФС.</summary>
    internal static string CreateSelectionToken(string path)
    {
        var normalized = FileSystemOptions.NormalizePath(path).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash)[..16];
    }

    /// <summary>
    /// Папки-проекты: совпадают с SectionFolderPattern и содержат ProjectDirectoryName.
    /// </summary>
    private List<string>? GetProjectFolders(string path)
    {
        var result = new List<string>(100);

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(path, "*", _enumOptions))
            {
                var folderName = Path.GetFileName(dir.AsSpan());
                if (folderName.Contains('#'))
                {
                    continue;
                }

                var projectDirPath = Path.Combine(dir, _options.ProjectDirectoryName);
                if (_folderRegex.IsMatch(folderName) && Directory.Exists(projectDirPath))
                {
                    result.Add(dir);
                }
            }

            return result;
        }
        catch (DirectoryNotFoundException)
        {
            return result;
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Scan project folders fail: {Path}", path);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning(ex, "Access denied scanning project folders: {Path}", path);
            return null;
        }
    }

    /// <summary>Папки разделов внутри ProjectDirectoryName, имя которых содержит известный acronym.</summary>
    private List<string>? GetSectionFolders(string path)
    {
        try
        {
            return [.. Directory.GetDirectories(path, "*", _enumOptions)
                .Where(static dir => !Path.GetFileName(dir.AsSpan()).Contains('#') && ContainsSectionAcronym(Path.GetFileName(dir)))];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Scan section folders fail: {Path}", path);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning(ex, "Access denied scanning section folders: {Path}", path);
            return null;
        }
    }

    /// <summary>
    /// Загружает снимок уровня Files за один проход по <c>01_RVT</c>.
    /// Возвращает <c>null</c> при ошибке доступа к корневой папке уровня.
    /// </summary>
    private SelectionScreenSnapshot? LoadFilesLevelSnapshot(string currentPath)
    {
        var parent = Path.GetDirectoryName(currentPath);
        var parentDir = parent != null ? Path.GetFileName(parent) : null;

        if (parent != null && string.Equals(parentDir, _options.RvtDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var subfolderInfo = new DirectoryInfo(currentPath);
                var files = RevitFileDeduplicator.Deduplicate(CollectRevitFiles(subfolderInfo));
                var entries = files.Select(static path => new SelectionEntry(path, IsDirectory: false)).ToList();
                return new SelectionScreenSnapshot(currentPath, SelectionFlow.Level.Files, entries);
            }
            catch (DirectoryNotFoundException)
            {
                return new SelectionScreenSnapshot(currentPath, SelectionFlow.Level.Files, []);
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "Scan RVT subfolder fail: {SubfolderPath}", currentPath);
                return null;
            }
            catch (UnauthorizedAccessException ex)
            {
                logger.LogWarning(ex, "Access denied: {SubfolderPath}", currentPath);
                return null;
            }
        }

        var rvtDir = Path.Combine(currentPath, _options.RvtDirectoryName);

        var mandatoryOnly = new List<string>(10);
        var sectionMatched = new List<string>(10);
        var candidateSubfolders = new List<DirectoryInfo>();

        try
        {
            var root = new DirectoryInfo(rvtDir);
            foreach (var entry in root.EnumerateFileSystemInfos("*", _enumOptions))
            {
                if (entry is FileInfo fileInfo)
                {
                    if (fileInfo.Extension.Equals(".rvt", StringComparison.OrdinalIgnoreCase))
                    {
                        TryAddRevitFile(fileInfo, mandatoryOnly, sectionMatched);
                    }
                }
                else if (entry is DirectoryInfo subDir && !IsIgnoredSubfolder(subDir.Name))
                {
                    candidateSubfolders.Add(subDir);
                }
            }
        }
        catch (DirectoryNotFoundException)
        {
            return new SelectionScreenSnapshot(currentPath, SelectionFlow.Level.Files, []);
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Scan RVT dirInfo fail: {RvtDir}", rvtDir);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning(ex, "Access denied: {RvtDir}", rvtDir);
            return null;
        }

        var validSubfolders = new List<string>(10);
        foreach (var subDir in candidateSubfolders)
        {
            try
            {
                if (CollectRevitFiles(subDir).Count > 0)
                {
                    validSubfolders.Add(subDir.FullName);
                }
            }
            catch (DirectoryNotFoundException)
            {
                // Подпапку удалили после обхода — показывать нечего.
            }
            catch (IOException ex)
            {
                // Неполный список нельзя отдавать: подпапка с моделями не попадёт на экран.
                logger.LogWarning(ex, "Scan RVT subfolder fail: {SubfolderPath}", subDir.FullName);
                return null;
            }
            catch (UnauthorizedAccessException ex)
            {
                logger.LogWarning(ex, "Access denied: {SubfolderPath}", subDir.FullName);
            }
        }

        validSubfolders.Sort(static (a, b) =>
            StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));

        var topLevelRaw = sectionMatched.Count > 0 ? sectionMatched : mandatoryOnly;
        var topLevelFiles = RevitFileDeduplicator.Deduplicate(topLevelRaw);

        var entriesResult = new List<SelectionEntry>(validSubfolders.Count + topLevelFiles.Count);
        entriesResult.AddRange(validSubfolders.Select(static path => new SelectionEntry(path, IsDirectory: true)));
        entriesResult.AddRange(topLevelFiles.Select(static path => new SelectionEntry(path, IsDirectory: false)));

        return new SelectionScreenSnapshot(currentPath, SelectionFlow.Level.Files, entriesResult);
    }

    private static bool IsIgnoredSubfolder(string folderName) =>
        folderName.Contains('#')
        || folderName.EndsWith("_backup", StringComparison.OrdinalIgnoreCase)
        || folderName.Equals("Revit_temp", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsSectionAcronym(string folderName)
    {
        var folderSpan = folderName.AsSpan();

        foreach (var acronym in _sectionAcronyms)
        {
            if (folderSpan.Length <= 10 && folderSpan.EndsWith(acronym, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> CollectRevitFiles(DirectoryInfo dirInfo)
    {
        if (IsIgnoredSubfolder(dirInfo.Name))
        {
            return [];
        }

        var mandatoryOnly = new List<string>(10);
        var sectionMatched = new List<string>(10);

        foreach (var fileInfo in dirInfo.EnumerateFiles("*.rvt", _enumOptions))
        {
            TryAddRevitFile(fileInfo, mandatoryOnly, sectionMatched);
        }

        return sectionMatched.Count > 0 ? sectionMatched : mandatoryOnly;
    }

    private static void TryAddRevitFile(
        FileInfo fileInfo, List<string> mandatoryOnly, List<string> sectionMatched)
    {
        var name = Path.GetFileNameWithoutExtension(fileInfo.Name);

        if (name.Length is < 10 or > 50)
        {
            return;
        }
        if (_rvtBackupFilePattern.IsMatch(name))
        {
            return;
        }
        if (fileInfo.Length < _rvtMinFileSizeBytes)
        {
            return;
        }
        if (name.EndsWith("detached", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (name.EndsWith("отсоединено", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_rvtSectionPattern.IsMatch(name))
        {
            sectionMatched.Add(fileInfo.FullName);
        }

        mandatoryOnly.Add(fileInfo.FullName);
    }
}
