using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClaudeSwitcher;

/// <summary>Asks running apps to quit the way clicking their close button would, and force-quits only on request.</summary>
internal static class AppCloser
{
    private const uint WmClose = 0x0010;

    /// <summary>Sends WM_CLOSE to the visible top-level windows of these processes, like clicking X.</summary>
    public static void RequestClose(IReadOnlyCollection<int> processIds)
    {
        var pids = processIds.ToHashSet();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out uint pid);
            if (pids.Contains((int)pid) && IsWindowVisible(window))
                PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
    }

    /// <summary>Waits until all of these processes have exited. False if some are still running after the timeout.</summary>
    public static bool WaitForExit(IEnumerable<int> processIds, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        foreach (int pid in processIds)
        {
            try
            {
                using Process process = Process.GetProcessById(pid);
                int remaining = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                if (!process.WaitForExit(remaining))
                    return false;
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
        }
        return true;
    }

    /// <summary>Ends these processes and everything they started. Unsaved work in them is lost.</summary>
    public static void ForceQuit(IEnumerable<int> processIds)
    {
        foreach (int pid in processIds)
        {
            try
            {
                using Process process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone, or not ours to end; the re-check afterwards reports anything still running.
            }
        }
    }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
