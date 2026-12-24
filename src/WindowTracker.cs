namespace Snowfall;

/// <summary>An open window. Snow lands on its top edge and rides along when you move it.</summary>
internal sealed class Collector
{
    public IntPtr Hwnd;
    public RectangleF Rect;          // in overlay coordinates
    public RectangleF PrevRect;
    public bool Alive = true;
    public bool Collects;            // false for maximized/fullscreen windows, whose top is the screen edge
    public float[] Pile = Array.Empty<float>(); // snow depth per column, left to right
    public float[] Shown = Array.Empty<float>(); // the same, smoothed and eased, as it's drawn
    public int SeenAt;
    public float Seed;               // makes each window's snow drift into its own pattern of mounds
    public float CornerRadius;       // Windows 11 rounds window corners; snow wraps around them

    public bool Contains(float x, float y) => x >= Rect.Left && x < Rect.Right && y >= Rect.Top && y < Rect.Bottom;
}

/// <summary>
/// Keeps a list of the visible app windows, front to back. The full list is rebuilt a few times a
/// second; the positions of known windows are refreshed every frame so piles of snow keep up when
/// you drag a window around.
/// </summary>
internal sealed class WindowTracker
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "ApplicationFrameTitleBarWindow", "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland", "XamlExplorerHostIslandWindow",
    };

    private readonly Dictionary<IntPtr, Collector> _known = new();
    private readonly uint _myProcessId = (uint)Environment.ProcessId;
    private readonly char[] _classBuf = new char[256];
    private readonly List<IntPtr> _found = new();
    private readonly Native.EnumWindowsProc _callback;
    private int _frame;

    /// <summary>Every visible window, frontmost first. Only those with <see cref="Collector.Collects"/> catch snow.</summary>
    public List<Collector> ZOrder { get; } = new();

    /// <summary>Windows that closed or were minimized since the last update (so their snow can fall off).</summary>
    public List<Collector> Vanished { get; } = new();

    public WindowTracker()
    {
        _callback = (hwnd, _) => { _found.Add(hwnd); return true; };
    }

    public void Update(Point origin, Screen[] screens, float columnWidth)
    {
        Vanished.Clear();
        _frame++;

        if (_frame % 15 == 1) Rebuild();

        for (int i = ZOrder.Count - 1; i >= 0; i--)
        {
            var c = ZOrder[i];
            if (!Native.IsWindow(c.Hwnd) || !Native.IsWindowVisible(c.Hwnd) || Native.IsIconic(c.Hwnd) || IsCloaked(c.Hwnd)
                || !TryGetBounds(c.Hwnd, out var r))
            {
                Drop(i);
                continue;
            }
            c.PrevRect = c.Rect;
            c.Rect = new RectangleF(r.Left - origin.X, r.Top - origin.Y, r.Right - r.Left, r.Bottom - r.Top);
            if (c.PrevRect.IsEmpty) c.PrevRect = c.Rect;
            c.Collects = TopIsBelowScreenEdge(r, screens);

            int columns = Math.Max(0, (int)Math.Ceiling(c.Rect.Width / columnWidth));
            if (c.Pile.Length != columns)
            {
                var pile = c.Pile;
                Array.Resize(ref pile, columns);
                c.Pile = pile;
                var shown = c.Shown;
                Array.Resize(ref shown, columns);
                c.Shown = shown;
            }
        }
    }

    private void Rebuild()
    {
        _found.Clear();
        Native.EnumWindows(_callback, IntPtr.Zero); // comes back front-to-back

        var next = new List<Collector>();
        foreach (var hwnd in _found)
        {
            if (!IsCandidate(hwnd)) continue;
            if (!_known.TryGetValue(hwnd, out var c))
            {
                c = new Collector { Hwnd = hwnd, Seed = (float)(hwnd.ToInt64() % 997) * 0.731f, CornerRadius = CornerOf(hwnd) };
                _known[hwnd] = c;
            }
            c.SeenAt = _frame;
            next.Add(c);
        }

        foreach (var c in ZOrder)
            if (c.SeenAt != _frame && c.Alive)
            {
                c.Alive = false;
                _known.Remove(c.Hwnd);
                Vanished.Add(c);
            }

        ZOrder.Clear();
        ZOrder.AddRange(next);
    }

    private void Drop(int index)
    {
        var c = ZOrder[index];
        ZOrder.RemoveAt(index);
        _known.Remove(c.Hwnd);
        if (c.Alive)
        {
            c.Alive = false;
            Vanished.Add(c);
        }
    }

    private bool IsCandidate(IntPtr hwnd)
    {
        if (!Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) return false;
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == _myProcessId) return false;

        // Roughly the same test Alt+Tab uses, so only real app windows collect snow, not invisible
        // overlays (game bars, screen recorders, graphics-driver layers) that would make snow float in mid-air.
        int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
        bool appWindow = (ex & Native.WS_EX_APPWINDOW) != 0;
        if ((ex & Native.WS_EX_TRANSPARENT) != 0) return false;             // other see-through overlays
        if ((ex & Native.WS_EX_TOOLWINDOW) != 0 && !appWindow) return false; // tooltips, menus
        if ((ex & Native.WS_EX_NOACTIVATE) != 0 && !appWindow) return false; // pop-up overlays
        if (Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero && !appWindow) return false; // dialogs' helpers
        if ((ex & Native.WS_EX_LAYERED) != 0
            && Native.GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags)
            && (flags & Native.LWA_ALPHA) != 0 && alpha < 40) return false; // nearly invisible windows
        if (Native.GetWindowTextLength(hwnd) == 0) return false;            // untitled helper windows
        if (IsCloaked(hwnd)) return false;                                  // hidden on another virtual desktop, etc.

        int len = Native.GetClassName(hwnd, _classBuf, _classBuf.Length);
        if (len > 0 && IgnoredClasses.Contains(new string(_classBuf, 0, len))) return false;

        if (!TryGetBounds(hwnd, out var r)) return false;
        return r.Right - r.Left >= 80 && r.Bottom - r.Top >= 40;
    }

    private static readonly bool RoundedCorners = Environment.OSVersion.Version.Build >= 22000; // Windows 11

    /// <summary>Corner radius in 96-dpi pixels: 8 on Windows 11 unless the app turned rounding off.</summary>
    private static float CornerOf(IntPtr hwnd)
    {
        if (!RoundedCorners) return 0f;
        if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, out int pref, sizeof(int)) == 0
            && pref == Native.DWMWCP_DONOTROUND) return 0f;
        return 8f;
    }

    private static bool IsCloaked(IntPtr hwnd) =>
        Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    /// <summary>The window's visible frame (GetWindowRect includes invisible resize borders on Windows 10 and 11).</summary>
    private static bool TryGetBounds(IntPtr hwnd, out Native.RECT r)
    {
        if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_EXTENDED_FRAME_BOUNDS, out r, System.Runtime.InteropServices.Marshal.SizeOf<Native.RECT>()) == 0
            && r.Right > r.Left)
            return true;
        return Native.GetWindowRect(hwnd, out r) && r.Right > r.Left;
    }

    /// <summary>A maximized window's top is the screen's top edge, where snow would never show. Those don't collect.</summary>
    private static bool TopIsBelowScreenEdge(Native.RECT r, Screen[] screens)
    {
        int midX = (r.Left + r.Right) / 2;
        foreach (var s in screens)
        {
            var b = s.Bounds;
            if (midX >= b.Left && midX < b.Right && r.Top >= b.Top && r.Top < b.Bottom)
                return r.Top > b.Top + 8;
        }
        return false;
    }

    /// <summary>True if no window in front of window number <paramref name="zIndex"/> covers this point.</summary>
    public bool IsVisible(int zIndex, float x, float y)
    {
        for (int i = 0; i < zIndex && i < ZOrder.Count; i++)
            if (ZOrder[i].Contains(x, y)) return false;
        return true;
    }
}
