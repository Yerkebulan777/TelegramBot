using System.Runtime.InteropServices;

namespace TelegramBot.Worker.Services;

/// <summary>
/// Сколько никто не трогает клавиатуру и мышь в сессии Worker (<c>GetLastInputInfo</c>). Мера сессии, а не машины:
/// Worker — задача с InteractiveToken, т.е. в той сессии, где работает человек за компьютером (ADR-012, ADR-018).
/// </summary>
public sealed class UserIdleReader
{
    public bool TryGetIdlePeriod(out TimeSpan idlePeriod)
    {
        idlePeriod = default;

        // В неинтерактивной сессии (служба, session 0) GetLastInputInfo ввода пользователя не видит и всегда
        // «бездействует»: сообщить такое — разрешить выключить машину, за которой работают.
        if (!Environment.UserInteractive)
        {
            return false;
        }

        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info))
        {
            return false;
        }

        // Обе величины — 32-битные tick counts: вычитание в uint переживает их переполнение (раз в 49,7 суток).
        idlePeriod = TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);
}
