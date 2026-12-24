using System.Drawing.Drawing2D;

namespace Snowfall;

internal enum SnowAmount { Off, Light, Medium, Heavy }

/// <summary>
/// The falling flakes, and the soft ledge of snow that builds up where they land: along the top
/// of every open window and above the taskbar. When a spot is full, extra snow slides to the right
/// and finally spills off the window's right edge.
/// </summary>
internal sealed class SnowField
{
    private struct Flake
    {
        public float X, Y, Size, Speed, Phase, PhaseSpeed, Sway;
        public int Alpha;
    }

    private const float ColumnWidth = 4f;     // ledge resolution, in 96-dpi pixels
    private const float MaxWindowPile = 72f;  // the tallest a mound on a window can get, in 96-dpi pixels
    private const float MaxGroundPile = 18f;  // the bank above the taskbar
    private const float Repose = 1.5f;        // steepest a snow slope can stand (height change per pixel across)

    private static readonly Color SnowWhite = Color.FromArgb(255, 244, 244, 242);
    private static readonly Color SnowShade = Color.FromArgb(255, 196, 197, 201);

    private readonly Random _rng = new();
    private readonly Puffs _puffs;
    private WindowTracker _windows = null!;
    private Flake[] _flakes = Array.Empty<Flake>();
    private float[] _groundBase = Array.Empty<float>();   // taskbar top per column
    private float[] _groundPile = Array.Empty<float>();
    private float[] _groundShown = Array.Empty<float>();
    private float[] _blurA = Array.Empty<float>(), _blurB = Array.Empty<float>();
    private int[] _firstOwner = Array.Empty<int>();        // per column: which window a falling flake hits first (-1 = ground)
    private int _width, _height;
    private float _scale = 1f, _time;

    public float ColW { get; private set; } = ColumnWidth;
    public SnowAmount Amount { get; private set; } = SnowAmount.Medium;

    public SnowField(Puffs puffs) => _puffs = puffs;

    public void Resize(int width, int height, Func<float, float> groundAt, float scale)
    {
        _width = width;
        _height = height;
        _scale = scale;
        ColW = ColumnWidth * scale;

        int columns = (int)Math.Ceiling(width / ColW) + 1;
        _groundBase = new float[columns];
        _groundPile = new float[columns];
        _groundShown = new float[columns];
        _firstOwner = new int[columns];
        for (int i = 0; i < columns; i++)
            _groundBase[i] = groundAt(i * ColW + ColW / 2);

        SetAmount(Amount, scatter: true);
    }

    public void SetAmount(SnowAmount amount, bool scatter = false)
    {
        Amount = amount;
        float pixelsPerFlake = amount switch
        {
            SnowAmount.Light => 26000f,
            SnowAmount.Medium => 12000f,
            SnowAmount.Heavy => 5000f,
            _ => 0f,
        };
        int count = pixelsPerFlake <= 0 ? 0 : (int)(_width * (float)_height / (pixelsPerFlake * _scale * _scale));
        count = Math.Clamp(count, 0, 3000);

        var old = _flakes;
        _flakes = new Flake[count];
        for (int i = 0; i < count; i++)
        {
            if (!scatter && i < old.Length) _flakes[i] = old[i];
            else Respawn(ref _flakes[i], fromTop: !scatter);
        }
    }

    public void ClearAll()
    {
        Array.Clear(_groundPile);
        foreach (var c in _windows.ZOrder) Array.Clear(c.Pile);
    }

    private float FallRate => Amount switch
    {
        SnowAmount.Light => 0.5f,
        SnowAmount.Medium => 1f,
        SnowAmount.Heavy => 2f,
        _ => 0f,
    };

    private int ColumnOf(float x) => Math.Clamp((int)(x / ColW), 0, _groundBase.Length - 1);

    private int PileIndex(Collector c, float x)
    {
        int k = (int)((x - c.Rect.Left) / ColW);
        return k >= 0 && k < c.Pile.Length ? k : -1;
    }

    // ---- surfaces -------------------------------------------------------------------------

    /// <summary>
    /// The first thing something falling straight down from <paramref name="fromY"/> would land on:
    /// the top of a window (if that spot isn't hidden behind another window), or the ground.
    /// </summary>
    public (float Top, Collector? Host) SurfaceBelow(float x, float fromY)
    {
        float best = _groundBase.Length == 0 ? _height : _groundBase[ColumnOf(x)];
        Collector? host = null;
        var z = _windows.ZOrder;
        for (int i = 0; i < z.Count; i++)
        {
            var c = z[i];
            if (!c.Collects || x < c.Rect.Left || x >= c.Rect.Right) continue;
            float top = c.Rect.Top;
            if (top < fromY || top >= best) continue;
            if (!_windows.IsVisible(i, x, top)) continue;
            best = top;
            host = c;
        }
        return (best, host);
    }

    /// <summary>How deep the snow is on this surface at this x.</summary>
    public float DepthAt(Collector? host, float x)
    {
        // Uses the smoothed surface, so snowmen ride the same soft line that's drawn.
        if (host == null) return _groundShown.Length == 0 ? 0f : _groundShown[ColumnOf(x)];
        int k = PileIndex(host, x);
        return k < 0 || k >= host.Shown.Length ? 0f : host.Shown[k];
    }

    /// <summary>If <paramref name="p"/> is on snow at least <paramref name="minDepth"/> deep, how deep it is there.</summary>
    public float PileDepthAt(PointF p, float minDepth)
    {
        var (top, host) = SurfaceBelow(p.X, p.Y - MaxWindowPile * _scale - 4f * _scale);
        float depth = DepthAt(host, p.X);
        if (depth < minDepth) return 0f;
        return p.Y >= top - depth - 2f * _scale && p.Y <= top + 1f ? depth : 0f;
    }

    /// <summary>The surface whose snow is under <paramref name="p"/>: a window, or null for the taskbar bank.</summary>
    public Collector? PileOwnerAt(PointF p) => SurfaceBelow(p.X, p.Y - MaxWindowPile * _scale - 4f * _scale).Host;

    private (float[] Arr, float Origin, float Right, float Top, float Max) SurfaceOf(Collector? host, float x)
    {
        if (host == null)
            return (_groundPile, 0f, _width, _groundBase.Length == 0 ? _height : _groundBase[ColumnOf(x)], MaxGroundPile * _scale);
        return (host.Pile, host.Rect.Left, host.Rect.Right, host.Rect.Top, MaxWindowPile * _scale);
    }

    /// <summary>
    /// Your pointer moving through snow pushes it, like a hand: the snow above the pointer's height
    /// gets shoved along in the direction you're moving and heaps up in front. Push it past the end
    /// of a window and it falls off. Move fast and some of it flies up as powder. Move straight
    /// down into it and it parts to both sides.
    /// </summary>
    public void Push(Collector? host, float x, float y, float vx, float vy)
    {
        if (host != null && (!host.Alive || !host.Collects)) return;
        var (arr, origin, right, top, max) = SurfaceOf(host, x);
        int n = arr.Length;
        if (n == 0) return;

        float s = _scale;
        float speed = MathF.Abs(vx);
        bool sideways = speed >= MathF.Abs(vy) * 0.6f && speed > 0.6f * s;
        bool down = !sideways && vy > 0.8f * s;
        if (!sideways && !down) return; // a hand resting in the snow doesn't move it

        float handHeight = MathF.Max(0f, top - y); // how high above the window edge the pointer is
        float brush = 11f * s;
        int k0 = Math.Max(0, (int)((x - brush - origin) / ColW));
        int k1 = Math.Min(n - 1, (int)((x + brush - origin) / ColW));
        if (k0 > k1) return;

        float strength = sideways ? MathF.Min(1f, speed / (6f * s)) : MathF.Min(1f, vy / (6f * s));
        float moved = 0f;
        for (int k = k0; k <= k1; k++)
        {
            float cx = origin + (k + 0.5f) * ColW;
            float w = 1f - MathF.Min(1f, MathF.Abs(cx - x) / brush);
            float above = arr[k] - handHeight;
            if (above <= 0f) continue;
            float take = above * strength * (0.35f + 0.65f * w);
            arr[k] -= take;
            moved += take;
        }
        if (moved <= 0.01f) return;

        // A fast swipe throws some of it into the air.
        if (speed > 16f * s)
        {
            float flung = moved * 0.5f;
            moved -= flung;
            _puffs.Burst(x, top - handHeight - 2f * s, Math.Min(4, 1 + (int)(flung / (6f * s))), s);
        }

        if (sideways)
        {
            int dir = vx > 0 ? 1 : -1;
            PileAhead(arr, dir > 0 ? k1 + 1 : k0 - 1, dir, moved, max * 0.8f, dir > 0 ? right : origin, top);
        }
        else
        {
            PileAhead(arr, k1 + 1, 1, moved * 0.5f, max * 0.8f, right, top);
            PileAhead(arr, k0 - 1, -1, moved * 0.5f, max * 0.8f, origin, top);
        }
    }

    /// <summary>Puts snow down starting at column <paramref name="start"/> and spreading in <paramref name="dir"/>; whatever doesn't fit falls off that end.</summary>
    private void PileAhead(float[] arr, int start, int dir, float amount, float cap, float edgeX, float top)
    {
        int n = arr.Length;
        ReadOnlySpan<float> share = stackalloc float[] { 0.35f, 0.3f, 0.2f, 0.15f };
        float left = amount;
        int k = start;
        for (int d = 0; d < share.Length && k >= 0 && k < n; d++, k += dir)
        {
            float put = MathF.Min(amount * share[d], MathF.Max(0f, cap - arr[k]));
            arr[k] += put;
            left -= put;
        }
        for (; k >= 0 && k < n && left > 0.01f; k += dir)
        {
            float put = MathF.Min(left, MathF.Max(0f, cap - arr[k]));
            arr[k] += put;
            left -= put;
        }
        if (left > 0.01f) SpillOff(edgeX, top, left, dir);
    }

    /// <summary>
    /// A snowball rolled along snow picks it up: the snow under the ball goes into the ball.
    /// Returns how much area of snow was gathered (in square pixels).
    /// </summary>
    public float Collect(float x, float ballBottom, float radius, float distanceRolled)
    {
        if (distanceRolled <= 0f) return 0f;
        var (top, host) = SurfaceBelow(x, ballBottom - MaxWindowPile * _scale - radius);
        var (arr, origin, _, _, _) = SurfaceOf(host, x);
        int n = arr.Length;
        if (n == 0) return 0f;

        float reach = radius * 0.8f;
        int k0 = Math.Max(0, (int)((x - reach - origin) / ColW));
        int k1 = Math.Min(n - 1, (int)((x + reach - origin) / ColW));
        float pickUp = MathF.Min(1f, distanceRolled / MathF.Max(4f, radius * 0.6f));
        float area = 0f;
        for (int k = k0; k <= k1; k++)
        {
            float surface = top - arr[k];
            if (ballBottom < surface - 2f * _scale) continue; // the ball isn't touching the snow here
            float take = arr[k] * pickUp * 0.6f;
            arr[k] -= take;
            area += take * ColW;
        }
        return area;
    }

    private void SpillOff(float x, float top, float amount, int dir = 1)
    {
        int clumps = Math.Clamp((int)(amount / (2.5f * _scale)), 1, 30);
        for (int i = 0; i < clumps; i++)
            _puffs.Spill(x - dir * 2f * _scale, top - 1f - (float)_rng.NextDouble() * 6f * _scale, 1, _scale,
                dir * (0.6f + (float)_rng.NextDouble() * 1.4f) * _scale);
    }

    /// <summary>Scoops up snow around <paramref name="p"/> (when you start rolling a snowball there).</summary>
    public void Scoop(PointF p)
    {
        var (_, host) = SurfaceBelow(p.X, p.Y - MaxWindowPile * _scale - 4f * _scale);
        float[] arr;
        int k;
        if (host == null) { arr = _groundPile; k = ColumnOf(p.X); }
        else { arr = host.Pile; k = PileIndex(host, p.X); }
        if (k < 0) return;
        for (int d = -5; d <= 5; d++)
            if (k + d >= 0 && k + d < arr.Length) arr[k + d] *= 0.3f + 0.07f * Math.Abs(d);
    }

    /// <summary>A tossed snowball or a fallen-over snowman adds its snow to the ledge underneath.</summary>
    public void Deposit(float x, float y, float radius)
    {
        var (_, host) = SurfaceBelow(x, y - 2f * _scale);
        float[] arr;
        int k;
        if (host == null) { arr = _groundPile; k = ColumnOf(x); }
        else { arr = host.Pile; k = PileIndex(host, x); }
        if (k < 0) return;
        int spread = Math.Max(2, (int)(radius * 1.6f / ColW));
        for (int d = -spread; d <= spread; d++)
        {
            int i = k + d;
            if (i < 0 || i >= arr.Length) continue;
            float t = d / (float)spread;
            arr[i] += radius * 0.3f * MathF.Exp(-3f * t * t); // overflow is handled in Settle
        }
    }

    // ---- simulation -----------------------------------------------------------------------

    public void Update(float dt, PointF cursor, WindowTracker windows)
    {
        _windows = windows;
        if (_groundBase.Length == 0) return;
        _time += dt;

        HandleVanishedAndMovedWindows();
        FindFirstSurfaces();

        // A light breeze that changes slowly, so the snow drifts rather than jitters.
        float wind = (MathF.Sin(_time * 0.0025f) * 0.25f + MathF.Sin(_time * 0.0009f + 1f) * 0.2f) * _scale;
        float pushRadius = 60f * _scale;
        var z = _windows.ZOrder;

        for (int i = 0; i < _flakes.Length; i++)
        {
            ref Flake f = ref _flakes[i];
            f.Phase += f.PhaseSpeed * dt;
            f.Y += f.Speed * dt;
            f.X += (wind + MathF.Sin(f.Phase) * f.Sway) * dt;

            // Flakes ease out of the way of the mouse pointer.
            float dx = f.X - cursor.X, dy = f.Y - cursor.Y;
            float d2 = dx * dx + dy * dy;
            if (d2 < pushRadius * pushRadius && d2 > 1f)
            {
                float d = MathF.Sqrt(d2);
                float push = (1f - d / pushRadius) * 1.2f * _scale * dt;
                f.X += dx / d * push;
            }

            if (f.X < -12f) f.X += _width + 24f;
            else if (f.X > _width + 12f) f.X -= _width + 24f;

            int col = ColumnOf(f.X);
            int owner = _firstOwner[col];
            // Each flake that lands adds a pinch of snow right there. Most of the build-up comes from
            // the steady fall below, which is what keeps the surface smooth instead of lumpy.
            float amount = 0.35f * f.Size;
            if (owner >= 0 && owner < z.Count)
            {
                var c = z[owner];
                int k = PileIndex(c, f.X);
                float top = c.Rect.Top - (k >= 0 ? c.Pile[k] : 0f);
                if (f.Y >= top && f.Y < c.Rect.Top + 6f * _scale)
                {
                    // Snow lands right where the flake hits, so the pile rises there. Wind leaves some
                    // spots more sheltered than others, which is what makes mounds of different sizes.
                    if (k >= 0)
                    {
                        // Taller mounds catch less, so they grow into round domes instead of flat-topped walls.
                        float fill = c.Pile[k] / (MaxWindowPile * _scale);
                        AddPile(c.Pile, k, amount * DriftChance(c, f.X) * MathF.Max(0f, 1f - fill));
                    }
                    Respawn(ref f, fromTop: true);
                    continue;
                }
            }
            if (f.Y >= _groundBase[col] - _groundPile[col])
            {
                AddPile(_groundPile, col, amount);
                Respawn(ref f, fromTop: true);
            }
            else if (f.Y > _height + 12f)
            {
                Respawn(ref f, fromTop: true);
            }
        }

        // The steady build-up: snow settles everywhere at once, more in sheltered spots, and slower
        // on tall mounds so their tops stay round.
        float rate = FallRate * 0.045f * _scale * dt;
        float maxWin = MaxWindowPile * _scale, maxGround = MaxGroundPile * _scale;
        foreach (var c in z)
        {
            if (!c.Collects) continue;
            for (int k = 0; k < c.Pile.Length; k++)
            {
                float fill = c.Pile[k] / maxWin;
                c.Pile[k] += rate * DriftChance(c, c.Rect.Left + (k + 0.5f) * ColW) * MathF.Max(0f, 1f - fill);
            }
        }
        float groundRate = rate * 0.25f;
        for (int k = 0; k < _groundPile.Length; k++)
            _groundPile[k] += groundRate * MathF.Max(0f, 1f - _groundPile[k] / maxGround);

        float melt = 0.00008f * _scale * dt;
        Settle(_groundPile, null, maxGround, melt, dt);
        Ease(_groundPile, _groundShown, dt);
        foreach (var c in z)
        {
            if (!c.Collects || c.Pile.Length == 0) continue;
            Settle(c.Pile, c, maxWin, melt, dt);
            Ease(c.Pile, c.Shown, dt);
        }
    }

    private void FindFirstSurfaces()
    {
        var z = _windows.ZOrder;
        for (int col = 0; col < _firstOwner.Length; col++)
        {
            float x = col * ColW + ColW / 2f;
            float best = _groundBase[col];
            int owner = -1;
            for (int i = 0; i < z.Count; i++)
            {
                var c = z[i];
                if (!c.Collects || x < c.Rect.Left || x >= c.Rect.Right || c.Rect.Top >= best) continue;
                if (!_windows.IsVisible(i, x, c.Rect.Top)) continue;
                best = c.Rect.Top;
                owner = i;
            }
            _firstOwner[col] = owner;
        }
    }

    private void HandleVanishedAndMovedWindows()
    {
        // A window closed or was minimized: its snow tumbles off.
        foreach (var c in _windows.Vanished) DropPile(c, 1f);

        // Shake a window around and some snow falls off.
        foreach (var c in _windows.ZOrder)
        {
            float moved = MathF.Abs(c.Rect.X - c.PrevRect.X) + MathF.Abs(c.Rect.Y - c.PrevRect.Y);
            if (moved > 14f * _scale) DropPile(c, Math.Min(0.4f, moved / (250f * _scale)));
            if (!c.Collects) Array.Clear(c.Pile);
        }
    }

    private void DropPile(Collector c, float fraction)
    {
        for (int k = 0; k < c.Pile.Length; k++)
        {
            float lost = c.Pile[k] * fraction;
            if (lost <= 0.01f) continue;
            c.Pile[k] -= lost;
            if (k % 3 == 0 && lost > 1.5f * _scale)
                _puffs.Spill(c.Rect.Left + k * ColW, c.PrevRect.Top - lost / 2f, 1 + (int)(lost / (5f * _scale)), _scale, 0f);
        }
    }

    /// <summary>Each landing flake adds a soft little hump, so the ledge grows evenly.</summary>
    private static void AddPile(float[] arr, int k, float amount)
    {
        int last = arr.Length - 1;
        for (int d = -3; d <= 3; d++)
        {
            int i = Math.Clamp(k + d, 0, last); // near an end, the snow stays on the ledge
            arr[i] += amount * Kernel[d + 3];
        }
    }

    private static readonly float[] Kernel = { 0.05f, 0.12f, 0.2f, 0.26f, 0.2f, 0.12f, 0.05f };

    /// <summary>How much of the snow that lands here stays, 0..1. Smooth and different for every window.</summary>
    private float DriftChance(Collector c, float x)
    {
        float u = (x - c.Rect.Left) / _scale;
        float n = 0.55f * MathF.Sin(u * 0.019f + c.Seed)
                + 0.3f * MathF.Sin(u * 0.047f + c.Seed * 2.3f)
                + 0.15f * MathF.Sin(u * 0.09f + c.Seed * 0.7f);
        float v = Math.Clamp(0.5f + 0.5f * n, 0f, 1f);
        return 0.02f + 0.98f * v * v * v * v;
    }

    /// <summary>
    /// Snow behaves like a pile of powder: wherever a slope gets steeper than snow can hold,
    /// some slides down to the lower side. At the ends of a window it slides over the edge and
    /// falls off. A little smoothing keeps the tops of the mounds round.
    /// </summary>
    private void Settle(float[] h, Collector? owner, float max, float melt, float dt)
    {
        int n = h.Length;
        if (n == 0) return;
        float repose = Repose * ColW;       // the most two neighbouring columns can differ
        float edgeFloor = owner == null ? float.NaN : -4f * _scale; // past a window's end the "ground" drops away
        float spilledLeft = 0f, spilledRight = 0f;

        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = -1; i < n; i++)
            {
                bool leftOut = i < 0, rightOut = i + 1 >= n;
                if (leftOut && rightOut) continue;
                if ((leftOut || rightOut) && float.IsNaN(edgeFloor)) continue; // the taskbar bank has closed ends

                float a = leftOut ? edgeFloor : h[i];
                float b = rightOut ? edgeFloor : h[i + 1];
                float diff = a - b;
                if (MathF.Abs(diff) <= repose) continue;

                float move = (MathF.Abs(diff) - repose) * 0.22f * MathF.Min(1f, dt);
                if (diff > 0)
                {
                    move = MathF.Min(move, a);
                    if (!leftOut) h[i] -= move;
                    if (rightOut) spilledRight += move; else h[i + 1] += move;
                }
                else
                {
                    move = MathF.Min(move, b);
                    if (!rightOut) h[i + 1] -= move;
                    if (leftOut) spilledLeft += move; else h[i] += move;
                }
            }
        }

        // Gentle smoothing rounds the tops of the mounds.
        float rate = MathF.Min(0.2f, 0.06f * dt);
        float prev = h[0];
        for (int i = 1; i < n - 1; i++)
        {
            float cur = h[i];
            h[i] = cur + rate * 0.5f * (prev + h[i + 1] - 2f * cur);
            prev = cur;
        }

        for (int i = 0; i < n; i++)
        {
            if (h[i] > max) h[i] = max;
            if (h[i] > 0f) h[i] = MathF.Max(0f, h[i] - melt);
        }

        // What slid off the ends falls away as little clumps.
        if (owner != null)
        {
            if (spilledLeft > 0.3f * _scale && _rng.NextDouble() < 0.6)
                _puffs.Spill(owner.Rect.Left, owner.Rect.Top - 2f * _scale, 1, _scale, -0.4f * _scale);
            if (spilledRight > 0.3f * _scale && _rng.NextDouble() < 0.6)
                _puffs.Spill(owner.Rect.Right, owner.Rect.Top - 2f * _scale, 1, _scale, 0.4f * _scale);
        }
    }

    private void Respawn(ref Flake f, bool fromTop)
    {
        float r = (float)_rng.NextDouble();
        float size = 1.4f + r * r * 2.2f;               // small round dots, a few a bit bigger
        f.X = (float)_rng.NextDouble() * _width;
        f.Y = fromTop ? -5f - (float)_rng.NextDouble() * 60f : (float)_rng.NextDouble() * _height;
        f.Size = size * _scale;
        f.Speed = (0.35f + size * 0.18f + (float)_rng.NextDouble() * 0.25f) * _scale;
        f.Phase = (float)(_rng.NextDouble() * Math.PI * 2);
        f.PhaseSpeed = 0.008f + (float)_rng.NextDouble() * 0.015f;
        f.Sway = (0.1f + (float)_rng.NextDouble() * 0.25f) * _scale;
        f.Alpha = 120 + (int)(r * 80) + _rng.Next(0, 50);
    }

    public float[] DisplayHeights(Collector c) => c.Shown;

    // ---- drawing --------------------------------------------------------------------------

    public void DrawPiles(Graphics g)
    {
        // Above the taskbar.
        DrawLedge(g, _groundShown, 0f, k => _groundBase[k], _ => true, roundLeft: false, roundRight: false, 0f, _width);

        // On top of each window, back to front, except where another window covers its top edge.
        var z = _windows.ZOrder;
        for (int i = z.Count - 1; i >= 0; i--)
        {
            var c = z[i];
            if (!c.Collects || c.Pile.Length == 0) continue;
            int zi = i;
            float top = c.Rect.Top;
            DrawLedge(g, c.Shown, c.Rect.Left, _ => top,
                k => _windows.IsVisible(zi, c.Rect.Left + k * ColW + ColW / 2f, top),
                roundLeft: true, roundRight: true, c.CornerRadius * _scale, c.Rect.Right);
        }
    }

    /// <summary>
    /// Draws each visible stretch of a ledge as one smooth shape: a soft curved top, ends that
    /// round over the edge of the window, and a faint shadow underneath.
    /// </summary>
    private void DrawLedge(Graphics g, float[] depth, float left, Func<int, float> groundOf, Func<int, bool> visible,
        bool roundLeft, bool roundRight, float cornerR, float rightEdge)
    {
        float minDepth = 1f * _scale;
        int n = depth.Length;
        int i = 0;
        while (i < n)
        {
            if (depth[i] < minDepth || !visible(i)) { i++; continue; }
            float ground = groundOf(i);
            int j = i;
            while (j < n && depth[j] >= minDepth && groundOf(j) == ground && visible(j)) j++;
            if (j - i >= 2) DrawRun(g, depth, left, ground, i, j, roundLeft && i == 0, roundRight && j == n, cornerR, rightEdge);
            i = j;
        }
    }

    private void DrawRun(Graphics g, float[] depth, float left, float ground, int from, int to, bool capLeft, bool capRight,
        float cornerR, float rightEdge)
    {
        float s = _scale;
        float startX = left + from * ColW, endX = left + to * ColW;
        if (capRight) endX = MathF.Min(endX, rightEdge); // the last column can stick out past the window
        // At a window's ends the snow wraps over the edge and down around the rounded corner.
        float drape = MathF.Max(2.5f * s, cornerR);

        int count = to - from;
        var h = new float[count];
        for (int k = 0; k < count; k++) h[k] = depth[from + k];
        float width = MathF.Max(ColW, endX - startX);

        // Height at any distance from the run's left side, straight-line between column centres.
        float Raw(float x)
        {
            float f = x / ColW - 0.5f;
            int i = Math.Clamp((int)MathF.Floor(f), 0, count - 1);
            int j = Math.Min(i + 1, count - 1);
            float t = Math.Clamp(f - i, 0f, 1f);
            return h[i] + (h[j] - h[i]) * t;
        }

        // Where the rounded ends begin, measured in from each edge: about as far as the snow is deep
        // near that edge. Left and right use the same rule.
        float rl = capLeft ? EndRadius(Raw(Math.Min(width, 8f * s))) : 0f;
        float rr = capRight ? EndRadius(Raw(Math.Max(0f, width - 8f * s))) : 0f;
        if (rl + rr > width * 0.9f) { float k = width * 0.9f / (rl + rr); rl *= k; rr *= k; }

        // The surface between the two rounded ends, sampled every other column.
        var mid = new List<PointF>(count / 2 + 4);
        for (float x = rl; ; x += 2f * ColW)
        {
            if (x > width - rr) x = width - rr;
            mid.Add(new PointF(startX + x, ground - Raw(x)));
            if (x >= width - rr) break;
        }
        if (mid.Count == 1) mid.Add(new PointF(mid[0].X + 0.5f, mid[0].Y));

        // Catmull-Rom slopes at each sample, so the curve passes through every point without wiggling.
        var tan = new PointF[mid.Count];
        for (int i = 0; i < mid.Count; i++)
        {
            var p0 = mid[Math.Max(0, i - 1)];
            var p1 = mid[Math.Min(mid.Count - 1, i + 1)];
            float span = (i == 0 || i == mid.Count - 1) ? 1f : 0.5f;
            tan[i] = new PointF((p1.X - p0.X) * span, (p1.Y - p0.Y) * span);
        }

        using var path = new GraphicsPath();
        float tuck = 1.5f * s;

        // Left end: a curve that leaves the window's corner going straight up and arrives at the
        // first surface point already heading along the slope. No corner anywhere.
        if (capLeft)
        {
            var e = new PointF(startX - tuck, ground + drape);
            var m0 = mid[0];
            float rise = e.Y - m0.Y, run = m0.X - e.X;
            var t0 = tan[0];
            float k0 = t0.X > 0.01f ? run * 0.5f / t0.X : 0f;
            path.AddBezier(e, new PointF(e.X, e.Y - rise * 0.6f), new PointF(m0.X - t0.X * k0, m0.Y - t0.Y * k0), m0);
        }
        else path.AddLine(startX, ground, mid[0].X, mid[0].Y);

        for (int i = 0; i + 1 < mid.Count; i++)
        {
            var p0 = mid[i];
            var p3 = mid[i + 1];
            path.AddBezier(p0,
                new PointF(p0.X + tan[i].X / 3f, p0.Y + tan[i].Y / 3f),
                new PointF(p3.X - tan[i + 1].X / 3f, p3.Y - tan[i + 1].Y / 3f),
                p3);
        }

        // Right end: the mirror image of the left.
        if (capRight)
        {
            var e = new PointF(endX + tuck, ground + drape);
            var m1 = mid[^1];
            float rise = e.Y - m1.Y, run = e.X - m1.X;
            var t1 = tan[^1];
            float k1 = t1.X > 0.01f ? run * 0.5f / t1.X : 0f;
            path.AddBezier(m1, new PointF(m1.X + t1.X * k1, m1.Y + t1.Y * k1), new PointF(e.X, e.Y - rise * 0.6f), e);
            path.AddLine(e.X, e.Y, endX, ground + drape);
        }
        else path.AddLine(mid[^1].X, mid[^1].Y, endX, ground);

        // The underside follows the window's own outline, around its rounded corners, so the snow
        // sits snugly on the window instead of overhanging as a flat slab.
        float r = MathF.Min(cornerR, (endX - startX) / 2f);
        if (capRight && r > 0.5f)
            path.AddArc(endX - 2f * r, ground, 2f * r, 2f * r, 0f, -90f);
        else if (capRight)
            path.AddLine(endX, ground + drape, endX, ground);
        if (capLeft && r > 0.5f)
        {
            path.AddLine(endX - (capRight ? r : 0f), ground, startX + r, ground);
            path.AddArc(startX, ground, 2f * r, 2f * r, 270f, -90f);
            path.AddLine(startX, ground + r, startX - tuck, ground + drape);
        }
        else
        {
            path.AddLine(endX - (capRight ? r : 0f), ground, startX, ground);
            if (capLeft) path.AddLine(startX, ground, startX - tuck, ground + drape);
        }
        path.CloseFigure();

        // How tall the drawn snow is at x, for placing grain inside the rounded ends.
        float Shaped(float x)
        {
            float y = Raw(x);
            if (rl > 0f && x < rl) y *= MathF.Sqrt(MathF.Max(0f, x / rl));
            if (rr > 0f && x > width - rr) y *= MathF.Sqrt(MathF.Max(0f, (width - x) / rr));
            return y;
        }

        // A soft shadow where the snow sits on the window.
        using (var shadowPath = (GraphicsPath)path.Clone())
        using (var shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
        using (var m = new Matrix())
        {
            m.Translate(0, 2f * s);
            shadowPath.Transform(m);
            g.FillPath(shadow, shadowPath);
        }

        // Bright on top, greying toward the bottom and in the hollows between mounds.
        var bounds = path.GetBounds();
        using (var fill = new LinearGradientBrush(
                   new RectangleF(bounds.X - 1f, bounds.Y - 1f, bounds.Width + 2f, Math.Max(2f, bounds.Height + 2f)),
                   SnowWhite, SnowShade, LinearGradientMode.Vertical))
        {
            fill.Blend = new Blend
            {
                Factors = new[] { 0f, 0.15f, 0.55f, 1f },
                Positions = new[] { 0f, 0.45f, 0.82f, 1f },
            };
            g.FillPath(fill, path);
        }

        // Grain: fixed little specks, tied to the window so they move with it.
        using var speck = new SolidBrush(Color.FromArgb(38, 90, 92, 98));
        using var sparkle = new SolidBrush(Color.FromArgb(90, 255, 255, 255));
        float dot = MathF.Max(1f, s);
        for (int k = from; k < to; k++)
        {
            float d = Shaped((k - from) * ColW + ColW / 2f);
            int specks = (int)(d / (4.5f * s));
            for (int j = 0; j < specks; j++)
            {
                uint hsh = Hash((uint)k, (uint)j);
                float fx = (hsh & 0xFF) / 255f, fy = ((hsh >> 8) & 0xFF) / 255f;
                float x = left + (k + fx) * ColW;
                float y = ground - d * (0.08f + fy * 0.84f);
                g.FillRectangle(((hsh >> 16) & 3) == 0 ? sparkle : speck, x, y, dot, dot);
            }
        }
    }

    /// <summary>
    /// The drawn surface: a wide, soft blur of the snow, eased toward it a little each frame, so
    /// nothing ever pops. Scooping or a splat still shows up within a fraction of a second.
    /// </summary>
    private void Ease(float[] h, float[] shown, float dt)
    {
        int n = h.Length;
        if (shown.Length != n) return;
        if (_blurA.Length < n) { _blurA = new float[n]; _blurB = new float[n]; }

        Array.Copy(h, _blurA, n);
        for (int pass = 0; pass < 3; pass++)
        {
            // 1-4-6-4-1 smoothing; past the ends it tapers toward zero so the ends curve down.
            for (int i = 0; i < n; i++)
            {
                float a2 = i >= 2 ? _blurA[i - 2] : _blurA[0] * 0.3f;
                float a1 = i >= 1 ? _blurA[i - 1] : _blurA[0] * 0.6f;
                float b1 = i + 1 < n ? _blurA[i + 1] : _blurA[n - 1] * 0.6f;
                float b2 = i + 2 < n ? _blurA[i + 2] : _blurA[n - 1] * 0.3f;
                _blurB[i] = (a2 + 4f * a1 + 6f * _blurA[i] + 4f * b1 + b2) / 16f;
            }
            (_blurA, _blurB) = (_blurB, _blurA);
        }

        float k = 1f - MathF.Pow(1f - 0.18f, dt);
        for (int i = 0; i < n; i++)
            shown[i] += (_blurA[i] - shown[i]) * k;
    }

    /// <summary>How far in from the edge a rounded end begins, given how deep the snow is near that edge.</summary>
    private float EndRadius(float depthNearEdge) => Math.Clamp(depthNearEdge * 0.9f, 4f * _scale, 24f * _scale);

    private static uint Hash(uint a, uint b)
    {
        uint h = a * 0x9E3779B1u ^ (b + 0x7F4A7C15u) * 0x85EBCA77u;
        h ^= h >> 15; h *= 0xC2B2AE3Du; h ^= h >> 13;
        return h;
    }

    public void DrawFlakes(Graphics g)
    {
        using var brush = new SolidBrush(Color.White);
        foreach (ref readonly Flake f in _flakes.AsSpan())
        {
            brush.Color = Color.FromArgb(f.Alpha, 236, 236, 236);
            g.FillEllipse(brush, f.X - f.Size / 2f, f.Y - f.Size / 2f, f.Size, f.Size);
        }
    }
}
