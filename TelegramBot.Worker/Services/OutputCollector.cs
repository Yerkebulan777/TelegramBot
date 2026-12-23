using System.Diagnostics;
using System.Text;
using TelegramBot.Core.Models;

namespace TelegramBot.Worker.Services;

/// <summary>
/// Потоковая обработка stdout/stderr процесса с ограничением размера.
/// </summary>
public sealed class OutputCollector(ILogger<OutputCollector> logger)
{
    private const int MaxOutputChars = 64 * 1024; // 64KB лимит
    private const int MaxLogChars = 4096; // лимит символов вывода в записи лога

    /// <summary>
    /// Логирует вывод процесса с информацией о truncation.
    /// </summary>
    public void LogOutput(PendingCommand cmd, StringBuilder outputBuilder, StringBuilder errorBuilder, bool outputTruncated, bool errorTruncated)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            var outputInfo = Snapshot(outputBuilder, outputTruncated);
            if (outputInfo.Length > 0)
            {
                logger.LogDebug("stdout: cmd={Cmd}, id={Id}, corr={CorrelationId}, trunc={Truncated}, out={Output}",
                    cmd.CommandText, cmd.CommandId, cmd.CorrelationId, outputTruncated, outputInfo);
            }
        }

        var errorInfo = Snapshot(errorBuilder, errorTruncated);
        if (errorInfo.Length > 0)
        {
            logger.LogWarning("stderr: cmd={Cmd}, id={Id}, corr={CorrelationId}, trunc={Truncated}, err={Error}",
                cmd.CommandText, cmd.CommandId, cmd.CorrelationId, errorTruncated, errorInfo);
        }
    }

    /// <summary>Срезает буфер до лимита лога, не разворачивая весь 64КБ в одну строку.</summary>
    private static string Snapshot(StringBuilder builder, bool truncated)
    {
        lock (builder)
        {
            if (builder.Length == 0)
            {
                return string.Empty;
            }

            var length = Math.Min(builder.Length, MaxLogChars);
            var text = builder.ToString(0, length);
            if (builder.Length > length)
            {
                text += $"\n... (truncated for log, total {builder.Length} chars)";
            }

            return truncated ? $"{text} [TRUNCATED: 64KB limit reached]" : text;
        }
    }

    public sealed class ProcessOutputCapture : IDisposable
    {
        private readonly Process _process;
        private bool _outputTruncated;
        private bool _errorTruncated;
        private bool _disposed;

        public ProcessOutputCapture(Process process)
        {
            _process = process;
            process.OutputDataReceived += OnOutputDataReceived;
            process.ErrorDataReceived += OnErrorDataReceived;
        }

        public StringBuilder Output { get; } = new(capacity: 1024);
        public StringBuilder Error { get; } = new(capacity: 1024);
        public bool OutputTruncated => _outputTruncated;
        public bool ErrorTruncated => _errorTruncated;

        private void OnOutputDataReceived(object? sender, DataReceivedEventArgs e)
        {
            if (e.Data != null)
            {
                AppendBounded(Output, e.Data, ref _outputTruncated, MaxOutputChars);
            }
        }

        private void OnErrorDataReceived(object? sender, DataReceivedEventArgs e)
        {
            if (e.Data != null)
            {
                AppendBounded(Error, e.Data, ref _errorTruncated, MaxOutputChars);
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _process.OutputDataReceived -= OnOutputDataReceived;
                _process.ErrorDataReceived -= OnErrorDataReceived;
                _disposed = true;
            }
        }
    }

    private static void AppendBounded(StringBuilder builder, string data, ref bool truncated, int maxChars)
    {
        if (truncated)
        {
            return;
        }

        lock (builder)
        {
            if (truncated)
            {
                return;
            }

            if (builder.Length + data.Length + 1 <= maxChars)
            {
                _ = builder.AppendLine(data);
                return;
            }

            var remaining = maxChars - builder.Length;
            if (remaining > 0)
            {
                _ = builder.Append(data.AsSpan(0, Math.Min(remaining, data.Length)));
            }

            truncated = true;
        }
    }
}
