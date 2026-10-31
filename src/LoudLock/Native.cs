using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LoudLock;

internal static class Native
{
    public const int AttachParentProcess = -1;
    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;
    private const int VkVolumeMute = 0xAD;
    private const int VkVolumeDown = 0xAE;
    private const int VkVolumeUp = 0xAF;
    private const int ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll")]
    public static extern bool AttachConsole(int processId);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetWindowThreadProcessId(IntPtr window, out int processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    public static bool MouseButtonDown => (GetAsyncKeyState(VkLButton) & 0x8000) != 0 || (GetAsyncKeyState(VkRButton) & 0x8000) != 0;

    public static bool VolumeKeyDown =>
        (GetAsyncKeyState(VkVolumeUp) & 0x8000) != 0 || (GetAsyncKeyState(VkVolumeDown) & 0x8000) != 0 || (GetAsyncKeyState(VkVolumeMute) & 0x8000) != 0;

    /// <summary>The foreground window's exe name (lower case) and window class, or nulls.</summary>
    public static (string exe, string windowClass) Foreground()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return (null, null);
        var cls = new StringBuilder(256);
        GetClassName(hwnd, cls, cls.Capacity);
        GetWindowThreadProcessId(hwnd, out int pid);
        return (ExeName(pid), cls.ToString());
    }

    /// <summary>A process's exe file name in lower case ("chrome.exe"), or null if it can't be read.</summary>
    public static string ExeName(int processId)
    {
        string path = ExePath(processId);
        return path == null ? null : Path.GetFileName(path).ToLowerInvariant();
    }

    public static string ExePath(int processId)
    {
        if (processId <= 0) return null;
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(handle, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}
