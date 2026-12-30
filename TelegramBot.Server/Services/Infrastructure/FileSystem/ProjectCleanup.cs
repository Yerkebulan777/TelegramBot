using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TelegramBot.Core.Helpers;

namespace TelegramBot.Server.Services.Infrastructure.FileSystem;

/// <summary>
/// Правила «Очистки проекта» (ADR-015): удаление необратимо, поэтому по дате и целиком берутся только
/// перечисленные здесь папки раздела; из остальных папок — только служебные файлы и старые *.nwc.
/// </summary>
public static partial class ProjectCleanup
{
    /// <summary>По дате из папки удаляется только её формат; подложки, архивы и прочее остаются.</summary>
    private static readonly FrozenDictionary<string, string> _datedFolders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [DwgExportPathResolver.DwgExportFolderName] = ".dwg",
            ["03_PDF"] = ".pdf",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>Здесь ищутся дубликаты; сами *.nwc удаляются из любой папки.</summary>
    private const string NwcFolder = "05_NWC";

    /// <summary>Эти папки раздела удаляются целиком.</summary>
    private static readonly FrozenSet<string> _wholeFolders =
        new[] { "07_IFC", "08_DATA" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> _windowsServiceNames =
        new[] { "Thumbs.db", "desktop.ini", ".DS_Store" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Из папки с такой частью имени удаляются только служебные файлы, на любом уровне.</summary>
    private static readonly SearchValues<string> _protectedNameParts =
        SearchValues.Create(["РАСЧЕТ", "РАСЧЁТ", "ДУП", "Корректировк"], StringComparison.OrdinalIgnoreCase);

    private static readonly EnumerationOptions _skipDenied = new() { AttributesToSkip = FileAttributes.ReparsePoint };

    private static readonly EnumerationOptions _failOnDenied = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false,
    };

    [GeneratedRegex(@"\.\d{4}\.rvt$", RegexOptions.IgnoreCase)]
    private static partial Regex RevitBackupName();

    // «ответ» и «Ответы», если дальше не буква: «Ответвления» и «Ответственный» не защищаются.
    [GeneratedRegex(@"ответы?(?!\p{L})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReplyFolderName();

    /// <param name="AverageUtc">Средняя дата изменения моделей раздела; null — считать не из чего.</param>
    public sealed record Section(
        string Name, DateTime? AverageUtc, IReadOnlyList<FileInfo> Files, string? SectionPath);

    /// <param name="ProjectDateUtc">Самая поздняя из средних по разделам; null — моделей нигде нет, по датам не чистим.</param>
    public sealed record CleanupPlan(DateTime? ProjectDateUtc, IReadOnlyList<Section> Sections)
    {
        /// <summary>Порог для DWG и PDF, один на проект.</summary>
        public DateTime? CutoffUtc => ProjectDateUtc?.AddMonths(-9);

        public IEnumerable<FileInfo> Files => Sections.SelectMany(section => section.Files);
    }

    public static CleanupPlan Plan(string projectDirectory, string rvtDirectoryName)
    {
        var rootInfo = new DirectoryInfo(projectDirectory);
        if (!rootInfo.Exists || rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return new CleanupPlan(null, []);
        }

        var sections = SectionDirectories(projectDirectory)
            .Select(section => (Directory: section, Date: IsProtected(section.Name)
                ? default
                : ReadAverage(Path.Combine(section.FullName, rvtDirectoryName))))
            .ToList();

        // Дата одна на проект — самая поздняя из средних по разделам.
        var projectDate = sections.Max(section => section.Date.Average);
        var cutoff = projectDate?.AddMonths(-9);
        var result = new List<Section>();

        foreach (var (section, (average, unreadable)) in sections)
        {
            if (IsProtected(section.Name))
            {
                // Только служебное; без пути пустые папки здесь не убираются.
                var service = Walk(section, _skipDenied, _ => false).Where(IsServiceFile).ToList();
                if (service.Count > 0)
                {
                    result.Add(new Section(section.Name, null, service, null));
                }

                continue;
            }

            // Дата своего раздела: по общей раздел, где работали чуть раньше, терял свежие выгрузки.
            // Модели не прочитались — своя дата неизвестна, и *.nwc раздела не трогаем: общая может быть позже.
            var nwcDate = unreadable ? null : average ?? projectDate;
            var files = new List<FileInfo>();
            var hasDated = false;

            // Один обход на все правила: на сетевой папке каждый листинг — отдельный запрос.
            foreach (var (file, top, isProtected) in WalkEntries(section, _skipDenied, trackProtection: true))
            {
                var isDated = !isProtected
                    && _datedFolders.TryGetValue(top, out var extension) && HasExtension(file, extension);
                hasDated |= isDated;

                if (IsServiceFile(file)
                    || (!isProtected && _wholeFolders.Contains(top))
                    || (isDated && file.LastWriteTimeUtc < cutoff)
                    || (!isProtected && IsOldNwc(file, nwcDate)))
                {
                    files.Add(file);
                }
            }

            // Раздел с моделями показываем, даже если удалять нечего: средняя дата нужна для сведения.
            if (average is not null || files.Count > 0 || (cutoff is null && hasDated))
            {
                result.Add(new Section(section.Name, average, files, section.FullName));
            }
        }

        // Файлы прямо в 01_PROJECT ни в один раздел не входят.
        var rootFiles = new DirectoryInfo(projectDirectory)
            .EnumerateFiles("*", _skipDenied)
            .Where(file => IsServiceFile(file) || IsOldNwc(file, projectDate))
            .ToList();
        if (rootFiles.Count > 0)
        {
            result.Add(new Section("(корень 01_PROJECT)", null, rootFiles, null));
        }

        return new CleanupPlan(projectDate, result);
    }

    /// <summary>
    /// Отпечаток списка на удаление: по нему подтверждение отличает показанное от найденного заново.
    /// Thumbs.db и прочие файлы Windows не в счёт: она переписывает их сама, стоит открыть папку.
    /// </summary>
    public static string Fingerprint(CleanupPlan plan)
    {
        var lines = plan.Files
            .Where(file => !_windowsServiceNames.Contains(file.Name))
            .Select(file => $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}")
            .Order(StringComparer.Ordinal);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))))[..16];
    }

    /// <summary>
    /// Файлы с одинаковым содержимым в папках очистки, включая свежие. Только для сведения:
    /// из-за совпадения ничего не удаляется. Нечитаемые файлы в группы не попадают.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<FileInfo>> FindDuplicates(
        string projectDirectory, CancellationToken cancellationToken = default)
    {
        var candidates = SectionDirectories(projectDirectory)
            .Where(section => !IsProtected(section.Name))
            .SelectMany(section => _datedFolders.Keys.Append(NwcFolder)
                .SelectMany(folder => FolderFiles(section.FullName, folder))
                .Concat(WholeFolderFiles(section.FullName)))
            .Where(file => file.Length > 0)
            .GroupBy(file => file.Length)
            .Where(sameSize => sameSize.Count() > 1)
            .SelectMany(sameSize => sameSize)
            .ToList();

        // shortcut: сверка читает все файлы совпадающего размера (на проекте ~5 ГБ, ~2 мин);
        // если станет долго — кэшировать хэши по пути, размеру и дате.
        // С балансировкой: иначе потоку достаётся сплошной кусок списка, и крупные файлы копятся в одном.
        return [.. Partitioner.Create(candidates, loadBalance: true)
            .AsParallel()
            .WithCancellation(cancellationToken)
            .WithDegreeOfParallelism(8)
            .Select(file => (File: file, Hash: TryHash(file)))
            .Where(item => item.Hash is not null)
            .GroupBy(item => (item.File.Length, item.Hash), item => item.File)
            .Where(group => group.Count() > 1)
            .Select(group => (IReadOnlyList<FileInfo>)[.. group.OrderBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)])
            .AsEnumerable()
            .OrderByDescending(ExtraBytes)];
    }

    /// <summary>Объём лишних копий в группе дубликатов.</summary>
    public static long ExtraBytes(IReadOnlyList<FileInfo> group) => group[0].Length * (group.Count - 1);

    private static string? TryHash(FileInfo file)
    {
        try
        {
            // Буфер больше стандартных 4 КБ и SequentialScan: сверка читает гигабайты, а на сетевой папке
            // каждый чанк — отдельный запрос.
            using var stream = new FileStream(
                file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1 << 16, FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Отчёт перед удалением: всё, что будет удалено, затем все дубликаты.</summary>
    public static string DescribeReport(
        IReadOnlyList<IReadOnlyList<FileInfo>> groups, string projectDirectory, CleanupPlan plan)
    {
        var planned = plan.Files
            .OrderBy(file => file.FullName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var text = new StringBuilder($"БУДЕТ УДАЛЕНО: файлов {planned.Count}\r\n");

        void AppendFile(string prefix, FileInfo file) =>
            text.Append(prefix)
                .Append(Path.GetRelativePath(projectDirectory, file.FullName))
                .Append($"  (изменён {file.LastWriteTime:dd.MM.yyyy HH:mm})\r\n");

        foreach (var file in planned)
        {
            AppendFile("  ", file);
        }

        var plannedPaths = planned.Select(file => file.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        text.Append(
            "\r\nФАЙЛЫ С ОДИНАКОВЫМ СОДЕРЖИМЫМ. Из-за совпадения они не удаляются.\r\n"
            + "[УДАЛИТСЯ] — файл есть в списке выше.\r\n");

        for (var i = 0; i < groups.Count; i++)
        {
            text.Append($"\r\n#{i + 1}: копий {groups[i].Count}, по {groups[i][0].Length:N0} байт\r\n");
            foreach (var file in groups[i])
            {
                AppendFile(plannedPaths.Contains(file.FullName) ? "  [УДАЛИТСЯ] " : "  ", file);
            }
        }

        return text.ToString();
    }

    /// <param name="report">Вызывается для каждого файла: путь и ошибка, если удалить не удалось.</param>
    public static (int Deleted, long Bytes, int Failed) Delete(
        CleanupPlan plan, Action<string, Exception?> report, CancellationToken cancellationToken = default)
    {
        var (deleted, bytes, failed) = (0, 0L, 0);

        foreach (var section in plan.Sections)
        {
            foreach (var file in section.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var originalLength = file.Length;
                    var originalTicks = file.LastWriteTimeUtc.Ticks;
                    if (!IsServiceFile(file))
                    {
                        file.Refresh();
                        if (!file.Exists
                            || file.Length != originalLength
                            || file.LastWriteTimeUtc.Ticks != originalTicks)
                        {
                            failed++;
                            report(file.FullName, new IOException("File changed after preview"));
                            continue;
                        }
                    }

                    var length = file.Length;
                    file.Delete();
                    deleted++;
                    bytes += length;
                    report(file.FullName, null);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    report(file.FullName, ex);
                }
            }

            if (section.SectionPath is { } sectionPath)
            {
                foreach (var folder in _wholeFolders)
                {
                    RemoveEmptyDirectories(new DirectoryInfo(Path.Combine(sectionPath, folder)));
                }
            }
        }

        return (deleted, bytes, failed);
    }

    private static IEnumerable<DirectoryInfo> SectionDirectories(string projectDirectory) =>
        new DirectoryInfo(projectDirectory).EnumerateDirectories("*", _skipDenied);

    private static IEnumerable<FileInfo> FolderFiles(string sectionPath, string folder) =>
        Walk(new DirectoryInfo(Path.Combine(sectionPath, folder)), _skipDenied, IsProtected);

    /// <summary>Целиком: ни даты, ни форматы, ни имена подпапок не проверяются.</summary>
    private static IEnumerable<FileInfo> WholeFolderFiles(string sectionPath) =>
        _wholeFolders.SelectMany(folder =>
            Walk(new DirectoryInfo(Path.Combine(sectionPath, folder)), _skipDenied, _ => false));

    private static bool HasExtension(FileInfo file, string extension) =>
        file.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>Служебный мусор Windows и *.bat — удаляется без проверки даты.</summary>
    private static bool IsServiceFile(FileInfo file) =>
        HasExtension(file, ".bat")
        || _windowsServiceNames.Contains(file.Name)
        // Модель с ошибочно выставленным системным атрибутом — не мусор.
        || (file.Attributes.HasFlag(FileAttributes.System) && !HasExtension(file, ".rvt"));

    /// <summary>Average null без Unreadable — моделей нет; с Unreadable — своя дата раздела неизвестна.</summary>
    private static (DateTime? Average, bool Unreadable) ReadAverage(string rvtDirectory)
    {
        try
        {
            var ticks = Walk(new DirectoryInfo(rvtDirectory), _failOnDenied, IsIgnored)
                .Where(file => HasExtension(file, ".rvt") && !RevitBackupName().IsMatch(file.Name))
                .Select(file => (double)file.LastWriteTimeUtc.Ticks)
                .ToList();

            return (ticks.Count == 0 ? null : new DateTime((long)ticks.Average(), DateTimeKind.Utc), false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Неполный список моделей сместил бы порог.
            return (null, true);
        }
    }

    /// <summary>Из этих папок удаляется только служебное, и в средней дате они не участвуют.</summary>
    private static bool IsIgnored(string folderName) =>
        folderName.Contains('#') || folderName.EndsWith("_backup", StringComparison.OrdinalIgnoreCase);

    /// <summary>Из этих папок удаляется только служебное; модели вложенных в раздел папок в дате участвуют.</summary>
    private static bool IsProtected(string folderName) =>
        IsIgnored(folderName)
        || ReplyFolderName().IsMatch(folderName)
        || folderName.AsSpan().IndexOfAny(_protectedNameParts) >= 0;

    /// <summary>Для *.nwc запаса в 9 месяцев нет.</summary>
    private static bool IsOldNwc(FileInfo file, DateTime? date) =>
        HasExtension(file, ".nwc") && file.LastWriteTimeUtc < date;

    private static IEnumerable<(FileInfo File, string TopFolder, bool IsProtected)> WalkEntries(
        DirectoryInfo root, EnumerationOptions options, Func<string, bool>? skipFolder = null, bool trackProtection = false)
    {
        var stack = new Stack<(DirectoryInfo Dir, string TopFolder, bool IsProtected)>();
        stack.Push((root, "", false));

        while (stack.Count > 0)
        {
            var (dir, topFolder, isProtected) = stack.Pop();
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            // Один проход вместо двух: на сетевой папке каждый листинг — отдельный запрос.
            foreach (var entry in dir.EnumerateFileSystemInfos("*", options))
            {
                if (entry is FileInfo file)
                {
                    yield return (file, topFolder, isProtected);
                }
                else if (entry is DirectoryInfo child && skipFolder?.Invoke(child.Name) != true)
                {
                    stack.Push((
                        child,
                        topFolder.Length == 0 ? child.Name : topFolder,
                        isProtected || (trackProtection && IsProtected(child.Name))));
                }
            }
        }
    }

    private static IEnumerable<FileInfo> Walk(
        DirectoryInfo directory, EnumerationOptions options, Func<string, bool> skipFolder) =>
        WalkEntries(directory, options, skipFolder).Select(static entry => entry.File);

    private static void RemoveEmptyDirectories(DirectoryInfo directory)
    {
        try
        {
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return;
            }

            foreach (var child in directory.EnumerateDirectories("*", _skipDenied))
            {
                RemoveEmptyDirectories(child);
            }

            directory.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Непустая или занятая папка остаётся.
        }
    }
}
