using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace OiApp
{
    public class OrcaService
    {
        private static readonly object _logLock = new object();

        static OrcaService()
        {
            try { ServicePointManager.DefaultConnectionLimit = 16; } catch { }
        }

        private readonly string _orcaBin;
        private readonly AppSettings _settings;
        private readonly object _lock = new object();
        private readonly SemaphoreSlim _cliGate = new SemaphoreSlim(3, 3);

        private List<string> _remoteEnvs = new List<string>();
        private Dictionary<string, string> _envIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private DateTime _lastHostRefreshUtc = DateTime.MinValue;
        private DateTime _lastTerminalRefreshUtc = DateTime.MinValue;

        // Per-env resilience & idle-backoff state (P0-4, P1-1)
        private readonly Dictionary<string, int> _envConsecutiveFails = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _envConsecutiveEmpty = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _envLastPollUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<AgentItem>> _lastRawItemsByEnv = new Dictionary<string, List<AgentItem>>(StringComparer.OrdinalIgnoreCase);

        private readonly object _bridgeLock = new object();
        private DateTime _bridgeFileMtimeUtc = DateTime.MinValue;
        private int _bridgePort = 0;
        private string _bridgeToken = "";

        private readonly Dictionary<string, string> _prevStates = new Dictionary<string, string>();
        private readonly Dictionary<string, DateTime> _completedAtUtc = new Dictionary<string, DateTime>();
        private readonly HashSet<string> _unreadAlerts = new HashSet<string>();
        private readonly Dictionary<string, long> _dismissedDone = new Dictionary<string, long>();
        private readonly Dictionary<string, TerminalCacheEntry> _terminalByPane = new Dictionary<string, TerminalCacheEntry>();

        private AlertKind _activeAlert = AlertKind.None;
        private string _alertSummary = "";
        private AgentItem _alertTarget = null;
        private DateTime _alertExpiresUtc = DateTime.MinValue;
        private SnapshotState _lastEmittedSnapshot = new SnapshotState();
        private bool _initialized = false;
        private int _pollRunning = 0;
        private int _focusSeq = 0;

        public event Action<SnapshotState> SnapshotUpdated;
        public event Action<AlertKind, string, AgentItem> AlertTriggered;
        public Func<CapturedWindowFrame, bool> EngageShieldFrameHandler;
        public Action ReleaseShieldHandler;

        public OrcaService(AppSettings settings)
        {
            _settings = settings;
            _orcaBin = ResolveOrcaBin();
            Log("oi started; orcaBin=" + _orcaBin);
        }

        public static string GetLogPath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string dir = Path.Combine(localAppData, "oi");
            return Path.Combine(dir, "oi.log");
        }

        public static void Log(string msg)
        {
            lock (_logLock)
            {
                try
                {
                    string logPath = GetLogPath();
                    string dir = Path.GetDirectoryName(logPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    string line = string.Format("[{0:yyyy-MM-dd HH:mm:ss}] {1}{2}", DateTime.Now, msg, Environment.NewLine);
                    if (File.Exists(logPath) && new FileInfo(logPath).Length > 256 * 1024)
                    {
                        File.WriteAllText(logPath, line, new UTF8Encoding(false));
                    }
                    else
                    {
                        File.AppendAllText(logPath, line, new UTF8Encoding(false));
                    }
                }
                catch { }
            }
        }

        private static string ResolveOrcaBin()
        {
            string envCmd = Environment.GetEnvironmentVariable("ORCA_CLI_COMMAND");
            if (!string.IsNullOrEmpty(envCmd) && File.Exists(envCmd)) return envCmd;

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string candidate = Path.Combine(localAppData, "Programs", "orca", "resources", "bin", "orca.exe");
            if (File.Exists(candidate)) return candidate;
            return "orca.exe";
        }

        public void DismissActiveAlert(string expectedKey = null)
        {
            SnapshotState snapCopy = null;
            lock (_lock)
            {
                if (_activeAlert == AlertKind.None) return;
                if (!string.IsNullOrEmpty(expectedKey) && _alertTarget != null && _alertTarget.UniqueKey != expectedKey)
                {
                    return;
                }
                if (_alertTarget != null) _unreadAlerts.Remove(_alertTarget.UniqueKey);
                _activeAlert = AlertKind.None;
                _alertSummary = "";
                _alertTarget = null;
                _alertExpiresUtc = DateTime.MinValue;
                snapCopy = CloneSnapshotWithCurrentAlert(_lastEmittedSnapshot);
            }
            if (snapCopy != null) EmitSnapshot(snapCopy);
        }

        public void TriggerTestAlert(AlertKind kind)
        {
            SnapshotState snapCopy = null;
            AgentItem target = null;
            string summary;
            lock (_lock)
            {
                if (_lastEmittedSnapshot != null && _lastEmittedSnapshot.Items != null && _lastEmittedSnapshot.Items.Count > 0)
                {
                    target = _lastEmittedSnapshot.Items[0];
                }
                string label = target != null
                    ? string.Format("[{0}] {1}", target.HostLabel, target.DisplayTitle)
                    : "[remote-dev] 示例任务";
                summary = kind == AlertKind.Attention
                    ? label + " 等待确认"
                    : label + " 已完成";

                _activeAlert = kind;
                _alertSummary = summary;
                _alertTarget = target;
                _alertExpiresUtc = DateTime.UtcNow.AddSeconds(9);
                snapCopy = CloneSnapshotWithCurrentAlert(_lastEmittedSnapshot);
            }
            EmitSnapshot(snapCopy);
            var alertHandler = AlertTriggered;
            if (alertHandler != null) alertHandler(kind, summary, target);
        }

        public bool CheckAlertExpiry()
        {
            SnapshotState snapCopy = null;
            lock (_lock)
            {
                if (_activeAlert != AlertKind.None && DateTime.UtcNow > _alertExpiresUtc)
                {
                    _activeAlert = AlertKind.None;
                    _alertSummary = "";
                    _alertTarget = null;
                    snapCopy = CloneSnapshotWithCurrentAlert(_lastEmittedSnapshot);
                }
            }
            if (snapCopy != null)
            {
                EmitSnapshot(snapCopy);
                return true;
            }
            return false;
        }

        private SnapshotState CloneSnapshotWithCurrentAlert(SnapshotState src)
        {
            if (src == null) src = new SnapshotState();
            return new SnapshotState
            {
                Items = src.Items ?? new List<AgentItem>(),
                WorkingCount = src.WorkingCount,
                AttentionCount = src.AttentionCount,
                DoneCount = src.DoneCount,
                ConnectedRemoteCount = src.ConnectedRemoteCount,
                ConnectedRemoteNames = src.ConnectedRemoteNames ?? new List<string>(),
                ActiveAlert = _activeAlert,
                AlertSummary = _alertSummary,
                AlertTarget = _alertTarget,
                OrcaReachable = src.OrcaReachable
            };
        }

        private void EmitSnapshot(SnapshotState snap)
        {
            var handler = SnapshotUpdated;
            if (handler != null) handler(snap);
        }

        public void DismissDoneItem(AgentItem item)
        {
            if (item == null) return;
            SnapshotState updated = null;
            lock (_lock)
            {
                _dismissedDone[item.UniqueKey] = item.UpdatedAtMs;
                _unreadAlerts.Remove(item.UniqueKey);
                if (_alertTarget != null && _alertTarget.UniqueKey == item.UniqueKey)
                {
                    _activeAlert = AlertKind.None;
                    _alertSummary = "";
                    _alertTarget = null;
                }
                updated = RebuildSnapshotFilteringDismissed(_lastEmittedSnapshot);
                _lastEmittedSnapshot = updated;
            }
            EmitSnapshot(updated);
        }

        public void ClearAllDoneItems(IEnumerable<AgentItem> currentItems)
        {
            SnapshotState updated = null;
            lock (_lock)
            {
                if (currentItems != null)
                {
                    foreach (var it in currentItems)
                    {
                        if (it.StateKind == AgentStateKind.DoneRecent)
                        {
                            _dismissedDone[it.UniqueKey] = it.UpdatedAtMs;
                            _unreadAlerts.Remove(it.UniqueKey);
                        }
                    }
                }
                if (_activeAlert == AlertKind.Done)
                {
                    _activeAlert = AlertKind.None;
                    _alertSummary = "";
                    _alertTarget = null;
                }
                updated = RebuildSnapshotFilteringDismissed(_lastEmittedSnapshot);
                _lastEmittedSnapshot = updated;
            }
            EmitSnapshot(updated);
        }

        private SnapshotState RebuildSnapshotFilteringDismissed(SnapshotState src)
        {
            if (src == null) src = new SnapshotState();
            var filtered = new List<AgentItem>();
            if (src.Items != null)
            {
                foreach (var it in src.Items)
                {
                    if (it.StateKind == AgentStateKind.DoneRecent)
                    {
                        long dismissedTs;
                        if (_dismissedDone.TryGetValue(it.UniqueKey, out dismissedTs) && it.UpdatedAtMs <= dismissedTs)
                            continue;
                    }
                    filtered.Add(it);
                }
            }
            return new SnapshotState
            {
                Items = filtered,
                AttentionCount = filtered.Count(x => x.StateKind == AgentStateKind.NeedsAttention),
                WorkingCount = filtered.Count(x => x.StateKind == AgentStateKind.Working),
                DoneCount = filtered.Count(x => x.StateKind == AgentStateKind.DoneRecent),
                ConnectedRemoteCount = src.ConnectedRemoteCount,
                ConnectedRemoteNames = src.ConnectedRemoteNames ?? new List<string>(),
                ActiveAlert = _activeAlert,
                AlertSummary = _alertSummary,
                AlertTarget = _alertTarget,
                OrcaReachable = src.OrcaReachable
            };
        }

        public void MarkItemSeen(string uniqueKey)
        {
            if (string.IsNullOrEmpty(uniqueKey)) return;
            SnapshotState snapCopy = null;
            lock (_lock)
            {
                _unreadAlerts.Remove(uniqueKey);
                if (_alertTarget != null && _alertTarget.UniqueKey == uniqueKey)
                {
                    _activeAlert = AlertKind.None;
                    _alertSummary = "";
                    _alertTarget = null;
                    snapCopy = CloneSnapshotWithCurrentAlert(_lastEmittedSnapshot);
                }
                else if (_unreadAlerts.Count == 0 && _activeAlert != AlertKind.None)
                {
                    _activeAlert = AlertKind.None;
                    _alertSummary = "";
                    _alertTarget = null;
                    snapCopy = CloneSnapshotWithCurrentAlert(_lastEmittedSnapshot);
                }
            }
            if (snapCopy != null) EmitSnapshot(snapCopy);
        }

        public void TriggerPollNow(bool forceAll = false)
        {
            if (Volatile.Read(ref _pollRunning) != 0) return;
            Task.Run(() => PollOnceAsync(forceAll));
        }

        public async Task PollOnceAsync(bool forceAll = false)
        {
            if (Interlocked.CompareExchange(ref _pollRunning, 1, 0) != 0) return;
            try
            {
                DateTime nowUtc = DateTime.UtcNow;
                long nowMs = (long)(nowUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;

                bool orcaReachable = true;
                if (forceAll || (nowUtc - _lastHostRefreshUtc).TotalSeconds >= 20 || _lastHostRefreshUtc == DateTime.MinValue)
                {
                    var hostJson = await RunOrcaJsonAsync(new[] { "host", "list", "--json" }, 4500, false).ConfigureAwait(false);
                    if (hostJson != null)
                    {
                        _lastHostRefreshUtc = nowUtc;
                        Dictionary<string, string> envIds;
                        var envs = ParseConnectedEnvironments(hostJson, out envIds);
                        lock (_lock)
                        {
                            _remoteEnvs = envs;
                            _envIds = envIds;
                        }
                    }
                    else if (_lastHostRefreshUtc == DateTime.MinValue)
                    {
                        orcaReachable = false;
                    }
                }

                List<string> envsCopy;
                lock (_lock) { envsCopy = new List<string>(_remoteEnvs); }

                var allTargets = new List<string> { "local" };
                allTargets.AddRange(envsCopy);

                // Idle-backoff polling: poll local + active remotes every 4s, idle remotes (3+ empty polls) every 14s
                var toPoll = new List<string>();
                lock (_lock)
                {
                    foreach (string env in allTargets)
                    {
                        if (forceAll || env == "local")
                        {
                            toPoll.Add(env);
                            continue;
                        }
                        int emptyCount;
                        _envConsecutiveEmpty.TryGetValue(env, out emptyCount);
                        DateTime lastPoll;
                        _envLastPollUtc.TryGetValue(env, out lastPoll);
                        double intervalSec = emptyCount >= 3 ? 14.0 : 0.0;
                        if (intervalSec <= 0.0 || (nowUtc - lastPoll).TotalSeconds >= intervalSec)
                        {
                            toPoll.Add(env);
                        }
                    }
                }

                var tasks = new List<Task<EnvPollResult>>();
                foreach (string env in toPoll)
                {
                    tasks.Add(PollEnvAgentsAsync(env));
                }

                var results = await Task.WhenAll(tasks).ConfigureAwait(false);

                bool anyOk = false;
                var okEnvs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var droppedFailedEnvs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var targetSet = new HashSet<string>(allTargets, StringComparer.OrdinalIgnoreCase);

                lock (_lock)
                {
                    foreach (var r in results)
                    {
                        _envLastPollUtc[r.EnvName] = nowUtc;
                        if (r.Ok)
                        {
                            anyOk = true;
                            okEnvs.Add(r.EnvName);
                            _envConsecutiveFails[r.EnvName] = 0;
                            var list = r.Items ?? new List<AgentItem>();
                            _lastRawItemsByEnv[r.EnvName] = list;
                            int prevEmpty;
                            _envConsecutiveEmpty.TryGetValue(r.EnvName, out prevEmpty);
                            bool hasActiveOrRecent = list.Any(it =>
                                it.RawState == "working" ||
                                it.RawState == "waiting" ||
                                it.RawState == "blocked" ||
                                (it.UpdatedAtMs > 0 && (nowMs - it.UpdatedAtMs) <= 6L * 60L * 1000L));
                            _envConsecutiveEmpty[r.EnvName] = hasActiveOrRecent ? 0 : Math.Min(10, prevEmpty + 1);
                        }
                        else
                        {
                            int fails;
                            _envConsecutiveFails.TryGetValue(r.EnvName, out fails);
                            fails++;
                            _envConsecutiveFails[r.EnvName] = fails;
                            if (fails >= 3)
                            {
                                droppedFailedEnvs.Add(r.EnvName);
                                _lastRawItemsByEnv.Remove(r.EnvName);
                            }
                        }
                    }

                    // Drop cached items for environments that are no longer connected
                    var removedEnvs = _lastRawItemsByEnv.Keys.Where(e => !targetSet.Contains(e)).ToList();
                    foreach (var e in removedEnvs)
                    {
                        _lastRawItemsByEnv.Remove(e);
                        _envConsecutiveFails.Remove(e);
                        _envConsecutiveEmpty.Remove(e);
                        _envLastPollUtc.Remove(e);
                        droppedFailedEnvs.Add(e);
                    }
                }

                if (!anyOk && toPoll.Count > 0) orcaReachable = false;

                var allRawItems = new List<AgentItem>();
                lock (_lock)
                {
                    foreach (string env in allTargets)
                    {
                        List<AgentItem> cached;
                        if (_lastRawItemsByEnv.TryGetValue(env, out cached) && cached != null)
                        {
                            allRawItems.AddRange(cached);
                        }
                    }
                }

                int retentionMin = _settings.DoneRetentionMinutes > 0 ? _settings.DoneRetentionMinutes : 5;
                long retentionMs = (long)retentionMin * 60L * 1000L;

                AlertKind newAlertKind = AlertKind.None;
                string newAlertText = "";
                AgentItem newAlertTarget = null;

                var visibleItems = new List<AgentItem>();
                var activeEnvs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                SnapshotState snap;

                lock (_lock)
                {
                    var currentKeys = new HashSet<string>();
                    foreach (var item in allRawItems)
                    {
                        currentKeys.Add(item.UniqueKey);
                        string prevState;
                        bool hadPrev = _prevStates.TryGetValue(item.UniqueKey, out prevState);
                        _prevStates[item.UniqueKey] = item.RawState;

                        if (item.RawState == "working")
                        {
                            item.StateKind = AgentStateKind.Working;
                            _dismissedDone.Remove(item.UniqueKey);
                            _unreadAlerts.Remove(item.UniqueKey);
                            _completedAtUtc.Remove(item.UniqueKey);
                            item.IsUnreadAlert = false;
                            visibleItems.Add(item);
                            activeEnvs.Add(item.EnvName);
                        }
                        else if (item.RawState == "waiting" || item.RawState == "blocked")
                        {
                            item.StateKind = AgentStateKind.NeedsAttention;
                            _dismissedDone.Remove(item.UniqueKey);
                            if (_initialized && (!hadPrev || (prevState != "waiting" && prevState != "blocked")))
                            {
                                _unreadAlerts.Add(item.UniqueKey);
                                newAlertKind = AlertKind.Attention;
                                newAlertText = string.Format("[{0}] {1} 等待确认", item.HostLabel, item.DisplayTitle);
                                newAlertTarget = item;
                            }
                            item.IsUnreadAlert = _unreadAlerts.Contains(item.UniqueKey);
                            visibleItems.Add(item);
                            activeEnvs.Add(item.EnvName);
                        }
                        else
                        {
                            item.StateKind = AgentStateKind.DoneRecent;

                            bool justFinished = _initialized && hadPrev &&
                                (prevState == "working" || prevState == "waiting" || prevState == "blocked");
                            if (justFinished)
                            {
                                _completedAtUtc[item.UniqueKey] = nowUtc;
                                _unreadAlerts.Add(item.UniqueKey);
                                _dismissedDone.Remove(item.UniqueKey);
                                if (newAlertKind != AlertKind.Attention)
                                {
                                    newAlertKind = AlertKind.Done;
                                    newAlertText = string.Format("[{0}] {1} 已完成", item.HostLabel, item.DisplayTitle);
                                    newAlertTarget = item;
                                }
                            }

                            long dismissedTs;
                            if (_dismissedDone.TryGetValue(item.UniqueKey, out dismissedTs))
                            {
                                if (item.UpdatedAtMs <= dismissedTs) continue;
                                _dismissedDone.Remove(item.UniqueKey);
                            }

                            bool withinWindow = false;
                            DateTime observedDone;
                            if (_completedAtUtc.TryGetValue(item.UniqueKey, out observedDone))
                            {
                                withinWindow = (nowUtc - observedDone).TotalMinutes <= retentionMin;
                            }
                            else if (item.UpdatedAtMs > 0)
                            {
                                long ageMs = nowMs - item.UpdatedAtMs;
                                withinWindow = ageMs >= -60000 && ageMs <= retentionMs;
                            }

                            if (withinWindow)
                            {
                                item.IsUnreadAlert = _unreadAlerts.Contains(item.UniqueKey);
                                visibleItems.Add(item);
                                activeEnvs.Add(item.EnvName);
                            }
                        }
                    }

                    // P1-1 & P1-3: Only prune keys belonging to envs that responded OK (or dropped after >=3 fails)
                    var staleKeys = _prevStates.Keys.Where(k =>
                    {
                        if (currentKeys.Contains(k)) return false;
                        int colon = k.IndexOf(':');
                        string keyEnv = colon > 0 ? k.Substring(0, colon) : "";
                        return okEnvs.Contains(keyEnv) || droppedFailedEnvs.Contains(keyEnv) || !targetSet.Contains(keyEnv);
                    }).ToList();

                    foreach (var k in staleKeys)
                    {
                        _prevStates.Remove(k);
                        _unreadAlerts.Remove(k);
                        _completedAtUtc.Remove(k);
                        _dismissedDone.Remove(k);
                    }

                    if (newAlertKind != AlertKind.None)
                    {
                        _activeAlert = newAlertKind;
                        _alertSummary = newAlertText;
                        _alertTarget = newAlertTarget;
                        _alertExpiresUtc = nowUtc.AddSeconds(newAlertKind == AlertKind.Attention ? 12 : 9);
                        Log("alert kind=" + newAlertKind + " summary=" + newAlertText);
                    }
                    else if (_activeAlert != AlertKind.None && nowUtc > _alertExpiresUtc)
                    {
                        _activeAlert = AlertKind.None;
                        _alertSummary = "";
                        _alertTarget = null;
                    }

                    _initialized = true;

                    visibleItems.Sort((a, b) =>
                    {
                        int c = ((int)a.StateKind).CompareTo((int)b.StateKind);
                        if (c != 0) return c;
                        return b.UpdatedAtMs.CompareTo(a.UpdatedAtMs);
                    });

                    // Construct SnapshotState INSIDE lock so alert fields cannot race with DismissActiveAlert
                    snap = new SnapshotState
                    {
                        Items = visibleItems,
                        AttentionCount = visibleItems.Count(x => x.StateKind == AgentStateKind.NeedsAttention),
                        WorkingCount = visibleItems.Count(x => x.StateKind == AgentStateKind.Working),
                        DoneCount = visibleItems.Count(x => x.StateKind == AgentStateKind.DoneRecent),
                        ConnectedRemoteCount = envsCopy.Count,
                        ConnectedRemoteNames = envsCopy,
                        ActiveAlert = _activeAlert,
                        AlertSummary = _alertSummary,
                        AlertTarget = _alertTarget,
                        OrcaReachable = orcaReachable
                    };
                    _lastEmittedSnapshot = snap;
                }

                EmitSnapshot(snap);

                if (newAlertKind != AlertKind.None)
                {
                    var alertHandler = AlertTriggered;
                    if (alertHandler != null) alertHandler(newAlertKind, newAlertText, newAlertTarget);
                }

                var envsNeedingCache = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                lock (_lock)
                {
                    foreach (var it in visibleItems)
                    {
                        if (it.Kind == "terminal" && !string.IsNullOrEmpty(it.PaneKey))
                        {
                            string[] parts = it.PaneKey.Split(':');
                            if (parts.Length == 2 && !_terminalByPane.ContainsKey(it.EnvName + ":" + parts[0] + ":" + parts[1]))
                            {
                                envsNeedingCache.Add(it.EnvName);
                            }
                        }
                    }
                }

                if (activeEnvs.Count > 0 &&
                    ((nowUtc - _lastTerminalRefreshUtc).TotalSeconds >= 30 || _lastTerminalRefreshUtc == DateTime.MinValue))
                {
                    _lastTerminalRefreshUtc = nowUtc;
                    await RefreshTerminalsAsync(activeEnvs.ToList()).ConfigureAwait(false);
                }
                else if (envsNeedingCache.Count > 0)
                {
                    await RefreshTerminalsAsync(envsNeedingCache.ToList()).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _pollRunning, 0);
            }
        }

        private async Task RefreshTerminalsAsync(List<string> targetEnvs)
        {
            try
            {
                var tasks = new List<Task<KeyValuePair<string, List<TerminalCacheEntry>>>>();
                foreach (string env in targetEnvs)
                {
                    string captured = env;
                    tasks.Add(Task.Run(async () =>
                    {
                        var list = await FetchEnvTerminalsAsync(captured, false).ConfigureAwait(false);
                        return new KeyValuePair<string, List<TerminalCacheEntry>>(captured, list);
                    }));
                }
                var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                lock (_lock)
                {
                    foreach (var kv in results)
                    {
                        if (kv.Value == null) continue;
                        // P1-3: Prune old terminal entries for this env before inserting fresh handles
                        string prefix = kv.Key + ":";
                        var oldKeys = _terminalByPane.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
                        foreach (var okKey in oldKeys) _terminalByPane.Remove(okKey);

                        foreach (var t in kv.Value)
                        {
                            if (!string.IsNullOrEmpty(t.TabId) && !string.IsNullOrEmpty(t.LeafId))
                            {
                                string key = t.EnvName + ":" + t.TabId + ":" + t.LeafId;
                                _terminalByPane[key] = t;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private bool TryLoadBridgeEndpoint(out int port, out string token)
        {
            port = 0;
            token = "";
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string bridgePath = Path.Combine(localAppData, "oi", "bridge.json");
                if (!File.Exists(bridgePath)) return false;

                DateTime mtime = File.GetLastWriteTimeUtc(bridgePath);
                lock (_bridgeLock)
                {
                    if (mtime == _bridgeFileMtimeUtc && _bridgePort > 0 && !string.IsNullOrEmpty(_bridgeToken))
                    {
                        port = _bridgePort;
                        token = _bridgeToken;
                        return true;
                    }
                }

                string raw = File.ReadAllText(bridgePath, Encoding.UTF8);
                var ser = new JavaScriptSerializer();
                var dict = ser.Deserialize<Dictionary<string, object>>(raw);
                if (dict == null) return false;
                int p = (int)GetLong(dict, "port");
                string t = GetString(dict, "token");
                if (p <= 0 || string.IsNullOrEmpty(t)) return false;

                lock (_bridgeLock)
                {
                    _bridgeFileMtimeUtc = mtime;
                    _bridgePort = p;
                    _bridgeToken = t;
                }
                port = p;
                token = t;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void InvalidateBridgeCache()
        {
            lock (_bridgeLock)
            {
                _bridgeFileMtimeUtc = DateTime.MinValue;
                _bridgePort = 0;
                _bridgeToken = "";
            }
        }

        private async Task<bool> TryFocusViaBridgeAsync(AgentItem item, string terminalHandle)
        {
            int port;
            string token;
            if (!TryLoadBridgeEndpoint(out port, out token)) return false;

            string envId = "";
            lock (_lock)
            {
                _envIds.TryGetValue(item.EnvName ?? "", out envId);
            }

            return await Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    var payload = new Dictionary<string, object>
                    {
                        { "worktreeId", item.WorktreeId ?? "" },
                        { "envName", item.EnvName ?? "" },
                        { "envId", envId ?? "" },
                        { "workspaceName", item.Workspace ?? "" },
                        { "title", item.Title ?? "" },
                        { "kind", item.Kind ?? "" },
                        { "terminalHandle", terminalHandle ?? "" },
                        { "paneKey", item.PaneKey ?? "" }
                    };
                    var ser = new JavaScriptSerializer();
                    byte[] bodyBytes = Encoding.UTF8.GetBytes(ser.Serialize(payload));

                    var req = (HttpWebRequest)WebRequest.Create(string.Format("http://127.0.0.1:{0}/focus", port));
                    req.Method = "POST";
                    req.Proxy = null;
                    req.KeepAlive = true;
                    req.Timeout = 450;
                    req.ReadWriteTimeout = 450;
                    req.ContentType = "application/json; charset=utf-8";
                    req.ContentLength = bodyBytes.Length;
                    req.Headers["X-Oi-Token"] = token;

                    using (var reqStream = req.GetRequestStream())
                    {
                        reqStream.Write(bodyBytes, 0, bodyBytes.Length);
                    }

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string text = sr.ReadToEnd();
                        sw.Stop();
                        var resDict = ser.Deserialize<Dictionary<string, object>>(text);
                        if (resDict != null && GetBool(resDict, "ok"))
                        {
                            Log(string.Format("bridge env={0} method={1} ms={2}", item.EnvName, GetString(resDict, "method"), sw.ElapsedMilliseconds));
                            return true;
                        }
                    }
                }
                catch (WebException wex)
                {
                    sw.Stop();
                    using (var httpResp = wex.Response as HttpWebResponse)
                    {
                        if (httpResp == null || httpResp.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            InvalidateBridgeCache();
                        }
                    }
                }
                catch { }
                return false;
            }).ConfigureAwait(false);
        }

        private class WorkspaceWaitResult
        {
            public bool Matched;
            public bool Already;
        }

        private async Task<WorkspaceWaitResult> WaitForWorkspaceViaBridgeAsync(AgentItem item, int timeoutMs, CancellationToken ct)
        {
            int port;
            string token;
            if (!TryLoadBridgeEndpoint(out port, out token)) return new WorkspaceWaitResult();

            string envId = "";
            lock (_lock)
            {
                _envIds.TryGetValue(item.EnvName ?? "", out envId);
            }

            return await Task.Run(() =>
            {
                HttpWebRequest req = null;
                CancellationTokenRegistration reg = default(CancellationTokenRegistration);
                try
                {
                    if (ct.IsCancellationRequested) return new WorkspaceWaitResult();
                    var payload = new Dictionary<string, object>
                    {
                        { "worktreeId", item.WorktreeId ?? "" },
                        { "envName", item.EnvName ?? "" },
                        { "envId", envId ?? "" },
                        { "workspaceName", item.Workspace ?? "" },
                        { "timeoutMs", timeoutMs }
                    };
                    var ser = new JavaScriptSerializer();
                    byte[] bodyBytes = Encoding.UTF8.GetBytes(ser.Serialize(payload));

                    req = (HttpWebRequest)WebRequest.Create(string.Format("http://127.0.0.1:{0}/wait-workspace", port));
                    req.Method = "POST";
                    req.Proxy = null;
                    req.KeepAlive = true;
                    req.Timeout = timeoutMs + 300;
                    req.ReadWriteTimeout = timeoutMs + 300;
                    req.ContentType = "application/json; charset=utf-8";
                    req.ContentLength = bodyBytes.Length;
                    req.Headers["X-Oi-Token"] = token;

                    HttpWebRequest capturedReq = req;
                    reg = ct.Register(() => { try { capturedReq.Abort(); } catch { } });

                    using (var reqStream = req.GetRequestStream())
                    {
                        reqStream.Write(bodyBytes, 0, bodyBytes.Length);
                    }

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string text = sr.ReadToEnd();
                        var resDict = ser.Deserialize<Dictionary<string, object>>(text);
                        return new WorkspaceWaitResult
                        {
                            Matched = resDict != null && GetBool(resDict, "matched"),
                            Already = resDict != null && GetBool(resDict, "already")
                        };
                    }
                }
                catch (WebException wex)
                {
                    using (var httpResp = wex.Response as HttpWebResponse)
                    {
                        if (httpResp == null && !ct.IsCancellationRequested)
                        {
                            InvalidateBridgeCache();
                        }
                        else if (httpResp != null && httpResp.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            InvalidateBridgeCache();
                        }
                    }
                    return new WorkspaceWaitResult();
                }
                catch
                {
                    return new WorkspaceWaitResult();
                }
                finally
                {
                    reg.Dispose();
                }
            }).ConfigureAwait(false);
        }

        private bool CanUseSidebarUia(AgentItem item)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.Workspace))
                return false;

            string t = item.Title.Trim();
            string w = item.Workspace.Trim();
            lock (_lock)
            {
                foreach (var kv in _lastRawItemsByEnv)
                {
                    if (kv.Value == null) continue;
                    foreach (var other in kv.Value)
                    {
                        if (other == null || other.UniqueKey == item.UniqueKey) continue;
                        if (string.Equals((other.Title ?? "").Trim(), t, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals((other.Workspace ?? "").Trim(), w, StringComparison.OrdinalIgnoreCase))
                        {
                            // Sidebar row label omits hostname, so do not guess if another host shares (title, workspace)
                            if (!string.Equals(other.EnvName, item.EnvName, StringComparison.OrdinalIgnoreCase))
                                return false;
                            if (string.Equals(other.AgentName ?? "", item.AgentName ?? "", StringComparison.OrdinalIgnoreCase))
                                return false;
                        }
                    }
                }
            }
            return true;
        }

        public async Task<bool> FocusSessionAsync(AgentItem item)
        {
            if (item == null) return false;
            int mySeq = Interlocked.Increment(ref _focusSeq);
            MarkItemSeen(item.UniqueKey);

            string fgBefore = Win32Native.GetForegroundProcessName();
            IntPtr orcaHwnd = Win32Native.FindOrcaMainWindow();
            bool orcaAlreadyActive = Win32Native.IsOrcaForegroundAndVisible();
            bool isRemote = item.EnvName != "local";
            bool isChat = string.Equals(item.Kind, "chat", StringComparison.OrdinalIgnoreCase);
            bool canUseSidebarUia = CanUseSidebarUia(item);
            int fallbackMs = isRemote ? 1400 : 350;
            int raised = orcaAlreadyActive ? 1 : 0;
            bool shielded = false;
            int dipCount = 0;
            CancellationTokenSource dipWatchCts = null;
            CancellationTokenSource wsWaitCts = null;
            var fallbackCts = new CancellationTokenSource();

            if (!orcaAlreadyActive)
            {
                var unusedFallback = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(fallbackMs, fallbackCts.Token).ConfigureAwait(false);
                        if (Volatile.Read(ref _focusSeq) == mySeq && Interlocked.CompareExchange(ref raised, 1, 0) == 0)
                        {
                            bool rOk = Win32Native.RaiseOrcaWindow();
                            Log(string.Format("raise-fallback env={0} ok={1} fgAfter={2}", item.EnvName, rOk, Win32Native.GetForegroundProcessName()));
                        }
                    }
                    catch { }
                });
            }

            try
            {
                TerminalCacheEntry cachedEntry = null;
                string lookupKey = "";
                string tabId = "";
                string leafId = "";
                if (item.Kind == "terminal" && !string.IsNullOrEmpty(item.PaneKey))
                {
                    string[] parts = item.PaneKey.Split(':');
                    if (parts.Length == 2)
                    {
                        tabId = parts[0];
                        leafId = parts[1];
                        lookupKey = item.EnvName + ":" + tabId + ":" + leafId;
                        lock (_lock)
                        {
                            _terminalByPane.TryGetValue(lookupKey, out cachedEntry);
                        }
                    }
                }

                // Fast Path 1A: Local chat sessions (Orca CLI/Plugin API only opens workspace, not specific chat tabs)
                if (!isRemote && isChat)
                {
                    if (orcaHwnd != IntPtr.Zero && Win32Native.IsIconic(orcaHwnd))
                    {
                        if (Volatile.Read(ref _focusSeq) == mySeq && Interlocked.CompareExchange(ref raised, 1, 0) == 0)
                        {
                            Win32Native.RaiseOrcaWindow();
                            await Task.Delay(80).ConfigureAwait(false);
                        }
                    }

                    if (orcaHwnd != IntPtr.Zero && canUseSidebarUia)
                    {
                        var sideRes = await OrcaUiaNavigator.TryFocusItemAsync(
                            orcaHwnd, item, true, false, false, () => Volatile.Read(ref _focusSeq) == mySeq, 700).ConfigureAwait(false);
                        if (sideRes.Ok)
                        {
                            fallbackCts.Cancel();
                            bool raiseOk = true;
                            if (Volatile.Read(ref _focusSeq) == mySeq && Interlocked.CompareExchange(ref raised, 1, 0) == 0)
                            {
                                await Task.Delay(25).ConfigureAwait(false);
                                if (Volatile.Read(ref _focusSeq) == mySeq)
                                {
                                    raiseOk = Win32Native.RaiseOrcaWindow();
                                }
                            }
                            Log(string.Format("uia-local-chat via={0} title={1} ms={2} fgBefore={3} raiseOk={4} fgAfter={5}",
                                sideRes.Via, item.Title, sideRes.ElapsedMs, fgBefore, raiseOk, Win32Native.GetForegroundProcessName()));
                            return true;
                        }
                    }

                    // Fallback when sidebar is collapsed: open workspace via bridge, then click the exact top tab via UIA
                    bool bridgedChat = await TryFocusViaBridgeAsync(item, "").ConfigureAwait(false);
                    bool tabClicked = false;
                    if (orcaHwnd != IntPtr.Zero && Volatile.Read(ref _focusSeq) == mySeq)
                    {
                        var tabRes = await OrcaUiaNavigator.TryFocusItemAsync(
                            orcaHwnd, item, false, true, false, () => Volatile.Read(ref _focusSeq) == mySeq, 700).ConfigureAwait(false);
                        if (!tabRes.Ok && bridgedChat && Volatile.Read(ref _focusSeq) == mySeq)
                        {
                            await Task.Delay(110).ConfigureAwait(false);
                            if (Volatile.Read(ref _focusSeq) == mySeq)
                            {
                                tabRes = await OrcaUiaNavigator.TryFocusItemAsync(
                                    orcaHwnd, item, false, true, false, () => Volatile.Read(ref _focusSeq) == mySeq, 700).ConfigureAwait(false);
                            }
                        }
                        if (tabRes.Ok)
                        {
                            tabClicked = true;
                            Log(string.Format("uia-local-tab title={0} ms={1}", item.Title, tabRes.ElapsedMs));
                        }
                    }

                    if (bridgedChat || tabClicked)
                    {
                        fallbackCts.Cancel();
                        if (Volatile.Read(ref _focusSeq) == mySeq && Interlocked.CompareExchange(ref raised, 1, 0) == 0)
                        {
                            await Task.Delay(25).ConfigureAwait(false);
                            bool rOk = Win32Native.RaiseOrcaWindow();
                            Log(string.Format("raise-local-chat ok={0} bridged={1} tab={2} fgBefore={3} fgAfter={4}",
                                rOk, bridgedChat, tabClicked, fgBefore, Win32Native.GetForegroundProcessName()));
                        }
                        return true;
                    }
                }

                // Fast Path 1B: Local terminal via companion bridge plugin (~5-15ms direct desktop switch)
                if (!isRemote && !isChat)
                {
                    bool bridged = await TryFocusViaBridgeAsync(item, cachedEntry != null ? cachedEntry.Handle : "").ConfigureAwait(false);
                    if (bridged)
                    {
                        fallbackCts.Cancel();
                        if (Volatile.Read(ref _focusSeq) == mySeq && Interlocked.CompareExchange(ref raised, 1, 0) == 0)
                        {
                            await Task.Delay(25).ConfigureAwait(false);
                            bool rOk = Win32Native.RaiseOrcaWindow();
                            Log(string.Format("raise-local ok={0} fgBefore={1} fgAfter={2}", rOk, fgBefore, Win32Native.GetForegroundProcessName()));
                        }
                        return true;
                    }
                }

                // Fast Path 1C: Remote (or unbridged local) sidebar UIA direct invoke — zero SSH latency & zero focus-blink
                if (orcaHwnd != IntPtr.Zero && !Win32Native.IsIconic(orcaHwnd) && canUseSidebarUia)
                {
                    bool requireOnScreen = !isChat;
                    var uiaRes = await OrcaUiaNavigator.TryFocusItemAsync(
                        orcaHwnd, item, true, false, requireOnScreen, () => Volatile.Read(ref _focusSeq) == mySeq, 700).ConfigureAwait(false);
                    if (uiaRes.Ok)
                    {
                        fallbackCts.Cancel();
                        bool raiseOk = true;
                        if (Volatile.Read(ref _focusSeq) == mySeq && Interlocked.CompareExchange(ref raised, 1, 0) == 0)
                        {
                            await Task.Delay(25).ConfigureAwait(false);
                            if (Volatile.Read(ref _focusSeq) == mySeq)
                            {
                                raiseOk = Win32Native.RaiseOrcaWindow();
                            }
                        }
                        Log(string.Format("uia-fast env={0} via={1} title={2} ms={3} fgBefore={4} raiseOk={5} fgAfter={6}",
                            item.EnvName, uiaRes.Via, item.Title, uiaRes.ElapsedMs, fgBefore, raiseOk, Win32Native.GetForegroundProcessName()));
                        return true;
                    }
                }

                // Path 2: Priority CLI express lane (bypasses background poll _cliGate)
                Task<WorkspaceWaitResult> wsWaitTask = null;
                if (isRemote)
                {
                    wsWaitCts = new CancellationTokenSource();
                    wsWaitTask = WaitForWorkspaceViaBridgeAsync(item, 1300, wsWaitCts.Token);
                }

                // P0-1: Capture Orca's current pixels on a BACKGROUND thread (never blocking UI thread/hooks),
                // then show the on-demand click-through crossfade shield while remote terminal switch runs.
                if (isRemote && orcaAlreadyActive && orcaHwnd != IntPtr.Zero && EngageShieldFrameHandler != null)
                {
                    CapturedWindowFrame captured = await TransitionShieldWindow.CaptureFrameAsync(orcaHwnd).ConfigureAwait(false);
                    if (captured != null && Volatile.Read(ref _focusSeq) == mySeq)
                    {
                        shielded = EngageShieldFrameHandler(captured);
                        if (shielded)
                        {
                            dipWatchCts = new CancellationTokenSource();
                            var watchToken = dipWatchCts.Token;
                            var unusedWatch = Task.Run(async () =>
                            {
                                try
                                {
                                    while (!watchToken.IsCancellationRequested)
                                    {
                                        if (!Win32Native.IsWindowVisible(orcaHwnd) ||
                                            Win32Native.IsIconic(orcaHwnd) ||
                                            Win32Native.GetForegroundWindow() != orcaHwnd)
                                        {
                                            Interlocked.Increment(ref dipCount);
                                        }
                                        await Task.Delay(20, watchToken).ConfigureAwait(false);
                                    }
                                }
                                catch { }
                            });
                        }
                    }
                }

                if (item.Kind == "terminal" && !string.IsNullOrEmpty(lookupKey))
                {
                    TerminalCacheEntry entry = cachedEntry;
                    bool cacheHit = entry != null;

                    if (entry == null)
                    {
                        var fresh = await FetchEnvTerminalsAsync(item.EnvName, true).ConfigureAwait(false);
                        if (fresh != null)
                        {
                            entry = fresh.FirstOrDefault(t => t.TabId == tabId && t.LeafId == leafId);
                            if (entry != null)
                            {
                                lock (_lock) { _terminalByPane[lookupKey] = entry; }
                            }
                        }
                    }

                    if (entry != null && !string.IsNullOrEmpty(entry.Handle))
                    {
                        var args = BuildTerminalSwitchArgs(isRemote, item.EnvName, entry.Handle);
                        var sw = Stopwatch.StartNew();
                        var res = await RunOrcaJsonAsync(args, 5000, true).ConfigureAwait(false);
                        sw.Stop();
                        bool ok = res != null && GetBool(res, "ok");

                        // P1-3: If a cached handle went stale, evict it, refresh once, and retry exact pane switch
                        if (!ok && cacheHit)
                        {
                            lock (_lock) { _terminalByPane.Remove(lookupKey); }
                            var fresh = await FetchEnvTerminalsAsync(item.EnvName, true).ConfigureAwait(false);
                            if (fresh != null)
                            {
                                var retryEntry = fresh.FirstOrDefault(t => t.TabId == tabId && t.LeafId == leafId);
                                if (retryEntry != null && !string.IsNullOrEmpty(retryEntry.Handle))
                                {
                                    lock (_lock) { _terminalByPane[lookupKey] = retryEntry; }
                                    args = BuildTerminalSwitchArgs(isRemote, item.EnvName, retryEntry.Handle);
                                    sw.Restart();
                                    res = await RunOrcaJsonAsync(args, 5000, true).ConfigureAwait(false);
                                    sw.Stop();
                                    ok = res != null && GetBool(res, "ok");
                                }
                            }
                        }

                        var resultDict = GetDict(res, "result");
                        var focusDict = GetDict(resultDict, "focus");
                        bool navigated = focusDict == null || GetBool(focusDict, "navigated");

                        bool wsMatched = false;
                        bool wsAlready = false;
                        long wsWaitExtraMs = 0;
                        if (ok && wsWaitTask != null)
                        {
                            var swWait = Stopwatch.StartNew();
                            var done = await Task.WhenAny(wsWaitTask, Task.Delay(450)).ConfigureAwait(false);
                            swWait.Stop();
                            wsWaitExtraMs = swWait.ElapsedMilliseconds;
                            if (done == wsWaitTask && wsWaitTask.Result != null)
                            {
                                wsMatched = wsWaitTask.Result.Matched;
                                wsAlready = wsWaitTask.Result.Already;
                            }
                            else if (wsWaitCts != null)
                            {
                                wsWaitCts.Cancel();
                            }
                        }

                        fallbackCts.Cancel();
                        bool isLatest = Volatile.Read(ref _focusSeq) == mySeq;
                        bool raiseOk = true;
                        if (ok && isLatest && shielded)
                        {
                            int settleMs = (wsMatched && !wsAlready) ? 70 : 220;
                            await Task.Delay(settleMs).ConfigureAwait(false);
                            if (Volatile.Read(ref _focusSeq) == mySeq && !Win32Native.IsOrcaForegroundAndVisible())
                            {
                                raiseOk = Win32Native.RaiseOrcaWindow();
                            }
                        }
                        else if (ok && isLatest && Interlocked.CompareExchange(ref raised, 1, 0) == 0)
                        {
                            await Task.Delay(wsMatched ? 25 : 40).ConfigureAwait(false);
                            if (Volatile.Read(ref _focusSeq) == mySeq)
                            {
                                raiseOk = Win32Native.RaiseOrcaWindow();
                            }
                        }

                        if (ok && !navigated && Volatile.Read(ref _focusSeq) == mySeq)
                        {
                            var retryRes = await RunOrcaJsonAsync(args, 5000, true).ConfigureAwait(false);
                            var rDict = GetDict(retryRes, "result");
                            var fDict = GetDict(rDict, "focus");
                            bool retryNav = fDict == null || GetBool(fDict, "navigated");
                            Log(string.Format("switch-retry env={0} nav={1}", item.EnvName, retryNav));
                        }

                        if (dipWatchCts != null) dipWatchCts.Cancel();
                        if (shielded)
                        {
                            shielded = false;
                            if (Volatile.Read(ref _focusSeq) == mySeq && ReleaseShieldHandler != null) ReleaseShieldHandler();
                        }

                        Log(string.Format("switch env={0} ok={1} nav={2} ms={3} wsMatch={4}(alr={5},+{6}ms) dips={7} cache={8} fgBefore={9} raiseOk={10} fgAfter={11}",
                            item.EnvName, ok, navigated, sw.ElapsedMilliseconds, wsMatched, wsAlready, wsWaitExtraMs, Volatile.Read(ref dipCount), cacheHit, fgBefore, raiseOk, Win32Native.GetForegroundProcessName()));
                        if (ok) return true;
                    }
                }

                if (!string.IsNullOrEmpty(item.WorktreeId))
                {
                    var args = new List<string> { "worktree", "activate", "--worktree", "id:" + item.WorktreeId };
                    if (isRemote)
                    {
                        args.Add("--environment");
                        args.Add(item.EnvName);
                    }
                    args.Add("--json");
                    var sw = Stopwatch.StartNew();
                    var actRes = await RunOrcaJsonAsync(args.ToArray(), 5000, true).ConfigureAwait(false);
                    sw.Stop();
                    fallbackCts.Cancel();
                    bool raiseOk = true;
                    if (Volatile.Read(ref _focusSeq) == mySeq && Interlocked.CompareExchange(ref raised, 1, 0) == 0)
                    {
                        await Task.Delay(35).ConfigureAwait(false);
                        if (Volatile.Read(ref _focusSeq) == mySeq)
                        {
                            raiseOk = Win32Native.RaiseOrcaWindow();
                        }
                    }
                    Log(string.Format("activate env={0} ok={1} ms={2} fgBefore={3} raiseOk={4} fgAfter={5}",
                        item.EnvName, actRes != null && GetBool(actRes, "ok"), sw.ElapsedMilliseconds, fgBefore, raiseOk, Win32Native.GetForegroundProcessName()));
                    return true;
                }
            }
            catch { }
            finally
            {
                if (wsWaitCts != null)
                {
                    try { wsWaitCts.Cancel(); } catch { }
                    wsWaitCts.Dispose();
                }
                if (dipWatchCts != null)
                {
                    try { dipWatchCts.Cancel(); } catch { }
                    dipWatchCts.Dispose();
                }
                if (shielded && Volatile.Read(ref _focusSeq) == mySeq && ReleaseShieldHandler != null)
                {
                    ReleaseShieldHandler();
                }
                fallbackCts.Cancel();
                fallbackCts.Dispose();
                if (Volatile.Read(ref _focusSeq) == mySeq && Interlocked.CompareExchange(ref raised, 1, 0) == 0)
                {
                    Win32Native.RaiseOrcaWindow();
                }
            }
            return false;
        }

        private static string[] BuildTerminalSwitchArgs(bool isRemote, string envName, string handle)
        {
            var args = new List<string> { "terminal", "switch" };
            if (isRemote)
            {
                args.Add("--environment");
                args.Add(envName);
            }
            args.Add("--terminal");
            args.Add(handle);
            args.Add("--json");
            return args.ToArray();
        }

        private class EnvPollResult
        {
            public string EnvName;
            public bool Ok;
            public List<AgentItem> Items;
        }

        private async Task<EnvPollResult> PollEnvAgentsAsync(string envName)
        {
            var args = envName == "local"
                ? new[] { "agent", "list", "--json" }
                : new[] { "agent", "list", "--environment", envName, "--json" };

            var dict = await RunOrcaJsonAsync(args, 5000, false).ConfigureAwait(false);
            if (dict == null || !GetBool(dict, "ok")) return new EnvPollResult { EnvName = envName, Ok = false };

            var items = new List<AgentItem>();
            var result = GetDict(dict, "result");
            var agents = GetList(result, "agents");
            if (agents != null)
            {
                DateTime nowUtc = DateTime.UtcNow;
                foreach (var obj in agents)
                {
                    var a = obj as Dictionary<string, object>;
                    if (a == null) continue;
                    string sid = GetString(a, "orcaSessionId");
                    if (string.IsNullOrEmpty(sid)) continue;

                    string rawState = GetString(a, "state").ToLowerInvariant();
                    if (string.IsNullOrEmpty(rawState)) rawState = "done";

                    items.Add(new AgentItem
                    {
                        UniqueKey = envName + ":" + sid,
                        EnvName = envName,
                        OrcaSessionId = sid,
                        Kind = GetString(a, "kind"),
                        AgentName = GetString(a, "agent"),
                        RawState = rawState,
                        Workspace = GetString(a, "workspace"),
                        Title = GetString(a, "title"),
                        WorktreeId = GetString(a, "worktreeId"),
                        PaneKey = GetString(a, "paneKey"),
                        UpdatedAtMs = GetLong(a, "updatedAt"),
                        LastChangedUtc = nowUtc
                    });
                }
            }
            return new EnvPollResult { EnvName = envName, Ok = true, Items = items };
        }

        private async Task<List<TerminalCacheEntry>> FetchEnvTerminalsAsync(string envName, bool bypassGate)
        {
            var args = envName == "local"
                ? new[] { "terminal", "list", "--json" }
                : new[] { "terminal", "list", "--environment", envName, "--json" };

            var dict = await RunOrcaJsonAsync(args, 5000, bypassGate).ConfigureAwait(false);
            if (dict == null || !GetBool(dict, "ok")) return null;

            var list = new List<TerminalCacheEntry>();
            var result = GetDict(dict, "result");
            var terms = GetList(result, "terminals");
            if (terms != null)
            {
                foreach (var obj in terms)
                {
                    var t = obj as Dictionary<string, object>;
                    if (t == null) continue;
                    string handle = GetString(t, "handle");
                    if (string.IsNullOrEmpty(handle)) continue;
                    list.Add(new TerminalCacheEntry
                    {
                        EnvName = envName,
                        Handle = handle,
                        TabId = GetString(t, "tabId"),
                        LeafId = GetString(t, "leafId"),
                        WorktreeId = GetString(t, "worktreeId"),
                        WorktreePath = GetString(t, "worktreePath")
                    });
                }
            }
            return list;
        }

        private static List<string> ParseConnectedEnvironments(Dictionary<string, object> dict, out Dictionary<string, string> envIds)
        {
            var envs = new List<string>();
            envIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var result = GetDict(dict, "result");
            var hosts = GetList(result, "hosts");
            if (hosts == null) return envs;

            // P1-2: Distinguish "no ssh entries exist at all" vs "ssh entries exist and all are disconnected"
            bool hasAnySsh = false;
            var connectedSsh = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var obj in hosts)
            {
                var h = obj as Dictionary<string, object>;
                if (h == null) continue;
                if (GetString(h, "kind") == "ssh")
                {
                    hasAnySsh = true;
                    if (GetBool(h, "connected"))
                    {
                        string name = GetString(h, "name");
                        if (!string.IsNullOrEmpty(name)) connectedSsh.Add(name);
                    }
                }
            }

            foreach (var obj in hosts)
            {
                var h = obj as Dictionary<string, object>;
                if (h == null) continue;
                if (GetString(h, "kind") == "environment")
                {
                    string name = GetString(h, "name");
                    string id = GetString(h, "id");
                    if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(id))
                    {
                        envIds[name] = id;
                    }
                    if (!string.IsNullOrEmpty(name) && (!hasAnySsh || connectedSsh.Contains(name)))
                    {
                        if (!envs.Contains(name)) envs.Add(name);
                    }
                }
            }
            return envs;
        }

        // P0-4: Fully asynchronous, bounded-timeout process runner (zero ThreadPool blocking,
        // zero parameterless WaitForExit() deadlock on inherited stdout/stderr handles).
        private async Task<Dictionary<string, object>> RunOrcaJsonAsync(string[] args, int timeoutMs, bool bypassGate)
        {
            if (!bypassGate) await _cliGate.WaitAsync().ConfigureAwait(false);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = _orcaBin,
                    Arguments = BuildArgs(args),
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    CreateNoWindow = true
                };

                using (var p = new Process { StartInfo = psi, EnableRaisingEvents = true })
                {
                    var exitedTcs = new TaskCompletionSource<bool>();
                    var outEofTcs = new TaskCompletionSource<bool>();
                    var errEofTcs = new TaskCompletionSource<bool>();
                    var sbOut = new StringBuilder();
                    var sbLock = new object();

                    p.Exited += (s, e) => exitedTcs.TrySetResult(true);
                    p.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data == null)
                        {
                            outEofTcs.TrySetResult(true);
                        }
                        else
                        {
                            lock (sbLock) { sbOut.AppendLine(e.Data); }
                        }
                    };
                    p.ErrorDataReceived += (s, e) =>
                    {
                        if (e.Data == null) errEofTcs.TrySetResult(true);
                    };

                    if (!p.Start()) return null;
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    if (p.HasExited) exitedTcs.TrySetResult(true);

                    var allDone = Task.WhenAll(exitedTcs.Task, outEofTcs.Task, errEofTcs.Task);
                    var completed = await Task.WhenAny(allDone, Task.Delay(timeoutMs)).ConfigureAwait(false);
                    if (completed != allDone)
                    {
                        try { p.CancelOutputRead(); } catch { }
                        try { p.CancelErrorRead(); } catch { }
                        try { if (!p.HasExited) p.Kill(); } catch { }
                        return null;
                    }

                    string stdout;
                    lock (sbLock) { stdout = sbOut.ToString(); }
                    if (string.IsNullOrEmpty(stdout)) return null;

                    var ser = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
                    return ser.Deserialize<Dictionary<string, object>>(stdout);
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (!bypassGate) _cliGate.Release();
            }
        }

        // P0-3: Strict Windows CommandLineToArgvW-compliant escaping (handles trailing backslashes,
        // backslash+quote sequences, and strips control characters \0/\r/\n).
        private static string BuildArgs(string[] args)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(QuoteWin32Arg(args[i] ?? ""));
            }
            return sb.ToString();
        }

        private static string QuoteWin32Arg(string arg)
        {
            if (arg.IndexOf('\0') >= 0 || arg.IndexOf('\r') >= 0 || arg.IndexOf('\n') >= 0)
            {
                arg = arg.Replace("\0", "").Replace("\r", " ").Replace("\n", " ");
            }
            if (arg.Length == 0) return "\"\"";
            bool needsQuotes = false;
            for (int i = 0; i < arg.Length; i++)
            {
                char c = arg[i];
                if (c == ' ' || c == '\t' || c == '"')
                {
                    needsQuotes = true;
                    break;
                }
            }
            if (!needsQuotes) return arg;

            var sb = new StringBuilder(arg.Length + 8);
            sb.Append('"');
            int backslashes = 0;
            for (int i = 0; i < arg.Length; i++)
            {
                char c = arg[i];
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v as Dictionary<string, object>;
            return null;
        }

        private static object[] GetList(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v))
            {
                var arr = v as object[];
                if (arr != null) return arr;
                var list = v as System.Collections.ArrayList;
                if (list != null) return list.ToArray();
            }
            return null;
        }

        private static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return v.ToString();
            return "";
        }

        private static bool GetBool(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v is bool) return (bool)v;
            return false;
        }

        private static long GetLong(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return 0;
            try { return Convert.ToInt64(v); }
            catch { return 0; }
        }
    }
}
