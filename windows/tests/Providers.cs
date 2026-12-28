// Offline provider, routing-order, usage-mapping and settings-format check.
// Compile alongside the application sources with /main:Providers
// (C# 5, x64). No network, no audio device, and no real user configuration
// is touched:
//   * public provider registry / Find / Run argument validation are called
//     directly -- Run is only invoked on paths that fail synchronously
//     before any request is dispatched;
//   * private helpers (route resolution, multipart building, response
//     parsing, usage platform codes, settings state normalization) are
//     invoked through reflection, mirroring tests/Silence.cs;
//   * the settings round-trip section redirects BOTH private StorePath and
//     StorePathV3 to a fresh temp folder (under %TEMP%\opencode) before any
//     file is written -- StorePathV3 points at a not-yet-existing file so
//     Settings.Load falls back to the legacy settings.bin -- and restores
//     both values afterwards; the section is skipped -- not failed -- when
//     the runtime forbids the redirect. The v3 universal model (Prefs) is
//     round-tripped through Prefs.Save/Load on the same temp paths;
//   * Usage is set to memory only (_loaded=true, _path=null) before any
//     test request is recorded, so the real usage.bin is never read or
//     written; platform codes cover all six channels (siliconflow /
//     deepseek / bailian / openai / groq / custom);
//   * Settings.ApplyState (legacy sf/ds/bl + order token) is asserted
//     against the migrated two-slot Prefs mapping: a single-segment order
//     token EXPLICITLY DISABLES the backup, a missing or invalid token
//     resolves by the default priority siliconflow > bailian > deepseek
//     taking the first two keyed channels (an sf+ds-only legacy config
//     thereby keeps its siliconflow + deepseek default), and the third
//     chain level is dropped by the two-slot Main/Backup model;
//   * Settings.ApplyLegacyFields is additionally invoked directly with
//     hand-built v3 Prefs: an openai-only main maps no legacy key fields
//     yet keeps a one-link order, and a null/empty/whitespace main key is
//     treated as unconfigured (Ready=false, Order=null).
using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static class Providers
{
    private static void Check(bool valid, string label)
    {
        if (!valid) { throw new Exception(label); }
    }

    private static void Pass(string label)
    {
        Console.WriteLine("[PASS] " + label);
    }

    private static MethodInfo Method(Type type, string name, Type[] parameters)
    {
        MethodInfo method = type.GetMethod(name,
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            null, parameters, null);
        if (method == null)
        {
            throw new Exception(type.Name + "." + name + " was not found.");
        }
        return method;
    }

    private static void ExpectThrows(Type exceptionType, Action action, string label)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            if (ex.GetType() != exceptionType)
            {
                throw new Exception(label + ": expected " + exceptionType.Name
                    + ", got " + ex.GetType().Name + " (" + ex.Message + ")");
            }
            return;
        }
        throw new Exception(label + ": expected " + exceptionType.Name + ", no exception");
    }

    // Settings.Order 断言（v3 主备迁移后长度 1..2）：primary=null 表示未
    // 配置；backup=null 表示该级备用显式关闭。
    private static void CheckOrder(string primary, string backup, string label)
    {
        if (primary == null)
        {
            Check(Settings.Order == null && !Settings.Ready,
                label + ": expected unconfigured (Order == null)");
            return;
        }
        Check(Settings.Ready, label + ": expected Settings.Ready");
        if (backup == null)
        {
            Check(Settings.Order.Length == 1 && Settings.Order[0] == primary,
                label + ": expected Order == [" + primary + "] (backup disabled)");
        }
        else
        {
            Check(Settings.Order.Length == 2 && Settings.Order[0] == primary
                && Settings.Order[1] == backup,
                label + ": expected Order == [" + primary + ", " + backup + "]");
        }
    }

    // Settings.Current（Prefs）主备断言：Main 必在；Backup 为 null 表示该
    // 级备用显式关闭（不回退默认、不替换第三家）。
    private static void CheckPrefs(string mainId, string backupId, string label)
    {
        Prefs prefs = Settings.Current;
        Check(prefs != null && prefs.Main != null && prefs.Main.Id == mainId,
            label + ": Current.Main expected " + mainId);
        if (backupId == null)
        {
            Check(prefs.Backup == null,
                label + ": Current.Backup expected explicitly disabled (null)");
        }
        else
        {
            Check(prefs.Backup != null && prefs.Backup.Id == backupId,
                label + ": Current.Backup expected " + backupId);
        }
    }

    private static bool ContainsBytes(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0) { return true; }
        int limit = haystack.Length - needle.Length;
        for (int i = 0; i <= limit; i++)
        {
            int j = 0;
            while (j < needle.Length && haystack[i + j] == needle[j]) { j++; }
            if (j == needle.Length) { return true; }
        }
        return false;
    }

    // Recognition.Resolve（私有）反射调用：主备解析断言。
    private static void ResolveCase(string[] order, string sf, string ds, string bl,
        string expectPrimaryId, string expectBackupId, string label)
    {
        Type providerType = typeof(Recognition).GetNestedType("Provider");
        MethodInfo resolve = Method(typeof(Recognition), "Resolve", new Type[]
            {
                typeof(string[]), typeof(string), typeof(string), typeof(string),
                providerType.MakeByRefType(), typeof(string).MakeByRefType(),
                providerType.MakeByRefType(), typeof(string).MakeByRefType()
            });
        object[] args = new object[] { order, sf, ds, bl, null, null, null, null };
        resolve.Invoke(null, args);
        Recognition.Provider primary = (Recognition.Provider)args[4];
        Recognition.Provider backup = (Recognition.Provider)args[6];
        Check(primary != null && primary.Id == expectPrimaryId,
            label + ": primary expected " + expectPrimaryId);
        if (expectBackupId == null)
        {
            Check(backup == null, label + ": backup expected disabled");
        }
        else
        {
            Check(backup != null && backup.Id == expectBackupId,
                label + ": backup expected " + expectBackupId);
        }
    }

    // Recognition.BuildMultipart（私有）反射调用：multipart 形状断言。
    private static string BuildMultipartCase(byte[] wav, string model,
        bool expectModel, string label)
    {
        MethodInfo build = Method(typeof(Recognition), "BuildMultipart", new Type[]
            {
                typeof(byte[]), typeof(string),
                typeof(byte[]).MakeByRefType(), typeof(string).MakeByRefType()
            });
        object[] args = new object[] { wav, model, null, null };
        build.Invoke(null, args);
        byte[] body = (byte[])args[2];
        string contentType = (string)args[3];
        Check(body != null && body.Length > wav.Length && contentType != null,
            label + ": outputs present");
        Check(contentType.StartsWith("multipart/form-data; boundary=----asr-",
            StringComparison.Ordinal), label + ": content type");
        string boundary = contentType.Substring(contentType.IndexOf(
            "boundary=", StringComparison.Ordinal) + 9);
        // 头尾段为 ASCII；WAV 字节 >0x7F 解码为 '?'，不影响断言。
        string text = Encoding.ASCII.GetString(body);
        Check(text.StartsWith("--" + boundary, StringComparison.Ordinal),
            label + ": body starts with boundary");
        Check(text.EndsWith("--" + boundary + "--\r\n", StringComparison.Ordinal),
            label + ": closing boundary");
        Check(text.IndexOf(
            "Content-Disposition: form-data; name=\"file\"; filename=\"audio.wav\"",
            StringComparison.Ordinal) >= 0, label + ": file part present");
        bool hasModel = text.IndexOf(
            "Content-Disposition: form-data; name=\"model\"",
            StringComparison.Ordinal) >= 0;
        Check(hasModel == expectModel, label + ": model field presence");
        if (expectModel && model != null)
        {
            Check(text.IndexOf(model, StringComparison.Ordinal) >= 0,
                label + ": model name embedded");
        }
        Check(ContainsBytes(body, wav), label + ": wav payload embedded verbatim");
        return boundary;
    }

    private static void ApplyCase(MethodInfo apply, string sf, string ds, string bl, string order)
    {
        apply.Invoke(null, new object[] { sf, ds, bl, order });
    }

    public static int Main()
    {
        try
        {
            // ---------- 1. 契约面（供 Program/Dashboard 接入的字段与方法） ----------
            Check(typeof(Settings).GetField("Bl") != null, "Settings.Bl must exist");
            FieldInfo orderField = typeof(Settings).GetField("Order");
            Check(orderField != null && orderField.FieldType == typeof(string[]),
                "Settings.Order must be a string[] field");
            PropertyInfo readyProperty = typeof(Settings).GetProperty("Ready");
            Check(readyProperty != null && readyProperty.PropertyType == typeof(bool),
                "Settings.Ready must be a bool property");
            FieldInfo currentField = typeof(Settings).GetField("Current");
            Check(currentField != null && currentField.FieldType == typeof(Prefs),
                "Settings.Current must be a Prefs field");
            Check(typeof(Prefs).GetField("Main") != null && typeof(Prefs).GetField("Backup") != null
                && typeof(Prefs).GetField("Editor") != null && typeof(Prefs).GetField("Workspace") != null
                && typeof(Prefs).GetField("Live") != null && typeof(Prefs).GetField("Polish") != null,
                "Prefs must expose Main/Backup/Editor/Workspace/Live/Polish");
            Check(typeof(Prefs).GetMethod("Load", new Type[] { typeof(string), typeof(byte[]) }) != null,
                "Prefs.Load(storePath, entropy) must exist");
            Check(typeof(Prefs).GetMethod("Save", new Type[]
                { typeof(Prefs), typeof(string), typeof(byte[]) }) != null,
                "Prefs.Save(prefs, storePath, entropy) must exist");
            Check(typeof(Prefs).GetMethod("MigrateLegacy", new Type[]
                { typeof(string), typeof(string), typeof(string), typeof(string) }) != null,
                "Prefs.MigrateLegacy(sf, ds, bl, order) must exist");
            const BindingFlags hiddenStatic = BindingFlags.Static | BindingFlags.NonPublic;
            Check(typeof(Settings).GetField("StorePath", hiddenStatic) != null,
                "private Settings.StorePath must exist");
            Check(typeof(Settings).GetField("StorePathV3", hiddenStatic) != null,
                "private Settings.StorePathV3 must exist");
            Check(typeof(Settings).GetField("Entropy", hiddenStatic) != null,
                "private Settings.Entropy must exist");
            Check(typeof(Usage).GetMethod("Today", new Type[] { typeof(string), typeof(string) }) != null,
                "Usage.Today(key, provider) must exist");
            Check(typeof(Usage).GetMethod("Record", new Type[] { typeof(string), typeof(string), typeof(long) }) != null,
                "Usage.Record(key, provider, seconds) must exist");
            Check(typeof(Usage).GetMethod("Today", new Type[] { typeof(string), typeof(bool) }) != null,
                "legacy Usage.Today(key, deep) must stay for Dashboard");
            Check(typeof(Usage).GetMethod("Record", new Type[] { typeof(string), typeof(bool), typeof(long) }) != null,
                "legacy Usage.Record(key, deep, seconds) must stay");
            Check(typeof(Recognition).GetMethod("Run", new Type[]
                { typeof(byte[]), typeof(string), typeof(string), typeof(string), typeof(string[]), typeof(CancellationToken) }) != null,
                "new Run(wav, sf, ds, bl, order, ct) must exist");
            Check(typeof(Recognition).GetMethod("Run", new Type[]
                { typeof(byte[]), typeof(string), typeof(string), typeof(CancellationToken) }) != null,
                "legacy Run(wav, sf, ds, ct) must stay for Program");
            Check(typeof(Recognition).GetMethod("RunPair", new Type[]
                { typeof(byte[]), typeof(Channel), typeof(Channel), typeof(CancellationToken) }) != null,
                "universal RunPair(wav, main, backup, ct) must exist");
            Pass("contract surface: Prefs/v3 storage, Settings legacy fields, Usage API, Run + RunPair");

            // ---------- 2. 平台注册表 ----------
            Recognition.Provider sf = Recognition.SiliconFlow;
            Recognition.Provider bl = Recognition.Bailian;
            Recognition.Provider ds = Recognition.DeepSeek;
            Check(Recognition.Providers.Length == 3, "provider registry size");
            Check(Recognition.Providers[0].Id == "siliconflow"
                && Recognition.Providers[1].Id == "bailian"
                && Recognition.Providers[2].Id == "deepseek",
                "default preference order siliconflow > bailian > deepseek");
            Check(sf.Url == "https://api.siliconflow.cn/v1/audio/transcriptions"
                && sf.Model == "FunAudioLLM/SenseVoiceSmall",
                "siliconflow endpoint/model");
            Check(bl.Url == "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions"
                && bl.Model == "qwen3-asr-flash",
                "bailian qwen3-asr-flash endpoint/model");
            Check(ds.Url == "https://api.deepseek.com/v1/tools/asr" && ds.Model == null,
                "deepseek endpoint / file-only multipart");
            Check(Recognition.Find("siliconflow") == sf && Recognition.Find("sf") == sf,
                "Find siliconflow by id and short code");
            Check(Recognition.Find("bailian") == bl && Recognition.Find("bl") == bl,
                "Find bailian by id and short code");
            Check(Recognition.Find("deepseek") == ds && Recognition.Find("ds") == ds,
                "Find deepseek by id and short code");
            Check(Recognition.Find(" groq ") == null && Recognition.Find("") == null
                && Recognition.Find(null) == null,
                "unknown platforms are not found");
            Pass("provider registry: 3 platforms, endpoints, models, Find");

            // ---------- 3. Hedge 窗口 = 2 秒（「2 秒备用」约定） ----------
            FieldInfo hedgeField = typeof(Recognition).GetField("HedgeDelayMs",
                BindingFlags.Static | BindingFlags.NonPublic);
            Check(hedgeField != null && (int)hedgeField.GetValue(null) == 2000,
                "HedgeDelayMs must be 2000 ms");
            Pass("backup hedge window is 2 seconds");

            // ---------- 4. 主备解析（Recognition.Resolve，私有） ----------
            ResolveCase(null, "k-sf", "k-ds", null, "siliconflow", "deepseek",
                "legacy keys default to siliconflow + deepseek");
            ResolveCase(null, "k-sf", null, null, "siliconflow", null,
                "single key has no backup");
            ResolveCase(null, "k-sf", null, "k-bl", "siliconflow", "bailian",
                "default preference picks bailian before deepseek when keyed");
            ResolveCase(null, "k-sf", "k-ds", "k-bl", "siliconflow", "bailian",
                "default backup with all keys is bailian");
            ResolveCase(null, null, "k-ds", "k-bl", "bailian", "deepseek",
                "default without siliconflow key starts at bailian");
            ResolveCase(null, null, null, null, "siliconflow", null,
                "no keys at all keeps siliconflow placeholder (Run reports missing key)");
            ResolveCase(new string[] { "bailian", "siliconflow" }, "k-sf", null, "k-bl",
                "bailian", "siliconflow", "explicit order is honored (bailian primary)");
            ResolveCase(new string[] { "deepseek" }, "k-sf", "k-ds", null,
                "deepseek", null, "explicit deepseek primary disables backup");
            ResolveCase(new string[] { "siliconflow" }, "k-sf", "k-ds", null,
                "siliconflow", null, "explicit disable does not fall back to deepseek");
            ResolveCase(new string[] { "siliconflow", "bailian" }, "k-sf", "k-ds", null,
                "siliconflow", null, "keyless backup is dropped, not substituted");
            ResolveCase(new string[] { "siliconflow", "siliconflow" }, "k-sf", "k-ds", null,
                "siliconflow", null, "duplicate order entries disable backup");
            ResolveCase(new string[] { "nobody" }, "k-sf", "k-ds", null,
                "siliconflow", "deepseek", "unknown primary falls back to default");
            ResolveCase(new string[] { "bailian", "deepseek" }, null, "k-ds", "k-bl",
                "bailian", "deepseek", "bailian primary with deepseek backup");
            Pass("route resolution: explicit order, defaults, disable, keyless fallback");

            // ---------- 5. Run 参数校验（同步抛出，绝不触网） ----------
            byte[] wav = new byte[512];
            for (int i = 0; i < wav.Length; i++) { wav[i] = (byte)(i * 7 + 3); }
            CancellationToken token = CancellationToken.None;
            ExpectThrows(typeof(ArgumentNullException), delegate
                { Recognition.Run(null, "k", null, null, null, token); },
                "new Run null wav");
            ExpectThrows(typeof(ArgumentException), delegate
                { Recognition.Run(new byte[0], "k", null, null, null, token); },
                "new Run empty wav");
            ExpectThrows(typeof(ArgumentException), delegate
                { Recognition.Run(wav, null, null, null, new string[] { "siliconflow" }, token); },
                "new Run missing primary key");
            ExpectThrows(typeof(ArgumentException), delegate
                { Recognition.Run(wav, "k\u00E9", null, null, new string[] { "siliconflow" }, token); },
                "new Run non-ascii primary key");
            ExpectThrows(typeof(ArgumentException), delegate
                { Recognition.Run(wav, null, null, null, null, token); },
                "new Run no keys at all");
            ExpectThrows(typeof(ArgumentNullException), delegate
                { Recognition.Run(null, "k", null, token); }, "legacy Run null wav");
            ExpectThrows(typeof(ArgumentException), delegate
                { Recognition.Run(wav, null, null, token); }, "legacy Run missing sf");
            ExpectThrows(typeof(ArgumentException), delegate
                { Recognition.Run(wav, "k\u00E9", null, token); }, "legacy Run non-ascii sf");
            Pass("Run argument validation is synchronous (no request dispatched)");

            // ---------- 6. multipart 形状（三平台） ----------
            string b1 = BuildMultipartCase(wav, "FunAudioLLM/SenseVoiceSmall", true,
                "siliconflow multipart");
            string b2 = BuildMultipartCase(wav, null, false, "deepseek file-only multipart");
            Check(!b1.Equals(b2),
                "boundaries must differ across builds (random)");
            string json = Encoding.UTF8.GetString(Recognition.BailianBody(wav));
            Check(json.Contains("qwen3-asr-flash") && json.Contains("input_audio") &&
                json.Contains("data:audio/wav;base64," + Convert.ToBase64String(wav)),
                "Bailian audio message");
            Check(Recognition.BailianBody(new byte[3840044]).Length > 5000000, "two-minute WAV");
            Check(Recognition.BailianText(Encoding.UTF8.GetBytes(
                "{\"choices\":[{\"message\":{\"content\":\"你好\"}}]}"), 200) == "你好", "Bailian response");
            ExpectThrows(typeof(Recognition.AsrApiException), delegate {
                Recognition.BailianText(Encoding.UTF8.GetBytes("{\"choices\":[]}"), 200);
            }, "malformed Bailian response");
            Pass("platform-specific request and response formats");

            int calls = 0;
            string winner = Recognition.DispatchAsync(3, i => {
                Check(i == calls++, "dispatch sequence");
                var task = new TaskCompletionSource<string>();
                if (i == 2) task.SetResult("third");
                else task.SetException(new Recognition.AsrApiException("limited", 429));
                return task.Task;
            }, 4000, token).GetAwaiter().GetResult();
            Check(calls == 3 && winner == "third", "two 429s advance immediately");
            calls = 0;
            winner = Recognition.DispatchAsync(3, i => {
                calls++;
                return i == 0 ? new TaskCompletionSource<string>().Task : Task.FromResult("second");
            }, 10, token).GetAwaiter().GetResult();
            Check(calls == 2 && winner == "second", "hedge without extra third request");
            Pass("sequential rate limits and delayed fallback");

            // ---------- 7. 响应解析（静音兼容：text 允许空串） ----------
            MethodInfo parse = Method(typeof(Recognition), "ParseText", new Type[]
                { typeof(byte[]), typeof(int), typeof(string), typeof(string), typeof(string),
                typeof(bool) });
            string parsed = (string)parse.Invoke(null, new object[]
                { Encoding.UTF8.GetBytes("{\"text\":\"\u4F60\u597D\"}"), 200, "e1", "e2", "k", true });
            Check(parsed == "\u4F60\u597D", "ParseText returns the text field");
            parsed = (string)parse.Invoke(null, new object[]
                { Encoding.UTF8.GetBytes("{\"text\":\"\"}"), 200, "e1", "e2", "k", true });
            Check(parsed != null && parsed.Length == 0,
                "silence may legitimately return an empty text (compat)");
            try
            {
                parse.Invoke(null, new object[]
                    { Encoding.UTF8.GetBytes("not json"), 200, "e1", "e2", "k", true });
                Check(false, "invalid JSON must fail");
            }
            catch (TargetInvocationException ex)
            {
                Check(ex.InnerException is Recognition.AsrApiException,
                    "invalid JSON raises AsrApiException");
            }
            try
            {
                parse.Invoke(null, new object[]
                    { Encoding.UTF8.GetBytes("{\"other\":1}"), 200, "e1", "e2", "k", true });
                Check(false, "missing text must fail");
            }
            catch (TargetInvocationException ex)
            {
                Check(ex.InnerException is Recognition.AsrApiException,
                    "missing text raises AsrApiException");
            }
            Pass("response parsing: text field, empty-on-silence, JSON errors");

            // ---------- 8. 用量平台映射（纯函数 + 内存隔离，不触真实用量文件） ----------
            MethodInfo codeOf = Method(typeof(Usage), "TryPlatformCode", new Type[]
                { typeof(string), typeof(int).MakeByRefType() });
            object[] codeArgs = new object[] { "bailian", 0 };
            Check((bool)codeOf.Invoke(null, codeArgs) && (int)codeArgs[1] == 2,
                "bailian maps to platform code 2");
            codeArgs = new object[] { "siliconflow", 0 };
            Check((bool)codeOf.Invoke(null, codeArgs) && (int)codeArgs[1] == 0,
                "siliconflow maps to 0");
            codeArgs = new object[] { "deepseek", 0 };
            Check((bool)codeOf.Invoke(null, codeArgs) && (int)codeArgs[1] == 1,
                "deepseek maps to 1");
            codeArgs = new object[] { "openai", 0 };
            Check((bool)codeOf.Invoke(null, codeArgs) && (int)codeArgs[1] == 3,
                "openai maps to 3");
            codeArgs = new object[] { "groq", 0 };
            Check((bool)codeOf.Invoke(null, codeArgs) && (int)codeArgs[1] == 4,
                "groq maps to 4");
            codeArgs = new object[] { "custom", 0 };
            Check((bool)codeOf.Invoke(null, codeArgs) && (int)codeArgs[1] == 5,
                "custom maps to 5");
            codeArgs = new object[] { " BL ", 0 };
            Check((bool)codeOf.Invoke(null, codeArgs) && (int)codeArgs[1] == 2,
                "short codes and case/whitespace are tolerated");
            codeArgs = new object[] { "grok", 0 };
            Check(!(bool)codeOf.Invoke(null, codeArgs), "unknown platform is rejected");
            MethodInfo bucketId = Method(typeof(Usage), "BucketId",
                new Type[] { typeof(string), typeof(int) });
            string sBucket = (string)bucketId.Invoke(null, new object[] { "key", 0 });
            string dBucket = (string)bucketId.Invoke(null, new object[] { "key", 1 });
            string bBucket = (string)bucketId.Invoke(null, new object[] { "key", 2 });
            string oBucket = (string)bucketId.Invoke(null, new object[] { "key", 3 });
            string gBucket = (string)bucketId.Invoke(null, new object[] { "key", 4 });
            string cBucket = (string)bucketId.Invoke(null, new object[] { "key", 5 });
            string sBucketAgain = (string)bucketId.Invoke(null, new object[] { "key", 0 });
            Check(sBucket.Length == 65 && sBucket[0] == 's', "siliconflow bucket prefix");
            Check(dBucket.Length == 65 && dBucket[0] == 'd', "deepseek bucket prefix");
            Check(bBucket.Length == 65 && bBucket[0] == 'b', "bailian bucket prefix");
            Check(oBucket.Length == 65 && oBucket[0] == 'o', "openai bucket prefix");
            Check(gBucket.Length == 65 && gBucket[0] == 'g', "groq bucket prefix");
            Check(cBucket.Length == 65 && cBucket[0] == 'c', "custom bucket prefix");
            Check(!sBucket.Equals(dBucket) && !sBucket.Equals(bBucket) && !dBucket.Equals(bBucket)
                && !oBucket.Equals(gBucket) && !oBucket.Equals(cBucket) && !gBucket.Equals(cBucket)
                && !sBucket.Equals(oBucket) && !dBucket.Equals(gBucket) && !bBucket.Equals(cBucket),
                "platforms never share buckets");
            Check(sBucket.Equals(sBucketAgain), "bucket ids are stable");
            // 内存隔离先行：置 _loaded=true、_path=null，真实 usage.bin 绝不
            // 被读取或写入，全部记账只进进程内字典。
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            typeof(Usage).GetField("_loaded", hidden).SetValue(null, true);
            typeof(Usage).GetField("_path", hidden).SetValue(null, null);
            Usage.Record("fixture", "bailian", 3);
            Usage.Record("fixture", "bailian", 4);
            Usage.Record("fixture", "deepseek", 9);
            Usage.Record("fixture", "openai", 5);
            long[] blDay = Usage.Today("fixture", "bailian");
            Check(blDay[0] == 2 && blDay[1] == 7 && Usage.Today("fixture", "deepseek")[1] == 9
                && Usage.Today("fixture", "openai")[0] == 1 && Usage.Today("fixture", "openai")[1] == 5
                && Usage.Today("other", "bailian")[0] == 0 && Usage.Today("fixture", false)[0] == 0,
                "today counts requests and seconds by platform and key");
            Pass("usage mapping: six platforms, isolated stable buckets, memory-only stats");

            // ---------- 9. Settings 状态解析（ApplyState → Prefs.MigrateLegacy → 旧字段映射） ----------
            MethodInfo apply = Method(typeof(Settings), "ApplyState", new Type[]
                { typeof(string), typeof(string), typeof(string), typeof(string) });
            ApplyCase(apply, "k1", "k2", null, null);
            Check(Settings.Sf == "k1" && Settings.Ds == "k2" && Settings.Bl == null,
                "apply: keys normalized");
            CheckOrder("siliconflow", "deepseek", "legacy sf+ds config keeps the two-route default");
            CheckPrefs("siliconflow", "deepseek", "legacy sf+ds default");
            ApplyCase(apply, "k1", null, null, null);
            CheckOrder("siliconflow", null, "single key config has no backup");
            ApplyCase(apply, "k1", "k2", "k3", null);
            CheckOrder("siliconflow", "bailian",
                "three keys without a token resolve by default priority to siliconflow + bailian");
            Check(Settings.Sf == "k1" && Settings.Bl == "k3" && Settings.Ds == null,
                "on-chain keys map by platform id, off-chain deepseek does not");
            ApplyCase(apply, "k1", null, "k3", null);
            CheckOrder("siliconflow", "bailian",
                "sf+bl without a token defaults to siliconflow + bailian (bailian is keyed)");
            ApplyCase(apply, "k1", "k2", "k3", "bailian>siliconflow");
            CheckOrder("bailian", "siliconflow", "explicit any order (bailian primary)");
            CheckPrefs("bailian", "siliconflow", "explicit chain");
            Check(Settings.Bl == "k3" && Settings.Sf == "k1" && Settings.Ds == null,
                "chain keys map by platform id, off-chain deepseek does not");
            ApplyCase(apply, "k1", "k2", "k3", "deepseek>bailian");
            CheckOrder("deepseek", "bailian", "explicit deepseek primary");
            ApplyCase(apply, "k1", "k2", "k3", "bailian>deepseek>siliconflow");
            CheckOrder("bailian", "deepseek", "third level is dropped by the two-slot migration");
            ApplyCase(apply, "k1", "k2", "k3", "siliconflow");
            CheckOrder("siliconflow", null, "single-segment token EXPLICITLY disables the backup");
            CheckPrefs("siliconflow", null, "explicit disable keeps Current.Backup null");
            Check(Settings.Ds == null, "explicitly disabled deepseek key is not mapped");
            ApplyCase(apply, "k1", "k2", "k3", "deepseek");
            CheckOrder("deepseek", null, "single-segment disable works for any primary");
            ApplyCase(apply, "k1", null, "k3", "siliconflow>deepseek");
            CheckOrder("siliconflow", null, "keyless explicit backup is dropped, not substituted");
            ApplyCase(apply, "k1", "k2", "k3", "siliconflow>siliconflow");
            CheckOrder("siliconflow", null, "duplicate backup entry is dropped");
            ApplyCase(apply, "k1", "k2", "k3", "siliconflow>bailian>siliconflow");
            CheckOrder("siliconflow", "bailian", "later duplicate entry is removed, chain kept");
            ApplyCase(apply, "k1", "k2", "k3", "groq>deepseek");
            CheckOrder("siliconflow", "bailian",
                "unknown primary token falls back to the keyed default order");
            ApplyCase(apply, "k1", "k2", "k3", "a>b>c");
            CheckOrder("siliconflow", "bailian",
                "invalid a>b>c token falls back to the keyed default order");
            ApplyCase(apply, "  k1  ", "", " ", null);
            Check(Settings.Sf == "k1" && Settings.Ds == null && Settings.Bl == null,
                "apply: trims and empty-to-null");
            CheckOrder("siliconflow", null, "whitespace-only keys are unconfigured for backup");
            ApplyCase(apply, null, "k2", "k3", null);
            CheckOrder("bailian", "deepseek",
                "default without siliconflow key starts at bailian, deepseek backs up");
            ApplyCase(apply, null, "k2", null, null);
            CheckOrder("deepseek", null, "deepseek-only config");
            ApplyCase(apply, null, null, "k3", null);
            CheckOrder("bailian", null, "bailian-only config");
            ApplyCase(apply, null, null, null, null);
            CheckOrder(null, null, "nothing configured");
            Check(Settings.Current != null && Settings.Current.Main == null,
                "unconfigured keeps a null-Main Prefs in Settings.Current");
            Check(Settings.Current != null && Settings.Current.Editor == null
                && Settings.Current.Workspace != null && Settings.Current.Workspace.Length == 0
                && !Settings.Current.Live && !Settings.Current.Polish,
                "migration defaults: empty workspace, live/polish off, no editor");
            Pass("settings state: two-slot migration, explicit disable, malformed tokens");

            // ---------- 9b. ApplyLegacyFields 直连（v3 Prefs：仅 OpenAI 主路 / 空白主 Key 反例） ----------
            // v3 渠道不经 MigrateLegacy 归一化，直连私有 ApplyLegacyFields
            // 考察空白主 Key 的未配置语义；旧用例全部走 ApplyState，语义不变。
            MethodInfo applyLegacy = Method(typeof(Settings), "ApplyLegacyFields",
                new Type[] { typeof(Prefs) });

            // 仅 OpenAI 主路可用：通用渠道不映射旧三字段，主备链与 Ready 正常。
            Prefs openaiOnly = new Prefs();
            openaiOnly.Main = new Channel("openai", "k-oa",
                "https://api.openai.com/v1", "whisper-1");
            openaiOnly.Backup = null;
            openaiOnly.Editor = null;
            openaiOnly.Workspace = "";
            openaiOnly.Live = false;
            openaiOnly.Polish = false;
            applyLegacy.Invoke(null, new object[] { openaiOnly });
            CheckOrder("openai", null, "openai-only main keeps a one-link order");
            CheckPrefs("openai", null, "openai-only main");
            Check(Settings.Sf == null && Settings.Ds == null && Settings.Bl == null,
                "openai-only main maps no legacy key fields");

            // 空白主 Key 反例：null/空串/纯空白均视为未配置；已填的备用
            // Key 也不映射，整链不产出。
            string[] blankKeys = new string[] { null, "", "   ", " \t " };
            for (int i = 0; i < blankKeys.Length; i++)
            {
                Prefs blank = new Prefs();
                blank.Main = new Channel("siliconflow", blankKeys[i],
                    "https://api.siliconflow.cn/v1", "FunAudioLLM/SenseVoiceSmall");
                blank.Backup = new Channel("deepseek", "k-ds",
                    "https://api.deepseek.com/v1", "deepseek-asr");
                blank.Editor = null;
                blank.Workspace = "";
                blank.Live = false;
                blank.Polish = false;
                applyLegacy.Invoke(null, new object[] { blank });
                CheckOrder(null, null,
                    "blank main key is unconfigured (case " + i + ")");
                Check(Settings.Sf == null && Settings.Ds == null && Settings.Bl == null,
                    "blank main key maps no legacy fields (case " + i + ")");
                Check(Settings.Current == blank,
                    "blank main key keeps the raw prefs in Current (case " + i + ")");
            }
            Pass("ApplyLegacyFields: openai-only main, blank main key unconfigured");

            // ---------- 10. settings.bin / settings.v3.bin 兼容与往返（临时目录内，失败即跳过） ----------
            // 同时重定向 StorePath 与 StorePathV3：v3 指向临时目录中尚不存在
            // 的文件，使 Settings.Load 回退读旧 settings.bin；真实 %APPDATA%
            // 配置全程不被读取或写入。
            FieldInfo storeField = typeof(Settings).GetField("StorePath",
                BindingFlags.Static | BindingFlags.NonPublic);
            FieldInfo storeV3Field = typeof(Settings).GetField("StorePathV3",
                BindingFlags.Static | BindingFlags.NonPublic);
            FieldInfo entropyField = typeof(Settings).GetField("Entropy",
                BindingFlags.Static | BindingFlags.NonPublic);
            if (storeField == null || storeV3Field == null || entropyField == null)
            {
                Console.WriteLine("[SKIP] settings round-trip: private fields not found");
            }
            else
            {
                string originalStore = (string)storeField.GetValue(null);
                string originalStoreV3 = (string)storeV3Field.GetValue(null);
                byte[] entropy = (byte[])entropyField.GetValue(null);
                string tempDir = null;
                try
                {
                    tempDir = Path.Combine(Path.Combine(Path.GetTempPath(), "opencode"),
                        "ptt-providers-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(tempDir);
                    string legacyPath = Path.Combine(tempDir, "settings.bin");
                    string v3Path = Path.Combine(tempDir, "settings.v3.bin");
                    storeField.SetValue(null, legacyPath);
                    storeV3Field.SetValue(null, v3Path);   // 尚不存在 → Load 回退旧文件

                    // v1 旧文件：手造 [sf][1][ds] 布局，DPAPI 加密后落盘。
                    byte[] v1Plain;
                    using (MemoryStream stream = new MemoryStream())
                    {
                        using (BinaryWriter writer = new BinaryWriter(stream))
                        {
                            writer.Write("old-sf");
                            writer.Write((byte)1);
                            writer.Write("old-ds");
                        }
                        v1Plain = stream.ToArray();
                    }
                    File.WriteAllBytes(legacyPath,
                        ProtectedData.Protect(v1Plain, entropy, DataProtectionScope.CurrentUser));
                    Settings.Load();
                    Check(Settings.Sf == "old-sf" && Settings.Ds == "old-ds" && Settings.Bl == null,
                        "v1 file loads sf/ds untouched");
                    CheckOrder("siliconflow", "deepseek", "v1 file keeps the legacy two-route default");
                    CheckPrefs("siliconflow", "deepseek", "v1 migration");

                    // v2 落盘再读回（私有 Save 写旧布局；两级主备链：百炼 > 硅
                    // 基流动，第三段被两槽迁移丢弃）。
                    MethodInfo save = Method(typeof(Settings), "Save", new Type[]
                        { typeof(string), typeof(string), typeof(string), typeof(string) });
                    save.Invoke(null, new object[]
                        { "new-sf", "new-ds", "new-bl", "bailian>siliconflow>deepseek" });
                    Settings.Load();
                    Check(Settings.Sf == "new-sf" && Settings.Bl == "new-bl" && Settings.Ds == null,
                        "v2 round-trips the on-chain keys; off-chain deepseek is not mapped");
                    Check(String.Join(">", Settings.Order) == "bailian>siliconflow",
                        "v2 order migrates to two slots (third dropped)");
                    CheckPrefs("bailian", "siliconflow", "v2 migration");

                    // v2 文件以 v1 视角可读：解密后 ds 段之后仍有追加字节。
                    byte[] v2Plain = ProtectedData.Unprotect(
                        File.ReadAllBytes(legacyPath),
                        entropy, DataProtectionScope.CurrentUser);
                    using (MemoryStream stream = new MemoryStream(v2Plain, false))
                    using (BinaryReader reader = new BinaryReader(stream))
                    {
                        Check(reader.ReadString() == "new-sf", "v1 view: sf readable");
                        Check(reader.ReadByte() == 1 && reader.ReadString() == "new-ds",
                            "v1 view: ds readable");
                        Check(stream.Position < stream.Length,
                            "v2 appends after the v1 layout");
                    }

                    // v3 通用版：Prefs.Save 落 settings.v3.bin；Backup=null 为显
                    // 式关闭，往返保留；v3 在场时 Load 优先于旧文件。
                    Prefs v3 = new Prefs();
                    v3.Main = new Channel("siliconflow", "v3-sf",
                        "https://api.siliconflow.cn/v1", "FunAudioLLM/SenseVoiceSmall");
                    v3.Backup = null;   // 显式关闭备用
                    v3.Editor = new Channel("deepseek", "v3-edit",
                        "https://api.deepseek.com/v1", "deepseek-chat");
                    v3.Workspace = "ws-test";
                    v3.Live = true;
                    v3.Polish = false;
                    Prefs.Save(v3, v3Path, entropy);
                    Settings.Load();
                    Check(Settings.Current != null && Settings.Current.Main != null
                        && Settings.Current.Main.Id == "siliconflow"
                        && Settings.Current.Main.Key == "v3-sf"
                        && Settings.Current.Backup == null,
                        "v3 file wins over the legacy file and keeps the backup disabled");
                    CheckOrder("siliconflow", null, "v3 explicit disable round-trips");
                    Check(Settings.Current.Editor != null && Settings.Current.Editor.Id == "deepseek"
                        && Settings.Current.Editor.Key == "v3-edit"
                        && Settings.Current.Workspace == "ws-test"
                        && Settings.Current.Live && !Settings.Current.Polish,
                        "v3 round-trips editor/workspace/live/polish");

                    // v3 布局对旧程序兼容：解密后 v1/v2 主干占位仍可读。
                    byte[] v3Plain = ProtectedData.Unprotect(
                        File.ReadAllBytes(v3Path), entropy, DataProtectionScope.CurrentUser);
                    using (MemoryStream stream = new MemoryStream(v3Plain, false))
                    using (BinaryReader reader = new BinaryReader(stream))
                    {
                        Check(reader.ReadString() == "v3-sf",
                            "v3 legacy trunk: sf placeholder holds the siliconflow main key");
                        Check(reader.ReadByte() == 0 && reader.ReadByte() == 0,
                            "v3 legacy trunk: ds/bl placeholders off");
                        Check(reader.ReadString().Length == 0,
                            "v3 legacy trunk: order placeholder empty");
                        Check(reader.ReadString() == "ws-test",
                            "v3 extension: workspace follows the trunk");
                    }

                    // Prefs.Load 直接往返 + 缺失/不可解密文件按未配置处理。
                    Prefs reloaded = Prefs.Load(v3Path, entropy);
                    Check(reloaded != null && reloaded.Main != null && reloaded.Main.Key == "v3-sf"
                        && reloaded.Backup == null && reloaded.Editor != null
                        && reloaded.Editor.Key == "v3-edit" && reloaded.Workspace == "ws-test"
                        && reloaded.Live && !reloaded.Polish,
                        "Prefs.Load round-trips the full v3 model");
                    Check(Prefs.Load(Path.Combine(tempDir, "missing.bin"), entropy) == null,
                        "missing store file loads as unconfigured");
                    File.WriteAllBytes(Path.Combine(tempDir, "garbage.bin"), new byte[] { 1, 2, 3 });
                    Check(Prefs.Load(Path.Combine(tempDir, "garbage.bin"), entropy) == null,
                        "undecryptable store file loads as unconfigured");

                    // v3 两级链往返：Main + Backup 完整保留。
                    Prefs two = new Prefs();
                    two.Main = new Channel("siliconflow", "v3-sf",
                        "https://api.siliconflow.cn/v1", "FunAudioLLM/SenseVoiceSmall");
                    two.Backup = new Channel("bailian", "v3-bl",
                        "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen3-asr-flash");
                    two.Editor = null;
                    two.Workspace = "";
                    two.Live = false;
                    two.Polish = false;
                    Prefs.Save(two, v3Path, entropy);
                    Settings.Load();
                    CheckOrder("siliconflow", "bailian", "v3 two-route round-trips");
                    CheckPrefs("siliconflow", "bailian", "v3 backup channel");
                    Check(Settings.Sf == "v3-sf" && Settings.Bl == "v3-bl" && Settings.Ds == null,
                        "v3 chain keys map to the legacy fields");
                    Pass("settings storage: v1/v2 compat, v3 priority, explicit-disable round-trip");
                    Check(Settings.Current.Backup2 == null, "second backup defaults off");
                    Array.Resize(ref v3Plain, v3Plain.Length - 2);
                    File.WriteAllBytes(v3Path, ProtectedData.Protect(v3Plain, entropy,
                        DataProtectionScope.CurrentUser));
                    Check(Prefs.Load(v3Path, entropy).Backup2 == null, "pre-extension v3 stays off");
                    two.Backup2 = new Channel("groq", "fake-third", Prefs.DefaultBaseUrl("groq"),
                        Prefs.DefaultModel("groq"));
                    two.Backup2Memory = new[] { two.Backup2.Clone() };
                    Prefs.Save(two, v3Path, entropy);
                    Settings.Load();
                    Check(Settings.Order.Length == 3 && Settings.Order[2] == "groq"
                        && Settings.Current.Backup2.Key == "fake-third"
                        && Settings.Current.Backup2Memory[0].Key == "fake-third"
                        && Settings.Current.Backup.Key == "v3-bl", "independent second backup");
                    Pass("second backup: pre-extension compatibility and DPAPI round-trip");
                }
                catch (FieldAccessException ex)
                {
                    // 反射改写静态只读字段在个别运行时不可行：跳过而不判失败。
                    Console.WriteLine("[SKIP] settings round-trip: "
                        + ex.GetType().Name + ": " + ex.Message);
                }
                finally
                {
                    try { storeField.SetValue(null, originalStore); } catch (Exception) { }
                    try { storeV3Field.SetValue(null, originalStoreV3); } catch (Exception) { }
                    try
                    {
                        if (tempDir != null && Directory.Exists(tempDir))
                        {
                            Directory.Delete(tempDir, true);
                        }
                    }
                    catch (Exception) { }
                }
            }

            Console.WriteLine("Providers OK");
            return 0;
        }
        catch (Exception ex)
        {
            Exception cause = ex;
            if (ex is TargetInvocationException && ex.InnerException != null)
            {
                cause = ex.InnerException;
            }
            Console.Error.WriteLine("Providers FAILED: " + cause.Message);
            return 1;
        }
    }
}
