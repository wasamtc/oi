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
        private readonly string _orcaBin;
        private readonly AppSettings _settings;
        private readonly object _lock = new object();
        private readonly SemaphoreSlim _cliGate = new SemaphoreSlim(3, 3);

        private List<string> _remoteEnvs = new List<string>();
        private Dictionary<string, string> _envIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private DateTime _lastHostRefreshUtc = DateTime.MinValue;
        private DateTime _lastTerminalRefreshUtc = DateTime.MinValue;

        private readonly object _bridgeLock = new object();
        private DateTime _bridgeFileMtimeUtc = DateTime.MinValue;
        private int _bridgePort = 0;
        private string _bridgeToken = "";

        private readonly Dictionary<string, string> _prevStates = new Dictionary<string, string>();
        private readonly Dictionary<string, DateTime> _completedAtUtc = new Dictionary<string, DateTime>();
        private readonly HashSet<string> _unreadAlerts = new HashSet<string>();
        private readonly Dictionary<string, long> _dismissedDone = new Dictionary<string, long>();
        private Dictionary<string, TerminalCacheEntry> _terminalByPane = new Dictionary<string, TerminalCacheEntry>();

        private AlertKind _activeAlert = AlertKind.None;
        private string _alertSummary = "";
        private AgentItem _alertTarget = null;
        private DateTime _alertExpiresUtc = DateTime.MinValue;
        private SnapshotState _lastEmittedSnapshot = new SnapshotState();
        private bool _initialized = false;
        private int _pollRunning = 0;

        public event Action<SnapshotState> SnapshotUpdated;
        public event Action<AlertKind, string, AgentItem> AlertTriggered;
        public Func<IntPtr, bool> EngageShieldHandler;
        public Action ReleaseShieldHandler;

        public OrcaService(AppSettings settings)
        {
            _settings = settings;
            _orcaBin = ResolveOrcaBin();
            Log("oi started; orcaBin=" + _orcaBin);
        }

        private static void Log(string msg)
        {
            try
            {
                string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "oi.log");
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

        private static string ResolveOrcaBin()
        {
            string envCmd = Environment.GetEnvironmentVariable("ORCA_CLI_COMMAND");
            if (!string.IsNullOrEmpty(envCmd) && File.Exists(envCmd)) return envCmd;

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string candidate = Path.Combine(localAppData, "Programs", "orca", "resources", "bin", "orca.exe");
            if (File.Exists(candidate)) return candidate;
            return "orca.exe";
        }

        public void DismissActiveAlert()
        {
            SnapshotState snapCopy = null;
            lock (_lock)
            {
                if (_alertTarget != null) _unreadAlerts.Remove(_alertTarget.UniqueKey);
                _activeAlert = AlertKind.None;
                _alertSummary = "";
                _alertTarget = null;
                _alertExpiresUtc = DateTime.MinValue;
                snapCopy = CloneSnapshotWithCurrentAlert(_lastEmittedSnapshot);
            }
            EmitSnapshot(snapCopy);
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

        public void TriggerPollNow()
        {
            if (Volatile.Read(ref _pollRunning) != 0) return;
            Task.Run(() => PollOnceAsync());
        }

        public async Task PollOnceAsync()
        {
            if (Interlocked.CompareExchange(ref _pollRunning, 1, 0) != 0) return;
            try
            {
                DateTime nowUtc = DateTime.UtcNow;
                long nowMs = (long)(nowUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;

                bool orcaReachable = true;
                if ((nowUtc - _lastHostRefreshUtc).TotalSeconds >= 20 || _lastHostRefreshUtc == DateTime.MinValue)
                {
                    var hostJson = await RunOrcaJsonAsync(new[] { "host", "list", "--json" }, 4500);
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

                var tasks = new List<Task<EnvPollResult>>();
                tasks.Add(PollEnvAgentsAsync("local"));
                foreach (string env in envsCopy)
                {
                    tasks.Add(PollEnvAgentsAsync(env));
                }

                var results = await Task.WhenAll(tasks);

                bool anyOk = false;
                var allRawItems = new List<AgentItem>();
                foreach (var r in results)
                {
                    if (r.Ok) anyOk = true;
                    if (r.Items != null) allRawItems.AddRange(r.Items);
                }
                if (!anyOk) orcaReachable = false;

                int retentionMin = _settings.DoneRetentionMinutes > 0 ? _settings.DoneRetentionMinutes : 5;
                long retentionMs = (long)retentionMin * 60L * 1000L;

                AlertKind newAlertKind = AlertKind.None;
                string newAlertText = "";
                AgentItem newAlertTarget = null;

                var visibleItems = new List<AgentItem>();
                var activeEnvs = new HashSet<string>();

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

                    var staleKeys = _prevStates.Keys.Where(k => !currentKeys.Contains(k)).ToList();
                    foreach (var k in staleKeys)
                    {
                        _prevStates.Remove(k);
                        _unreadAlerts.Remove(k);
                        _completedAtUtc.Remove(k);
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
                }

                visibleItems.Sort((a, b) =>
                {
                    int c = ((int)a.StateKind).CompareTo((int)b.StateKind);
                    if (c != 0) return c;
                    return b.UpdatedAtMs.CompareTo(a.UpdatedAtMs);
                });

                var snap = new SnapshotState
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

                lock (_lock) { _lastEmittedSnapshot = snap; }

                EmitSnapshot(snap);

                if (newAlertKind != AlertKind.None)
                {
                    var alertHandler = AlertTriggered;
                    if (alertHandler != null) alertHandler(newAlertKind, newAlertText, newAlertTarget);
                }

                var envsNeedingCache = new HashSet<string>();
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
                    await RefreshTerminalsAsync(activeEnvs.ToList());
                }
                else if (envsNeedingCache.Count > 0)
                {
                    await RefreshTerminalsAsync(envsNeedingCache.ToList());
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
                var tasks = new List<Task<List<TerminalCacheEntry>>>();
                foreach (string env in targetEnvs)
                {
                    tasks.Add(FetchEnvTerminalsAsync(env));
                }
                var lists = await Task.WhenAll(tasks);
                lock (_lock)
                {
                    foreach (var list in lists)
                    {
                        if (list == null) continue;
                        foreach (var t in list)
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
                    var httpResp = wex.Response as HttpWebResponse;
                    if (httpResp == null)
                    {
                        // Connection failed (bridge restarted or closed); clear cached port so next call re-reads bridge.json
                        lock (_bridgeLock)
                        {
                            _bridgeFileMtimeUtc = DateTime.MinValue;
                            _bridgePort = 0;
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

        private async Task<WorkspaceWaitResult> WaitForWorkspaceViaBridgeAsync(AgentItem item, int timeoutMs)
        {
            int port;
            string token;
            if (!TryLoadBridgeEndpoint(out port, out token)) return new WorkspaceWaitResult();

            return await Task.Run(() =>
            {
                try
                {
                    var payload = new Dictionary<string, object>
                    {
                        { "worktreeId", item.WorktreeId ?? "" },
                        { "workspaceName", item.Workspace ?? "" },
                        { "timeoutMs", timeoutMs }
                    };
                    var ser = new JavaScriptSerializer();
                    byte[] bodyBytes = Encoding.UTF8.GetBytes(ser.Serialize(payload));

                    var req = (HttpWebRequest)WebRequest.Create(string.Format("http://127.0.0.1:{0}/wait-workspace", port));
                    req.Method = "POST";
                    req.Proxy = null;
                    req.KeepAlive = true;
                    req.Timeout = timeoutMs + 300;
                    req.ReadWriteTimeout = timeoutMs + 300;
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
                        var resDict = ser.Deserialize<Dictionary<string, object>>(text);
                        return new WorkspaceWaitResult
                        {
                            Matched = resDict != null && GetBool(resDict, "matched"),
                            Already = resDict != null && GetBool(resDict, "already")
                        };
                    }
                }
                catch
                {
                    return new WorkspaceWaitResult();
                }
            }).ConfigureAwait(false);
        }

        public async Task<bool> FocusSessionAsync(AgentItem item)
        {
            if (item == null) return false;
            MarkItemSeen(item.UniqueKey);

            string fgBefore = Win32Native.GetForegroundProcessName();
            IntPtr orcaHwnd = Win32Native.FindOrcaMainWindow();
            bool orcaAlreadyActive = Win32Native.IsOrcaForegroundAndVisible();
            bool isRemote = item.EnvName != "local";
            int fallbackMs = isRemote ? 1400 : 350;
            bool raised = orcaAlreadyActive;
            bool shielded = false;
            int dipCount = 0;
            CancellationTokenSource dipWatchCts = null;
            var fallbackCts = new CancellationTokenSource();

            if (!orcaAlreadyActive)
            {
                var unusedFallback = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(fallbackMs, fallbackCts.Token).ConfigureAwait(false);
                        if (!raised)
                        {
                            raised = true;
                            bool rOk = Win32Native.RaiseOrcaWindow();
                            Log(string.Format("raise-fallback env={0} ok={1} fgAfter={2}", item.EnvName, rOk, Win32Native.GetForegroundProcessName()));
                        }
                    }
                    catch { }
                });
            }

            try
            {
                // Look up cached terminal handle (0ms)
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

                // Fast Path 1: Local Orca companion bridge plugin (~5-15ms direct desktop switch for local runtime)
                if (!isRemote)
                {
                    bool bridged = await TryFocusViaBridgeAsync(item, cachedEntry != null ? cachedEntry.Handle : "").ConfigureAwait(false);
                    if (bridged)
                    {
                        fallbackCts.Cancel();
                        if (!raised)
                        {
                            await Task.Delay(25).ConfigureAwait(false);
                            raised = true;
                            bool rOk = Win32Native.RaiseOrcaWindow();
                            Log(string.Format("raise-local ok={0} fgBefore={1} fgAfter={2}", rOk, fgBefore, Win32Native.GetForegroundProcessName()));
                        }
                        return true;
                    }
                }

                // Path 2: Priority CLI express lane (bypasses background poll _cliGate)
                // Always arm oi-bridge /wait-workspace for remote switches so we know the exact ms
                // Orca Desktop finishes switching workspaces (both when backgrounded AND when foregrounded).
                Task<WorkspaceWaitResult> wsWaitTask = isRemote
                    ? WaitForWorkspaceViaBridgeAsync(item, 1300)
                    : null;

                // When Orca is ALREADY foreground and we are running a remote terminal switch,
                // engage a pixel-perfect click-through crossfade shield over Orca's bounds so
                // Orca Desktop's Electron focus-blink never exposes windows behind Orca.
                if (isRemote && orcaAlreadyActive && orcaHwnd != IntPtr.Zero && EngageShieldHandler != null)
                {
                    shielded = EngageShieldHandler(orcaHwnd);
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
                        var args = new List<string> { "terminal", "switch" };
                        if (isRemote)
                        {
                            args.Add("--environment");
                            args.Add(item.EnvName);
                        }
                        args.Add("--terminal");
                        args.Add(entry.Handle);
                        args.Add("--json");

                        var sw = Stopwatch.StartNew();
                        var res = await RunOrcaJsonAsync(args.ToArray(), 5000, true).ConfigureAwait(false);
                        sw.Stop();
                        bool ok = res != null && GetBool(res, "ok");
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
                        }

                        fallbackCts.Cancel();
                        bool raiseOk = true;
                        if (ok && shielded)
                        {
                            // Wait briefly for Electron/xterm to finish painting & settle its focus-blink
                            // underneath the opaque shield, then ensure Orca is visible/active before crossfade.
                            int settleMs = (wsMatched && !wsAlready) ? 70 : 220;
                            await Task.Delay(settleMs).ConfigureAwait(false);
                            if (!Win32Native.IsOrcaForegroundAndVisible())
                            {
                                raiseOk = Win32Native.RaiseOrcaWindow();
                            }
                        }
                        else if (ok && !raised)
                        {
                            await Task.Delay(wsMatched ? 25 : 40).ConfigureAwait(false);
                            raised = true;
                            raiseOk = Win32Native.RaiseOrcaWindow();
                        }

                        // If Orca Desktop didn't navigate while occluded behind another app, retry switch once now that Orca is foreground
                        if (ok && !navigated)
                        {
                            var retryRes = await RunOrcaJsonAsync(args.ToArray(), 5000, true).ConfigureAwait(false);
                            var rDict = GetDict(retryRes, "result");
                            var fDict = GetDict(rDict, "focus");
                            bool retryNav = fDict == null || GetBool(fDict, "navigated");
                            Log(string.Format("switch-retry env={0} nav={1}", item.EnvName, retryNav));
                        }

                        if (dipWatchCts != null) { dipWatchCts.Cancel(); }
                        if (shielded)
                        {
                            shielded = false;
                            if (ReleaseShieldHandler != null) ReleaseShieldHandler();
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
                    if (!raised)
                    {
                        await Task.Delay(35).ConfigureAwait(false);
                        raised = true;
                        raiseOk = Win32Native.RaiseOrcaWindow();
                    }
                    Log(string.Format("activate env={0} ok={1} ms={2} fgBefore={3} raiseOk={4} fgAfter={5}",
                        item.EnvName, actRes != null && GetBool(actRes, "ok"), sw.ElapsedMilliseconds, fgBefore, raiseOk, Win32Native.GetForegroundProcessName()));
                    return true;
                }
            }
            catch { }
            finally
            {
                if (dipWatchCts != null)
                {
                    dipWatchCts.Cancel();
                    dipWatchCts.Dispose();
                }
                if (shielded && ReleaseShieldHandler != null)
                {
                    ReleaseShieldHandler();
                }
                fallbackCts.Cancel();
                fallbackCts.Dispose();
                if (!raised)
                {
                    raised = true;
                    Win32Native.RaiseOrcaWindow();
                }
            }
            return false;
        }

        private class EnvPollResult
        {
            public bool Ok;
            public List<AgentItem> Items;
        }

        private async Task<EnvPollResult> PollEnvAgentsAsync(string envName)
        {
            var args = envName == "local"
                ? new[] { "agent", "list", "--json" }
                : new[] { "agent", "list", "--environment", envName, "--json" };

            var dict = await RunOrcaJsonAsync(args, 5000);
            if (dict == null || !GetBool(dict, "ok")) return new EnvPollResult { Ok = false };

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
            return new EnvPollResult { Ok = true, Items = items };
        }

        private async Task<List<TerminalCacheEntry>> FetchEnvTerminalsAsync(string envName, bool bypassGate = false)
        {
            var args = envName == "local"
                ? new[] { "terminal", "list", "--json" }
                : new[] { "terminal", "list", "--environment", envName, "--json" };

            var dict = await RunOrcaJsonAsync(args, 5000, bypassGate);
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

            var connectedSsh = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var obj in hosts)
            {
                var h = obj as Dictionary<string, object>;
                if (h == null) continue;
                if (GetString(h, "kind") == "ssh" && GetBool(h, "connected"))
                {
                    string name = GetString(h, "name");
                    if (!string.IsNullOrEmpty(name)) connectedSsh.Add(name);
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
                    if (!string.IsNullOrEmpty(name) && (connectedSsh.Count == 0 || connectedSsh.Contains(name)))
                    {
                        if (!envs.Contains(name)) envs.Add(name);
                    }
                }
            }
            return envs;
        }

        private async Task<Dictionary<string, object>> RunOrcaJsonAsync(string[] args, int timeoutMs, bool bypassGate = false)
        {
            if (!bypassGate) await _cliGate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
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
                        using (var p = Process.Start(psi))
                        {
                            if (p == null) return null;
                            var sbOut = new StringBuilder();
                            p.OutputDataReceived += (s, e) => { if (e.Data != null) sbOut.AppendLine(e.Data); };
                            p.ErrorDataReceived += (s, e) => { };
                            p.BeginOutputReadLine();
                            p.BeginErrorReadLine();
                            if (!p.WaitForExit(timeoutMs))
                            {
                                try { p.Kill(); } catch { }
                                return null;
                            }
                            p.WaitForExit();
                            string stdout = sbOut.ToString();
                            if (string.IsNullOrEmpty(stdout)) return null;
                            var ser = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
                            return ser.Deserialize<Dictionary<string, object>>(stdout);
                        }
                    }
                    catch
                    {
                        return null;
                    }
                }).ConfigureAwait(false);
            }
            finally
            {
                if (!bypassGate) _cliGate.Release();
            }
        }

        private static string BuildArgs(string[] args)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                string a = args[i] ?? "";
                bool quote = a.Length == 0 || a.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0;
                if (!quote) sb.Append(a);
                else sb.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
            }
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
