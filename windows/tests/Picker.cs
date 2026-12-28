// ============================================================================
//  Picker.cs -- off-screen behavior check for the UniversalDialog model
//  picker (test-first: ModelProbe.cs / ModelPicker.cs land in parallel).
//
//  Target environment: C# 5 / .NET Framework 4.x / Windows, x64, STA.
//  Built and run through check-picker.ps1 (csc /main:Picker over
//  windows\*.cs + this file). The shell script is a compile-and-run
//  wrapper ONLY -- every verification lives in this file, so the main
//  check is never a shell script.
//
//  Everything stays local and fake:
//    * a temporary TcpListener-based fake service is bound to 127.0.0.1
//      on a random free port inside this process (no external network);
//    * the dialog is built from a fully fake in-memory Prefs (custom
//      channel, loopback base URL, no key) -- Settings.Current and the
//      encrypted store are never loaded or saved;
//    * the window is parked OFF-SCREEN (-32000,-32000) and shown, never
//      on the user's desktop;
//    * only fake sentinel keys (sk-picker-*) are ever typed; no shell,
//      no child process, no audio device, no real configuration.
//
//  Verified contract (RED until the picker sources land -- today
//  slotMain.Model is a plain TextBox, so the shape gate fails first
//  with a precise message instead of a confusing hang):
//    1. shape: slotMain.Model must be an EDITABLE ComboBox (DropDown
//       style, free text allowed);
//    2. fill Key auto-fetch: BEFORE every one of the three key fills
//       the service URL must be EXACTLY the expected loopback address;
//       no request may leave before a key is typed; typing the key into
//       slotMain.Key (TextChanged, debounced) must GET {BaseUrl}/models
//       with the typed key as bearer;
//    3. candidates are exactly the returned items: the dropdown list
//       equals the /models response ids -- no placeholders, no merges,
//       and hand-typed text never becomes an item;
//    4. after a successful auto-fetch, re-expanding the dropdown must
//       NOT dispatch a duplicate request;
//    5. clicking the group's refresh button dispatches a NEW request
//       with the current key, REPLACES the candidates with the new
//       response items and PRESERVES the hand-typed text (and the key);
//    6. dropdown selection keeps the key: picking a fetched model from
//       the MODEL dropdown must not clear the typed key (the PLATFORM
//       dropdown clears the key by design -- the model dropdown must
//       not);
//    7. changing the service address clears the old key (the rule the
//       dialog already enforces), and a stale slow /models reply for an
//       abandoned address must never overwrite the newer dropdown
//       contents, the key or the address;
//    8. switching BACK to the first loopback address restores its
//       remembered key (KeyMain) and the previously selected model,
//       drops the abandoned address's candidates and dispatches
//       NOTHING even when pumped past the debounce; the next expand
//       lazily dispatches EXACTLY ONE authenticated GET and succeeds
//       (candidates exactly the returned items, selection and key
//       intact, nothing more on close).
//
//  Exit codes: 0 all checks pass; 1 assertion failed; 2 watchdog fired
//  (a modal box or a stuck wait blocked the message pump).
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;

internal static class Picker
{
    // ---------- fake credentials and payloads (never real configuration) ----------

    private const string KeyMain = "sk-picker-main-7f4a";
    private const string KeyOld = "sk-picker-old-3d9c";
    private const string KeyNew = "sk-picker-new-5b1e";

    private static readonly string[] FirstIds = new string[]
        { "pk-alpha", "pk-beta", "pk-gamma" };
    private static readonly string[] RefreshIds = new string[]
        { "pk-refetch-1", "pk-refetch-2", "pk-refetch-3" };
    private static readonly string[] StaleIds = new string[]
        { "pk-stale-1", "pk-stale-2" };
    private static readonly string[] NewIds = new string[]
        { "pk-new-1", "pk-new-2" };

    private const string ManualModel = "pk-manual-9e2";   // hand-typed, never an item

    private const string FirstPath = "/v1/models";
    private const string OldPath = "/old/v1/models";
    private const string NewPath = "/new/v1/models";

    private const int SlowMs = 4000;          // stale old response delay
    private const int SettleShortMs = 1200;   // pre-key / expand settle window
    private const int SettleMs = 1500;        // post-selection settle window
    private const int ClearSettleMs = 400;    // address-change clear settle
    private const int FetchWaitMs = 20000;    // generous debounce + fetch budget
    private const int StaleExtraMs = 1500;    // margin after the slow delay
    private const int RestoreRideMs = 5000;   // ride past the debounce on switch-back
    private const int WatchdogMs = 150000;    // hard stop for unattended runs
    private const int OffScreenX = -32000;    // off-screen parking spot
    private const int OffScreenY = -32000;

    // ---------- process state ----------

    private static FakeServer server;
    private static Form dialog;
    private static TextBox keyBox;
    private static TextBox urlBox;
    private static ComboBox modelCombo;

    // ---------- tiny assert helpers (same style as Providers.cs) ----------

    private static void Check(bool valid, string label)
    {
        if (!valid) { throw new Exception(label); }
    }

    private static void Pass(string label)
    {
        Console.WriteLine("[PASS] " + label);
    }

    // ---------- progress tracing ----------

    private static Stopwatch runClock;
    private static volatile string lastTrace = "";

    // One-line progress marker: goes to stdout and stays behind for the
    // watchdog / failure report (progress and elapsed time).
    private static void Trace(string label)
    {
        long elapsed = runClock != null ? runClock.ElapsedMilliseconds : 0;
        string line = "[TRACE] " + label + " @" + elapsed + "ms";
        lastTrace = line;
        Console.WriteLine(line);
    }

    // ---------- message pump helpers ----------

    // Pump messages for a fixed duration (lets WinForms timers, posted
    // continuations and marshaled invokes run on the STA UI thread); every
    // pump logs what it waited for, what it cost and the request count.
    private static void PumpFor(int durationMs, string what)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < durationMs)
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
        Application.DoEvents();
        Trace("pump " + durationMs + "ms for " + what + " took "
            + clock.ElapsedMilliseconds + "ms, requests="
            + (server != null ? server.Requests().Count : 0));
    }

    // Pump until condition() turns true or the timeout expires; the wait
    // logs its purpose, outcome, actual duration and the request count.
    private static bool PumpUntil(Func<bool> condition, int timeoutMs, string what)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            Application.DoEvents();
            if (condition()) { break; }
            Thread.Sleep(20);
        }
        Application.DoEvents();
        bool result = condition();
        Trace("wait up to " + timeoutMs + "ms for " + what + " -> "
            + (result ? "MET" : "TIMEOUT") + " after " + clock.ElapsedMilliseconds
            + "ms, requests=" + (server != null ? server.Requests().Count : 0));
        return result;
    }

    // ---------- fake service (temporary 127.0.0.1 random-port TcpListener) ----------

    private sealed class FakeRoute
    {
        public int Status;
        public string Body;
        public int DelayMs;
        public string Authorization;   // required bearer; empty accepts any
    }

    private sealed class FakeRequest
    {
        public int Sequence;
        public string Method;
        public string Path;
        public string Authorization;
    }

    private sealed class FakeServer
    {
        private const int HeadMaxBytes = 64 * 1024;
        private const int BodyMaxBytes = 1024 * 1024;   // drained, never inspected
        private const int IoTimeoutMs = 30000;

        private readonly TcpListener listener;
        private readonly object gate = new object();
        private readonly List<FakeRequest> requests = new List<FakeRequest>();
        private readonly Dictionary<string, FakeRoute> routes =
            new Dictionary<string, FakeRoute>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> responded =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private volatile bool stopping;
        private int sequence;
        private readonly Thread acceptLoop;

        public FakeServer()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);   // random free port
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptLoop = new Thread(AcceptWorker);
            acceptLoop.IsBackground = true;
            acceptLoop.Start();
        }

        public int Port { get; private set; }

        // Maps (and re-maps) a path: calling Map again for the same path
        // replaces the route, so a later fetch can return a fresh list.
        public void Map(string path, int status, string body, int delayMs,
            string authorization)
        {
            FakeRoute route = new FakeRoute();
            route.Status = status;
            route.Body = body;
            route.DelayMs = delayMs;
            route.Authorization = authorization == null ? "" : authorization;
            lock (gate) { routes[path] = route; }
        }

        public List<FakeRequest> Requests()
        {
            lock (gate) { return new List<FakeRequest>(requests); }
        }

        // Diagnostics only: how many responses were (attempted to be)
        // delivered for a path, including 401/404 answers.
        public int RespondedCount(string path)
        {
            lock (gate)
            {
                int count;
                if (responded.TryGetValue(path, out count)) { return count; }
                return 0;
            }
        }

        public void Stop()
        {
            stopping = true;
            try { listener.Stop(); }
            catch (Exception) { }
        }

        private void AcceptWorker()
        {
            while (!stopping)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (Exception) { break; }   // Stop() closes the listener
                Thread worker = new Thread(delegate() { Serve(client); });
                worker.IsBackground = true;
                worker.Start();
            }
        }

        private void Serve(TcpClient client)
        {
            try
            {
                client.ReceiveTimeout = IoTimeoutMs;
                client.SendTimeout = IoTimeoutMs;
                NetworkStream stream = client.GetStream();
                string head = ReadHead(stream);
                string[] lines = head.Split(
                    new string[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) { return; }
                string[] requestLine = lines[0].Split(' ');
                string method = requestLine.Length > 0 ? requestLine[0] : "";
                string path = requestLine.Length > 1 ? requestLine[1] : "";
                string authorization = "";
                int contentLength = 0;
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon <= 0) { continue; }
                    string name = lines[i].Substring(0, colon).Trim().ToLowerInvariant();
                    string value = lines[i].Substring(colon + 1).Trim();
                    if (name == "authorization") { authorization = value; }
                    else if (name == "content-length")
                    {
                        int parsed;
                        if (int.TryParse(value, out parsed)
                            && parsed >= 0 && parsed <= BodyMaxBytes)
                        {
                            contentLength = parsed;
                        }
                    }
                }
                if (contentLength > 0) { ReadExact(stream, contentLength); }

                // Record BEFORE responding: once the caller sees the record the
                // request has dispatched, even while the answer is still held
                // back behind route.DelayMs.
                FakeRequest record = new FakeRequest();
                record.Sequence = Interlocked.Increment(ref sequence);
                record.Method = method;
                record.Path = path;
                record.Authorization = authorization;
                lock (gate) { requests.Add(record); }

                FakeRoute route;
                lock (gate)
                {
                    if (!routes.TryGetValue(path, out route)) { route = null; }
                }
                if (route == null)
                {
                    Respond(stream, 404, "{\"error\":\"picker no route\"}");
                    BumpResponded(path);
                    return;
                }
                if (route.Authorization.Length > 0
                    && !string.Equals(authorization, route.Authorization,
                        StringComparison.Ordinal))
                {
                    Respond(stream, 401,
                        "{\"error\":\"picker expects its own bearer key\"}");
                    BumpResponded(path);
                    return;
                }
                if (route.DelayMs > 0) { Thread.Sleep(route.DelayMs); }
                Respond(stream, route.Status, route.Body);
                BumpResponded(path);
            }
            catch (Exception)
            {
                // Client aborts (e.g. a cancelled stale fetch) are expected.
            }
            finally
            {
                try { client.Close(); }
                catch (Exception) { }
            }
        }

        private void BumpResponded(string path)
        {
            lock (gate)
            {
                int count;
                responded.TryGetValue(path, out count);
                responded[path] = count + 1;
            }
        }

        // Read byte-at-a-time until the blank line; never over-reads the body.
        private static string ReadHead(NetworkStream stream)
        {
            MemoryStream buffer = new MemoryStream();
            int b1 = 0, b2 = 0, b3 = 0, b4 = 0;
            while (buffer.Length < HeadMaxBytes)
            {
                int value = stream.ReadByte();
                if (value < 0) { break; }
                b1 = b2; b2 = b3; b3 = b4; b4 = value;
                buffer.WriteByte((byte)value);
                if (b1 == 13 && b2 == 10 && b3 == 13 && b4 == 10) { break; }
            }
            return Encoding.ASCII.GetString(buffer.ToArray());
        }

        private static byte[] ReadExact(NetworkStream stream, int length)
        {
            byte[] data = new byte[length];
            int filled = 0;
            while (filled < length)
            {
                int read = stream.Read(data, filled, length - filled);
                if (read <= 0) { break; }
                filled += read;
            }
            return data;
        }

        private static void Respond(NetworkStream stream, int status, string body)
        {
            byte[] payload = Encoding.UTF8.GetBytes(body);
            string header = "HTTP/1.1 " + status + " " + ReasonOf(status) + "\r\n"
                + "Content-Type: application/json\r\n"
                + "Content-Length: " + payload.Length + "\r\n"
                + "Connection: close\r\n"
                + "\r\n";
            byte[] head = Encoding.ASCII.GetBytes(header);
            stream.Write(head, 0, head.Length);
            stream.Write(payload, 0, payload.Length);
            stream.Flush();
        }

        private static string ReasonOf(int status)
        {
            if (status == 200) { return "OK"; }
            if (status == 401) { return "Unauthorized"; }
            if (status == 404) { return "Not Found"; }
            return "Status";
        }
    }

    // ---------- OpenAI-style /models payload ----------

    private static string ModelsJson(string[] ids)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("{\"object\":\"list\",\"data\":[");
        for (int i = 0; i < ids.Length; i++)
        {
            if (i > 0) { sb.Append(","); }
            sb.Append("{\"id\":\"").Append(ids[i])
                .Append("\",\"object\":\"model\",\"owned_by\":\"picker\"}");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    // ---------- request lookup ----------

    // First request after the snapshot mark that hit path with the exact
    // bearer; 401 strays from empty-key dispatches never match.
    private static FakeRequest FindSince(int mark, string path, string authorization)
    {
        List<FakeRequest> all = server.Requests();
        for (int i = mark; i < all.Count; i++)
        {
            if (string.Equals(all[i].Path, path, StringComparison.OrdinalIgnoreCase)
                && string.Equals(all[i].Authorization, authorization,
                    StringComparison.Ordinal))
            {
                return all[i];
            }
        }
        return null;
    }

    // ---------- combo inspection ----------

    private static string ComboItemText(ComboBox combo, int index)
    {
        object item = combo.Items[index];
        return item == null ? "" : item.ToString();
    }

    private static int Occurrences(ComboBox combo, string id)
    {
        int count = 0;
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (string.Equals(ComboItemText(combo, i), id, StringComparison.Ordinal))
            {
                count++;
            }
        }
        return count;
    }

    // Candidates are EXACTLY the returned items: same count, every id
    // exactly once -- no placeholders, no merges, no strays.
    private static bool HasExactlyOnce(ComboBox combo, string[] ids)
    {
        if (combo == null || combo.Items.Count != ids.Length) { return false; }
        for (int i = 0; i < ids.Length; i++)
        {
            if (Occurrences(combo, ids[i]) != 1) { return false; }
        }
        return true;
    }

    private static string JoinIds(string[] ids)
    {
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < ids.Length; i++)
        {
            if (i > 0) { sb.Append(", "); }
            sb.Append(ids[i]);
        }
        return sb.ToString();
    }

    // ---------- dialog plumbing (reflection on the private Slot shape) ----------

    private static object SlotMainOf(Form form)
    {
        FieldInfo field = typeof(UniversalDialog).GetField("slotMain",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Check(field != null,
            "UniversalDialog must keep the private slotMain field (main group)");
        object slot = field.GetValue(form);
        Check(slot != null, "slotMain must be initialized by the constructor");
        return slot;
    }

    private static Control SlotControl(object slot, string fieldName, string describe)
    {
        FieldInfo field = slot.GetType().GetField(fieldName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Check(field != null, "Slot." + fieldName + " must exist (" + describe + ")");
        object value = field.GetValue(slot);
        Check(value != null, "Slot." + fieldName + " must be initialized");
        Control control = value as Control;
        Check(control != null,
            "Slot." + fieldName + " must be a control, saw "
            + (value == null ? "(null)" : value.GetType().Name));
        return control;
    }

    private static Button FindButtonIn(Control root)
    {
        foreach (Control child in root.Controls)
        {
            Button button = child as Button;
            if (button != null) { return button; }
            Button nested = FindButtonIn(child);
            if (nested != null) { return nested; }
        }
        return null;
    }

    // The refresh affordance lives in the main slot group: climb from the
    // model combo to its top-level container on the dialog and return the
    // first Button inside it (the slot group had no buttons before the
    // picker landed, so any Button there is the refresh button).
    private static Button FindRefreshButton()
    {
        Control group = modelCombo;
        while (group != null && group.Parent != dialog)
        {
            group = group.Parent;
        }
        Check(group != null, "the model picker must sit inside the main group box");
        Button button = FindButtonIn(group);
        Check(button != null,
            "the main group must expose a refresh button next to the model picker");
        return button;
    }

    // ------------------------------------------------------------------
    //  The check itself.
    // ------------------------------------------------------------------
    private static void RunAll(Stopwatch clock)
    {
        runClock = clock;

        // ---------- 0. host + fake loopback service ----------

        Check(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA,
            "the check must run on an STA thread");
        Trace("run begin on STA (no real configuration is ever loaded)");

        server = new FakeServer();
        string root = "http://127.0.0.1:" + server.Port;
        server.Map(FirstPath, 200, ModelsJson(FirstIds), 0, "Bearer " + KeyMain);
        server.Map(OldPath, 200, ModelsJson(StaleIds), SlowMs, "Bearer " + KeyOld);
        server.Map(NewPath, 200, ModelsJson(NewIds), 0, "Bearer " + KeyNew);
        Pass("fake service on 127.0.0.1:" + server.Port
            + " (random port, loopback only, per-route bearer keys)");

        // ---------- 1. off-screen dialog from a fake Prefs ----------

        Prefs prefs = new Prefs();
        prefs.Main = new Channel("custom", null, root + "/v1", "");
        prefs.Backup = null;
        prefs.Editor = null;
        prefs.Workspace = "";
        prefs.Live = false;
        prefs.Polish = false;

        Application.EnableVisualStyles();
        dialog = new UniversalDialog(prefs);   // fake in-memory Prefs only;
        dialog.StartPosition = FormStartPosition.Manual;
        dialog.Location = new Point(OffScreenX, OffScreenY);
        dialog.Show();                          // shown, parked off-screen
        Check(dialog.Visible, "the dialog must stay shown off-screen");
        Pass("dialog shown off-screen (" + OffScreenX + "," + OffScreenY
            + ") from a fake Prefs (custom channel, loopback URL, no key)");

        // ---------- 2. shape gate: Model must be an EDITABLE ComboBox ----------

        object slotMain = SlotMainOf(dialog);
        Control keyControl = SlotControl(slotMain, "Key", "the API key input");
        keyBox = keyControl as TextBox;
        Check(keyBox != null, "slotMain.Key must stay a TextBox, saw "
            + keyControl.GetType().Name);
        Control urlControl = SlotControl(slotMain, "Url", "the service address input");
        urlBox = urlControl as TextBox;
        Check(urlBox != null, "slotMain.Url must stay a TextBox, saw "
            + urlControl.GetType().Name);
        Control modelControl = SlotControl(slotMain, "Model", "the model picker");
        modelCombo = modelControl as ComboBox;
        Check(modelCombo != null,
            "slotMain.Model must be a ComboBox (the editable model picker), saw "
            + modelControl.GetType().Name);
        Check(modelCombo.DropDownStyle == ComboBoxStyle.DropDown,
            "slotMain.Model must be an EDITABLE ComboBox (DropDown style), saw "
            + modelCombo.DropDownStyle);
        Pass("shape: slotMain.Model is an editable ComboBox");

        // ---------- 3. behavior 1: fill Key -> debounced GET /models ----------

        Trace("stage 3: settle before the first key fill");
        PumpFor(SettleShortMs, "pre-key settle");   // nothing typed yet: no TextChanged ever fired
        Check(server.Requests().Count == 0,
            "no request may leave before an API key is typed (the fetch is keyed)");
        Check(string.Equals(urlBox.Text, root + "/v1", StringComparison.Ordinal),
            "before the first key fill the URL must be exactly the expected "
            + "loopback address, saw \"" + urlBox.Text + "\"");

        int mark = server.Requests().Count;
        keyBox.Text = KeyMain;   // fill #1: raises TextChanged -> debounce -> fetch
        bool dispatched = PumpUntil(delegate
        {
            return FindSince(mark, FirstPath, "Bearer " + KeyMain) != null;
        }, FetchWaitMs, "GET " + FirstPath + " after key fill #1");
        Check(dispatched, "typing the API key must auto-fetch GET " + FirstPath
            + " (debounced) with the typed key as bearer");
        FakeRequest firstLeg = FindSince(mark, FirstPath, "Bearer " + KeyMain);
        Check(firstLeg.Method == "GET",
            "the model fetch must be a GET, saw " + firstLeg.Method);

        bool populated = PumpUntil(delegate
        {
            return HasExactlyOnce(modelCombo, FirstIds);
        }, FetchWaitMs, "candidates exactly " + JoinIds(FirstIds));
        Check(populated, "the candidates must be EXACTLY the fetched items");
        Pass("fill Key auto-fetch: GET " + FirstPath + " with the typed bearer, "
            + "candidates exactly " + JoinIds(FirstIds));

        // ---------- 3b. re-expand after success: no duplicate request ----------

        Trace("stage 3b: re-expand after a fresh fetch");
        int expandMark = server.Requests().Count;
        modelCombo.DroppedDown = true;    // the user expands the dropdown again
        PumpFor(SettleShortMs, "expand-open settle");
        modelCombo.DroppedDown = false;
        PumpFor(SettleShortMs, "expand-close settle");
        Check(server.Requests().Count == expandMark,
            "re-expanding the dropdown after a successful fetch must NOT "
            + "dispatch a duplicate request");
        Pass("re-expand after success: no duplicate request");

        // ---------- 3c. refresh: new request, exact candidates, manual text kept ----------

        Trace("stage 3c: hand-typing \"" + ManualModel + "\" before refresh");
        modelCombo.Text = ManualModel;   // the user hand-types a model name
        PumpFor(SettleShortMs, "hand-typed settle");  // let any text reaction settle first
        Check(HasExactlyOnce(modelCombo, FirstIds),
            "hand-typing a model name must not touch the candidate list "
            + "(hand-typed text never becomes an item)");

        // The service now returns a different list: the refresh must REPLACE
        // the candidates with whatever comes back.
        server.Map(FirstPath, 200, ModelsJson(RefreshIds), 0, "Bearer " + KeyMain);

        int refreshMark = server.Requests().Count;
        Button refreshButton = FindRefreshButton();
        refreshButton.PerformClick();    // the user clicks refresh
        bool refreshDispatched = PumpUntil(delegate
        {
            return FindSince(refreshMark, FirstPath, "Bearer " + KeyMain) != null;
        }, FetchWaitMs, "the refresh GET after the click");
        Check(refreshDispatched, "clicking refresh must dispatch a NEW GET "
            + FirstPath + " with the current key");

        bool refreshed = PumpUntil(delegate
        {
            return HasExactlyOnce(modelCombo, RefreshIds);
        }, FetchWaitMs, "candidates exactly " + JoinIds(RefreshIds));
        Check(refreshed, "the refreshed candidates must be EXACTLY the "
            + "newly returned items (old list replaced)");
        Check(modelCombo.Text == ManualModel,
            "refreshing must PRESERVE the hand-typed model text");
        Check(keyBox.Text == KeyMain, "refreshing must keep the current key");
        Pass("refresh: new request dispatched, candidates replaced exactly, "
            + "hand-typed \"" + ManualModel + "\" and the key preserved");

        // ---------- 4. behavior 2: dropdown selection keeps the key ----------

        Trace("stage 4: selection; before: index=" + modelCombo.SelectedIndex
            + ", items=" + modelCombo.Items.Count + ", text=\"" + modelCombo.Text
            + "\"");
        int selectedBefore = modelCombo.SelectedIndex;
        Check(modelCombo.Items.Count >= 2,
            "the populated dropdown must offer at least two items");
        int targetIndex = selectedBefore == 0 ? 1 : 0;   // always a real change
        string targetText = ComboItemText(modelCombo, targetIndex);
        modelCombo.SelectedIndex = targetIndex;   // the user picks a fetched model
        PumpFor(SettleMs, "selection settle");    // let debounced side effects settle
        Trace("after selection: index=" + modelCombo.SelectedIndex
            + ", text=\"" + modelCombo.Text + "\"");
        Check(modelCombo.SelectedIndex == targetIndex
            && modelCombo.Text == targetText,
            "picking a fetched model must land in the editable combo");
        Check(keyBox.Text == KeyMain,
            "selecting a model from the dropdown must NOT clear the typed API key");
        Pass("dropdown selection keeps the key: picked \"" + targetText
            + "\" and the key survived");

        // append: second item -> hand-typed text -> first item again
        int secondIndex = 1;
        string secondText = ComboItemText(modelCombo, secondIndex);
        modelCombo.SelectedIndex = secondIndex;
        PumpFor(SettleMs, "second-item selection settle");
        Check(modelCombo.SelectedIndex == secondIndex
            && modelCombo.Text == secondText,
            "picking the second fetched model must land in the editable combo, saw \""
            + modelCombo.Text + "\"");
        Check(keyBox.Text == KeyMain,
            "picking the second model must NOT clear the typed API key");

        modelCombo.Text = ManualModel;
        PumpFor(SettleMs, "hand-typed text after selection settle");
        Check(modelCombo.Text == ManualModel,
            "hand-typing after a selection must keep the typed text, saw \""
            + modelCombo.Text + "\"");
        Check(keyBox.Text == KeyMain,
            "hand-typing a model after a selection must NOT clear the typed API key");

        int firstIndex = 0;
        string firstText = ComboItemText(modelCombo, firstIndex);
        modelCombo.SelectedIndex = firstIndex;
        PumpFor(SettleMs, "first-item reselection settle");
        Check(modelCombo.SelectedIndex == firstIndex
            && modelCombo.Text == firstText,
            "re-picking the first fetched model must land in the editable combo, saw \""
            + modelCombo.Text + "\"");
        Check(keyBox.Text == KeyMain,
            "re-picking the first model must NOT clear the typed API key");
        Pass("selection keeps the key across second item, hand-typed text and "
            + "first-item reselection");

        // Later stages expect the stage-4 target text; when targetIndex was
        // not 0 (first item), re-pick it instead of patching Text.
        if (targetIndex != 0)
        {
            modelCombo.SelectedIndex = targetIndex;
            PumpFor(SettleMs, "stage-4 target reselection settle");
            Check(modelCombo.SelectedIndex == targetIndex
                && modelCombo.Text == targetText,
                "re-picking the stage-4 target model must restore its text, saw \""
                + modelCombo.Text + "\"");
            Check(keyBox.Text == KeyMain,
                "re-picking the stage-4 target model must NOT clear the typed API key");
        }

        // ---------- 5. address change + stale slow response ----------

        Trace("stage 5: switching to the slow old address");
        int markOld = server.Requests().Count;
        urlBox.Text = root + "/old/v1";   // move to the slow old address first
        PumpFor(ClearSettleMs, "address-change clear settle (old)");  // the clear rule runs on the change
        Check(keyBox.Text.Length == 0,
            "changing the service address must CLEAR the old key (it belongs "
            + "to the previous address)");
        Check(string.Equals(urlBox.Text, root + "/old/v1", StringComparison.Ordinal),
            "before the second key fill the URL must be exactly the expected "
            + "loopback address, saw \"" + urlBox.Text + "\"");
        keyBox.Text = KeyOld;   // fill #2: fresh key -> fetch against /old/v1/models
        bool oldDispatched = PumpUntil(delegate
        {
            return FindSince(markOld, OldPath, "Bearer " + KeyOld) != null;
        }, FetchWaitMs, "GET " + OldPath + " after key fill #2");
        Check(oldDispatched,
            "the old address must be fetched after its own key is typed");
        long oldDispatchElapsed = clock.ElapsedMilliseconds;

        int markNew = server.Requests().Count;
        urlBox.Text = root + "/new/v1";   // user moves on; old reply still in flight
        PumpFor(ClearSettleMs, "address-change clear settle (new)");
        Check(keyBox.Text.Length == 0,
            "changing the service address must clear the typed key before "
            + "re-entry");
        Check(string.Equals(urlBox.Text, root + "/new/v1", StringComparison.Ordinal),
            "before the third key fill the URL must be exactly the expected "
            + "loopback address, saw \"" + urlBox.Text + "\"");
        keyBox.Text = KeyNew;   // fill #3: re-typed key for the new address
        bool newApplied = PumpUntil(delegate
        {
            return HasExactlyOnce(modelCombo, NewIds);
        }, FetchWaitMs, "candidates exactly " + JoinIds(NewIds));
        Check(newApplied, "the new address list must REPLACE the candidates "
            + "exactly (no cross-address merging)");
        FakeRequest newLeg = FindSince(markNew, NewPath, "Bearer " + KeyNew);
        Check(newLeg != null && newLeg.Method == "GET",
            "the new fetch must be a GET");
        Check(keyBox.Text == KeyNew,
            "the new fetch must ride on the re-typed key");

        // Ride out the stale window: the slow old reply becomes deliverable
        // SlowMs + margin after its dispatch; keep pumping so a late UI
        // continuation can run.
        long staleDeadline = oldDispatchElapsed + SlowMs + StaleExtraMs;
        while (clock.ElapsedMilliseconds < staleDeadline)
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
        Application.DoEvents();
        Trace("stale window ridden out (deadline " + staleDeadline
            + "ms from run start), requests=" + server.Requests().Count);

        if (server.RespondedCount(OldPath) > 0)
        {
            Console.WriteLine("[NOTE] the old route answered during the window; "
                + "the guard must have discarded the stale reply.");
        }
        else
        {
            Console.WriteLine("[NOTE] the old route never answered back (the "
                + "stale fetch was likely cancelled on the address switch); "
                + "the guard held trivially.");
        }

        Check(HasExactlyOnce(modelCombo, NewIds),
            "after the stale window the candidates must still be EXACTLY the "
            + "new list (the stale models must never leak in)");
        Check(keyBox.Text == KeyNew,
            "the stale response must not disturb the re-typed key");
        Check(urlBox.Text == root + "/new/v1",
            "the stale response must not roll the address back");
        Pass("address change cleared the old key twice; stale slow response "
            + "never overwrote the new candidates, the key or the address");

        // ---------- 6. switch back to the first address: restore + lazy expand ----------

        Trace("stage 6: switching back to the first address");
        int switchMark = server.Requests().Count;
        urlBox.Text = root + "/v1";   // back to the FIRST loopback address
        PumpFor(ClearSettleMs, "switch-back clear + restore settle");
        Check(string.Equals(urlBox.Text, root + "/v1", StringComparison.Ordinal),
            "after switching back the URL must be exactly the first loopback "
            + "address, saw \"" + urlBox.Text + "\"");
        Check(keyBox.Text == KeyMain,
            "switching back to the first address must RESTORE its remembered "
            + "key, saw \"" + keyBox.Text + "\"");
        Check(modelCombo.Text == targetText,
            "switching back must RESTORE the previously selected model, saw \""
            + modelCombo.Text + "\"");
        for (int i = 0; i < NewIds.Length; i++)
        {
            Check(Occurrences(modelCombo, NewIds[i]) == 0,
                "the abandoned address's candidate \"" + NewIds[i]
                + "\" must be gone after the switch-back");
        }
        PumpFor(RestoreRideMs, "debounce ride after switch-back");   // ride past any debounce
        Check(server.Requests().Count == switchMark,
            "the switch-back restore must be offline: pumped past the "
            + "debounce with NO new request");
        Pass("switch-back: KeyMain and the selected model restored, old "
            + "candidates gone, no auto refetch");

        // The next expand lazily re-fetches: EXACTLY ONE GET, and it
        // succeeds.
        int restoreExpandMark = server.Requests().Count;
        modelCombo.DroppedDown = true;   // the user expands the dropdown again
        bool expandFetch = PumpUntil(delegate
        {
            return server.Requests().Count > restoreExpandMark;
        }, FetchWaitMs, "the lazy expand GET");
        Check(expandFetch,
            "expanding the dropdown after the restore must lazily dispatch "
            + "its GET");
        PumpFor(SettleShortMs, "expand duplicate-window settle");   // a duplicate trigger would land here
        Check(server.Requests().Count == restoreExpandMark + 1,
            "the expand must dispatch EXACTLY ONE request");
        FakeRequest expandLeg = server.Requests()[restoreExpandMark];
        Check(expandLeg.Method == "GET"
            && string.Equals(expandLeg.Path, FirstPath,
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(expandLeg.Authorization, "Bearer " + KeyMain,
                StringComparison.Ordinal),
            "the lazy expand fetch must be an authenticated GET " + FirstPath
            + " with the restored key");
        bool expandOk = PumpUntil(delegate
        {
            return HasExactlyOnce(modelCombo, RefreshIds);
        }, FetchWaitMs, "candidates exactly " + JoinIds(RefreshIds) + " after the expand GET");
        Check(expandOk, "the lazy expand fetch must SUCCEED: candidates "
            + "exactly the returned items");
        Check(modelCombo.Text == targetText,
            "the restored selection must survive the lazy fetch");
        Check(keyBox.Text == KeyMain,
            "the restored key must survive the lazy fetch");
        modelCombo.DroppedDown = false;
        PumpFor(SettleShortMs, "expand-close settle");
        Check(server.Requests().Count == restoreExpandMark + 1,
            "closing the dropdown must not dispatch anything more");
        Pass("expand after restore: exactly one GET, succeeded, selection "
            + "and key intact");
    }

    // ------------------------------------------------------------------
    //  Entry point.
    // ------------------------------------------------------------------
    // Full failure report: exception type, message, stack trace, the inner
    // chain and the last progress line, so a red run pinpoints itself.
    private static void ReportFailure(Exception ex)
    {
        Console.Error.WriteLine("Picker FAILED: "
            + (ex != null ? ex.GetType().FullName : "(null)") + ": "
            + (ex != null ? ex.Message : ""));
        if (ex != null && ex.StackTrace != null)
        {
            Console.Error.WriteLine(ex.StackTrace);
        }
        Exception inner = ex != null ? ex.InnerException : null;
        while (inner != null)
        {
            Console.Error.WriteLine("CAUSE: " + inner.GetType().FullName + ": "
                + inner.Message);
            if (inner.StackTrace != null)
            {
                Console.Error.WriteLine(inner.StackTrace);
            }
            inner = inner.InnerException;
        }
        Console.Error.WriteLine("Progress: " + lastTrace);
    }

    [STAThread]
    public static int Main()
    {
        // Route WinForms message-loop exceptions to the catch below instead
        // of the default modal ThreadExceptionDialog: a modal error box
        // stalls the pump and swallows the error until the watchdog kills
        // the run. Must be set before any control is created.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);

        // Async model refresh continuations must never overwrite UI controls
        // from a worker thread (a late cross-thread /models reply would
        // clobber the picker); make any cross-thread control access throw.
        Control.CheckForIllegalCrossThreadCalls = true;

        // Unattended safety net: a modal box or a stuck wait must turn into a
        // bounded failure instead of an infinite hang; it reports the last
        // progress line so the hang site is visible.
        Thread watchdog = new Thread(delegate()
        {
            Thread.Sleep(WatchdogMs);
            Console.Error.WriteLine("Picker FAILED: watchdog timeout after "
                + WatchdogMs + " ms (a modal box or a stuck wait blocked the "
                + "pump); last progress: " + lastTrace);
            Environment.Exit(2);
        });
        watchdog.IsBackground = true;
        watchdog.Start();

        Stopwatch clock = Stopwatch.StartNew();
        try
        {
            RunAll(clock);
            Console.WriteLine("Picker OK");
            return 0;
        }
        catch (Exception ex)
        {
            ReportFailure(ex);
            return 1;
        }
        finally
        {
            try
            {
                if (dialog != null)
                {
                    dialog.Close();
                    dialog.Dispose();
                }
            }
            catch (Exception) { }
            if (server != null) { server.Stop(); }
        }
    }
}
