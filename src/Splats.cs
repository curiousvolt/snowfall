using System.Drawing.Drawing2D;

namespace Snowfall;

/// <summary>
/// Where a thrown snowball hit: a white splat stuck to that window (it moves with the window),
/// sliding down a little and melting away after a few seconds.
/// </summary>
internal sealed class Splats
{
    private sealed class Splat
    {
        public Collector? Host;   // the window it stuck to, or null for the desktop
        public float X, Y;        // relative to the window's top-left, or to the screen
        public float R, Slide, Life = 1f;
        public uint Seed;
    }

    private readonly List<Splat> _items = new();
    private readonly Random _rng = new();

    public void Add(float x, float y, float r, Collector? host)
    {
        if (_items.Count > 60) _items.RemoveAt(0);
        _items.Add(new Splat
        {
            Host = host,
            X = host == null ? x : x - host.Rect.Left,
            Y = host == null ? y : y - host.Rect.Top,
            R = r,
            Seed = (uint)_rng.Next(),
        });
    }

    public void Update(float dt, float scale)
    {
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            var s = _items[i];
            if (s.Host != null && !s.Host.Alive) { _items.RemoveAt(i); continue; }
            s.Life -= 0.0025f * dt;                                  // about 7 seconds
            s.Slide += 0.035f * scale * dt * MathF.Min(1f, s.Life * 2f); // slips down as it melts
            if (s.Life <= 0f) _items.RemoveAt(i);
        }
    }

    public void Draw(Graphics g, WindowTracker windows)
    {
        if (_items.Count == 0) return;
        var z = windows.ZOrder;
        foreach (var s in _items)
        {
            float x = s.X, y = s.Y + s.Slide;
            if (s.Host != null)
            {
                x += s.Host.Rect.Left;
                y += s.Host.Rect.Top;
                int zi = z.IndexOf(s.Host);
                if (zi < 0 || !windows.IsVisible(zi, x, y)) continue; // hidden behind another window
            }
            Draw(g, s, x, y);
        }
    }

    private static void Draw(Graphics g, Splat s, float x, float y)
    {
        float a = MathF.Min(1f, s.Life * 1.6f);
        int alpha = (int)(235 * a);
        using var white = new SolidBrush(Color.FromArgb(alpha, 246, 246, 244));
        using var grey = new SolidBrush(Color.FromArgb((int)(alpha * 0.55f), 190, 192, 198));
        float r = s.R;

        // The streak it leaves as it slides.
        if (s.Slide > 1f)
            g.FillRectangle(grey, x - r * 0.25f, y - s.Slide, r * 0.5f, s.Slide);

        // A lumpy blob with bits sprayed around it, a little different every time.
        uint h = s.Seed;
        using var blob = new GraphicsPath();
        var pts = new PointF[10];
        for (int i = 0; i < pts.Length; i++)
        {
            h = h * 1664525u + 1013904223u;
            float ang = i * MathF.PI * 2f / pts.Length;
            float rr = r * (0.75f + ((h >> 8) & 0xFF) / 255f * 0.5f);
            pts[i] = new PointF(x + MathF.Cos(ang) * rr, y + MathF.Sin(ang) * rr * 0.85f);
        }
        blob.AddClosedCurve(pts, 0.6f);
        g.FillPath(grey, blob);
        using (var m = new Matrix())
        {
            m.Translate(-x, -y, MatrixOrder.Append);
            m.Scale(0.9f, 0.88f, MatrixOrder.Append);
            m.Translate(x - r * 0.05f, y - r * 0.06f, MatrixOrder.Append);
            blob.Transform(m);
        }
        g.FillPath(white, blob);

        for (int i = 0; i < 7; i++)
        {
            h = h * 1664525u + 1013904223u;
            float ang = ((h >> 8) & 0xFFFF) / 65535f * MathF.PI * 2f;
            float dist = r * (1.2f + ((h >> 24) & 0xFF) / 255f * 0.9f);
            float d = r * (0.12f + (h & 0xF) / 15f * 0.16f);
            g.FillEllipse(white, x + MathF.Cos(ang) * dist - d, y + MathF.Sin(ang) * dist - d, d * 2f, d * 2f);
        }
    }

    public void Clear() => _items.Clear();
}
