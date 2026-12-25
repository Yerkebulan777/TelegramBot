using System.Collections.Frozen;
using TelegramBot.Core.Constants;

namespace TelegramBot.Core.Models;

/// <summary>
/// Central execution traits of command codes shared by queueing and Worker process handling.
/// </summary>
public static class CommandTraits
{
    // FrozenSet: lookup без аллокации ToUpperInvariant на каждый вызов.
    private static readonly FrozenSet<string> RevitCommands = new[]
    {
        CommandCodes.Pdf, CommandCodes.Dwg, CommandCodes.Nwc, CommandCodes.Data, CommandCodes.Ifc,
        CommandCodes.Vrpack, CommandCodes.Resave,
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool RequiresRevit(string commandCode) => RevitCommands.Contains(commandCode);

    /// <summary>Плагин обязан ответить ResultFile: код выхода 0 без него — сбой, а не успех.</summary>
    public static bool RequiresResultFile(string commandCode) =>
        RequiresRevit(commandCode) || string.Equals(commandCode, CommandCodes.Clash, StringComparison.OrdinalIgnoreCase);

    public static ProcessLaunchGateKind GetLaunchGate(string commandCode) =>
        RequiresRevit(commandCode) ? ProcessLaunchGateKind.Revit
        : string.Equals(commandCode, CommandCodes.MergeDwg, StringComparison.OrdinalIgnoreCase)
            ? ProcessLaunchGateKind.AutoCad
            : ProcessLaunchGateKind.None;

    // FrozenDictionary вместо ToUpperInvariant-переключателя: без аллокации строки на каждый вызов.
    private static readonly FrozenDictionary<string, int> Priorities = new Dictionary<string, int>
    {
        [CommandCodes.Pdf] = CommandPriorities.Critical,
        [CommandCodes.Dwg] = CommandPriorities.Critical,
        [CommandCodes.Nwc] = CommandPriorities.High,
        [CommandCodes.Ifc] = CommandPriorities.Medium,
        [CommandCodes.Resave] = CommandPriorities.Medium,
        [CommandCodes.Clash] = CommandPriorities.Medium,
        [CommandCodes.Data] = CommandPriorities.Low,
        [CommandCodes.Vrpack] = CommandPriorities.Low,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static int GetPriority(string commandCode) =>
        Priorities.TryGetValue(commandCode, out var priority) ? priority : CommandPriorities.Default;
}
