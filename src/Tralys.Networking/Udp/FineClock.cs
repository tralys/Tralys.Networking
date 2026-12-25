using System.Runtime.InteropServices;

namespace Tralys.Networking.Udp;

// Windows ends every wait on a tick of its clock, 15.6 ms apart until somebody asks for finer ones.
internal static class FineClock
{
    const uint Finest = 1;

    public static bool Hold()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            return BeginPeriod(Finest) == 0;
        }
        // Nano Server may come without it.
        catch (DllNotFoundException)
        {
            return false;
        }
    }

    public static void LetGo() => _ = EndPeriod(Finest);

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint BeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint EndPeriod(uint milliseconds);
}
