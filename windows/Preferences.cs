// 墨流听写 · Windows 偏好设置 v3.2（Prefs + partial UniversalDialog）
// --------------------------------------------------------------
// 纯 C# 5 / .NET Framework，无第三方依赖。
// 编译引用：System.dll、System.Drawing.dll、System.Windows.Forms.dll、
//           System.Security.dll（DPAPI）。
//
// v3.2 新增（持久化向下兼容 v3/v3.1，旧文件读入按默认值，旧程序读新
// 文件忽略尾部追加段）：
//   * Prefs.ProxyMode / ProxyUrl —— 网络代理（直连默认 / 系统 / 自定义
//     HTTP(S)）；设置窗口仅编辑与落盘，不即时改全局网络配置，由应用侧
//     在设置保存后统一应用（保存生效）；
//   * Prefs.CustomPrompt —— 自定义润色 Prompt（空 = 修正渠道内置默认
//     提示词；字段名与网络端约定一致）；
//   * Prefs.HotWords —— 修正热词（逗号/空格分隔，拼入润色提示词）；
//   * 高级设置弹窗（标题栏「高级设置」入口，模态）：集中代理模式 /
//     自定义代理地址 / 自定义润色 Prompt / 热词；「确定」仅写回主窗暂
//     存，随主窗「保存配置」一并落盘，取消不落盘。
//
// 严格保留全部测试反射契约：
//   * public sealed partial class UniversalDialog : Form
//   * public UniversalDialog(Prefs prefs) —— 冷构造（不 Show、不读 Handle、不 CreateGraphics）
//   * public Prefs Result { get; private set; }
//   * 私有字段 slotMain / slotBackup / slotEditor / ClosedText / labelStatus / modelWires
//   * 私有方法 OnOkClick(object, EventArgs) / ApplyModelList(ModelWire, string[])
//   * Slot 公共字段 Combo / Key (UseSystemPasswordChar=true) / Url / Model (DropDownStyle=DropDown)
//     （Combo/Model 实例为派生 ThemedCombo，类型仍是 ComboBox：冷构造、输入与
//       反射契约全部不变；密钥显/隐切换沿用 FieldFrame 右侧预留宽度）
//   * 每组 CardPanel 直接作为 UniversalDialog 子控件，且卡片内唯一 Button 即 ModelPicker 的刷新按钮
//     （显/隐密钥切换用 Label 实现；主备互换与高级设置按钮放在窗体顶部标题栏，
//       高级设置弹窗 AdvancedDialog 为 UniversalDialog 私有嵌套类，冷构造不建句柄）
//
// UI/UX Pro Max 重设计要点：
//   * 无边框自绘标题栏（新品牌声波徽标 + 「⇄ 主备互换」 + 「×」关闭，标题栏可拖动）
//   * 自绘 CardPanel（1px 精细描边 + 左侧 3px 角色状态色条）彻底替换 Win32 原生 GroupBox
//   * 自绘 FieldFrame（聚焦时 2px 靛青高亮；密码框右侧「显 / 隐」切换）
//   * 平台/模型下拉统一改用派生 ThemedCombo：WM_PAINT / WM_PRINT 全自绘闭态
//     表面（底色、1px 单边线、箭头），WM_CTLCOLOR 重着色内嵌编辑框（含禁用
//     态）与展开列表，深浅主题均不再出现系统白块；OwnerDrawFixed 列表项自绘
//     保留，输入与 ModelPicker 契约零改动；全部按钮 TextRenderer 居中零裁剪
//   * Live 实时流式 / 口语润色 / 工作空间直接内嵌于「主听写」卡片底部专属栏
//   * 跨槽同平台 Key 智能继承（不改写源槽、清空可忘、独立覆盖、取消不落盘）
//   * wantLive 偏好记忆：切走主路再切回官方百炼自动恢复 Live 勾选
//   * 高级设置弹窗（AdvancedDialog）：代理三模式 + 自定义地址 + 自定义
//     润色 Prompt + 热词；代理仅编辑落盘、不即时生效（保存后由应用侧
//     统一应用），与主窗「取消不落盘」语义一致

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed class Prefs
{
    public Channel Main;
    public Channel Backup;   // 可 null
    public Channel Backup2;
    public Channel Editor;   // 可 null
    public string Workspace;
    public bool Live;        // 默认 false
    public bool Polish;      // 默认 false

    // ---- v3.2 扩展（旧文件读入按默认；null 均按默认值处理） ----
    // 字段名与网络端约定一致：CustomPrompt / HotWords。代理经 ProxyMode /
    // ProxyUrl 传递：设置窗口只负责编辑与落盘，不即时改全局网络配置——
    // 全局应用由应用侧在设置保存后统一完成（保存生效）。
    public string ProxyMode;     // 网络代理：direct（默认）/ system / custom
    public string ProxyUrl;      // 自定义代理地址（http(s)://主机[:端口]）
    public string CustomPrompt;  // 自定义润色 Prompt（空 = 修正渠道内置默认提示词）
    public string HotWords;      // 修正热词（逗号/空格分隔，≤HotWordsMax 字符）

    /// <summary>热词长度上限（字符）：设置校验与提示词裁剪共用同一口径。</summary>
    public const int HotWordsMax = 200;

    /// <summary>自定义润色 Prompt 长度上限（字符）：防超长请求体。</summary>
    public const int CustomPromptMax = 2000;

    // ---- 代理模式常量与纯校验（自包含；应用侧接入时同口径引用） ----
    public const string ProxyModeDirect = "direct";
    public const string ProxyModeSystem = "system";
    public const string ProxyModeCustom = "custom";

    /// <summary>代理模式 id 表（顺序即高级设置下拉序）。</summary>
    public static readonly string[] ProxyModes = new string[]
        { ProxyModeDirect, ProxyModeSystem, ProxyModeCustom };

    /// <summary>代理模式中文标签（顺序与 ProxyModes 一致）。</summary>
    public static readonly string[] ProxyModeLabels = new string[]
        { "直连（默认）", "系统代理", "自定义代理" };

    // 各槽“平台 + 精确服务地址”组合记忆（尾部为最近使用）。
    public Channel[] MainMemory;
    public Channel[] BackupMemory;
    public Channel[] Backup2Memory;
    public Channel[] EditorMemory;

    public Prefs Clone()
    {
        Prefs p = new Prefs();
        p.Main = Main != null ? Main.Clone() : null;
        p.Backup = Backup != null ? Backup.Clone() : null;
        p.Backup2 = Backup2 != null ? Backup2.Clone() : null;
        p.Editor = Editor != null ? Editor.Clone() : null;
        p.Workspace = Workspace;
        p.Live = Live;
        p.Polish = Polish;
        p.ProxyMode = ProxyMode;
        p.ProxyUrl = ProxyUrl;
        p.CustomPrompt = CustomPrompt;
        p.HotWords = HotWords;
        p.MainMemory = CloneMemory(MainMemory);
        p.BackupMemory = CloneMemory(BackupMemory);
        p.Backup2Memory = CloneMemory(Backup2Memory);
        p.EditorMemory = CloneMemory(EditorMemory);
        return p;
    }

    public static Channel[] CloneMemory(Channel[] memory)
    {
        if (memory == null) { return null; }
        Channel[] copy = new Channel[memory.Length];
        for (int i = 0; i < memory.Length; i++)
        {
            copy[i] = memory[i] != null ? memory[i].Clone() : null;
        }
        return copy;
    }

    // ---- 内置渠道注册表（顺序即 UI 下拉序） ----
    public static readonly string[] ProviderIds = new string[]
    {
        "siliconflow", "deepseek", "bailian", "openai", "groq", "custom"
    };

    public static readonly string[] ProviderLabels = new string[]
    {
        "硅基流动", "DeepSeek", "百炼", "OpenAI", "Groq", "自定义"
    };

    public static string DefaultBaseUrl(string id)
    {
        if (id == "siliconflow") return "https://api.siliconflow.cn/v1";
        if (id == "deepseek")    return "https://api.deepseek.com/v1";
        if (id == "bailian")     return "https://dashscope.aliyuncs.com/compatible-mode/v1";
        if (id == "openai")      return "https://api.openai.com/v1";
        if (id == "groq")        return "https://api.groq.com/openai/v1";
        return "";
    }

    public static string DefaultModel(string id)
    {
        if (id == "siliconflow") return "FunAudioLLM/SenseVoiceSmall";
        if (id == "deepseek")    return "deepseek-asr";
        if (id == "bailian")     return "qwen3-asr-flash";
        if (id == "openai")      return "whisper-1";
        if (id == "groq")        return "whisper-large-v3";
        return "";
    }

    public static string DefaultChatModel(string id)
    {
        if (id == "siliconflow") return "Qwen/Qwen2.5-7B-Instruct";
        if (id == "deepseek")    return "deepseek-chat";
        if (id == "bailian")     return "qwen-plus";
        if (id == "openai")      return "gpt-4o-mini";
        if (id == "groq")        return "llama-3.1-8b-instant";
        return "";
    }

    public static string ProviderLabel(string id)
    {
        for (int i = 0; i < ProviderIds.Length; i++)
        {
            if (ProviderIds[i] == id) return ProviderLabels[i];
        }
        return id ?? "";
    }

    public static bool IsKnownProvider(string id)
    {
        for (int i = 0; i < ProviderIds.Length; i++)
        {
            if (ProviderIds[i] == id) return true;
        }
        return false;
    }

    // ---- 序列化 / 反序列化（v3 + v3.1 记忆段，向下兼容 v1/v2） ----

    public static Prefs Load(string storePath, byte[] entropy)
    {
        byte[] plain = null;
        try
        {
            byte[] cipher = File.ReadAllBytes(storePath);
            plain = ProtectedData.Unprotect(cipher, entropy,
                DataProtectionScope.CurrentUser);
            using (MemoryStream stream = new MemoryStream(plain, false))
            using (BinaryReader reader = new BinaryReader(stream))
            {
                string sf = reader.ReadString();
                string ds = reader.ReadByte() == 0 ? null : reader.ReadString();
                string bl = null;
                string order = null;
                string workspace = null;
                bool live = false;
                bool polish = false;
                Channel main = null;
                Channel backup = null;
                Channel editor = null;
                bool hasV3 = false;
                try
                {
                    if (stream.Position < stream.Length)
                    {
                        bl = reader.ReadByte() == 0 ? null : reader.ReadString();
                    }
                    if (stream.Position < stream.Length)
                    {
                        order = reader.ReadString();
                    }
                    if (stream.Position < stream.Length)
                    {
                        workspace = reader.ReadString();
                        live = reader.ReadByte() != 0;
                        polish = reader.ReadByte() != 0;
                    }
                    if (stream.Position < stream.Length)
                    {
                        main = ReadChannel(reader);
                    }
                    if (stream.Position < stream.Length)
                    {
                        backup = reader.ReadByte() == 0 ? null : ReadChannel(reader);
                    }
                    if (stream.Position < stream.Length)
                    {
                        editor = reader.ReadByte() == 0 ? null : ReadChannel(reader);
                    }
                    hasV3 = main != null;
                }
                catch (Exception)
                {
                    // 半途截断：丢弃扩展字段
                }
                if (hasV3)
                {
                    Channel[] mainMemory = null;
                    Channel[] backupMemory = null;
                    Channel[] editorMemory = null;
                    try
                    {
                        if (stream.Position < stream.Length)
                        {
                            mainMemory = ReadMemory(reader);
                        }
                        if (stream.Position < stream.Length)
                        {
                            backupMemory = ReadMemory(reader);
                        }
                        if (stream.Position < stream.Length)
                        {
                            editorMemory = ReadMemory(reader);
                        }
                    }
                    catch (Exception)
                    {
                        mainMemory = null;
                        backupMemory = null;
                        editorMemory = null;
                    }
                    // ---- v3.2 扩展段（代理 / 自定义润色 Prompt / 热词）：逐串
                    //      位置守卫，旧文件（v3/v3.1）读到记忆段即止，保持默认
                    //      值；截断一律回默认，不影响主干字段。段序与 Save 一致：
                    //      [ProxyMode][ProxyUrl][CustomPrompt][HotWords]。
                    string proxyMode = null;
                    string proxyUrl = null;
                    string customPrompt = null;
                    string hotWords = null;
                    try
                    {
                        if (stream.Position < stream.Length)
                        {
                            proxyMode = reader.ReadString();
                        }
                        if (stream.Position < stream.Length)
                        {
                            proxyUrl = reader.ReadString();
                        }
                        if (stream.Position < stream.Length)
                        {
                            customPrompt = reader.ReadString();
                        }
                        if (stream.Position < stream.Length)
                        {
                            hotWords = reader.ReadString();
                        }
                    }
                    catch (Exception)
                    {
                        proxyMode = null;
                        proxyUrl = null;
                        customPrompt = null;
                        hotWords = null;
                    }
                    Prefs p = new Prefs();
                    p.Main = main;
                    p.Backup = backup;
                    if (hotWords != null && stream.Position < stream.Length)
                    {
                        Channel second = reader.ReadByte() == 1 ? ReadChannel(reader) : null;
                        p.Backup2Memory = ReadMemory(reader);
                        p.Backup2 = second;
                    }
                    p.Editor = editor;
                    p.Workspace = workspace != null ? workspace : "";
                    p.Live = live;
                    p.Polish = polish;
                    p.ProxyMode = NormalizeProxyMode(proxyMode);
                    p.ProxyUrl = proxyUrl != null ? proxyUrl.Trim() : "";
                    p.CustomPrompt = customPrompt != null ? customPrompt.Trim() : "";
                    p.HotWords = hotWords != null ? hotWords.Trim() : "";
                    p.MainMemory = mainMemory;
                    p.BackupMemory = backupMemory;
                    p.EditorMemory = editorMemory;
                    return p;
                }
                return MigrateLegacy(sf, ds, bl, order);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (plain != null) Array.Clear(plain, 0, plain.Length);
        }
    }

    private static Channel ReadChannel(BinaryReader reader)
    {
        string id = reader.ReadString();
        string key = reader.ReadByte() == 0 ? null : reader.ReadString();
        string baseUrl = reader.ReadString();
        string model = reader.ReadString();
        return new Channel(id, key, baseUrl, model);
    }

    public static void Save(Prefs prefs, string storePath, byte[] entropy)
    {
        if (prefs == null) prefs = new Prefs();
        byte[] plain;
        using (MemoryStream stream = new MemoryStream())
        {
            using (BinaryWriter writer = new BinaryWriter(stream))
            {
                string sfKey = "";
                if (prefs.Main != null && prefs.Main.Id == "siliconflow")
                    sfKey = prefs.Main.Key ?? "";
                writer.Write(sfKey);
                writer.Write((byte)0);
                writer.Write((byte)0);
                writer.Write("");

                writer.Write(prefs.Workspace ?? "");
                writer.Write(prefs.Live ? (byte)1 : (byte)0);
                writer.Write(prefs.Polish ? (byte)1 : (byte)0);
                WriteChannel(writer, prefs.Main);
                if (prefs.Backup != null)
                {
                    writer.Write((byte)1);
                    WriteChannel(writer, prefs.Backup);
                }
                else
                {
                    writer.Write((byte)0);
                }
                if (prefs.Editor != null)
                {
                    writer.Write((byte)1);
                    WriteChannel(writer, prefs.Editor);
                }
                else
                {
                    writer.Write((byte)0);
                }

                WriteMemory(writer, prefs.MainMemory);
                WriteMemory(writer, prefs.BackupMemory);
                WriteMemory(writer, prefs.EditorMemory);

                // ---- v3.2 扩展段：追加于记忆段之后。旧程序读到记忆段即止，
                //      尾部多余字节被忽略（双向兼容）；本程序读旧文件时本段
                //      缺失按默认值处理（见 Load）。段序与 Load 一致。
                writer.Write(NormalizeProxyMode(prefs.ProxyMode));
                writer.Write(prefs.ProxyUrl != null ? prefs.ProxyUrl.Trim() : "");
                writer.Write(prefs.CustomPrompt != null ? prefs.CustomPrompt.Trim() : "");
                writer.Write(prefs.HotWords != null ? prefs.HotWords.Trim() : "");
                writer.Write(prefs.Backup2 != null);
                if (prefs.Backup2 != null) WriteChannel(writer, prefs.Backup2);
                WriteMemory(writer, prefs.Backup2Memory);
            }
            plain = stream.ToArray();
        }
        byte[] cipher;
        try
        {
            cipher = ProtectedData.Protect(plain, entropy,
                DataProtectionScope.CurrentUser);
        }
        finally
        {
            Array.Clear(plain, 0, plain.Length);
        }
        string directory = Path.GetDirectoryName(storePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
        string temporary = storePath + ".tmp";
        File.WriteAllBytes(temporary, cipher);
        try
        {
            if (File.Exists(storePath))
            {
                File.Replace(temporary, storePath, null);
            }
            else
            {
                File.Move(temporary, storePath);
            }
        }
        catch
        {
            try { File.Delete(temporary); } catch { }
            throw;
        }
    }

    private static void WriteChannel(BinaryWriter writer, Channel channel)
    {
        if (channel == null)
        {
            writer.Write("");
            writer.Write((byte)0);
            writer.Write("");
            writer.Write("");
            return;
        }
        writer.Write(channel.Id ?? "");
        writer.Write(channel.Key == null ? (byte)0 : (byte)1);
        if (channel.Key != null) writer.Write(channel.Key);
        writer.Write(channel.BaseUrl ?? "");
        writer.Write(channel.Model ?? "");
    }

    private static void WriteMemory(BinaryWriter writer, Channel[] memory)
    {
        Channel[] filtered = FilterMemory(memory);
        if (filtered == null || filtered.Length == 0)
        {
            writer.Write((byte)0);
            return;
        }
        writer.Write((byte)filtered.Length);
        for (int i = 0; i < filtered.Length; i++)
        {
            WriteChannel(writer, filtered[i]);
        }
    }

    private static Channel[] ReadMemory(BinaryReader reader)
    {
        int count = reader.ReadByte();
        if (count <= 0) { return null; }
        Channel[] kept = new Channel[count];
        int total = 0;
        for (int i = 0; i < count; i++)
        {
            Channel clean = CleanMemoryEntry(ReadChannel(reader));
            if (clean == null) { continue; }
            for (int j = 0; j < total; j++)
            {
                if (kept[j].Id == clean.Id && kept[j].BaseUrl == clean.BaseUrl)
                {
                    for (int k = j; k + 1 < total; k++)
                    {
                        kept[k] = kept[k + 1];
                    }
                    total--;
                    break;
                }
            }
            kept[total++] = clean;
        }
        if (total == 0) { return null; }
        if (total == kept.Length) { return kept; }
        Channel[] result = new Channel[total];
        Array.Copy(kept, result, total);
        return result;
    }

    private static Channel[] FilterMemory(Channel[] memory)
    {
        if (memory == null || memory.Length == 0) { return null; }
        Channel[] recent = new Channel[Math.Min(memory.Length, 255)];
        int total = 0;
        for (int i = memory.Length - 1; i >= 0 && total < recent.Length; i--)
        {
            Channel clean = CleanMemoryEntry(memory[i]);
            if (clean == null) { continue; }
            bool duplicate = false;
            for (int j = 0; j < total; j++)
            {
                if (recent[j].Id == clean.Id
                    && recent[j].BaseUrl == clean.BaseUrl)
                {
                    duplicate = true;
                    break;
                }
            }
            if (duplicate) { continue; }
            recent[total++] = clean;
        }
        if (total == 0) { return null; }
        Channel[] result = new Channel[total];
        for (int i = 0; i < total; i++)
        {
            result[i] = recent[total - 1 - i];
        }
        return result;
    }

    private static Channel CleanMemoryEntry(Channel entry)
    {
        if (entry == null) { return null; }
        if (!IsKnownProvider(entry.Id)) { return null; }
        string key = entry.Key != null ? entry.Key.Trim() : "";
        if (key.Length == 0) { return null; }
        string url = entry.BaseUrl != null ? entry.BaseUrl.Trim() : "";
        if (url.Length == 0) { return null; }
        string model = entry.Model != null ? entry.Model.Trim() : "";
        Channel clean = new Channel(entry.Id, key, url, model);
        try
        {
            clean.ValidateBaseUrl();
        }
        catch (Exception)
        {
            return null;
        }
        return clean;
    }

    // ---- 代理模式纯函数（自包含，应用侧接入时同口径引用） ----

    /// <summary>
    /// 归一化代理模式：null/空白/未知一律 direct；大小写与首尾空白容忍。
    /// </summary>
    public static string NormalizeProxyMode(string value)
    {
        if (string.IsNullOrEmpty(value)) { return ProxyModeDirect; }
        string token = value.Trim().ToLowerInvariant();
        if (token == ProxyModeSystem) { return ProxyModeSystem; }
        if (token == ProxyModeCustom) { return ProxyModeCustom; }
        return ProxyModeDirect;
    }

    /// <summary>是否为已知代理模式 id（精确匹配，不做归一化）。</summary>
    public static bool IsKnownProxyMode(string value)
    {
        return value == ProxyModeDirect || value == ProxyModeSystem
            || value == ProxyModeCustom;
    }

    /// <summary>
    /// 校验自定义代理地址：仅 http/https 绝对 URL、主机非空，禁 userInfo/
    /// query/fragment（防地址夹带凭据或路径注入）。合法返回 null；非法返回
    /// 中文错误说明（供界面直接展示）。端口可省略（按方案默认端口）。
    /// </summary>
    public static string ValidateProxyUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) { return "地址为空"; }
        string trimmed = url.Trim();
        if (trimmed.Length == 0) { return "地址为空"; }
        Uri uri;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out uri) || uri.Port == 0
            || uri.AbsolutePath != "/" || trimmed.IndexOf('@') >= 0)
            return "请仅填写代理协议、主机和端口";
        if (uri.Scheme != "http" && uri.Scheme != "https") { return "仅支持 http/https"; }
        if (string.IsNullOrEmpty(uri.Host)) { return "缺少主机名"; }
        if (!string.IsNullOrEmpty(uri.UserInfo)) { return "不允许携带用户名密码"; }
        if (!string.IsNullOrEmpty(uri.Query)) { return "不允许携带查询串"; }
        if (!string.IsNullOrEmpty(uri.Fragment)) { return "不允许携带锚点"; }
        return null;
    }

    public static Prefs MigrateLegacy(string sf, string ds, string bl, string order)
    {
        Prefs p = new Prefs();
        Channel sfChannel = LegacyChannel("siliconflow", sf);
        Channel dsChannel = LegacyChannel("deepseek", ds);
        Channel blChannel = LegacyChannel("bailian", bl);

        Channel main = null;
        Channel backup = null;

        string trimmedOrder = order == null ? "" : order.Trim();
        if (trimmedOrder.Length > 0)
        {
            string[] parts = trimmedOrder.Split(new char[] { '>' });
            if (parts.Length > 0)
            {
                Channel primary = LegacyLookup(parts[0].Trim(),
                    sfChannel, dsChannel, blChannel);
                if (primary != null)
                {
                    main = primary;
                    for (int i = 1; i < parts.Length && backup == null; i++)
                    {
                        Channel next = LegacyLookup(parts[i].Trim(),
                            sfChannel, dsChannel, blChannel);
                        if (next != null && next != main)
                        {
                            backup = next;
                        }
                    }
                }
            }
        }

        if (main == null)
        {
            Channel[] available = new Channel[] { sfChannel, blChannel, dsChannel };
            for (int i = 0; i < available.Length; i++)
            {
                if (available[i] == null) { continue; }
                if (main == null)
                {
                    main = available[i];
                }
                else if (backup == null)
                {
                    backup = available[i];
                }
                else
                {
                    break;
                }
            }
        }

        p.Main = main;
        p.Backup = backup;
        p.Editor = null;
        p.Workspace = "";
        p.Live = false;
        p.Polish = false;
        p.ProxyMode = ProxyModeDirect;   // 旧配置无代理段：默认直连
        p.ProxyUrl = "";
        p.CustomPrompt = "";             // 留空 = 修正渠道内置默认提示词
        p.HotWords = "";
        return p;
    }

    private static Channel LegacyChannel(string id, string key)
    {
        string normalized = Normalize(key);
        if (normalized == null) { return null; }
        return new Channel(id, normalized, DefaultBaseUrl(id), DefaultModel(id));
    }

    private static Channel LegacyLookup(string id,
        Channel sf, Channel ds, Channel bl)
    {
        if (string.IsNullOrEmpty(id)) { return null; }
        if (id == "siliconflow") { return sf; }
        if (id == "deepseek") { return ds; }
        if (id == "bailian") { return bl; }
        return null;
    }

    private static string Normalize(string key)
    {
        if (key == null) return null;
        string trimmed = key.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}

// ---------------------------------------------------------------------------
//  UniversalDialog —— UI/UX Pro Max 零碰撞通用设置窗口（partial）
// ---------------------------------------------------------------------------
public sealed partial class UniversalDialog : Form
{
    // 逻辑布局常量（96 DPI 基准，经 Dpi.Px 换算为整数物理像素）
    private const int WindowWidth = 588;
    private const int WindowHeight = 874;
    private const int TitleBarH = 52;
    private const int PagePad = 20;
    private const int CardW = 548;
    private const int MainCardH = 250;     // 含内嵌 Live 实时流式栏
    private const int SubCardH = 184;
    private const int FieldX = 88;
    private const int FieldW = 440;
    private const int RowH = 30;
    private const string ClosedText = "关闭";
    private const string BailianLiveModel = "qwen-audio-3.1-asr-flash-message";

    private const int WmNcHitTest = 0x0084;
    private const int HtCaption = 2;

    private readonly Color colorBack;
    private readonly Color colorCard;
    private readonly Color colorWell;
    private readonly Color colorHover;
    private readonly Color colorDown;
    private readonly Color colorLine;
    private readonly Color colorText;
    private readonly Color colorSub;
    private readonly Color colorAccent;
    private readonly Color colorAccentHover;
    private readonly Color colorAccentDown;
    private readonly Color colorGreen;
    private readonly Color colorAmber;
    private readonly Color colorDanger;

    private readonly Slot slotMain;
    private readonly Slot slotBackup;
    private readonly Slot slotBackup2;
    private readonly Slot slotEditor;
    private readonly Channel[][] slotMemory;
    private readonly HashSet<string>[] slotCleared;   // 本槽被用户显式清空过的平台 id（清空可忘）

    private readonly CheckBox checkLive;
    private readonly CheckBox checkPolish;
    private readonly TextBox boxWorkspace;
    private readonly Label labelLiveBadge;
    private readonly Button buttonSwap;
    private readonly Button buttonClose;
    private readonly Button buttonCheck;
    private readonly Button buttonHud;
    private readonly Label labelResult;
    private readonly Label labelStatus;
    private readonly Button buttonOk;
    private readonly Button buttonCancel;
    private readonly Button buttonAdvanced;     // 标题栏「高级设置」：代理 / 自定义润色 Prompt / 热词
    private readonly Font baseFont;
    private readonly Font titleFont;
    private readonly Font cardTitleFont;
    private readonly Font smallFont;
    private readonly Font badgeFont;
    private readonly Bitmap titleMark;

    private bool syncing;
    private bool checkBusy;
    private bool hasResult;
    private string resultText;
    private int editVersion;
    private int checkVersion;
    private bool wantLive;   // 记住用户 Live 开启意愿（临时切走平台再切回官方百炼时恢复）

    // 高级设置暂存（弹窗「确定」写回；随主窗「保存配置」落盘。代理不在
    // 此处即时改全局——应用侧在设置保存后统一应用，保存生效）。
    private string advancedProxyMode;
    private string advancedProxyUrl;
    private string advancedCustomPrompt;
    private string advancedHotWords;

    public Prefs Result { get; private set; }

    public UniversalDialog(Prefs prefs)
    {
        bool dark = IsDark();
        if (dark)
        {
            colorBack = Color.FromArgb(0x0B, 0x0F, 0x19);
            colorCard = Color.FromArgb(0x13, 0x19, 0x26);
            colorWell = Color.FromArgb(0x09, 0x0D, 0x16);
            colorHover = Color.FromArgb(0x1A, 0x23, 0x36);
            colorDown = Color.FromArgb(0x22, 0x2E, 0x46);
            colorLine = Color.FromArgb(0x24, 0x2F, 0x44);
            colorText = Color.FromArgb(0xF8, 0xFA, 0xFC);
            colorSub = Color.FromArgb(0x94, 0xA3, 0xB8);
            colorAccent = Color.FromArgb(0x63, 0x66, 0xF1);
            colorAccentHover = Color.FromArgb(0x81, 0x8C, 0xF8);
            colorAccentDown = Color.FromArgb(0x4F, 0x46, 0xE5);
            colorGreen = Color.FromArgb(0x22, 0xC5, 0x5E);
            colorAmber = Color.FromArgb(0xF5, 0x9E, 0x0B);
            colorDanger = Color.FromArgb(0xFB, 0x71, 0x85);
        }
        else
        {
            colorBack = Color.FromArgb(0xF4, 0xF6, 0xFA);
            colorCard = Color.FromArgb(0xFF, 0xFF, 0xFF);
            colorWell = Color.FromArgb(0xF8, 0xFA, 0xFC);
            colorHover = Color.FromArgb(0xED, 0xF2, 0xF7);
            colorDown = Color.FromArgb(0xE2, 0xE8, 0xF0);
            colorLine = Color.FromArgb(0xCB, 0xD5, 0xE1);
            colorText = Color.FromArgb(0x0F, 0x17, 0x2A);
            colorSub = Color.FromArgb(0x47, 0x55, 0x69);
            colorAccent = Color.FromArgb(0x4F, 0x46, 0xE5);
            colorAccentHover = Color.FromArgb(0x63, 0x66, 0xF1);
            colorAccentDown = Color.FromArgb(0x43, 0x38, 0xCA);
            colorGreen = Color.FromArgb(0x16, 0xA3, 0x4A);
            colorAmber = Color.FromArgb(0xD9, 0x77, 0x06);
            colorDanger = Color.FromArgb(0xE1, 0x1D, 0x48);
        }

        baseFont = new Font("Microsoft YaHei", 9F, FontStyle.Regular, GraphicsUnit.Point);
        titleFont = new Font("Microsoft YaHei", 10.5F, FontStyle.Bold, GraphicsUnit.Point);
        cardTitleFont = new Font("Microsoft YaHei", 9.5F, FontStyle.Bold, GraphicsUnit.Point);
        smallFont = new Font("Microsoft YaHei", 8.25F, FontStyle.Regular, GraphicsUnit.Point);
        badgeFont = new Font("Microsoft YaHei", 8F, FontStyle.Bold, GraphicsUnit.Point);

        Text = "墨流听写 · 通用设置";
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        Font = baseFont;
        BackColor = colorBack;
        ForeColor = colorText;
        Icon = Visuals.AppIcon;

        // 小屏适配：仅在屏幕工作区放不下时启用滚动条并预留滚动条宽度，
        // 常规 1080p 及以上桌面保持 AutoScroll = false，避免多出 17px 滚动条。
        int minW = Dpi.Px(WindowWidth);
        int minH = Dpi.Px(WindowHeight);
        Size target = new Size(minW, minH);
        bool needScroll = false;
        try
        {
            Rectangle work = Screen.PrimaryScreen.WorkingArea;
            int spare = Dpi.Px(24);
            if (target.Height > work.Height - spare)
            {
                needScroll = true;
                target.Height = Math.Max(Dpi.Px(360), work.Height - spare);
                target.Width = Math.Min(work.Width - spare,
                    minW + SystemInformation.VerticalScrollBarWidth + Dpi.Px(4));
            }
            if (target.Width > work.Width - spare)
            {
                needScroll = true;
                target.Width = Math.Max(Dpi.Px(360), work.Width - spare);
            }
        }
        catch { }
        if (needScroll)
        {
            AutoScroll = true;
            AutoScrollMinSize = new Size(minW, minH);
        }
        else
        {
            AutoScroll = false;
        }
        ClientSize = target;

        // 顶部自绘标题栏（冷构造：不读 Handle，不调 CreateGraphics）
        titleMark = TakeMark(Dpi.Px(28));
        Label titleLabel = new Label();
        titleLabel.SetBounds(Dpi.Px(56), Dpi.Px(12), Dpi.Px(240), Dpi.Px(28));
        titleLabel.Font = titleFont;
        titleLabel.ForeColor = colorText;
        titleLabel.BackColor = Color.Transparent;
        titleLabel.TextAlign = ContentAlignment.MiddleLeft;
        titleLabel.Text = Text;
        Controls.Add(titleLabel);

        buttonSwap = MakeButton("⇄ 主备互换", false);
        buttonSwap.Font = smallFont;
        buttonSwap.SetBounds(Dpi.Px(WindowWidth - 156), Dpi.Px(11), Dpi.Px(104), Dpi.Px(30));
        buttonSwap.TabStop = false;
        buttonSwap.Click += OnSwapClick;
        Controls.Add(buttonSwap);

        buttonClose = MakeButton("×", false);
        buttonClose.Font = new Font("Microsoft YaHei", 11F, FontStyle.Regular, GraphicsUnit.Point);
        buttonClose.SetBounds(Dpi.Px(WindowWidth - 44), Dpi.Px(11), Dpi.Px(32), Dpi.Px(30));
        buttonClose.TabStop = false;
        buttonClose.DialogResult = DialogResult.Cancel;
        buttonClose.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
        Controls.Add(buttonClose);

        // 标题栏「高级设置」入口（位于标题与「⇄ 主备互换」之间）：打开
        // 代理 / 自定义润色 Prompt / 热词 的模态弹窗（见 AdvancedDialog）。
        buttonAdvanced = MakeButton("高级设置", false);
        buttonAdvanced.Font = smallFont;
        buttonAdvanced.SetBounds(Dpi.Px(WindowWidth - 282), Dpi.Px(11), Dpi.Px(104), Dpi.Px(30));
        buttonAdvanced.TabStop = true;
        Controls.Add(buttonAdvanced);

        slotMemory = new Channel[4][];
        slotCleared = new HashSet<string>[]
        {
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal)
        };

        // 三张通道卡片（直接作为 this 的子控件，保证 Picker.cs FindRefreshButton 契约）
        int yMain = 64;
        slotMain = BuildSlot("主听写", "优先通道", false, yMain, MainCardH, 0, colorAccent);

        // 将 Live 实时流式 / 润色 / 工作空间直接内嵌于「主听写」卡片底部专属栏
        Panel mainCard = slotMain.Card;
        int liveSepY = Dpi.Px(182);
        Panel liveDivider = new Panel();
        liveDivider.SetBounds(Dpi.Px(16), liveSepY, Dpi.Px(CardW - 32), 1);
        liveDivider.BackColor = colorLine;
        mainCard.Controls.Add(liveDivider);

        checkLive = MakeCheck("Live 实时流式", 16, 192);
        checkLive.TabIndex = 4;
        mainCard.Controls.Add(checkLive);

        checkPolish = MakeCheck("口语润色", 148, 192);
        checkPolish.TabIndex = 5;
        mainCard.Controls.Add(checkPolish);

        labelLiveBadge = new Label();
        labelLiveBadge.SetBounds(Dpi.Px(244), Dpi.Px(191), Dpi.Px(284), Dpi.Px(22));
        labelLiveBadge.Font = smallFont;
        labelLiveBadge.ForeColor = colorSub;
        labelLiveBadge.BackColor = Color.Transparent;
        labelLiveBadge.TextAlign = ContentAlignment.MiddleRight;
        labelLiveBadge.Text = "仅官方百炼主路支持 Live";
        mainCard.Controls.Add(labelLiveBadge);

        mainCard.Controls.Add(MakeLabel("空间", 16, 218, 64, 24));
        FieldFrame wsFrame = new FieldFrame(false, colorWell, colorLine, colorAccent, colorText, baseFont);
        wsFrame.SetBounds(Dpi.Px(FieldX), Dpi.Px(216), Dpi.Px(200), Dpi.Px(26));
        boxWorkspace = wsFrame.Box;
        boxWorkspace.TabIndex = 6;
        mainCard.Controls.Add(wsFrame);

        Label wsHint = MakeLabel("百炼 Live 可选，1-63 位字母/数字/连字符", 298, 218, 230, 24);
        wsHint.Font = smallFont;
        mainCard.Controls.Add(wsHint);

        int yBackup = yMain + MainCardH + 12;
        slotBackup = BuildSlot("备用一", "", true, yBackup, SubCardH, 7, colorGreen);
        slotBackup2 = BuildSlot("备用二", "", true, yBackup, SubCardH, 7, colorGreen);
        slotBackup2.Card.Visible = false;
        AddBackupSwitch(slotBackup, slotBackup2);
        AddBackupSwitch(slotBackup2, slotBackup);

        int yEditor = yBackup + SubCardH + 12;
        slotEditor = BuildSlot("文本修正", "识别后可选 AI 润色", true, yEditor, SubCardH, 11, colorAmber);

        // 工具卡片：能力检测 + 浮窗位置
        int yTools = yEditor + SubCardH + 12;
        Panel toolsCard = new Panel();
        toolsCard.SetBounds(Dpi.Px(PagePad), Dpi.Px(yTools), Dpi.Px(CardW), Dpi.Px(68));
        toolsCard.BackColor = colorCard;
        toolsCard.Paint += delegate(object s, PaintEventArgs pe)
        {
            ControlPaint.DrawBorder(pe.Graphics, toolsCard.ClientRectangle, colorLine, ButtonBorderStyle.Solid);
        };
        Controls.Add(toolsCard);

        buttonCheck = MakeButton("能力检测", false);
        buttonCheck.SetBounds(Dpi.Px(16), Dpi.Px(18), Dpi.Px(96), Dpi.Px(32));
        buttonCheck.TabIndex = 15;
        toolsCard.Controls.Add(buttonCheck);

        labelResult = MakeLabel(
            "未检测：点击并发检测主路、启用备用与修正渠道，可能产生少量费用。",
            122, 8, 304, 52);
        labelResult.Font = smallFont;
        labelResult.ForeColor = colorSub;
        labelResult.Click += OnResultClick;
        toolsCard.Controls.Add(labelResult);

        buttonHud = MakeButton("浮窗位置", false);
        buttonHud.SetBounds(Dpi.Px(CardW - 112), Dpi.Px(18), Dpi.Px(96), Dpi.Px(32));
        buttonHud.TabIndex = 16;
        toolsCard.Controls.Add(buttonHud);

        // 底部校验提示行 + 保存 / 取消
        int yStatus = yTools + 76;
        labelStatus = MakeLabel("", PagePad, yStatus, CardW, 22);
        labelStatus.ForeColor = colorDanger;
        labelStatus.Font = smallFont;
        Controls.Add(labelStatus);

        int yButtons = yStatus + 26;
        buttonOk = MakeButton("保存配置", true);
        buttonOk.SetBounds(Dpi.Px(WindowWidth - PagePad - 112), Dpi.Px(yButtons),
            Dpi.Px(112), Dpi.Px(34));
        buttonOk.TabIndex = 17;
        Controls.Add(buttonOk);

        buttonCancel = MakeButton("取消", false);
        buttonCancel.SetBounds(Dpi.Px(WindowWidth - PagePad - 112 - 10 - 92),
            Dpi.Px(yButtons), Dpi.Px(92), Dpi.Px(34));
        buttonCancel.TabIndex = 18;
        buttonCancel.DialogResult = DialogResult.Cancel;
        Controls.Add(buttonCancel);

        // 预填当前配置（未挂联动事件，不触发请求）
        LoadFromPrefs(prefs);
        wantLive = checkLive.Checked;
        UpdateLiveAvailability();
        UpdateSlotBadges();

        // 挂接联动事件
        WireSlot(slotMain);
        WireSlot(slotBackup);
        WireSlot(slotEditor);
        WireSlot(slotBackup2);
        checkLive.CheckedChanged += OnLiveCheckedChanged;
        checkPolish.CheckedChanged += OnUserEdited;
        boxWorkspace.TextChanged += OnUserEdited;
        buttonCheck.Click += OnCheckClick;
        buttonHud.Click += OnHudClick;
        buttonAdvanced.Click += OnAdvancedClick;
        buttonOk.Click += OnOkClick;

        AcceptButton = buttonOk;
        CancelButton = buttonCancel;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000;   // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmNcHitTest && ClientSize.Width > 0)
        {
            try
            {
                Point p = PointToClient(Cursor.Position);
                if (p.Y >= 0 && p.Y < Dpi.Px(TitleBarH) && p.X >= 0 && p.X < ClientSize.Width)
                {
                    m.Result = (IntPtr)HtCaption;
                    return;
                }
            }
            catch { }
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.None;
        if (titleMark != null)
        {
            g.DrawImage(titleMark, Dpi.Px(20), Dpi.Px(12), Dpi.Px(28), Dpi.Px(28));
        }
        int w = ClientSize.Width;
        int h = ClientSize.Height;
        int bw = Math.Max(1, Dpi.Px(1));
        if (w > bw && h > bw)
        {
            using (SolidBrush br = new SolidBrush(colorLine))
            {
                g.FillRectangle(br, 0, 0, w, bw);
                g.FillRectangle(br, 0, h - bw, w, bw);
                g.FillRectangle(br, 0, 0, bw, h);
                g.FillRectangle(br, w - bw, 0, bw, h);
                g.FillRectangle(br, 0, Dpi.Px(TitleBarH), w, bw);
            }
        }
    }

    // ---- 控件工厂 ----

    private void AddBackupSwitch(Slot current, Slot other)
    {
        LinkLabel change = new LinkLabel();
        change.Text = "切换到" + other.Title;
        change.TextAlign = ContentAlignment.MiddleLeft;
        change.LinkColor = colorAccent;
        change.Font = smallFont;
        change.SetBounds(Dpi.Px(102), Dpi.Px(6), Dpi.Px(120), Dpi.Px(28));
        change.Click += delegate { ShowBackup(other); };
        current.Card.Controls.Add(change);
        change.BringToFront();
    }

    private void ShowBackup(Slot slot)
    {
        slotBackup.Card.Visible = slot == slotBackup;
        slotBackup2.Card.Visible = slot == slotBackup2;
    }

    private bool ReadBackups(out Channel first, out Channel second)
    {
        second = null;
        if (!TryReadSlot(slotBackup, out first)) { ShowBackup(slotBackup); return false; }
        if (!TryReadSlot(slotBackup2, out second)) { ShowBackup(slotBackup2); return false; }
        return true;
    }

    private Slot BuildSlot(string title, string subtitle, bool closable,
        int y, int height, int tabBase, Color accentStrip)
    {
        Slot slot = new Slot();
        slot.Title = title;
        slot.Closable = closable;

        CardPanel card = new CardPanel(colorCard, colorLine, accentStrip);
        card.SetBounds(Dpi.Px(PagePad), Dpi.Px(y), Dpi.Px(CardW), Dpi.Px(height));
        Controls.Add(card);
        slot.Card = card;

        Label head = new Label();
        head.SetBounds(Dpi.Px(16), Dpi.Px(10), Dpi.Px(90), Dpi.Px(22));
        head.Font = cardTitleFont;
        head.ForeColor = colorText;
        head.BackColor = Color.Transparent;
        head.TextAlign = ContentAlignment.MiddleLeft;
        head.Text = title;
        card.Controls.Add(head);

        Label sub = new Label();
        sub.SetBounds(Dpi.Px(100), Dpi.Px(11), Dpi.Px(200), Dpi.Px(20));
        sub.Font = smallFont;
        sub.ForeColor = colorSub;
        sub.BackColor = Color.Transparent;
        sub.TextAlign = ContentAlignment.MiddleLeft;
        sub.Text = subtitle;
        card.Controls.Add(sub);

        Label badge = new Label();
        badge.SetBounds(Dpi.Px(CardW - 220), Dpi.Px(11), Dpi.Px(200), Dpi.Px(20));
        badge.Font = badgeFont;
        badge.ForeColor = accentStrip;
        badge.BackColor = Color.Transparent;
        badge.TextAlign = ContentAlignment.MiddleRight;
        card.Controls.Add(badge);
        slot.Badge = badge;

        // 平台行
        card.Controls.Add(MakeLabel("平台", 16, 40, 64, RowH));
        slot.Combo = MakeCombo(closable);
        slot.Combo.SetBounds(Dpi.Px(FieldX), Dpi.Px(41), Dpi.Px(200), Dpi.Px(RowH));
        slot.Combo.TabIndex = tabBase;
        card.Controls.Add(slot.Combo);

        // 密钥行（FieldFrame 内嵌无边框密码框 + 右侧显/隐 Label，不占 Button 节点）
        card.Controls.Add(MakeLabel("密钥", 16, 76, 64, RowH));
        FieldFrame keyFrame = new FieldFrame(true, colorWell, colorLine, colorAccent, colorText, baseFont);
        keyFrame.SetBounds(Dpi.Px(FieldX), Dpi.Px(76), Dpi.Px(FieldW), Dpi.Px(RowH));
        slot.Key = keyFrame.Box;
        slot.Key.TabIndex = tabBase + 1;
        card.Controls.Add(keyFrame);

        Label toggleEye = new Label();
        toggleEye.SetBounds(keyFrame.Width - Dpi.Px(56), Dpi.Px(3), Dpi.Px(52), keyFrame.Height - Dpi.Px(6));
        toggleEye.Font = smallFont;
        toggleEye.ForeColor = colorSub;
        toggleEye.BackColor = colorHover;
        toggleEye.TextAlign = ContentAlignment.MiddleCenter;
        toggleEye.Cursor = Cursors.Hand;
        toggleEye.Text = "显示";
        toggleEye.Click += delegate
        {
            bool masked = slot.Key.UseSystemPasswordChar;
            slot.Key.UseSystemPasswordChar = !masked;
            toggleEye.Text = masked ? "隐藏" : "显示";
            toggleEye.ForeColor = masked ? colorAccent : colorSub;
        };
        keyFrame.Controls.Add(toggleEye);
        keyFrame.RightReserve = Dpi.Px(58);

        // 地址行
        card.Controls.Add(MakeLabel("地址", 16, 112, 64, RowH));
        FieldFrame urlFrame = new FieldFrame(false, colorWell, colorLine, colorAccent, colorText, baseFont);
        urlFrame.SetBounds(Dpi.Px(FieldX), Dpi.Px(112), Dpi.Px(FieldW), Dpi.Px(RowH));
        slot.Url = urlFrame.Box;
        slot.Url.TabIndex = tabBase + 2;
        card.Controls.Add(urlFrame);

        // 模型行（可编辑 ComboBox，宽 332；右侧留 108px 给 ModelPicker 的 100x30 刷新按钮）
        card.Controls.Add(MakeLabel("模型", 16, 148, 64, RowH));
        ComboBox model = new ThemedCombo(colorWell, colorLine, colorAccent,
            colorText, colorSub, colorHover, baseFont);
        model.DropDownStyle = ComboBoxStyle.DropDown;
        model.FlatStyle = FlatStyle.Flat;
        model.BackColor = colorWell;
        model.ForeColor = colorText;
        model.Font = baseFont;
        model.IntegralHeight = false;
        model.MaxDropDownItems = 10;
        model.MaxLength = 512;
        model.SetBounds(Dpi.Px(FieldX), Dpi.Px(151), Dpi.Px(332), Dpi.Px(26));
        model.TabIndex = tabBase + 3;
        slot.Model = model;
        card.Controls.Add(slot.Model);

        return slot;
    }

    private Label MakeLabel(string text, int x, int y, int w, int h)
    {
        Label label = new Label();
        label.SetBounds(Dpi.Px(x), Dpi.Px(y), Dpi.Px(w), Dpi.Px(h));
        label.Text = text;
        label.ForeColor = colorSub;
        label.BackColor = Color.Transparent;
        label.TextAlign = ContentAlignment.MiddleLeft;
        return label;
    }

    private ComboBox MakeCombo(bool closable)
    {
        ThemedCombo combo = new ThemedCombo(colorWell, colorLine, colorAccent,
            colorText, colorSub, colorHover, baseFont);
        combo.DropDownStyle = ComboBoxStyle.DropDownList;
        combo.DrawMode = DrawMode.OwnerDrawFixed;
        combo.ItemHeight = Dpi.Px(24);
        combo.FlatStyle = FlatStyle.Flat;
        combo.BackColor = colorWell;
        combo.ForeColor = colorText;
        combo.Font = baseFont;
        combo.IntegralHeight = false;
        combo.MaxDropDownItems = 8;
        for (int i = 0; i < Prefs.ProviderIds.Length; i++)
        {
            combo.Items.Add(Prefs.ProviderLabels[i]);
        }
        if (closable)
        {
            combo.Items.Add(ClosedText);
        }
        combo.DrawItem += OnComboDrawItem;
        return combo;
    }

    private void OnComboDrawItem(object sender, DrawItemEventArgs e)
    {
        ComboBox cb = sender as ComboBox;
        if (cb == null || e.Index < 0 || e.Index >= cb.Items.Count) { return; }
        bool selected = (e.State & DrawItemState.Selected) != 0;
        bool isClosed = cb.Items[e.Index].ToString() == ClosedText;
        Color bg = selected ? colorHover : colorWell;
        Color fg = isClosed ? colorSub : colorText;
        using (SolidBrush br = new SolidBrush(bg))
        {
            e.Graphics.FillRectangle(br, e.Bounds);
        }
        Rectangle textRect = new Rectangle(e.Bounds.X + Dpi.Px(6), e.Bounds.Y,
            Math.Max(1, e.Bounds.Width - Dpi.Px(10)), e.Bounds.Height);
        TextRenderer.DrawText(e.Graphics, cb.Items[e.Index].ToString(), cb.Font,
            textRect, fg,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter
            | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    private CheckBox MakeCheck(string text, int x, int y)
    {
        CheckBox check = new CheckBox();
        check.AutoSize = true;
        check.Text = text;
        check.Location = new Point(Dpi.Px(x), Dpi.Px(y));
        check.ForeColor = colorText;
        check.BackColor = Color.Transparent;
        check.Font = baseFont;
        return check;
    }

    private Button MakeButton(string text, bool primary)
    {
        ThemedButton button = new ThemedButton(
            text, primary,
            colorAccent, colorAccentHover, colorAccentDown,
            colorCard, colorHover, colorDown,
            colorLine, colorText, colorSub, baseFont);
        return button;
    }

    // ---- 预填 ----

    private void LoadFromPrefs(Prefs prefs)
    {
        slotMemory[0] = Prefs.CloneMemory(prefs != null ? prefs.MainMemory : null);
        slotMemory[1] = Prefs.CloneMemory(prefs != null ? prefs.BackupMemory : null);
        slotMemory[3] = Prefs.CloneMemory(prefs != null ? prefs.Backup2Memory : null);
        slotMemory[2] = Prefs.CloneMemory(prefs != null ? prefs.EditorMemory : null);
        syncing = true;
        try
        {
            ApplySlot(slotMain, prefs != null ? prefs.Main : null, false, false);
            ApplySlot(slotBackup, prefs != null ? prefs.Backup : null, true, false);
            ApplySlot(slotBackup2, prefs != null ? prefs.Backup2 : null, true, false);
            ApplySlot(slotEditor, prefs != null ? prefs.Editor : null, true, true);
            // 将存量激活渠道自动补入各槽记忆（不修改入参 prefs 对象），
            // 确保老版无 Memory 段的配置首次切换平台时不丢 Key。
            SeedActiveIntoMemory(slotMain, 0, false);
            SeedActiveIntoMemory(slotBackup, 1, false);
            SeedActiveIntoMemory(slotBackup2, 3, false);
            SeedActiveIntoMemory(slotEditor, 2, true);
            checkLive.Checked = prefs != null && prefs.Live;
            checkPolish.Checked = prefs != null && prefs.Polish;
            boxWorkspace.Text = prefs != null && prefs.Workspace != null
                ? prefs.Workspace : "";
            // 高级设置预填（仅暂存；弹窗「确定」写回，「保存配置」落盘）
            advancedProxyMode = Prefs.NormalizeProxyMode(
                prefs != null ? prefs.ProxyMode : null);
            advancedProxyUrl = prefs != null && prefs.ProxyUrl != null
                ? prefs.ProxyUrl.Trim() : "";
            advancedCustomPrompt = prefs != null && prefs.CustomPrompt != null
                ? prefs.CustomPrompt.Trim() : "";
            advancedHotWords = prefs != null && prefs.HotWords != null
                ? prefs.HotWords.Trim() : "";
        }
        finally
        {
            syncing = false;
        }
        hasResult = false;
        resultText = "";
        checkVersion = -1;
        UpdateResultLabel();
    }

    private void SeedActiveIntoMemory(Slot slot, int index, bool chat)
    {
        string id = slot.CurrentId;
        string url = slot.ComboUrl;
        if (id == null || string.IsNullOrEmpty(url)) { return; }
        string key = slot.Key.Text != null ? slot.Key.Text.Trim() : "";
        if (key.Length == 0) { return; }
        string model = slot.Model.Text != null ? slot.Model.Text.Trim() : "";
        if (model.Length == 0 && id != "custom")
        {
            model = chat ? Prefs.DefaultChatModel(id) : Prefs.DefaultModel(id);
        }
        if (FindCombo(index, id, url) == null)
        {
            StoreCombo(index, new Channel(id, key, url, model));
        }
    }

    private void ApplySlot(Slot slot, Channel channel, bool closable, bool chatDefaults)
    {
        if (channel == null && closable)
        {
            slot.Combo.SelectedIndex = Prefs.ProviderIds.Length;
            slot.Url.Text = "";
            slot.Model.Text = "";
            slot.Key.Text = "";
            slot.CurrentId = null;
            slot.ComboUrl = null;
            return;
        }
        string id = channel != null ? channel.Id : Prefs.ProviderIds[0];
        slot.Combo.SelectedIndex = IndexOfProvider(id);
        string selectedId = SlotId(slot);
        slot.Url.Text = channel != null && channel.BaseUrl != null
            ? channel.BaseUrl : Prefs.DefaultBaseUrl(selectedId);
        slot.Model.Text = channel != null && channel.Model != null
            ? channel.Model
            : (chatDefaults ? Prefs.DefaultChatModel(selectedId)
                            : Prefs.DefaultModel(selectedId));
        slot.Key.Text = channel != null && channel.Key != null ? channel.Key : "";
        slot.CurrentId = selectedId;
        slot.ComboUrl = slot.Url.Text != null ? slot.Url.Text.Trim() : "";
    }

    private static int IndexOfProvider(string id)
    {
        for (int i = 0; i < Prefs.ProviderIds.Length; i++)
        {
            if (Prefs.ProviderIds[i] == id) { return i; }
        }
        return Prefs.ProviderIds.Length - 1;
    }

    private static string SlotId(Slot slot)
    {
        int index = slot.Combo.SelectedIndex;
        if (index >= 0 && index < Prefs.ProviderIds.Length)
        {
            return Prefs.ProviderIds[index];
        }
        return null;
    }

    // ---- 联动 ----

    private void WireSlot(Slot slot)
    {
        slot.Combo.SelectedIndexChanged += delegate(object sender, EventArgs e)
        {
            if (syncing) { return; }
            OnPlatformChanged(slot);
        };
        slot.Key.TextChanged += delegate(object sender, EventArgs e)
        {
            if (syncing) { return; }
            SettleComboUrl(slot);
            string id = SlotId(slot);
            string key = slot.Key.Text != null ? slot.Key.Text.Trim() : "";
            int idx = SlotIndex(slot);
            if (id != null)
            {
                if (key.Length == 0) { slotCleared[idx].Add(id); }
                else { slotCleared[idx].Remove(id); }
            }
            OnEdited();
            UpdateSlotBadges();
        };
        slot.Url.TextChanged += delegate(object sender, EventArgs e)
        {
            if (syncing) { return; }
            OnUrlEdited(slot);
            UpdateSlotBadges();
        };
        slot.Url.Leave += delegate(object sender, EventArgs e)
        {
            if (syncing) { return; }
            SettleComboUrl(slot);
        };
        slot.Model.TextChanged += delegate(object sender, EventArgs e)
        {
            if (syncing) { return; }
            // 在主听写选中百炼 Live 专用模型时，自动勾选 Live 开关。
            if (slot == slotMain && IsBailianLiveModel(slot.Model.Text))
            {
                if (checkLive.Enabled && !checkLive.Checked)
                {
                    syncing = true;
                    try { checkLive.Checked = true; }
                    finally { syncing = false; }
                    wantLive = true;
                }
            }
            OnEdited();
            UpdateSlotBadges();
        };
        WireModels(slot);
    }

    private static bool IsBailianLiveModel(string model)
    {
        if (string.IsNullOrEmpty(model)) { return false; }
        return string.Equals(model.Trim(), BailianLiveModel, StringComparison.OrdinalIgnoreCase);
    }

    // ---- 一键主备互换 ----

    private void OnSwapClick(object sender, EventArgs e)
    {
        Slot slotBackup = slotBackup2.Card.Visible ? slotBackup2 : this.slotBackup;
        string backupId = SlotId(slotBackup);
        if (backupId == null)
        {
            Warn("备用听写当前为“关闭”，请先启用备用通道后再互换。", slotBackup.Combo);
            return;
        }
        CaptureCombo(slotMain);
        CaptureCombo(slotBackup);

        string mainId = SlotId(slotMain);
        string mainUrl = slotMain.Url.Text;
        string mainKey = slotMain.Key.Text;
        string mainModel = slotMain.Model.Text;

        string bUrl = slotBackup.Url.Text;
        string bKey = slotBackup.Key.Text;
        string bModel = slotBackup.Model.Text;

        syncing = true;
        try
        {
            slotMain.Combo.SelectedIndex = IndexOfProvider(backupId);
            slotMain.Url.Text = bUrl;
            slotMain.Key.Text = bKey;
            slotMain.Model.Text = bModel;
            slotMain.CurrentId = backupId;
            slotMain.ComboUrl = bUrl != null ? bUrl.Trim() : "";

            slotBackup.Combo.SelectedIndex = IndexOfProvider(mainId);
            slotBackup.Url.Text = mainUrl;
            slotBackup.Key.Text = mainKey;
            slotBackup.Model.Text = mainModel;
            slotBackup.CurrentId = mainId;
            slotBackup.ComboUrl = mainUrl != null ? mainUrl.Trim() : "";

            if (backupId == "bailian" && IsBailianLiveModel(bModel))
            {
                wantLive = true;
            }
        }
        finally
        {
            syncing = false;
        }

        // 同步两侧模型候选与按钮锁定态（不偷发 HTTP 请求）
        SyncModelPickerAfterSwap(slotMain);
        SyncModelPickerAfterSwap(slotBackup);
        UpdateLiveAvailability();
        UpdateSlotBadges();
        OnEdited();
    }

    // ---- 组合记忆（每槽独立 + 跨槽预置平台 Key 智能继承） ----

    private int SlotIndex(Slot slot)
    {
        if (slot == slotMain) { return 0; }
        if (slot == slotBackup) { return 1; }
        if (slot == slotBackup2) { return 3; }
        return 2;
    }

    private Slot SlotByIndex(int index)
    {
        if (index == 0) { return slotMain; }
        if (index == 1) { return slotBackup; }
        if (index == 3) { return slotBackup2; }
        return slotEditor;
    }

    private void CaptureCombo(Slot slot)
    {
        string id = slot.CurrentId;
        string url = slot.ComboUrl;
        if (id == null || url == null) { return; }
        string key = slot.Key.Text != null ? slot.Key.Text.Trim() : "";
        if (key.Length == 0)
        {
            ForgetCombo(SlotIndex(slot), id, url);
            return;
        }
        if (url.Length == 0) { return; }
        string model = slot.Model.Text != null ? slot.Model.Text.Trim() : "";
        if (model.Length == 0 && id != "custom")
        {
            model = slot == slotEditor
                ? Prefs.DefaultChatModel(id) : Prefs.DefaultModel(id);
        }
        StoreCombo(SlotIndex(slot), new Channel(id, key, url, model));
    }

    private void OnUrlEdited(Slot slot)
    {
        if (slot.CurrentId != null)
        {
            string typed = slot.Url.Text != null ? slot.Url.Text.Trim() : "";
            if (slot.ComboUrl != null)
            {
                CaptureCombo(slot);
                slot.ComboUrl = null;
            }
            Channel hit = FindCombo(SlotIndex(slot), slot.CurrentId, typed);
            syncing = true;
            try
            {
                if (hit != null)
                {
                    slot.Key.Text = hit.Key != null ? hit.Key : "";
                    slot.Model.Text = hit.Model != null ? hit.Model : "";
                    slot.ComboUrl = typed;
                }
                else
                {
                    slot.Key.Text = "";
                }
            }
            finally { syncing = false; }
        }
        if (slot == slotMain)
        {
            UpdateLiveAvailability();
        }
        OnEdited();
    }

    private static void SettleComboUrl(Slot slot)
    {
        if (slot.CurrentId != null && slot.ComboUrl == null)
        {
            slot.ComboUrl = slot.Url.Text != null ? slot.Url.Text.Trim() : "";
        }
    }

    private Channel FindCombo(int index, string id, string url)
    {
        if (id == null || url == null) { return null; }
        Channel[] entries = slotMemory[index];
        if (entries == null) { return null; }
        for (int i = 0; i < entries.Length; i++)
        {
            Channel entry = entries[i];
            if (entry != null && entry.Id == id && entry.BaseUrl == url)
            {
                return entry;
            }
        }
        return null;
    }

    private Channel LastComboOfPlatform(int index, string id)
    {
        if (id == null) { return null; }
        Channel[] entries = slotMemory[index];
        if (entries == null) { return null; }
        for (int i = entries.Length - 1; i >= 0; i--)
        {
            Channel entry = entries[i];
            if (entry != null && entry.Id == id) { return entry; }
        }
        return null;
    }

    // 跨槽查找同预置平台 + 默认地址的可用 Key（绝不改动源槽，仅作智能继承）。
    private string FindSharedPresetKey(int targetIndex, string id)
    {
        if (id == null || id == "custom") { return null; }
        string defaultUrl = Prefs.DefaultBaseUrl(id);
        for (int i = 0; i < slotMemory.Length; i++)
        {
            if (i == targetIndex) { continue; }
            Slot other = SlotByIndex(i);
            if (other != null && other.CurrentId == id)
            {
                string otherUrl = other.Url.Text != null ? other.Url.Text.Trim() : "";
                string otherKey = other.Key.Text != null ? other.Key.Text.Trim() : "";
                if (otherKey.Length > 0 && otherUrl == defaultUrl)
                {
                    return otherKey;
                }
            }
            Channel mem = FindCombo(i, id, defaultUrl);
            if (mem != null && !string.IsNullOrEmpty(mem.Key))
            {
                return mem.Key;
            }
        }
        return null;
    }

    private void StoreCombo(int index, Channel entry)
    {
        Channel[] entries = slotMemory[index];
        if (entries == null) { entries = new Channel[0]; }
        Channel[] compact = new Channel[entries.Length];
        int kept = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            Channel old = entries[i];
            if (old != null && old.Id == entry.Id && old.BaseUrl == entry.BaseUrl)
            {
                continue;
            }
            compact[kept++] = old;
        }
        Channel[] grown = new Channel[kept + 1];
        Array.Copy(compact, grown, kept);
        grown[kept] = entry;
        slotMemory[index] = grown;
    }

    private void ForgetCombo(int index, string id, string url)
    {
        Channel[] entries = slotMemory[index];
        if (entries == null) { return; }
        int kept = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            Channel entry = entries[i];
            if (entry != null && entry.Id == id && entry.BaseUrl == url)
            {
                continue;
            }
            entries[kept++] = entry;
        }
        if (kept == entries.Length) { return; }
        if (kept == 0) { slotMemory[index] = null; return; }
        Channel[] shrunk = new Channel[kept];
        Array.Copy(entries, shrunk, kept);
        slotMemory[index] = shrunk;
    }

    private void OnPlatformChanged(Slot slot)
    {
        int index = SlotIndex(slot);
        string id = SlotId(slot);
        CaptureCombo(slot);
        bool chat = slot == slotEditor;
        syncing = true;
        try
        {
            Channel combo = LastComboOfPlatform(index, id);
            if (combo != null)
            {
                slot.Url.Text = combo.BaseUrl != null ? combo.BaseUrl : "";
                slot.Model.Text = combo.Model != null ? combo.Model : "";
                slot.Key.Text = combo.Key != null ? combo.Key : "";
            }
            else
            {
                slot.Url.Text = id != null ? Prefs.DefaultBaseUrl(id) : "";
                slot.Model.Text = id != null
                    ? (chat ? Prefs.DefaultChatModel(id) : Prefs.DefaultModel(id))
                    : "";
                // 若本槽未手动清空过该预置平台，尝试继承其余槽同平台的可用 Key。
                string sharedKey = (id != null && !slotCleared[index].Contains(id))
                    ? FindSharedPresetKey(index, id) : null;
                slot.Key.Text = sharedKey ?? "";
            }
            slot.CurrentId = id;
            slot.ComboUrl = id != null
                ? (slot.Url.Text != null ? slot.Url.Text.Trim() : "")
                : null;
        }
        finally
        {
            syncing = false;
        }
        if (slot == slotMain)
        {
            UpdateLiveAvailability();
        }
        UpdateSlotBadges();
        OnEdited();
    }

    private void OnLiveCheckedChanged(object sender, EventArgs e)
    {
        if (syncing) { return; }
        wantLive = checkLive.Checked;
        UpdateLiveAvailability();
        UpdateSlotBadges();
        OnEdited();
    }

    private void OnUserEdited(object sender, EventArgs e)
    {
        if (syncing) { return; }
        OnEdited();
    }

    private void UpdateLiveAvailability()
    {
        bool liveOk = false;
        string id = SlotId(slotMain);
        if (id != null)
        {
            Channel candidate = new Channel(id, null,
                slotMain.Url.Text.Trim(), null);
            liveOk = Capability.SupportsLive(candidate);
        }
        checkLive.Enabled = liveOk;
        checkPolish.Enabled = liveOk;
        boxWorkspace.Enabled = liveOk;
        if (!liveOk && checkLive.Checked)
        {
            syncing = true;
            try { checkLive.Checked = false; }
            finally { syncing = false; }
        }
        else if (liveOk && wantLive && !checkLive.Checked)
        {
            syncing = true;
            try { checkLive.Checked = true; }
            finally { syncing = false; }
        }
        if (labelLiveBadge != null)
        {
            if (liveOk)
            {
                labelLiveBadge.ForeColor = checkLive.Checked ? colorGreen : colorAccent;
                labelLiveBadge.Text = checkLive.Checked
                    ? "● Live 流式已开启" : "当前百炼主路可开启 Live";
            }
            else
            {
                labelLiveBadge.ForeColor = colorSub;
                labelLiveBadge.Text = "切至官方百炼主路可用 Live";
            }
        }
    }

    private void UpdateSlotBadges()
    {
        UpdateSingleBadge(slotMain, false);
        UpdateSingleBadge(slotBackup, true);
        UpdateSingleBadge(slotBackup2, true);
        UpdateSingleBadge(slotEditor, true);
    }

    private void UpdateSingleBadge(Slot slot, bool closable)
    {
        if (slot == null || slot.Badge == null) { return; }
        string id = SlotId(slot);
        if (id == null)
        {
            slot.Badge.ForeColor = colorSub;
            slot.Badge.Text = "已关闭";
            return;
        }
        bool hasKey = slot.Key.Text != null && slot.Key.Text.Trim().Length > 0;
        if (!hasKey)
        {
            slot.Badge.ForeColor = colorAmber;
            slot.Badge.Text = "待填密钥";
            return;
        }
        if (slot == slotMain && checkLive.Enabled && checkLive.Checked)
        {
            slot.Badge.ForeColor = colorGreen;
            slot.Badge.Text = "● 已就绪 · Live";
            return;
        }
        slot.Badge.ForeColor = colorGreen;
        slot.Badge.Text = closable ? "● 已启用" : "● 已就绪";
    }

    private static bool IsValidWorkspace(string value)
    {
        if (value == null || value.Length == 0) { return true; }
        if (value.Length > 63) { return false; }
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '-')
            {
                if (i == 0 || i == value.Length - 1) { return false; }
            }
            else if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                || (c >= '0' && c <= '9')))
            {
                return false;
            }
        }
        return true;
    }

    private void OnEdited()
    {
        labelStatus.Text = "";
        editVersion++;
        UpdateResultLabel();
    }

    private void UpdateResultLabel()
    {
        if (checkBusy)
        {
            labelResult.ForeColor = colorAccent;
            labelResult.Cursor = Cursors.Default;
            labelResult.Text = "检测中…（并发检测主路 / 备用 / 修正）";
            return;
        }
        if (!hasResult)
        {
            labelResult.ForeColor = colorSub;
            labelResult.Cursor = Cursors.Default;
            labelResult.Text = "未检测：点击并发检测主路、启用备用与修正渠道，可能产生少量费用。";
            return;
        }
        if (checkVersion != editVersion)
        {
            labelResult.ForeColor = colorAmber;
            labelResult.Cursor = Cursors.Default;
            labelResult.Text = "配置已变更，上次能力检测结果已失效。";
            return;
        }
        labelResult.ForeColor = colorGreen;
        labelResult.Cursor = Cursors.Hand;
        labelResult.Text = FitResultText(resultText);
    }

    private void OnResultClick(object sender, EventArgs e)
    {
        if (checkBusy || !hasResult || checkVersion != editVersion) { return; }
        if (string.IsNullOrEmpty(resultText)) { return; }
        try
        {
            MessageBox.Show(this, resultText, "墨流听写 · 能力检测结果",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch { }
    }

    private string FitResultText(string text)
    {
        if (text == null) { text = ""; }
        const string suffix = "…（点击查看全文）";
        if (!ResultOverflows(text)) { return text; }
        string candidate = text;
        while (candidate.Length > 24 && ResultOverflows(candidate + suffix))
        {
            candidate = candidate.Substring(0, candidate.Length - 24);
        }
        return candidate + suffix;
    }

    private bool ResultOverflows(string text)
    {
        try
        {
            Size bounds = new Size(Math.Max(1, labelResult.Width),
                Math.Max(1, labelResult.Height));
            Size measured = TextRenderer.MeasureText(text, labelResult.Font,
                bounds, TextFormatFlags.WordBreak);
            return measured.Height > labelResult.Height;
        }
        catch
        {
            return false;
        }
    }

    // ---- 能力检测 ----

    private void OnCheckClick(object sender, EventArgs e)
    {
        if (checkBusy) { return; }
        string mainId = SlotId(slotMain);
        if (mainId == null)
        {
            Warn("请先选择主听写平台。", slotMain.Combo);
            return;
        }
        string key = slotMain.Key.Text.Trim();
        if (key.Length == 0)
        {
            Warn("请先填写主听写 API 密钥，再进行能力检测。", slotMain.Key);
            return;
        }
        if (!IsAsciiKey(key))
        {
            Warn("密钥须为不含空格与 * 的可打印 ASCII 字符。", slotMain.Key);
            return;
        }
        string url = slotMain.Url.Text.Trim();
        if (url.Length == 0)
        {
            Warn("请先填写主听写服务地址，再进行能力检测。", slotMain.Url);
            return;
        }
        string model = slotMain.Model.Text.Trim();
        if (model.Length == 0)
        {
            if (mainId == "custom")
            {
                Warn("请先填写主听写模型（自定义平台无预置默认），再进行能力检测。",
                    slotMain.Model);
                return;
            }
            model = Prefs.DefaultModel(mainId);
        }
        Channel main = new Channel(mainId, key, url, model);
        Channel backup, backup2;
        if (!ReadBackups(out backup, out backup2)) { return; }
        Channel editor;
        if (!TryReadSlot(slotEditor, out editor)) { return; }
        string workspace = boxWorkspace.Text.Trim();
        if (!IsValidWorkspace(workspace))
        {
            Warn("工作空间须为 1-63 位 ASCII 字母/数字/连字符（不以连字符开头或结尾），或留空。",
                boxWorkspace);
            return;
        }

        StringBuilder scope = new StringBuilder("主路（1 秒静音音频");
        if (Capability.SupportsLive(main))
        {
            scope.Append(" + Live 探测");
        }
        scope.Append("）");
        if (backup != null) { scope.Append("、备用一（1 秒静音音频）"); }
        if (backup2 != null) { scope.Append("、备用二（1 秒静音音频）"); }
        if (editor != null) { scope.Append("、修正渠道（最小 chat 探测）"); }
        DialogResult confirm = MessageBox.Show(this,
            "能力检测将并发检测" + scope + "，可能产生少量费用。\r\n是否继续？",
            "墨流听写 · 能力检测",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) { return; }

        bool polish = checkPolish.Checked;
        checkVersion = editVersion;
        RunCapabilityCheck(main, backup, backup2, editor, workspace, polish);
    }

    private async void RunCapabilityCheck(Channel main, Channel backup, Channel backup2,
        Channel editor, string workspace, bool polish)
    {
        checkBusy = true;
        buttonCheck.Enabled = false;
        UpdateResultLabel();
        StringBuilder sb = new StringBuilder();
        try
        {
            Task<string> mainTask = Capability.Check(main, workspace, polish);
            Task<string> backupTask = backup != null ? RunPairProbe(backup) : null;
            Task<string> secondTask = backup2 != null ? RunPairProbe(backup2) : null;
            Task<bool> editorTask = editor != null ? Correction.Probe(editor) : null;

            string mainText;
            try { mainText = await mainTask; }
            catch (Exception ex) { mainText = "检测失败（" + DescribeFailure(ex) + "）"; }
            sb.Append("主路：").Append(mainText);

            int number = 0;
            foreach (var probe in new[] { backupTask, secondTask })
            {
                sb.Append("；备用").Append(++number).Append("：");
                try { sb.Append(probe == null ? "关闭" : await probe); }
                catch (Exception ex) { sb.Append("检测失败（" + DescribeFailure(ex) + "）"); }
            }

            if (editorTask == null)
            {
                sb.Append("；修正：关闭");
            }
            else
            {
                bool editorOk;
                try { editorOk = await editorTask; }
                catch { editorOk = false; }
                sb.Append("；修正：").Append(editorOk ? "可用" : "不可用");
            }

            resultText = sb.ToString();
            hasResult = true;
        }
        finally
        {
            checkBusy = false;
            if (!IsDisposed)
            {
                buttonCheck.Enabled = true;
                UpdateResultLabel();
            }
        }
    }

    private async Task<string> RunPairProbe(Channel channel)
    {
        byte[] wav = BuildSilenceWav();
        try
        {
            await Recognition.RunPair(wav, channel, null, CancellationToken.None);
            return "完成（静音，识别为空属预期）";
        }
        catch (Exception ex)
        {
            return "失败（" + DescribeFailure(ex) + "）";
        }
    }

    private static byte[] BuildSilenceWav()
    {
        const int sampleRate = 16000;
        const int pcmBytes = 32000;
        byte[] wav = new byte[44 + pcmBytes];
        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        WriteInt32(wav, 4, 36 + pcmBytes);
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        WriteInt32(wav, 16, 16);
        WriteInt16(wav, 20, 1);
        WriteInt16(wav, 22, 1);
        WriteInt32(wav, 24, sampleRate);
        WriteInt32(wav, 28, sampleRate * 2);
        WriteInt16(wav, 32, 2);
        WriteInt16(wav, 34, 16);
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        WriteInt32(wav, 40, pcmBytes);
        return wav;
    }

    private static void WriteInt16(byte[] data, int offset, int value)
    {
        data[offset] = (byte)value;
        data[offset + 1] = (byte)(value >> 8);
    }

    private static void WriteInt32(byte[] data, int offset, int value)
    {
        data[offset] = (byte)value;
        data[offset + 1] = (byte)(value >> 8);
        data[offset + 2] = (byte)(value >> 16);
        data[offset + 3] = (byte)(value >> 24);
    }

    private static string DescribeFailure(Exception ex)
    {
        if (ex == null) { return "未知异常"; }
        if (ex is Recognition.AsrTimeoutException) { return "请求超时"; }
        Recognition.AsrException asr = ex as Recognition.AsrException;
        if (asr != null && asr.Status.HasValue)
        {
            int status = asr.Status.Value;
            if (status == 401) { return "密钥无效"; }
            if (status == 403) { return "无权访问"; }
            if (status == 429) { return "请求限流或额度不足"; }
            if (status >= 400 && status < 500) { return "客户端错误"; }
            if (status >= 500) { return "服务端错误"; }
        }
        if (ex is TimeoutException) { return "请求超时"; }
        if (ex.InnerException is TimeoutException) { return "请求超时"; }
        return ex.GetType().Name;
    }

    // ---- 浮窗位置 ----

    private void OnHudClick(object sender, EventArgs e)
    {
        try
        {
            VoiceHud.ShowPositionDialog(this);
        }
        catch { }
    }

    // ---- 保存 ----

    private void OnAdvancedClick(object sender, EventArgs e)
    {
        using (Form panel = new Form())
        {
            panel.Text = "墨流听写 · 高级设置";
            panel.StartPosition = FormStartPosition.CenterParent;
            panel.FormBorderStyle = FormBorderStyle.FixedDialog;
            panel.MaximizeBox = panel.MinimizeBox = panel.ShowInTaskbar = false;
            panel.AutoScaleMode = AutoScaleMode.None;
            panel.Font = baseFont;
            panel.BackColor = colorBack;
            panel.ForeColor = colorText;
            // 显式赋值 exe 内嵌徽标：标题栏/Alt-Tab 呈品牌图标；提取失败保持
            // 系统默认，ShowInTaskbar = false 的模态行为不变。
            if (Visuals.AppIcon != null) { panel.Icon = Visuals.AppIcon; }
            Rectangle work = Screen.FromControl(this).WorkingArea;
            panel.ClientSize = new Size(Math.Min(Dpi.Px(512), work.Width - 40),
                Math.Min(Dpi.Px(462), work.Height - Dpi.Px(72)));
            panel.AutoScroll = true;
            panel.Controls.Add(MakeLabel("网络代理 · 保存配置后生效", 20, 12, 464, 26));
            RadioButton[] modes = new RadioButton[Prefs.ProxyModes.Length];
            for (int i = 0; i < modes.Length; i++)
            {
                RadioButton mode = new RadioButton();
                mode.Text = Prefs.ProxyModeLabels[i];
                mode.SetBounds(Dpi.Px(20 + i * 152), Dpi.Px(42), Dpi.Px(148), Dpi.Px(28));
                mode.Checked = Prefs.ProxyModes[i] == advancedProxyMode;
                modes[i] = mode;
                panel.Controls.Add(mode);
            }
            TextBox url = AdvancedField(panel, "代理地址", advancedProxyUrl, 80, 28, 512);
            url.Enabled = modes[2].Checked;
            modes[2].CheckedChanged += delegate { url.Enabled = modes[2].Checked; };
            panel.Controls.Add(MakeLabel("示例：http://localhost:7890　仅使用你信任的代理。", 20, 110, 464, 24));
            panel.Controls.Add(MakeLabel("润色要求 · 留空使用默认规则", 20, 150, 464, 26));
            TextBox prompt = AdvancedField(panel, "润色要求", advancedCustomPrompt, 180, 98, Prefs.CustomPromptMax);
            panel.Controls.Add(MakeLabel("热词 · 用逗号分隔，如 InkVoice，WinForms", 20, 290, 464, 26));
            TextBox words = AdvancedField(panel, "热词", advancedHotWords, 320, 28, Prefs.HotWordsMax);
            Label hint = MakeLabel("启用文本修正后，润色要求和热词将发送给修正服务。", 20, 360, 464, 32);
            panel.Controls.Add(hint);
            Button cancel = MakeButton("取消", false);
            cancel.SetBounds(Dpi.Px(270), Dpi.Px(404), Dpi.Px(96), Dpi.Px(34));
            cancel.DialogResult = DialogResult.Cancel;
            panel.Controls.Add(cancel);
            panel.CancelButton = cancel;
            Button ok = MakeButton("确定", true);
            ok.SetBounds(Dpi.Px(376), Dpi.Px(404), Dpi.Px(108), Dpi.Px(34));
            panel.Controls.Add(ok);
            panel.AcceptButton = ok;
            ok.Click += delegate
            {
                string address = url.Text.Trim();
                string error = Prefs.ValidateProxyUrl(address);
                if (modes[2].Checked && error != null)
                {
                    hint.Text = error;
                    hint.ForeColor = colorDanger;
                    url.Focus();
                    return;
                }
                advancedProxyMode = Prefs.ProxyModes[Array.FindIndex(modes, m => m.Checked)];
                advancedProxyUrl = error == null ? address : "";
                advancedCustomPrompt = prompt.Text.Trim();
                advancedHotWords = words.Text.Trim();
                panel.DialogResult = DialogResult.OK;
            };
            if (panel.ShowDialog(this) == DialogResult.OK) OnEdited();
        }
    }

    private TextBox AdvancedField(Form parent, string name, string value, int y, int height, int limit)
    {
        TextBox input = new TextBox();
        input.AccessibleName = name;
        input.Multiline = height > 32;
        input.AcceptsReturn = input.Multiline;
        if (input.Multiline) input.ScrollBars = ScrollBars.Vertical;
        input.MaxLength = limit;
        input.Text = value;
        input.BorderStyle = BorderStyle.FixedSingle;
        input.BackColor = colorWell;
        input.ForeColor = colorText;
        input.Font = baseFont;
        input.SetBounds(Dpi.Px(20), Dpi.Px(y), Dpi.Px(464), Dpi.Px(height));
        parent.Controls.Add(input);
        return input;
    }

    private void OnOkClick(object sender, EventArgs e)
    {
        Channel main;
        if (!TryReadSlot(slotMain, out main)) { return; }
        if (main == null)
        {
            Warn("请选择主听写平台。", slotMain.Combo);
            return;
        }
        Channel backup, backup2;
        if (!ReadBackups(out backup, out backup2)) { return; }
        Channel editor;
        if (!TryReadSlot(slotEditor, out editor)) { return; }
        string workspace = boxWorkspace.Text.Trim();
        if (!IsValidWorkspace(workspace))
        {
            Warn("工作空间须为 1-63 位 ASCII 字母/数字/连字符（不以连字符开头或结尾），或留空。",
                boxWorkspace);
            return;
        }

        SettleComboUrl(slotMain);
        SettleComboUrl(slotBackup);
        SettleComboUrl(slotBackup2);
        SettleComboUrl(slotEditor);
        CaptureCombo(slotMain);
        CaptureCombo(slotBackup);
        CaptureCombo(slotEditor);
        CaptureCombo(slotBackup2);

        Prefs prefs = new Prefs();
        prefs.ProxyMode = advancedProxyMode;
        prefs.ProxyUrl = advancedProxyUrl;
        prefs.CustomPrompt = advancedCustomPrompt;
        prefs.HotWords = advancedHotWords;
        prefs.Main = main;
        prefs.Backup = backup;
        prefs.Backup2 = backup2;
        prefs.Editor = editor;
        prefs.Workspace = workspace;
        prefs.Live = checkLive.Checked && Capability.SupportsLive(main);
        prefs.Polish = checkPolish.Checked;
        prefs.MainMemory = slotMemory[0];
        prefs.BackupMemory = slotMemory[1];
        prefs.Backup2Memory = slotMemory[3];
        prefs.EditorMemory = slotMemory[2];
        Result = prefs;
        DialogResult = DialogResult.OK;
    }

    private bool TryReadSlot(Slot slot, out Channel channel)
    {
        channel = null;
        string id = SlotId(slot);
        if (id == null) { return true; }
        string key = slot.Key.Text.Trim();
        string url = slot.Url.Text.Trim();
        string model = slot.Model.Text.Trim();
        if (key.Length == 0)
        {
            Warn(slot.Title + "：请填写 API 密钥，或将平台选为“关闭”。", slot.Key);
            return false;
        }
        if (!IsAsciiKey(key))
        {
            Warn(slot.Title + "：密钥须为不含空格与 * 的可打印 ASCII 字符。", slot.Key);
            return false;
        }
        if (url.Length == 0)
        {
            Warn(slot.Title + "：请填写服务地址（HTTPS 或精确回环 HTTP）。", slot.Url);
            return false;
        }
        if (model.Length == 0)
        {
            if (id == "custom")
            {
                Warn(slot.Title + "：请填写模型（自定义平台无预置默认）。", slot.Model);
                return false;
            }
            model = slot == slotEditor
                ? Prefs.DefaultChatModel(id) : Prefs.DefaultModel(id);
        }
        Channel probe = new Channel(id, key, url, model);
        try
        {
            probe.ValidateBaseUrl();
        }
        catch (Exception ex)
        {
            Warn(slot.Title + "：" + ex.Message, slot.Url);
            return false;
        }
        channel = probe;
        return true;
    }

    private static bool IsAsciiKey(string key)
    {
        if (key == null || key.Length == 0) { return true; }
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (c == '*' || c < (char)0x21 || c > (char)0x7E) { return false; }
        }
        return true;
    }

    private void Warn(string message, Control focus)
    {
        labelStatus.Text = message;
        if (focus != null)
        {
            focus.Focus();
        }
    }

    // ---- 主题 / 徽标 / DPI / 释放 ----

    private static bool IsDark()
    {
        try { return Visuals.Dark; }
        catch { return false; }
    }

    private Bitmap TakeMark(int size)
    {
        Bitmap bmp = null;
        try { bmp = Visuals.Mark(size, false); } catch { bmp = null; }
        if (bmp != null && bmp.Width > 0 && bmp.Height > 0) { return bmp; }
        if (bmp != null) { try { bmp.Dispose(); } catch { } }
        Bitmap fallback = new Bitmap(Math.Max(1, size), Math.Max(1, size));
        using (Graphics g = Graphics.FromImage(fallback))
        {
            g.Clear(colorAccent);
            using (SolidBrush br = new SolidBrush(Color.White))
            {
                float u = size / 32f;
                g.FillRectangle(br, 7f * u, 12f * u, 4f * u, 8f * u);
                g.FillRectangle(br, 14f * u, 7f * u, 4f * u, 18f * u);
                g.FillRectangle(br, 21f * u, 10f * u, 4f * u, 12f * u);
            }
        }
        return fallback;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (baseFont != null) { baseFont.Dispose(); }
            if (titleFont != null) { titleFont.Dispose(); }
            if (cardTitleFont != null) { cardTitleFont.Dispose(); }
            if (smallFont != null) { smallFont.Dispose(); }
            if (badgeFont != null) { badgeFont.Dispose(); }
            if (titleMark != null) { titleMark.Dispose(); }
        }
        base.Dispose(disposing);
    }

    // ---- 自绘组件 ----

    private sealed class CardPanel : Panel
    {
        private readonly Color cardColor;
        private readonly Color lineColor;
        private readonly Color stripColor;

        public CardPanel(Color cardColor, Color lineColor, Color stripColor)
        {
            this.cardColor = cardColor;
            this.lineColor = lineColor;
            this.stripColor = stripColor;
            BackColor = cardColor;
            TabStop = false;
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            if (Width < 2 || Height < 2) { return; }
            using (SolidBrush fill = new SolidBrush(cardColor))
            {
                g.FillRectangle(fill, 0, 0, Width, Height);
            }
            int stripW = Math.Max(3, Dpi.Px(3));
            using (SolidBrush strip = new SolidBrush(stripColor))
            {
                g.FillRectangle(strip, 0, 0, stripW, Height);
            }
            int bw = Math.Max(1, Dpi.Px(1));
            using (SolidBrush edge = new SolidBrush(lineColor))
            {
                g.FillRectangle(edge, 0, 0, Width, bw);
                g.FillRectangle(edge, 0, Height - bw, Width, bw);
                g.FillRectangle(edge, Width - bw, 0, bw, Height);
            }
        }
    }

    private sealed class FieldFrame : Panel
    {
        private readonly Color wellColor;
        private readonly Color lineColor;
        private readonly Color focusColor;
        private readonly TextBox box;
        private bool focused;
        private int rightReserve;

        public TextBox Box { get { return box; } }

        public int RightReserve
        {
            get { return rightReserve; }
            set { rightReserve = value; LayoutInner(); }
        }

        public FieldFrame(bool password, Color wellColor, Color lineColor,
            Color focusColor, Color textColor, Font font)
        {
            this.wellColor = wellColor;
            this.lineColor = lineColor;
            this.focusColor = focusColor;
            BackColor = wellColor;
            Cursor = Cursors.IBeam;
            TabStop = false;
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint, true);

            box = new TextBox();
            box.BorderStyle = BorderStyle.None;
            box.BackColor = wellColor;
            box.ForeColor = textColor;
            box.Font = font;
            box.MaxLength = 512;
            if (password)
            {
                box.UseSystemPasswordChar = true;
            }
            box.GotFocus += delegate { focused = true; Invalidate(); };
            box.LostFocus += delegate { focused = false; Invalidate(); };
            Controls.Add(box);
            Click += delegate { box.Focus(); };
        }

        private void LayoutInner()
        {
            int padL = Dpi.Px(8);
            int padR = Dpi.Px(6) + rightReserve;
            int th = Math.Max(Dpi.Px(16), box.PreferredHeight);
            int innerW = Math.Max(10, Width - padL - padR);
            int y = Math.Max(1, (Height - th) / 2);
            box.SetBounds(padL, y, innerW, th);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            LayoutInner();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width < 2 || Height < 2) { return; }
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            using (SolidBrush fill = new SolidBrush(wellColor))
            {
                g.FillRectangle(fill, 0, 0, Width, Height);
            }
            int bw = focused ? Math.Max(2, Dpi.Px(2)) : Math.Max(1, Dpi.Px(1));
            using (SolidBrush edge = new SolidBrush(focused ? focusColor : lineColor))
            {
                g.FillRectangle(edge, 0, 0, Width, bw);
                g.FillRectangle(edge, 0, Height - bw, Width, bw);
                g.FillRectangle(edge, 0, 0, bw, Height);
                g.FillRectangle(edge, Width - bw, 0, bw, Height);
            }
        }
    }

    private sealed class ThemedButton : Button
    {
        private readonly bool primary;
        private readonly Color accent;
        private readonly Color accentHover;
        private readonly Color accentDown;
        private readonly Color card;
        private readonly Color hover;
        private readonly Color down;
        private readonly Color line;
        private readonly Color text;
        private readonly Color sub;
        private bool isHover;
        private bool isDown;

        public ThemedButton(string label, bool primary,
            Color accent, Color accentHover, Color accentDown,
            Color card, Color hover, Color down,
            Color line, Color text, Color sub, Font font)
        {
            this.primary = primary;
            this.accent = accent;
            this.accentHover = accentHover;
            this.accentDown = accentDown;
            this.card = card;
            this.hover = hover;
            this.down = down;
            this.line = line;
            this.text = text;
            this.sub = sub;

            Text = label;
            Font = font;
            FlatStyle = FlatStyle.Flat;
            Padding = Padding.Empty;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.UserPaint
                | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); isHover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); isHover = false; isDown = false; Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { isDown = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (isDown) { isDown = false; Invalidate(); } }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width < 1 || Height < 1) { return; }
            Color bg;
            Color fg;
            Color border = Color.Empty;
            if (primary)
            {
                bg = !Enabled ? line : (isDown ? accentDown : (isHover ? accentHover : accent));
                fg = !Enabled ? sub : Color.White;
            }
            else
            {
                bg = !Enabled ? card : (isDown ? down : (isHover ? hover : card));
                fg = !Enabled ? sub : text;
                border = isHover && Enabled ? accent : line;
            }
            e.Graphics.Clear(bg);
            if (!border.IsEmpty)
            {
                ControlPaint.DrawBorder(e.Graphics, ClientRectangle, border, ButtonBorderStyle.Solid);
            }
            if (Focused && ShowFocusCues && Width > 8 && Height > 8)
            {
                ControlPaint.DrawBorder(e.Graphics,
                    new Rectangle(2, 2, Width - 4, Height - 4),
                    primary ? Color.White : accent,
                    ButtonBorderStyle.Solid);
            }
            TextRenderer.DrawText(e.Graphics, Text, Font,
                new Rectangle(0, 0, Width, Height), fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    // ---------------------------------------------------------------------------
    //  ThemedCombo —— 深浅主题全自绘下拉（平台 DropDownList / 模型 DropDown 共用）
    // ---------------------------------------------------------------------------
    //  根因：原生 ComboBox 的闭态表面（主题化箭头按钮、边框、禁用态子编辑框底
    //  色、展开列表底色）始终由系统按浅色主题绘制，深浅两套调色板下都会残留
    //  “白块”。对策：
    //    * WM_PAINT —— UserPaint 全自绘闭态表面：底色 + 文本 + 箭头 + 1px 单
    //      边线；抑制 WM_NCPAINT。DropDown 可编辑模式的输入仍由
    //      原生子编辑框承担：CreateParams 加 WS_CLIPCHILDREN 保证自绘填充不
    //      遮蔽编辑框，其底色/文字经 WM_CTLCOLOREDIT（启用）与
    //      WM_CTLCOLORSTATIC（禁用）重着色——禁用子编辑框不再是系统白底；
    //    * WM_PRINT（DrawToBitmap 离屏渲染路径）—— 完全自绘、不下传原生
    //      主题，含可编辑模式的子编辑框文本（禁用态文字用次级色），位图里
    //      不再出现原生浅色箭头/边框块；
    //    * WM_CTLCOLORLISTBOX —— 展开列表背景与文字同口径重着色（模型下拉
    //      的原生列表不再白底）。
    //  输入、选择、Tab 焦点与 ModelPicker 反射契约零改动：类型仍是 ComboBox、
    //  DropDownStyle 不变、卡片内不新增 Button、密钥显/隐切换（FieldFrame 右
    //  侧 RightReserve 预留）不受影响。
    // ---------------------------------------------------------------------------
    private sealed class ThemedCombo : ComboBox
    {
        private const int WmNcPaint = 0x0085;
        private const int WmPrint = 0x0317;
        private const int WmCtlColorEdit = 0x0133;
        private const int WmCtlColorListBox = 0x0134;
        private const int WmCtlColorStatic = 0x0138;
        private const int WsClipChildren = 0x02000000;

        [DllImport("gdi32.dll")]
        private static extern int SetTextColor(IntPtr hdc, int color);

        [DllImport("gdi32.dll")]
        private static extern int SetBkColor(IntPtr hdc, int color);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(int color);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr handle);

        private readonly Color wellColor;
        private readonly Color lineColor;
        private readonly Color accentColor;
        private readonly Color textColor;
        private readonly Color subColor;
        private readonly Color hoverColor;
        private IntPtr wellBrush;   // WM_CTLCOLOR 回复用 GDI 实心刷（Dispose 释放）
        private bool arrowHot;      // 鼠标悬停箭头区或列表展开中

        public ThemedCombo(Color well, Color line, Color accent,
            Color text, Color sub, Color hover, Font font)
        {
            wellColor = well;
            lineColor = line;
            accentColor = accent;
            textColor = text;
            subColor = sub;
            hoverColor = hover;
            Font = font;
            BackColor = well;
            ForeColor = text;
            SetStyle(ControlStyles.UserPaint
                | ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw, true);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.Style |= WsClipChildren;   // 自绘填充不遮蔽内嵌编辑框
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmPrint)
            {
                // DrawToBitmap / 离屏渲染：闭态表面完全自绘（可编辑模式连同
                // 子编辑框文本一并绘制），不下传原生主题。
                IntPtr dc = m.WParam;
                if (dc != IntPtr.Zero)
                {
                    try
                    {
                        using (Graphics g = Graphics.FromHdc(dc))
                        {
                            PaintSurface(g, Width, Height, true);
                        }
                    }
                    catch { }
                }
                m.Result = (IntPtr)1;
                return;
            }
            if (m.Msg == WmNcPaint)
            {
                // 边框由 OnPaint 绘制，保留客户区待绘制区域。
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WmCtlColorEdit || m.Msg == WmCtlColorStatic
                || m.Msg == WmCtlColorListBox)
            {
                // 内嵌编辑框（启用=EDIT / 禁用=STATIC）与展开列表重着色：
                // 返回主题底色刷并设定文字色，杜绝系统默认白底。
                IntPtr dc = m.WParam;
                if (dc != IntPtr.Zero)
                {
                    bool brightText = Enabled && m.Msg != WmCtlColorStatic;
                    try
                    {
                        SetBkColor(dc, ColorTranslator.ToWin32(wellColor));
                        SetTextColor(dc, ColorTranslator.ToWin32(
                            brightText ? textColor : subColor));
                    }
                    catch { }
                }
                m.Result = EnsureWellBrush();
                return;
            }
            base.WndProc(ref m);
        }

        private IntPtr EnsureWellBrush()
        {
            if (wellBrush == IntPtr.Zero)
            {
                wellBrush = CreateSolidBrush(ColorTranslator.ToWin32(wellColor));
            }
            return wellBrush;
        }

        protected override void Dispose(bool disposing)
        {
            if (wellBrush != IntPtr.Zero)
            {
                try { DeleteObject(wellBrush); } catch { }
                wellBrush = IntPtr.Zero;
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (e != null && e.Graphics != null)
            {
                PaintSurface(e.Graphics, Width, Height, false);
            }
        }

        // 闭态表面自绘：底色 + 文本 + 箭头 + 1px 单边线。print=true 时可编辑
        // 模式的文本也由本方法绘制（屏幕路径该文本由内嵌编辑框原生绘制）。
        private void PaintSurface(Graphics g, int w, int h, bool print)
        {
            if (g == null || w < 2 || h < 2) { return; }
            g.SmoothingMode = SmoothingMode.None;
            bool enabled = Enabled;
            using (SolidBrush fill = new SolidBrush(wellColor))
            {
                g.FillRectangle(fill, 0, 0, w, h);
            }

            int arrowW = ArrowZoneWidth();
            string label = "";
            if (DropDownStyle != ComboBoxStyle.DropDownList)
            {
                if (print) { label = Text != null ? Text : ""; }
            }
            else
            {
                object picked = SelectedItem;
                label = picked != null ? GetItemText(picked) : "";
            }
            if (label.Length > 0)
            {
                Rectangle labelRect = new Rectangle(Dpi.Px(6), 0,
                    Math.Max(1, w - arrowW - Dpi.Px(8)), h);
                TextRenderer.DrawText(g, label, Font, labelRect,
                    enabled ? textColor : subColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            }

            // 箭头：热区宽度与原生按钮一致（点击不受影响），悬停/展开高亮，
            // 禁用态与文字一并转次级色。
            bool hot = enabled && (arrowHot || DroppedDown);
            if (hot)
            {
                using (SolidBrush zone = new SolidBrush(hoverColor))
                {
                    g.FillRectangle(zone, w - arrowW, 0, arrowW, h);
                }
            }
            int cx = w - arrowW / 2;
            int cy = h / 2;
            int halfW = Math.Max(3, Dpi.Px(4));
            int halfH = Math.Max(2, Dpi.Px(3));
            using (SolidBrush arrow = new SolidBrush(hot ? accentColor : subColor))
            {
                g.FillPolygon(arrow, new Point[]
                {
                    new Point(cx - halfW, cy - halfH),
                    new Point(cx + halfW, cy - halfH),
                    new Point(cx, cy + halfH)
                });
            }

            // 1px 单边线（聚焦转主题强调色）
            int bw = Math.Max(1, Dpi.Px(1));
            using (SolidBrush edge = new SolidBrush(Focused ? accentColor : lineColor))
            {
                g.FillRectangle(edge, 0, 0, w, bw);
                g.FillRectangle(edge, 0, h - bw, w, bw);
                g.FillRectangle(edge, 0, 0, bw, h);
                g.FillRectangle(edge, w - bw, 0, bw, h);
            }
        }

        // 原生箭头按钮热区宽度（与系统滚动条同口径）：自绘箭头与其对齐，
        // 保证视觉箭头与点击热区一致。
        private static int ArrowZoneWidth()
        {
            int w = SystemInformation.VerticalScrollBarWidth;
            return w >= 8 ? w : 17;
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); arrowHot = false; Invalidate(); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool hot = Enabled && e != null && e.X >= Width - ArrowZoneWidth();
            if (hot != arrowHot)
            {
                arrowHot = hot;
                Invalidate();
            }
        }

        protected override void OnDropDown(EventArgs e) { base.OnDropDown(e); Invalidate(); }
        protected override void OnDropDownClosed(EventArgs e) { base.OnDropDownClosed(e); Invalidate(); }
        protected override void OnSelectedIndexChanged(EventArgs e) { base.OnSelectedIndexChanged(e); Invalidate(); }
    }

    private static class Dpi
    {
        private static double factor;

        public static double Factor
        {
            get
            {
                if (factor <= 0.0)
                {
                    double dpi = 96.0;
                    try
                    {
                        using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                        {
                            if (g.DpiX > 0f) { dpi = g.DpiX; }
                        }
                    }
                    catch { dpi = 96.0; }
                    factor = dpi / 96.0;
                    if (factor < 0.75) { factor = 0.75; }
                    if (factor > 3.0) { factor = 3.0; }
                }
                return factor;
            }
        }

        public static int Px(int logical)
        {
            return (int)Math.Round(logical * Factor, MidpointRounding.AwayFromZero);
        }
    }

    private sealed class Slot
    {
        public string Title;
        public bool Closable;
        public string CurrentId;
        public string ComboUrl;
        public Panel Card;
        public Label Badge;
        public ComboBox Combo;
        public TextBox Key;
        public TextBox Url;
        public ComboBox Model;
    }
}
