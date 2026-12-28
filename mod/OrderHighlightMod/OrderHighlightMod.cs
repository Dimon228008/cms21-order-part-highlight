using System;
using System.Collections.Generic;
using System.IO;
using MelonLoader;
using UnhollowerBaseLib;
using UnityEngine;
using CMS.UI.Logic.CarInfo;
using CMS.UI.Logic.Tabs.CarInfo;

[assembly: MelonInfo(typeof(CMS21OrderHighlight.OrderHighlightMod), "CMS21 Order Part Highlight", "1.2.8", "Elya")]
[assembly: MelonGame("Red Dot Games", "Car Mechanic Simulator 2021")]

namespace CMS21OrderHighlight
{
    public class OrderHighlightMod : MelonMod
    {
        private const string Version = "1.2.8";

        private static MelonPreferences_Entry<bool> _enabled;
        private static MelonPreferences_Entry<string> _highlightColorHex;
        private static MelonPreferences_Entry<float> _refreshInterval;
        private static MelonPreferences_Entry<bool> _verboseLogging;
        private static MelonPreferences_Entry<bool> _onlyMarkedParts;
        private static MelonPreferences_Entry<bool> _showMarkAllButton;

        private readonly Dictionary<int, PartScript> _highlighted = new Dictionary<int, PartScript>();
        private readonly Dictionary<int, PartScript> _wantedParts = new Dictionary<int, PartScript>();

        private DateTime _nextRefresh = DateTime.MinValue;
        private DateTime _lastErrorLogUtc = DateTime.MinValue;
        private long _lastHighlightState = -1;
        private int _lastLoggedPartCount = -1;
        private string _lastDiagSignature = "";
        private string _lastMatchLog = "";
        private string _lastStandDoneLog = "";
        private CarLoader _lastCarLoader;
        private GUIStyle _smallButtonStyle;
        private Texture2D _btnNormalTex;
        private Texture2D _btnHoverTex;
        private Texture2D _btnActiveTex;
        private int _markAllModeJobId;
        private int _unmarkAllModeJobId;
        private readonly HashSet<string> _starHandledThisAction = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private EngineStandLogic _cachedStand;
        private OrderGenerator _cachedOg;
        private OrderTab _cachedOrderTab;
        private DateTime _nextWorldRefsUtc = DateTime.MinValue;
        private IntPtr _cachedEnginePtr = IntPtr.Zero;
        private Il2CppArrayBase<PartScript> _cachedEngineParts;
        private DateTime _nextEnginePartsUtc = DateTime.MinValue;
        private readonly Dictionary<int, PartInfoCache> _partInfoCache = new Dictionary<int, PartInfoCache>();
        private IntPtr _cachedCarCachePtr = IntPtr.Zero;
        private readonly Dictionary<string, PartScript> _carByKey = new Dictionary<string, PartScript>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, PartScript> _carByName = new Dictionary<string, PartScript>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, bool> _fixedAppliedCache = new Dictionary<int, bool>();
        private string _fixedAppliedPageKey = "";
        private float _nextGuiTabLookup;
        private OrderTab _guiTab;
        private bool _guiTabVisible;

        private readonly Dictionary<int, MountObject> _highlightedMounts = new Dictionary<int, MountObject>();
        private readonly Dictionary<int, MountObject> _wantedMounts = new Dictionary<int, MountObject>();
        private string _lastMountSampleLog = "";
        private readonly Dictionary<int, HashSet<string>> _starredByJob = new Dictionary<int, HashSet<string>>();
        private string _lastStarCacheLog = "";

        private sealed class CandidateData
        {
            public Job Job;
            public HashSet<string> All;
            public HashSet<string> Active;
            public bool Match;
            public int StandMatched;
            public int StandRepaired;
            public int StandDone;
            public List<string> StandSamples;
        }

        private sealed class PartInfoCache
        {
            public IntPtr Pointer;
            public string Key;
            public string Path;
            public string GoName;
            public string Id;
            public string IdTuned;
            public string TunedId;
            public CMS.Highlighter Ho;
        }

        public override void OnInitializeMelon()
        {
            var category = MelonPreferences.CreateCategory("OrderHighlight", "CMS21 Order Part Highlight");
            category.SetFilePath(Path.Combine(MelonUtils.UserDataDirectory, "OrderHighlight.cfg"), autoload: true, printmsg: false);
            _enabled = category.CreateEntry("Enabled", true, description: "Highlight order parts while the engine is on the engine stand.");
            _highlightColorHex = category.CreateEntry("HighlightColor", "#00FFFF", description: "Highlight color in hex (#RRGGBB).");
            if (string.Equals((_highlightColorHex.Value ?? "").Trim(), "#FFD24A", StringComparison.OrdinalIgnoreCase))
                _highlightColorHex.Value = "#00FFFF";
            _refreshInterval = category.CreateEntry("RefreshInterval", 0.25f, description: "How often (seconds) to refresh highlights.");
            _onlyMarkedParts = category.CreateEntry("OnlyMarkedParts", true, description: "Highlight only parts marked with a star in the order screen.");
            _showMarkAllButton = category.CreateEntry("ShowMarkAllButton", true, description: "Show the mark/unmark all buttons on the order screen.");
            _verboseLogging = category.CreateEntry("VerboseLogging", false, description: "Write extra diagnostics to the MelonLoader log.");
            category.SaveToFile(false);

            MelonLogger.Msg("CMS21 Order Part Highlight v" + Version + " loaded");
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            _highlighted.Clear();
            _wantedParts.Clear();
            _nextRefresh = DateTime.MinValue;
            _lastHighlightState = -1;
            _lastLoggedPartCount = -1;
            _lastDiagSignature = "";
            _lastMatchLog = "";
            _lastStandDoneLog = "";
            _lastCarLoader = null;
            _smallButtonStyle = null;
            _markAllModeJobId = 0;
            _unmarkAllModeJobId = 0;
            _starHandledThisAction.Clear();
            _cachedStand = null;
            _cachedOg = null;
            _cachedOrderTab = null;
            _nextWorldRefsUtc = DateTime.MinValue;
            _cachedEnginePtr = IntPtr.Zero;
            _cachedEngineParts = null;
            _nextEnginePartsUtc = DateTime.MinValue;
            _partInfoCache.Clear();
            _cachedCarCachePtr = IntPtr.Zero;
            _carByKey.Clear();
            _carByName.Clear();
            _fixedAppliedCache.Clear();
            _fixedAppliedPageKey = "";
            _nextGuiTabLookup = 0f;
            _guiTab = null;
            _guiTabVisible = false;
            _highlightedMounts.Clear();
            _wantedMounts.Clear();
            _lastMountSampleLog = "";
            _starredByJob.Clear();
            _lastStarCacheLog = "";
        }

        public override void OnUpdate()
        {
            if (_enabled == null || !_enabled.Value)
            {
                ClearHighlights();
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (now < _nextRefresh)
                return;

            float interval = _refreshInterval != null ? _refreshInterval.Value : 0.25f;
            if (interval < 0.05f)
                interval = 0.05f;
            _nextRefresh = now.AddSeconds(interval);

            try
            {
                Refresh();
            }
            catch (Exception e)
            {
                if ((DateTime.UtcNow - _lastErrorLogUtc).TotalSeconds >= 2.0)
                {
                    _lastErrorLogUtc = DateTime.UtcNow;
                    MelonLogger.Error("Highlight refresh failed: " + e.Message);
                }
            }

            try
            {
                ApplyStarModes();
            }
            catch (Exception e)
            {
                if ((DateTime.UtcNow - _lastErrorLogUtc).TotalSeconds >= 2.0)
                {
                    _lastErrorLogUtc = DateTime.UtcNow;
                    MelonLogger.Error("Star mode failed: " + e.Message);
                }
            }
        }

        public override void OnGUI()
        {
            if (_showMarkAllButton == null || !_showMarkAllButton.Value) return;

            RefreshGuiTabCache();
            if (!_guiTabVisible) return;
            OrderTab tab = _guiTab;

            Job job = null;
            try { job = tab.job; } catch { }
            if (!IsAlive(job)) return;

            try
            {
                EnsureSmallButtonStyle();

                float scale = Screen.height / 1080f;
                if (scale < 0.75f) scale = 0.75f;

                int fs = (int)(14f * scale);
                if (fs < 11) fs = 11;
                _smallButtonStyle.fontSize = fs;

                float bw = 170f * scale;
                float bh = 26f * scale;
                float gap = 10f * scale;
                float total = bw * 2f + gap;
                float x = (Screen.width - total) * 0.5f;
                float y = Screen.height - 108f * scale;
                Rect rMark = new Rect(x, y, bw, bh);
                Rect rUnmark = new Rect(x + bw + gap, y, bw, bh);

                Color oldBg = GUI.backgroundColor;
                GUI.backgroundColor = Color.white;
                bool markClicked = GUI.Button(rMark, "ОТМЕТИТЬ ВСЕ", _smallButtonStyle);
                bool unmarkClicked = GUI.Button(rUnmark, "СНЯТЬ ВСЕ", _smallButtonStyle);
                GUI.backgroundColor = oldBg;

                if (markClicked)
                {
                    try { MarkAllParts(tab); }
                    catch (Exception e) { MelonLogger.Error("Mark all failed: " + e.GetType().Name + ": " + e.Message); }
                }
                else if (unmarkClicked)
                {
                    try { UnmarkAllParts(tab); }
                    catch (Exception e) { MelonLogger.Error("Unmark all failed: " + e.GetType().Name + ": " + e.Message); }
                }
            }
            catch (Exception e)
            {
                if ((DateTime.UtcNow - _lastErrorLogUtc).TotalSeconds >= 2.0)
                {
                    _lastErrorLogUtc = DateTime.UtcNow;
                    MelonLogger.Error("OnGUI failed: " + e.Message);
                }
            }
        }

        private void RefreshGuiTabCache()
        {
            float now = Time.unscaledTime;
            if (now < _nextGuiTabLookup) return;
            _nextGuiTabLookup = now + 0.25f;
            OrderTab tab = null;
            try { tab = UnityEngine.Object.FindObjectOfType<OrderTab>(); } catch { }
            _guiTab = tab;
            _guiTabVisible = IsAlive(tab) && IsOrderTabVisible(tab);
        }

        private void EnsureSmallButtonStyle()
        {
            if (_btnNormalTex == null)
                _btnNormalTex = MakeRoundedButtonTexture(new Color(0.396f, 0.400f, 0.396f, 0.92f), new Color(0.784f, 0.784f, 0.784f, 0.95f));
            if (_btnHoverTex == null)
                _btnHoverTex = MakeRoundedButtonTexture(new Color(0.463f, 0.467f, 0.463f, 0.96f), new Color(0.878f, 0.878f, 0.878f, 1f));
            if (_btnActiveTex == null)
                _btnActiveTex = MakeRoundedButtonTexture(new Color(0.518f, 0.522f, 0.518f, 1f), new Color(1f, 1f, 1f, 1f));

            if (_smallButtonStyle == null)
            {
                _smallButtonStyle = new GUIStyle(GUI.skin.button);
                try { var b = _smallButtonStyle.border; if (b != null) { b.left = 10; b.right = 10; b.top = 10; b.bottom = 10; } } catch { }
                try { var p = _smallButtonStyle.padding; if (p != null) { p.left = 6; p.right = 6; p.top = 2; p.bottom = 2; } } catch { }
                try { var m = _smallButtonStyle.margin; if (m != null) { m.left = 0; m.right = 0; m.top = 0; m.bottom = 0; } } catch { }
                _smallButtonStyle.alignment = TextAnchor.MiddleCenter;
                _smallButtonStyle.fontStyle = FontStyle.Normal;
                _smallButtonStyle.wordWrap = false;
                _smallButtonStyle.richText = false;

                _smallButtonStyle.normal.background = _btnNormalTex;
                _smallButtonStyle.hover.background = _btnHoverTex;
                _smallButtonStyle.active.background = _btnActiveTex;
                _smallButtonStyle.focused.background = _btnNormalTex;
                _smallButtonStyle.onNormal.background = _btnNormalTex;
                _smallButtonStyle.onHover.background = _btnHoverTex;
                _smallButtonStyle.onActive.background = _btnActiveTex;
                _smallButtonStyle.onFocused.background = _btnNormalTex;

                Color text = new Color(0.86f, 0.86f, 0.86f, 1f);
                _smallButtonStyle.normal.textColor = text;
                _smallButtonStyle.focused.textColor = text;
                _smallButtonStyle.onNormal.textColor = text;
                _smallButtonStyle.onFocused.textColor = text;
                _smallButtonStyle.hover.textColor = Color.white;
                _smallButtonStyle.active.textColor = Color.white;
                _smallButtonStyle.onHover.textColor = Color.white;
                _smallButtonStyle.onActive.textColor = Color.white;
            }
        }

        private static Texture2D MakeRoundedButtonTexture(Color fill, Color border)
        {
            const int w = 64;
            const int h = 32;
            const float radius = 7f;
            const float thickness = 2f;

            Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            try { tex.filterMode = FilterMode.Bilinear; } catch { }
            try { tex.wrapMode = TextureWrapMode.Clamp; } catch { }
            try { tex.hideFlags = HideFlags.HideAndDontSave; } catch { }

            Color clear = new Color(0f, 0f, 0f, 0f);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    Color c = clear;
                    float px = x + 0.5f;
                    float py = y + 0.5f;
                    float dOuter = RoundedBoxSdf(px, py, w, h, radius);
                    if (dOuter <= 0.5f)
                    {
                        float dInner = RoundedBoxSdf(px - thickness, py - thickness, w - 2f * thickness, h - 2f * thickness, radius - thickness);
                        if (dInner <= -0.5f) c = fill;
                        else if (dInner <= 0.5f) c = Color.Lerp(fill, border, Mathf.Clamp01(dInner + 0.5f));
                        else c = border;
                        c.a *= Mathf.Clamp01(0.5f - dOuter);
                    }
                    tex.SetPixel(x, y, c);
                }
            }
            tex.Apply();
            return tex;
        }

        private static float RoundedBoxSdf(float px, float py, float w, float h, float radius)
        {
            float cx = w * 0.5f;
            float cy = h * 0.5f;
            float qx = Mathf.Abs(px - cx) - (cx - radius);
            float qy = Mathf.Abs(py - cy) - (cy - radius);
            float ax = Mathf.Max(qx, 0f);
            float ay = Mathf.Max(qy, 0f);
            return Mathf.Sqrt(ax * ax + ay * ay) + Mathf.Min(Mathf.Max(qx, qy), 0f) - radius;
        }

        private static bool IsOrderTabVisible(OrderTab tab)
        {
            try
            {
                if (tab.gameObject == null || !tab.gameObject.activeInHierarchy) return false;
                if (!tab.isActiveAndEnabled) return false;
                try
                {
                    CanvasGroup cg = tab.GetComponentInParent<CanvasGroup>();
                    if (IsAlive(cg) && cg.alpha < 0.05f) return false;
                }
                catch { }
                try
                {
                    Canvas canvas = tab.GetComponentInParent<Canvas>();
                    if (IsAlive(canvas) && !canvas.enabled) return false;
                }
                catch { }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void MarkAllParts(OrderTab tab)
        {
            Job job = null;
            CarLoader carLoader = null;
            try { job = tab.job; } catch { }
            try { carLoader = tab.carLoader; } catch { }
            if (!IsAlive(job)) return;
            if (IsAlive(carLoader)) _lastCarLoader = carLoader;

            var jobIds = CollectJobPartIds(job);
            if (jobIds.Count == 0) return;

            _markAllModeJobId = SafeJobId(job);
            _unmarkAllModeJobId = 0;
            _starHandledThisAction.Clear();
            _starredByJob[SafeJobId(job)] = new HashSet<string>(jobIds, StringComparer.OrdinalIgnoreCase);
            _lastStarCacheLog = "";

            int cacheMarked = 0;
            int sceneMarked = 0;

            try
            {
                if (IsAlive(carLoader))
                {
                    try { if (!carLoader.partScriptsCached) carLoader.CachePartScripts(); } catch { }
                    Il2CppReferenceArray<PartScript> cache = null;
                    try { cache = carLoader.partScriptCache; } catch { }
                    if (cache != null)
                    {
                        var sb2 = new Il2CppSystem.Text.StringBuilder();
                        for (int i = 0; i < cache.Length; i++)
                        {
                            PartScript p = cache[i];
                            if (!IsAlive(p)) continue;
                            string key = ExtractEngineKey(SafeGetGamePartPath(p, sb2));
                            if (!MatchesJob(jobIds, key)) continue;
                            try { p.markImportantPart = true; cacheMarked++; } catch { }
                        }
                    }
                }
            }
            catch { }

            try
            {
                var sceneParts = UnityEngine.Object.FindObjectsOfType<PartScript>();
                if (sceneParts != null)
                {
                    var sb3 = new Il2CppSystem.Text.StringBuilder();
                    for (int i = 0; i < sceneParts.Length; i++)
                    {
                        PartScript p = sceneParts[i];
                        if (!IsAlive(p)) continue;
                        string key = ExtractEngineKey(SafeGetGamePartPath(p, sb3));
                        if (!MatchesJob(jobIds, key)) continue;
                        try { p.markImportantPart = true; sceneMarked++; } catch { }
                    }
                }
            }
            catch { }

            ApplyStarModes();
            MelonLogger.Msg("Mark all pressed: jobParts=" + jobIds.Count + ", cache=" + cacheMarked + ", scene=" + sceneMarked);
        }

        private void UnmarkAllParts(OrderTab tab)
        {
            Job job = null;
            CarLoader carLoader = null;
            try { job = tab.job; } catch { }
            try { carLoader = tab.carLoader; } catch { }
            if (!IsAlive(job)) return;
            if (IsAlive(carLoader)) _lastCarLoader = carLoader;

            var jobIds = CollectJobPartIds(job);
            if (jobIds.Count == 0) return;

            _unmarkAllModeJobId = SafeJobId(job);
            _markAllModeJobId = 0;
            _starHandledThisAction.Clear();
            _starredByJob[SafeJobId(job)] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _lastStarCacheLog = "";

            int standCleared = 0;
            int cacheCleared = 0;
            int sceneCleared = 0;
            var sb = new Il2CppSystem.Text.StringBuilder();

            try
            {
                EngineStandLogic stand = UnityEngine.Object.FindObjectOfType<EngineStandLogic>();
                GameObject engineGo = null;
                try { if (IsAlive(stand)) engineGo = stand.engineGameObject; } catch { }
                if (IsAlive(engineGo))
                {
                    var arr = engineGo.GetComponentsInChildren<PartScript>(true);
                    if (arr != null)
                    {
                        for (int i = 0; i < arr.Length; i++)
                        {
                            PartScript p = arr[i];
                            if (!IsAlive(p)) continue;
                            string key = ExtractEngineKey(SafeGetGamePartPath(p, sb));
                            if (!MatchesJob(jobIds, key)) continue;
                            try { p.markImportantPart = false; standCleared++; } catch { }
                        }
                    }
                }
            }
            catch { }

            try
            {
                if (IsAlive(carLoader))
                {
                    try { if (!carLoader.partScriptsCached) carLoader.CachePartScripts(); } catch { }
                    Il2CppReferenceArray<PartScript> cache = null;
                    try { cache = carLoader.partScriptCache; } catch { }
                    if (cache != null)
                    {
                        var sb2 = new Il2CppSystem.Text.StringBuilder();
                        for (int i = 0; i < cache.Length; i++)
                        {
                            PartScript p = cache[i];
                            if (!IsAlive(p)) continue;
                            string key = ExtractEngineKey(SafeGetGamePartPath(p, sb2));
                            if (!MatchesJob(jobIds, key)) continue;
                            try { p.markImportantPart = false; cacheCleared++; } catch { }
                        }
                    }
                }
            }
            catch { }

            try
            {
                var sceneParts = UnityEngine.Object.FindObjectsOfType<PartScript>();
                if (sceneParts != null)
                {
                    var sb3 = new Il2CppSystem.Text.StringBuilder();
                    for (int i = 0; i < sceneParts.Length; i++)
                    {
                        PartScript p = sceneParts[i];
                        if (!IsAlive(p)) continue;
                        string key = ExtractEngineKey(SafeGetGamePartPath(p, sb3));
                        if (!MatchesJob(jobIds, key)) continue;
                        try { p.markImportantPart = false; sceneCleared++; } catch { }
                    }
                }
            }
            catch { }

            ApplyStarModes();
            MelonLogger.Msg("Unmark all pressed: jobParts=" + jobIds.Count + ", stand=" + standCleared + ", cache=" + cacheCleared + ", scene=" + sceneCleared);
        }

        private static HashSet<string> CollectJobPartIds(Job job)
        {
            var jobIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Il2CppReferenceArray<JobTask> tasks = null;
            try { tasks = job.jobTasks; } catch { }
            if (tasks == null) return jobIds;
            for (int ti = 0; ti < tasks.Length; ti++)
            {
                JobTask task = tasks[ti];
                if (!IsAlive(task)) continue;
                Il2CppSystem.Collections.Generic.List<JobPart> parts = null;
                try { parts = task.Parts; } catch { }
                if (parts == null) continue;
                for (int pi = 0; pi < parts.Count; pi++)
                {
                    string id = null;
                    try { id = CleanId(parts[pi].ID); } catch { }
                    if (!string.IsNullOrEmpty(id)) jobIds.Add(id);
                }
            }
            return jobIds;
        }

        private void ApplyStarModes()
        {
            if (_markAllModeJobId == 0 && _unmarkAllModeJobId == 0) return;

            OrderTab tab = _cachedOrderTab;
            if (!IsAlive(tab) || !IsOrderTabVisible(tab)) return;

            Job job = null;
            try { job = tab.job; } catch { }
            if (!IsAlive(job)) return;
            int jobId = SafeJobId(job);

            if (_markAllModeJobId != 0 && _markAllModeJobId != jobId) { _markAllModeJobId = 0; }
            if (_unmarkAllModeJobId != 0 && _unmarkAllModeJobId != jobId) { _unmarkAllModeJobId = 0; }
            if (_markAllModeJobId == 0 && _unmarkAllModeJobId == 0)
            {
                _starHandledThisAction.Clear();
                return;
            }

            OrderTabPageManager pm = null;
            try { pm = tab.orderTabPageManager; } catch { }
            if (!IsAlive(pm)) return;

            JobTask task = null;
            try { task = pm.currentJobTask; } catch { }
            if (!IsAlive(task)) return;

            Il2CppSystem.Collections.Generic.List<JobPart> parts = null;
            try { parts = task.Parts; } catch { }
            if (parts == null) return;

            int itemsPerPage = 0;
            int currentPage = 0;
            try { itemsPerPage = pm.ItemsPerPage; } catch { }
            try { currentPage = pm.currentPage; } catch { }
            if (itemsPerPage <= 0) return;

            var itemObjects = pm.itemObjects;
            if (itemObjects == null || itemObjects.Length == 0) return;

            int start = currentPage * itemsPerPage;
            if (start >= parts.Count) return;
            int count = itemObjects.Length;
            if (start + count > parts.Count) count = parts.Count - start;
            int pageCount = 0;
            try { pageCount = pm.currentPageItemsCount; } catch { }
            if (pageCount > 0 && count > pageCount) count = pageCount;

            for (int k = 0; k < count; k++)
            {
                PartListItem item = itemObjects[k];
                if (!IsAlive(item)) continue;

                JobPart jp = parts[start + k];
                string id = null;
                try { id = CleanId(jp.ID); } catch { }
                if (string.IsNullOrEmpty(id)) continue;

                // Apply the button action once per JobPart. After that, manual
                // star changes by the player are respected and never overwritten.
                if (_starHandledThisAction.Contains(id)) continue;

                PartListItem.StarState st;
                try { st = item.CurrentStarState; } catch { continue; }

                if (_markAllModeJobId != 0)
                {
                    if (st == PartListItem.StarState.Selected)
                    {
                        _starHandledThisAction.Add(id);
                        continue;
                    }
                    if (st == PartListItem.StarState.Disabled || st == PartListItem.StarState.Highlighted)
                    {
                        try { item.ToggleStar(); }
                        catch { try { item.currentStarState = PartListItem.StarState.Selected; item.SetStarColorBasedOnState(PartListItem.StarState.Selected); } catch { } }
                        _starHandledThisAction.Add(id);
                    }
                    else if (st == PartListItem.StarState.PermanentlyDisabled)
                    {
                        try { item.currentStarState = PartListItem.StarState.Selected; item.SetStarColorBasedOnState(PartListItem.StarState.Selected); } catch { }
                        _starHandledThisAction.Add(id);
                    }
                }
                else if (_unmarkAllModeJobId != 0)
                {
                    if (st == PartListItem.StarState.Selected)
                    {
                        try { item.ToggleStar(); } catch { }
                        try { item.currentStarState = PartListItem.StarState.Disabled; item.SetStarColorBasedOnState(PartListItem.StarState.Disabled); } catch { }
                        _starHandledThisAction.Add(id);
                    }
                    else if (st == PartListItem.StarState.Highlighted)
                    {
                        try { item.currentStarState = PartListItem.StarState.Disabled; item.SetStarColorBasedOnState(PartListItem.StarState.Disabled); } catch { }
                        _starHandledThisAction.Add(id);
                    }
                    else
                    {
                        _starHandledThisAction.Add(id);
                    }
                }
            }
        }

        private void Refresh()
        {
            _wantedParts.Clear();
            _wantedMounts.Clear();
            RefreshWorldRefs();

            EngineStandLogic stand = _cachedStand;
            if (!IsAlive(stand))
            {
                ResetEngineDiagnostics();
                ClearHighlights();
                return;
            }

            GameObject engineGo = null;
            try { engineGo = stand.engineGameObject; } catch { }
            if (!IsAlive(engineGo))
            {
                ResetEngineDiagnostics();
                ClearHighlights();
                return;
            }

            IntPtr enginePtr = IntPtr.Zero;
            try { enginePtr = engineGo.Pointer; } catch { }
            DateTime nowUtc = DateTime.UtcNow;
            Il2CppArrayBase<PartScript> arr = null;
            if (enginePtr != _cachedEnginePtr || _cachedEngineParts == null || nowUtc >= _nextEnginePartsUtc)
            {
                try
                {
                    arr = engineGo.GetComponentsInChildren<PartScript>(true);
                }
                catch
                {
                    ResetEngineDiagnostics();
                    ClearHighlights();
                    return;
                }
                if (enginePtr != _cachedEnginePtr) _partInfoCache.Clear();
                _cachedEnginePtr = enginePtr;
                _cachedEngineParts = arr;
                _nextEnginePartsUtc = nowUtc.AddSeconds(1.0);
            }
            else
            {
                arr = _cachedEngineParts;
            }
            if (arr == null || arr.Length == 0)
            {
                ResetEngineDiagnostics();
                ClearHighlights();
                return;
            }

            Vector3 engineWorldPos = Vector3.zero;
            try { engineWorldPos = engineGo.transform.position; } catch { }

            try
            {
                if (IsAlive(_cachedOrderTab) && IsOrderTabVisible(_cachedOrderTab))
                {
                    CarLoader cl = null;
                    try { cl = _cachedOrderTab.carLoader; } catch { }
                    if (IsAlive(cl)) _lastCarLoader = cl;
                }
            }
            catch { }

            var engineKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var enginePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var engineLoose = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var standByKey = new Dictionary<string, PartScript>(StringComparer.OrdinalIgnoreCase);
            var sb = new Il2CppSystem.Text.StringBuilder();
            int partCount = 0;
            int highlighterAlive = 0;
            int highlighterNull = 0;
            int highlighterInited = 0;
            var engineSample = new List<string>();

            for (int i = 0; i < arr.Length; i++)
            {
                PartScript p = arr[i];
                if (!IsAlive(p)) continue;
                partCount++;

                int iid = SafeInstanceId(p);
                PartInfoCache info = GetOrBuildPartInfo(p, iid, sb);
                if (info == null) continue;

                AddCleanId(engineKeys, info.Key);
                AddCleanId(enginePaths, info.Path);
                AddCleanId(enginePaths, info.Key);
                AddCleanId(engineLoose, info.GoName);
                AddCleanId(engineLoose, info.Id);
                AddCleanId(engineLoose, info.IdTuned);
                AddCleanId(engineLoose, info.TunedId);
                if (!string.IsNullOrEmpty(info.Key) && !standByKey.ContainsKey(info.Key))
                    standByKey[info.Key] = p;

                bool marked = false;
                try { marked = p.markImportantPart; } catch { }

                if (engineSample.Count < 12)
                    engineSample.Add("key=" + (info.Key ?? "null") + (marked ? "*" : ""));

                var ho = info.Ho;
                if (IsAlive(ho))
                {
                    highlighterAlive++;
                    try { if (ho.inited) highlighterInited++; } catch { }
                }
                else highlighterNull++;
            }
            if (partCount == 0)
            {
                ResetEngineDiagnostics();
                ClearHighlights();
                return;
            }

            OrderGenerator og = _cachedOg;
            if (!IsAlive(og))
            {
                ClearHighlights();
                return;
            }

            var jobsToCheck = new List<Job>();
            var seenJobIds = new HashSet<int>();

            var selectedJobs = og.selectedJobs;
            int selectedCount = 0;
            if (selectedJobs != null)
            {
                selectedCount = selectedJobs.Count;
                for (int ji = 0; ji < selectedJobs.Count; ji++)
                {
                    Job job = selectedJobs[ji];
                    if (!IsAlive(job)) continue;
                    int jid = SafeJobId(job);
                    if (jid == 0 || seenJobIds.Add(jid)) jobsToCheck.Add(job);
                }
            }

            var availableJobs = og.Jobs;
            int offeredCount = 0;
            if (availableJobs != null)
            {
                offeredCount = availableJobs.Count;
                for (int ji = 0; ji < availableJobs.Count; ji++)
                {
                    Job job = availableJobs[ji];
                    if (!IsAlive(job) || job.IsCompleted) continue;
                    bool selectedLike = false;
                    try { selectedLike = job.IsMission || job.carLoaderID != 0; } catch { }
                    if (!selectedLike) continue;
                    int jid = SafeJobId(job);
                    if (jid != 0 && !seenJobIds.Add(jid)) continue;
                    jobsToCheck.Add(job);
                }
            }

            string diagSig = BuildDiagSignature(partCount, selectedCount, offeredCount, jobsToCheck);
            if (diagSig != _lastDiagSignature)
            {
                _lastDiagSignature = diagSig;
                LogDiagnostics(engineSample, engineKeys.Count, enginePaths.Count, engineLoose.Count, highlighterAlive, highlighterInited, highlighterNull, selectedJobs, availableJobs, jobsToCheck, partCount, selectedCount, offeredCount);
            }

            if (partCount != _lastLoggedPartCount)
            {
                _lastLoggedPartCount = partCount;
                MelonLogger.Msg("Engine stand parts detected: " + partCount + "; selectedJobs=" + selectedCount + ", jobs=" + offeredCount + ", candidates=" + jobsToCheck.Count);
            }

            if (jobsToCheck.Count == 0)
            {
                ClearHighlights();
                return;
            }

            var candidates = new List<CandidateData>();
            for (int ji = 0; ji < jobsToCheck.Count; ji++)
            {
                Job job = jobsToCheck[ji];
                if (!IsAlive(job) || job.IsCompleted) continue;

                bool hasGlobalCond = false;
                float globalCond = 0f;
                try { globalCond = job.globalCondition; hasGlobalCond = true; } catch { }

                int standMatchedJob = 0;
                int standRepairedJob = 0;
                int standDoneJob = 0;
                var standSamplesJob = new List<string>();

                Il2CppReferenceArray<JobTask> tasks = null;
                try { tasks = job.jobTasks; } catch { }
                if (tasks == null) continue;

                var jobIdsAll = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var jobIdsActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int ti = 0; ti < tasks.Length; ti++)
                {
                    JobTask task = tasks[ti];
                    if (!IsAlive(task)) continue;
                    bool taskDone = false;
                    try { taskDone = task.Done; } catch { }
                    Il2CppSystem.Collections.Generic.List<JobPart> jparts = null;
                    try { jparts = task.Parts; } catch { }
                    if (jparts == null) continue;
                    for (int pi = 0; pi < jparts.Count; pi++)
                    {
                        JobPart jp = jparts[pi];
                        string id = null;
                        bool partDone = false;
                        try { id = CleanId(jp.ID); } catch { }
                        try { partDone = jp.Done; } catch { }
                        if (string.IsNullOrEmpty(id)) continue;

                        if (hasGlobalCond)
                        {
                            PartScript standPart = FindStandPart(standByKey, id);
                            if (IsAlive(standPart))
                            {
                                bool repaired = false;
                                float cond = 0f;
                                bool unmounted = false;
                                try { cond = standPart.Condition; } catch { }
                                try { unmounted = standPart.IsUnmounted; } catch { }
                                try { repaired = standPart.IsRepaired(globalCond); } catch { }
                                if (partDone != repaired)
                                {
                                    jp.Done = repaired;
                                    try { jparts[pi] = jp; } catch { }
                                }
                                partDone = repaired;
                                standMatchedJob++;
                                if (repaired) standRepairedJob++;
                                if (partDone) standDoneJob++;
                                if (standSamplesJob.Count < 12)
                                    standSamplesJob.Add(id + "|cond=" + cond.ToString("0.###") + "|unm=" + unmounted + "|rep=" + repaired + "|done=" + partDone);
                            }
                        }

                        jobIdsAll.Add(id);
                        if (!taskDone && !partDone) jobIdsActive.Add(id);
                    }
                }
                if (jobIdsAll.Count == 0) continue;

                var cd = new CandidateData();
                cd.Job = job;
                cd.All = jobIdsAll;
                cd.Active = jobIdsActive;
                cd.StandMatched = standMatchedJob;
                cd.StandRepaired = standRepairedJob;
                cd.StandDone = standDoneJob;
                cd.StandSamples = standSamplesJob;
                candidates.Add(cd);
            }

            // Phase 1: exact match of engine-relative key.
            for (int ci = 0; ci < candidates.Count; ci++)
            {
                CandidateData c = candidates[ci];
                foreach (string id in c.All)
                {
                    if (engineKeys.Contains(id)) { c.Match = true; break; }
                }
            }

            // Phase 2: suffix match.
            for (int ci = 0; ci < candidates.Count; ci++)
            {
                CandidateData c = candidates[ci];
                if (c.Match) continue;
                foreach (string id in c.All)
                {
                    if (SuffixMatch(engineKeys, id) || SuffixMatch(enginePaths, id)) { c.Match = true; break; }
                }
            }

            // Phase 3: loose fallback only if nothing matched.
            bool anyMatch = false;
            for (int ci = 0; ci < candidates.Count; ci++) if (candidates[ci].Match) { anyMatch = true; break; }
            if (!anyMatch)
            {
                for (int ci = 0; ci < candidates.Count; ci++)
                {
                    CandidateData c = candidates[ci];
                    foreach (string id in c.All)
                    {
                        if (engineLoose.Contains(id) || SuffixMatch(engineLoose, id)) { c.Match = true; break; }
                    }
                }
            }

            int matchingJobs = 0;
            var requiredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string matchSig = "";
            var matchLines = new List<string>();
            for (int ci = 0; ci < candidates.Count; ci++)
            {
                CandidateData c = candidates[ci];
                if (!c.Match) continue;
                matchingJobs++;
                foreach (string id in c.Active) requiredIds.Add(id);
                matchSig += SafeJobId(c.Job) + ":" + c.All.Count + ":" + c.Active.Count + ";";
                matchLines.Add("Matched active job " + SafeJobId(c.Job) + " (" + SafeJobCarFile(c.Job) + ") with " + c.All.Count + " parts, " + c.Active.Count + " active");
            }
            if (matchSig != _lastMatchLog)
            {
                _lastMatchLog = matchSig;
                for (int li = 0; li < matchLines.Count; li++) MelonLogger.Msg(matchLines[li]);
            }

            string standLogSig = "";
            var standLogLines = new List<string>();
            for (int ci = 0; ci < candidates.Count; ci++)
            {
                CandidateData c = candidates[ci];
                if (!c.Match || c.StandMatched == 0) continue;
                standLogSig += SafeJobId(c.Job) + ":" + c.StandMatched + ":" + c.StandRepaired + ":" + c.StandDone + ";";
                standLogLines.Add("[DIAG] standDone job=" + SafeJobId(c.Job) + " (" + SafeJobCarFile(c.Job) + ") matched=" + c.StandMatched + " repaired=" + c.StandRepaired + " done=" + c.StandDone + " sample=[" + string.Join("; ", (c.StandSamples ?? new List<string>()).ToArray()) + "]");
                SyncVisibleOrderCheckmarks(c.Job);
            }
            if (standLogSig != "" && standLogSig != _lastStandDoneLog)
            {
                _lastStandDoneLog = standLogSig;
                for (int li = 0; li < standLogLines.Count; li++) MelonLogger.Msg(standLogLines[li]);
            }

            int activePartCount = requiredIds.Count;
            int markedKeyCount = 0;
            int markedRequiredCount = activePartCount;

            if (_onlyMarkedParts != null && _onlyMarkedParts.Value)
            {
                bool orderVisible = false;
                int shownJobId = 0;
                try
                {
                    orderVisible = IsAlive(_cachedOrderTab) && IsOrderTabVisible(_cachedOrderTab);
                    if (orderVisible && IsAlive(_cachedOrderTab)) shownJobId = SafeJobId(_cachedOrderTab.job);
                }
                catch { }

                var matchedJobIds = new List<int>();
                for (int ci = 0; ci < candidates.Count; ci++)
                {
                    if (candidates[ci].Match) matchedJobIds.Add(SafeJobId(candidates[ci].Job));
                }

                var markedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (orderVisible)
                {
                    bool uiReadable = false;
                    if (IsAlive(_lastCarLoader))
                    {
                        RefreshCarCacheMap();
                        if (_carByKey.Count > 0 || _carByName.Count > 0) uiReadable = true;
                        foreach (string id in requiredIds)
                        {
                            PartScript cp = null;
                            if (!_carByKey.TryGetValue(id, out cp))
                            {
                                string last = LastSegment(id);
                                if (!string.IsNullOrEmpty(last)) _carByName.TryGetValue(last, out cp);
                            }
                            if (IsAlive(cp))
                            {
                                bool cm = false;
                                try { cm = cp.markImportantPart; } catch { }
                                if (cm) markedKeys.Add(id);
                            }
                        }
                    }
                    if (uiReadable && shownJobId != 0)
                    {
                        _starredByJob[shownJobId] = new HashSet<string>(markedKeys, StringComparer.OrdinalIgnoreCase);
                    }
                    string cacheLog = "ui:" + shownJobId + ":" + markedKeys.Count;
                    if (cacheLog != _lastStarCacheLog)
                    {
                        _lastStarCacheLog = cacheLog;
                        MelonLogger.Msg("[DIAG] star cache: source=UI, job=" + shownJobId + ", marked=" + markedKeys.Count);
                    }
                }
                else
                {
                    bool hasCached = false;
                    foreach (int jid in matchedJobIds)
                    {
                        if (jid == 0) continue;
                        HashSet<string> cached = null;
                        if (_starredByJob.TryGetValue(jid, out cached) && cached != null)
                        {
                            hasCached = true;
                            foreach (string id in cached) markedKeys.Add(id);
                        }
                    }
                    if (!hasCached && IsAlive(_lastCarLoader))
                    {
                        RefreshCarCacheMap();
                        foreach (string id in requiredIds)
                        {
                            PartScript cp = null;
                            if (!_carByKey.TryGetValue(id, out cp))
                            {
                                string last = LastSegment(id);
                                if (!string.IsNullOrEmpty(last)) _carByName.TryGetValue(last, out cp);
                            }
                            if (IsAlive(cp))
                            {
                                bool cm = false;
                                try { cm = cp.markImportantPart; } catch { }
                                if (cm) markedKeys.Add(id);
                            }
                        }
                    }
                    string cacheLog = "hidden:" + (hasCached ? "cached" : "fallback") + ":" + markedKeys.Count;
                    if (cacheLog != _lastStarCacheLog)
                    {
                        _lastStarCacheLog = cacheLog;
                        MelonLogger.Msg("[DIAG] star cache: source=" + (hasCached ? "cached" : "fallback") + ", marked=" + markedKeys.Count + ", orderVisible=False");
                    }
                }

                markedKeyCount = markedKeys.Count;
                var filtered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string id in requiredIds)
                {
                    if (markedKeys.Contains(id) || SuffixMatch(markedKeys, id))
                        filtered.Add(id);
                }
                requiredIds = filtered;
                markedRequiredCount = requiredIds.Count;
            }
            else
            {
                markedRequiredCount = requiredIds.Count;
            }

            int standMarkedCount = 0;
            SyncStandMarks(arr, sb, requiredIds, out standMarkedCount);

            if (matchingJobs == 0 || requiredIds.Count == 0)
            {
                ClearHighlights();
                LogState(matchingJobs, activePartCount, markedKeyCount, markedRequiredCount, 0, 0, 0, 0, standMarkedCount, null, partCount, 0, 0, 0);
                return;
            }

            int zeroInstance = 0;
            int unmountedWanted = 0;
            int inactiveWanted = 0;
            var mountSample = new List<string>();
            for (int i = 0; i < arr.Length; i++)
            {
                PartScript p = arr[i];
                if (!IsAlive(p)) continue;

                int iid = SafeInstanceId(p);
                PartInfoCache info = GetOrBuildPartInfo(p, iid, sb);
                if (info == null) continue;

                string key = info.Key;
                string goName = info.GoName;
                bool needed = false;
                if (!string.IsNullOrEmpty(key))
                {
                    if (requiredIds.Contains(key) || SuffixMatch(requiredIds, key)) needed = true;
                }
                else if (!string.IsNullOrEmpty(goName))
                {
                    if (requiredIds.Contains(goName) || SuffixMatch(requiredIds, goName)) needed = true;
                }
                if (!needed) continue;

                bool unmounted = false;
                try { unmounted = p.IsUnmounted; } catch { }
                if (unmounted)
                {
                    unmountedWanted++;
                    int mc = 0;
                    int mr = 0;
                    bool mhoOk = false;
                    string mpos = "";
                    try
                    {
                        var mounts = p.MountObjects;
                        if (mounts != null)
                        {
                            mc = mounts.Length;
                            for (int mi = 0; mi < mounts.Length; mi++)
                            {
                                MountObject mo = mounts[mi];
                                if (!IsAlive(mo)) continue;
                                int mid = SafeObjectInstanceId(mo);
                                if (mid != 0) _wantedMounts[mid] = mo;
                                if (!mhoOk) mhoOk = IsAlive(SafeGetMountHighlighter(mo));
                                try
                                {
                                    var rs = mo.renderers;
                                    if (rs != null && rs.Length > mr) mr = rs.Length;
                                }
                                catch { }
                                try
                                {
                                    Vector3 mp = mo.transform.position;
                                    if (mpos.Length == 0)
                                        mpos = " pos=" + mp.x.ToString("0.0") + "," + mp.y.ToString("0.0") + "," + mp.z.ToString("0.0");
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }
                    if (mc == 0)
                    {
                        try
                        {
                            Vector3 pp = p.transform.position;
                            float dist = Vector3.Distance(pp, engineWorldPos);
                            mpos = " pos=" + pp.x.ToString("0.0") + "," + pp.y.ToString("0.0") + "," + pp.z.ToString("0.0") + " dist=" + dist.ToString("0.0");
                        }
                        catch { }
                    }
                    if (mountSample.Count < 8)
                        mountSample.Add(key + "|mounts=" + mc + "|ho=" + (mhoOk ? 1 : 0) + "|rend=" + mr + mpos);
                    continue;
                }

                bool activeInHierarchy = true;
                try { activeInHierarchy = p.gameObject.activeInHierarchy; } catch { }
                if (!activeInHierarchy) inactiveWanted++;

                if (iid == 0)
                {
                    zeroInstance++;
                    try { iid = unchecked((int)p.Pointer.ToInt64()); } catch { iid = 0; }
                }
                if (iid == 0) continue;
                _wantedParts[iid] = p;
            }

            if (_highlighted.Count > 0)
            {
                var obsolete = new List<int>();
                foreach (KeyValuePair<int, PartScript> kv in _highlighted)
                {
                    if (!_wantedParts.ContainsKey(kv.Key)) obsolete.Add(kv.Key);
                }
                for (int i = 0; i < obsolete.Count; i++)
                {
                    PartScript oldPart;
                    if (_highlighted.TryGetValue(obsolete[i], out oldPart))
                        TurnOff(oldPart);
                    _highlighted.Remove(obsolete[i]);
                }
            }

            int onOk = 0;
            int onFail = 0;
            string firstError = null;
            foreach (KeyValuePair<int, PartScript> kv in _wantedParts)
            {
                bool wasHighlighted = _highlighted.ContainsKey(kv.Key);
                if (wasHighlighted)
                {
                    var hoExisting = SafeGetHighlighter(kv.Value);
                    if (IsAlive(hoExisting))
                    {
                        bool stillFlashing = false;
                        try { stillFlashing = hoExisting.enabled && hoExisting.IsEnabled && hoExisting.updateFlashing && !hoExisting.preventFlashing; } catch { }
                        if (stillFlashing)
                        {
                            onOk++;
                            continue;
                        }
                    }
                }

                string err;
                bool ok = TurnOn(kv.Value, out err);
                if (ok)
                {
                    _highlighted[kv.Key] = kv.Value;
                    onOk++;
                }
                else
                {
                    onFail++;
                    if (firstError == null) firstError = err;
                    if (wasHighlighted) _highlighted.Remove(kv.Key);
                }
            }

            if (_highlightedMounts.Count > 0)
            {
                var obsoleteMounts = new List<int>();
                foreach (KeyValuePair<int, MountObject> kv in _highlightedMounts)
                {
                    if (!_wantedMounts.ContainsKey(kv.Key)) obsoleteMounts.Add(kv.Key);
                }
                for (int i = 0; i < obsoleteMounts.Count; i++)
                {
                    MountObject oldMount;
                    if (_highlightedMounts.TryGetValue(obsoleteMounts[i], out oldMount))
                        TurnOffMount(oldMount);
                    _highlightedMounts.Remove(obsoleteMounts[i]);
                }
            }
            foreach (KeyValuePair<int, MountObject> kv in _wantedMounts)
            {
                CMS.Highlighter mho = SafeGetMountHighlighter(kv.Value);
                if (!IsAlive(mho)) continue;
                bool stillFlashing = false;
                try { stillFlashing = mho.enabled && mho.IsEnabled && mho.updateFlashing && !mho.preventFlashing; } catch { }
                if (!stillFlashing) TurnOnMount(kv.Value);
                _highlightedMounts[kv.Key] = kv.Value;
            }

            if (mountSample.Count > 0)
            {
                string msig = string.Join("|", mountSample.ToArray());
                if (msig != _lastMountSampleLog)
                {
                    _lastMountSampleLog = msig;
                    MelonLogger.Msg("[DIAG] unmounted mounts: " + msig);
                }
            }
            LogState(matchingJobs, activePartCount, markedKeyCount, markedRequiredCount, _wantedParts.Count, _highlighted.Count, onFail, zeroInstance, standMarkedCount, firstError, partCount, unmountedWanted, inactiveWanted, _wantedMounts.Count);
        }

        private void RefreshWorldRefs()
        {
            DateTime now = DateTime.UtcNow;
            if (now >= _nextWorldRefsUtc)
            {
                _nextWorldRefsUtc = now.AddSeconds(1.0);
                try { if (!IsAlive(_cachedStand)) _cachedStand = UnityEngine.Object.FindObjectOfType<EngineStandLogic>(); } catch { _cachedStand = null; }
                try { if (!IsAlive(_cachedOg)) _cachedOg = UnityEngine.Object.FindObjectOfType<OrderGenerator>(); } catch { _cachedOg = null; }
                try { if (!IsAlive(_cachedOrderTab)) _cachedOrderTab = UnityEngine.Object.FindObjectOfType<OrderTab>(); } catch { _cachedOrderTab = null; }
            }
            else if (!IsAlive(_cachedOrderTab))
            {
                try { _cachedOrderTab = UnityEngine.Object.FindObjectOfType<OrderTab>(); } catch { _cachedOrderTab = null; }
            }
        }

        private PartInfoCache GetOrBuildPartInfo(PartScript p, int iid, Il2CppSystem.Text.StringBuilder sb)
        {
            if (iid != 0)
            {
                PartInfoCache cached;
                if (_partInfoCache.TryGetValue(iid, out cached) && cached.Pointer == p.Pointer)
                    return cached;
            }
            try
            {
                var info = new PartInfoCache();
                info.Pointer = p.Pointer;
                info.Path = SafeGetGamePartPath(p, sb);
                info.Key = ExtractEngineKey(info.Path);
                info.GoName = SafeGameObjectName(p);
                info.Id = SafeGetId(p);
                info.IdTuned = SafeGetIdWithTuned(p);
                info.TunedId = SafeGetTunedId(p);
                info.Ho = SafeGetHighlighter(p);
                if (iid != 0) _partInfoCache[iid] = info;
                return info;
            }
            catch { return null; }
        }

        private void RefreshCarCacheMap()
        {
            CarLoader cl = _lastCarLoader;
            if (!IsAlive(cl))
            {
                _carByKey.Clear();
                _carByName.Clear();
                _cachedCarCachePtr = IntPtr.Zero;
                return;
            }
            Il2CppReferenceArray<PartScript> cache = null;
            try { cache = cl.partScriptCache; } catch { cache = null; }
            if (cache == null)
            {
                _carByKey.Clear();
                _carByName.Clear();
                _cachedCarCachePtr = IntPtr.Zero;
                return;
            }
            IntPtr ptr = IntPtr.Zero;
            try { ptr = cache.Pointer; } catch { }
            if (ptr != IntPtr.Zero && ptr == _cachedCarCachePtr) return;
            _cachedCarCachePtr = ptr;
            _carByKey.Clear();
            _carByName.Clear();
            var sb = new Il2CppSystem.Text.StringBuilder();
            for (int i = 0; i < cache.Length; i++)
            {
                PartScript p = cache[i];
                if (!IsAlive(p)) continue;
                string path = SafeGetGamePartPath(p, sb);
                string key = ExtractEngineKey(path);
                if (!string.IsNullOrEmpty(key) && !_carByKey.ContainsKey(key))
                    _carByKey[key] = p;
                string gname = SafeGameObjectName(p);
                if (!string.IsNullOrEmpty(gname) && !_carByName.ContainsKey(gname))
                    _carByName[gname] = p;
            }
        }

        private void SyncStandMarks(Il2CppArrayBase<PartScript> arr, Il2CppSystem.Text.StringBuilder sb, HashSet<string> requiredIds, out int markedCount)
        {
            markedCount = 0;
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++)
            {
                PartScript p = arr[i];
                if (!IsAlive(p)) continue;
                int iid = SafeInstanceId(p);
                PartInfoCache info = GetOrBuildPartInfo(p, iid, sb);
                if (info == null || string.IsNullOrEmpty(info.Key)) continue;
                bool want = requiredIds != null && requiredIds.Contains(info.Key);
                bool cur = false;
                try { cur = p.markImportantPart; } catch { }
                if (cur != want)
                {
                    try { p.markImportantPart = want; } catch { }
                }
                if (want) markedCount++;
            }
        }

        private static string LastSegment(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            int idx = id.LastIndexOf('/');
            return idx >= 0 && idx + 1 < id.Length ? id.Substring(idx + 1) : id;
        }

        private static PartScript FindStandPart(Dictionary<string, PartScript> standByKey, string jobPartId)
        {
            if (string.IsNullOrEmpty(jobPartId) || standByKey == null) return null;
            PartScript p;
            if (standByKey.TryGetValue(jobPartId, out p)) return p;
            if (!jobPartId.StartsWith("engine_", StringComparison.OrdinalIgnoreCase)) return null;
            foreach (KeyValuePair<string, PartScript> kv in standByKey)
            {
                if (kv.Key.EndsWith("/" + jobPartId, StringComparison.OrdinalIgnoreCase)
                    || jobPartId.EndsWith("/" + kv.Key, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
            return null;
        }

        private void SyncVisibleOrderCheckmarks(Job job)
        {
            if (!IsAlive(job)) return;

            OrderTab tab = _cachedOrderTab;
            if (!IsAlive(tab) || !IsOrderTabVisible(tab)) return;

            Job shown = null;
            try { shown = tab.job; } catch { }
            if (!IsAlive(shown) || SafeJobId(shown) != SafeJobId(job)) return;

            OrderTabPageManager pm = null;
            try { pm = tab.orderTabPageManager; } catch { }
            if (!IsAlive(pm)) return;

            JobTask task = null;
            try { task = pm.currentJobTask; } catch { }
            if (!IsAlive(task)) return;

            Il2CppSystem.Collections.Generic.List<JobPart> parts = null;
            try { parts = task.Parts; } catch { }
            if (parts == null) return;

            int itemsPerPage = 0;
            int currentPage = 0;
            try { itemsPerPage = pm.ItemsPerPage; } catch { }
            try { currentPage = pm.currentPage; } catch { }
            if (itemsPerPage <= 0) return;

            var itemObjects = pm.itemObjects;
            if (itemObjects == null || itemObjects.Length == 0) return;

            int start = currentPage * itemsPerPage;
            if (start >= parts.Count) return;
            int count = itemObjects.Length;
            if (start + count > parts.Count) count = parts.Count - start;
            int pageCount = 0;
            try { pageCount = pm.currentPageItemsCount; } catch { }
            if (pageCount > 0 && count > pageCount) count = pageCount;

            long taskPtr = 0;
            try { taskPtr = task.Pointer.ToInt64(); } catch { }
            string pageKey = SafeJobId(shown) + ":" + taskPtr + ":" + currentPage;
            if (pageKey != _fixedAppliedPageKey)
            {
                _fixedAppliedPageKey = pageKey;
                _fixedAppliedCache.Clear();
            }

            for (int k = 0; k < count; k++)
            {
                PartListItem baseItem = itemObjects[k];
                if (!IsAlive(baseItem)) continue;
                PartListOrderItem orderItem = null;
                try { orderItem = baseItem.TryCast<PartListOrderItem>(); } catch { }
                if (orderItem == null) continue;
                JobPart jp = parts[start + k];

                int iid = 0;
                try { iid = orderItem.GetInstanceID(); } catch { }
                bool prev;
                if (iid != 0 && _fixedAppliedCache.TryGetValue(iid, out prev) && prev == jp.Done)
                    continue;
                try { orderItem.SetFixed(jp.Done); } catch { }
                if (iid != 0) _fixedAppliedCache[iid] = jp.Done;
            }
        }

        private void LogState(int matchingJobs, int activeParts, int markedKeys, int requiredMarked, int wanted, int highlighted, int failed, int zeroInstance, int standMarked, string firstError, int partCount, int unmountedWanted, int inactiveWanted, int mountTargets)
        {
            long state;
            unchecked
            {
                state = 1469598103934665603L;
                state = (state ^ matchingJobs) * 1099511628211L;
                state = (state ^ activeParts) * 1099511628211L;
                state = (state ^ markedKeys) * 1099511628211L;
                state = (state ^ requiredMarked) * 1099511628211L;
                state = (state ^ wanted) * 1099511628211L;
                state = (state ^ highlighted) * 1099511628211L;
                state = (state ^ failed) * 1099511628211L;
                state = (state ^ standMarked) * 1099511628211L;
                state = (state ^ unmountedWanted) * 1099511628211L;
                state = (state ^ inactiveWanted) * 1099511628211L;
                state = (state ^ mountTargets) * 1099511628211L;
            }
            if (state == _lastHighlightState) return;
            _lastHighlightState = state;
            MelonLogger.Msg("Engine stand order highlight: jobs=" + matchingJobs + ", active=" + activeParts + ", markedKeys=" + markedKeys + ", required=" + requiredMarked + ", wanted=" + wanted + ", highlighted=" + highlighted + ", failed=" + failed + ", zeroInstance=" + zeroInstance + ", standMarked=" + standMarked + ", unmountedWanted=" + unmountedWanted + ", inactiveWanted=" + inactiveWanted + ", mountTargets=" + mountTargets + ", engineParts=" + partCount + (firstError != null ? ", firstError=" + firstError : ""));
        }

        private void ResetEngineDiagnostics()
        {
            _lastLoggedPartCount = -1;
            _lastDiagSignature = "";
            _lastMatchLog = "";
            _lastStandDoneLog = "";
        }

        private static string BuildDiagSignature(int partCount, int selectedCount, int offeredCount, List<Job> jobs)
        {
            string sig = partCount + "|" + selectedCount + "|" + offeredCount + "|" + jobs.Count + "|";
            for (int i = 0; i < jobs.Count; i++)
            {
                Job job = jobs[i];
                if (!IsAlive(job)) { sig += "dead;"; continue; }
                int taskCount = -1;
                try { var tasks = job.jobTasks; if (tasks != null) taskCount = tasks.Length; } catch { }
                sig += SafeJobId(job) + ":" + taskCount + ";";
            }
            return sig;
        }

        private static void LogDiagnostics(
            List<string> engineSample,
            int engineKeyCount,
            int pathIdCount,
            int looseIdCount,
            int highlighterAlive,
            int highlighterInited,
            int highlighterNull,
            Il2CppSystem.Collections.Generic.List<Job> selectedJobs,
            Il2CppSystem.Collections.Generic.List<Job> availableJobs,
            List<Job> candidates,
            int partCount,
            int selectedCount,
            int offeredCount)
        {
            try
            {
                MelonLogger.Msg("[DIAG] engineParts=" + partCount + " engineKeys=" + engineKeyCount + " pathIds=" + pathIdCount + " looseIds=" + looseIdCount + " hoAlive=" + highlighterAlive + " hoInited=" + highlighterInited + " hoNull=" + highlighterNull);
                MelonLogger.Msg("[DIAG] engineSample=" + string.Join(" || ", engineSample.ToArray()));
                MelonLogger.Msg("[DIAG] selectedJobs=" + selectedCount + " jobs=" + offeredCount + " candidates=" + candidates.Count);
                LogJobList("selected", selectedJobs);
                LogJobList("jobs", availableJobs);
            }
            catch (Exception e)
            {
                MelonLogger.Error("[DIAG] failed: " + e.Message);
            }
        }

        private static void LogJobList(string source, Il2CppSystem.Collections.Generic.List<Job> list)
        {
            if (list == null)
            {
                MelonLogger.Msg("[DIAG] " + source + " = null");
                return;
            }
            for (int i = 0; i < list.Count; i++)
            {
                Job job = list[i];
                if (!IsAlive(job))
                {
                    MelonLogger.Msg("[DIAG] " + source + "[" + i + "] = dead");
                    continue;
                }
                bool mission = false;
                bool completed = false;
                int clid = 0;
                string loc = "?";
                try { mission = job.IsMission; } catch { }
                try { completed = job.IsCompleted; } catch { }
                try { clid = job.carLoaderID; } catch { }
                try { loc = job.LocalizationID; } catch { }
                Il2CppReferenceArray<JobTask> tasks = null;
                try { tasks = job.jobTasks; } catch { }
                int taskCount = tasks != null ? tasks.Length : -1;
                MelonLogger.Msg("[DIAG] " + source + "[" + i + "] id=" + SafeJobId(job) + " car=" + SafeJobCarFile(job) + " loc=" + loc + " mission=" + mission + " clid=" + clid + " completed=" + completed + " tasks=" + taskCount);
                if (tasks == null) continue;
                int maxTasks = Math.Min(tasks.Length, 8);
                for (int t = 0; t < maxTasks; t++)
                {
                    JobTask task = tasks[t];
                    if (!IsAlive(task))
                    {
                        MelonLogger.Msg("[DIAG]   task[" + t + "] = dead");
                        continue;
                    }
                    bool done = false;
                    string type = "?";
                    string subtype = "?";
                    string desc = "?";
                    try { done = task.Done; } catch { }
                    try { type = task.type; } catch { }
                    try { subtype = task.subtype; } catch { }
                    try { desc = task.desc; } catch { }
                    Il2CppSystem.Collections.Generic.List<JobPart> jparts = null;
                    try { jparts = task.Parts; } catch { }
                    int pc = jparts != null ? jparts.Count : -1;
                    var psample = new List<string>();
                    if (jparts != null)
                    {
                        int maxP = Math.Min(jparts.Count, 10);
                        for (int pi = 0; pi < maxP; pi++)
                        {
                            JobPart jp = jparts[pi];
                            string pid = null;
                            bool pdone = false;
                            bool pfound = false;
                            try { pid = jp.ID; } catch { }
                            try { pdone = jp.Done; } catch { }
                            try { pfound = jp.Found; } catch { }
                            if (!string.IsNullOrEmpty(pid)) psample.Add(pid + (pdone ? "[D]" : "") + (pfound ? "[F]" : ""));
                        }
                    }
                    MelonLogger.Msg("[DIAG]   task[" + t + "] done=" + done + " type=" + type + " subtype=" + subtype + " desc=" + desc + " parts=" + pc + " sample=[" + string.Join("; ", psample.ToArray()) + "]");
                }
            }
        }

        private static readonly Color FallbackColor = new Color(0.0f, 1.0f, 1.0f, 1.0f);

        private static Color GetHighlightColor()
        {
            string hex = _highlightColorHex != null ? _highlightColorHex.Value : null;
            if (!string.IsNullOrEmpty(hex))
            {
                try
                {
                    hex = hex.Trim().TrimStart('#');
                    if (hex.Length == 6 || hex.Length == 8)
                    {
                        float r = Convert.ToInt32(hex.Substring(0, 2), 16) / 255f;
                        float g = Convert.ToInt32(hex.Substring(2, 2), 16) / 255f;
                        float b = Convert.ToInt32(hex.Substring(4, 2), 16) / 255f;
                        float a = hex.Length == 8 ? Convert.ToInt32(hex.Substring(6, 2), 16) / 255f : 1f;
                        return new Color(r, g, b, a);
                    }
                }
                catch { }
            }
            return FallbackColor;
        }

        private static CMS.Highlighter SafeGetMountHighlighter(MountObject mo)
        {
            try { return mo.ho; } catch { return null; }
        }

        private static bool TurnOnMount(MountObject mo)
        {
            if (!IsAlive(mo)) return false;
            var ho = SafeGetMountHighlighter(mo);
            if (!IsAlive(ho)) return false;
            try
            {
                Color bright = GetHighlightColor();
                Color dim = new Color(bright.r * 0.35f, bright.g * 0.35f, bright.b * 0.35f, bright.a);
                try { ho.enabled = true; } catch { }
                try { if (!ho.inited) ho.Start(); } catch { }
                try { if (!ho.inited) ho.ReinitMaterials(); } catch { }
                try { ho.preventFlashing = false; } catch { }
                ho.FlashingOn(bright, dim, 1.5f);
                try { ho.preventFlashing = false; } catch { }
                try { ho.Update(); } catch { }
                return true;
            }
            catch { return false; }
        }

        private static void TurnOffMount(MountObject mo)
        {
            if (!IsAlive(mo)) return;
            var ho = SafeGetMountHighlighter(mo);
            if (!IsAlive(ho)) return;
            try { ho.preventFlashing = false; } catch { }
            try { ho.FlashingOff(); } catch { }
        }

        private static bool TurnOn(PartScript part, out string error)
        {
            error = null;
            if (!IsAlive(part)) { error = "part dead"; return false; }
            try
            {
                var ho = SafeGetHighlighter(part);
                if (!IsAlive(ho)) { error = "highlighter null"; return false; }

                Color bright = GetHighlightColor();
                Color dim = new Color(bright.r * 0.35f, bright.g * 0.35f, bright.b * 0.35f, bright.a);

                try { ho.enabled = true; } catch { }
                try { if (!ho.inited) ho.Start(); } catch { }
                try { if (!ho.inited) ho.ReinitMaterials(); } catch { }
                try { ho.preventFlashing = false; } catch { }
                ho.FlashingOn(bright, dim, 1.5f);
                try { ho.preventFlashing = false; } catch { }
                try { part.flashing = true; } catch { }
                try { ho.Update(); } catch { }
                return true;
            }
            catch (Exception e)
            {
                error = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        private static void TurnOff(PartScript part)
        {
            if (part == null) return;
            try
            {
                if (!IsAlive(part)) return;
                var ho = SafeGetHighlighter(part);
                if (IsAlive(ho))
                {
                    try { ho.preventFlashing = false; } catch { }
                    ho.FlashingOff();
                }
                try { part.flashing = false; } catch { }
            }
            catch { }
        }

        private void ClearHighlights()
        {
            if (_highlighted.Count > 0)
            {
                foreach (KeyValuePair<int, PartScript> kv in _highlighted)
                    TurnOff(kv.Value);
                _highlighted.Clear();
            }
            ClearMountHighlights();
        }

        private void ClearMountHighlights()
        {
            if (_highlightedMounts.Count > 0)
            {
                foreach (KeyValuePair<int, MountObject> kv in _highlightedMounts)
                    TurnOffMount(kv.Value);
                _highlightedMounts.Clear();
            }
            _wantedMounts.Clear();
        }

        private static bool IsAlive(Il2CppObjectBase obj)
        {
            if (obj == null) return false;
            try
            {
                if (obj.WasCollected) return false;
                return obj.Pointer != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }

        private static string ExtractEngineKey(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return null;
            string[] segs = fullPath.Split('/');
            int idx = -1;
            for (int i = 0; i < segs.Length - 1; i++)
            {
                string s = segs[i];
                if (s.StartsWith("engine_", StringComparison.OrdinalIgnoreCase)
                    && !s.StartsWith("Engine_stand", StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            if (idx >= 0)
            {
                return string.Join("/", segs, idx, segs.Length - idx);
            }
            return fullPath;
        }

        private static string SafeGetGamePartPath(PartScript p, Il2CppSystem.Text.StringBuilder sb)
        {
            try
            {
                sb.Clear();
                return CleanId(p.GetGameObjectPathWithoutRoot(sb));
            }
            catch { return null; }
        }

        private static string SafeGameObjectName(PartScript p)
        {
            try { return CleanId(p.gameObject.name); } catch { return null; }
        }

        private static CMS.Highlighter SafeGetHighlighter(PartScript p)
        {
            try { return p.ho; } catch { return null; }
        }

        private static string CleanId(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            id = id.Trim();
            int i = 0;
            while (i < id.Length && (id[i] == '#' || id[i] == '!' || id[i] == '@' || id[i] == '$' || id[i] == '/')) i++;
            if (i >= id.Length) return null;
            return i > 0 ? id.Substring(i) : id;
        }

        private static void AddCleanId(HashSet<string> set, string id)
        {
            string c = CleanId(id);
            if (!string.IsNullOrEmpty(c)) set.Add(c);
        }

        private static bool MatchesJob(HashSet<string> jobIds, string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (jobIds.Contains(key)) return true;
            return SuffixMatch(jobIds, key);
        }

        private static bool SuffixMatch(HashSet<string> set, string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            foreach (string s in set)
            {
                if (s.EndsWith("/" + id, StringComparison.OrdinalIgnoreCase) || id.EndsWith("/" + s, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static int SafeJobId(Job job) { try { return job.id; } catch { return 0; } }
        private static string SafeJobCarFile(Job job) { try { return job.carFile; } catch { return "?"; } }
        private static string SafeGetId(PartScript p) { try { return p.GetID(); } catch { return null; } }
        private static string SafeGetIdWithTuned(PartScript p) { try { return p.GetIDWithTuned(); } catch { return null; } }
        private static string SafeGetTunedId(PartScript p) { try { return p.GetTunedID(); } catch { return null; } }
        private static int SafeInstanceId(PartScript p) { try { return p.GetInstanceID(); } catch { return 0; } }
        private static int SafeObjectInstanceId(UnityEngine.Object o) { try { return o.GetInstanceID(); } catch { return 0; } }
    }
}
