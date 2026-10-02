using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ClaudeSwitcher;

/// <summary>
/// Switches to a Windows virtual desktop by number (1 = leftmost in Task View), so what the switcher opens next
/// lands there. Windows has no public API to move another program's window to a desktop, so the switcher does what
/// you would do: press Ctrl+Win+Left/Right until the right desktop is showing. The order of the desktops and the
/// current one are read from Explorer's settings in the registry.
/// </summary>
internal static class VirtualDesktops
{
    private const string DesktopsKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops";
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Makes desktop <paramref name="number"/> the current one. Does nothing when it already is.</summary>
    public static void SwitchTo(int number, string profileName)
    {
        List<Guid> desktops = ReadDesktopIds();
        int count = Math.Max(desktops.Count, 1);
        if (number > count)
        {
            throw new LaunchException(
                $"\"{profileName}\" opens on desktop {number}, but there {(count == 1 ? "is only 1 desktop" : $"are only {count} desktops")}.\n\n" +
                "Add one with Ctrl+Win+D (or in Task View), change \"desktop\" for this profile in profiles.json, " +
                "or turn off Multiple desktops in the menu.");
        }
        if (desktops.Count <= 1)
            return; // Only one desktop, and it's already showing.

        int current = CurrentIndex(desktops)
            ?? throw new LaunchException("Could not tell which desktop is showing, so nothing was opened. Turn off Multiple desktops in the menu to open it here.");
        int steps = number - 1 - current;
        if (steps == 0)
            return;

        ushort arrow = steps > 0 ? VkRight : VkLeft;
        for (int i = 0; i < Math.Abs(steps); i++)
        {
            int expected = current + (steps > 0 ? i + 1 : -(i + 1));
            PressCtrlWin(arrow);
            if (!WaitFor(() => CurrentIndex(desktops) == expected))
                throw new LaunchException($"Windows didn't switch to desktop {number}, so nothing was opened. Try again, or switch with Ctrl+Win+arrow first.");
        }
        // Let the slide animation finish, so the new window opens on the new desktop.
        Thread.Sleep(250);
    }

    /// <summary>Number (1 = leftmost) of the desktop that's showing, or null when it can't be read.</summary>
    public static int? CurrentNumber()
    {
        List<Guid> desktops = ReadDesktopIds();
        if (desktops.Count <= 1)
            return 1;
        return CurrentIndex(desktops) + 1;
    }

    /// <summary>Desktop IDs in Task View order. Empty when Windows hasn't stored them (only one desktop so far).</summary>
    private static List<Guid> ReadDesktopIds()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(DesktopsKey);
        return ParseIds(key?.GetValue("VirtualDesktopIDs") as byte[]);
    }

    internal static List<Guid> ParseIds(byte[]? data)
    {
        var ids = new List<Guid>();
        if (data is null)
            return ids;
        for (int offset = 0; offset + 16 <= data.Length; offset += 16)
            ids.Add(new Guid(data.AsSpan(offset, 16)));
        return ids;
    }

    /// <summary>0-based position of the current desktop, or null when it can't be read.</summary>
    private static int? CurrentIndex(List<Guid> desktops)
    {
        // Windows 11 keeps the current desktop next to the list; Windows 10 keeps it per logon session.
        int sessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        string sessionKey = $@"Software\Microsoft\Windows\CurrentVersion\Explorer\SessionInfo\{sessionId}\VirtualDesktops";
        foreach (string keyPath in new[] { DesktopsKey, sessionKey })
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(keyPath);
            if (key?.GetValue("CurrentVirtualDesktop") is byte[] { Length: 16 } bytes)
            {
                int index = desktops.IndexOf(new Guid(bytes));
                if (index >= 0)
                    return index;
            }
        }
        return null;
    }

    private static bool WaitFor(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + StepTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return true;
            Thread.Sleep(40);
        }
        return condition();
    }

    // ---- Pressing Ctrl+Win+arrow ----

    private const ushort VkLeft = 0x25;
    private const ushort VkRight = 0x27;
    private const ushort VkLControl = 0xA2;
    private const ushort VkLWin = 0x5B;
    private const uint KeyEventFExtendedKey = 0x0001;
    private const uint KeyEventFKeyUp = 0x0002;
    private const uint InputKeyboard = 1;

    private static void PressCtrlWin(ushort arrow)
    {
        Input[] inputs =
        [
            Key(VkLControl, 0),
            Key(VkLWin, KeyEventFExtendedKey),
            Key(arrow, KeyEventFExtendedKey),
            Key(arrow, KeyEventFExtendedKey | KeyEventFKeyUp),
            Key(VkLWin, KeyEventFExtendedKey | KeyEventFKeyUp),
            Key(VkLControl, KeyEventFKeyUp),
        ];
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length)
            throw new LaunchException("Windows blocked the desktop switch (this happens while an app running as administrator is in front). Switch desktops yourself, or turn off Multiple desktops.");
    }

    private static Input Key(ushort vk, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion { Keyboard = new KeybdInput { VirtualKey = vk, Flags = flags } },
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    // Sized like the real union (MOUSEINPUT is its largest member), so SendInput accepts cbSize.
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeybdInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeybdInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}
