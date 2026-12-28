// Compile alongside the application sources with /main:InkMotion for an offline test.
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;

internal static class InkMotion
{
    private static double now;
    private static void Check(bool valid, string label)
    {
        if (!valid) throw new Exception(label);
    }

    private static double Range(double[] a, int from, int to)
    {
        double lo = a[from], hi = a[from];
        for (int i = from; i < to; i++) { lo = Math.Min(lo, a[i]); hi = Math.Max(hi, a[i]); }
        return hi - lo;
    }

    private static int Visible(Bitmap b, bool white)
    {
        int n = 0;
        for (int y = 0; y < b.Height; y++)
        for (int x = 0; x < b.Width; x++)
        {
            Color c = b.GetPixel(x, y);
            if (c.A > 20 && (white ? c.R > 210 : c.R < 45)) n++;
        }
        return n;
    }

    private static PointF[] Positions(InkWave wave)
    {
        Array parts = (Array)typeof(InkWave).GetField("particles",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(wave);
        Type grain = parts.GetType().GetElementType();
        FieldInfo x = grain.GetField("X"), y = grain.GetField("Y");
        PointF[] result = new PointF[parts.Length];
        for (int i = 0; i < result.Length; i++)
        {
            object p = parts.GetValue(i);
            result[i] = new PointF((float)(double)x.GetValue(p), (float)(double)y.GetValue(p));
        }
        return result;
    }

    // Compare the final recognition frame's velocity with the next half second.
    private static void CheckCoasting(PointF[] prev, PointF[] start, PointF[] end)
    {
        int moving = 0, aligned = 0;
        for (int i = 0; i < prev.Length; i++)
        {
            double dx = start[i].X - prev[i].X, dy = start[i].Y - prev[i].Y;
            double ex = end[i].X - start[i].X, ey = end[i].Y - start[i].Y;
            double speed = Math.Sqrt(dx * dx + dy * dy), travel = Math.Sqrt(ex * ex + ey * ey);
            if (speed < .015) continue;
            moving++;
            if (travel > .01 && dx * ex + dy * ey > .96 * speed * travel) aligned++;
        }
        Console.WriteLine("Coasting along initial heading: {0}/{1}", aligned, moving);
        Check(moving > 100 && aligned > .9 * moving, "preserve each grain's heading");
    }

    private static int Band(Bitmap b, bool white, int from, int to)
    {
        int n = 0;
        for (int y = from; y < to; y++)
        for (int x = 0; x < b.Width; x++)
        {
            Color c = b.GetPixel(x, y);
            if (c.A > 20 && (white ? c.R > 210 : c.R < 45)) n++;
        }
        return n;
    }

    // Mean per-grain opacity read through reflection: silence releases
    // straight into Fade() (Scatter is inside), so the wrap-up must never
    // lift dim grains towards the waiting-state tone nor enlarge them.
    private static double MeanAlpha(InkWave wave)
    {
        Array parts = (Array)typeof(InkWave).GetField("particles",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(wave);
        Type grain = typeof(InkWave).GetNestedType("Particle", BindingFlags.NonPublic);
        FieldInfo alpha = grain.GetField("Alpha",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        double sum = 0;
        for (int i = 0; i < parts.Length; i++)
            sum += (double)alpha.GetValue(parts.GetValue(i));
        return sum / parts.Length;
    }

    private const int BackgroundColumns = 60, BackgroundRows = 30;

    private static byte[] Gray(int value)
    {
        byte[] grid = new byte[BackgroundColumns * BackgroundRows];
        for (int i = 0; i < grid.Length; i++) grid[i] = (byte)value;
        return grid;
    }

    private static byte[] SplitBackground(int left, int right)
    {
        byte[] grid = new byte[BackgroundColumns * BackgroundRows];
        for (int y = 0; y < BackgroundRows; y++)
        for (int x = 0; x < BackgroundColumns; x++)
            grid[y * BackgroundColumns + x] = (byte)(x < BackgroundColumns / 2 ? left : right);
        return grid;
    }

    private static double RedMean(Bitmap b, int x0, int x1, int y0, int y1, out int count)
    {
        long total = 0;
        count = 0;
        for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            Color c = b.GetPixel(x, y);
            if (c.A <= 30) continue;
            count++;
            total += c.R;
        }
        return count > 0 ? (double)total / count : -1;
    }

    private static void InkFrame(InkWave wave, Graphics g, Bitmap b, bool dark)
    {
        now += 1.0 / 60;
        g.Clear(Color.Transparent);
        wave.Draw(g, 1, .35f, .4f, 0, dark);
    }

    private static void InkFrames(InkWave wave, Graphics g, Bitmap b, int frames, bool dark)
    {
        for (int i = 0; i < frames; i++) InkFrame(wave, g, b, dark);
    }

    // Sample away from the split and the transparent canvas tips. A>30 excludes
    // antialiasing haze; R is the unpremultiplied grey level of the actual ink.
    private static void CheckSides(Bitmap b, bool leftWhite, bool rightWhite,
        string label, int minimumCoverage)
    {
        int nl, nr;
        double left = RedMean(b, 70, 180, 0, b.Height, out nl);
        double right = RedMean(b, 240, 350, 0, b.Height, out nr);
        Check(nl >= minimumCoverage && nr >= minimumCoverage, label + " pixel coverage");
        Check(leftWhite ? left > 200 : left >= 0 && left < 60,
            label + " left red=" + left.ToString("0.0"));
        Check(rightWhite ? right > 200 : right >= 0 && right < 60,
            label + " right red=" + right.ToString("0.0"));
    }

    // A moving crest can miss a single cell entirely. Inspect its target
    // directly, and use CheckSides for the rendered colours of wider regions.
    private static byte[] Targets(InkWave wave)
    {
        return (byte[])typeof(InkWave).GetField("cellTargets",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(wave);
    }

    private static void CheckCentreCell(InkWave wave, Graphics g, Bitmap b,
        bool white, string label)
    {
        InkFrame(wave, g, b, false);
        Check(Targets(wave)[15 * BackgroundColumns + 30] == (white ? 1 : 0), label);
    }

    private static void CheckOcclusion()
    {
        byte[] occ = Gray(0);
        for (int i = 12 * BackgroundColumns; i < 18 * BackgroundColumns; i++) occ[i] = 1;
        byte[] previous = null;
        foreach (byte[] expected in new byte[][] { Gray(100), Gray(155),
            SplitBackground(30, 225), SplitBackground(225, 30), Gray(120), Gray(130) })
        {
            byte[] sample = (byte[])expected.Clone();
            for (int i = 0; i < sample.Length; i++)
                if (occ[i] != 0) sample[i] = (byte)(255 - expected[i]);
            previous = VoiceHud.MergeBackground(sample, previous, occ);
            for (int i = 0; i < sample.Length; i++)
                Check(previous[i] == expected[i], "self-ink masking or background change");
        }
    }

    private static void CheckSampling(int width, int height)
    {
        // Real BGRA pixels: red and green have different luma. A white band
        // masks six rows of both halves, with a transparent drag zone elsewhere.
        int top = height * 12 / 30, end = height * 18 / 30;
        byte[] stage = new byte[width * height * 4];
        byte[] grid;
        using (Bitmap b = new Bitmap(width, height, PixelFormat.Format32bppArgb))
        {
            using (Graphics g = Graphics.FromImage(b))
            {
                g.Clear(Color.Red);
                g.FillRectangle(Brushes.Lime, width / 2, 0, width - width / 2, height);
                g.FillRectangle(Brushes.White, 0, top, width, end - top);
            }
            BitmapData data = b.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.ReadOnly, b.PixelFormat);
            try { grid = VoiceHud.SampleLuma(data); }
            finally { b.UnlockBits(data); }
        }
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            stage[(y * width + x) * 4 + 3] = (byte)(y >= top && y < end ? 16 : 1);
        byte[] occ = VoiceHud.InkOcclusion(stage, width, height);
        byte[] merged = VoiceHud.MergeBackground(grid, Gray(120), occ);
        for (int i = 0; i < merged.Length; i++)
        {
            bool covered = i / 60 >= 12 && i / 60 < 18;
            int luma = i % 60 < 30 ? 53 : 182;
            Check(occ[i] == (covered ? 1 : 0), "alpha probe coordinates");
            Check(grid[i] == (covered ? 255 : luma), "BGRA luma");
            Check(merged[i] == luma, "split under ink");
        }
    }

    private static void CheckBackgroundRegression()
    {
        using (InkWave wave = new InkWave(delegate { return now; }))
        using (Bitmap b = new Bitmap(420, 150))
        using (Graphics g = Graphics.FromImage(b))
        {
            wave.Begin();
            Check(Positions(wave).Length == 3101, "3101 particles");

            // Uniform grey includes both sides of the hysteresis band. Once
            // settled, 120/130 must retain the preceding black or white ink.
            wave.SetBackground(Gray(100));
            InkFrames(wave, g, b, 24, false);
            CheckSides(b, true, true, "uniform gray 100", 100);
            wave.SetBackground(Gray(120));
            InkFrames(wave, g, b, 12, false);
            CheckSides(b, true, true, "gray 120 keeps white", 100);
            wave.SetBackground(Gray(130));
            InkFrames(wave, g, b, 12, false);
            CheckSides(b, true, true, "gray 130 keeps white", 100);
            wave.SetBackground(Gray(155));
            InkFrames(wave, g, b, 12, false);
            CheckSides(b, false, false, "uniform gray 155", 100);
            wave.SetBackground(Gray(120));
            InkFrames(wave, g, b, 12, false);
            CheckSides(b, false, false, "gray 120 keeps black", 100);
            wave.SetBackground(Gray(130));
            InkFrames(wave, g, b, 12, false);
            CheckSides(b, false, false, "gray 130 keeps black", 100);

            // Both split orientations are real pixel checks, not particle-state
            // assertions: dark glass gets white ink and bright glass black ink.
            wave.SetBackground(SplitBackground(30, 225));
            InkFrames(wave, g, b, 18, false);
            CheckSides(b, true, false, "split dark/bright", 100);
            wave.SetBackground(SplitBackground(225, 30));
            InkFrames(wave, g, b, 18, false);
            CheckSides(b, false, true, "split bright/dark", 100);
            wave.SetBackground(Gray(124));
            InkFrames(wave, g, b, 12, true);
            CheckSides(b, false, false, "uniform gray clears old split", 100);

            // A single opposite cell is noise and must not recolour its ink;
            // a full column is structure and must still flip normally.
            byte[] grid = Gray(30);
            grid[15 * BackgroundColumns + 30] = 225;
            wave.SetBackground(grid);
            CheckCentreCell(wave, g, b, true, "isolated bright speck");
            grid = Gray(30);
            for (int y = 0; y < BackgroundRows; y++) grid[y * BackgroundColumns + 30] = 225;
            wave.SetBackground(grid);
            CheckCentreCell(wave, g, b, false, "bright structural strip");
            grid = Gray(225);
            grid[15 * BackgroundColumns + 30] = 30;
            wave.SetBackground(grid);
            CheckCentreCell(wave, g, b, false, "isolated dark speck");
            grid = Gray(225);
            for (int y = 0; y < BackgroundRows; y++) grid[y * BackgroundColumns + 30] = 30;
            wave.SetBackground(grid);
            CheckCentreCell(wave, g, b, true, "dark structural strip");

            // Null is the manual-mode contract: Draw's original dark argument
            // controls the whole canvas again, regardless of the last grid.
            wave.SetBackground(SplitBackground(30, 225));
            InkFrames(wave, g, b, 12, false);
            CheckSides(b, true, false, "auto before manual", 100);
            wave.SetBackground(null);
            InkFrames(wave, g, b, 18, false);
            CheckSides(b, false, false, "manual black restored", 100);
            InkFrames(wave, g, b, 18, true);
            CheckSides(b, true, true, "manual white restored", 100);

            // Re-recording clears per-cell history and every grain's old shade.
            // Therefore a swapped split and a fresh midpoint-grey sample take
            // their new colours on the first frame, without a stale cross-fade.
            wave.SetBackground(SplitBackground(30, 225));
            InkFrames(wave, g, b, 12, false);
            wave.Begin();
            wave.SetBackground(SplitBackground(225, 30));
            InkFrames(wave, g, b, 1, false);
            Check(Targets(wave)[0] == 0 && Targets(wave)[59] == 1, "re-record split");
            wave.Begin();
            wave.SetBackground(Gray(124));
            InkFrames(wave, g, b, 1, false);
            foreach (byte target in Targets(wave)) Check(target == 0, "re-record midpoint");
        }
    }

    public static void Main()
    {
        CheckSampling(252, 90);
        CheckSampling(315, 113);
        CheckSampling(504, 180);
        CheckOcclusion();
        CheckBackgroundRegression();
        Console.WriteLine("Background and auto ink OK");
        Check(VoiceHud.UseWhite(30, false) && !VoiceHud.UseWhite(225, true), "contrast");
        Check(VoiceHud.UseWhite(125, true) && !VoiceHud.UseWhite(125, false), "hysteresis");
        using (InkWave wave = new InkWave(delegate { return now; }))
        using (Bitmap b = new Bitmap(252, 90))
        using (Graphics g = Graphics.FromImage(b))
        {
            double[] ridge = (double[])typeof(InkWave).GetField("ridge",
                BindingFlags.Instance | BindingFlags.NonPublic).GetValue(wave);
            Action<int, float, bool> run = delegate(int frames, float level, bool white)
            {
                for (int i = 0; i < frames; i++)
                {
                    now += 1.0 / 60;
                    g.Clear(Color.Transparent);
                    wave.Draw(g, .6f, level, .4f, i == 0 && level > 0 ? .8f : 0, white);
                }
            };
            wave.Begin();
            run(36, .014f, false);
            double soft = Range(ridge, 0, ridge.Length);
            Check(soft > 8 && Visible(b, false) > 80, "soft/black");
            run(36, .14f, true);
            Check(Range(ridge, 0, ridge.Length) > soft * 1.4, "accent");
            // InkWave V2 tapers the travelling wave towards both ends.
            double body = Range(ridge, 39, 154);
            double left = Range(ridge, 0, 39), right = Range(ridge, 154, 193);
            Check(left > 1 && right > 1 && left < body && right < body, "tapered edges");
            Check(Math.Abs(ridge[0] - 75) < 1 && Math.Abs(ridge[192] - 75) < 1, "anchored tips");
            Check(Visible(b, true) > 100 && b.GetPixel(0, 0).A == 0, "white/transparent");
            run(60, 0, true);
            Check(Range(ridge, 0, ridge.Length) < 3 && Visible(b, true) > 30, "pause");
            run(22, .15f, true);
            wave.Scatter();
            wave.Fade();
            run(12, 0, true);
            Check(!wave.Finished && Visible(b, true) > 40, "fast result");
            wave.Begin();
            run(30, .05f, true);
            Check(!wave.Finished && Visible(b, true) > 80, "restart");
            wave.Scatter();
            run(89, 0, true);
            PointF[] prev = Positions(wave);
            run(1, 0, true);
            PointF[] startPos = Positions(wave);
            Check(!wave.Finished && Visible(b, true) > 30, "waiting");
            double a = MeanAlpha(wave);
            wave.Fade();
            run(27, 0, true);
            CheckCoasting(prev, startPos, Positions(wave));
            double c = MeanAlpha(wave);
            Check(c > .04 * a && c < .95 * a, "gradual opacity");
            Check(Band(b, true, b.Height / 3, b.Height * 2 / 3) > 10, "no hollow centre");
            run(48, 0, true);
            Check(wave.Finished && Visible(b, true) == 0, "fade");

            // The same transition must work while release velocities are high.
            wave.Begin();
            run(50, .17f, false);
            wave.Scatter();
            run(10, 0, false);
            prev = Positions(wave);
            run(1, 0, false);
            startPos = Positions(wave);
            wave.Fade();
            run(27, 0, false);
            CheckCoasting(prev, startPos, Positions(wave));

            // A silent release goes straight into Fade(), overlapping the
            // release scatter; from Fade() on the ink must only dim: no
            // grain growth, no lift towards the waiting-state tone.
            wave.Begin();
            run(48, 0, true);
            wave.Fade();
            double dim0 = MeanAlpha(wave);
            run(18, 0, true);
            Check(MeanAlpha(wave) < dim0, "fade never brightens");

            // At the same timestamp and final volume, a long pause and a
            // sustained phrase should leave different wave positions.
            double start = now;
            wave.Begin();
            run(120, .13f, false);
            run(30, .09f, false);
            double[] spoken = (double[])ridge.Clone();
            now = start;
            wave.Begin();
            run(120, 0, false);
            run(30, .09f, false);
            double delta = 0;
            for (int i = 0; i < ridge.Length; i++)
                delta += Math.Abs(spoken[i] - ridge[i]);
            Check(delta / ridge.Length > 1, "speech history drives motion");

            // Simulate a microphone reporting alternating high and low blocks.
            // Repeated reversals produce large changes in velocity relative
            // to the actual distance travelled by the carrier.
            wave.Begin();
            double[] last = new double[ridge.Length], speed = new double[ridge.Length];
            double distance = 0, change = 0;
            int turns = 0;
            for (int frame = 0; frame < 150; frame++)
            {
                now += 1.0 / 60;
                g.Clear(Color.Transparent);
                wave.Draw(g, .6f, frame % 4 < 2 ? .035f : .18f, .5f, 0, false);
                for (int j = 1; j < ridge.Length - 1; j++)
                {
                    double v = ridge[j] - last[j];
                    if (frame >= 30)
                    {
                        distance += Math.Abs(v);
                        change += Math.Abs(v - speed[j]);
                        if (Math.Abs(ridge[j] - 75) > 4 &&
                            (ridge[j] - ridge[j - 1]) * (ridge[j + 1] - ridge[j]) < 0) turns++;
                    }
                    speed[j] = v;
                    last[j] = ridge[j];
                }
            }
            Check(turns >= 6 * 120, "multiple visible crests and troughs");
            Check(distance > 100 && change < distance * .65, "smooth motion between audio blocks");

            // Adjacent grains have to orbit together. Independent random orbits
            // cancel out when measured across a short section of the ribbon.
            Array grains = (Array)typeof(InkWave).GetField("particles",
                BindingFlags.Instance | BindingFlags.NonPublic).GetValue(wave);
            Type grain = grains.GetType().GetElementType();
            FieldInfo kind = grain.GetField("Kind"), uField = grain.GetField("U");
            double minShift = 1000, maxShift = -1000;
            for (int k = 0; k < 32; k++)
            {
                run(4, .16f, false);
                PointF[] pos = Positions(wave);
                double shift = 0;
                int grainsInBand = 0;
                for (int i = 0; i < pos.Length; i++)
                {
                    object p = grains.GetValue(i);
                    if ((int)kind.GetValue(p) != 0) continue;
                    double u = (double)uField.GetValue(p);
                    if (Math.Abs(u - .5) > .025) continue;
                    shift += pos[i].X - (55 + 310 * u);
                    grainsInBand++;
                }
                Check(grainsInBand > 10, "main ribbon populated");
                shift /= grainsInBand;
                minShift = Math.Min(minShift, shift);
                maxShift = Math.Max(maxShift, shift);
            }
            Check(.6 * (maxShift - minShift) > 8, "visible shared rotation");

            // Continuous open-mouth speech, alternating volume and stress
            // every 83ms: once settled, the reflected roll must advance at a
            // steady per-frame speed (spread within 10% of its mean), and a
            // 100ms pause may only ease it down instead of halting outright.
            wave.Begin();
            FieldInfo rollField = typeof(InkWave).GetField("roll",
                BindingFlags.Instance | BindingFlags.NonPublic);
            double rollPrev = (double)rollField.GetValue(wave);
            double[] frameSpeed = new double[120];
            for (int t = 0; t < 210; t++)
            {
                now += 1.0 / 60;
                g.Clear(Color.Transparent);
                bool loud = t % 10 < 5;
                wave.Draw(g, .6f, loud ? .18f : .05f, .5f, loud ? .9f : 0, false);
                double rollNow = (double)rollField.GetValue(wave);
                if (t >= 90) frameSpeed[t - 90] = rollNow - rollPrev;
                rollPrev = rollNow;
            }
            double mean = 0, low = frameSpeed[0], high = frameSpeed[0];
            for (int i = 0; i < frameSpeed.Length; i++)
            {
                mean += frameSpeed[i];
                low = Math.Min(low, frameSpeed[i]);
                high = Math.Max(high, frameSpeed[i]);
            }
            mean /= frameSpeed.Length;
            double pauseVel = 0;
            for (int t = 0; t < 6; t++)
            {
                now += 1.0 / 60;
                g.Clear(Color.Transparent);
                wave.Draw(g, .6f, 0, 0, 0, false);
                double rollNow = (double)rollField.GetValue(wave);
                pauseVel = rollNow - rollPrev;
                rollPrev = rollNow;
            }
            Console.WriteLine("Roll {0:0.000}/frame, spread {1:0.0}%, after 100ms pause {2:0.0}%",
                mean, 100 * (high - low) / mean, 100 * pauseVel / mean);
            const double expectedRoll = 2.1 * 1.18 / 60.0;
            Check(Math.Abs(mean - expectedRoll) < .01 * expectedRoll, "steady speech roll rate");
            Check(high - low <= .10 * mean, "roll speed steady across volume and stress swings");
            Check(pauseVel > .75 * mean, "100ms pause eases the roll down, never halts it");
        }
        Console.WriteLine("InkMotion OK");
    }
}
