using System.Diagnostics;
using System.Drawing.Drawing2D;
using Microsoft.Win32;

namespace Snowfall;

/// <summary>
/// One borderless, see-through window stretched across every monitor. It never takes the mouse
/// itself, so your apps work normally. Snow falls, piles up on top of every open window (wrapping
/// around rounded corners) and above the taskbar.
///
/// Playing with it works like real snow:
///  - Move the pointer through a pile and you push the snow along; push it off the end and it falls.
///  - Press on snow and drag to roll a snowball. Rolling it along snow picks the snow up, so the
///    ball grows and the pile shrinks.
///  - Let go gently and the ball drops and stays. Drop a ball on another to stack a snowman.
///  - Flick as you let go to throw it. It splats on whatever window it reaches, and smashes any
///    snowman it hits.
///  - Double-click or right-click a snowman or ball to smash it. Press on a snowman's head to lift it off.
/// A low-level mouse hook spots presses on snow and keeps just those from reaching your apps.
/// </summary>
internal sealed class OverlayForm : Form
{
    private const int HotkeyId = 0x534E; // any number unique to this window
    private const int MaxSnowmen = 40;
    private const int MaxBalls = 30;
    private const float MaxBallRadius = 80f;   // in 96-dpi pixels: snowmen can be small or big
    private const float GrabDepth = 2f;        // how deep snow must be to grab it, in 96-dpi pixels
    private const float ThrowSpeed = 9f;       // flick faster than this (pixels per frame) and the ball is thrown

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastTickMs;

    private readonly Puffs _puffs = new();
    private readonly SnowField _snow;
    private readonly Splats _splats = new();
    private readonly WindowTracker _windows = new();
    private readonly List<Snowman> _snowmen = new();
    private readonly List<SnowBall> _balls = new();
    private MouseHook? _hook;

    private LayeredCanvas? _canvas;
    private Rectangle _virtualScreen;
    private Screen[] _screens = Array.Empty<Screen>();
    private float _scale = 1f;

    private bool _playMode;
    private float _tint;             // fades the play-mode frost in and out (0..1)
    private bool _hotkeyRegistered;
    private int _framesSinceTopmost;

    // The pointer, and what the left button is doing.
    private PointF _cursor, _prevCursor;
    private bool _leftHeld;          // we took this press, so its release is ours too
    private bool _rightHeld;
    private SnowBall? _held;
    private PointF _velocity;        // smoothed pointer speed while carrying a ball, pixels per frame
    private double _lastLeftDownMs = -1000;
    private PointF _lastLeftDownAt;

    // Tray icon and menu.
    private NotifyIcon _tray = null!;
    private Icon _trayIcon = null!;
    private ToolStripMenuItem _playItem = null!;
    private readonly Dictionary<SnowAmount, ToolStripMenuItem> _amountItems = new();
    private Font _hintFont = null!;

    public OverlayForm()
    {
        _snow = new SnowField(_puffs);

        Text = "Snowfall";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;

        BuildTray();
        _timer.Tick += (_, _) => Tick();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    // ---- window setup ------------------------------------------------------------------------

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW
                        | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnPaintBackground(PaintEventArgs e) { /* everything is drawn by Tick() */ }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _hotkeyRegistered = Native.RegisterHotKey(Handle, HotkeyId,
            Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, (uint)Keys.S);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (_hotkeyRegistered) Native.UnregisterHotKey(Handle, HotkeyId);
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
        {
            SetPlayMode(!_playMode);
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _scale = Math.Max(1f, DeviceDpi / 96f);
        _hintFont = new Font("Segoe UI", 11f * _scale, FontStyle.Regular, GraphicsUnit.Point);

        RebuildForScreens();
        _cursor = _prevCursor = ToLocal(Cursor.Position);

        _hook = new MouseHook { OnButton = OnMouseButton };

        _lastTickMs = _clock.Elapsed.TotalMilliseconds;
        _timer.Start();

        _tray.ShowBalloonTip(9000, "It's snowing",
            _hook.Installed
                ? "Snow piles up on your windows. Move the pointer through it to push it off, press and drag on it to roll a "
                  + "snowball, and flick to throw. Right-click the snowflake icon to exit."
                : "Snow piles up on your windows, but Windows didn't let Snowfall watch the mouse, so you can push snow "
                  + "around but not grab it. Right-click the snowflake icon to exit.",
            ToolTipIcon.None);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (IsHandleCreated) BeginInvoke(RebuildForScreens);
    }

    /// <summary>Covers every monitor and works out where the ground is (the top of each taskbar).</summary>
    private void RebuildForScreens()
    {
        _virtualScreen = SystemInformation.VirtualScreen;
        _screens = Screen.AllScreens;

        _canvas?.Dispose();
        _canvas = new LayeredCanvas(_virtualScreen.Width, _virtualScreen.Height);
        Bounds = _virtualScreen;

        _snow.Resize(_canvas.Width, _canvas.Height, GroundAt, _scale);
        foreach (var sm in _snowmen)
        {
            sm.X = Math.Clamp(sm.X, 0f, _canvas.Width);
            sm.OnGround = false;
            sm.Host = null;
        }
    }

    /// <summary>The y position (in window coordinates) of the taskbar top, or screen bottom, at this x.</summary>
    private float GroundAt(float x)
    {
        float sx = x + _virtualScreen.Left;
        int best = int.MinValue;
        foreach (var s in _screens)
            if (sx >= s.Bounds.Left && sx < s.Bounds.Right)
                best = Math.Max(best, s.WorkingArea.Bottom);
        if (best == int.MinValue) best = _virtualScreen.Bottom;
        return best - _virtualScreen.Top;
    }

    private PointF ToLocal(Point screen) => new(screen.X - _virtualScreen.Left, screen.Y - _virtualScreen.Top);

    // ---- modes ---------------------------------------------------------------------------

    /// <summary>Play mode: a press anywhere on screen (not just on snow) makes a snowball.</summary>
    private void SetPlayMode(bool on)
    {
        _playMode = on;
        _playItem.Checked = on;
    }

    // ---- the mouse ----------------------------------------------------------------------------

    private bool IsOnSnowman(PointF p) => _snowmen.Exists(s => s.HitTest(p));
    private bool IsOnBall(PointF p) => _balls.Exists(b => !b.Thrown && b.HitTest(p));

    /// <summary>
    /// Called for every mouse press and release anywhere on screen. Returns true for the ones that
    /// land on snow, so they don't also click whatever is underneath.
    /// </summary>
    private bool OnMouseButton(MouseButtons button, bool down, Point screenPoint)
    {
        if (_canvas == null) return false;
        var p = ToLocal(screenPoint);
        double now = _clock.Elapsed.TotalMilliseconds;

        if (button == MouseButtons.Left)
        {
            if (!down)
            {
                if (!_leftHeld) return false;
                _leftHeld = false;
                ReleaseHeldBall();
                return true;
            }

            // Double-click a snowman or a ball: smash it.
            bool dbl = now - _lastLeftDownMs < 380 && Dist(p, _lastLeftDownAt) < 8f * _scale;
            _lastLeftDownMs = now;
            _lastLeftDownAt = p;
            if (dbl && (IsOnSnowman(p) || IsOnBall(p)))
            {
                Smash(p, new PointF(0, -2f * _scale));
                _leftHeld = true; // keep the release too
                return true;
            }

            if (TryPickUp(p) || TryScoop(p))
            {
                _leftHeld = true;
                _cursor = _prevCursor = p;
                _velocity = PointF.Empty;
                return true;
            }
            return false;
        }

        if (button == MouseButtons.Right)
        {
            if (!down)
            {
                if (!_rightHeld) return false;
                _rightHeld = false;
                return true;
            }
            if (IsOnSnowman(p) || IsOnBall(p))
            {
                Smash(p, new PointF(0, -2f * _scale));
                _rightHeld = true;
                return true;
            }
        }
        return false;
    }

    /// <summary>Press on a lying snowball to pick it up, or on a snowman to lift its top ball off.</summary>
    private bool TryPickUp(PointF p)
    {
        int ball = _balls.FindLastIndex(b => !b.Thrown && b.HitTest(p));
        if (ball >= 0)
        {
            _held = _balls[ball];
            _balls.RemoveAt(ball);
            _held.Vx = _held.Vy = 0f;
            return true;
        }

        int i = _snowmen.FindLastIndex(s => s.HitTest(p));
        if (i < 0) return false;
        var sm = _snowmen[i];
        var (cx, cy, _) = sm.Head;
        float r = sm.TakeTop();
        if (sm.Count == 0) _snowmen.RemoveAt(i);
        _held = new SnowBall { X = cx, Y = cy, R = r };
        _puffs.Burst(cx, cy + r, 5, _scale);
        return true;
    }

    /// <summary>Press on snow (or anywhere, in play mode) to scoop up a small ball to start rolling.</summary>
    private bool TryScoop(PointF p)
    {
        bool onSnow = _snow.PileDepthAt(p, GrabDepth * _scale) > 0f;
        if (!onSnow && !_playMode) return false;
        if (onSnow) _snow.Scoop(p);
        if (_balls.Count >= MaxBalls) _balls.RemoveAt(0);
        _held = new SnowBall { X = p.X, Y = p.Y, R = 7f * _scale };
        _puffs.Burst(p.X, p.Y, 6, _scale);
        return true;
    }

    /// <summary>The ball you're carrying follows the pointer, and picks up snow wherever it rolls along some.</summary>
    private void CarryBall(float dt)
    {
        if (_held == null) return;
        float dx = _cursor.X - _held.X, dy = _cursor.Y - _held.Y;
        float dist = MathF.Sqrt(dx * dx + dy * dy);

        float area = _snow.Collect(_cursor.X, _cursor.Y + _held.R, _held.R, dist);
        if (area > 0f)
        {
            _held.R = MathF.Min(MaxBallRadius * _scale, MathF.Sqrt(_held.R * _held.R + area / MathF.PI));
            if (Random.Shared.NextDouble() < 0.4) _puffs.Burst(_cursor.X, _cursor.Y + _held.R, 1, _scale);
        }

        _held.Spin += (dx >= 0 ? 1f : -1f) * dist / MathF.Max(1f, _held.R);
        _held.X = _cursor.X;
        _held.Y = _cursor.Y;

        float k = 1f - MathF.Pow(0.5f, dt);
        var v = new PointF(dx / MathF.Max(0.25f, dt), dy / MathF.Max(0.25f, dt));
        _velocity = new PointF(_velocity.X + (v.X - _velocity.X) * k, _velocity.Y + (v.Y - _velocity.Y) * k);
    }

    /// <summary>
    /// Let go gently and the ball drops and stays where it lands (that's how you build a snowman).
    /// Flick it and it's thrown: it flies with your swing and splats on whatever it reaches.
    /// </summary>
    private void ReleaseHeldBall()
    {
        if (_held == null) return;
        float speed = MathF.Sqrt(_velocity.X * _velocity.X + _velocity.Y * _velocity.Y);
        if (speed > ThrowSpeed * _scale)
        {
            float k = MathF.Min(1f, 34f * _scale / speed);
            _held.Vx = _velocity.X * k;
            _held.Vy = _velocity.Y * k;
            _held.Thrown = true;
            _held.FlightTotal = _held.Flight = Math.Clamp(18f + speed / _scale * 0.9f, 22f, 50f);
        }
        else
        {
            _held.Vx = _velocity.X * 0.3f;
            _held.Vy = MathF.Max(0f, _velocity.Y * 0.3f);
        }
        _balls.Add(_held);
        _held = null;
        _velocity = PointF.Empty;
    }

    /// <summary>The pointer passing through snow pushes it. Checked along the whole path since last frame, so fast swipes count too.</summary>
    private void PushSnowAlong(PointF from, PointF to, float dt)
    {
        float dx = to.X - from.X, dy = to.Y - from.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 0.5f) return;
        float vx = dx / MathF.Max(0.25f, dt), vy = dy / MathF.Max(0.25f, dt);
        int steps = Math.Clamp((int)(len / (8f * _scale)) + 1, 1, 40);
        Collector? lastHost = null;
        bool any = false;
        for (int i = 1; i <= steps; i++)
        {
            var p = new PointF(from.X + dx * i / steps, from.Y + dy * i / steps);
            if (_snow.PileDepthAt(p, 0.5f * _scale) <= 0f) continue;
            var host = _snow.PileOwnerAt(p);
            if (any && host == lastHost && i % 2 == 0) continue; // once per ~16 px is enough
            _snow.Push(host, p.X, p.Y, vx, vy);
            lastHost = host;
            any = true;
        }
    }

    // ---- smashing and throwing ------------------------------------------------------------

    /// <summary>Smashes the snowman or ball at <paramref name="p"/> into flying chunks and loose snow.</summary>
    private void Smash(PointF p, PointF push)
    {
        int i = _snowmen.FindLastIndex(s => s.HitTest(p));
        if (i >= 0)
        {
            SmashSnowman(_snowmen[i], push);
            _snowmen.RemoveAt(i);
            return;
        }
        int b = _balls.FindLastIndex(x => !x.Thrown && x.HitTest(p));
        if (b >= 0)
        {
            var ball = _balls[b];
            _puffs.Burst(ball.X, ball.Y, 10, _scale);
            _puffs.Spill(ball.X, ball.Y, 4 + (int)(ball.R / _scale / 6f), _scale, push.X * 0.5f);
            _snow.Deposit(ball.X, ball.Y + ball.R, ball.R * 0.6f);
            _balls.RemoveAt(b);
        }
    }

    private void SmashSnowman(Snowman sm, PointF push)
    {
        foreach (var (cx, cy, r) in sm.Balls())
        {
            _puffs.Burst(cx, cy, 10 + (int)(r / _scale / 3f), _scale);
            _puffs.Spill(cx, cy, 3 + (int)(r / _scale / 6f), _scale, push.X * 0.4f);
            _snow.Deposit(cx, sm.BaseY, r * 0.7f);
        }
        sm.Radii.Clear();
    }

    private void UpdateBalls(float dt)
    {
        for (int i = _balls.Count - 1; i >= 0; i--)
        {
            var b = _balls[i];
            if (b.Thrown) { if (FlyThrown(b, dt)) _balls.RemoveAt(i); continue; }

            float prevBottom = b.Y + b.R;
            b.Vy += 0.55f * _scale * dt;
            b.Vx *= MathF.Pow(0.985f, dt);
            b.X += b.Vx * dt;
            b.Y += b.Vy * dt;
            b.Spin += b.Vx * dt / MathF.Max(1f, b.R);

            if (b.X < b.R) { b.X = b.R; b.Vx = MathF.Abs(b.Vx) * 0.5f; }
            if (b.X > _canvas!.Width - b.R) { b.X = _canvas.Width - b.R; b.Vx = -MathF.Abs(b.Vx) * 0.5f; }

            // Dropped on a snowman: it becomes the next ball up, a size smaller than the one under it.
            // A fourth ball is too much, and the whole snowman collapses.
            bool done = false;
            foreach (var sm in _snowmen)
            {
                if (!sm.OnGround || sm.Count == 0) continue;
                var (hx, hy, hr) = sm.Head;
                if (b.Vy > 0 && MathF.Abs(b.X - hx) < hr * 0.95f && b.Y + b.R >= hy - hr * 0.55f && b.Y < hy)
                {
                    if (sm.Count < Snowman.MaxBalls)
                    {
                        float leftover = sm.AddBall(b.R);
                        _puffs.Burst(hx, hy - hr, 10 + (int)(leftover / _scale), _scale);
                    }
                    else
                    {
                        SmashSnowman(sm, new PointF(0, -2f * _scale));
                        _snow.Deposit(b.X, hy, b.R);
                    }
                    _balls.RemoveAt(i);
                    done = true;
                    break;
                }
            }
            if (done)
            {
                _snowmen.RemoveAll(s => s.Count == 0);
                continue;
            }

            // Landing on a window's snow or the taskbar's: it stays there.
            var (top, host) = _snow.SurfaceBelow(b.X, prevBottom - 1f);
            float rest = top - Snowman.Sink(_snow.DepthAt(host, b.X), _scale);
            if (b.Y + b.R >= rest)
            {
                if (_snowmen.Count >= MaxSnowmen) _snowmen.RemoveAt(0);
                var sm = new Snowman { X = b.X, BaseY = rest, OnGround = true, Host = host };
                if (host != null) sm.HostOffsetX = b.X - host.Rect.Left;
                sm.Radii.Add(b.R);
                _snowmen.Add(sm);
                _puffs.Burst(b.X, rest, 12, _scale);
                _balls.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// A thrown snowball arcs with your swing and shrinks a little, as if flying into the screen.
    /// It smashes any snowman in its way, bursts into a pile it drops onto, and at the end of its
    /// flight it splats on whatever window is there. Returns true once it's gone.
    /// </summary>
    private bool FlyThrown(SnowBall b, float dt)
    {
        float prevBottom = b.Y + b.Shown;
        b.Vy += 0.3f * _scale * dt;
        b.X += b.Vx * dt;
        b.Y += b.Vy * dt;
        b.Spin += b.Vx * dt / MathF.Max(1f, b.R);
        b.Flight -= dt;
        float r = b.Shown;
        var at = new PointF(b.X, b.Y);

        // Hit a snowman: smash it.
        foreach (var sm in _snowmen)
        {
            foreach (var (cx, cy, rr) in sm.Balls())
            {
                float dx = cx - b.X, dy = cy - b.Y;
                if (dx * dx + dy * dy > (rr + r * 0.8f) * (rr + r * 0.8f)) continue;
                SmashSnowman(sm, new PointF(b.Vx, b.Vy));
                _snowmen.RemoveAll(s => s.Count == 0);
                _puffs.Burst(b.X, b.Y, 10, _scale);
                return true;
            }
        }

        // Came down onto snow: it bursts and adds to the pile.
        if (b.Vy > 0f)
        {
            var (top, host) = _snow.SurfaceBelow(b.X, prevBottom - 1f);
            float surface = top - _snow.DepthAt(host, b.X);
            if (b.Y + r >= surface && prevBottom <= surface + 2f * _scale)
            {
                _puffs.Burst(b.X, surface, 14, _scale);
                _snow.Deposit(b.X, top, r);
                return true;
            }
        }

        // Off the screen, or the end of its flight: splat on whatever is there.
        bool offScreen = b.X < -r || b.X > _canvas!.Width + r || b.Y > _canvas.Height + r;
        if (offScreen) return true;
        if (b.Flight <= 0f)
        {
            _splats.Add(b.X, b.Y, r, WindowAt(at));
            _puffs.Burst(b.X, b.Y, 12, _scale);
            _puffs.Spill(b.X, b.Y, 3, _scale, b.Vx * 0.1f);
            return true;
        }
        return false;
    }

    /// <summary>The frontmost app window under a point, if any.</summary>
    private Collector? WindowAt(PointF p)
    {
        foreach (var c in _windows.ZOrder)
            if (c.Contains(p.X, p.Y)) return c;
        return null;
    }

    private static float Dist(PointF a, PointF b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    // ---- the frame loop ------------------------------------------------------------------

    private void Tick()
    {
        if (_canvas == null) return;

        double now = _clock.Elapsed.TotalMilliseconds;
        float dt = (float)((now - _lastTickMs) / (1000.0 / 60.0)); // 1.0 = one frame at 60 fps
        _lastTickMs = now;
        dt = Math.Clamp(dt, 0.1f, 3f);

        _prevCursor = _cursor;
        _cursor = ToLocal(Cursor.Position);

        _windows.Update(_virtualScreen.Location, _screens, _snow.ColW);
        _snow.Update(dt, _cursor, _windows);
        if (_held != null) CarryBall(dt);
        else PushSnowAlong(_prevCursor, _cursor, dt);
        UpdateBalls(dt);
        foreach (var sm in _snowmen)
        {
            sm.Update(dt, _snow, _scale);
            sm.LookAt(_cursor, _scale);
        }
        _puffs.Update(dt, _scale);
        _splats.Update(dt, _scale);

        float target = _playMode ? 1f : 0f;
        _tint += (target - _tint) * MathF.Min(1f, 0.12f * dt);
        if (!_playMode && _tint < 0.01f) _tint = 0f;

        Render();

        // Other always-on-top windows (like the taskbar) can creep above us; nudge back now and then.
        if (++_framesSinceTopmost > 120)
        {
            _framesSinceTopmost = 0;
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }
    }

    private void Render()
    {
        var canvas = _canvas!;
        var g = canvas.Graphics;
        canvas.Clear();

        if (_tint > 0f)
        {
            int alpha = Math.Clamp((int)(30 * _tint), 0, 255);
            using var frost = new SolidBrush(Color.FromArgb(alpha, 150, 190, 235));
            g.FillRectangle(frost, 0, 0, canvas.Width, canvas.Height);
        }

        _splats.Draw(g, _windows);
        foreach (var sm in _snowmen) sm.Draw(g);
        _snow.DrawPiles(g); // after the snowmen, so they stand in the snow rather than on it
        foreach (var b in _balls) b.Draw(g);
        _held?.Draw(g);
        _snow.DrawFlakes(g);
        _puffs.Draw(g);

        if (_playMode) DrawHint(g);

        canvas.Present(Handle, _virtualScreen.Location);
    }

    private void DrawHint(Graphics g)
    {
        const string text = "Play mode   •   Press anywhere to make a snowball   •   Ctrl+Alt+S to go back";

        var primary = (Screen.PrimaryScreen ?? _screens[0]).Bounds;
        float maxWidth = primary.Width - 60f * _scale;
        var size = g.MeasureString(text, _hintFont, (int)maxWidth);
        float pad = 10f * _scale;
        float x = primary.Left - _virtualScreen.Left + (primary.Width - size.Width) / 2f;
        float y = primary.Top - _virtualScreen.Top + 24f * _scale;
        var box = new RectangleF(x - pad, y - pad, size.Width + pad * 2, size.Height + pad * 2);

        using (var path = RoundedRect(box, 12f * _scale))
        using (var back = new SolidBrush(Color.FromArgb(170, 20, 35, 60)))
            g.FillPath(back, path);
        using var fore = new SolidBrush(Color.White);
        g.DrawString(text, _hintFont, fore, new RectangleF(x, y, size.Width + 1, size.Height + 1));
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2f;
        var p = new GraphicsPath();
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ---- tray icon -----------------------------------------------------------------------

    private void BuildTray()
    {
        var menu = new ContextMenuStrip();

        _playItem = new ToolStripMenuItem("Play mode: grab snow anywhere\tCtrl+Alt+S", null, (_, _) => SetPlayMode(!_playMode));
        menu.Items.Add(_playItem);
        menu.Items.Add(new ToolStripSeparator());

        var amount = new ToolStripMenuItem("How much snow");
        foreach (var a in new[] { SnowAmount.Heavy, SnowAmount.Medium, SnowAmount.Light, SnowAmount.Off })
        {
            var item = new ToolStripMenuItem(a == SnowAmount.Off ? "None" : a.ToString(), null, (_, _) => SetAmount(a));
            _amountItems[a] = item;
            amount.DropDownItems.Add(item);
        }
        _amountItems[SnowAmount.Medium].Checked = true;
        menu.Items.Add(amount);

        menu.Items.Add(new ToolStripMenuItem("Melt all snowmen", null, (_, _) =>
        {
            foreach (var sm in _snowmen)
                foreach (var (cx, cy, _) in sm.Balls()) _puffs.Burst(cx, cy, 8, _scale);
            _snowmen.Clear();
            _balls.Clear();
            _splats.Clear();
        }));
        menu.Items.Add(new ToolStripMenuItem("Clear all the snow", null, (_, _) => _snow.ClearAll()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => Close()));

        _trayIcon = MakeSnowflakeIcon();
        _tray = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "Snowfall",
            ContextMenuStrip = menu,
            Visible = true,
        };
    }

    private void SetAmount(SnowAmount amount)
    {
        _snow.SetAmount(amount);
        foreach (var (a, item) in _amountItems) item.Checked = a == amount;
    }

    private static Icon MakeSnowflakeIcon()
    {
        using var bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var outline = new Pen(Color.FromArgb(255, 30, 70, 120), 5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var flake = new Pen(Color.FromArgb(255, 200, 235, 255), 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            foreach (var pen in new[] { outline, flake })
            {
                for (int i = 0; i < 6; i++)
                {
                    float a = i * MathF.PI / 3f - MathF.PI / 2f;
                    float ex = 16 + MathF.Cos(a) * 13, ey = 16 + MathF.Sin(a) * 13;
                    g.DrawLine(pen, 16, 16, ex, ey);
                    float bx = 16 + MathF.Cos(a) * 8, by = 16 + MathF.Sin(a) * 8;
                    g.DrawLine(pen, bx, by, bx + MathF.Cos(a - 0.9f) * 4.5f, by + MathF.Sin(a - 0.9f) * 4.5f);
                    g.DrawLine(pen, bx, by, bx + MathF.Cos(a + 0.9f) * 4.5f, by + MathF.Sin(a + 0.9f) * 4.5f);
                }
            }
        }
        IntPtr h = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(h).Clone();
        Native.DestroyIcon(h);
        return icon;
    }

    // ---- shutdown --------------------------------------------------------------------------

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hook?.Dispose();
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _timer.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _trayIcon.Dispose();
            _hintFont?.Dispose();
            _canvas?.Dispose();
        }
        base.Dispose(disposing);
    }
}
