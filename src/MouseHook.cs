using System.Runtime.InteropServices;

namespace Snowfall;

/// <summary>
/// Sees every mouse button press on the desktop, so a press on snow can be taken over without the
/// snow window ever having to catch the mouse itself. Presses anywhere else pass straight through
/// to your apps as usual. Pointer movement is never blocked.
/// </summary>
internal sealed class MouseHook : IDisposable
{
    private readonly Native.LowLevelMouseProc _proc; // kept alive for as long as the hook exists
    private IntPtr _hook;

    /// <summary>Called on each button press or release, with the screen point. Return true to keep it from your apps.</summary>
    public Func<MouseButtons, bool, Point, bool>? OnButton;

    public bool Installed => _hook != IntPtr.Zero;

    public MouseHook()
    {
        _proc = Callback;
        _hook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _proc, Native.GetModuleHandle(null), 0);
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && OnButton != null)
        {
            int msg = wParam.ToInt32();
            MouseButtons button = msg switch
            {
                Native.WM_LBUTTONDOWN or Native.WM_LBUTTONUP => MouseButtons.Left,
                Native.WM_RBUTTONDOWN or Native.WM_RBUTTONUP => MouseButtons.Right,
                _ => MouseButtons.None,
            };
            if (button != MouseButtons.None)
            {
                var info = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
                bool down = msg == Native.WM_LBUTTONDOWN || msg == Native.WM_RBUTTONDOWN;
                try
                {
                    if (OnButton(button, down, new Point(info.pt.X, info.pt.Y))) return new IntPtr(1);
                }
                catch
                {
                    // Never let a mistake in the snow stop your mouse from working.
                }
            }
        }
        return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) Native.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }
}
