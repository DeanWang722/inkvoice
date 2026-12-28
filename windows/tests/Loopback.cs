// ============================================================================
//  Loopback.cs -- loopback integration check for the universal channel layer.
//
//  Target environment: C# 5 / .NET Framework 4.x / Windows, x64.
//  Built and run through check-loopback.ps1: the script copies every source
//  (this test included) into a temp directory, rewrites each
//  Environment.GetFolderPath(LocalApplicationData) expression -- one-line or
//  wrapped -- into an independent temp path literal, verifies that no
//  LocalApplicationData reference survives, compiles with /main:Loopback,
//  runs the patched build, and removes the temp copies afterwards. Global
//  type: internal static class Loopback, so it never collides with the
//  application entry point.
//
//  Everything in this check stays on loopback: a temporary TcpListener-based
//  fake HTTP service is bound to 127.0.0.1 on a random free port inside this
//  process. No external network is contacted, no real endpoint or user
//  configuration is read, and only fake loopback keys are used. Verified:
//
//    * Recognition.RunPair (main fails over to backup): the main channel
//      posts to /main/v1/audio/transcriptions and answers HTTP 500; the
//      backup channel posts to /backup/v1/audio/transcriptions and answers
//      200 with {"text":...}. RunPair must return the backup text, dispatch
//      exactly two legs, and each leg must carry its own channel key in the
//      Authorization header (per-request auth, never a client default).
//    * Per-key usage statistics: each dispatched leg records one request and
//      one audio second under its own key bucket (Usage.Today per key).
//    * Correction.Apply (correction): the editor channel posts the original
//      text to the loopback chat endpoint and gets the corrected text back
//      with digit runs preserved.
//    * Correction.Apply (timeout fallback): a stalled editor endpoint rides
//      out the 1200 ms hard limit and falls back to the ORIGINAL text.
//    * Blank-model fallback (old configs persist Model as the empty
//      string): in the ACTUAL request an OpenAI dictation leg falls back to
//      the preset default whisper-1 and an OpenAI correction leg to the
//      preset default chat model gpt-4o-mini, while a custom dictation leg
//      OMITS the model field entirely (custom has no preset default). Every
//      leg carries its own fake channel key and uploads the whole WAV; the
//      three extra legs extend the timing counters per platform column
//      (asr: 3 custom + 1 openai; correction: 2 custom + 1 openai) and add
//      no fourth stats file.
//    * ModelProbe.Fetch (model listing): the chat=true and the chat=false
//      fetches both issue GET {channel root}/v1/models on the loopback fake
//      service -- exactly that path, no query, no request body -- and each
//      request carries its own channel key in the Authorization header
//      (per-request auth, never a client-level default). The returned
//      "data[].id" list is deduplicated (exact duplicate ids collapse).
//      Both views order by PURPOSE, never by letters: the chat=true
//      (editor) view FILTERS OUT speech/ASR and embedding/vector ids and
//      lists the chat-purpose ids FIRST, then the unknown ids; the
//      chat=false (dictation) view keeps ASR ids AND unknown ids with the
//      ASR ids FIRST. Within every group the ORIGINAL response order is
//      preserved -- NO alphabetical/ordinal sort on either view. A 302
//      redirect is REFUSED: the Location target (a honeypot /v1/models
//      route mapped behind it) is never requested, the fetch fails
//      (throws or returns an empty list), and the honeypot content never
//      leaks into any result.
//    * ModelProbe.Fetch (negative paths): a /v1/models response body OVER
//      2 MiB -- valid JSON that parses cleanly -- is refused (the fetch
//      throws or returns an empty list, never its ids); a token cancelled
//      BEFORE the call dispatches NO request at all; and the surfaced
//      failure text of the oversize, pre-cancelled and HTTP 500 cases
//      echoes NEITHER the fake channel key NOR any server response body
//      content.
//    * Timing logs: every dispatched leg appends one line to
//      asr-timing.log (status 500/200) and correction-timing.log (status
//      200/0), platform column "custom"; usage.v3.bin carries the per-key
//      buckets behind the v3 store magic.
//    * Statistics isolation WITHOUT touching real files: no snapshot or
//      restore of the real %LOCALAPPDATA% ever happens. All stats writes
//      land in the isolated temp path injected by check-loopback.ps1; this
//      test refuses to run before dispatching anything unless that rewrite
//      actually happened (the stats root must carry the runner's marker and
//      the stats dir must start absent), and afterwards it asserts that the
//      isolated dir holds exactly the three expected stats files.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

internal static class Loopback
{
    // ---------- fake credentials and payloads (never real configuration) ----------
    private const string MainKey = "sk-loopback-main";
    private const string BackupKey = "sk-loopback-backup";
    private const string EditorKey = "sk-loopback-editor";
    private const string SlowEditorKey = "sk-loopback-slow-editor";
    private const string ProbeKeyA = "sk-loopback-models-a";
    private const string ProbeKeyB = "sk-loopback-models-b";
    private const string RedirectKey = "sk-loopback-models-redirect";
    private const string NegativeKey = "sk-loopback-models-negative";

    // Blank-model fallback legs (old-config Model=""): fake keys only.
    private const string OpenAiBlankKey = "sk-loopback-openai-blank";
    private const string OpenAiBlankEditorKey = "sk-loopback-openai-blank-edit";
    private const string CustomBlankKey = "sk-loopback-custom-blank";

    private const string MainModel = "loopback-asr-main";
    private const string BackupModel = "loopback-asr-backup";
    private const string EditorModel = "loopback-edit-model";
    private const string SlowEditorModel = "loopback-slow-model";

    // Preset defaults the blank-model legs must fall back to in the ACTUAL
    // request: OpenAI dictation -> whisper-1, OpenAI correction ->
    // gpt-4o-mini; custom dictation has no preset, so its leg must omit the
    // model field entirely.
    private const string OpenAiDefaultAsrModel = "whisper-1";
    private const string OpenAiDefaultChatModel = "gpt-4o-mini";
    private const string OpenAiBlankAsrText = "LoopbackASR-OpenAiDefault";
    private const string CustomBlankAsrText = "LoopbackASR-CustomNoModel";

    private const string MainPath = "/main/v1/audio/transcriptions";
    private const string BackupPath = "/backup/v1/audio/transcriptions";
    private const string EditPath = "/edit/v1/chat/completions";
    private const string SlowPath = "/slow/v1/chat/completions";

    // Blank-model fallback routes (one root per leg, so FindByPath spots
    // each request unambiguously).
    private const string OpenAiBlankPath = "/oa-blank/v1/audio/transcriptions";
    private const string OpenAiBlankEditPath = "/oa-blank-edit/v1/chat/completions";
    private const string CustomBlankPath = "/custom-blank/v1/audio/transcriptions";

    // ModelProbe fetch paths: {channel root}/v1/models on the same fake
    // service. RedirectPath answers 302 and points its Location header at
    // HoneypotPath -- a valid models route that must NEVER be requested.
    private const string ModelsPathA = "/probe/v1/models";
    private const string ModelsPathB = "/list/v1/models";
    private const string RedirectPath = "/redirect/v1/models";
    private const string HoneypotPath = "/honeypot/v1/models";

    // Negative-path routes: OversizePath answers a body just over 2 MiB of
    // valid JSON, NegativePath answers HTTP 500 with a marker body, and
    // NeverPath is NEVER mapped -- a pre-cancelled fetch must dispatch
    // nothing, so any request landing there fails the count check.
    private const string OversizePath = "/oversize/v1/models";
    private const string NeverPath = "/never/v1/models";
    private const string NegativePath = "/negative/v1/models";

    private const string MainErrorBody = "{\"error\":\"loopback main failure\"}";
    private const string BackupText = "LoopbackASR-BackupOK";
    private const string BackupBody = "{\"text\":\"" + BackupText + "\"}";
    private const string OpenAiBlankBody = "{\"text\":\"" + OpenAiBlankAsrText + "\"}";
    private const string CustomBlankBody = "{\"text\":\"" + CustomBlankAsrText + "\"}";

    // Chat view (chat=true): realistic mixed-case ids carrying digits,
    // dots, slashes and hyphens. Speech and embedding ids must be filtered
    // out; chat ids and unknown ids survive; the exact duplicates of
    // "THUDM/chatglm3-6b" and "deepseek-ai/DeepSeek-V3" must collapse.
    // Expected order is PURPOSE-priority with original in-group order:
    // chat ids first (Qwen/Qwen2.5-72B-Instruct, THUDM/chatglm3-6b), then
    // unknown ids (deepseek-ai/DeepSeek-V3, moonshotai/Kimi-K2) -- NO
    // alphabetical/ordinal sort.
    private const string ModelsBodyA =
        "{\"object\":\"list\",\"data\":["
        + "{\"id\":\"Qwen/Qwen2.5-72B-Instruct\",\"object\":\"model\"},"
        + "{\"id\":\"FunAudioLLM/SenseVoiceSmall\",\"object\":\"model\"},"
        + "{\"id\":\"THUDM/chatglm3-6b\",\"object\":\"model\"},"
        + "{\"id\":\"Qwen/Qwen3-Embedding-0.6B\",\"object\":\"model\"},"
        + "{\"id\":\"deepseek-ai/DeepSeek-V3\",\"object\":\"model\"},"
        + "{\"id\":\"openai/whisper-large-v3\",\"object\":\"model\"},"
        + "{\"id\":\"openai/text-embedding-3-large\",\"object\":\"model\"},"
        + "{\"id\":\"THUDM/chatglm3-6b\",\"object\":\"model\"},"
        + "{\"id\":\"deepseek-ai/DeepSeek-V3\",\"object\":\"model\"},"
        + "{\"id\":\"moonshotai/Kimi-K2\",\"object\":\"model\"}]}";

    // Dictation view (chat=false): ASR ids and unknown ids must BOTH be
    // kept, with NO letter/alphabetical sort: ASR ids come first in their
    // ORIGINAL response order (qwen3-asr-flash, SenseVoice, whisper), then
    // the unknown ids in original order (Kimi, DeepSeek). The exact
    // duplicates of "qwen3-asr-flash" and "FunAudioLLM/SenseVoiceSmall"
    // must collapse (first occurrence wins).
    private const string ModelsBodyB =
        "{\"object\":\"list\",\"data\":["
        + "{\"id\":\"qwen3-asr-flash\",\"object\":\"model\"},"
        + "{\"id\":\"FunAudioLLM/SenseVoiceSmall\",\"object\":\"model\"},"
        + "{\"id\":\"moonshotai/Kimi-K2\",\"object\":\"model\"},"
        + "{\"id\":\"openai/whisper-large-v3\",\"object\":\"model\"},"
        + "{\"id\":\"deepseek-ai/DeepSeek-V3\",\"object\":\"model\"},"
        + "{\"id\":\"qwen3-asr-flash\",\"object\":\"model\"},"
        + "{\"id\":\"FunAudioLLM/SenseVoiceSmall\",\"object\":\"model\"}]}";

    // If a redirect were ever followed, HoneypotBody would come back as
    // the fetched list -- the honeypot that proves refusal.
    private const string RedirectBody = "{\"error\":\"loopback models moved\"}";
    private const string HoneypotBody =
        "{\"object\":\"list\",\"data\":[{\"id\":\"loopback/honeypot.model\"}]}";

    // Distinctive error body for the HTTP 500 failure: the surfaced
    // failure text must never contain this marker (nor the fake key).
    private const string NegativeMarker = "loopback negative marker";
    private const string NegativeBody =
        "{\"error\":\"" + NegativeMarker + " 5f3a\"}";

    // Recognizable id inside the oversized body; also the no-echo marker
    // for its failure text.
    private const string OversizeFirstId = "oversize/first";

    // "收到3条消息" -> "收到 3 条消息。" (digit run "3" must be preserved).
    private const string OriginalText = "\u6536\u5230" + "3" + "\u6761\u6d88\u606f";
    private const string CorrectedText = "\u6536\u5230" + " 3 " + "\u6761\u6d88\u606f\u3002";
    private const string CorrectedBody =
        "{\"choices\":[{\"message\":{\"content\":\"" + CorrectedText + "\"}}]}";

    // "紧急7号线故障" -- must come back unchanged when the editor stalls.
    private const string TimeoutText = "\u7d27\u6025" + "7" + "\u53f7\u7ebf\u6545\u969c";

    private const int EditorStallMs = 2500;      // > Correction's 1200 ms hard limit
    private const int FallbackMinElapsedMs = 900;
    private const int FallbackMaxElapsedMs = 8000;

    // ---------- process state ----------
    private static FakeServer server;

    // ---------- tiny assert helpers (same style as Universal.cs) ----------
    private static void Check(bool valid, string label)
    {
        if (!valid) { throw new Exception(label); }
    }

    private static void Pass(string label)
    {
        Console.WriteLine("[PASS] " + label);
    }

    // ---------- fake service (temporary 127.0.0.1 random-port TcpListener) ----------
    private sealed class FakeRoute
    {
        public int Status;
        public string Body;
        public int DelayMs;
        public string Location;   // optional Location header (redirect trap)
    }

    private sealed class FakeRequest
    {
        public int Sequence;
        public string Method;
        public string Path;
        public string Authorization;
        public byte[] Body;
    }

    private sealed class FakeServer
    {
        private const int HeadMaxBytes = 64 * 1024;
        private const int BodyMaxBytes = 8 * 1024 * 1024;
        private const int IoTimeoutMs = 15000;

        private readonly TcpListener listener;
        private readonly object gate = new object();
        private readonly List<FakeRequest> requests = new List<FakeRequest>();
        private readonly Dictionary<string, FakeRoute> routes =
            new Dictionary<string, FakeRoute>(StringComparer.OrdinalIgnoreCase);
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

        public void Map(string path, int status, string body, int delayMs)
        {
            Map(path, status, body, delayMs, null);
        }

        public void Map(string path, int status, string body, int delayMs,
            string location)
        {
            FakeRoute route = new FakeRoute();
            route.Status = status;
            route.Body = body;
            route.DelayMs = delayMs;
            route.Location = location;
            lock (gate) { routes[path] = route; }
        }

        public List<FakeRequest> Requests()
        {
            lock (gate) { return new List<FakeRequest>(requests); }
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
                string[] lines = head.Split(new string[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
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
                        if (int.TryParse(value, out parsed) && parsed >= 0 && parsed <= BodyMaxBytes)
                        {
                            contentLength = parsed;
                        }
                    }
                }
                byte[] body = contentLength > 0 ? ReadExact(stream, contentLength) : new byte[0];

                // Record BEFORE responding: when the caller's request completes,
                // the record is guaranteed to be visible.
                FakeRequest record = new FakeRequest();
                record.Sequence = Interlocked.Increment(ref sequence);
                record.Method = method;
                record.Path = path;
                record.Authorization = authorization;
                record.Body = body;
                lock (gate) { requests.Add(record); }

                FakeRoute route;
                lock (gate)
                {
                    if (!routes.TryGetValue(path, out route)) { route = null; }
                }
                if (route == null)
                {
                    Respond(stream, 404, "{\"error\":\"loopback no route\"}", null);
                    return;
                }
                if (route.DelayMs > 0) { Thread.Sleep(route.DelayMs); }
                Respond(stream, route.Status, route.Body, route.Location);
            }
            catch (Exception)
            {
                // Client aborts (e.g. the stalled editor leg) are expected.
            }
            finally
            {
                try { client.Close(); }
                catch (Exception) { }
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
            if (filled < length)
            {
                byte[] trimmed = new byte[filled];
                Buffer.BlockCopy(data, 0, trimmed, 0, filled);
                return trimmed;
            }
            return data;
        }

        private static void Respond(NetworkStream stream, int status, string body,
            string location)
        {
            byte[] payload = Encoding.UTF8.GetBytes(body);
            string header = "HTTP/1.1 " + status + " " + ReasonOf(status) + "\r\n"
                + "Content-Type: application/json\r\n"
                + "Content-Length: " + payload.Length + "\r\n"
                + (location == null ? "" : "Location: " + location + "\r\n")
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
            if (status == 404) { return "Not Found"; }
            if (status == 500) { return "Internal Server Error"; }
            if (status == 302) { return "Found"; }
            return "Status";
        }
    }

    // ------------------------------------------------------------------
    //  Isolated stats root (rewritten by check-loopback.ps1).
    // ------------------------------------------------------------------
    // check-loopback.ps1 rewrites the expression below into an independent
    // temp path literal before compiling. The marker and absence guards make
    // an un-rewritten build fail BEFORE any request is dispatched, so real
    // user statistics can never be touched by this test.
    private const string SandboxMarker = "ptt-loopback-data";

    private static string StatsRoot()
    {
        return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    // The isolated dir starts empty, so every ";custom;" line in the fresh
    // stats logs belongs to this run.
    private static int CountCustomLines(string path)
    {
        string[] lines = File.ReadAllText(path).Split('\n');
        int count = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].IndexOf(";custom;", StringComparison.Ordinal) >= 0) { count++; }
        }
        return count;
    }

    // Per-platform timing-log line count (the ";platform;" column), so the
    // blank-model legs (platform "openai") can extend the section-5 counters
    // without weakening the original ";custom;" assertions.
    private static int CountPlatformLines(string path, string platform)
    {
        string[] lines = File.ReadAllText(path).Split('\n');
        int count = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].IndexOf(";" + platform + ";", StringComparison.Ordinal) >= 0) { count++; }
        }
        return count;
    }

    private static bool ContainsPath(string[] paths, string path)
    {
        for (int i = 0; i < paths.Length; i++)
        {
            if (string.Equals(paths[i], path, StringComparison.OrdinalIgnoreCase)) { return true; }
        }
        return false;
    }

    private static string JoinFileNames(string[] paths)
    {
        string[] names = new string[paths.Length];
        for (int i = 0; i < paths.Length; i++) { names[i] = Path.GetFileName(paths[i]); }
        return string.Join(", ", names);
    }

    // ------------------------------------------------------------------
    //  Small byte / WAV helpers.
    // ------------------------------------------------------------------
    // 1-second 16 kHz / mono / 16-bit silent WAV (44-byte header + 32000
    // zero bytes), the same shape Microphone.Stop() produces.
    private static byte[] BuildOneSecondSilenceWav()
    {
        const int pcmBytes = 32000;
        byte[] wav = new byte[44 + pcmBytes];
        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        WriteInt32(wav, 4, 36 + pcmBytes);
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        WriteInt32(wav, 16, 16);
        WriteInt16(wav, 20, 1);        // PCM
        WriteInt16(wav, 22, 1);        // mono
        WriteInt32(wav, 24, 16000);     // sample rate
        WriteInt32(wav, 28, 32000);    // byte rate
        WriteInt16(wav, 32, 2);        // block align
        WriteInt16(wav, 34, 16);       // bits per sample
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        WriteInt32(wav, 40, pcmBytes);
        return wav;
    }

    private static void WriteInt16(byte[] target, int offset, int value)
    {
        target[offset] = (byte)value;
        target[offset + 1] = (byte)(value >> 8);
    }

    private static void WriteInt32(byte[] target, int offset, int value)
    {
        target[offset] = (byte)value;
        target[offset + 1] = (byte)(value >> 8);
        target[offset + 2] = (byte)(value >> 16);
        target[offset + 3] = (byte)(value >> 24);
    }

    // Naive subsequence search; the WAV needle starts with "RIFF", so
    // mismatches abort on the first byte and the scan stays linear.
    private static bool ContainsBytes(byte[] haystack, byte[] needle)
    {
        if (needle == null || needle.Length == 0) { return true; }
        int limit = haystack.Length - needle.Length;
        for (int i = 0; i <= limit; i++)
        {
            int j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j]) { j++; }
            if (j == needle.Length) { return true; }
        }
        return false;
    }

    private static bool ContainsAscii(byte[] haystack, string text)
    {
        return ContainsBytes(haystack, Encoding.ASCII.GetBytes(text));
    }

    // JavaScriptSerializer emits non-ASCII as \uXXXX, so the correction body
    // may carry either the raw text or its escaped form.
    private static string EscapeJson(string text)
    {
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c > 0x7F) { sb.Append("\\u").Append(((int)c).ToString("x4")); }
            else { sb.Append(c); }
        }
        return sb.ToString();
    }

    private static FakeRequest FindByPath(List<FakeRequest> requests, string path)
    {
        for (int i = 0; i < requests.Count; i++)
        {
            if (string.Equals(requests[i].Path, path, StringComparison.OrdinalIgnoreCase))
            {
                return requests[i];
            }
        }
        return null;
    }

    // Model list assertion: the fetch must return exactly the expected
    // sequence, position by position -- deduplicated, filtered, and in the
    // purpose-priority order of that view (chat view: chat ids first;
    // dictation view: ASR ids first), each group in ORIGINAL response
    // order, never a letter sort.
    private static void CheckSameModels(string[] actual, string[] expected, string label)
    {
        Check(actual != null, label + " must return a model array, got (null)");
        Check(actual.Length == expected.Length,
            label + " must return " + expected.Length + " model(s), got "
            + actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            Check(string.Equals(actual[i], expected[i], StringComparison.Ordinal),
                label + " position " + i + " must hold \""
                + expected[i] + "\", got: " + (actual[i] ?? "(null)"));
        }
    }

    // Full text of an exception chain (every level's message), so the
    // no-echo checks also cover wrapped inner exceptions.
    private static string WholeErrorText(Exception ex)
    {
        StringBuilder sb = new StringBuilder();
        for (Exception e = ex; e != null; e = e.InnerException)
        {
            if (e.Message != null) { sb.Append(e.Message).Append(' '); }
        }
        return sb.ToString();
    }

    // A /v1/models body just OVER 2 MiB of valid JSON (one recognizable id
    // first, then unique padded ids). It parses cleanly, so only the size
    // guard of the fetch may refuse it.
    private static string BuildOversizedModelsBody()
    {
        StringBuilder sb = new StringBuilder(3 * 1024 * 1024);
        sb.Append("{\"object\":\"list\",\"data\":[");
        sb.Append("{\"id\":\"").Append(OversizeFirstId).Append("\",\"object\":\"model\"}");
        int index = 0;
        while (sb.Length <= 2 * 1024 * 1024 + 4096)
        {
            sb.Append(",{\"id\":\"oversize/pad-").Append(index.ToString("d6"))
                .Append("\",\"object\":\"model\"}");
            index++;
        }
        sb.Append("]}");
        return sb.ToString();
    }

    // ------------------------------------------------------------------
    //  The check itself.
    // ------------------------------------------------------------------
    private static void RunAll()
    {
        // ---------- 0. isolated stats root + fake service ----------
        string local = StatsRoot();
        Check(local != null && local.Length > 0, "the stats root must resolve to a path");
        Check(local.IndexOf(SandboxMarker, StringComparison.OrdinalIgnoreCase) >= 0,
            "this test must be compiled by check-loopback.ps1, which rewrites the stats "
            + "root into an isolated temp path (marker \"" + SandboxMarker
            + "\" missing from: " + local + ")");
        string appDir = Path.Combine(local, "inkvoice");
        Check(!Directory.Exists(appDir),
            "the isolated stats directory must start absent, saw: " + appDir);
        Pass("stats isolation: every stats write lands in the isolated temp dir " + appDir);

        byte[] wav = BuildOneSecondSilenceWav();
        Check(wav.Length == 44 + 32000, "synthetic WAV must be 44 + 32000 bytes");
        Check(wav[0] == (byte)'R' && wav[8] == (byte)'W' && wav[36] == (byte)'d',
            "synthetic WAV must carry RIFF/WAVE/data markers");

        server = new FakeServer();
        server.Map(MainPath, 500, MainErrorBody, 0);
        server.Map(BackupPath, 200, BackupBody, 0);
        server.Map(EditPath, 200, CorrectedBody, 0);
        server.Map(SlowPath, 200, CorrectedBody, EditorStallMs);

        string root = "http://127.0.0.1:" + server.Port;
        Channel main = new Channel("custom", MainKey, root + "/main/v1", MainModel);
        Channel backup = new Channel("custom", BackupKey, root + "/backup/v1", BackupModel);
        Channel editor = new Channel("custom", EditorKey, root + "/edit/v1", EditorModel);
        Channel slowEditor = new Channel("custom", SlowEditorKey,
            root + "/slow/v1", SlowEditorModel);

        // ---------- 1. RunPair: main 500 -> backup 200 ----------
        long mainRequestsBefore = Usage.Today(MainKey, "custom")[0];
        long mainSecondsBefore = Usage.Today(MainKey, "custom")[1];
        long backupRequestsBefore = Usage.Today(BackupKey, "custom")[0];
        long backupSecondsBefore = Usage.Today(BackupKey, "custom")[1];

        string text = Recognition.RunPair(wav, main, backup, CancellationToken.None)
            .GetAwaiter().GetResult();
        Check(text == BackupText,
            "RunPair must return the backup transcription, got: " + (text ?? "(null)"));

        List<FakeRequest> legs = server.Requests();
        Check(legs.Count == 2, "RunPair must dispatch exactly two legs, saw " + legs.Count);
        Check(legs[0].Method == "POST" && legs[0].Path == MainPath,
            "the first leg must POST the main endpoint, saw "
            + legs[0].Method + " " + legs[0].Path);
        Check(legs[0].Authorization == "Bearer " + MainKey,
            "the main leg must carry its own channel key, saw: " + legs[0].Authorization);
        Check(ContainsBytes(legs[0].Body, wav), "the main leg must upload the whole WAV");
        Check(ContainsAscii(legs[0].Body, "name=\"file\""),
            "the main leg must be a multipart upload");
        Check(ContainsAscii(legs[0].Body, MainModel), "the main leg must carry its own model");
        Check(legs[1].Method == "POST" && legs[1].Path == BackupPath,
            "the second leg must POST the backup endpoint, saw "
            + legs[1].Method + " " + legs[1].Path);
        Check(legs[1].Authorization == "Bearer " + BackupKey,
            "the backup leg must carry its own channel key, saw: "
            + legs[1].Authorization);
        Check(ContainsBytes(legs[1].Body, wav), "the backup leg must upload the whole WAV");
        Check(ContainsAscii(legs[1].Body, BackupModel),
            "the backup leg must carry its own model");
        Check(legs[0].Sequence < legs[1].Sequence, "the main leg must be dispatched first");
        Pass("RunPair: failing main leg (HTTP 500) advances to the backup leg and returns its text");
        Pass("RunPair: each leg carries its own channel key and model (per-request auth)");

        // ---------- 2. per-key usage statistics ----------
        long[] mainAfter = Usage.Today(MainKey, "custom");
        long[] backupAfter = Usage.Today(BackupKey, "custom");
        Check(mainAfter[0] == mainRequestsBefore + 1 && mainAfter[1] == mainSecondsBefore + 1,
            "the main leg must add one request and one audio second to its own key bucket");
        Check(backupAfter[0] == backupRequestsBefore + 1
            && backupAfter[1] == backupSecondsBefore + 1,
            "the backup leg must add one request and one audio second to its own key bucket");
        Pass("usage statistics: one request + one audio second per key, buckets stay separate");

        // ---------- 3. Correction.Apply over the loopback chat endpoint ----------
        string corrected = Correction.Apply(OriginalText, editor,
            "InkVoiceTestWord", "KeepCaseTestRule", CancellationToken.None)
            .GetAwaiter().GetResult();
        Check(corrected == CorrectedText,
            "Correction.Apply must return the corrected text, got: " + (corrected ?? "(null)"));
        FakeRequest editLeg = FindByPath(server.Requests(), EditPath);
        Check(editLeg != null, "the correction request must reach the loopback editor");
        Check(editLeg.Authorization == "Bearer " + EditorKey,
            "the correction request must carry the editor channel key, saw: "
            + editLeg.Authorization);
        string editBody = Encoding.UTF8.GetString(editLeg.Body);
        Check(editBody.Contains("InkVoiceTestWord") && editBody.Contains("KeepCaseTestRule"),
            "the correction request must carry the configured hot words and prompt");
        Check(editBody.IndexOf(OriginalText, StringComparison.Ordinal) >= 0
            || editBody.IndexOf(EscapeJson(OriginalText), StringComparison.Ordinal) >= 0,
            "the correction request must carry the original text");
        Pass("Correction.Apply: loopback chat endpoint returns the corrected text");

        // ---------- 4. Correction.Apply: 1200 ms hard timeout fallback ----------
        Stopwatch clock = Stopwatch.StartNew();
        string fallback = Correction.Apply(TimeoutText, slowEditor, CancellationToken.None)
            .GetAwaiter().GetResult();
        clock.Stop();
        Check(fallback == TimeoutText,
            "the stalled editor must fall back to the original text, got: "
            + (fallback ?? "(null)"));
        Check(clock.ElapsedMilliseconds >= FallbackMinElapsedMs,
            "the fallback must ride out the 1200 ms hard limit, returned after "
            + clock.ElapsedMilliseconds + " ms");
        Check(clock.ElapsedMilliseconds <= FallbackMaxElapsedMs,
            "the fallback must not hang, took " + clock.ElapsedMilliseconds + " ms");
        FakeRequest slowLeg = FindByPath(server.Requests(), SlowPath);
        Check(slowLeg != null, "the stalled request must reach the loopback editor");
        Check(slowLeg.Authorization == "Bearer " + SlowEditorKey,
            "the stalled request must carry its own key, saw: " + slowLeg.Authorization);
        Pass("Correction.Apply: stalled editor hits the hard timeout and returns the original text");

        // ---------- 5. stats files inside the isolated dir only ----------
        string asrLog = Path.Combine(appDir, "asr-timing.log");
        string correctionLog = Path.Combine(appDir, "correction-timing.log");
        string usageStore = Path.Combine(appDir, "usage.v3.bin");
        Check(File.Exists(asrLog), "asr-timing.log must be created in the isolated stats dir");
        Check(File.Exists(correctionLog),
            "correction-timing.log must be created in the isolated stats dir");
        Check(File.Exists(usageStore), "usage.v3.bin must be created in the isolated stats dir");
        int asrLines = CountCustomLines(asrLog);
        Check(asrLines == 2,
            "asr-timing.log must hold exactly two loopback lines (status 500 + 200), saw "
            + asrLines);
        int correctionLines = CountCustomLines(correctionLog);
        Check(correctionLines == 2,
            "correction-timing.log must hold exactly two loopback lines (status 200 + 0), saw "
            + correctionLines);
        Check(ContainsAscii(File.ReadAllBytes(usageStore), "sfpt-usage/3"),
            "usage.v3.bin must carry the v3 store magic");
        string[] written = Directory.GetFiles(appDir);
        Check(written.Length == 3,
            "the isolated stats dir must hold exactly the three expected files, saw: "
            + JoinFileNames(written));
        Check(ContainsPath(written, asrLog) && ContainsPath(written, correctionLog)
            && ContainsPath(written, usageStore),
            "the isolated stats dir must hold only asr-timing.log, correction-timing.log "
            + "and usage.v3.bin, saw: " + JoinFileNames(written));
        Pass("timing logs: one line per dispatched leg under platform \"custom\" (500/200, 200/0)");
        Pass("stats isolation: usage.v3.bin + both timing logs live only in the temp sandbox");

        // ---------- 5b. blank-model fallback (old-config Model="") ----------
        // Old configs persist a blank model as the EMPTY STRING (Prefs writes
        // Model ?? ""), so these legs model the old-configuration case. In
        // the ACTUAL request a preset platform must fall back to its own
        // preset default -- OpenAI dictation to whisper-1, OpenAI correction
        // to gpt-4o-mini -- while custom dictation must OMIT the model field
        // entirely (custom has no preset default to fall back to).
        server.Map(OpenAiBlankPath, 200, OpenAiBlankBody, 0);
        server.Map(OpenAiBlankEditPath, 200, CorrectedBody, 0);
        server.Map(CustomBlankPath, 200, CustomBlankBody, 0);
        int beforeBlankLegs = server.Requests().Count;

        // a) OpenAI dictation, Model="": the dispatched multipart must carry
        //    the preset default model whisper-1 (never an empty model field).
        Channel openAiBlank = new Channel("openai", OpenAiBlankKey,
            root + "/oa-blank/v1", "");
        string openAiBlankResult = Recognition.RunPair(wav, openAiBlank, null,
            CancellationToken.None).GetAwaiter().GetResult();
        Check(openAiBlankResult == OpenAiBlankAsrText,
            "the blank-model OpenAI dictation must return the loopback text, got: "
            + (openAiBlankResult ?? "(null)"));
        FakeRequest openAiBlankLeg = FindByPath(server.Requests(), OpenAiBlankPath);
        Check(openAiBlankLeg != null,
            "the blank-model OpenAI dictation must reach the loopback endpoint");
        Check(openAiBlankLeg.Authorization == "Bearer " + OpenAiBlankKey,
            "the blank-model OpenAI dictation must carry its own channel key, saw: "
            + openAiBlankLeg.Authorization);
        Check(ContainsBytes(openAiBlankLeg.Body, wav),
            "the blank-model OpenAI dictation must upload the whole WAV");
        Check(ContainsAscii(openAiBlankLeg.Body, OpenAiDefaultAsrModel),
            "a blank OpenAI dictation model must fall back to the preset default \""
            + OpenAiDefaultAsrModel + "\" in the actual request");
        Pass("RunPair (openai, Model=\"\"): the actual request falls back to the preset default whisper-1");

        // b) OpenAI correction, Model="": the dispatched chat request must
        //    carry the preset default chat model gpt-4o-mini.
        Channel openAiBlankEditor = new Channel("openai", OpenAiBlankEditorKey,
            root + "/oa-blank-edit/v1", "");
        string openAiBlankCorrected = Correction.Apply(OriginalText,
            openAiBlankEditor, CancellationToken.None).GetAwaiter().GetResult();
        Check(openAiBlankCorrected == CorrectedText,
            "the blank-model OpenAI correction must return the corrected text, got: "
            + (openAiBlankCorrected ?? "(null)"));
        FakeRequest openAiBlankEditLeg = FindByPath(server.Requests(), OpenAiBlankEditPath);
        Check(openAiBlankEditLeg != null,
            "the blank-model OpenAI correction must reach the loopback editor");
        Check(openAiBlankEditLeg.Authorization == "Bearer " + OpenAiBlankEditorKey,
            "the blank-model OpenAI correction must carry its own channel key, saw: "
            + openAiBlankEditLeg.Authorization);
        string openAiBlankEditBody = Encoding.UTF8.GetString(openAiBlankEditLeg.Body);
        Check(openAiBlankEditBody.IndexOf(OriginalText, StringComparison.Ordinal) >= 0
            || openAiBlankEditBody.IndexOf(EscapeJson(OriginalText), StringComparison.Ordinal) >= 0,
            "the blank-model OpenAI correction must carry the original text");
        Check(ContainsAscii(openAiBlankEditLeg.Body, OpenAiDefaultChatModel),
            "a blank OpenAI correction model must fall back to the preset default \""
            + OpenAiDefaultChatModel + "\" in the actual request");
        Pass("Correction.Apply (openai, Model=\"\"): the actual request falls back to the preset default gpt-4o-mini");

        // c) Custom dictation, Model="": no preset default exists, so the
        //    dispatched multipart must OMIT the model field entirely.
        Channel customBlank = new Channel("custom", CustomBlankKey,
            root + "/custom-blank/v1", "");
        string customBlankResult = Recognition.RunPair(wav, customBlank, null,
            CancellationToken.None).GetAwaiter().GetResult();
        Check(customBlankResult == CustomBlankAsrText,
            "the blank-model custom dictation must return the loopback text, got: "
            + (customBlankResult ?? "(null)"));
        FakeRequest customBlankLeg = FindByPath(server.Requests(), CustomBlankPath);
        Check(customBlankLeg != null,
            "the blank-model custom dictation must reach the loopback endpoint");
        Check(customBlankLeg.Authorization == "Bearer " + CustomBlankKey,
            "the blank-model custom dictation must carry its own channel key, saw: "
            + customBlankLeg.Authorization);
        Check(ContainsAscii(customBlankLeg.Body, "name=\"file\""),
            "the blank-model custom dictation must stay a multipart upload");
        Check(!ContainsAscii(customBlankLeg.Body, "name=\"model\""),
            "a blank custom dictation model must NOT add a model field to the actual request");
        Pass("RunPair (custom, Model=\"\"): the actual request omits the model field entirely");

        // Equally strong extension of the section-5 counters: the three new
        // legs are the only extra stats writes, counted per platform column
        // (the OpenAI legs log platform "openai", the custom leg "custom"),
        // and no fourth file may appear in the isolated stats dir.
        List<FakeRequest> afterBlankLegs = server.Requests();
        Check(afterBlankLegs.Count == beforeBlankLegs + 3,
            "the blank-model legs must dispatch exactly three requests (openai dictation "
            + "+ openai correction + custom dictation), saw "
            + (afterBlankLegs.Count - beforeBlankLegs));
        int asrCustomFinal = CountPlatformLines(asrLog, "custom");
        Check(asrCustomFinal == 3,
            "asr-timing.log must hold exactly three \";custom;\" lines after the blank-model "
            + "legs (two RunPair legs + the custom blank leg), saw " + asrCustomFinal);
        int asrOpenAiFinal = CountPlatformLines(asrLog, "openai");
        Check(asrOpenAiFinal == 1,
            "asr-timing.log must hold exactly one \";openai;\" line (the blank-model OpenAI "
            + "dictation leg), saw " + asrOpenAiFinal);
        int correctionCustomFinal = CountPlatformLines(correctionLog, "custom");
        Check(correctionCustomFinal == 2,
            "correction-timing.log must keep exactly two \";custom;\" lines (the OpenAI "
            + "correction leg logs platform \"openai\"), saw " + correctionCustomFinal);
        int correctionOpenAiFinal = CountPlatformLines(correctionLog, "openai");
        Check(correctionOpenAiFinal == 1,
            "correction-timing.log must hold exactly one \";openai;\" line (the blank-model "
            + "OpenAI correction leg), saw " + correctionOpenAiFinal);
        string[] writtenFinal = Directory.GetFiles(appDir);
        Check(writtenFinal.Length == 3,
            "the isolated stats dir must still hold exactly the three expected files, saw: "
            + JoinFileNames(writtenFinal));
        Check(ContainsPath(writtenFinal, asrLog) && ContainsPath(writtenFinal, correctionLog)
            && ContainsPath(writtenFinal, usageStore),
            "the blank-model legs must not create any file beyond the three stats files, saw: "
            + JoinFileNames(writtenFinal));
        Pass("blank-model legs: +1 openai asr line +1 custom asr line +1 openai correction line, still only the three stats files");

        // ---------- 6. ModelProbe.Fetch: GET /v1/models, own key, filter + dedup + purpose order ----------
        server.Map(ModelsPathA, 200, ModelsBodyA, 0);
        server.Map(ModelsPathB, 200, ModelsBodyB, 0);

        int beforeModels = server.Requests().Count;
        Channel probeA = new Channel("custom", ProbeKeyA, root + "/probe/v1", null);
        Channel probeB = new Channel("custom", ProbeKeyB, root + "/list/v1", null);

        // chat=true (editor picker): speech/ASR and embedding/vector ids are
        // filtered out; chat-purpose ids come FIRST (priority), then the
        // unknown ids; each group keeps its ORIGINAL response order and no
        // letter/alphabetical sort is applied.
        string[] chatModels = ModelProbe.Fetch(probeA, true, CancellationToken.None)
            .GetAwaiter().GetResult();
        CheckSameModels(chatModels, new string[]
        {
            "Qwen/Qwen2.5-72B-Instruct", "THUDM/chatglm3-6b",
            "deepseek-ai/DeepSeek-V3", "moonshotai/Kimi-K2"
        }, "the chat=true model fetch");
        List<FakeRequest> afterChat = server.Requests();
        Check(afterChat.Count == beforeModels + 1,
            "the chat=true model fetch must dispatch exactly one request, saw "
            + (afterChat.Count - beforeModels));
        FakeRequest chatLeg = afterChat[afterChat.Count - 1];
        Check(chatLeg.Method == "GET" && chatLeg.Path == ModelsPathA,
            "the chat=true model fetch must GET " + ModelsPathA + ", saw "
            + chatLeg.Method + " " + chatLeg.Path);
        Check(chatLeg.Authorization == "Bearer " + ProbeKeyA,
            "the chat=true model fetch must carry its own channel key, saw: "
            + chatLeg.Authorization);
        Check(chatLeg.Body.Length == 0,
            "the models request must be a GET with an empty body");
        Pass("ModelProbe.Fetch (chat=true): GET /v1/models with the channel's own key, empty body");
        Pass("ModelProbe.Fetch (chat=true): speech + embedding ids filtered, chat ids first, in-group original order kept (no letter sort)");

        // chat=false (dictation picker): ASR ids come FIRST (priority), then
        // the remaining (unknown) ids; within each group the ORIGINAL
        // response order is preserved and NO letter/alphabetical sort is
        // applied. ASR group: qwen3-asr-flash, SenseVoice, whisper; then
        // unknowns: Kimi, DeepSeek.
        string[] asrModels = ModelProbe.Fetch(probeB, false, CancellationToken.None)
            .GetAwaiter().GetResult();
        CheckSameModels(asrModels, new string[]
        {
            "qwen3-asr-flash", "FunAudioLLM/SenseVoiceSmall",
            "openai/whisper-large-v3", "moonshotai/Kimi-K2", "deepseek-ai/DeepSeek-V3"
        }, "the chat=false model fetch");
        List<FakeRequest> afterAsr = server.Requests();
        Check(afterAsr.Count == beforeModels + 2,
            "the chat=false model fetch must add exactly one more request, saw "
            + (afterAsr.Count - beforeModels - 1));
        FakeRequest asrLeg = afterAsr[afterAsr.Count - 1];
        Check(asrLeg.Method == "GET" && asrLeg.Path == ModelsPathB,
            "the chat=false model fetch must GET " + ModelsPathB + ", saw "
            + asrLeg.Method + " " + asrLeg.Path);
        Check(asrLeg.Authorization == "Bearer " + ProbeKeyB,
            "the chat=false model fetch must carry its own channel key, saw: "
            + asrLeg.Authorization);
        Check(asrLeg.Body.Length == 0,
            "the models request must be a GET with an empty body");
        Pass("ModelProbe.Fetch (chat=false): ASR ids first, in-group original order kept (no letter sort), own key, empty body");

        // ---------- 7. ModelProbe.Fetch refuses to follow redirects ----------
        server.Map(RedirectPath, 302, RedirectBody, 0,
            "http://127.0.0.1:" + server.Port + HoneypotPath);
        server.Map(HoneypotPath, 200, HoneypotBody, 0);   // must stay untouched

        int beforeRedirect = server.Requests().Count;
        Channel redirectChannel = new Channel("custom", RedirectKey,
            root + "/redirect/v1", null);

        bool rejectedByError = false;
        string[] leaked = null;
        try
        {
            leaked = ModelProbe.Fetch(redirectChannel, true, CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            rejectedByError = true;   // a non-2xx status must surface as an error
        }
        Check(rejectedByError || leaked == null || leaked.Length == 0,
            "a redirecting /v1/models endpoint must be rejected, got "
            + (leaked == null ? "(null)" : leaked.Length + " model(s)"));
        Check(FindByPath(server.Requests(), HoneypotPath) == null,
            "the redirect must never be followed: the honeypot models endpoint "
            + HoneypotPath + " was requested");
        if (leaked != null)
        {
            for (int i = 0; i < leaked.Length; i++)
            {
                Check(leaked[i] == null
                    || leaked[i].IndexOf("honeypot", StringComparison.Ordinal) < 0,
                    "redirect content must never leak into the model list, saw: "
                    + (leaked[i] ?? "(null)"));
            }
        }
        List<FakeRequest> afterRedirect = server.Requests();
        Check(afterRedirect.Count == beforeRedirect + 1,
            "the redirect fetch must dispatch exactly one request (no follow-up "
            + "leg), saw " + (afterRedirect.Count - beforeRedirect));
        Pass("ModelProbe.Fetch: HTTP 302 refused -- Location never followed, honeypot never requested");

        // ---------- 8. ModelProbe.Fetch negative paths ----------
        // The models fetch must refuse an oversized body, must dispatch
        // nothing on a pre-cancelled token, and must never echo the fake
        // channel key or server body text in its failures.
        server.Map(OversizePath, 200, BuildOversizedModelsBody(), 0);
        server.Map(NegativePath, 500, NegativeBody, 0);

        // a) /v1/models answering a body OVER 2 MiB of valid JSON: only the
        //    size guard may refuse it -- the fetch may throw or return an
        //    empty list, but must never surface its ids.
        int beforeOversize = server.Requests().Count;
        Channel oversize = new Channel("custom", NegativeKey,
            root + "/oversize/v1", null);
        Exception oversizeFailure = null;
        string[] oversizeModels = null;
        try
        {
            oversizeModels = ModelProbe.Fetch(oversize, true, CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex) { oversizeFailure = ex; }
        Check(oversizeFailure != null || oversizeModels == null
            || oversizeModels.Length == 0,
            "a /v1/models body over 2 MiB (valid JSON) must be refused, got "
            + (oversizeModels == null ? "(null)" : oversizeModels.Length + " model(s)"));
        List<FakeRequest> afterOversize = server.Requests();
        Check(afterOversize.Count > beforeOversize,
            "the oversize fetch must dispatch at least one request (the size "
            + "is only knowable from the response), saw "
            + (afterOversize.Count - beforeOversize));
        string oversizeText = oversizeFailure == null
            ? "" : WholeErrorText(oversizeFailure);
        Check(oversizeText.IndexOf(NegativeKey, StringComparison.Ordinal) < 0,
            "the oversize failure must not echo the fake channel key, saw: "
            + oversizeText);
        Check(oversizeText.IndexOf(OversizeFirstId, StringComparison.Ordinal) < 0,
            "the oversize failure must not echo server body content, saw: "
            + oversizeText);
        Pass("ModelProbe.Fetch: a >2 MiB valid-JSON models body is refused (no key/body echo)");

        // b) A token cancelled BEFORE the call: nothing may be dispatched.
        int beforeCancel = server.Requests().Count;
        Channel never = new Channel("custom", NegativeKey, root + "/never/v1", null);
        CancellationTokenSource cancelSource = new CancellationTokenSource();
        cancelSource.Cancel();
        Exception cancelFailure = null;
        string[] cancelModels = null;
        try
        {
            cancelModels = ModelProbe.Fetch(never, false, cancelSource.Token)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex) { cancelFailure = ex; }
        // A compliant fetch dispatches nothing; the grace period lets any
        // abandoned in-flight leg of a NON-compliant fetch land and get
        // caught by the count check below.
        Thread.Sleep(300);
        List<FakeRequest> afterCancel = server.Requests();
        Check(afterCancel.Count == beforeCancel,
            "a pre-cancelled fetch must dispatch NO request, saw "
            + (afterCancel.Count - beforeCancel));
        Check(cancelFailure != null || cancelModels == null || cancelModels.Length == 0,
            "a pre-cancelled fetch must fail (throw or return empty), got "
            + (cancelModels == null ? "(null)" : cancelModels.Length + " model(s)"));
        string cancelText = cancelFailure == null
            ? "" : WholeErrorText(cancelFailure);
        Check(cancelText.IndexOf(NegativeKey, StringComparison.Ordinal) < 0,
            "the cancellation failure must not echo the fake channel key, saw: "
            + cancelText);
        Pass("ModelProbe.Fetch: a pre-cancelled token dispatches no request at all");

        // c) A plain HTTP 500 failure: the surfaced error must echo neither
        //    the fake channel key nor the server response body.
        int beforeFail = server.Requests().Count;
        Channel negative = new Channel("custom", NegativeKey,
            root + "/negative/v1", null);
        Exception negativeFailure = null;
        string[] negativeModels = null;
        try
        {
            negativeModels = ModelProbe.Fetch(negative, true, CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (Exception ex) { negativeFailure = ex; }
        Check(negativeFailure != null || negativeModels == null
            || negativeModels.Length == 0,
            "an HTTP 500 /v1/models endpoint must fail the fetch, got "
            + (negativeModels == null ? "(null)" : negativeModels.Length + " model(s)"));
        List<FakeRequest> afterFail = server.Requests();
        Check(afterFail.Count > beforeFail,
            "the failing fetch must reach the loopback endpoint, saw "
            + (afterFail.Count - beforeFail));
        string failText = negativeFailure == null
            ? "" : WholeErrorText(negativeFailure);
        Check(failText.IndexOf(NegativeKey, StringComparison.Ordinal) < 0,
            "the failure must not echo the fake channel key, saw: " + failText);
        Check(failText.IndexOf(NegativeMarker, StringComparison.Ordinal) < 0,
            "the failure must not echo the server response body, saw: " + failText);
        Pass("ModelProbe.Fetch: failures never echo the fake key or the server body");

        const string limitedPath = "/limited/v1/audio/transcriptions";
        server.Map(limitedPath, 429, MainErrorBody, 0);
        Channel limited = new Channel("custom", "test-limited", root + "/limited/v1", "test-model");
        int before = server.Requests().Count;
        string third = Recognition.RunChain(wav, main, limited, backup, CancellationToken.None)
            .GetAwaiter().GetResult();
        legs = server.Requests();
        Check(third == BackupText && legs.Count == before + 3
            && legs[before].Path == MainPath && legs[before + 1].Path == limitedPath
            && legs[before + 2].Path == BackupPath
            && legs[before + 2].Authorization == "Bearer " + BackupKey
            && ContainsBytes(legs[before + 2].Body, wav),
            "500 and 429 must advance to the second backup with its own key and the whole recording");
        before = legs.Count;
        Check(Recognition.RunChain(wav, main, null, backup, CancellationToken.None)
            .GetAwaiter().GetResult() == BackupText && server.Requests().Count == before + 2,
            "disabled backup 1 must not prevent backup 2 from serving the request");
        before = server.Requests().Count;
        Check(Recognition.RunChain(wav, backup, limited, main, CancellationToken.None)
            .GetAwaiter().GetResult() == BackupText && server.Requests().Count == before + 1,
            "a successful primary must suppress both backups");
        Pass("RunChain: second backup, skipped slot and no extra upload on primary success");
    }

    // ------------------------------------------------------------------
    //  Entry point.
    // ------------------------------------------------------------------
    public static int Main()
    {
        try
        {
            RunAll();
            Console.WriteLine("Loopback OK");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Loopback FAILED: " + ex.Message);
            return 1;
        }
        finally
        {
            if (server != null) { server.Stop(); }
        }
    }
}
