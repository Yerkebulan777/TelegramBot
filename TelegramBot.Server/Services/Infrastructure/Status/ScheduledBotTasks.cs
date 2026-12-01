using System.Diagnostics;
using System.Text;

namespace TelegramBot.Server.Services.Infrastructure.Status;

internal static class ScheduledBotTasks
{
    private const string ServerTaskName = "TelegramBotServer";
    private const string WorkerTaskName = "TelegramBotWorker";
    private const string ShutdownReady = "ShutdownReady";

    public static async Task PrepareShutdownAsync(bool restart, CancellationToken cancellationToken)
    {
        using var taskControl = StartTaskControl(restart);
        var result = await taskControl.StandardOutput.ReadLineAsync(cancellationToken);
        if (result != ShutdownReady)
        {
            throw new InvalidOperationException(result ?? "Task Scheduler returned no result.");
        }
    }

    private static Process StartTaskControl(bool restart)
    {
        // PowerShell подтверждает готовность к остановке и переживает завершение Server.
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            $restart = {{(restart ? "$true" : "$false")}}
            $serverName = '{{ServerTaskName}}'
            $workerName = '{{WorkerTaskName}}'
            $disabled = 1
            $queued = 2
            $ready = 3
            $running = 4

            function Find-Task($name) {
                try {
                    return $folder.GetTask($name)
                } catch {
                    # HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND)
                    if ($_.Exception.GetBaseException().HResult -ne -2147024894) { throw }
                }
            }

            function Test-ScheduledServer($task, $process) {
                if ($null -eq $task -or $task.State -ne $running) { return $false }
                $actions = $task.Definition.Actions
                if ($actions.Count -ne 1 -or $actions.Item(1).Type -ne 0) { return $false }
                $actionPath = [Environment]::ExpandEnvironmentVariables($actions.Item(1).Path)
                if ([IO.Path]::GetFullPath($actionPath) -ne $env:TELEGRAMBOT_TRAY_SERVER_PATH) { return $false }

                $engineIds = foreach ($instance in $task.GetInstances(0)) { $instance.EnginePID }
                if ($process.Id -in $engineIds) { return $true }

                # На старых версиях Windows EnginePID может указывать на родительский движок задачи.
                $processInfo = Get-CimInstance Win32_Process -Filter "ProcessId = $($process.Id)"
                $parentId = $processInfo.ParentProcessId
                if ($parentId -notin $engineIds) { return $false }
                $parent = Get-CimInstance Win32_Process -Filter "ProcessId = $parentId"
                return $null -ne $parent.CreationDate -and $parent.CreationDate -le $process.StartTime
            }

            function Wait-TaskState($name, $states) {
                for ($attempt = 0; $attempt -lt 40; $attempt++) {
                    $state = $folder.GetTask($name).State
                    if ($state -in $states) { return }
                    Start-Sleep -Milliseconds 250
                }
                throw "Состояние задачи $name не изменилось за отведённое время."
            }

            function Start-BotTask($name, [switch] $waitUntilReady) {
                for ($attempt = 0; $attempt -lt 2; $attempt++) {
                    try {
                        if ($waitUntilReady) {
                            Wait-TaskState $name @($ready)
                            $waitUntilReady = $false
                        }

                        $task = $folder.GetTask($name)
                        if ($task.State -eq $ready) { $null = $task.Run($null) }
                        Wait-TaskState $name @($running)
                        return
                    } catch {
                        if ($attempt -eq 1) { throw }
                        Start-Sleep -Milliseconds 500
                    }
                }
            }

            $workerWasActive = $false
            $worker = $null
            try {
                $scheduler = New-Object -ComObject Schedule.Service
                $null = $scheduler.Connect()
                $folder = $scheduler.GetFolder('\')
                $server = Find-Task $serverName
                $serverProcess = Get-Process -Id {{Environment.ProcessId}}
                if (Test-ScheduledServer $server $serverProcess) {
                    $worker = Find-Task $workerName
                } elseif ($restart) {
                    throw 'Перезапуск из трея доступен для Server, запущенного Планировщиком Windows.'
                }

                if ($restart) {
                    foreach ($task in @($server, $worker)) {
                        if ($null -ne $task -and (!$task.Enabled -or !$task.Definition.Settings.AllowDemandStart)) {
                            throw "Для задачи $($task.Name) запрещён запуск по запросу."
                        }
                    }
                    $null = $serverProcess.Handle
                }

                if ($null -ne $worker) {
                    $workerWasActive = $worker.State -in @($queued, $running)
                    if ($workerWasActive) { $null = $worker.Stop(0) }
                    Wait-TaskState $workerName @($ready, $disabled)
                }
            } catch {
                $failure = $_.Exception.Message
                if ($restart -and $workerWasActive) {
                    try { Start-BotTask $workerName }
                    catch { $failure += " Восстановление Worker завершилось ошибкой. $($_.Exception.Message)" }
                }
                [Console]::WriteLine($failure)
                exit 1
            }

            [Console]::WriteLine('{{ShutdownReady}}')
            [Console]::Out.Flush()
            if (-not $restart) { return }

            $failures = @()
            $serverExited = $false
            try {
                if (-not $serverProcess.WaitForExit(60000)) {
                    throw 'Server не завершился в течение 60 секунд.'
                }
                $serverExited = $true
                Start-BotTask $serverName -waitUntilReady
            } catch {
                $failures += "Server — $($_.Exception.Message)"
            }

            if ($null -ne $worker -and ($serverExited -or $workerWasActive)) {
                try { Start-BotTask $workerName }
                catch { $failures += "Worker — $($_.Exception.Message)" }
            }

            if ($failures.Count -gt 0) {
                Add-Type -AssemblyName System.Windows.Forms
                $null = [System.Windows.Forms.MessageBox]::Show(
                    ($failures -join [Environment]::NewLine),
                    'TelegramBot')
                exit 1
            }
            """;
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-EncodedCommand");
        startInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        startInfo.Environment["TELEGRAMBOT_TRAY_SERVER_PATH"] = Environment.ProcessPath
            ?? throw new InvalidOperationException("Could not determine the current Server executable.");
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start Task Scheduler control.");
    }
}
