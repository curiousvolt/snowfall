using System.Drawing.Drawing2D;

namespace Snowfall;

/// <summary>A snowball you are rolling, or one that is falling after you let go.</summary>
internal sealed class SnowBall
{
    public float X, Y, R, Vx, Vy, Spin;
    public bool Thrown;        // flicked hard: it flies "into" the screen and splats on whatever is there
    public float Flight;       // frames of flight left, for a thrown ball
    public float FlightTotal;

    /// <summary>How big it looks: a thrown ball shrinks a little as it flies away from you.</summary>
    public float Shown => Thrown && FlightTotal > 0f ? R * (0.62f + 0.38f * MathF.Max(0f, Flight / FlightTotal)) : R;

    public bool HitTest(PointF p) => (p.X - X) * (p.X - X) + (p.Y - Y) * (p.Y - Y) <= R * R;

    public void Draw(Graphics g) => Art.Ball(g, X, Y, Shown, Spin);
}

/// <summary>
/// A stack of snowballs standing in the snow on a window or on the ground. It stays where you
/// built it, and rides along if you move the window it stands on.
///
/// One ball is just a snowball. Two balls make a snowman with black eyes that follow your pointer,
/// a carrot nose and stick arms. A third ball adds a scarf around its neck. Each ball is always
/// smaller than the one below it, and a fourth ball makes the whole thing collapse.
/// </summary>
internal sealed class Snowman
{
    public const int MaxBalls = 3;
    public const float SizeStep = 0.72f; // a ball can be at most this big compared with the one under it

    public float X;          // centre line
    public float BaseY;      // where the bottom ball rests
    public float Vy;
    public bool OnGround;
    public Collector? Host;  // the window it stands on, if any
    public float HostOffsetX;
    public readonly List<float> Radii = new(); // bottom ball first

    private float _facing = 1f;
    private PointF _look;

    public int Count => Radii.Count;

    /// <summary>Ball centres and sizes, bottom first.</summary>
    public List<(float Cx, float Cy, float R)> Balls()
    {
        var list = new List<(float, float, float)>(Radii.Count);
        float cy = 0f, prevR = 0f;
        for (int i = 0; i < Radii.Count; i++)
        {
            float r = Radii[i];
            cy = i == 0 ? BaseY - r * 0.85f : cy - prevR * 0.82f - r * 0.82f;
            list.Add((X, cy, r));
            prevR = r;
        }
        return list;
    }

    public (float Cx, float Cy, float R) Head => Balls()[^1];

    public bool HitTest(PointF p)
    {
        foreach (var (cx, cy, r) in Balls())
            if ((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy) <= r * r) return true;
        return false;
    }

    /// <summary>Takes the top ball off (to carry it somewhere else) and returns its size.</summary>
    public float TakeTop()
    {
        float r = Radii[^1];
        Radii.RemoveAt(Radii.Count - 1);
        return r;
    }

    /// <summary>Adds a ball on top, shrunk if needed so it's smaller than the one below.</summary>
    public float AddBall(float r)
    {
        float fit = Radii.Count == 0 ? r : MathF.Min(r, Radii[^1] * SizeStep);
        Radii.Add(fit);
        return r - fit; // snow left over, if the ball had to shrink
    }

    /// <summary>Stands still on its window (moving with it), or falls until it lands on something.</summary>
    public void Update(float dt, SnowField field, float scale)
    {
        if (Host != null)
        {
            float newX = Host.Rect.Left + HostOffsetX;
            if (Host.Alive && Host.Collects && newX >= Host.Rect.Left && newX < Host.Rect.Right)
            {
                X = newX;
                BaseY = Host.Rect.Top - Sink(field.DepthAt(Host, X), scale); // stands in the snow
                OnGround = true;
                return;
            }
            // Its window closed, was minimized, or slid out from under it.
            Host = null;
            OnGround = false;
            Vy = 0f;
        }

        var (top, host) = field.SurfaceBelow(X, BaseY - 40f * scale);
        float rest = top - Sink(field.DepthAt(host, X), scale);
        if (OnGround)
        {
            if (rest > BaseY + 1f) OnGround = false; // nothing under it any more
            else { BaseY = rest; return; }
        }

        Vy += 0.55f * scale * dt;
        BaseY += Vy * dt;
        if (BaseY >= rest)
        {
            BaseY = rest;
            Vy = 0f;
            OnGround = true;
            Host = host;
            if (host != null) HostOffsetX = X - host.Rect.Left;
        }
    }

    /// <summary>Stands on top of the snow, pressed in a few pixels.</summary>
    public static float Sink(float depth, float scale) => depth - MathF.Min(depth * 0.5f, 5f * scale);

    public void LookAt(PointF target, float scale)
    {
        if (Radii.Count == 0) return;
        var head = Head;
        float dx = target.X - head.Cx, dy = target.Y - head.Cy;
        if (MathF.Abs(dx) > 6f * scale) _facing = dx > 0 ? 1f : -1f;
        float d = MathF.Max(1f, MathF.Sqrt(dx * dx + dy * dy));
        float reach = MathF.Min(1f, d / (40f * scale));
        _look = new PointF(dx / d * reach, dy / d * reach);
    }

    public void Draw(Graphics g)
    {
        if (Radii.Count == 0) return;
        var balls = Balls();
        bool dressed = Radii.Count >= 2;

        if (dressed) Art.Arms(g, balls[^2], balls[^1], _facing);
        foreach (var (cx, cy, r) in balls) Art.Ball(g, cx, cy, r, 0f);
        if (Radii.Count >= 3) Art.Scarf(g, balls[^1], _facing);
        if (dressed) Art.Face(g, balls[^1], _facing, _look);
    }
}

/// <summary>All the drawing for snowballs and snowmen: soft white balls, coal eyes, a carrot, sticks, a scarf.</summary>
internal static class Art
{
    private static readonly Color Coal = Color.FromArgb(255, 30, 30, 30);
    private static readonly Color Carrot = Color.FromArgb(255, 232, 120, 66);
    private static readonly Color Stick = Color.FromArgb(255, 45, 42, 40);
    private static readonly Color ScarfColor = Color.FromArgb(255, 224, 106, 72);
    private static readonly Color ScarfDark = Color.FromArgb(255, 190, 82, 54);
    private static readonly Color BallLight = Color.FromArgb(255, 250, 250, 248);
    private static readonly Color BallShade = Color.FromArgb(255, 214, 215, 219);

    public static void Ball(Graphics g, float cx, float cy, float r, float spin)
    {
        if (r < 0.5f) return;
        var rect = new RectangleF(cx - r, cy - r, r * 2f, r * 2f);

        // Light from the top left, soft grey shading toward the bottom right.
        using (var path = new GraphicsPath())
        {
            path.AddEllipse(rect);
            using var fill = new PathGradientBrush(path)
            {
                CenterPoint = new PointF(cx - r * 0.35f, cy - r * 0.4f),
                CenterColor = BallLight,
                SurroundColors = new[] { BallShade },
                FocusScales = new PointF(0.7f, 0.7f),
            };
            g.FillPath(fill, path);
        }

        // Two faint lumps that turn as the ball rolls, so you can see it rolling.
        if (spin != 0f && r > 5f)
        {
            using var lump = new Pen(Color.FromArgb(60, 150, 152, 158), MathF.Max(1f, r / 14f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            float deg = spin * 180f / MathF.PI;
            var inner = RectangleF.Inflate(rect, -r * 0.35f, -r * 0.35f);
            g.DrawArc(lump, inner, deg, 50f);
            g.DrawArc(lump, inner, deg + 180f, 35f);
        }
    }

    /// <summary>Two coal eyes that slide toward the pointer, and a carrot nose pointing the same way.</summary>
    public static void Face(Graphics g, (float Cx, float Cy, float R) head, float facing, PointF look)
    {
        var (cx, cy, r) = head;
        float ox = look.X * r * 0.14f, oy = look.Y * r * 0.12f;

        using (var coal = new SolidBrush(Coal))
        {
            float eyeR = MathF.Max(1.3f, r * 0.11f);
            foreach (float side in new[] { -1f, 1f })
            {
                float ex = cx + side * r * 0.3f + ox, ey = cy - r * 0.18f + oy;
                g.FillEllipse(coal, ex - eyeR, ey - eyeR, eyeR * 2f, eyeR * 2f);
            }
        }

        using var carrot = new SolidBrush(Carrot);
        float nx = cx + ox * 0.8f, ny = cy + r * 0.12f + oy * 0.6f;
        float half = MathF.Max(1.2f, r * 0.11f);
        g.FillPolygon(carrot, new[]
        {
            new PointF(nx, ny - half),
            new PointF(nx, ny + half),
            new PointF(nx + facing * r * 0.55f, ny + half * 0.25f),
        });
        g.FillEllipse(carrot, nx - half, ny - half, half * 2f, half * 2f);
    }

    public static void Scarf(Graphics g, (float Cx, float Cy, float R) head, float facing)
    {
        var (cx, cy, r) = head;
        float y = cy + r * 0.82f;
        float h = MathF.Max(2.5f, r * 0.42f);
        using var main = new SolidBrush(ScarfColor);
        using var dark = new SolidBrush(ScarfDark);

        // The loose end hangs down on the side away from where it's looking.
        float tailX = cx - facing * r * 0.45f;
        g.FillPolygon(dark, new[]
        {
            new PointF(tailX - r * 0.16f, y),
            new PointF(tailX + r * 0.16f, y),
            new PointF(tailX + r * 0.2f - facing * r * 0.06f, y + r * 1.0f),
            new PointF(tailX - r * 0.14f - facing * r * 0.06f, y + r * 0.96f),
        });
        using var path = new GraphicsPath();
        path.AddEllipse(cx - r * 0.95f, y - h / 2f, r * 1.9f, h);
        g.FillPath(main, path);
    }

    /// <summary>Thin stick arms reaching out sideways from just under the head, with little twig fingers.</summary>
    public static void Arms(Graphics g, (float Cx, float Cy, float R) body, (float Cx, float Cy, float R) head, float facing)
    {
        var (cx, cy, r) = body;
        float hr = head.R;
        using var pen = new Pen(Stick, MathF.Max(2f, hr * 0.15f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        float shoulderY = cy - r * 0.55f;
        foreach (float side in new[] { -1f, 1f })
        {
            float raise = side == facing ? 0.55f : 0.3f; // the arm toward the pointer waves a bit higher
            var shoulder = new PointF(cx + side * r * 0.7f, shoulderY);
            var hand = new PointF(cx + side * (r * 0.7f + hr * 1.15f), shoulderY - hr * raise);
            g.DrawLine(pen, shoulder, hand);
            g.DrawLine(pen, hand, new PointF(hand.X + side * hr * 0.25f, hand.Y - hr * 0.25f));
            g.DrawLine(pen, hand, new PointF(hand.X + side * hr * 0.3f, hand.Y + hr * 0.05f));
        }
    }
}
