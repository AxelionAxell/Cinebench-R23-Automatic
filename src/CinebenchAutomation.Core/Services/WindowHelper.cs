using System.Text;
using CinebenchAutomation.Core.Native;
using static CinebenchAutomation.Core.Native.NativeMethods;

namespace CinebenchAutomation.Core.Services;

/// <summary>Win32 window helpers shared by detection, clicking and capture.</summary>
public static class WindowHelper
{
    public static string GetTitle(IntPtr hwnd)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 1);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>
    /// Find the main top-level window of a process: visible, unowned, and preferably titled "CINEBENCH...".
    /// Returns the largest candidate if no title matches.
    /// </summary>
    public static IntPtr FindMainWindow(int processId)
    {
        IntPtr titled = IntPtr.Zero, largest = IntPtr.Zero;
        long largestArea = 0;

        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != processId || !IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero)
                return true;

            if (titled == IntPtr.Zero && GetTitle(hwnd).StartsWith("CINEBENCH", StringComparison.OrdinalIgnoreCase))
                titled = hwnd;

            if (GetWindowRect(hwnd, out var r))
            {
                long area = (long)r.Width * r.Height;
                if (area > largestArea) { largestArea = area; largest = hwnd; }
            }
            return true;
        }, IntPtr.Zero);

        return titled != IntPtr.Zero ? titled : largest;
    }

    public static bool IsAlive(IntPtr hwnd) => hwnd != IntPtr.Zero && IsWindow(hwnd);

    /// <summary>
    /// Restore and focus a window. Windows restricts SetForegroundWindow from background processes;
    /// a synthetic Alt key press is the documented-in-practice way to satisfy the foreground lock rules.
    /// </summary>
    public static bool BringToFront(IntPtr hwnd)
    {
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        if (GetForegroundWindow() == hwnd) return true;

        var alt = new INPUT[]
        {
            new() { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_MENU } } },
            new() { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_MENU, dwFlags = KEYEVENTF_KEYUP } } },
        };
        SendInput((uint)alt.Length, alt, System.Runtime.InteropServices.Marshal.SizeOf<INPUT>());

        BringWindowToTop(hwnd);
        SetForegroundWindow(hwnd);
        return GetForegroundWindow() == hwnd;
    }

    /// <summary>Visible window bounds without the invisible DWM resize border.</summary>
    internal static RECT GetVisibleBounds(IntPtr hwnd)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var r,
                System.Runtime.InteropServices.Marshal.SizeOf<RECT>()) == 0 && r.Width > 0)
            return r;
        GetWindowRect(hwnd, out r);
        return r;
    }

    internal static POINT ClientToScreenPoint(IntPtr hwnd, int x, int y)
    {
        var p = new POINT(x, y);
        ClientToScreen(hwnd, ref p);
        return p;
    }

    /// <summary>Current cursor position relative to the client area of <paramref name="hwnd"/>.</summary>
    public static (int X, int Y, bool InsideClient) CursorInClient(IntPtr hwnd)
    {
        GetCursorPos(out var p);
        ScreenToClient(hwnd, ref p);
        GetClientRect(hwnd, out var rc);
        bool inside = p.X >= 0 && p.Y >= 0 && p.X < rc.Width && p.Y < rc.Height;
        return (p.X, p.Y, inside);
    }

    /// <summary>Root window under the mouse cursor and the cursor position.</summary>
    public static (IntPtr RootWindow, int ScreenX, int ScreenY) WindowUnderCursor()
    {
        GetCursorPos(out var p);
        var hwnd = WindowFromPoint(p);
        return (hwnd == IntPtr.Zero ? IntPtr.Zero : GetAncestor(hwnd, GA_ROOT), p.X, p.Y);
    }
}
