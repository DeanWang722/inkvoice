# Offline live-client (AliLive) check against the BUILT dist program.
#
# Compiles a temporary C# probe (framework csc, x64, C# 5) that loads
# dist\InkVoice.exe through reflection ONLY:
#   * the application entry point (Program.Main) is never invoked and no
#     network is ever touched;
#   * the probe uses NO-KEY instances: the constructor marks them failed
#     and returns before any worker thread, socket or cancellation source
#     is created, so nothing can ever connect;
#   * after clearing that one private flag through reflection, the same
#     instance is a connection-less state machine and crafted server
#     frames are injected straight into the private HandleMessage;
#   * verified behaviors: draft preview/merge (never in finals),
#     sentence-level heartbeats (event form + node form + top-level
#     event), duplicate finalization, unfinished-draft rollback,
#     premature task-finished rollback (the finishSent gate is set
#     through reflection before each normal finish), and the run-task /
#     finish-task packet parameters.
# A stale dist (built before the live client existed) fails fast with a
# rebuild hint. Chinese fixtures use \uXXXX escapes so every file this
# script writes stays pure ASCII.
$ErrorActionPreference = 'Stop'
$dist = Join-Path $PSScriptRoot 'dist\InkVoice.exe'
if (-not (Test-Path -LiteralPath $dist)) {
    [Console]::Error.WriteLine('dist program not found: ' + $dist + ' (run build.cmd first)')
    exit 1
}

$LiveProbeSource = @'
// LiveProbe -- offline AliLive check, run against the BUILT dist program.
//
// The dist exe is loaded with Assembly.LoadFrom and only the AliLive type
// is touched; Program.Main is never invoked, and no socket is created:
//   * a NO-KEY instance fails fast in the constructor (no worker thread,
//     no ClientWebSocket, no cancellation source), which is asserted;
//   * clearing that single private flag through reflection turns the same
//     instance into a fully offline state machine, and crafted server
//     frames are injected by calling the private HandleMessage directly,
//     so drafts, sentence-level heartbeats, duplicate finalization and
//     the unfinished-draft rollback run exactly as on the receive path;
//   * the offline session has no worker thread, so the finishSent gate is
//     set through reflection right before each normal task-finished, and
//     a premature task-finished (gate still closed) must roll the whole
//     session back to the failed state with nothing delivered;
//   * run-task/finish-task frames come from the real private builders and
//     their packet parameters are asserted field by field.
// Chinese fixtures use \uXXXX escapes so this source stays ASCII.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

internal static class LiveProbe
{
    private const string DraftOne = "\u4F60\u597D\u4E16";              // partial sentence 1
    private const string FinalOne = "\u4F60\u597D\u4E16\u754C";        // final sentence 1
    private const string DraftTwo = "\u4ECA\u5929\u5929\u6C14";         // partial sentence 2
    private const string FinalTwo = "\u4ECA\u5929\u5929\u6C14\u771F\u597D"; // final sentence 2
    private const string DraftOpen = "\u4ECA\u5929\u5929";              // left open at finish
    private const string TransDraft = "\u8F6C\u5199\u8349\u7A3F";       // transcript-key draft
    private const string TransFinal = "\u8F6C\u5199\u5B9A\u7A3F";       // transcript-key final

    private static readonly List<string> previews = new List<string>();

    private static Type live;
    private static ConstructorInfo ctor;
    private static MethodInfo handle;
    private static MethodInfo buildRun;
    private static MethodInfo buildFinish;
    private static MethodInfo push;
    private static MethodInfo finish;
    private static MethodInfo probe;
    private static FieldInfo startedField;
    private static FieldInfo finishedField;
    private static FieldInfo failedField;
    private static FieldInfo finishSentField;
    private static FieldInfo wsField;
    private static FieldInfo ctsField;
    private static FieldInfo workerField;
    private static FieldInfo finalsField;
    private static FieldInfo draftsField;
    private static FieldInfo queueField;
    private static FieldInfo bufferedField;

    private static void Check(bool valid, string label)
    {
        if (!valid) { throw new Exception(label); }
    }

    private static void Pass(string label)
    {
        Console.WriteLine("[PASS] " + label);
    }

    private static void OnPreview(string text)
    {
        previews.Add(text == null ? "<null>" : text);
    }

    private static string LastPreview()
    {
        return previews.Count == 0 ? null : previews[previews.Count - 1];
    }

    // ------------------------------------------------------------------
    //  Crafted server frames (DashScope live ASR shapes).
    // ------------------------------------------------------------------
    private static string SentenceFrame(int id, string text, bool end)
    {
        return "{\"header\":{\"event\":\"result-generated\"},\"payload\":{\"output\":"
            + "{\"sentence\":{\"sentence_id\":" + id + ",\"text\":\"" + text
            + "\",\"sentence_end\":" + (end ? "true" : "false") + "}}}}";
    }

    private static string TranscriptFrame(int id, string text, bool end)
    {
        return "{\"header\":{\"event\":\"result-generated\"},\"payload\":{\"output\":"
            + "{\"sentence\":{\"sentence_id\":" + id + ",\"transcript\":\"" + text
            + "\",\"sentence_end\":" + (end ? "true" : "false") + "}}}}";
    }

    private static string HeartbeatEventForm(int id)
    {
        return "{\"header\":{\"event\":\"sentence.heartbeat\"},\"payload\":{\"output\":"
            + "{\"sentence\":{\"sentence_id\":" + id + ",\"text\":\"hb\","
            + "\"sentence_end\":false}}}}";
    }

    private static string HeartbeatNodeForm(int id)
    {
        return "{\"header\":{\"event\":\"result-generated\"},\"payload\":{\"output\":"
            + "{\"sentence\":{\"sentence_id\":" + id + ",\"text\":\"hb\","
            + "\"sentence_end\":false,\"heartbeat\":true}}}}";
    }

    private const string TopHeartbeat =
        "{\"header\":{\"event\":\"heartbeat\"}}";
    private const string TaskStarted =
        "{\"header\":{\"event\":\"task-started\",\"task_id\":\"offline-probe\"}}";
    private const string TaskFinished =
        "{\"header\":{\"event\":\"task-finished\",\"task_id\":\"offline-probe\"}}";

    // ------------------------------------------------------------------
    //  Instance plumbing (all through reflection).
    // ------------------------------------------------------------------
    private static object NewInstance(bool polish)
    {
        return ctor.Invoke(new object[] { null, null, polish, new Action<string>(OnPreview) });
    }

    private static void Inject(object session, string json)
    {
        handle.Invoke(session, new object[] { json });
    }

    private static bool Flag(object session, FieldInfo field)
    {
        return (bool)field.GetValue(session);
    }

    private static SortedDictionary<int, string> Finals(object session)
    {
        return (SortedDictionary<int, string>)finalsField.GetValue(session);
    }

    private static Dictionary<int, string> Drafts(object session)
    {
        return (Dictionary<int, string>)draftsField.GetValue(session);
    }

    // Clear the no-key flag: the instance becomes a connection-less state
    // machine (no worker thread exists, nothing was ever started).
    private static void ArmOffline(object session)
    {
        failedField.SetValue(session, false);
    }

    // The offline session has no worker thread, so nothing ever sends
    // finish-task; before each NORMAL finish the probe simulates the send
    // gate having fired (queue drained, finish-task dispatched).
    private static void MarkFinishSent(object session)
    {
        finishSentField.SetValue(session, true);
    }

    private static Dictionary<string, object> Parse(string json)
    {
        return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
    }

    private static object Get(Dictionary<string, object> map, string key)
    {
        if (map == null) { return null; }
        object value;
        return map.TryGetValue(key, out value) ? value : null;
    }

    private static Dictionary<string, object> AsMap(object value)
    {
        return value as Dictionary<string, object>;
    }

    private static bool AsBool(object value)
    {
        return value is bool && (bool)value;
    }

    private static long Num(object value)
    {
        if (value is int) { return (int)value; }
        if (value is long) { return (long)value; }
        if (value is double) { return (long)(double)value; }
        throw new Exception("expected a JSON number, got "
            + (value == null ? "null" : value.GetType().Name));
    }

    private static string HeaderField(string frameText, string key)
    {
        Dictionary<string, object> header = AsMap(Get(Parse(frameText), "header"));
        return header == null ? null : Get(header, key) as string;
    }

    public static int Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("usage: LiveProbe <InkVoice.exe>");
            return 2;
        }
        try
        {
            Assembly asm = Assembly.LoadFrom(args[0]);
            live = asm.GetType("AliLive");
            if (live == null)
            {
                Console.Error.WriteLine("LiveProbe FAILED: the dist program has no AliLive type"
                    + " -- stale build; rebuild dist\\InkVoice.exe with build.cmd and re-run.");
                return 1;
            }
            Check(live.IsSealed, "AliLive must be a sealed class");
            Check(typeof(IDisposable).IsAssignableFrom(live),
                "AliLive must implement IDisposable");
            const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            ctor = live.GetConstructor(new Type[]
                { typeof(string), typeof(string), typeof(bool), typeof(Action<string>) });
            Check(ctor != null, "AliLive(key, workspace, polish, preview) ctor must exist");
            handle = live.GetMethod("HandleMessage", Hidden, null,
                new Type[] { typeof(string) }, null);
            Check(handle != null, "private HandleMessage(string) must exist");
            buildRun = live.GetMethod("BuildRunTask", Hidden);
            buildFinish = live.GetMethod("BuildFinishTask", Hidden);
            Check(buildRun != null && buildFinish != null,
                "private BuildRunTask/BuildFinishTask must exist");
            push = live.GetMethod("Push", new Type[] { typeof(byte[]) });
            finish = live.GetMethod("Finish", new Type[] { typeof(int) });
            probe = live.GetMethod("Probe", BindingFlags.Static | BindingFlags.Public, null,
                new Type[] { typeof(string), typeof(string), typeof(bool) }, null);
            Check(push != null && finish != null && probe != null,
                "Push/Finish/Probe surface must exist");
            startedField = live.GetField("started", Hidden);
            finishedField = live.GetField("finished", Hidden);
            failedField = live.GetField("failed", Hidden);
            finishSentField = live.GetField("finishSent", Hidden);
            wsField = live.GetField("ws", Hidden);
            ctsField = live.GetField("cts", Hidden);
            workerField = live.GetField("worker", Hidden);
            finalsField = live.GetField("finals", Hidden);
            draftsField = live.GetField("drafts", Hidden);
            queueField = live.GetField("audioQueue", Hidden);
            bufferedField = live.GetField("bufferedBytes", Hidden);
            Check(startedField != null && finishedField != null && failedField != null
                && finishSentField != null && wsField != null && ctsField != null
                && workerField != null && finalsField != null && draftsField != null
                && queueField != null && bufferedField != null,
                "private state fields must exist (started/finished/failed/finishSent/"
                + "ws/cts/worker/finals/drafts/audioQueue/bufferedBytes)");
            Pass("contract surface: sealed IDisposable, ctor, HandleMessage, builders, state");

            NoKeyContract();
            PacketParameters();
            DraftHeartbeatFinals();
            PrematureFinishFails();
            UnfinishedDraftFallback();
            EdgeDrafts();

            Console.WriteLine("LiveProbe OK");
            return 0;
        }
        catch (Exception ex)
        {
            Exception cause = ex;
            if (ex is TargetInvocationException && ex.InnerException != null)
            {
                cause = ex.InnerException;
            }
            Console.Error.WriteLine("LiveProbe FAILED: " + cause.Message);
            return 1;
        }
    }

    // ------------------------------------------------------------------
    //  1. No-key contract: the constructor must fail fast and must not
    //     create any thread, socket or queue entry.
    // ------------------------------------------------------------------
    private static void NoKeyContract()
    {
        previews.Clear();
        object dead = NewInstance(false);
        try
        {
            Check(Flag(dead, failedField), "no-key construction must enter the failed state");
            Check(!Flag(dead, startedField) && !Flag(dead, finishedField),
                "no-key construction is neither started nor finished");
            Check(wsField.GetValue(dead) == null, "no-key construction creates no socket");
            Check(ctsField.GetValue(dead) == null,
                "no-key construction creates no cancellation source");
            Check(workerField.GetValue(dead) == null, "no-key construction starts no worker");
            push.Invoke(dead, new object[] { new byte[320] });
            Check(((Queue<byte[]>)queueField.GetValue(dead)).Count == 0
                && (long)bufferedField.GetValue(dead) == 0,
                "Push on a failed instance is dropped, never queued");
            Check(finish.Invoke(dead, new object[] { 50 }) == null,
                "Finish on a failed instance returns null without waiting");
            object probed = probe.Invoke(null, new object[] { null, null, false });
            Check(probed is bool && !(bool)probed,
                "Probe without a key returns false immediately (no wait, no connection)");
            Check(previews.Count == 0, "no preview fires on a dead instance");
            Check(wsField.GetValue(dead) == null, "still no socket after Push/Finish/Probe");
        }
        finally
        {
            ((IDisposable)dead).Dispose();
        }
        Pass("no-key contract: fail-fast, no socket/worker/queue, Push dropped, Finish null, Probe false");
    }

    // ------------------------------------------------------------------
    //  2. Packet parameters: run-task / finish-task frames from the real
    //     private builders, asserted field by field for both polish modes.
    // ------------------------------------------------------------------
    private static void PacketParameters()
    {
        object plain = NewInstance(false);
        object polished = NewInstance(true);
        try
        {
            string plainRun = (string)buildRun.Invoke(plain, null);
            string polishedRun = (string)buildRun.Invoke(polished, null);
            CheckParameters(plainRun, false, "plain run-task");
            CheckParameters(polishedRun, true, "polished run-task");
            string plainId = HeaderField(plainRun, "task_id");
            string polishedId = HeaderField(polishedRun, "task_id");
            Check(plainId != null && polishedId != null && !plainId.Equals(polishedId),
                "each session gets a fresh task id");
            string finishFrame = (string)buildFinish.Invoke(plain, null);
            Dictionary<string, object> frame = Parse(finishFrame);
            Dictionary<string, object> header = AsMap(Get(frame, "header"));
            Check(header != null, "finish-task frame has a header");
            Check("finish-task".Equals(Get(header, "action") as string),
                "finish-task action");
            Check("duplex".Equals(Get(header, "streaming") as string),
                "finish-task keeps duplex streaming");
            Check(plainId.Equals(Get(header, "task_id") as string),
                "finish-task reuses the session task id");
            Dictionary<string, object> payload = AsMap(Get(frame, "payload"));
            Check(payload != null && AsMap(Get(payload, "input")) != null,
                "finish-task carries an input object");
        }
        finally
        {
            ((IDisposable)plain).Dispose();
            ((IDisposable)polished).Dispose();
        }
        Pass("packet parameters: run-task duplex/pcm/16k/model/intermediate, polish flag, finish-task");
    }

    private static void CheckParameters(string frameText, bool polish, string label)
    {
        Dictionary<string, object> frame = Parse(frameText);
        Dictionary<string, object> header = AsMap(Get(frame, "header"));
        Check(header != null, label + ": header present");
        Check("run-task".Equals(Get(header, "action") as string), label + ": run-task action");
        Check("duplex".Equals(Get(header, "streaming") as string), label + ": duplex streaming");
        string taskId = Get(header, "task_id") as string;
        Check(taskId != null && Regex.IsMatch(taskId, "^[0-9a-f]{32}$"),
            label + ": task_id is 32 lowercase hex characters");
        Dictionary<string, object> payload = AsMap(Get(frame, "payload"));
        Check(payload != null, label + ": payload present");
        Check("audio".Equals(Get(payload, "task_group") as string), label + ": task_group audio");
        Check("asr".Equals(Get(payload, "task") as string), label + ": task asr");
        Check("recognition".Equals(Get(payload, "function") as string),
            label + ": function recognition");
        Check("qwen-audio-3.1-asr-flash-message".Equals(Get(payload, "model") as string),
            label + ": live asr model");
        Dictionary<string, object> parameters = AsMap(Get(payload, "parameters"));
        Check(parameters != null, label + ": parameters present");
        Check("pcm".Equals(Get(parameters, "format") as string), label + ": pcm format");
        Check(Num(Get(parameters, "sample_rate")) == 16000, label + ": 16 kHz sample rate");
        Check(AsBool(Get(parameters, "intermediate_result_enabled")),
            label + ": intermediate results enabled");
        Check(AsBool(Get(parameters, "disfluency_removal_enabled")) == polish,
            label + ": disfluency flag follows polish (" + (polish ? "true" : "false") + ")");
        Dictionary<string, object> input = AsMap(Get(payload, "input"));
        Check(input != null && input.Count == 0, label + ": input is an empty object");
    }

    // ------------------------------------------------------------------
    //  3. Draft merge + sentence-level heartbeats + duplicate
    //     finalization, on one offline session ending in a clean
    //     task-finished (finishSent simulated right before it).
    // ------------------------------------------------------------------
    private static void DraftHeartbeatFinals()
    {
        previews.Clear();
        object session = NewInstance(false);
        try
        {
            ArmOffline(session);
            Inject(session, TaskStarted);
            Check(Flag(session, startedField) && !Flag(session, failedField),
                "task-started flips started without failing");
            Check(wsField.GetValue(session) == null, "injected task-started needs no socket");

            // Draft: recorded for preview only, never in finals.
            Inject(session, SentenceFrame(1, DraftOne, false));
            Check(Finals(session).Count == 0 && Drafts(session).Count == 1,
                "a draft enters the draft table only, never finals");
            Check(DraftOne.Equals(Drafts(session)[1]), "draft text is stored by sentence id");
            Check(DraftOne.Equals(LastPreview()), "preview = finals (empty) + current draft");
            Inject(session, SentenceFrame(1, FinalOne, false));
            Check(Finals(session).Count == 0 && FinalOne.Equals(Drafts(session)[1]),
                "a later draft for the same id overwrites in place");
            Check(FinalOne.Equals(LastPreview()), "preview tracks the newest draft");

            // Sentence-level heartbeats: event form, node form and the
            // top-level heartbeat event must all be ignored.
            int previewBefore = previews.Count;
            int draftsBefore = Drafts(session).Count;
            Inject(session, TopHeartbeat);
            Inject(session, HeartbeatEventForm(3));
            Inject(session, HeartbeatNodeForm(4));
            Check(previews.Count == previewBefore, "heartbeats never reach the preview");
            Check(Drafts(session).Count == draftsBefore
                && !Drafts(session).ContainsKey(3) && !Drafts(session).ContainsKey(4),
                "heartbeats never become drafts");
            Check(Finals(session).Count == 0, "heartbeats leave finals untouched");

            // Finalization + duplicate finalization.
            Inject(session, SentenceFrame(1, FinalOne, true));
            Check(Finals(session).Count == 1 && FinalOne.Equals(Finals(session)[1]),
                "sentence_end moves the text into finals");
            Check(Drafts(session).Count == 0, "finalizing clears the draft slot");
            Check(FinalOne.Equals(LastPreview()), "preview becomes the finals join");
            Inject(session, SentenceFrame(1, FinalOne, true));
            Inject(session, SentenceFrame(1, FinalOne, true));
            Check(Finals(session).Count == 1, "duplicate finalization never duplicates the sentence");
            Check(FinalOne.Equals(LastPreview()), "duplicate finalization keeps one join");

            // A second sentence, then a clean finish.
            Inject(session, SentenceFrame(2, DraftTwo, false));
            Check((FinalOne + DraftTwo).Equals(LastPreview()),
                "preview joins finalized text with the open draft");
            Inject(session, SentenceFrame(2, FinalTwo, true));
            Check((FinalOne + FinalTwo).Equals(LastPreview()),
                "preview joins finals in sentence order");
            MarkFinishSent(session);   // worker never ran: simulate finish-task sent
            Inject(session, TaskFinished);
            Check(Flag(session, finishedField) && !Flag(session, failedField),
                "task-finished after finish-task completes the session");
            string joined = FinalOne + FinalTwo;
            Check(joined.Equals(finish.Invoke(session, new object[] { 1000 })),
                "Finish returns the joined finals");
            Check(joined.Equals(finish.Invoke(session, new object[] { 1000 })),
                "Finish is repeatable after completion");
        }
        finally
        {
            ((IDisposable)session).Dispose();
        }
        Pass("drafts: preview-only, overwritten in place; heartbeats: all three forms ignored; "
            + "duplicate finals idempotent; clean task-finished (finish-task simulated) joins and Finish is repeatable");
    }

    // ------------------------------------------------------------------
    //  4. Premature termination: task-finished arriving before the
    //     client sent finish-task must roll the whole session back to
    //     the failed state -- nothing may be delivered.
    // ------------------------------------------------------------------
    private static void PrematureFinishFails()
    {
        previews.Clear();
        object session = NewInstance(false);
        try
        {
            ArmOffline(session);
            Inject(session, TaskStarted);
            Inject(session, SentenceFrame(1, FinalOne, true));
            Check(Finals(session).Count == 1, "a closed sentence is final before the server cut-off");
            // finishSent stays false: the server ended the task on its own.
            Inject(session, TaskFinished);
            Check(Flag(session, failedField),
                "task-finished before finish-task was sent fails the session");
            Check(!Flag(session, finishedField),
                "a premature task-finished never completes the session");
            Check(finish.Invoke(session, new object[] { 500 }) == null,
                "Finish returns null on premature termination (nothing delivered)");
            Check(FinalOne.Equals(Finals(session)[1]),
                "finals stay recorded but are never delivered");
        }
        finally
        {
            ((IDisposable)session).Dispose();
        }
        Pass("premature finish: server cut-off before finish-task fails the session, Finish null");
    }

    // ------------------------------------------------------------------
    //  5. Unfinished-draft rollback: finish-task already sent, but a
    //     non-empty open draft at task-finished must still fail the
    //     session and Finish must deliver nothing.
    // ------------------------------------------------------------------
    private static void UnfinishedDraftFallback()
    {
        previews.Clear();
        object session = NewInstance(false);
        try
        {
            ArmOffline(session);
            Inject(session, TaskStarted);
            Inject(session, SentenceFrame(1, FinalOne, true));
            Inject(session, SentenceFrame(2, DraftOpen, false));
            Check((FinalOne + DraftOpen).Equals(LastPreview()),
                "the open draft is previewed before the finish");
            Check(Finals(session).Count == 1, "only the closed sentence is final");
            MarkFinishSent(session);   // finish-task sent: the open draft is the only failure cause
            Inject(session, TaskFinished);
            Check(Flag(session, failedField),
                "task-finished after finish-task with an open non-empty draft fails the session");
            Check(!Flag(session, finishedField),
                "an unfinished draft never completes the session");
            Check(finish.Invoke(session, new object[] { 500 }) == null,
                "Finish returns null when a draft was left open (rolled back, not delivered)");
            SortedDictionary<int, string> finals = Finals(session);
            Check(finals.Count == 1 && FinalOne.Equals(finals[1]),
                "finals keep exactly the closed sentence");
            Check(DraftOpen.Equals(Drafts(session)[2]),
                "the open draft stays out of delivery");
        }
        finally
        {
            ((IDisposable)session).Dispose();
        }
        Pass("unfinished draft fallback: open draft fails task-finished even after finish-task, "
            + "Finish returns null, the draft never reaches delivery");
    }

    // ------------------------------------------------------------------
    //  6. Edge drafts: empty text does not count as open content at the
    //     finish, and the transcript key feeds the same merge rules.
    // ------------------------------------------------------------------
    private static void EdgeDrafts()
    {
        previews.Clear();
        object session = NewInstance(true);
        try
        {
            ArmOffline(session);
            Inject(session, TaskStarted);
            Inject(session, SentenceFrame(9, "", false));
            Check(Drafts(session).ContainsKey(9) && Drafts(session)[9].Length == 0,
                "an empty-text draft is recorded as empty");
            Inject(session, TranscriptFrame(1, TransDraft, false));
            Check(TransDraft.Equals(Drafts(session)[1]),
                "the transcript key is used when text is absent");
            Check(TransDraft.Equals(LastPreview()), "transcript drafts preview like text drafts");
            Inject(session, TranscriptFrame(1, TransFinal, true));
            Check(TransFinal.Equals(Finals(session)[1]),
                "transcript finals finalize like text finals");
            MarkFinishSent(session);   // normal finish: simulate finish-task sent
            Inject(session, TaskFinished);
            Check(Flag(session, finishedField) && !Flag(session, failedField),
                "empty drafts do not count as open content after finish-task");
            Check(TransFinal.Equals(finish.Invoke(session, new object[] { 500 })),
                "Finish delivers finals while empty drafts roll back");
        }
        finally
        {
            ((IDisposable)session).Dispose();
        }
        Pass("edge drafts: empty text is not open content, transcript key fallback works");
    }
}
'@

$src = Join-Path ([IO.Path]::GetTempPath()) ("ptt-live-src-" + [Guid]::NewGuid().ToString('N') + ".cs")
$out = Join-Path ([IO.Path]::GetTempPath()) ("ptt-live-" + [Guid]::NewGuid().ToString('N') + ".exe")
try {
    [IO.File]::WriteAllText($src, $LiveProbeSource, (New-Object System.Text.UTF8Encoding($true)))
    & "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /main:LiveProbe /platform:x64 /optimize+ /langversion:5 /codepage:65001 /utf8output /out:$out /r:System.Web.Extensions.dll $src
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    & $out $dist
    exit $LASTEXITCODE
} finally {
    foreach ($f in @($src, $out)) {
        if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -ErrorAction SilentlyContinue }
    }
}
