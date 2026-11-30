using System.Runtime.InteropServices;

namespace JellyfinNormalizer;

/// <summary>
/// Windows consoles have "QuickEdit": any click in the window starts a text selection and freezes the
/// program's output until a key is pressed. During a long scan that looks like a hang that Enter cures.
/// Turning QuickEdit off for this process prevents it.
/// </summary>
public static class ConsoleGuard
{
    private const int StdInputHandle = -10;
    private const uint EnableQuickEdit = 0x0040;
    private const uint EnableExtendedFlags = 0x0080;

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int handle);
    [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr h, out uint mode);
    [DllImport("kernel32.dll")] private static extern bool SetConsoleMode(IntPtr h, uint mode);

    public static void DisableQuickEdit()
    {
        if (!OperatingSystem.IsWindows() || Console.IsInputRedirected) return;
        try
        {
            var h = GetStdHandle(StdInputHandle);
            if (h == IntPtr.Zero || h == new IntPtr(-1) || !GetConsoleMode(h, out var mode)) return;
            SetConsoleMode(h, (mode & ~EnableQuickEdit) | EnableExtendedFlags);
        }
        catch { /* purely cosmetic protection; never fail the program over it */ }
    }
}
