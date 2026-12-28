using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// Adapted from InkWave V2. Draw receives the uncompressed PCM peak.
// V4 wave model: speech drives the travelling wave at a constant phase rate
// (omega 2.1 rad/s); a pause of up to 0.22 s holds that rate, and only a
// longer pause eases it down slowly. The whole band still rolls on its
// staggered ellipse at 1.18x that rate, so the shared rotation closes the
// band as volume settles. Volume passes through two cascaded low-pass stages
// to reject single-frame spikes; the cascade releases flat within about one
// second while the compressed level curve keeps quiet speech visible.
// The main crest is a 4.6-period travelling wave with sharpened peaks under
// a slower travelling group, so one dominant crest always leads; the three
// secondary ribbons (6.9 / 9.2 / 11.5 periods, alternating travel directions)
// now run at 1 / 1.2 / 1.35 times the main phase rate, and grains advect at
// the same matching rates so the ink stays synced with its carrier.
// Neighbouring grains share an elliptical orbit, projected after sampling
// each carrier. Accent-driven flying ink fades in over its first 0.10 s
// instead of popping. Wave gain 1.30, diffusion 2.00, secondary-ribbon
// strength 1.20 and horizontal drift 0.65 are unchanged; grain density is
// 20% above V4 (3101). All ink is soft particle stamping - there is never a
// stroked solid line. Layers stay apart: tight main crest, three fainter
// secondary ribbons (5:3:2), a diffuse mist halo and accent driven flying ink.
// ridge[193] remains the sampled main curve (reflection tests and burst
// aiming keep working). Fade preserves each grain's last velocity and lets
// it coast while its opacity eases down independently.
internal sealed class InkWave : IDisposable
{
    public const float CanvasWidth = 420, CanvasHeight = 150;
    private const double Floor = 75, Detach = .50, FadeTime = 1.10, EdgeFeather = 28;

    // V3 design parameters: wave amplitude 1.30 (soft-knee keeps crests inside
    // the 150px canvas), diffusion 2.00, secondary-ribbon opacity 1.20,
    // horizontal drift 0.65 (advection scale).
    private const double WaveGain = 1.30, Diffuse = 2.00, SwayGain = .65, SubAlpha = 1.20;
    private const double PeakKnee = 60, PeakLimit = 72;
    // Phase-rate envelope: constant 2.1 while speaking, held through pauses up
    // to 0.22 s and eased down with a slow 0.85 s time constant on longer
    // pauses. The whole-band roll advances at 1.18x the phase rate.
    private const double VoiceOmega = 2.1, RollRatio = 1.18, PauseHold = .22, OmegaFall = .85;
    // Carrier wavenumbers (radians per unit u, = 2*pi*periods): the main crest
    // travels as a 4.6-period wave; the ribbons braid at 6.9 / 9.2 / 11.5
    // periods in alternating directions. Their phase speeds (multiples of the
    // main rate) are 1 / 1.2 / 1.35, matched by the grain advection rates.
    private const double MainWave = 2 * Math.PI * 4.6, Sub1Wave = 2 * Math.PI * 6.9,
                         Sub2Wave = 2 * Math.PI * 9.2, Sub3Wave = 2 * Math.PI * 11.5;
    private const double Sub1Rate = 1.00, Sub2Rate = 1.20, Sub3Rate = 1.35;
    // Volume: two cascaded low-pass stages (fast vu for onset detection, slower
    // vol driving the wave). Release constants 0.10/0.18 s bring the cascade
    // flat within about one second; attack stays quick enough for soft speech.
    private const double FastRise = .08, FastFall = .10, SlowRise = .14, SlowFall = .18;
    // Accent flying ink: lifetime and opacity fade-in.
    private const double SprayLife = .60, SprayIn = .10;
    private const int MainCount = 1300, Sub1Count = 554, Sub2Count = 332, Sub3Count = 221, MistCount = 694;
    private const int WaveCount = MainCount + Sub1Count + Sub2Count + Sub3Count;
    private const int TotalCount = WaveCount + MistCount;   // 3101: 20% above the 2584-grain V4

    // A 60x30 row-major luma grid covers the 420x150 logical canvas (7x5 px
    // cells). Dark cells select white ink and bright cells black ink. Targets
    // live per cell, not per particle, so grains in one cell always agree.
    private const int LumaColumns = 60, LumaRows = 30, LumaCells = LumaColumns * LumaRows;
    private const int LumaCellWidth = 7, LumaCellHeight = 5;
    private const int LumaLow = 105, LumaHigh = 143, LumaMid = 124, CellUnset = 255;
    private const double ShadeRate = 3.0 / .05;             // 95% of a flip in about 50 ms

    private readonly double[] ridge = new double[193];
    private readonly double[] ribbon1 = new double[193], ribbon2 = new double[193], ribbon3 = new double[193];
    private double vu, vol, gather, quiet, omega, flow, roll, lastOnset, previousAccent, crest = .5, shade = -1;
    private double last, released, fadeAt = double.PositiveInfinity, releaseLevel;
    private bool live, visible, disposed;
    private readonly Random random = new Random();
    private readonly Func<double> clock;
    private struct Particle
    {
        public double X, Y, VX, VY, U, Tone, Phase, Drift, Offset, Freedom, Alpha, StartAlpha;
        public double Phi, FadeWait, FadeSpan, DriftX, DriftY;
        public double Shade, ShadeTarget;       // -1 unset; otherwise 0 black .. 1 white
        public int Kind;                       // 0 main crest, 1-3 secondary ribbons, 4 mist
    }
    private readonly Particle[] particles = new Particle[TotalCount];
    private readonly Particle[] spray = new Particle[48];
    private byte[] background, tintKey, cellTargets;
    private double tintLast = double.NaN;
    private Bitmap layer;
    private int[] pixels;
    private int width, height;
    private int ink;

    public InkWave() : this(null) { }
    internal InkWave(Func<double> time)
    {
        Stopwatch timer = Stopwatch.StartNew();
        clock = time ?? delegate { return timer.Elapsed.TotalSeconds; };
        for (int i = 0; i < particles.Length; i++)
        {
            particles[i].X = 55 + 310 * random.NextDouble();
            particles[i].Y = Floor + 50 * (random.NextDouble() - .5);
        }
    }

    public bool Finished { get { return !visible || clock() >= fadeAt + FadeTime; } }

    public void Begin()
    {
        if (disposed) return;
        last = clock();
        live = visible = true;
        fadeAt = double.PositiveInfinity;
        gather = vu = vol = previousAccent = omega = flow = roll = 0;
        quiet = 1;
        lastOnset = -1;
        crest = .5;
        for (int i = 0; i < ridge.Length; i++)
            ridge[i] = ribbon1[i] = ribbon2[i] = ribbon3[i] = Floor;
        Array.Clear(spray, 0, spray.Length);
        // Keep the supplied background, but restart its hysteresis and every
        // grain's gradient just like a fresh colorize() call after begin().
        ResetTint();
        for (int i = 0; i < particles.Length; i++)
        {
            Particle p = particles[i];
            p.Kind = i < MainCount ? 0 : i < MainCount + Sub1Count ? 1
                    : i < MainCount + Sub1Count + Sub2Count ? 2 : i < WaveCount ? 3 : 4;
            int start = p.Kind == 0 ? 0 : p.Kind == 1 ? MainCount
                      : p.Kind == 2 ? MainCount + Sub1Count
                      : p.Kind == 3 ? MainCount + Sub1Count + Sub2Count : WaveCount;
            int span = p.Kind == 0 ? MainCount : p.Kind == 1 ? Sub1Count
                     : p.Kind == 2 ? Sub2Count : p.Kind == 3 ? Sub3Count : MistCount;
            p.U = p.Kind == 4 ? random.NextDouble() : (i - start + random.NextDouble()) / span;
            p.Phase = 2 * Math.PI * random.NextDouble();
            p.Phi = 2 * Math.PI * random.NextDouble();
            p.Drift = .6 + .8 * random.NextDouble();
            p.Freedom = Math.Pow(random.NextDouble(), p.Kind == 4 ? 1 : 2.8);
            p.Tone = .45 + .55 * random.NextDouble();
            p.Offset = (random.NextDouble() + random.NextDouble() - 1);
            p.FadeWait = .18 * random.NextDouble();
            p.FadeSpan = .84 + .08 * random.NextDouble();
            p.VX = p.VY = 0;
            particles[i] = p;
        }
    }

    public void Scatter()
    {
        if (!live) return;
        live = false;
        released = clock();
        releaseLevel = vol;
        for (int i = 0; i < particles.Length; i++)
        {
            Particle p = particles[i];
            p.StartAlpha = p.Alpha;
            // A local silence result can arrive before the first waiting frame.
            double radius = Diffuse * (24 + 54 * releaseLevel) * (.3 + p.Freedom);
            p.DriftX = p.VX + radius * Math.Cos(p.Phase);
            p.DriftY = p.VY + radius * Math.Sin(p.Phase);
            particles[i] = p;
        }
    }

    public void Fade()
    {
        if (!visible || !double.IsPositiveInfinity(fadeAt)) return;
        Scatter();
        fadeAt = clock();
    }

    // Supply a 60x30 row-major background luma grid, or null to return to the
    // Draw(dark) global ink. Draw advances each grain's shade on its own clock,
    // so the public drawing signature remains unchanged. Invalid input leaves
    // the previous background untouched.
    public void SetBackground(byte[] grid)
    {
        if (grid == null)
        {
            background = null;
            ResetTint();
            return;
        }
        if (grid.Length != LumaCells)
            throw new ArgumentException("Background grid must be 60x30 (1800 bytes).", "grid");
        // Callers commonly reuse their capture buffer; retain a snapshot and
        // compare content rather than array identity for the processing cache.
        background = (byte[])grid.Clone();
        EnsureBackground();
    }

    private void ResetTint()
    {
        tintKey = null;
        cellTargets = null;
        tintLast = double.NaN;
        for (int i = 0; i < particles.Length; i++)
        {
            Particle p = particles[i];
            p.Shade = p.ShadeTarget = -1;
            particles[i] = p;
        }
        for (int i = 0; i < spray.Length; i++)
        {
            Particle p = spray[i];
            p.Shade = p.ShadeTarget = -1;
            spray[i] = p;
        }
    }

    private static bool SameBytes(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private void EnsureBackground()
    {
        if (background == null || ReferenceEquals(background, tintKey)) return;
        if (tintKey != null && SameBytes(background, tintKey))
        {
            tintKey = background;
            return;
        }
        if (cellTargets == null)
        {
            cellTargets = new byte[LumaCells];
            for (int i = 0; i < cellTargets.Length; i++) cellTargets[i] = CellUnset;
        }
        ClassifyCells(cellTargets, SuppressSpecks(background));
        tintKey = background;
    }

    // Absorb isolated one-cell bright/dark specks into their 8-neighbour
    // median. Only the interior with a complete 3x3 window is filtered; the
    // outer ring is structural and keeps its original value. Reads always come
    // from the source so adjacent candidates cannot cascade.
    private static byte[] SuppressSpecks(byte[] src)
    {
        byte[] output = (byte[])src.Clone();
        for (int cy = 1; cy < LumaRows - 1; cy++)
        {
            int b = cy * LumaColumns, u = b - LumaColumns, d = b + LumaColumns;
            for (int cx = 1; cx < LumaColumns - 1; cx++)
            {
                int i = b + cx;
                byte v = src[i];
                bool replace = false;
                if (v > LumaHigh)
                {
                    replace = src[u + cx - 1] < LumaLow && src[u + cx] < LumaLow
                        && src[u + cx + 1] < LumaLow && src[b + cx - 1] < LumaLow
                        && src[b + cx + 1] < LumaLow && src[d + cx - 1] < LumaLow
                        && src[d + cx] < LumaLow && src[d + cx + 1] < LumaLow;
                }
                else if (v < LumaLow)
                {
                    replace = src[u + cx - 1] > LumaHigh && src[u + cx] > LumaHigh
                        && src[u + cx + 1] > LumaHigh && src[b + cx - 1] > LumaHigh
                        && src[b + cx + 1] > LumaHigh && src[d + cx - 1] > LumaHigh
                        && src[d + cx] > LumaHigh && src[d + cx + 1] > LumaHigh;
                }
                if (!replace) continue;
                byte[] neighbours = { src[u + cx - 1], src[u + cx], src[u + cx + 1],
                    src[b + cx - 1], src[b + cx + 1], src[d + cx - 1],
                    src[d + cx], src[d + cx + 1] };
                Array.Sort(neighbours);
                output[i] = (byte)((neighbours[3] + neighbours[4]) >> 1);
            }
        }
        return output;
    }

    private static void ClassifyCells(byte[] targets, byte[] src)
    {
        // If a formerly split background becomes one uniform mid-grey, discard
        // the old black/white boundary and reclassify the whole grid at 124.
        bool uniform = true;
        for (int i = 1; i < src.Length; i++)
            if (src[i] != src[0]) { uniform = false; break; }
        if (uniform && src[0] >= LumaLow && src[0] <= LumaHigh)
        {
            bool mixed = false;
            for (int i = 1; i < targets.Length; i++)
                if (targets[i] != targets[0]) { mixed = true; break; }
            if (mixed)
            {
                byte target = (byte)(src[0] < LumaMid ? 1 : 0);
                for (int i = 0; i < targets.Length; i++) targets[i] = target;
                return;
            }
        }
        for (int i = 0; i < src.Length; i++)
        {
            byte v = src[i];
            if (v < LumaLow) targets[i] = 1;
            else if (v > LumaHigh) targets[i] = 0;
            else if (targets[i] == CellUnset) targets[i] = (byte)(v < LumaMid ? 1 : 0);
        }
    }

    private double TintStep(double now)
    {
        EnsureBackground();
        if (background == null) return 0;
        double k;
        if (double.IsNaN(tintLast)) k = 1;
        else
        {
            double dt = now - tintLast;
            k = dt <= 0 ? 0 : 1 - Math.Exp(-ShadeRate * dt);
        }
        tintLast = now;
        return k;
    }

    private void Tint(ref Particle p, double k)
    {
        double x = p.X, y = p.Y;
        if (double.IsNaN(x) || x < 0) x = 0;
        else if (x >= CanvasWidth) x = CanvasWidth - 1;
        if (double.IsNaN(y) || y < 0) y = 0;
        else if (y >= CanvasHeight) y = CanvasHeight - 1;
        int index = (int)y / LumaCellHeight * LumaColumns + (int)x / LumaCellWidth;
        byte target = cellTargets[index];
        p.ShadeTarget = target;
        if (p.Shade < 0 || k >= 1) p.Shade = target;
        else p.Shade += (target - p.Shade) * k;
    }

    private static double Unit(double x)
    {
        return double.IsNaN(x) ? 0 : Math.Max(0, Math.Min(1, x));
    }

    // E = sin(pi*u)^1.72: envelope, zero at both ends (edge fade-out).
    private static double Envelope(double u)
    {
        double s = Math.Sin(Math.PI * u);
        return s <= 0 ? 0 : Math.Pow(s, 1.72);
    }

    // Soft knee above PeakKnee: crests asymptote to PeakLimit so the wave never
    // clips the 150px canvas (baseline 75, tight band +-2.2).
    private static double SoftPeak(double h)
    {
        double over = Math.Abs(h) - PeakKnee;
        if (over <= 0) return h;
        double room = PeakLimit - PeakKnee;
        return Math.Sign(h) * (PeakKnee + room * Math.Tanh(over / room));
    }

    private static double Sample(double[] curve, double u)
    {
        double x = 192 * Unit(u);
        int i = Math.Min(191, (int)x);
        return curve[i] + (curve[i + 1] - curve[i]) * (x - i);
    }

    private void UpdateRidge(double now, double dt, double peak, double rhythm, double accent)
    {
        double level = Math.Pow(peak / (peak + .10), .62);
        bool rise = level > .12 && level > vu * 1.35;
        quiet = peak > 0 ? 0 : quiet + dt;
        if (peak > 0 || quiet > .08)
            vu += (level - vu) * (1 - Math.Exp(-dt / (level > vu ? FastRise : FastFall)));
        vol += (vu - vol) * (1 - Math.Exp(-dt / (vu > vol ? SlowRise : SlowFall)));
        double pull = quiet <= PauseHold ? 1 : 0;
        gather += (pull - gather) * (1 - Math.Exp(-dt / (pull > 0 ? .045 : .34)));
        bool onset = peak > 0 && now - lastOnset >= .12 &&
                     (lastOnset < 0 || accent > previousAccent + .03 || rise);
        previousAccent = accent;
        if (onset) lastOnset = now;
        if (pull > 0) omega += (VoiceOmega - omega) * (1 - Math.Exp(-dt / .12));
        else omega *= Math.Exp(-dt / OmegaFall);
        flow += omega * dt;
        roll += RollRatio * omega * dt;
        double amp = WaveGain * vol, t = flow;
        int crestIndex = 96;
        double crestDev = 0;
        for (int i = 0; i < ridge.Length; i++)
        {
            double u = i / 192.0, e = Envelope(u);
            // Main crest: a 4.6-period travelling carrier with sharpened peaks
            // (cos + .30*cos2 lifts crests to 1.0 while troughs stay at -.54,
            // so the main crest dominates), under a slower travelling group
            // (1 +-.34) that keeps one clear dominant peak moving with the
            // wave.
            double w = MainWave * (u - .5) - t + .22 * Math.Sin(9 * u - 2 * t + 1.15);
            double focus = u - .5 - .115 * Math.Sin(.31 * t);
            double group = .88 + .55 * Math.Exp(-48 * focus * focus);
            double shape = (Math.Cos(w) + .30 * Math.Cos(2 * w)) / 1.30;
            ridge[i] = Floor + SoftPeak(amp * -50 * e * shape * group
                * (1 + .07 * Math.Sin(2 * t - 6 * u + 3)));
            // Secondary ribbons: distinct wavelengths, alternating travel
            // directions and their own phase rates, so the three waves braid
            // through the main crest and each other without blurring.
            ribbon1[i] = Floor + SoftPeak(amp * 30 * e
                * Math.Sin(Sub1Wave * (u - .31) + Sub1Rate * t + .28 * Math.Cos(9 * u - .8 * t)));
            ribbon2[i] = Floor + SoftPeak(amp * 18 * e
                * Math.Cos(Sub2Wave * (u - .62) - Sub2Rate * t + .9 + .35 * Math.Sin(8 * u + t)));
            ribbon3[i] = Floor + SoftPeak(amp * 12.5 * e * Math.Sin(Sub3Wave * (u - .18) + Sub3Rate * t - .6));
            double dev = Math.Abs(ridge[i] - Floor);
            if (dev > crestDev) { crestDev = dev; crestIndex = i; }
        }
        crest = crestIndex / 192.0;
        if (onset && accent >= .55) Burst(now, accent);
    }

    private void Burst(double now, double accent)
    {
        int remaining = 7 + (int)(12 * accent);
        for (int i = 0; i < spray.Length && remaining > 0; i++)
        {
            if (spray[i].FadeSpan > 0) continue;
            double u = Unit(crest + .15 * (random.NextDouble() - .5));
            spray[i] = new Particle { X = 55 + 310 * u, Y = Sample(ridge, u), VX = random.NextDouble() * 100 - 40,
                VY = -35 - random.NextDouble() * 75, Phase = now, Alpha = .7,
                Shade = -1, ShadeTarget = -1,
                FadeWait = .18 * random.NextDouble(), FadeSpan = .45 + .15 * random.NextDouble() };
            remaining--;
        }
    }

    private void Move(double now, double dt, double scale)
    {
        double tintStep = TintStep(now);
        double follow = 1 - Math.Exp(-(9.7 + 28.3 * gather) * dt);
        double damping = Math.Exp(-dt * 6.5);
        double age = live ? 0 : Math.Max(0, now - released);
        double spread = Diffuse * (24 + 54 * releaseLevel) * Math.Exp(-age * 2.4);
        double t = flow;
        bool fading = !double.IsPositiveInfinity(fadeAt);
        double fadeAge = fading ? now - fadeAt : 0;
        double coast = fading ? Math.Exp(-2.8 * fadeAge) * (Math.Exp(2.8 * Math.Min(dt, fadeAge)) - 1) / 2.8 : 0;
        // From Fade() on the detach blend is frozen at the value it had when
        // the fade began (Fade calls Scatter, so a quiet Fade that overlaps
        // the release scatter freezes it at zero): the wrap-up never enlarges
        // the stamp radius nor lifts dim grains towards the waiting-state
        // tone - from Fade() on, opacity can only ease down.
        double blend = Unit((fading ? Math.Min(age, Math.Max(0, fadeAt - released)) : age) / Detach);
        blend *= blend * (3 - 2 * blend);
        for (int i = 0; i < particles.Length; i++)
        {
            Particle p = particles[i];
            double phase = p.Phase + now * p.Drift;
            if (live)
            {
                bool mist = p.Kind == 4;
                double wander = (1 - gather) * p.Freedom;
                // Advection along the wave: each grain drifts with its own
                // ribbon's travel direction at a fixed multiple (SwayGain*1.4)
                // of that ribbon's phase velocity, so the ink streams along
                // the wave while it travels and halts with it on a pause. The
                // drift wraps at the zero-opacity canvas edges.
                double carrier = mist || p.Kind == 0 ? MainWave
                               : p.Kind == 1 ? Sub1Wave : p.Kind == 2 ? Sub2Wave : Sub3Wave;
                double travel = mist ? .35 : p.Kind == 0 ? 1 : p.Kind == 1 ? Sub1Rate : p.Kind == 2 ? Sub2Rate : Sub3Rate;
                double dir = p.Kind == 1 || p.Kind == 3 ? -1 : 1;
                p.U += dir * SwayGain * 1.4 * travel * omega / carrier * dt;
                if (p.U < 0) { p.U += 1; p.X += 310; }
                else if (p.U >= 1) { p.U -= 1; p.X -= 310; }
                // Independent sampling at u = p.U: the roll no longer shifts the
                // sampled point on the curve. The whole band rolls on an
                // ellipse whose phase is 13.6*(u-.5) - roll, staggered by
                // 0/pi/+-pi/2 across the crest and ribbons; the radius spans
                // 13..17 during speech and settles to zero during a pause.
                double u = Unit(p.U);
                double stagger = p.Kind == 1 ? .5 * Math.PI : p.Kind == 2 ? Math.PI
                               : p.Kind == 3 ? -.5 * Math.PI : 0;
                double turn = 13.6 * (u - .5) - roll + stagger;
                double radius = (13 + 4 * vol) * Unit(vol * 2.5) * Unit(6 * Math.Min(u, 1 - u));
                double[] curve = p.Kind == 0 ? ridge : p.Kind == 1 ? ribbon1
                               : p.Kind == 2 ? ribbon2 : p.Kind == 3 ? ribbon3 : ridge;
                double off = mist
                    ? p.Offset * 22 * Diffuse * (.5 + .5 * vol) * (.84 + .16 * Math.Sin(phase * 3))
                    : (p.Offset * (p.Kind == 0 ? 4.5 : 3.1) + 1.3 * Math.Sin(17 * u + p.Phi + t)) * Diffuse
                      * (.45 + .55 * Math.Sin(Math.PI * u)) * .88;
                double dx = (55 + 310 * u + radius * Math.Cos(turn) + (2 + 6 * wander) * Math.Cos(phase) - p.X) * follow;
                double dy = (Sample(curve, u) + off + radius * .81 * Math.Sin(turn) + 5 * wander * Math.Sin(phase) - p.Y) * follow;
                p.X += dx; p.Y += dy;
                if (dt > 0)
                {
                    p.VX = Math.Max(-90, Math.Min(90, dx / dt));
                    p.VY = Math.Max(-120, Math.Min(120, dy / dt));
                }
                double opacity;
                if (mist) opacity = (.13 + .24 * vol) * (1 - .6 * Math.Abs(p.Offset));
                else
                {
                    opacity = (.24 + .31 * gather + .35 * vol) * (1 - .68 * Math.Abs(p.Offset))
                            * Unit(13 * Math.Min(p.U, 1 - p.U));
                    if (p.Kind > 0) opacity *= SubAlpha * (p.Kind == 1 ? .90 : .54);
                }
                opacity *= Unit(5 * Math.Min(p.U, 1 - p.U));
                // The projection packs more grains together on the near bend.
                opacity *= .88 - .18 * Math.Sin(turn) * Unit(vol * 2.5);
                p.Alpha = p.Tone * opacity * (1 - .46 * wander);
            }
            else
            {
                if (!fading)
                {
                    double radius = spread * (.3 + p.Freedom);
                    p.VX *= damping; p.VY *= damping;
                    p.DriftX = p.VX + radius * Math.Cos(p.Phase) + 4 * Math.Cos(phase);
                    p.DriftY = p.VY + radius * Math.Sin(p.Phase) + 5 * Math.Sin(phase);
                }
                double step = fading ? coast : dt;
                p.X += step * p.DriftX;
                p.Y += step * p.DriftY;
                p.Alpha = p.StartAlpha * (1 - blend) + p.Tone * .27 * blend;
            }
            if (fading)
            {
                double fp = Unit((fadeAge - p.FadeWait) / p.FadeSpan);
                double eased = fp * fp * (3 - 2 * fp);
                p.Alpha *= 1 - eased;
            }
            StampGrain(ref p, tintStep, scale, 1.45 + .68 * blend);
            particles[i] = p;
        }
        for (int i = 0; i < spray.Length; i++)
        {
            Particle p = spray[i];
            if (p.FadeSpan <= 0) continue;
            if (now - p.Phase >= SprayLife) { spray[i] = new Particle(); continue; }
            p.X += p.VX * (fading ? coast : dt);
            p.Y += p.VY * (fading ? coast : dt);
            if (!fading) p.VY += 320 * dt;
            double life = now - p.Phase;
            p.Alpha = .55 * Unit(1 - life / SprayLife) * Unit(life / SprayIn);
            if (fading)
            {
                double fp = Unit((fadeAge - p.FadeWait) / p.FadeSpan);
                p.Alpha *= 1 - fp * fp * (3 - 2 * fp);
            }
            StampGrain(ref p, tintStep, scale, 1.35);
            spray[i] = p;
        }
    }

    private void StampGrain(ref Particle p, double tintStep, double scale, double radius)
    {
        int tone = ink;
        if (background != null)
        {
            Tint(ref p, tintStep);
            tone = (int)(6 + 249 * p.Shade + .5);
        }
        double x = p.X, y = p.Y, alpha = p.Alpha;
        if (alpha < .012) return;
        alpha *= Unit(x / EdgeFeather) * Unit((CanvasWidth - x) / EdgeFeather);
        alpha *= Unit(Math.Min(y, CanvasHeight - y) / 9);
        x *= scale; y *= scale;
        double r = Math.Max(1.16, radius * scale), inv = 1 / (r * r);
        int right = Math.Min(width - 1, (int)(x + r)), bottom = Math.Min(height - 1, (int)(y + r));
        for (int yy = Math.Max(0, (int)(y - r)); yy <= bottom; yy++)
        for (int xx = Math.Max(0, (int)(x - r)); xx <= right; xx++)
        {
            double dx = xx - x, dy = yy - y;
            double k = 1 - (dx * dx + dy * dy) * inv;
            if (k <= 0) continue;
            int index = yy * width + xx;
            // Source-over on premultiplied greyscale: a faint grain must not
            // recolour an opaque grain already drawn at the same pixel.
            int src = (int)(255 * alpha * k * k + .5);
            if (src == 0) continue;
            int dst = pixels[index], remain = 255 - src;
            int a = src + ((int)((uint)dst >> 24) * remain + 127) / 255;
            int grey = (tone * src + (dst & 255) * remain + 127) / 255;
            pixels[index] = (a << 24) | (grey * 0x010101);
        }
    }

    public void Draw(Graphics g, float scale, float level, float rhythm, float accent, bool dark)
    {
        if (disposed || !visible || g == null || scale <= 0) return;
        double now = clock();
        if (now >= fadeAt + FadeTime) { visible = false; return; }
        double dt = Math.Max(0, Math.Min(.10, now - last));
        last = now;
        if (live) UpdateRidge(now, dt, Unit(level), Unit(rhythm), Unit(accent));
        double target = dark ? 255 : 6;
        shade = shade < 0 ? target : shade + (target - shade) * (1 - Math.Exp(-dt / .05));
        ink = (int)Math.Round(shade);
        int w = Math.Max(1, (int)(CanvasWidth * scale + .5)), h = Math.Max(1, (int)(CanvasHeight * scale + .5));
        if (layer == null || w != width || h != height)
        {
            if (layer != null) layer.Dispose();
            layer = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            pixels = new int[w * h]; width = w; height = h;
        }
        Array.Clear(pixels, 0, pixels.Length);
        Move(now, dt, scale);
        BitmapData data = layer.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, layer.PixelFormat);
        try { Marshal.Copy(pixels, 0, data.Scan0, pixels.Length); }
        finally { layer.UnlockBits(data); }
        g.DrawImageUnscaled(layer, 0, 0);
    }

    public void Dispose()
    {
        disposed = true;
        visible = false;
        if (layer != null) layer.Dispose();
        layer = null; pixels = null;
    }
}
