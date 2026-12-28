// Offline HUD quiet-path check. Compile alongside the application sources
// with /main:QuietHud (C# 5, x64). Drives a real VoiceHud through an STA
// message pump (a layered window appears briefly on screen): after
// Listening, Result("", false) must take the silent fade path (_quiet ==
// true via reflection) and hide within 1400 ms of message pumping, while
// an error result must keep its feedback visible past that window.
// Never calls Program, opens audio, or touches the network.
using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

internal static class QuietHud
{
    private const int QuietHideMs = 1400;   // quiet fade must hide within this window
    private const int ErrorStayMs = 1600;   // errors must outlast it (auto-hide is 3000 ms)

    private static void Check(bool valid, string label)
    {
        if (!valid) throw new Exception(label);
    }

    // Pump this thread's messages (the HUD's WinForms timer arrives as
    // WM_TIMER) until the hud hides or the deadline passes; returns elapsed ms.
    private static long PumpUntilHidden(VoiceHud hud, int deadlineMs)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (hud.Visible && watch.ElapsedMilliseconds < deadlineMs)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Application.DoEvents();
        return watch.ElapsedMilliseconds;
    }

    // Pump messages for a fixed observation window.
    private static void PumpFor(VoiceHud hud, int durationMs)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < durationMs)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Application.DoEvents();
    }

    [STAThread]
    public static int Main()
    {
        try
        {
            FieldInfo quietField = typeof(VoiceHud).GetField("_quiet",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Check(quietField != null, "VoiceHud._quiet field was not found.");
            using (VoiceHud hud = new VoiceHud())
            {
                // Quiet path: empty non-error result fades out silently.
                hud.Listening(IntPtr.Zero, null);
                Check(hud.Visible, "Listening must show the HUD.");
                hud.Result("", false);
                Check((bool)quietField.GetValue(hud),
                    "Result(\"\", false) must take the quiet path (_quiet == true).");
                long hiddenMs = PumpUntilHidden(hud, QuietHideMs);
                Check(!hud.Visible, "Quiet result must hide within 1400 ms of pumping.");
                Console.WriteLine("[PASS] quiet result hides after " + hiddenMs + " ms");

                // Error path: same sequence with error = true keeps feedback.
                hud.Listening(IntPtr.Zero, null);
                Check(hud.Visible, "Listening must show the HUD again.");
                hud.Result("识别失败：离线自检", true);
                Check(!(bool)quietField.GetValue(hud), "Errors must never take the quiet path.");
                PumpFor(hud, ErrorStayMs);
                Check(hud.Visible, "Error feedback must stay visible past 1400 ms.");
                Console.WriteLine("[PASS] error feedback still visible at 1600 ms");

                hud.Dismiss();
                Check(!hud.Visible, "Dismiss must hide the HUD.");
                Console.WriteLine("[PASS] dismiss hides");
            }
            Console.WriteLine("QuietHud OK");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("QuietHud FAILED: " + ex.Message);
            return 1;
        }
    }
}
