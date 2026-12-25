using Microsoft.Extensions.Logging;
using OpenMcdf;
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text;
using TelegramBot.BimLib.Models;

namespace TelegramBot.BimLib.Services;

/// <summary>
/// Определяет версию Revit по OLE-потоку BasicFileInfo внутри .rvt/.rfa-файла.
/// Читает поток порциями через OpenMcdf до строки "Format:" с цифрами года.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RevitVersionDetector(
    RevitPathResolver pathResolver,
    ILogger<RevitVersionDetector> logger)
{
    private const int MaxCacheEntries = 4096;
    private const int BasicFileInfoBufferSize = 4096;
    private static readonly Encoding BasicFileInfoEncoding = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
    private readonly ConcurrentDictionary<CacheKey, RevitDetectedVersion> _cache = new();

    /// <inheritdoc/>
    public RevitDetectedVersion? DetectVersion(string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            logger.LogWarning("DetectVersion: empty path");
            return null;
        }

        FileInfo fileInfo;
        try
        {
            fileInfo = new FileInfo(filePath);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            logger.LogWarning(ex, "DetectVersion: invalid path '{Path}'", filePath);
            return null;
        }

        if (!fileInfo.Exists)
        {
            logger.LogWarning("DetectVersion: file not found '{Path}'", filePath);
            return null;
        }

        var ext = fileInfo.Extension;
        if (!string.Equals(ext, ".rvt", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(ext, ".rfa", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(ext, ".rte", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogDebug("DetectVersion skip: unsupported ext '{Ext}' ('{Path}')", ext, filePath);
            return null;
        }

        CacheKey cacheKey;
        try
        {
            cacheKey = CacheKey.From(fileInfo);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("RVT metadata cannot be read", ex);
        }

        if (_cache.TryGetValue(cacheKey, out var cached))
        {
            logger.LogDebug("Revit {Year} from cache ('{Path}')", cached.Year, filePath);
            return cached;
        }

        try
        {
            ct.ThrowIfCancellationRequested();

            var versionText = GetRevitVersionText(filePath, ct);

            if (versionText == null)
            {
                logger.LogDebug("DetectVersion: no Format line in '{Path}'", filePath);
                return null;
            }

            if (!int.TryParse(versionText, out var year))
            {
                logger.LogWarning("DetectVersion: cant parse year '{Version}' from '{Path}'", versionText, filePath);
                return null;
            }

            logger.LogDebug("Revit {Year} from '{Path}'", year, filePath);

            var detected = new RevitDetectedVersion
            {
                Year = year,
                ExecutablePath = pathResolver.ResolveExecutablePath(year)
            };

            // Без пути не кешируем: после установки Revit перезапуск Worker не нужен.
            if (detected.ExecutablePath is not null)
            {
                AddToCache(cacheKey, detected);
            }
            return detected;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("RVT metadata cannot be read", ex);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "DetectVersion fail: '{Path}'", filePath);
            return null;
        }
    }

    private void AddToCache(CacheKey key, RevitDetectedVersion value)
    {
        if (_cache.Count >= MaxCacheEntries)
        {
            _cache.Clear();
        }

        _cache[key] = value;
    }

    /// <summary>
    /// Читает поток BasicFileInfo из OLE-файла через OpenMcdf и извлекает год
    /// из поля "Format:". Текст может начинаться с чётного или нечётного байта,
    /// поэтому проверяются оба возможных выравнивания UTF-16 LE.
    /// </summary>
    private string? GetRevitVersionText(string filePath, CancellationToken ct)
    {
        using var root = RootStorage.OpenRead(filePath);
        using var stream = root.OpenStream("BasicFileInfo");

        if (stream.Length > 16 * 1024 * 1024)
        {
            logger.LogWarning("BasicFileInfo stream too large: {Length} bytes ('{Path}')", stream.Length, filePath);
            return null;
        }

        for (var offset = 0; offset < 2 && offset < stream.Length; offset++)
        {
            stream.Position = offset;
            using var reader = new StreamReader(stream, BasicFileInfoEncoding, detectEncodingFromByteOrderMarks: false,
                bufferSize: BasicFileInfoBufferSize, leaveOpen: true);

            var versionText = ReadVersionText(reader, ct);
            if (versionText != null)
            {
                return versionText;
            }
        }

        return null;
    }

    private static string? ReadVersionText(StreamReader reader, CancellationToken ct)
    {
        const string prefix = "FORMAT:";
        Span<char> buffer = stackalloc char[BasicFileInfoBufferSize / sizeof(char)];
        var matchedPrefixLength = 0;
        StringBuilder? digits = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var charsRead = reader.Read(buffer);
            if (charsRead == 0)
            {
                return digits?.ToString();
            }

            foreach (var ch in buffer[..charsRead])
            {
                if (ch is '\r' or '\n')
                {
                    if (digits != null)
                    {
                        return digits.ToString();
                    }

                    matchedPrefixLength = 0;
                }
                else if (matchedPrefixLength == prefix.Length)
                {
                    if (char.IsDigit(ch))
                    {
                        _ = (digits ??= new StringBuilder(4)).Append(ch);
                    }
                }
                else if (matchedPrefixLength >= 0 && (matchedPrefixLength > 0 || !char.IsWhiteSpace(ch)))
                {
                    // -1 пропускает остаток строки, если она не начинается с Format:.
                    matchedPrefixLength = char.ToUpperInvariant(ch) == prefix[matchedPrefixLength]
                        ? matchedPrefixLength + 1
                        : -1;
                }
            }
        }
    }

    private readonly record struct CacheKey(string FullPath, DateTime LastWriteTimeUtc, long Length)
    {
        public static CacheKey From(FileInfo fileInfo)
        {
            return new CacheKey(
                Path.GetFullPath(fileInfo.FullName).ToUpperInvariant(),
                fileInfo.LastWriteTimeUtc,
                fileInfo.Length);
        }
    }
}
