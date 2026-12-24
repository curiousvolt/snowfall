namespace Snowfall;

/// <summary>Little bursts of powder, and clumps of snow that spill off the end of a full ledge.</summary>
internal sealed class Puffs
{
    private struct Bit { public float X, Y, Vx, Vy, Life, Fade, Size; }

    private readonly List<Bit> _bits = new();
    private readonly Random _rng = new();

    public void Burst(float x, float y, int count, float scale)
    {
        for (int i = 0; i < count && _bits.Count < 800; i++)
        {
            float ang = (float)(Math.PI + _rng.NextDouble() * Math.PI); // mostly upward
            float speed = (1f + (float)_rng.NextDouble() * 2.5f) * scale;
            _bits.Add(new Bit
            {
                X = x, Y = y,
                Vx = MathF.Cos(ang) * speed,
                Vy = MathF.Sin(ang) * speed,
                Life = 1f,
                Fade = 0.028f,
                Size = (1.8f + (float)_rng.NextDouble() * 2.5f) * scale,
            });
        }
    }

    /// <summary>Clumps that slide off an edge and fall away.</summary>
    public void Spill(float x, float y, int count, float scale, float pushRight)
    {
        for (int i = 0; i < count && _bits.Count < 800; i++)
        {
            _bits.Add(new Bit
            {
                X = x + (float)_rng.NextDouble() * 2f * scale,
                Y = y,
                Vx = pushRight + ((float)_rng.NextDouble() - 0.3f) * 0.6f * scale,
                Vy = (float)_rng.NextDouble() * 0.5f * scale,
                Life = 1f,
                Fade = 0.012f,
                Size = (2.2f + (float)_rng.NextDouble() * 2.5f) * scale,
            });
        }
    }

    public void Update(float dt, float scale)
    {
        for (int i = _bits.Count - 1; i >= 0; i--)
        {
            var b = _bits[i];
            b.Life -= b.Fade * dt;
            if (b.Life <= 0f) { _bits.RemoveAt(i); continue; }
            b.Vy += 0.12f * scale * dt;
            b.Vx *= MathF.Pow(0.97f, dt);
            b.X += b.Vx * dt;
            b.Y += b.Vy * dt;
            _bits[i] = b;
        }
    }

    public void Draw(Graphics g)
    {
        if (_bits.Count == 0) return;
        using var brush = new SolidBrush(Color.White);
        foreach (var b in _bits)
        {
            brush.Color = Color.FromArgb((int)(235 * MathF.Min(1f, b.Life * 1.5f)), 240, 240, 238);
            g.FillEllipse(brush, b.X - b.Size / 2f, b.Y - b.Size / 2f, b.Size, b.Size);
        }
    }
}
