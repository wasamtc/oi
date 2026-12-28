using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace OiApp
{
    public enum SnapAnchor
    {
        Free,
        TopEdge,
        BottomEdge,
        LeftEdge,
        RightEdge
    }

    public enum SizePreset
    {
        Small,
        Medium,
        Large,
        XLarge
    }

    public enum AgentStateKind
    {
        NeedsAttention = 0,
        Working = 1,
        DoneRecent = 2
    }

    public enum AlertKind
    {
        None = 0,
        Done = 1,
        Attention = 2
    }

    public class MonitorPlacement
    {
        public string Anchor { get; set; }
        public double RelX { get; set; }
        public double RelY { get; set; }

        public MonitorPlacement()
        {
            Anchor = "TopEdge";
            RelX = 0.5;
            RelY = 0.0;
        }

        public SnapAnchor GetAnchor()
        {
            SnapAnchor a;
            if (Enum.TryParse<SnapAnchor>(Anchor ?? "TopEdge", true, out a)) return a;
            return SnapAnchor.TopEdge;
        }

        public void SetAnchor(SnapAnchor a)
        {
            Anchor = a.ToString();
        }

        public void Clamp()
        {
            if (double.IsNaN(RelX) || RelX < 0.0) RelX = 0.0;
            if (RelX > 1.0) RelX = 1.0;
            if (double.IsNaN(RelY) || RelY < 0.0) RelY = 0.0;
            if (RelY > 1.0) RelY = 1.0;
        }
    }

    public class AgentItem
    {
        public string UniqueKey { get; set; }
        public string EnvName { get; set; }
        public string OrcaSessionId { get; set; }
        public string Kind { get; set; }
        public string AgentName { get; set; }
        public string RawState { get; set; }
        public AgentStateKind StateKind { get; set; }
        public string Workspace { get; set; }
        public string Title { get; set; }
        public string WorktreeId { get; set; }
        public string PaneKey { get; set; }
        public long UpdatedAtMs { get; set; }
        public DateTime LastChangedUtc { get; set; }
        public bool IsUnreadAlert { get; set; }

        public string DisplayTitle
        {
            get
            {
                string ws = (Workspace ?? "").Trim();
                string t = (Title ?? "").Trim();
                if (!string.IsNullOrEmpty(ws) && !string.IsNullOrEmpty(t) &&
                    !string.Equals(ws, t, StringComparison.OrdinalIgnoreCase))
                {
                    if (t.IndexOf(ws, StringComparison.OrdinalIgnoreCase) >= 0) return t;
                    return ws + " · " + t;
                }
                if (!string.IsNullOrEmpty(t)) return t;
                if (!string.IsNullOrEmpty(ws)) return ws;
                return AgentName ?? "Session";
            }
        }

        public string HostLabel
        {
            get { return EnvName == "local" ? "本机" : EnvName; }
        }

        public string AgentBadge
        {
            get
            {
                string a = (AgentName ?? "").Trim().ToLowerInvariant();
                if (a.Contains("antigravity") || a == "agy") return "AGY";
                if (a == "omp" || a.Contains("oh-my-pi")) return "OMP";
                if (a.Contains("claude")) return "CC";
                if (a.Contains("codex")) return "CDX";
                if (a.Contains("gemini")) return "GEM";
                if (a.Contains("cursor")) return "CUR";
                if (a.Contains("opencode")) return "OC";
                if (a.Length <= 4 && a.Length > 0) return a.ToUpperInvariant();
                return "AI";
            }
        }

        public string StateLabel
        {
            get
            {
                if (StateKind == AgentStateKind.NeedsAttention)
                {
                    return RawState == "blocked" ? "阻塞待处理" : "待确认";
                }
                if (StateKind == AgentStateKind.Working) return "运行中";
                return "已完成";
            }
        }

        public string TimeAgoLabel
        {
            get
            {
                DateTime nowUtc = DateTime.UtcNow;
                DateTime ts = UpdatedAtMs > 0
                    ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(UpdatedAtMs)
                    : LastChangedUtc;
                TimeSpan diff = nowUtc - ts;
                if (diff.TotalSeconds < 60) return "刚刚";
                if (diff.TotalMinutes < 60) return string.Format("{0}m", (int)diff.TotalMinutes);
                if (diff.TotalHours < 24) return string.Format("{0}h", (int)diff.TotalHours);
                return string.Format("{0}d", (int)diff.TotalDays);
            }
        }
    }

    public class TerminalCacheEntry
    {
        public string EnvName { get; set; }
        public string Handle { get; set; }
        public string TabId { get; set; }
        public string LeafId { get; set; }
        public string WorktreeId { get; set; }
        public string WorktreePath { get; set; }
    }

    public class SnapshotState
    {
        public List<AgentItem> Items { get; set; }
        public int WorkingCount { get; set; }
        public int AttentionCount { get; set; }
        public int DoneCount { get; set; }
        public int ConnectedRemoteCount { get; set; }
        public List<string> ConnectedRemoteNames { get; set; }
        public AlertKind ActiveAlert { get; set; }
        public string AlertSummary { get; set; }
        public AgentItem AlertTarget { get; set; }
        public bool OrcaReachable { get; set; }

        public SnapshotState()
        {
            Items = new List<AgentItem>();
            ConnectedRemoteNames = new List<string>();
        }
    }

    public class AppSettings
    {
        public string SizePresetName { get; set; }
        public bool SoundMuted { get; set; }
        public int DoneRetentionMinutes { get; set; }
        public bool AutoStart { get; set; }

        // Independent placement per monitor DeviceName
        public Dictionary<string, MonitorPlacement> MonitorPlacements { get; set; }

        public AppSettings()
        {
            SizePresetName = "Medium";
            SoundMuted = false;
            DoneRetentionMinutes = 15;
            AutoStart = false;
            MonitorPlacements = new Dictionary<string, MonitorPlacement>();
        }

        public SizePreset GetSizePreset()
        {
            SizePreset preset;
            if (Enum.TryParse<SizePreset>(SizePresetName ?? "Medium", true, out preset))
                return preset;
            return SizePreset.Medium;
        }

        public void SetSizePreset(SizePreset preset)
        {
            SizePresetName = preset.ToString();
        }

        public double GetScaleFactor()
        {
            switch (GetSizePreset())
            {
                case SizePreset.Small: return 1.45;
                case SizePreset.Large: return 2.15;
                case SizePreset.XLarge: return 2.55;
                default: return 1.80; // Medium (equals previous XLarge)
            }
        }

        public double GetPanelWidth()
        {
            switch (GetSizePreset())
            {
                case SizePreset.Small: return 510;
                case SizePreset.Large: return 710;
                case SizePreset.XLarge: return 820;
                default: return 610; // Medium
            }
        }

        public double GetPanelMaxScrollHeight()
        {
            switch (GetSizePreset())
            {
                case SizePreset.Small: return 430;
                case SizePreset.Large: return 590;
                case SizePreset.XLarge: return 660;
                default: return 510; // Medium
            }
        }

        public MonitorPlacement GetOrCreatePlacement(string deviceName)
        {
            if (MonitorPlacements == null) MonitorPlacements = new Dictionary<string, MonitorPlacement>();
            string key = string.IsNullOrEmpty(deviceName) ? "default" : deviceName;
            MonitorPlacement p;
            if (!MonitorPlacements.TryGetValue(key, out p) || p == null)
            {
                p = new MonitorPlacement { Anchor = "TopEdge", RelX = 0.5, RelY = 0.0 };
                MonitorPlacements[key] = p;
            }
            p.Clamp();
            return p;
        }

        public void Normalize()
        {
            if (DoneRetentionMinutes <= 0) DoneRetentionMinutes = 15;
            SetSizePreset(GetSizePreset());
            if (MonitorPlacements == null)
            {
                MonitorPlacements = new Dictionary<string, MonitorPlacement>();
            }
            else
            {
                foreach (var kv in MonitorPlacements)
                {
                    if (kv.Value != null) kv.Value.Clamp();
                }
            }
        }

        public static string GetSettingsPath()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            return Path.Combine(exeDir, "settings.json");
        }

        public static AppSettings Load()
        {
            try
            {
                string p = GetSettingsPath();
                if (File.Exists(p))
                {
                    string json = File.ReadAllText(p, Encoding.UTF8);
                    var ser = new JavaScriptSerializer();
                    var loaded = ser.Deserialize<AppSettings>(json);
                    if (loaded != null)
                    {
                        loaded.Normalize();
                        return loaded;
                    }
                }
            }
            catch { }
            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                Normalize();
                var ser = new JavaScriptSerializer();
                string json = ser.Serialize(this);
                File.WriteAllText(GetSettingsPath(), json, new UTF8Encoding(false));
            }
            catch { }
        }
    }
}
