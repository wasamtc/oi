using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;

namespace OiApp
{
    public class UiaFocusResult
    {
        public bool Ok { get; set; }
        public string Via { get; set; }
        public long ElapsedMs { get; set; }
    }

    public static class OrcaUiaNavigator
    {
        private class SidebarCandidate
        {
            public AutomationElement Element;
            public string Agent;
            public string Status;
            public bool IsOffscreen;
        }

        private static readonly string[] ExcludedPrefixes = new[]
        {
            "关闭", "Close", "移至", "Move to", "删除", "Delete",
            "移除", "Remove", "新标签页", "New tab", "拆分", "Split",
            "交接", "Hand", "项目", "Project", "搜索", "Search"
        };

        public static async Task<UiaFocusResult> TryFocusItemAsync(
            IntPtr orcaHwnd,
            AgentItem item,
            bool allowSidebar,
            bool allowTopTab,
            bool requireOnScreenForSidebar,
            Func<bool> isStillLatest,
            int timeoutMs)
        {
            if (orcaHwnd == IntPtr.Zero || item == null || string.IsNullOrWhiteSpace(item.Title))
            {
                return new UiaFocusResult { Ok = false, Via = "skip", ElapsedMs = 0 };
            }

            var workTask = Task.Run(() => TryFocusItemSync(
                orcaHwnd, item, allowSidebar, allowTopTab, requireOnScreenForSidebar, isStillLatest));

            var done = await Task.WhenAny(workTask, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (done != workTask)
            {
                return new UiaFocusResult { Ok = false, Via = "timeout", ElapsedMs = timeoutMs };
            }

            try
            {
                return workTask.Result ?? new UiaFocusResult { Ok = false, Via = "null", ElapsedMs = 0 };
            }
            catch
            {
                return new UiaFocusResult { Ok = false, Via = "err", ElapsedMs = 0 };
            }
        }

        private static UiaFocusResult TryFocusItemSync(
            IntPtr orcaHwnd,
            AgentItem item,
            bool allowSidebar,
            bool allowTopTab,
            bool requireOnScreenForSidebar,
            Func<bool> isStillLatest)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                string targetTitle = (item.Title ?? "").Trim();
                string targetWorkspace = (item.Workspace ?? "").Trim();
                string targetAgent = (item.AgentName ?? "").Trim();
                string targetRawState = (item.RawState ?? "").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(targetTitle))
                {
                    return new UiaFocusResult { Ok = false, Via = "empty-title", ElapsedMs = sw.ElapsedMilliseconds };
                }

                AutomationElement root = AutomationElement.FromHandle(orcaHwnd);
                if (root == null)
                {
                    return new UiaFocusResult { Ok = false, Via = "no-root", ElapsedMs = sw.ElapsedMilliseconds };
                }

                Rect rootRect = Rect.Empty;
                try { rootRect = root.Current.BoundingRectangle; } catch { }
                bool hasRootRect = !rootRect.IsEmpty && !double.IsInfinity(rootRect.Top) && !double.IsNaN(rootRect.Top);

                var cacheReq = new CacheRequest();
                cacheReq.Add(AutomationElement.NameProperty);
                cacheReq.Add(AutomationElement.BoundingRectangleProperty);
                cacheReq.Add(AutomationElement.IsOffscreenProperty);
                cacheReq.Add(AutomationElement.IsInvokePatternAvailableProperty);
                cacheReq.Add(InvokePattern.Pattern);
                cacheReq.TreeScope = TreeScope.Element;

                var btnCond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
                var sidebarMatches = new List<SidebarCandidate>();
                var topTabMatches = new List<AutomationElement>();

                using (cacheReq.Activate())
                {
                    AutomationElementCollection buttons = root.FindAll(TreeScope.Descendants, btnCond);
                    int count = buttons != null ? buttons.Count : 0;

                    for (int i = 0; i < count; i++)
                    {
                        AutomationElement btn = null;
                        string name = null;
                        Rect rect = Rect.Empty;
                        bool isOffscreen = false;
                        bool canInvoke = false;

                        try
                        {
                            btn = buttons[i];
                            if (btn == null) continue;
                            name = btn.Cached.Name;
                            if (string.IsNullOrWhiteSpace(name)) continue;

                            object invProp = btn.GetCachedPropertyValue(AutomationElement.IsInvokePatternAvailableProperty, true);
                            canInvoke = invProp is bool && (bool)invProp;
                            if (!canInvoke) continue;

                            rect = btn.Cached.BoundingRectangle;
                            isOffscreen = btn.Cached.IsOffscreen;
                        }
                        catch
                        {
                            continue;
                        }

                        string trimmed = name.Trim();
                        if (StartsWithExcludedPrefix(trimmed)) continue;

                        bool hasRect = !rect.IsEmpty && !double.IsInfinity(rect.Width) && !double.IsNaN(rect.Width);

                        // Priority 1: Left sidebar conversation rows: "<title>, <agent>, <workspace>, <status>"
                        if (allowSidebar && !string.IsNullOrEmpty(targetWorkspace))
                        {
                            bool sizeOk = !hasRect || (rect.Width >= 120.0 && rect.Height >= 36.0 && rect.Height <= 130.0);
                            if (sizeOk && (!requireOnScreenForSidebar || !isOffscreen))
                            {
                                string rowTitle, rowAgent, rowWorkspace, rowStatus;
                                if (TryParseSidebarRow(trimmed, out rowTitle, out rowAgent, out rowWorkspace, out rowStatus))
                                {
                                    if (!IsClosedStatus(rowStatus) &&
                                        string.Equals(rowTitle, targetTitle, StringComparison.OrdinalIgnoreCase) &&
                                        string.Equals(rowWorkspace, targetWorkspace, StringComparison.OrdinalIgnoreCase))
                                    {
                                        sidebarMatches.Add(new SidebarCandidate
                                        {
                                            Element = btn,
                                            Agent = rowAgent,
                                            Status = rowStatus,
                                            IsOffscreen = isOffscreen
                                        });
                                        continue;
                                    }
                                }
                            }
                        }

                        // Priority 2: Top tab bar buttons: "[status ]<title> 关闭选项卡 <title>" or "[status ]<title> Close tab <title>"
                        if (allowTopTab && !isOffscreen && hasRootRect && hasRect)
                        {
                            double relY = rect.Top - rootRect.Top;
                            if (relY >= -5.0 && relY <= 115.0 && rect.Width >= 48.0 && rect.Height >= 18.0 && rect.Height <= 75.0)
                            {
                                if (IsTopTabMatch(trimmed, targetTitle))
                                {
                                    topTabMatches.Add(btn);
                                }
                            }
                        }
                    }
                }

                AutomationElement chosen = null;
                bool chosenOffscreen = false;
                string via = "miss";

                if (sidebarMatches.Count > 0)
                {
                    var narrowed = NarrowSidebarCandidates(sidebarMatches, targetAgent, targetRawState);
                    if (narrowed.Count == 1)
                    {
                        chosen = narrowed[0].Element;
                        chosenOffscreen = narrowed[0].IsOffscreen;
                        via = "sidebar";
                    }
                    else
                    {
                        via = "sidebar-ambiguous:" + narrowed.Count;
                    }
                }

                if (chosen == null && topTabMatches.Count == 1)
                {
                    chosen = topTabMatches[0];
                    chosenOffscreen = false;
                    via = "tab";
                }

                if (chosen == null)
                {
                    sw.Stop();
                    return new UiaFocusResult { Ok = false, Via = via, ElapsedMs = sw.ElapsedMilliseconds };
                }

                if (isStillLatest != null && !isStillLatest())
                {
                    sw.Stop();
                    return new UiaFocusResult { Ok = false, Via = "stale", ElapsedMs = sw.ElapsedMilliseconds };
                }

                if (chosenOffscreen)
                {
                    try
                    {
                        object scrollObj;
                        if (chosen.TryGetCurrentPattern(ScrollItemPattern.Pattern, out scrollObj) && scrollObj is ScrollItemPattern)
                        {
                            ((ScrollItemPattern)scrollObj).ScrollIntoView();
                        }
                    }
                    catch { }
                }

                object invokeObj;
                if (!chosen.TryGetCachedPattern(InvokePattern.Pattern, out invokeObj))
                {
                    chosen.TryGetCurrentPattern(InvokePattern.Pattern, out invokeObj);
                }

                var invokePattern = invokeObj as InvokePattern;
                if (invokePattern == null)
                {
                    sw.Stop();
                    return new UiaFocusResult { Ok = false, Via = "no-invoke", ElapsedMs = sw.ElapsedMilliseconds };
                }

                invokePattern.Invoke();
                sw.Stop();
                return new UiaFocusResult { Ok = true, Via = via, ElapsedMs = sw.ElapsedMilliseconds };
            }
            catch
            {
                sw.Stop();
                return new UiaFocusResult { Ok = false, Via = "ex", ElapsedMs = sw.ElapsedMilliseconds };
            }
        }

        private static bool StartsWithExcludedPrefix(string text)
        {
            for (int i = 0; i < ExcludedPrefixes.Length; i++)
            {
                if (text.StartsWith(ExcludedPrefixes[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool TryParseSidebarRow(string name, out string title, out string agent, out string workspace, out string status)
        {
            title = "";
            agent = "";
            workspace = "";
            status = "";

            // Parse last 3 ", " separators from the right so titles containing commas still parse cleanly
            int idx3 = name.LastIndexOf(", ", StringComparison.Ordinal);
            if (idx3 <= 0) return false;
            int idx2 = name.LastIndexOf(", ", idx3 - 1, StringComparison.Ordinal);
            if (idx2 <= 0) return false;
            int idx1 = name.LastIndexOf(", ", idx2 - 1, StringComparison.Ordinal);
            if (idx1 <= 0) return false;

            title = name.Substring(0, idx1).Trim();
            agent = name.Substring(idx1 + 2, idx2 - idx1 - 2).Trim();
            workspace = name.Substring(idx2 + 2, idx3 - idx2 - 2).Trim();
            status = name.Substring(idx3 + 2).Trim();

            return !string.IsNullOrEmpty(title) &&
                   !string.IsNullOrEmpty(agent) &&
                   !string.IsNullOrEmpty(workspace) &&
                   !string.IsNullOrEmpty(status);
        }

        private static bool IsClosedStatus(string status)
        {
            if (string.IsNullOrEmpty(status)) return false;
            string s = status.Trim();
            return string.Equals(s, "已关闭", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(s, "Closed", StringComparison.OrdinalIgnoreCase);
        }

        private static List<SidebarCandidate> NarrowSidebarCandidates(List<SidebarCandidate> list, string targetAgent, string targetRawState)
        {
            if (list.Count <= 1) return list;

            if (!string.IsNullOrEmpty(targetAgent))
            {
                var byAgent = new List<SidebarCandidate>();
                foreach (var c in list)
                {
                    if (AgentMatches(c.Agent, targetAgent)) byAgent.Add(c);
                }
                if (byAgent.Count == 1) return byAgent;
                if (byAgent.Count > 1) list = byAgent;
            }

            if (!string.IsNullOrEmpty(targetRawState))
            {
                var byState = new List<SidebarCandidate>();
                foreach (var c in list)
                {
                    if (StateMatches(c.Status, targetRawState)) byState.Add(c);
                }
                if (byState.Count == 1) return byState;
                if (byState.Count > 1) list = byState;
            }

            var visible = new List<SidebarCandidate>();
            foreach (var c in list)
            {
                if (!c.IsOffscreen) visible.Add(c);
            }
            if (visible.Count == 1) return visible;

            return list;
        }

        private static bool AgentMatches(string uiAgent, string itemAgent)
        {
            if (string.IsNullOrEmpty(uiAgent) || string.IsNullOrEmpty(itemAgent)) return false;
            string u = uiAgent.Trim().ToLowerInvariant();
            string a = itemAgent.Trim().ToLowerInvariant();
            if (u == a) return true;
            if (a.Contains("antigravity") || a == "agy") return u.Contains("antigravity") || u == "agy";
            if (a == "omp" || a.Contains("oh-my-pi")) return u == "omp" || u.Contains("oh-my-pi");
            if (a.Contains("claude")) return u.Contains("claude");
            if (a.Contains("codex")) return u.Contains("codex");
            if (a.Contains("gemini")) return u.Contains("gemini");
            if (a.Contains("cursor")) return u.Contains("cursor");
            if (a.Contains("opencode")) return u.Contains("opencode");
            return false;
        }

        private static bool StateMatches(string uiStatus, string rawState)
        {
            if (string.IsNullOrEmpty(uiStatus) || string.IsNullOrEmpty(rawState)) return false;
            string u = uiStatus.Trim().ToLowerInvariant();
            if (rawState == "working")
                return u.Contains("工作") || u.Contains("运行") || u.Contains("working") || u.Contains("running");
            if (rawState == "waiting" || rawState == "blocked")
                return u.Contains("等待") || u.Contains("确认") || u.Contains("关注") || u.Contains("阻塞") ||
                       u.Contains("waiting") || u.Contains("attention") || u.Contains("blocked") || u.Contains("needs");
            return u.Contains("完成") || u.Contains("空闲") || u.Contains("done") || u.Contains("finished") || u.Contains("idle");
        }

        private static bool IsTopTabMatch(string name, string targetTitle)
        {
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(targetTitle)) return false;

            string[] seps = new[] { " 关闭选项卡 ", " Close tab " };
            for (int i = 0; i < seps.Length; i++)
            {
                string sep = seps[i];
                int idx = name.LastIndexOf(sep, StringComparison.OrdinalIgnoreCase);
                if (idx > 0)
                {
                    string before = name.Substring(0, idx).Trim();
                    string after = name.Substring(idx + sep.Length).Trim();
                    if (string.Equals(after, targetTitle, StringComparison.OrdinalIgnoreCase) &&
                        (string.Equals(before, targetTitle, StringComparison.OrdinalIgnoreCase) ||
                         before.EndsWith(" " + targetTitle, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                    return false;
                }
            }

            return string.Equals(name, targetTitle, StringComparison.OrdinalIgnoreCase);
        }
    }
}
