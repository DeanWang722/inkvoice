// 墨流听写 · Windows 通用设置模型选择器 v5（UniversalDialog partial）
// --------------------------------------------------------------
// 保留全部原有防串、防抖、取消语义及无系统联想防卡死修复，并新增：
//   * 刷新按钮宽 100 x 高 30 逻辑像素（ThemedButton 自绘，彻底零裁剪）；
//   * 会话级模型缓存 sessionModelCache（按 id|url|isChat 共享本会话已拉取
//     结果；如备用听写已拉出百炼列表，主听写切到百炼即同步共享候选且
//     不偷发 HTTP 请求）；
//   * 官方百炼主听写默认种子同时包含 qwen3-asr-flash 与 Live 专用
//     qwen-audio-3.1-asr-flash-message，方便一键选用 Live；
//   * SyncModelPickerAfterSwap 供「⇄ 主备互换」刷新两侧状态。

using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;

public sealed partial class UniversalDialog
{
    private const int ModelDebounceMs = 700;
    private const int ModelComboW = 332;
    private const string ModelSafetyHint =
        "仅查询当前服务地址；列表仅为建议，不保证当前密钥均可调用，可手填任意模型名。";

    private readonly List<ModelWire> modelWires = new List<ModelWire>();
    private readonly Dictionary<string, string[]> sessionModelCache =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
    private ToolTip modelTips;

    private static string ModelCacheKey(string id, string url, bool isChat)
    {
        return (id ?? "") + "|" + (url ?? "").Trim().TrimEnd('/') + "|" + (isChat ? "chat" : "asr");
    }

    private void SyncModelPickerAfterSwap(Slot slot)
    {
        for (int i = 0; i < modelWires.Count; i++)
        {
            if (modelWires[i].slot == slot)
            {
                ModelWire wire = modelWires[i];
                ResetModelSuggestions(wire);
                UpdateModelFixedState(wire);
                return;
            }
        }
    }

    private void WireModels(Slot slot)
    {
        if (slot == null || slot.Combo == null || slot.Key == null
            || slot.Url == null || slot.Model == null)
        {
            return;
        }
        for (int i = 0; i < modelWires.Count; i++)
        {
            if (modelWires[i].slot == slot) { return; }
        }

        ModelWire wire = new ModelWire();
        wire.slot = slot;

        ComboBox combo = slot.Model;
        combo.DropDownStyle = ComboBoxStyle.DropDown;
        combo.IntegralHeight = false;
        combo.MaxDropDownItems = 10;
        combo.MaxLength = 512;
        combo.Width = Dpi.Px(ModelComboW);
        combo.DropDownWidth = Math.Max(combo.Width, Dpi.Px(430));

        // 卡片内唯一 Button（兼容 tests/Picker.cs FindRefreshButton 契约），
        // 固定 100x30 逻辑像素并经 ThemedButton 自绘居中，彻底零裁剪。
        Button refresh = MakeButton("查模型", false);
        int refreshH = Dpi.Px(30);
        int refreshTop = combo.Top + (combo.Height - refreshH) / 2;
        int refreshX = combo.Right + Dpi.Px(8);
        int refreshW = Dpi.Px(100);
        Control parent = combo.Parent;
        if (parent != null && refreshX + refreshW > parent.ClientSize.Width - Dpi.Px(16))
        {
            refreshW = Math.Max(Dpi.Px(80), parent.ClientSize.Width - Dpi.Px(16) - refreshX);
        }
        refresh.SetBounds(refreshX, refreshTop, refreshW, refreshH);
        refresh.TabIndex = combo.TabIndex;
        if (parent != null) { parent.Controls.Add(refresh); }
        wire.refresh = refresh;

        if (modelTips == null) { modelTips = new ToolTip(); }
        try
        {
            modelTips.SetToolTip(refresh, ModelSafetyHint);
            modelTips.SetToolTip(combo, ModelSafetyHint);
        }
        catch { }

        UpdateModelFixedState(wire);
        SeedModelSuggestions(wire);

        slot.Combo.SelectedIndexChanged += delegate(object sender, EventArgs e)
        {
            if (syncing || IsDisposed) { return; }
            ResetModelSuggestions(wire);
            UpdateModelFixedState(wire);
        };
        slot.Url.TextChanged += delegate(object sender, EventArgs e)
        {
            if (syncing || IsDisposed) { return; }
            ResetModelSuggestions(wire);
        };
        slot.Key.TextChanged += delegate(object sender, EventArgs e)
        {
            if (syncing || IsDisposed) { return; }
            SeedModelSuggestions(wire);
            if (Visible && ModelFetchReady(slot))
            {
                RestartModelDebounce(wire);
            }
            else
            {
                wire.CancelFetch();
                wire.StopDebounce();
            }
            UpdateModelButton(wire);
        };
        combo.DropDown += delegate(object sender, EventArgs e)
        {
            if (syncing || IsDisposed || !Visible) { return; }
            wire.StopDebounce();
            if (wire.fetch != null || !ModelFetchReady(slot)) { return; }
            if (!wire.fetchFailed && wire.lastCount >= 0) { return; }
            FetchModelList(wire);
        };
        refresh.Click += delegate(object sender, EventArgs e)
        {
            if (syncing || IsDisposed || !Visible) { return; }
            wire.StopDebounce();
            if (wire.fetch != null || !ModelFetchReady(slot)) { return; }
            FetchModelList(wire);
        };
        Disposed += delegate(object sender, EventArgs e)
        {
            wire.Shutdown();
            if (modelTips != null)
            {
                try { modelTips.Dispose(); } catch { }
                modelTips = null;
            }
        };

        modelWires.Add(wire);
    }

    private string ModelLockText(Slot slot)
    {
        string id = SlotId(slot);
        if (id == null) { return "已关闭"; }
        if (id == "deepseek" && slot != slotEditor) { return "固定模型"; }
        return null;
    }

    private void UpdateModelFixedState(ModelWire wire)
    {
        string lockText = ModelLockText(wire.slot);
        if (wire.refresh != null) { wire.refresh.Enabled = lockText == null; }
        ComboBox combo = wire.slot.Model;
        if (combo != null) { combo.Enabled = lockText == null; }
        UpdateModelButton(wire);
    }

    private bool ModelFetchReady(Slot slot)
    {
        string id = SlotId(slot);
        if (id == null) { return false; }
        if (id == "deepseek" && slot != slotEditor) { return false; }
        return slot.Key.Text.Trim().Length > 0
            && slot.Url.Text.Trim().Length > 0;
    }

    private void RestartModelDebounce(ModelWire wire)
    {
        wire.CancelFetch();
        if (wire.debounce == null)
        {
            wire.debounce = new System.Windows.Forms.Timer();
            wire.debounce.Interval = ModelDebounceMs;
            wire.debounce.Tick += delegate(object sender, EventArgs e)
            {
                wire.StopDebounce();
                FetchModelList(wire);
            };
        }
        else
        {
            wire.debounce.Stop();
        }
        wire.debounce.Start();
    }

    private void ResetModelSuggestions(ModelWire wire)
    {
        wire.CancelFetch();
        wire.StopDebounce();
        SeedModelSuggestions(wire);
    }

    private void SeedModelSuggestions(ModelWire wire)
    {
        wire.fetchFailed = false;
        wire.lastCount = -1;
        ComboBox combo = wire.slot.Model;
        if (combo == null) { UpdateModelButton(wire); return; }

        string keep = combo.Text;
        string current = keep.Trim();
        string id = SlotId(wire.slot);
        string url = wire.slot.Url.Text != null ? wire.slot.Url.Text.Trim() : "";
        bool isChat = wire.slot == slotEditor;

        // 优先使用同会话内同 (id, url, isChat) 已拉取成功的候选列表
        // （如备用听写已拉出百炼模型，主听写切到百炼即直接共享，零额外请求）。
        string keyText = wire.slot.Key.Text != null ? wire.slot.Key.Text.Trim() : "";
        string[] cached = null;
        if (id != null && url.Length > 0 && keyText.Length > 0)
        {
            sessionModelCache.TryGetValue(ModelCacheKey(id, url, isChat), out cached);
        }

        List<string> seeds = new List<string>();
        if (cached != null && cached.Length > 0)
        {
            for (int i = 0; i < cached.Length; i++)
            {
                if (!seeds.Contains(cached[i])) { seeds.Add(cached[i]); }
            }
            if (wire.slot == slotMain && id == "bailian" && !seeds.Contains(BailianLiveModel))
            {
                Channel cand = new Channel(id, null, url, null);
                if (Capability.SupportsLive(cand)) { seeds.Add(BailianLiveModel); }
            }
        }
        else
        {
            string def = id != null
                ? (isChat ? Prefs.DefaultChatModel(id) : Prefs.DefaultModel(id))
                : null;
            if (current.Length > 0) { seeds.Add(current); }
            if (def != null && def.Length > 0 && !seeds.Contains(def))
            {
                seeds.Add(def);
            }
            if (wire.slot == slotMain && id == "bailian" && !seeds.Contains(BailianLiveModel))
            {
                Channel cand = new Channel(id, null, url, null);
                if (Capability.SupportsLive(cand)) { seeds.Add(BailianLiveModel); }
            }
        }

        syncing = true;
        try
        {
            combo.Items.Clear();
            if (seeds.Count > 0) { combo.Items.AddRange(seeds.ToArray()); }
            if (combo.Text != keep) { combo.Text = keep; }
        }
        finally
        {
            syncing = false;
        }
        UpdateModelButton(wire);
    }

    private void ClearModelItems(ModelWire wire)
    {
        wire.lastCount = 0;
        ComboBox combo = wire.slot.Model;
        if (combo != null)
        {
            string keep = combo.Text;
            syncing = true;
            try
            {
                combo.Items.Clear();
                if (combo.Text != keep) { combo.Text = keep; }
            }
            finally
            {
                syncing = false;
            }
        }
        UpdateModelButton(wire);
    }

    private async void FetchModelList(ModelWire wire)
    {
        if (IsDisposed || !Visible) { return; }
        Slot slot = wire.slot;
        string id = SlotId(slot);
        string key = slot.Key.Text.Trim();
        string url = slot.Url.Text.Trim();
        if (id == null || key.Length == 0 || url.Length == 0) { return; }

        wire.CancelFetch();
        string manual = slot.Model.Text.Trim();
        bool isChat = slot == slotEditor;
        Channel snapshot = new Channel(id, key, url, manual);
        CancellationTokenSource cts = new CancellationTokenSource();
        wire.fetch = cts;
        wire.fetchFailed = false;
        UpdateModelButton(wire);

        string[] models = null;
        try
        {
            models = await ModelProbe.Fetch(snapshot, isChat, cts.Token);
        }
        catch (Exception)
        {
            models = null;
        }
        QueueModelLanding(wire, cts, id, url, isChat, models);
    }

    private void QueueModelLanding(ModelWire wire,
        CancellationTokenSource cts, string id, string url, bool isChat, string[] models)
    {
        if (cts == null) { return; }
        try
        {
            BeginInvoke((MethodInvoker)delegate
            {
                LandModelResult(wire, cts, id, url, isChat, models);
            });
        }
        catch (Exception)
        {
            try { cts.Dispose(); } catch { }
        }
    }

    private void LandModelResult(ModelWire wire,
        CancellationTokenSource cts, string id, string url, bool isChat, string[] models)
    {
        bool stale = cts.IsCancellationRequested || IsDisposed
            || wire.fetch != cts;
        if (wire.fetch == cts) { wire.fetch = null; }
        try { cts.Dispose(); } catch { }
        if (stale) { return; }
        if (models == null)
        {
            wire.fetchFailed = true;
            UpdateModelButton(wire);
            return;
        }
        if (models.Length == 0)
        {
            ClearModelItems(wire);
            return;
        }
        sessionModelCache[ModelCacheKey(id, url, isChat)] = models;
        ApplyModelList(wire, models);
    }

    private void ApplyModelList(ModelWire wire, string[] models)
    {
        if (models == null || models.Length == 0) { return; }
        ComboBox combo = wire.slot.Model;
        if (combo == null) { return; }
        List<string> candidates = new List<string>();
        for (int i = 0; i < models.Length; i++)
        {
            string name = models[i];
            if (name == null || name.Length == 0) { continue; }
            if (!candidates.Contains(name)) { candidates.Add(name); }
        }
        string keep = combo.Text;
        syncing = true;
        try
        {
            combo.Items.Clear();
            if (candidates.Count > 0)
            {
                combo.Items.AddRange(candidates.ToArray());
            }
            if (combo.Text != keep) { combo.Text = keep; }
        }
        finally
        {
            syncing = false;
        }
        wire.lastCount = candidates.Count;
        UpdateModelButton(wire);
    }

    private void UpdateModelButton(ModelWire wire)
    {
        if (wire.refresh == null) { return; }
        string lockText = ModelLockText(wire.slot);
        if (lockText != null)
        {
            wire.refresh.Text = lockText;
            return;
        }
        if (wire.fetch != null)
        {
            wire.refresh.Text = "查询中…";
            return;
        }
        if (wire.fetchFailed)
        {
            wire.refresh.Text = "重试";
            return;
        }
        if (wire.lastCount < 0)
        {
            wire.refresh.Text = "查模型";
            return;
        }
        wire.refresh.Text = wire.lastCount > 0
            ? "刷新(" + wire.lastCount + ")" : "无候选";
    }

    private sealed class ModelWire
    {
        public Slot slot;
        public Button refresh;
        public System.Windows.Forms.Timer debounce;
        public CancellationTokenSource fetch;
        public int lastCount = -1;
        public bool fetchFailed;

        public void StopDebounce()
        {
            if (debounce != null) { debounce.Stop(); }
        }

        public void CancelFetch()
        {
            CancellationTokenSource cts = fetch;
            if (cts != null)
            {
                fetch = null;
                try { cts.Cancel(); } catch { }
            }
        }

        public void Shutdown()
        {
            StopDebounce();
            if (debounce != null)
            {
                try { debounce.Dispose(); } catch { }
                debounce = null;
            }
            CancelFetch();
        }
    }
}
