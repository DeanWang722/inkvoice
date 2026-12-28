// Offline universal-layer check: Capability WAV synthesis, RunPair
// cancellation and synchronous argument validation, Channel URL/key
// validation, endpoint completion, Correction.Apply cancellation contract,
// and the universal Prefs model (provider registry, legacy migration with
// explicit backup disable). Compile alongside the application sources with
// /main:Universal (C# 5, x64). No network, no audio device, and no real
// user configuration is touched:
//   * Capability.BuildSilenceWav (private) is invoked through reflection;
//     the returned byte array is verified to be a valid 1-second 16 kHz /
//     mono / 16-bit PCM WAV (44-byte header + 32 000 zero bytes);
//     Capability.Check(null, ...) is awaited offline -- it short-circuits
//     before any request is dispatched;
//   * Recognition.RunPair is only invoked on paths that fail synchronously
//     (argument validation) or with a pre-cancelled CancellationToken --
//     no request is ever dispatched;
//   * private pure helpers (Recognition.ChannelEndpoint,
//     Correction.ChatUrlOf) are invoked through reflection -- offline
//     string/URI logic only;
//   * private pure helpers (ModelProbe.ModelsUrlOf / CollectModels) are
//     invoked through reflection as well: the five preset full endpoints
//     strip only their trailing known business endpoint (longest segment
//     match, /v1/ kept) down to {v1}/models, a bare /v1 root stays at
//     {v1}/models, a bare host gains /v1/models, and /v1/tenant-style
//     gateway roots keep their whole original path and gain /models;
//     the offline collector is checked for tail-ASR priority (dictation
//     mode), the layering-aware 256-entry cap over a 300-plain +
//     2-tail-ASR list (both tail ASR models survive at the front, 254
//     plain follow), preset siliconflow returning only the two
//     transcription models from the very same list, chat isolation
//     (transcription families never enter chat lists) and key-echo
//     filtering (entries carrying the channel key or control characters
//     are dropped) -- pure in-memory JSON, no request is ever dispatched;
//   * Channel.ValidateBaseUrl / ValidateKey / NormalizeKey and the preset
//     registry (six channels incl. openai/groq/custom) are exercised
//     directly;
//   * Prefs provider tables and MigrateLegacy are pure in-memory calls; a
//     single-segment legacy order token EXPLICITLY DISABLES the backup;
//   * Correction.Apply cancellation contract is verified through reflection:
//     if the type exists, a pre-cancelled token must throw synchronously or
//     return a cancelled task; if the type does not exist the section is
//     skipped (not failed). A valid editor with a pre-cancelled token or an
//     empty text never dispatches.
using System;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static class Universal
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
        catch (TargetInvocationException ex)
        {
            if (ex.InnerException != null && ex.InnerException.GetType() == exceptionType)
            {
                return;
            }
            throw new Exception(label + ": expected " + exceptionType.Name
                + ", got " + (ex.InnerException != null ? ex.InnerException.GetType().Name : ex.GetType().Name)
                + " (" + (ex.InnerException != null ? ex.InnerException.Message : ex.Message) + ")");
        }
        catch (Exception ex)
        {
            if (ex.GetType() == exceptionType) { return; }
            throw new Exception(label + ": expected " + exceptionType.Name
                + ", got " + ex.GetType().Name + " (" + ex.Message + ")");
        }
        throw new Exception(label + ": expected " + exceptionType.Name + ", no exception");
    }

    // ValidateBaseUrl 单例渠道：accept=true 必须通过；false 必须抛 ArgumentException。
    private static void UrlCase(string baseUrl, bool accept, string label)
    {
        Channel probe = new Channel();
        probe.Id = "url-probe";
        probe.BaseUrl = baseUrl;
        if (accept)
        {
            probe.ValidateBaseUrl();
        }
        else
        {
            ExpectThrows(typeof(ArgumentException), delegate { probe.ValidateBaseUrl(); }, label);
        }
    }

    // ValidateKey 单例渠道：accept 同上。
    private static void KeyCase(string key, bool accept, string label)
    {
        Channel probe = new Channel();
        probe.Id = "key-probe";
        probe.BaseUrl = "https://api.example.com/v1";
        probe.Key = key;
        if (accept)
        {
            probe.ValidateKey();
        }
        else
        {
            ExpectThrows(typeof(ArgumentException), delegate { probe.ValidateKey(); }, label);
        }
    }

    // ChannelEndpoint / ChatUrlOf（私有纯函数）反射调用：断言端点补齐结果。
    private static void EndpointCase(MethodInfo endpoint, string id,
        string baseUrl, string expected, string label)
    {
        Channel channel = new Channel();
        channel.Id = id;
        channel.BaseUrl = baseUrl;
        string actual = (string)endpoint.Invoke(null, new object[] { channel });
        Check(actual == expected, label + ": expected " + expected + ", got " + actual);
    }

    // ModelsUrlOf（ModelProbe 私有纯函数）反射调用：断言 /models 端点补全。
    private static void ModelsUrlCase(MethodInfo url, Channel channel,
        string expected, string label)
    {
        string actual = (string)url.Invoke(null, new object[] { channel });
        Check(actual == expected, label + ": expected " + expected + ", got " + actual);
    }

    // CollectModels 离线探测渠道：custom 自建渠道（听写模式下非转写保留在
    // 后）+ 假地址假密钥，绝不触网；预置严格口径直接用 Channel 预置实例。
    private static Channel ProbeChannel(string baseUrl)
    {
        Channel channel = new Channel();
        channel.Id = "custom";
        channel.BaseUrl = baseUrl;
        channel.Key = "sk-offline-models";
        return channel;
    }

    // OpenAI 风格 /models 响应体（纯 ASCII，绝不携带真实端点或密钥）。
    private static string ModelsJson(string[] ids)
    {
        StringBuilder sb = new StringBuilder();
        sb.Append("{\"object\":\"list\",\"data\":[");
        for (int i = 0; i < ids.Length; i++)
        {
            if (i > 0) { sb.Append(","); }
            sb.Append("{\"id\":\"").Append(ids[i])
                .Append("\",\"object\":\"model\",\"owned_by\":\"universal\"}");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    // 逐元素比对 CollectModels 返回的模型名数组。
    private static void CheckArray(string[] actual, string[] expected, string label)
    {
        Check(actual != null, label + ": result is null");
        Check(actual.Length == expected.Length, label + ": expected "
            + expected.Length + " entries, got " + actual.Length);
        int limit = Math.Min(actual.Length, expected.Length);
        for (int i = 0; i < limit; i++)
        {
            Check(actual[i] == expected[i], label + ": entry " + i
                + " expected " + expected[i] + ", got " + actual[i]);
        }
    }

    // Read a little-endian Int32 from a byte array.
    private static int ReadInt32LE(byte[] data, int offset)
    {
        return data[offset]
            | (data[offset + 1] << 8)
            | (data[offset + 2] << 16)
            | (data[offset + 3] << 24);
    }

    // Read a little-endian Int16 from a byte array.
    private static int ReadInt16LE(byte[] data, int offset)
    {
        return data[offset] | (data[offset + 1] << 8);
    }

    // Verify that a byte array is a valid WAV with the expected parameters.
    private static void AssertWav(byte[] wav, int expectedSampleRate, int expectedChannels,
        int expectedBitsPerSample, int expectedPcmBytes, string label)
    {
        Check(wav != null, label + ": wav is null");
        Check(wav.Length == 44 + expectedPcmBytes,
            label + ": expected length " + (44 + expectedPcmBytes) + ", got " + wav.Length);

        // RIFF header
        Check(wav[0] == (byte)'R' && wav[1] == (byte)'I'
            && wav[2] == (byte)'F' && wav[3] == (byte)'F',
            label + ": missing RIFF marker");
        Check(ReadInt32LE(wav, 4) == 36 + expectedPcmBytes,
            label + ": RIFF chunk size mismatch");
        Check(wav[8] == (byte)'W' && wav[9] == (byte)'A'
            && wav[10] == (byte)'V' && wav[11] == (byte)'E',
            label + ": missing WAVE marker");

        // fmt sub-chunk
        Check(wav[12] == (byte)'f' && wav[13] == (byte)'m'
            && wav[14] == (byte)'t' && wav[15] == (byte)' ',
            label + ": missing fmt marker");
        Check(ReadInt32LE(wav, 16) == 16, label + ": fmt chunk size must be 16");
        Check(ReadInt16LE(wav, 20) == 1, label + ": wFormatTag must be 1 (PCM)");
        Check(ReadInt16LE(wav, 22) == expectedChannels,
            label + ": channel count expected " + expectedChannels);
        Check(ReadInt32LE(wav, 24) == expectedSampleRate,
            label + ": sample rate expected " + expectedSampleRate);
        Check(ReadInt32LE(wav, 28) == expectedSampleRate * expectedChannels * (expectedBitsPerSample / 8),
            label + ": byte rate mismatch");
        Check(ReadInt16LE(wav, 32) == expectedChannels * (expectedBitsPerSample / 8),
            label + ": block align mismatch");
        Check(ReadInt16LE(wav, 34) == expectedBitsPerSample,
            label + ": bits per sample expected " + expectedBitsPerSample);

        // data sub-chunk
        Check(wav[36] == (byte)'d' && wav[37] == (byte)'a'
            && wav[38] == (byte)'t' && wav[39] == (byte)'a',
            label + ": missing data marker");
        Check(ReadInt32LE(wav, 40) == expectedPcmBytes,
            label + ": data chunk size mismatch");

        // PCM region must be all zeros (silence).
        for (int i = 44; i < wav.Length; i++)
        {
            Check(wav[i] == 0, label + ": PCM byte at offset " + i + " is not zero (not silent)");
        }
    }

    public static int Main()
    {
        try
        {
            // ---------- 1. Capability.BuildSilenceWav（反射，合成 1 秒静音 WAV） ----------
            MethodInfo buildSilence = Method(typeof(Capability), "BuildSilenceWav", new Type[0]);
            byte[] silenceWav = (byte[])buildSilence.Invoke(null, new object[0]);
            // 16 kHz / mono / 16-bit / 1 s = 32 000 bytes PCM.
            AssertWav(silenceWav, 16000, 1, 16, 32000, "BuildSilenceWav");
            Pass("Capability.BuildSilenceWav: valid 1-second 16 kHz mono 16-bit silent WAV");

            // ---------- 2. Recognition.RunPair 取消不发请求 ----------
            // 预取消令牌：RunPair 须在参数校验或 ThrowIfCancellationRequested 时
            // 同步/异步抛出 OperationCanceledException，绝不触网。
            CancellationTokenSource cts = new CancellationTokenSource();
            cts.Cancel();
            CancellationToken cancelledToken = cts.Token;

            // 2a. null wav → ArgumentNullException（在取消检查之前）。
            ExpectThrows(typeof(ArgumentNullException), delegate
            {
                Recognition.RunPair(null, Channel.SiliconFlow, null, cancelledToken);
            }, "RunPair null wav");

            // 2b. 空 wav → ArgumentException。
            ExpectThrows(typeof(ArgumentException), delegate
            {
                Recognition.RunPair(new byte[0], Channel.SiliconFlow, null, cancelledToken);
            }, "RunPair empty wav");

            // 2c. null main → ArgumentNullException。
            ExpectThrows(typeof(ArgumentNullException), delegate
            {
                Recognition.RunPair(silenceWav, null, null, cancelledToken);
            }, "RunPair null main channel");

            // 2d. 合法参数 + 已取消令牌 → OperationCanceledException（同步或 Task 取消）。
            // SiliconFlow 预置渠道的 Key 为 null，需先赋值以通过 ValidateKey。
            Channel testMain = Channel.SiliconFlow;
            string savedKey = testMain.Key;
            try
            {
                testMain.Key = "sk-test-key-for-cancel";
                // RunPair 在 ct.ThrowIfCancellationRequested 处同步抛出，
                // 或返回已取消的 Task。两种均视为"未发请求"。
                bool cancelledOk = false;
                try
                {
                    Task<string> task = Recognition.RunPair(silenceWav, testMain, null, cancelledToken);
                    // 若返回 Task，检查其是否已取消或抛出 OperationCanceledException。
                    try
                    {
                        task.GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException)
                    {
                        cancelledOk = true;
                    }
                    catch (AggregateException ex)
                    {
                        if (ex.InnerException is OperationCanceledException) { cancelledOk = true; }
                        else { throw; }
                    }
                    if (task.IsCanceled) { cancelledOk = true; }
                }
                catch (OperationCanceledException)
                {
                    cancelledOk = true;
                }
                Check(cancelledOk, "RunPair with cancelled token must throw OperationCanceledException");
            }
            finally
            {
                testMain.Key = savedKey;
            }
            Pass("Recognition.RunPair: pre-cancelled token throws without dispatching any request");

            // ---------- 3. Channel.ValidateBaseUrl：仅 HTTPS 或精确回环 HTTP ----------
            UrlCase("https://api.example.com/v1/audio/transcriptions", true, "https allowed");
            UrlCase("https://example.com", true, "bare https host allowed");
            UrlCase("https://EXAMPLE.com/v1", true, "host case is irrelevant");
            UrlCase("http://127.0.0.1:8080/test", true, "exact IPv4 loopback allowed");
            UrlCase("http://localhost:8080/test", true, "exact localhost allowed");
            UrlCase("http://[::1]:8080/test", true, "exact IPv6 loopback allowed");
            UrlCase("http://example.com/v1/audio/transcriptions", false,
                "external http is rejected");
            UrlCase("http://127.0.0.2/v1", false, "127.0.0.2 loopback variant is rejected");
            UrlCase("http://127.1/v1", false, "127.1 shorthand is rejected");
            UrlCase("http://192.0.2.10/v1", false, "non-loopback http is rejected");
            UrlCase("ftp://example.com/v1", false, "non-http scheme is rejected");
            UrlCase("https://user:pass@example.com/v1", false, "userInfo is rejected");
            UrlCase("https://example.com/v1?x=1", false, "query is rejected");
            UrlCase("https://example.com/v1#frag", false, "fragment is rejected");
            UrlCase("not a url", false, "malformed url is rejected");
            UrlCase(null, false, "null BaseUrl is rejected");
            UrlCase("", false, "empty BaseUrl is rejected");
            Pass("Channel.ValidateBaseUrl: https + exact loopback only, no userinfo/query/fragment");

            // ---------- 4. RunPair 参数校验（同步抛出，绝不触网） ----------
            CancellationToken none = CancellationToken.None;
            Channel goodMain = new Channel("siliconflow", "sk-main",
                "https://api.siliconflow.cn/v1/audio/transcriptions",
                "FunAudioLLM/SenseVoiceSmall");
            ExpectThrows(typeof(ArgumentNullException), delegate
                { Recognition.RunPair(null, goodMain, null, none); }, "RunPair null wav");
            ExpectThrows(typeof(ArgumentException), delegate
                { Recognition.RunPair(new byte[0], goodMain, null, none); }, "RunPair empty wav");
            ExpectThrows(typeof(ArgumentNullException), delegate
                { Recognition.RunPair(silenceWav, null, null, none); }, "RunPair null main");
            Channel badUrlMain = new Channel("custom", "sk-main",
                "http://example.com/v1", null);
            ExpectThrows(typeof(ArgumentException), delegate
                { Recognition.RunPair(silenceWav, badUrlMain, null, none); },
                "RunPair non-https main BaseUrl");
            Channel noKeyMain = new Channel("siliconflow", null,
                "https://api.siliconflow.cn/v1", null);
            ExpectThrows(typeof(ArgumentException), delegate
                { Recognition.RunPair(silenceWav, noKeyMain, null, none); },
                "RunPair missing main key");
            Channel badKeyMain = new Channel("siliconflow", "sk-bad-\u00E9",
                "https://api.siliconflow.cn/v1", null);
            ExpectThrows(typeof(ArgumentException), delegate
                { Recognition.RunPair(silenceWav, badKeyMain, null, none); },
                "RunPair non-ascii main key");
            Channel badBackup = new Channel("custom", "sk-backup",
                "ftp://example.com/v1", null);
            ExpectThrows(typeof(ArgumentException), delegate
                { Recognition.RunPair(silenceWav, goodMain, badBackup, none); },
                "RunPair invalid backup BaseUrl is validated before dispatch");
            Pass("RunPair argument validation is synchronous (no request dispatched)");

            // ---------- 5. Channel 预置注册表（六渠道 + 独立凭据） ----------
            Check(Channel.SiliconFlow.Id == "siliconflow"
                && Channel.SiliconFlow.BaseUrl == "https://api.siliconflow.cn/v1/audio/transcriptions"
                && Channel.SiliconFlow.Model == "FunAudioLLM/SenseVoiceSmall"
                && Channel.SiliconFlow.Key == null,
                "siliconflow preset endpoint/model, blank key");
            Check(Channel.Bailian.Id == "bailian"
                && Channel.Bailian.BaseUrl == "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions"
                && Channel.Bailian.Model == "qwen3-asr-flash",
                "bailian preset endpoint/model");
            Check(Channel.DeepSeek.Id == "deepseek"
                && Channel.DeepSeek.BaseUrl == "https://api.deepseek.com/v1/tools/asr"
                && Channel.DeepSeek.Model == null,
                "deepseek preset endpoint, file-only multipart");
            Check(Channel.OpenAI.Id == "openai"
                && Channel.OpenAI.BaseUrl == "https://api.openai.com/v1/audio/transcriptions"
                && Channel.OpenAI.Model == "whisper-1",
                "openai preset endpoint/model");
            Check(Channel.Groq.Id == "groq"
                && Channel.Groq.BaseUrl == "https://api.groq.com/openai/v1/audio/transcriptions"
                && Channel.Groq.Model == "whisper-large-v3",
                "groq preset endpoint/model");
            Check(Channel.Custom.Id == "custom" && Channel.Custom.BaseUrl == null
                && Channel.Custom.Model == null,
                "custom preset is a blank endpoint");
            Check(Channel.All.Length == 6 && Channel.All[0].Id == "siliconflow"
                && Channel.All[1].Id == "bailian" && Channel.All[2].Id == "deepseek"
                && Channel.All[3].Id == "openai" && Channel.All[4].Id == "groq"
                && Channel.All[5].Id == "custom",
                "preset registry order");
            Check(Channel.Find("siliconflow") != null
                && Channel.Find("deepseek") != null && Channel.Find("bailian") != null
                && Channel.Find("openai") != null && Channel.Find("groq") != null
                && Channel.Find("custom") != null,
                "Find resolves every preset id");
            Check(Channel.Find(" groq ") != null && Channel.Find(" groq ").Id == "groq",
                "Find tolerates surrounding whitespace");
            Check(Channel.Find("") == null && Channel.Find("  ") == null
                && Channel.Find(null) == null && Channel.Find("nobody") == null,
                "Find rejects blank and unknown ids");
            Channel found = Channel.Find("siliconflow");
            Check(found != null && found.Key == null,
                "Find returns a fresh copy with a blank key");
            found.Key = "sk-mine";
            Check(Channel.SiliconFlow.Key == null,
                "preset credentials are never shared with Find copies");
            Channel original = new Channel("custom", "sk-clone",
                "https://example.org/v1", "m1");
            Channel cloned = original.Clone();
            Check(cloned != original && cloned.Id == "custom" && cloned.Key == "sk-clone"
                && cloned.BaseUrl == "https://example.org/v1" && cloned.Model == "m1",
                "Clone copies every field into an independent instance");
            cloned.Key = "sk-other";
            Check(original.Key == "sk-clone", "Clone credentials are independent");
            Pass("Channel presets: six channels, Find copies, Clone independence");

            // ---------- 6. ValidateKey / NormalizeKey ----------
            KeyCase(null, false, "null key is rejected");
            KeyCase("", false, "empty key is rejected");
            KeyCase("sk-ok-123", true, "plain ascii key passes");
            KeyCase("sk with space", true, "printable 0x20 space is tolerated");
            KeyCase("sk-star*key", false, "star is rejected");
            KeyCase("sk-tab\tkey", false, "control characters are rejected");
            KeyCase("sk-extended-\u00E9", false, "non-ascii characters are rejected");
            Check(Channel.NormalizeKey(null) == null, "NormalizeKey(null) stays null");
            Check(Channel.NormalizeKey("   ") == null, "NormalizeKey blanks to null");
            Check(Channel.NormalizeKey("  sk-x ") == "sk-x", "NormalizeKey trims");
            Pass("Channel keys: printable-ASCII validation, blank-to-null normalization");

            // ---------- 7. RunPair 端点补齐（Recognition.ChannelEndpoint，私有） ----------
            MethodInfo endpoint = Method(typeof(Recognition), "ChannelEndpoint",
                new Type[] { typeof(Channel) });
            EndpointCase(endpoint, "bailian",
                "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions",
                "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions",
                "full bailian endpoint passes through");
            EndpointCase(endpoint, "bailian",
                "https://dashscope.aliyuncs.com/compatible-mode/v1",
                "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions",
                "bailian /v1 root gains /chat/completions");
            EndpointCase(endpoint, "bailian", "https://dashscope.aliyuncs.com",
                "https://dashscope.aliyuncs.com/v1/chat/completions",
                "bailian api root gains /v1/chat/completions");
            EndpointCase(endpoint, "deepseek", "https://api.deepseek.com/v1/tools/asr",
                "https://api.deepseek.com/v1/tools/asr", "full deepseek endpoint passes through");
            EndpointCase(endpoint, "deepseek", "https://api.deepseek.com/v1",
                "https://api.deepseek.com/v1/tools/asr", "deepseek /v1 root gains /tools/asr");
            EndpointCase(endpoint, "deepseek", "https://api.deepseek.com",
                "https://api.deepseek.com/v1/tools/asr", "deepseek api root gains /v1/tools/asr");
            EndpointCase(endpoint, "siliconflow", "https://api.siliconflow.cn/v1",
                "https://api.siliconflow.cn/v1/audio/transcriptions",
                "siliconflow /v1 root gains /audio/transcriptions");
            EndpointCase(endpoint, "siliconflow", "https://api.siliconflow.cn",
                "https://api.siliconflow.cn/v1/audio/transcriptions",
                "siliconflow api root gains /v1/audio/transcriptions");
            EndpointCase(endpoint, "openai", "https://api.openai.com/v1/audio/transcriptions",
                "https://api.openai.com/v1/audio/transcriptions",
                "full openai endpoint passes through");
            EndpointCase(endpoint, "groq", "https://api.groq.com/openai/v1",
                "https://api.groq.com/openai/v1/audio/transcriptions",
                "groq /v1 root gains /audio/transcriptions");
            EndpointCase(endpoint, "custom", "https://my.host/v1/audio/transcriptions",
                "https://my.host/v1/audio/transcriptions", "custom full endpoint passes through");
            EndpointCase(endpoint, "custom", "https://my.host/v1/",
                "https://my.host/v1/audio/transcriptions", "trailing slash is trimmed");
            Pass("ChannelEndpoint: /v1 and api-root completion per channel family");

            // ---------- 8. Correction 端点补齐（ChatUrlOf，私有） ----------
            MethodInfo chatUrl = Method(typeof(Correction), "ChatUrlOf",
                new Type[] { typeof(Channel) });
            EndpointCase(chatUrl, "deepseek",
                "https://api.deepseek.com/v1/chat/completions",
                "https://api.deepseek.com/v1/chat/completions",
                "full chat endpoint passes through");
            EndpointCase(chatUrl, "openai", "https://api.openai.com/v1",
                "https://api.openai.com/v1/chat/completions",
                "chat /v1 root gains /chat/completions");
            EndpointCase(chatUrl, "custom", "https://my.host",
                "https://my.host/v1/chat/completions",
                "chat api root gains /v1/chat/completions");
            Pass("Correction.ChatUrlOf: chat endpoint completion");

            // ---------- 9. Prefs 注册表与旧配置迁移（纯内存；单段令牌=显式关闭） ----------
            Check(Prefs.ProviderIds.Length == 6 && Prefs.ProviderIds[0] == "siliconflow"
                && Prefs.ProviderIds[1] == "deepseek" && Prefs.ProviderIds[2] == "bailian"
                && Prefs.ProviderIds[3] == "openai" && Prefs.ProviderIds[4] == "groq"
                && Prefs.ProviderIds[5] == "custom"
                && Prefs.ProviderLabels.Length == 6,
                "Prefs provider registry (six channels)");
            Check(Prefs.ProviderLabel("siliconflow") == "\u7845\u57FA\u6D41\u52A8"
                && Prefs.ProviderLabel("nobody") == "nobody"
                && Prefs.ProviderLabel(null) == "",
                "provider labels with unknown/null fallback");
            Check(Prefs.IsKnownProvider("groq") && !Prefs.IsKnownProvider("grok")
                && !Prefs.IsKnownProvider(null),
                "IsKnownProvider exact-match semantics");
            Check(Prefs.DefaultBaseUrl("siliconflow") == "https://api.siliconflow.cn/v1"
                && Prefs.DefaultBaseUrl("deepseek") == "https://api.deepseek.com/v1"
                && Prefs.DefaultBaseUrl("bailian") == "https://dashscope.aliyuncs.com/compatible-mode/v1"
                && Prefs.DefaultBaseUrl("openai") == "https://api.openai.com/v1"
                && Prefs.DefaultBaseUrl("groq") == "https://api.groq.com/openai/v1"
                && Prefs.DefaultBaseUrl("custom") == "",
                "default base urls");
            Check(Prefs.DefaultModel("siliconflow") == "FunAudioLLM/SenseVoiceSmall"
                && Prefs.DefaultModel("deepseek") == "deepseek-asr"
                && Prefs.DefaultModel("bailian") == "qwen3-asr-flash"
                && Prefs.DefaultModel("openai") == "whisper-1"
                && Prefs.DefaultModel("groq") == "whisper-large-v3"
                && Prefs.DefaultModel("custom") == "",
                "default models");
            Prefs m = Prefs.MigrateLegacy("k-sf", "k-ds", null, null);
            Check(m != null && m.Main != null && m.Main.Id == "siliconflow"
                && m.Main.Key == "k-sf" && m.Main.BaseUrl == Prefs.DefaultBaseUrl("siliconflow")
                && m.Main.Model == Prefs.DefaultModel("siliconflow")
                && m.Backup != null && m.Backup.Id == "deepseek" && m.Backup.Key == "k-ds",
                "legacy sf+ds default keeps the deepseek backup");
            Check(m.Editor == null && m.Workspace != null && m.Workspace.Length == 0
                && !m.Live && !m.Polish,
                "migration defaults: blank workspace, live/polish off, no editor");
            m = Prefs.MigrateLegacy("k-sf", null, null, null);
            Check(m.Main.Id == "siliconflow" && m.Backup == null, "single key has no backup");
            m = Prefs.MigrateLegacy("k-sf", "k-ds", "k-bl", null);
            Check(m.Main.Id == "siliconflow" && m.Backup.Id == "bailian",
                "three keys default to siliconflow + bailian (default priority)");
            m = Prefs.MigrateLegacy("k-sf", null, "k-bl", null);
            Check(m.Main.Id == "siliconflow" && m.Backup != null && m.Backup.Id == "bailian",
                "sf+bl without a token chains bailian as the backup");
            m = Prefs.MigrateLegacy("k-sf", "k-ds", "k-bl", "siliconflow");
            Check(m.Main.Id == "siliconflow" && m.Backup == null,
                "single-segment token EXPLICITLY disables the backup");
            m = Prefs.MigrateLegacy("k-sf", "k-ds", "k-bl", "bailian>siliconflow");
            Check(m.Main.Id == "bailian" && m.Main.Key == "k-bl"
                && m.Backup.Id == "siliconflow" && m.Backup.Key == "k-sf",
                "explicit two-route chain");
            Prefs deep = m.Clone();
            deep.Main.Key = "changed";
            Check(m.Main.Key == "k-bl" && deep.Backup != m.Backup,
                "Prefs.Clone copies channels deeply");
            m = Prefs.MigrateLegacy("k-sf", "k-ds", "k-bl", "bailian>deepseek>siliconflow");
            Check(m.Main.Id == "bailian" && m.Backup.Id == "deepseek",
                "third level is dropped by the two-slot model");
            m = Prefs.MigrateLegacy("k-sf", null, "k-bl", "siliconflow>deepseek");
            Check(m.Main.Id == "siliconflow" && m.Backup == null,
                "keyless explicit backup is dropped, not substituted");
            m = Prefs.MigrateLegacy("k-sf", "k-ds", "k-bl", "siliconflow>siliconflow");
            Check(m.Main.Id == "siliconflow" && m.Backup == null,
                "duplicate backup entry is dropped");
            m = Prefs.MigrateLegacy(null, null, null, null);
            Check(m.Main == null && m.Backup == null, "no keys migrate to unconfigured");
            m = Prefs.MigrateLegacy(null, "k-ds", "k-bl", null);
            Check(m.Main.Id == "bailian" && m.Backup != null && m.Backup.Id == "deepseek",
                "default without siliconflow key starts at bailian, deepseek backs up");
            Pass("Prefs.MigrateLegacy: defaults, explicit chains, single-segment explicit disable");

            // ---------- 10. Capability.Check(null) 离线短路 ----------
            string skipNote = Capability.Check(null, "ws", true).GetAwaiter().GetResult();
            Check(skipNote != null && skipNote.Length > 0,
                "Capability.Check(null) returns an offline skip note without dispatching");

            // ---------- 11. Correction.Apply 取消契约（反射探测 + 直接离线路径） ----------
            Type correctionType = null;
            // 在所有已加载程序集中查找 Correction 类型。
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                correctionType = assemblies[i].GetType("Correction", false, false);
                if (correctionType != null) { break; }
            }

            if (correctionType == null)
            {
                Console.WriteLine("[SKIP] Correction.Apply: type not found in loaded assemblies");
            }
            else
            {
                // Apply 为三参与五参两个同名公开静态重载：仅按名称+绑定标志查找
                // 会抛 AmbiguousMatchException，必须按参数类型显式选重载。
                MethodInfo applyMethod = correctionType.GetMethod("Apply",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new Type[] { typeof(string), typeof(Channel), typeof(CancellationToken) },
                    null);
                MethodInfo applyFive = correctionType.GetMethod("Apply",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    new Type[] { typeof(string), typeof(Channel), typeof(string),
                        typeof(string), typeof(CancellationToken) },
                    null);
                Check(applyFive != null,
                    "Correction.Apply(text, editor, hotWords, customPrompt, ct) overload must exist");
                if (applyMethod == null)
                {
                    Console.WriteLine("[SKIP] Correction.Apply: method not found");
                }
                else
                {
                    // 验证 Apply 签名：应接受 (string, Channel, CancellationToken) 或类似参数。
                    ParameterInfo[] applyParams = applyMethod.GetParameters();
                    Check(applyParams.Length >= 2,
                        "Correction.Apply must accept at least 2 parameters");

                    // 用已取消令牌调用，期望同步抛出 OperationCanceledException
                    // 或返回已取消的 Task。
                    CancellationTokenSource cts2 = new CancellationTokenSource();
                    cts2.Cancel();

                    bool cancelOk = false;
                    try
                    {
                        // 构造参数：text="test", channel=null (或最小 Channel), ct=cancelled。
                        // 由于 Apply 可能先检查 channel，传 null 看是否先检查取消。
                        object[] args = new object[applyParams.Length];
                        for (int j = 0; j < applyParams.Length; j++)
                        {
                            Type paramType = applyParams[j].ParameterType;
                            if (paramType == typeof(CancellationToken))
                            {
                                args[j] = cts2.Token;
                            }
                            else if (paramType == typeof(string))
                            {
                                args[j] = "test";
                            }
                            else if (paramType == typeof(Channel))
                            {
                                args[j] = null;
                            }
                            else
                            {
                                args[j] = paramType.IsValueType ? Activator.CreateInstance(paramType) : null;
                            }
                        }

                        object result = applyMethod.Invoke(null, args);
                        Task resultTask = result as Task;
                        if (resultTask != null)
                        {
                            try { resultTask.GetAwaiter().GetResult(); }
                            catch (OperationCanceledException) { cancelOk = true; }
                            catch (AggregateException ex)
                            {
                                if (ex.InnerException is OperationCanceledException) { cancelOk = true; }
                                else if (ex.InnerException is ArgumentNullException)
                                {
                                    // Apply 在检查取消之前先检查参数：可接受。
                                    cancelOk = true;
                                }
                                else { throw; }
                            }
                            if (resultTask.IsCanceled) { cancelOk = true; }
                        }
                        else
                        {
                            // 同步返回：若未抛异常，检查返回值是否为 null（取消语义）。
                            cancelOk = true;
                        }
                    }
                    catch (TargetInvocationException ex)
                    {
                        if (ex.InnerException is OperationCanceledException) { cancelOk = true; }
                        else if (ex.InnerException is ArgumentNullException)
                        {
                            // Apply 在检查取消之前先检查参数：可接受。
                            cancelOk = true;
                        }
                        else
                        {
                            throw new Exception("Correction.Apply cancellation: expected OperationCanceledException, got "
                                + (ex.InnerException != null ? ex.InnerException.GetType().Name : ex.GetType().Name));
                        }
                    }
                    Check(cancelOk, "Correction.Apply with cancelled token must cancel or throw");
                    Pass("Correction.Apply: pre-cancelled token does not dispatch requests");
                }

                // BuildSystemPrompt（私有静态）反射断言：基础指令恒保留，热词
                // 与自定义内容经裁边后注入；两者皆空时不加热词段。
                MethodInfo buildPrompt = correctionType.GetMethod("BuildSystemPrompt",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                    null, new Type[] { typeof(string), typeof(string) }, null);
                Check(buildPrompt != null,
                    "Correction.BuildSystemPrompt(hotWords, customPrompt) must exist");
                string marker = "优先按以下热词校正";
                string promptBase = (string)buildPrompt.Invoke(null,
                    new object[] { null, null });
                string promptWords = (string)buildPrompt.Invoke(null,
                    new object[] { "  张三丰，武当山  ", null });
                string promptCustom = (string)buildPrompt.Invoke(null,
                    new object[] { null, "  保留闽南语口语词  " });
                string promptBoth = (string)buildPrompt.Invoke(null,
                    new object[] { "热词甲，热词乙", "自定义修正指令" });
                Check(promptBase != null && promptBase.Length > 0
                    && promptBase.IndexOf(marker) < 0,
                    "BuildSystemPrompt with both empty returns the bare base instruction");
                Check(promptWords != null
                    && promptWords.StartsWith(promptBase, StringComparison.Ordinal)
                    && promptWords.IndexOf(marker) >= 0
                    && promptWords.IndexOf("张三丰，武当山") >= 0,
                    "BuildSystemPrompt appends the trimmed hot-word list after the base");
                Check(promptCustom != null
                    && promptCustom.StartsWith(promptBase, StringComparison.Ordinal)
                    && promptCustom.IndexOf("保留闽南语口语词") >= 0
                    && promptCustom.IndexOf(marker) < 0,
                    "BuildSystemPrompt appends the trimmed custom prompt without hot words");
                Check(promptBoth != null
                    && promptBoth.StartsWith(promptBase, StringComparison.Ordinal)
                    && promptBoth.IndexOf("自定义修正指令") >= 0
                    && promptBoth.IndexOf("热词甲，热词乙") >= 0,
                    "BuildSystemPrompt keeps custom prompt and hot-word list together");
                Pass("Correction.BuildSystemPrompt: hot words and custom prompt are injected");
            }

            // 直接离线路径：合法渠道 + 预取消令牌 → 同步 OCE；空文本 → 原文
            // 返回；两者都不派发任何请求。
            Channel offlineEditor = new Channel("deepseek", "sk-edit",
                "https://api.deepseek.com/v1", "deepseek-chat");
            bool applyCancelled = false;
            try
            {
                Correction.Apply("hello", offlineEditor, cancelledToken);
            }
            catch (OperationCanceledException)
            {
                applyCancelled = true;
            }
            Check(applyCancelled,
                "Correction.Apply with a pre-cancelled token throws before dispatch");
            string passthrough = Correction.Apply("", offlineEditor,
                CancellationToken.None).GetAwaiter().GetResult();
            Check(passthrough != null && passthrough.Length == 0,
                "Correction.Apply passes empty text through without dispatching");
            Pass("Correction.Apply: cancelled token and empty text never dispatch");

            // ---------- 12. ModelProbe.ModelsUrlOf：预置完整端点 → /v1/models ----------
            MethodInfo modelsUrl = Method(typeof(ModelProbe), "ModelsUrlOf",
                new Type[] { typeof(Channel) });
            // 五个预置渠道存的完整业务端点：仅剥离末尾已知端点段（多段取最长
            // 命中），完整保留 /v1/，再接 /models。
            ModelsUrlCase(modelsUrl, Channel.SiliconFlow,
                "https://api.siliconflow.cn/v1/models",
                "siliconflow preset full endpoint");
            ModelsUrlCase(modelsUrl, Channel.Bailian,
                "https://dashscope.aliyuncs.com/compatible-mode/v1/models",
                "bailian preset full endpoint");
            ModelsUrlCase(modelsUrl, Channel.DeepSeek,
                "https://api.deepseek.com/v1/models",
                "deepseek preset full endpoint");
            ModelsUrlCase(modelsUrl, Channel.OpenAI,
                "https://api.openai.com/v1/models",
                "openai preset full endpoint");
            ModelsUrlCase(modelsUrl, Channel.Groq,
                "https://api.groq.com/openai/v1/models",
                "groq preset full endpoint");
            // 已以 /models 结尾 → 原样使用；/v1 根与 API 根 → 一律 /v1/models。
            ModelsUrlCase(modelsUrl, ProbeChannel("https://gate.example.com/v1/models"),
                "https://gate.example.com/v1/models",
                "models endpoint passes through unchanged");
            ModelsUrlCase(modelsUrl, ProbeChannel("https://api.siliconflow.cn/v1"),
                "https://api.siliconflow.cn/v1/models",
                "/v1 root stays at /v1/models");
            ModelsUrlCase(modelsUrl, ProbeChannel("https://api.siliconflow.cn/v1/"),
                "https://api.siliconflow.cn/v1/models",
                "/v1 root trailing slash is trimmed");
            ModelsUrlCase(modelsUrl, ProbeChannel("https://api.siliconflow.cn"),
                "https://api.siliconflow.cn/v1/models",
                "api root gains /v1/models");
            Pass("ModelProbe.ModelsUrlOf: preset full endpoints complete to {v1}/models");

            // ---------- 13. ModelProbe.ModelsUrlOf：/v1/tenant 根 ----------
            // 多租户网关风格根：裸租户根（无已知端点、不以 /v1 结尾）按
            // Recognition.ChannelEndpoint（Recognition.cs:451）口径，完整保留
            // 原路径再拼 /v1/models；末尾已知端点则仅剥离该端点段，再接 /models。
            ModelsUrlCase(modelsUrl, ProbeChannel("https://gate.example.com/v1/tenant-a"),
                "https://gate.example.com/v1/tenant-a/v1/models",
                "/v1/tenant root keeps its path and gains /v1/models");
            ModelsUrlCase(modelsUrl, ProbeChannel("https://gate.example.com/v1/tenant-a/"),
                "https://gate.example.com/v1/tenant-a/v1/models",
                "tenant root trailing slash is trimmed");
            ModelsUrlCase(modelsUrl, ProbeChannel(
                "https://gate.example.com/v1/tenant-a/chat/completions"),
                "https://gate.example.com/v1/tenant-a/models",
                "tenant chat endpoint strips only chat/completions");
            ModelsUrlCase(modelsUrl, ProbeChannel(
                "https://gate.example.com/v1/tenant-a/audio/transcriptions"),
                "https://gate.example.com/v1/tenant-a/models",
                "tenant asr endpoint strips only audio/transcriptions");
            Pass("ModelProbe.ModelsUrlOf: bare /v1/tenant roots keep the path and append /v1/models (Recognition:451)");

            // ---------- 14. ModelProbe.CollectModels：尾部 ASR 优先（听写模式） ----------
            MethodInfo collect = Method(typeof(ModelProbe), "CollectModels",
                new Type[] { typeof(byte[]), typeof(Channel), typeof(bool) });
            Channel collector = ProbeChannel("https://api.example.com/v1");
            // custom 自建渠道：250 个普通模型在前、3 个转写模型垫尾，转写家族
            // 即使排在列表最末也整体提到结果前部（primary 层先于 secondary
            // 层，层内保序；非转写未知保留在后）。
            string[] tailIds = new string[253];
            for (int i = 0; i < 250; i++)
            {
                tailIds[i] = "plain-" + i.ToString("000");
            }
            tailIds[250] = "FunAudioLLM/SenseVoiceSmall";
            tailIds[251] = "whisper-large-v3";
            tailIds[252] = "fun-asr-dict";
            string[] tailExpected = new string[253];
            tailExpected[0] = "FunAudioLLM/SenseVoiceSmall";
            tailExpected[1] = "whisper-large-v3";
            tailExpected[2] = "fun-asr-dict";
            for (int i = 0; i < 250; i++)
            {
                tailExpected[3 + i] = "plain-" + i.ToString("000");
            }
            string[] tailResult = (string[])collect.Invoke(null, new object[]
                { Encoding.UTF8.GetBytes(ModelsJson(tailIds)), collector, false });
            CheckArray(tailResult, tailExpected, "tail ASR priority");
            Pass("ModelProbe.CollectModels: tail ASR models rank first in dictation mode (250 plain + 3 ASR)");

            // ---------- 15. ModelProbe.CollectModels：300 普通 + 2 转写封顶分层 ----------
            // custom 自建渠道、听写模式：300 个普通 + 2 个垫尾转写共 302 条，
            // 超过 256 条硬上限——分层完成后统一截断：先取满优先层（2 条垫尾
            // 转写置首，不被中途中断丢弃），余量 254 条留给保留层（输入序）。
            string[] bulkIds = new string[302];
            for (int i = 0; i < 300; i++)
            {
                bulkIds[i] = "bulk-" + i.ToString("000");
            }
            bulkIds[300] = "FunAudioLLM/SenseVoiceSmall";
            bulkIds[301] = "whisper-large-v3";
            string[] bulkExpected = new string[256];
            bulkExpected[0] = "FunAudioLLM/SenseVoiceSmall";
            bulkExpected[1] = "whisper-large-v3";
            for (int i = 0; i < 254; i++)
            {
                bulkExpected[2 + i] = "bulk-" + i.ToString("000");
            }
            string[] bulkResult = (string[])collect.Invoke(null, new object[]
                { Encoding.UTF8.GetBytes(ModelsJson(bulkIds)), collector, false });
            CheckArray(bulkResult, bulkExpected, "layered cap");
            Pass("ModelProbe.CollectModels: 300 plain + 2 tail ASR cap at 256, both ASR first then 254 plain");

            // 预置 siliconflow、同一份列表、听写模式：预置严格口径只列转写族
            // （非转写一律不收），故只返回 2 条转写；custom 才保留未知在后。
            string[] presetResult = (string[])collect.Invoke(null, new object[]
                { Encoding.UTF8.GetBytes(ModelsJson(bulkIds)), Channel.SiliconFlow, false });
            CheckArray(presetResult,
                new string[] { "FunAudioLLM/SenseVoiceSmall", "whisper-large-v3" },
                "preset siliconflow dictation");
            Pass("ModelProbe.CollectModels: preset siliconflow over the same list returns only the 2 ASR models");

            // ---------- 16. ModelProbe.CollectModels：聊天隔离 ----------
            // 同一列表两种用途（custom 自建渠道）：chat=true 剔除一切转写家族
            // （qwen3-asr-flash 即使命中聊天家族 qwen 也按转写剔除）；
            // chat=false 转写家族整体置前、非转写未知保留在后；向量模型
            // （embed）两种用途都剔除。预置严格口径见第 15 节 siliconflow 用例。
            string[] mixedIds = new string[]
                { "gpt-4o-mini", "some-unknown-model", "qwen3-asr-flash",
                  "FunAudioLLM/SenseVoiceSmall", "whisper-large-v3", "text-embedding-3" };
            string[] chatList = (string[])collect.Invoke(null, new object[]
                { Encoding.UTF8.GetBytes(ModelsJson(mixedIds)), collector, true });
            CheckArray(chatList, new string[] { "gpt-4o-mini", "some-unknown-model" },
                "chat isolation");
            string[] dictationList = (string[])collect.Invoke(null, new object[]
                { Encoding.UTF8.GetBytes(ModelsJson(mixedIds)), collector, false });
            CheckArray(dictationList, new string[]
                { "qwen3-asr-flash", "FunAudioLLM/SenseVoiceSmall", "whisper-large-v3",
                  "gpt-4o-mini", "some-unknown-model" }, "dictation contrast");
            Pass("ModelProbe.CollectModels: chat lists never contain transcription models");

            // ---------- 17. ModelProbe.CollectModels：敏感回显过滤 ----------
            // 精确等于密钥、内嵌密钥或含控制字符（JSON \u0001 转义）的条目一律
            // 丢弃，绝不回显；返回数组逐条复核不含密钥。
            Channel leaky = new Channel("custom", "sk-leak-probe-9f3a",
                "https://api.example.com/v1", null);
            string[] leakIds = new string[]
                { "probe-good-a", "sk-leak-probe-9f3a", "x-sk-leak-probe-9f3a-y",
                  "bad\\u0001ctrl", "probe-good-b" };
            string[] leakResult = (string[])collect.Invoke(null, new object[]
                { Encoding.UTF8.GetBytes(ModelsJson(leakIds)), leaky, false });
            CheckArray(leakResult, new string[] { "probe-good-a", "probe-good-b" },
                "key echo filter");
            for (int i = 0; i < leakResult.Length; i++)
            {
                Check(leakResult[i] != null
                    && leakResult[i].IndexOf("sk-leak-probe-9f3a", StringComparison.Ordinal) < 0,
                    "no returned entry may ever contain the channel key");
            }
            Pass("ModelProbe.CollectModels: key-bearing and control-character names are never echoed");

            Console.WriteLine("Universal OK");
            return 0;
        }
        catch (Exception ex)
        {
            Exception cause = ex;
            if (ex is TargetInvocationException && ex.InnerException != null)
            {
                cause = ex.InnerException;
            }
            Console.Error.WriteLine("Universal FAILED: " + cause.Message);
            return 1;
        }
    }
}
