// Offline speech-presence check. Compile alongside the application sources
// with /main:Silence (C# 5, x64). No audio device, network, or files are used.
using System;
using System.Reflection;

internal static class Silence
{
    private const int SampleRate = 16000;

    private static short[] MakePcm(int durationMs)
    {
        return new short[(int)((long)durationMs * SampleRate / 1000)];
    }

    private static short ClampSample(double value)
    {
        int rounded = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        if (rounded > short.MaxValue) { rounded = short.MaxValue; }
        if (rounded < short.MinValue) { rounded = short.MinValue; }
        return (short)rounded;
    }

    // Wrap mono 16-bit PCM in a canonical 16 kHz WAV via the private
    // Microphone.BuildWav(byte[]) helper, invoked through reflection.
    private static byte[] BuildWav(short[] pcm)
    {
        byte[] raw = new byte[pcm.Length * 2];
        for (int i = 0; i < pcm.Length; i++)
        {
            int sample = pcm[i];
            raw[i * 2] = (byte)(sample & 0xFF);
            raw[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
        }

        MethodInfo method = typeof(Microphone).GetMethod(
            "BuildWav",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new Type[] { typeof(byte[]) },
            null);
        if (method == null || method.ReturnType != typeof(byte[]))
        {
            throw new Exception("Microphone.BuildWav(byte[]) was not found.");
        }
        return (byte[])method.Invoke(null, new object[] { raw });
    }

    // Add a vowel-like harmonic utterance with soft edges. peak is the peak
    // amplitude in 16-bit sample units before the harmonic normalization.
    private static void AddVoice(short[] pcm, int startMs, int durationMs,
        double f0, double peak, double phase)
    {
        const double EdgeSeconds = 0.025;
        const double HarmonicSum = 1.0 + 0.5 + 0.28 + 0.14;
        int start = startMs * SampleRate / 1000;
        int count = durationMs * SampleRate / 1000;
        double duration = durationMs / 1000.0;

        for (int i = 0; i < count; i++)
        {
            int index = start + i;
            if (index < 0 || index >= pcm.Length) { continue; }

            double t = i / (double)SampleRate;
            double env = 1.0;
            if (t < EdgeSeconds)
            {
                env = Math.Sin(0.5 * Math.PI * t / EdgeSeconds);
            }
            else if (t > duration - EdgeSeconds)
            {
                env = Math.Sin(0.5 * Math.PI * (duration - t) / EdgeSeconds);
            }
            // Gentle syllabic ripple keeps the utterance speech-like.
            env *= 0.9 + 0.1 * Math.Sin(2.0 * Math.PI * 5.0 * t + phase);

            double w = 2.0 * Math.PI * f0 * t + phase;
            double voice =
                Math.Sin(w)
                + 0.5 * Math.Sin(2.0 * w + 0.4)
                + 0.28 * Math.Sin(3.0 * w + 1.1)
                + 0.14 * Math.Sin(4.0 * w + 0.2);

            double value = peak * env * voice / HarmonicSum;
            pcm[index] = ClampSample(pcm[index] + value);
        }
    }

    private static void Expect(byte[] wav, bool expected, string label)
    {
        bool actual = Microphone.HasSpeech(wav);
        if (actual != expected)
        {
            throw new Exception(label + ": expected "
                + (expected ? "speech" : "no speech") + ", got "
                + (actual ? "speech" : "no speech"));
        }
        Console.WriteLine("[PASS] " + label + " -> "
            + (actual ? "speech" : "no speech"));
    }

    public static int Main()
    {
        try
        {
            // All-zero audio: 2.0 s of digital silence.
            short[] silence = MakePcm(2000);
            Expect(BuildWav(silence), false, "digital silence");

            // Constant nonzero DC offset: high energy, but no speech.
            short[] dc = MakePcm(2000);
            for (int i = 0; i < dc.Length; i++) { dc[i] = 2400; }
            Expect(BuildWav(dc), false, "DC offset");

            // Low-level deterministic broadband noise (peak +/-180, RMS ~104).
            short[] noise = MakePcm(2000);
            uint state = 0x12345678u;
            for (int i = 0; i < noise.Length; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                noise[i] = (short)((int)(state % 361u) - 180);
            }
            Expect(BuildWav(noise), false, "low-level noise");

            // One strong, damped 8 ms transient in an otherwise silent clip.
            short[] click = MakePcm(2000);
            int clickStart = 720 * SampleRate / 1000;
            int clickCount = 8 * SampleRate / 1000;
            for (int i = 0; i < clickCount; i++)
            {
                double t = i / (double)SampleRate;
                double value = 22000.0 * Math.Exp(-t / 0.002)
                    * Math.Sin(2.0 * Math.PI * 1100.0 * t);
                click[clickStart + i] = ClampSample(click[clickStart + i] + value);
            }
            Expect(BuildWav(click), false, "single click");

            short[] pulses = MakePcm(400);
            for (int i = 0; i < pulses.Length; i++)
                pulses[i] = (short)((i % 2 == 0 ? 1 : -1) * (i / 320 % 6 == 0 ? 300 : 80));
            Expect(BuildWav(pulses), false, "separated taps above a noise floor");
            for (int i = 0; i < 960; i++)
                pulses[i] = (short)(i % 2 == 0 ? 300 : -300);
            Expect(BuildWav(pulses), true, "three strong frames with a soft tail");

            // Short, quiet voiced utterance: 280 ms, peak ~3200 (soft speech).
            short[] soft = MakePcm(1000);
            AddVoice(soft, 360, 280, 185.0, 3200.0, 0.0);
            Expect(BuildWav(soft), true, "short soft speech");

            // Quiet 100 ms 205 Hz tone with a Hann envelope, starting at 50 ms.
            short[] quietTone = MakePcm(354);
            for (int i = 0; i < 1600; i++)
            {
                quietTone[800 + i] = (short)Math.Round(
                    280.0 * Math.Sin(2.0 * Math.PI * 205.0 * i / 16000.0)
                    * Math.Sin(Math.PI * i / 1600.0));
            }
            Expect(BuildWav(quietTone), true, "quiet 205 Hz tone");

            // One sentence in two voiced phrases separated by a 2.54 s pause.
            short[] sentence = MakePcm(4000);
            AddVoice(sentence, 200, 360, 165.0, 8000.0, 0.3);
            AddVoice(sentence, 3100, 440, 205.0, 8000.0, 1.1);
            Expect(BuildWav(sentence), true, "sentence with long pause");

            Console.WriteLine("Silence OK");
            return 0;
        }
        catch (Exception ex)
        {
            Exception cause = ex;
            if (ex is TargetInvocationException && ex.InnerException != null)
            {
                cause = ex.InnerException;
            }
            Console.Error.WriteLine("Silence FAILED: " + cause.Message);
            return 1;
        }
    }
}
