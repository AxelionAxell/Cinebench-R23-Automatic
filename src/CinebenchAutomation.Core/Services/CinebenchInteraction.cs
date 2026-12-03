using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using CinebenchAutomation.Core.Models;
using static CinebenchAutomation.Core.Native.NativeMethods;

namespace CinebenchAutomation.Core.Services;

public sealed record TriggerResult(bool Sent, string Method, string Detail);

/// <summary>
/// Presses Cinebench's "Start" button for the selected test.
///
/// Order of preference:
///   1. UI Automation: if the window exposes exactly two buttons named "Start" (Multi Core on top,
///      Single Core below), invoke the right one. No mouse movement, no focus change.
///   2. Calibrated click at a point the user recorded once (client coordinates, physical pixels).
///
/// Whatever method is used, the caller confirms that the click worked by watching for CPU load.
/// It never clicks again while Cinebench is busy (in R23 the same button becomes "Stop").
/// </summary>
public sealed class CinebenchInteraction
{
    private readonly LoggingService _log;

    public CinebenchInteraction(LoggingService log) => _log = log;

    public TriggerResult TriggerStart(IntPtr hwnd, BenchmarkMode mode, AppSettings s, ClickMethod method)
    {
        if (!WindowHelper.IsAlive(hwnd)) return new(false, "none", "Cinebench window is gone.");

        if (s.PreferUiAutomation)
        {
            var uia = TryInvokeViaUiAutomation(hwnd, mode);
            if (uia.Sent) return uia;
            _log.Info($"UI Automation start not available: {uia.Detail}");
        }

        var point = mode == BenchmarkMode.MultiCore ? s.MultiCoreStartPoint : s.SingleCoreStartPoint;
        if (point is null)
            return new(false, "click", $"No calibrated Start-button position for {mode.DisplayName()}. Use 'Calibrate' first.");

        GetClientRect(hwnd, out var rc);
        if (point.X >= rc.Width || point.Y >= rc.Height)
            return new(false, "click", $"Calibrated point ({point.X},{point.Y}) is outside the current Cinebench client area {rc.Width}x{rc.Height}. Re-calibrate.");

        return method == ClickMethod.PostMessage
            ? PostClick(hwnd, point)
            : SendInputClick(hwnd, point);
    }

    private TriggerResult TryInvokeViaUiAutomation(IntPtr hwnd, BenchmarkMode mode)
    {
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            var cond = new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.NameProperty, "Start", PropertyConditionFlags.IgnoreCase));
            var buttons = root.FindAll(TreeScope.Descendants, cond)
                .Cast<AutomationElement>()
                .OrderBy(b => b.Current.BoundingRectangle.Top)
                .ToList();

            if (buttons.Count != 2)
                return new(false, "uia", $"found {buttons.Count} 'Start' buttons (need exactly 2)");

            var target = buttons[mode == BenchmarkMode.MultiCore ? 0 : 1];
            if (target.TryGetCurrentPattern(InvokePattern.Pattern, out var pat))
            {
                ((InvokePattern)pat).Invoke();
                return new(true, "uia", "InvokePattern on 'Start' button");
            }
            return new(false, "uia", "'Start' button does not support InvokePattern");
        }
        catch (Exception ex)
        {
            return new(false, "uia", ex.Message);
        }
    }

    private static TriggerResult SendInputClick(IntPtr hwnd, ClientPoint pt)
    {
        bool focused = WindowHelper.BringToFront(hwnd);
        Thread.Sleep(150); // let the window finish activating before the click

        var screen = WindowHelper.ClientToScreenPoint(hwnd, pt.X, pt.Y);

        // Make sure nothing covers the point (e.g. a dialog or our own window).
        var hit = WindowFromPoint(screen);
        if (hit == IntPtr.Zero || GetAncestor(hit, GA_ROOT) != hwnd)
            return new(false, "sendinput", $"Point ({screen.X},{screen.Y}) is covered by another window; not clicking.");

        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN), vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        int ax = (int)Math.Round((screen.X - vx) * 65535.0 / Math.Max(1, vw - 1));
        int ay = (int)Math.Round((screen.Y - vy) * 65535.0 / Math.Max(1, vh - 1));
        const uint abs = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;

        var inputs = new INPUT[]
        {
            Mouse(ax, ay, MOUSEEVENTF_MOVE | abs),
            Mouse(ax, ay, MOUSEEVENTF_LEFTDOWN | abs),
            Mouse(ax, ay, MOUSEEVENTF_LEFTUP | abs),
        };
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length
            ? new(true, "sendinput", $"clicked screen ({screen.X},{screen.Y}){(focused ? "" : " [window not confirmed foreground]")}")
            : new(false, "sendinput", $"SendInput blocked (error {Marshal.GetLastWin32Error()}). Is Cinebench running elevated?");

        static INPUT Mouse(int x, int y, uint flags) =>
            new() { type = INPUT_MOUSE, U = new InputUnion { mi = new MOUSEINPUT { dx = x, dy = y, dwFlags = flags } } };
    }

    private static TriggerResult PostClick(IntPtr hwnd, ClientPoint pt)
    {
        // Deliver to the deepest child window under the point, in that child's coordinates.
        var target = hwnd;
        var p = new POINT(pt.X, pt.Y);
        while (true)
        {
            var child = ChildWindowFromPointEx(target, p, CWP_SKIPINVISIBLE);
            if (child == IntPtr.Zero || child == target) break;
            MapWindowPoints(target, child, ref p, 1);
            target = child;
        }
        var lp = MakeLParam(p.X, p.Y);
        PostMessage(target, WM_MOUSEMOVE, IntPtr.Zero, lp);
        bool ok = PostMessage(target, WM_LBUTTONDOWN, (IntPtr)MK_LBUTTON, lp)
                  & PostMessage(target, WM_LBUTTONUP, IntPtr.Zero, lp);
        return new(ok, "postmessage", $"posted click at client ({p.X},{p.Y})");
    }

    /// <summary>
    /// Dump the UI Automation tree of a window to text. Use this to check what a given Cinebench build exposes.
    /// </summary>
    public static string DumpUiAutomationTree(IntPtr hwnd, int maxDepth = 8)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"UI Automation tree for window 0x{hwnd:X} \"{WindowHelper.GetTitle(hwnd)}\" captured {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(new string('-', 80));
        int count = 0;
        try
        {
            Walk(AutomationElement.FromHandle(hwnd), 0);
        }
        catch (Exception ex)
        {
            sb.AppendLine($"ERROR: {ex.Message}");
        }
        sb.AppendLine(new string('-', 80));
        sb.AppendLine($"{count} element(s).");
        return sb.ToString();

        void Walk(AutomationElement e, int depth)
        {
            if (depth > maxDepth || count > 5000) return;
            count++;
            var c = e.Current;
            var patterns = string.Join(",", e.GetSupportedPatterns().Select(pp => pp.ProgrammaticName.Replace("PatternIdentifiers.Pattern", "")));
            sb.Append(' ', depth * 2)
              .Append($"[{c.ControlType.ProgrammaticName.Replace("ControlType.", "")}] Name=\"{c.Name}\" AutomationId=\"{c.AutomationId}\" Class=\"{c.ClassName}\" ")
              .Append($"Rect={c.BoundingRectangle} Enabled={c.IsEnabled} Patterns=[{patterns}]")
              .AppendLine();
            var walker = TreeWalker.RawViewWalker;
            for (var child = walker.GetFirstChild(e); child != null; child = walker.GetNextSibling(child))
                Walk(child, depth + 1);
        }
    }
}
