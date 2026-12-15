using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace GeminiApprove
{
    public sealed class UiaSession : IDisposable
    {
        private readonly LabelPolicy _policy;
        private readonly int _maxDepth;
        private readonly Dictionary<int, AutomationElement> _elements = new Dictionary<int, AutomationElement>();
        private readonly Dictionary<int, InterpretedWindow> _lastWindows = new Dictionary<int, InterpretedWindow>();
        private readonly List<AutomationElement> _observedRoots = new List<AutomationElement>();
        private StructureChangedEventHandler _structureHandler;
        private int _nextKey = 1;
        private bool _observing;

        public Action OnChange;
        public HashSet<string> ReadIssues { get; private set; }
        public bool Observing { get { return _observing; } }

        public UiaSession(LabelPolicy policy, int maxDepth)
        {
            _policy = policy;
            _maxDepth = maxDepth;
            ReadIssues = new HashSet<string>(StringComparer.Ordinal);
        }

        public static HashSet<int> FindGeminiProcessIds()
        {
            var pids = new HashSet<int>();
            try
            {
                foreach (Process p in Process.GetProcessesByName("Gemini"))
                {
                    try { pids.Add(p.Id); }
                    finally { p.Dispose(); }
                }
            }
            catch { }
            return pids;
        }

        public static List<AutomationElement> FindGeminiWindows(HashSet<int> pids)
        {
            var result = new List<AutomationElement>();
            if (pids == null || pids.Count == 0) return result;

            try
            {
                TreeWalker walker = TreeWalker.ControlViewWalker;
                AutomationElement child = walker.GetFirstChild(AutomationElement.RootElement);
                while (child != null)
                {
                    try
                    {
                        int pid = child.Current.ProcessId;
                        if (pids.Contains(pid) &&
                            child.Current.ControlType == ControlType.Window &&
                            child.Current.NativeWindowHandle != 0)
                        {
                            result.Add(child);
                        }
                    }
                    catch { }

                    try { child = walker.GetNextSibling(child); }
                    catch { break; }
                }
            }
            catch { }

            return result;
        }

        public void StartObserving(List<AutomationElement> windows)
        {
            StopObserving();
            if (windows == null || windows.Count == 0) return;

            _structureHandler = (sender, e) =>
            {
                Action cb = OnChange;
                if (cb != null) cb();
            };

            foreach (AutomationElement win in windows)
            {
                try
                {
                    Automation.AddStructureChangedEventHandler(win, TreeScope.Subtree, _structureHandler);
                    _observedRoots.Add(win);
                    _observing = true;
                }
                catch { }
            }
        }

        public void StopObserving()
        {
            if (_structureHandler != null)
            {
                foreach (AutomationElement root in _observedRoots)
                {
                    try { Automation.RemoveStructureChangedEventHandler(root, _structureHandler); }
                    catch { }
                }
            }
            _observedRoots.Clear();
            _structureHandler = null;
            _observing = false;
        }

        public Snapshot TakeSnapshot(List<AutomationElement> windows)
        {
            _elements.Clear();
            _lastWindows.Clear();
            _nextKey = 1;
            ReadIssues = new HashSet<string>(StringComparer.Ordinal);

            if (windows == null) return new Snapshot { Windows = null };

            var views = new List<WindowView>();
            foreach (AutomationElement win in windows)
            {
                int hwnd = 0;
                try { hwnd = win.Current.NativeWindowHandle; }
                catch { continue; }
                if (hwnd == 0) continue;

                AutomationElement doc = null;
                try
                {
                    doc = win.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
                }
                catch (Exception ex)
                {
                    ReadIssues.Add("doc:" + ex.GetType().Name);
                    continue;
                }

                if (doc == null) continue;

                InterpretedWindow interpreted = InspectDocumentFast(doc, hwnd);
                if (interpreted == null) continue;
                _lastWindows[hwnd] = interpreted;
                views.Add(interpreted.View);
            }

            return new Snapshot { Windows = views };
        }

        /// <summary>
        /// Fast, chat-length-independent UIA snapshot:
        /// Queries Hyperlinks (sidebar), Edits (composer), and Buttons (confirmation cards)
        /// via native UIA FindAll so long conversations never hit a tree node budget.
        /// </summary>
        private InterpretedWindow InspectDocumentFast(AutomationElement doc, int hwnd)
        {
            TreeWalker walker = TreeWalker.ControlViewWalker;
            string docName = "";
            try { docName = doc.Current.Name ?? ""; } catch { }

            var rows = new List<RowView>();
            var rowKeys = new Dictionary<string, int>(StringComparer.Ordinal);
            var selectedIds = new List<string>();
            var rowIdCounts = new Dictionary<string, int>(StringComparer.Ordinal);

            // 1. Sidebar conversation rows (Hyperlinks with /app/<id>)
            try
            {
                AutomationElementCollection links = doc.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink));

                for (int i = 0; i < links.Count; i++)
                {
                    AutomationElement link = links[i];
                    try
                    {
                        string val = GetValue(link);
                        string convId = InterfaceModel.ExtractConversationId(val);
                        if (convId == null) continue;

                        int cnt;
                        rowIdCounts.TryGetValue(convId, out cnt);
                        rowIdCounts[convId] = cnt + 1;

                        AutomationElement.AutomationElementInformation cur = link.Current;
                        string cls = cur.ClassName ?? "";
                        bool isActive = cls.IndexOf("is-active", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        cls.IndexOf("mdc-list-item--activated", StringComparison.OrdinalIgnoreCase) >= 0;

                        var badgeTexts = new List<string>();
                        if (!string.IsNullOrEmpty(cur.Name)) badgeTexts.Add(cur.Name);
                        if (!string.IsNullOrEmpty(cur.HelpText)) badgeTexts.Add(cur.HelpText);
                        CollectDirectTexts(walker, link, badgeTexts);
                        try
                        {
                            AutomationElement parent = walker.GetParent(link);
                            if (parent != null) CollectDirectTexts(walker, parent, badgeTexts);
                        }
                        catch { }

                        int key = _nextKey++;
                        _elements[key] = link;
                        rowKeys[convId] = key;

                        rows.Add(new RowView
                        {
                            Id = convId,
                            Attention = _policy.NeedsAttention(badgeTexts),
                            Actionable = cur.IsEnabled && !cur.IsOffscreen
                        });
                        if (isActive) selectedIds.Add(convId);
                    }
                    catch { }
                }
            }
            catch (Exception ex) { ReadIssues.Add("links:" + ex.GetType().Name); }

            // Deduplicate rows
            var uniqueRows = rows.Where(r => rowIdCounts.ContainsKey(r.Id) && rowIdCounts[r.Id] == 1).ToList();
            string currentSelection = null;
            if (selectedIds.Count == 1 && rowIdCounts.ContainsKey(selectedIds[0]) && rowIdCounts[selectedIds[0]] == 1)
            {
                currentSelection = selectedIds[0];
            }
            else if (uniqueRows.Count == 0 && !string.IsNullOrEmpty(docName))
            {
                currentSelection = "doc:" + docName.Trim();
            }

            // 2. Composer state
            bool composerEmpty = false;
            try
            {
                AutomationElementCollection edits = doc.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                if (edits.Count == 1)
                {
                    AutomationElement ed = edits[0];
                    var cur = ed.Current;
                    if (!cur.HasKeyboardFocus)
                    {
                        string cls = cur.ClassName ?? "";
                        string val = GetValue(ed);
                        composerEmpty = cls.IndexOf("ql-blank", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        string.IsNullOrEmpty(val);
                    }
                }
            }
            catch { }

            // 3. Confirmation cards via Buttons
            var cards = new List<CardView>();
            var bindings = new Dictionary<CardID, ApprovalBinding>();

            if (!string.IsNullOrEmpty(currentSelection))
            {
                var scope = new Scope(hwnd, currentSelection);
                var matchedButtons = new List<ButtonHit>();

                try
                {
                    AutomationElementCollection buttons = doc.FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));

                    for (int i = 0; i < buttons.Count; i++)
                    {
                        AutomationElement btn = buttons[i];
                        try
                        {
                            AutomationElement.AutomationElementInformation cur = btn.Current;
                            string cls = cur.ClassName ?? "";
                            if (string.Equals(cls, "WinCaptionButton", StringComparison.Ordinal)) continue;

                            string label = LabelPolicy.NormalizeLabel(cur.Name);
                            if (string.IsNullOrEmpty(label)) continue;

                            bool isReject = _policy.IsRejectLabel(label);
                            bool isAllow = !isReject && _policy.Allow.Contains(label);
                            if (!isReject && !isAllow) continue;

                            // Walk up to find card container (e.g. gem-banner-container) and reject sidebar/dialog
                            var ancestors = new List<AncestorInfo>();
                            bool inSidebar = false;
                            AutomationElement anc = walker.GetParent(btn);
                            for (int lvl = 0; anc != null && lvl < 8; lvl++)
                            {
                                string act = "";
                                string acls = "";
                                int[] rid = null;
                                try
                                {
                                    act = anc.Current.ControlType != null ? anc.Current.ControlType.ProgrammaticName : "";
                                    if (act.StartsWith("ControlType.", StringComparison.Ordinal))
                                        act = act.Substring("ControlType.".Length);
                                    acls = anc.Current.ClassName ?? "";
                                    rid = anc.GetRuntimeId();
                                }
                                catch { break; }

                                if (act == "Document" || act == "Window") break;
                                if (acls.IndexOf("side-nav", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    acls.IndexOf("sidenav", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    acls.IndexOf("mat-drawer", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    inSidebar = true;
                                    break;
                                }

                                string ridKey = rid != null ? string.Join(".", rid) : ("obj:" + anc.GetHashCode());
                                ancestors.Add(new AncestorInfo
                                {
                                    RuntimeKey = ridKey,
                                    Element = anc,
                                    ClassName = acls,
                                    IsBanner = acls.IndexOf("gem-banner-container", StringComparison.OrdinalIgnoreCase) >= 0
                                });

                                try { anc = walker.GetParent(anc); }
                                catch { break; }
                            }

                            if (inSidebar || ancestors.Count == 0) continue;

                            int key = _nextKey++;
                            _elements[key] = btn;
                            bool actionable = !isReject && cur.IsEnabled &&
                                              _policy.ApprovalLabel(cur.Name, null) != null;

                            matchedButtons.Add(new ButtonHit
                            {
                                Key = key,
                                Element = btn,
                                Label = label,
                                IsReject = isReject,
                                Actionable = actionable,
                                Enabled = cur.IsEnabled,
                                Ancestors = ancestors
                            });
                        }
                        catch { }
                    }
                }
                catch (Exception ex) { ReadIssues.Add("btns:" + ex.GetType().Name); }

                // Group buttons by shared ancestor container (preferring gem-banner-container / smallest cluster)
                var byContainer = new Dictionary<string, List<ButtonHit>>(StringComparer.Ordinal);
                var containerElems = new Dictionary<string, AncestorInfo>(StringComparer.Ordinal);

                foreach (ButtonHit hit in matchedButtons)
                {
                    foreach (AncestorInfo a in hit.Ancestors)
                    {
                        List<ButtonHit> list;
                        if (!byContainer.TryGetValue(a.RuntimeKey, out list))
                        {
                            list = new List<ButtonHit>();
                            byContainer[a.RuntimeKey] = list;
                            containerElems[a.RuntimeKey] = a;
                        }
                        list.Add(hit);
                    }
                }

                var claimed = new HashSet<int>();
                var candidateContainers = byContainer.Keys
                    .OrderByDescending(k => containerElems[k].IsBanner ? 1 : 0)
                    .ThenBy(k => byContainer[k].Count)
                    .ToList();

                foreach (string cKey in candidateContainers)
                {
                    List<ButtonHit> cluster = byContainer[cKey];
                    bool hasAllow = cluster.Any(x => !x.IsReject);
                    bool hasReject = cluster.Any(x => x.IsReject);
                    if (!hasAllow || !hasReject) continue;
                    if (cluster.Any(x => claimed.Contains(x.Key))) continue;

                    // Only treat as an active card if at least one button in the cluster is enabled
                    if (!cluster.Any(x => x.Enabled))
                    {
                        foreach (ButtonHit x in cluster) claimed.Add(x.Key);
                        continue;
                    }

                    foreach (ButtonHit x in cluster) claimed.Add(x.Key);

                    AncestorInfo container = containerElems[cKey];
                    List<string> body = ExtractContainerBody(walker, container.Element);
                    if (body.Count == 0)
                    {
                        // Walk one level higher (e.g. model-response-message-content) if banner itself has no text
                        try
                        {
                            AutomationElement parent = walker.GetParent(container.Element);
                            if (parent != null) body = ExtractContainerBody(walker, parent);
                        }
                        catch { }
                    }
                    if (body.Count == 0)
                    {
                        // Fallback to runtime id so card identity is still stable and unique
                        body.Add("banner:" + container.RuntimeKey);
                    }

                    var cardId = new CardID(scope, body);
                    var choices = cluster.Where(x => x.Actionable).ToList();
                    ButtonHit preferred = null;
                    foreach (string pref in _policy.Prefer.Concat(_policy.Allow))
                    {
                        preferred = choices.FirstOrDefault(x => string.Equals(x.Label, pref, StringComparison.Ordinal));
                        if (preferred != null) break;
                    }
                    bool unambiguous = choices.Select(x => x.Label).Distinct(StringComparer.Ordinal).Count() == choices.Count;
                    ButtonHit chosen = unambiguous ? preferred : null;
                    Approval approval = chosen != null ? new Approval(cardId, chosen.Label) : null;

                    cards.Add(new CardView { Id = cardId, Approval = approval });
                    if (chosen != null)
                    {
                        ButtonHit rej = cluster.FirstOrDefault(x => x.IsReject);
                        if (rej != null)
                        {
                            bindings[cardId] = new ApprovalBinding
                            {
                                ButtonKey = chosen.Key,
                                RejectKey = rej.Key,
                                BodyKey = chosen.Key
                            };
                        }
                    }
                }
            }

            return new InterpretedWindow
            {
                View = new WindowView
                {
                    Id = hwnd,
                    Selection = currentSelection,
                    Complete = ReadIssues.Count == 0,
                    ComposerEmpty = composerEmpty,
                    Rows = uniqueRows,
                    Cards = cards
                },
                RowKeys = rowKeys,
                ApprovalKeys = bindings
            };
        }

        private sealed class AncestorInfo
        {
            public string RuntimeKey;
            public AutomationElement Element;
            public string ClassName;
            public bool IsBanner;
        }

        private sealed class ButtonHit
        {
            public int Key;
            public AutomationElement Element;
            public string Label;
            public bool IsReject;
            public bool Actionable;
            public bool Enabled;
            public List<AncestorInfo> Ancestors;
        }

        private static string GetValue(AutomationElement el)
        {
            try
            {
                object patObj;
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out patObj))
                {
                    var vp = patObj as ValuePattern;
                    if (vp != null) return vp.Current.Value;
                }
            }
            catch { }
            return null;
        }

        private static void CollectDirectTexts(TreeWalker walker, AutomationElement root, List<string> target)
        {
            try
            {
                AutomationElement child = walker.GetFirstChild(root);
                int guard = 0;
                while (child != null && guard < 15)
                {
                    guard++;
                    try
                    {
                        string nm = child.Current.Name;
                        if (!string.IsNullOrEmpty(nm) && nm.Length <= 80) target.Add(nm);
                    }
                    catch { }
                    try { child = walker.GetNextSibling(child); }
                    catch { break; }
                }
            }
            catch { }
        }

        private List<string> ExtractContainerBody(TreeWalker walker, AutomationElement container)
        {
            var parts = new List<string>();
            int size = 0;

            Action<AutomationElement, int> walk = null;
            walk = (el, depth) =>
            {
                if (el == null || depth > 8 || size > 16384) return;
                try
                {
                    var cur = el.Current;
                    ControlType ct = cur.ControlType;
                    if (ct == ControlType.Button)
                    {
                        string lbl = LabelPolicy.NormalizeLabel(cur.Name);
                        if (_policy.Allow.Contains(lbl) || _policy.Reject.Contains(lbl)) return;
                    }
                    if (ct == ControlType.Text || ct == ControlType.Header)
                    {
                        string t = (cur.Name ?? "").Trim();
                        if (t.Length > 0)
                        {
                            parts.Add(t);
                            size += t.Length * 2;
                        }
                    }
                }
                catch { return; }

                AutomationElement child = null;
                try { child = walker.GetFirstChild(el); }
                catch { return; }

                int guard = 0;
                while (child != null && guard < 60 && size <= 16384)
                {
                    guard++;
                    walk(child, depth + 1);
                    try { child = walker.GetNextSibling(child); }
                    catch { break; }
                }
            };

            walk(container, 0);
            return parts;
        }

        public DispatchFailure? Press(Approval approval)
        {
            InterpretedWindow iw;
            if (!_lastWindows.TryGetValue(approval.Card.Scope.Window, out iw))
                return DispatchFailure.Stale;

            ApprovalBinding binding;
            if (!iw.ApprovalKeys.TryGetValue(approval.Card, out binding))
                return DispatchFailure.Stale;

            AutomationElement btn;
            if (!_elements.TryGetValue(binding.ButtonKey, out btn) || btn == null)
                return DispatchFailure.Stale;

            try
            {
                AutomationElement.AutomationElementInformation cur = btn.Current;
                if (!cur.IsEnabled) return DispatchFailure.Stale;
                string norm = LabelPolicy.NormalizeLabel(cur.Name);
                if (!string.Equals(norm, approval.Label, StringComparison.Ordinal))
                    return DispatchFailure.Stale;

                if (cur.IsOffscreen)
                {
                    try
                    {
                        object scrollObj;
                        if (btn.TryGetCurrentPattern(ScrollItemPattern.Pattern, out scrollObj))
                        {
                            var sip = scrollObj as ScrollItemPattern;
                            if (sip != null) sip.ScrollIntoView();
                        }
                    }
                    catch { }
                }

                return InvokeElement(btn);
            }
            catch (ElementNotAvailableException)
            {
                return DispatchFailure.Stale;
            }
            catch
            {
                return DispatchFailure.Rejected;
            }
        }

        public DispatchFailure? Navigate(Navigation nav)
        {
            InterpretedWindow iw;
            if (!_lastWindows.TryGetValue(nav.From.Window, out iw))
                return DispatchFailure.Stale;

            int rowKey;
            if (!iw.RowKeys.TryGetValue(nav.To, out rowKey))
                return DispatchFailure.Stale;

            AutomationElement link;
            if (!_elements.TryGetValue(rowKey, out link) || link == null)
                return DispatchFailure.Stale;

            try
            {
                AutomationElement.AutomationElementInformation cur = link.Current;
                if (!cur.IsEnabled || cur.IsOffscreen) return DispatchFailure.Stale;
                return InvokeElement(link);
            }
            catch (ElementNotAvailableException)
            {
                return DispatchFailure.Stale;
            }
            catch
            {
                return DispatchFailure.Rejected;
            }
        }

        private static DispatchFailure? InvokeElement(AutomationElement el)
        {
            object invObj;
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out invObj))
            {
                var ip = invObj as InvokePattern;
                if (ip != null)
                {
                    ip.Invoke();
                    return null;
                }
            }
            object selObj;
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out selObj))
            {
                var sp = selObj as SelectionItemPattern;
                if (sp != null)
                {
                    sp.Select();
                    return null;
                }
            }
            return DispatchFailure.Rejected;
        }

        public void Dump(List<AutomationElement> windows, bool all, string filter, Action<string> write)
        {
            if (windows == null || windows.Count == 0)
            {
                write("未发现运行中的 Gemini 窗口。");
                return;
            }

            foreach (AutomationElement win in windows)
            {
                int hwnd = 0;
                string title = "";
                try
                {
                    hwnd = win.Current.NativeWindowHandle;
                    title = win.Current.Name;
                }
                catch { continue; }

                AutomationElement doc = null;
                try
                {
                    doc = win.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
                }
                catch { }

                if (doc == null) continue;
                write("=== Window hwnd=" + hwnd + " title=\"" + title + "\" ===");

                InterpretedWindow iw = InspectDocumentFast(doc, hwnd);
                if (iw == null) continue;

                write("  selection=" + (iw.View.Selection ?? "<none>") +
                      " complete=" + iw.View.Complete +
                      " composerEmpty=" + iw.View.ComposerEmpty +
                      " rows=" + iw.View.Rows.Count +
                      " cards=" + iw.View.Cards.Count);

                foreach (RowView r in iw.View.Rows)
                {
                    write("  [ROW] id=" + r.Id + " attention=" + r.Attention + " actionable=" + r.Actionable);
                }
                foreach (CardView c in iw.View.Cards)
                {
                    string bodyPreview = string.Join(" | ", c.Id.Body.Take(4));
                    if (bodyPreview.Length > 120) bodyPreview = bodyPreview.Substring(0, 120) + "...";
                    write("  [CARD] approval=" + (c.Approval != null ? c.Approval.Label : "<none>") + " body=\"" + bodyPreview + "\"");
                }

                // Dump matching buttons/links
                try
                {
                    var cond = all
                        ? Condition.TrueCondition
                        : new OrCondition(
                            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink));

                    AutomationElementCollection items = doc.FindAll(TreeScope.Descendants, cond);
                    int shown = 0;
                    for (int i = 0; i < items.Count && shown < 200; i++)
                    {
                        try
                        {
                            var cur = items[i].Current;
                            string ct = cur.ControlType != null ? cur.ControlType.ProgrammaticName.Replace("ControlType.", "") : "";
                            string val = ct == "Hyperlink" ? GetValue(items[i]) : null;
                            string line = "  " + ct + " id=\"" + (cur.AutomationId ?? "") + "\" name=\"" +
                                          (cur.Name ?? "").Replace("\r", " ").Replace("\n", " ") + "\"" +
                                          (string.IsNullOrEmpty(val) ? "" : " val=\"" + val + "\"") +
                                          " en=" + cur.IsEnabled + " off=" + cur.IsOffscreen;
                            if (string.IsNullOrEmpty(filter) ||
                                line.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (cur.ClassName ?? "").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                write(line);
                                shown++;
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        public void Dispose()
        {
            StopObserving();
        }
    }
}
