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
using TelegramBot.Server.Services.Application;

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

    /// <summary>Бюджет одной операции с сетевой папкой при навигации: дольше — деградация вместо зависания.</summary>
    private static readonly TimeSpan ShareCallTimeout = TimeSpan.FromSeconds(10);
    private const int _projectButtonNameLength = 50;

    private static readonly Regex _rvtSectionPattern = ValidRvtFilePattern();
    private static readonly Regex _rvtBackupFilePattern = RevitBackupFilePattern();

    private static readonly EnumerationOptions _enumOptions = new()
    {
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    internal readonly record struct FileCandidate(string Path, bool IsDirectory);

    /// <summary>
    /// Обход сетевой папки — синхронный I/O: выполняется в ограниченном пуле FileExistence с таймаутом,
    /// чтобы обработчик Telegram не держал поток на недоступном share. Таймаут — пустая клавиатура.
    /// </summary>
    public Task<InlineKeyboardMarkup> GetSectionsViewAsync(UserSession session, string path, CancellationToken cancellationToken = default) =>
        FileExistence.RunWithinAsync(
            () => GetSectionsView(session, path), ShareCallTimeout, InlineKeyboardMarkup.Empty(), cancellationToken);

    private InlineKeyboardMarkup GetSectionsView(UserSession session, string path)
    {
        return SelectionFlow.GetLevel(path, session.RootPath, _options.ProjectDirectoryName) switch
        {
            SelectionFlow.Level.Files => BuildFilesKeyboard(session, GetFilesLevelCandidates(path)),
            SelectionFlow.Level.Sections => BuildSectionKeyboard(session, path),
            _ => BuildProjectKeyboard(path)
        };
    }

    public Task<List<string>> GetSelectableFilesAsync(string path, CancellationToken cancellationToken = default) =>
        FileExistence.RunWithinAsync(() => GetSectionFiles(path), ShareCallTimeout, [], cancellationToken);

    public Task<InlineKeyboardMarkup> BuildProjectKeyboardAsync(string path, string callbackPrefix, CancellationToken cancellationToken = default) =>
        FileExistence.RunWithinAsync(
            () => BuildProjectKeyboard(path, callbackPrefix), ShareCallTimeout, InlineKeyboardMarkup.Empty(), cancellationToken);

    /// <summary>Папки разделов: обход share — в ограниченном пуле с таймаутом; таймаут — пустой список.</summary>
    public static Task<List<string>> GetSectionFoldersAsync(string path, CancellationToken cancellationToken = default) =>
        FileExistence.RunWithinAsync(() => GetSectionFolders(path), ShareCallTimeout, [], cancellationToken);

    /// <summary>
    /// Асинхронный резолв callback-токена в путь: кандидаты файлов уровня Files возвращаются парой,
    /// чтобы переиспользовать уже прочитанный с share список при перерисовке клавиатуры.
    /// Internal: FileCandidate — internal-тип.
    /// </summary>
    internal Task<(string? Path, IReadOnlyList<FileCandidate>? Candidates)> ResolveSelectionPathAsync(
        string rootPath, string currentPath, string callbackArgument, CancellationToken cancellationToken = default) =>
        FileExistence.RunWithinAsync(
            () => ResolveSelectionPathCore(rootPath, currentPath, callbackArgument),
            ShareCallTimeout, (Path: null, Candidates: null), cancellationToken);

    internal (string? Path, IReadOnlyList<FileCandidate>? Candidates) ResolveSelectionPathCore(
        string rootPath, string currentPath, string callbackArgument)
    {
        if (string.IsNullOrWhiteSpace(callbackArgument))
        {
            return (null, null);
        }

        var level = SelectionFlow.GetLevel(currentPath, rootPath, _options.ProjectDirectoryName);
        var fileCandidates = level == SelectionFlow.Level.Files ? GetFilesLevelCandidates(currentPath) : null;
        IEnumerable<string> paths = level switch
        {
            SelectionFlow.Level.Files => fileCandidates!.Select(static candidate => candidate.Path),
            SelectionFlow.Level.Sections => GetSectionFolders(currentPath),
            _ => GetProjectFolders(currentPath)
        };

        var resolved = paths.FirstOrDefault(path =>
            string.Equals(CreateSelectionToken(path), callbackArgument, StringComparison.OrdinalIgnoreCase));
        return (resolved, fileCandidates);
    }

    private InlineKeyboardMarkup BuildProjectKeyboard(string path, string callbackPrefix = CallbackPrefixes.OpenFolder)
    {
        var folders = GetProjectFolders(path);
        var buttons = new List<List<InlineKeyboardButton>>(folders.Count);

        foreach (var dir in folders)
        {
            var label = $"📁 {FormatProjectButtonName(Path.GetFileName(dir))}";
            buttons.Add([InlineKeyboardButton.WithCallbackData(label, $"{callbackPrefix}{CreateSelectionToken(dir)}")]);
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

    private InlineKeyboardMarkup BuildSectionKeyboard(UserSession session, string path)
    {
        var selected = session.Selection.SelectedSections;
        var buttons = new List<List<InlineKeyboardButton>>
        {
            new() { InlineKeyboardButton.WithCallbackData("⬅️ Назад", CallbackPrefixes.OpenFolder) }
        };

        // Add only section folders
        var folders = GetSectionFolders(path);
        foreach (var dir in folders)
        {
            var label = $"{(selected.Contains(dir) ? "✅ " : "📁 ")}{Path.GetFileName(dir)}";
            buttons.Add([InlineKeyboardButton.WithCallbackData(label, $"{CallbackPrefixes.OpenFolder}{CreateSelectionToken(dir)}")]);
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
    /// Если в целевой RVT-директории есть валидные подпапки (без '#' и содержащие файлы .rvt) И файлы верхнего уровня,
    /// то отображаются кнопки подпапок (📁/✅) и кнопки файлов верхнего уровня (🔵/✅),
    /// иначе отображаются только файлы верхнего уровня или файлы из подпапки.
    /// </summary>
    internal static InlineKeyboardMarkup BuildFilesKeyboard(UserSession session, IReadOnlyList<FileCandidate> candidates)
    {
        var selected = session.Selection.SelectedFiles;
        var buttons = new List<List<InlineKeyboardButton>>(candidates.Count + 3)
        {
            new() { InlineKeyboardButton.WithCallbackData("⬅️ Назад", CallbackPrefixes.OpenFolder) }
        };

        foreach (var (path, isDirectory) in candidates)
        {
            if (isDirectory)
            {
                // It's a subfolder
                var prefix = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var hasSelection = selected.Any(file => file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                var label = $"{(hasSelection ? "✅ " : "📁 ")}{Path.GetFileName(path)}";
                buttons.Add([InlineKeyboardButton.WithCallbackData(label, $"{CallbackPrefixes.OpenFolder}{CreateSelectionToken(path)}")]);
            }
            else
            {
                // It's a file
                var label = $"{(selected.Contains(path) ? "✅ " : "🔵 ")}{Path.GetFileName(path)}";
                buttons.Add([InlineKeyboardButton.WithCallbackData(label, $"{CallbackPrefixes.File}{CreateSelectionToken(path)}")]);
            }
        }

        AddSelectionFooter(buttons, session.Selection.CurrentPath, session.Selection.ConfirmButtonText);

        return new InlineKeyboardMarkup(buttons);
    }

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
    private List<string> GetProjectFolders(string path)
    {
        var result = new List<string>(100);

        if (Directory.Exists(path))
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
        }

        return result;
    }

    /// <summary>Папки разделов внутри ProjectDirectoryName, имя которых содержит известный acronym.</summary>
    public static List<string> GetSectionFolders(string path)
    {
        if (Directory.Exists(path))
        {
            return [.. Directory.GetDirectories(path, "*", _enumOptions).Where(dir => !Path.GetFileName(dir.AsSpan()).Contains('#') && ContainsSectionAcronym(Path.GetFileName(dir)))];
        }
        else
        {
            return [];
        }
    }

    /// <summary>
    /// Получает кандидатов на уровне Files: субпапки 01_RVT и файлы верхнего уровня.
    /// Если мы находимся в подпапке 01_RVT, возвращает файлы из этой подпапки.
    /// </summary>
    private List<FileCandidate> GetFilesLevelCandidates(string currentPath)
    {
        var result = new List<FileCandidate>();

        // Check if currentPath is inside a subfolder of 01_RVT
        var parent = Path.GetDirectoryName(currentPath);
        var parentDir = parent != null ? Path.GetFileName(parent) : null;

        if (parent != null && string.Equals(parentDir, _options.RvtDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            // We're inside a subfolder of 01_RVT, return only files from this subfolder
            result.AddRange(GetSectionFiles(currentPath).Select(static path => new FileCandidate(path, IsDirectory: false)));
        }
        else
        {
            // We're at the section level, add valid subfolders and ONLY top-level files
            var subfolders = GetValidSubfolders(currentPath);
            result.AddRange(subfolders.Select(static folder => new FileCandidate(folder.Path, IsDirectory: true)));

            var rvtDir = Path.Combine(currentPath, _options.RvtDirectoryName);
            if (Directory.Exists(rvtDir))
            {
                var topLevelFiles = RevitFileDeduplicator.Deduplicate(CollectRevitFiles(new DirectoryInfo(rvtDir)));
                result.AddRange(topLevelFiles.Select(static path => new FileCandidate(path, IsDirectory: false)));
            }
        }

        return result;
    }

    /// <summary>
    /// Получает подпапки в 01_RVT и собранные файлы; исключает '#' и пустые подпапки.
    /// </summary>
    private List<(string Path, List<string> Files)> GetValidSubfolders(string sectionPath)
    {
        var rvtDir = Path.Combine(sectionPath, _options.RvtDirectoryName);

        if (!Directory.Exists(rvtDir))
        {
            return [];
        }

        try
        {
            var root = new DirectoryInfo(rvtDir);
            return [.. root.EnumerateDirectories("*", _enumOptions)
                .Where(s => !s.Name.Contains('#'))
                .Select(s => (Path: s.FullName, Files: CollectRevitFiles(s)))
                .Where(s => s.Files.Count > 0)
                .OrderBy(s => Path.GetFileName(s.Path), StringComparer.OrdinalIgnoreCase)];
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Scan RVT subfolders fail: {RvtDir}", rvtDir);
            return [];
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning(ex, "Access denied: {RvtDir}", rvtDir);
            return [];
        }
    }



    /// <summary>
    /// Дедуплицированные .rvt-файлы раздела.
    /// Стратегия (максимальная производительность — без глубокого рекурсивного скана):
    /// 1. Если мы находимся в подпапке 01_RVT, берём файлы из неё.
    /// 2. Иначе (находимся в разделе), берём файлы верхнего уровня 01_RVT.
    ///    Если они есть — возвращаются они И файлы из всех валидных подпапок (дедуплицированные вместе).
    /// 3. Если файлов верхнего уровня нет — возвращаются файлы из всех валидных подпапок.
    /// </summary>
    private List<string> GetSectionFiles(string sectionPath)
    {
        // Check if sectionPath is actually a subfolder inside 01_RVT
        var parentDir = Path.GetDirectoryName(sectionPath);
        if (parentDir != null && string.Equals(Path.GetFileName(parentDir), _options.RvtDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            // We're inside a subfolder of 01_RVT, return files from this subfolder
            try
            {
                var subfolderInfo = new DirectoryInfo(sectionPath);
                var files = CollectRevitFiles(subfolderInfo);
                return RevitFileDeduplicator.Deduplicate(files);
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "Scan RVT subfolder fail: {SubfolderPath}", sectionPath);
                return [];
            }
            catch (UnauthorizedAccessException ex)
            {
                logger.LogWarning(ex, "Access denied: {SubfolderPath}", sectionPath);
                return [];
            }
        }

        // Normal case: sectionPath is a section folder containing 01_RVT
        var rvtDir = Path.Combine(sectionPath, _options.RvtDirectoryName);

        if (Directory.Exists(rvtDir))
        {
            try
            {
                var root = new DirectoryInfo(rvtDir);
                var topLevel = CollectRevitFiles(root);
                var allFiles = new List<string>(topLevel);

                // Always add files from all valid subfolders
                var validSubfolders = GetValidSubfolders(sectionPath);
                allFiles.AddRange(validSubfolders.SelectMany(s => s.Files));

                return RevitFileDeduplicator.Deduplicate(allFiles);
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "Scan RVT dirInfo fail: {RvtDir}", rvtDir);
                return [];
            }
            catch (UnauthorizedAccessException ex)
            {
                logger.LogWarning(ex, "Access denied: {RvtDir}", rvtDir);
                return [];
            }
        }

        return [];
    }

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
        if (dirInfo.Name.Contains('#'))
        {
            return [];
        }

        var mandatoryOnly = new List<string>(10);
        var sectionMatched = new List<string>(10);

        foreach (var fileInfo in dirInfo.EnumerateFiles("*.rvt", _enumOptions))
        {
            var name = Path.GetFileNameWithoutExtension(fileInfo.Name);

            if (name.Length is < 10 or > 50)
            {
                continue;
            }
            if (_rvtBackupFilePattern.IsMatch(name))
            {
                continue;
            }
            if (fileInfo.Length < _rvtMinFileSizeBytes)
            {
                continue;
            }
            if (name.EndsWith("detached", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (name.EndsWith("отсоединено", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (_rvtSectionPattern.IsMatch(name))
            {
                sectionMatched.Add(fileInfo.FullName);
            }

            mandatoryOnly.Add(fileInfo.FullName);
        }

        return sectionMatched.Count > 0 ? sectionMatched : mandatoryOnly;
    }
}

