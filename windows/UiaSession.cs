using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace GeminiApprove
{
    public sealed class UiaSession : IDisposable
    {
        private const uint PW_RENDERFULLCONTENT = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct WinRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WinPoint
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        public sealed class RowPatchState
        {
            public int Width;
            public int Height;
            public bool IsSelected;
            public int BgR;
            public int BgG;
            public int BgB;
            public byte[] ReferencePixels;
            public double ReferenceAt;
            public double LastRealMotionAt;
            public double MotionActiveUntil;
            public bool WasInProgress;
        }

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out WinRect lpRect);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out WinPoint lpPoint);

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

        private static readonly Stopwatch SpinnerClock = Stopwatch.StartNew();

        private readonly LabelPolicy _policy;
        private readonly int _maxDepth;
        private readonly Dictionary<int, AutomationElement> _elements = new Dictionary<int, AutomationElement>();
        private readonly Dictionary<int, InterpretedWindow> _lastWindows = new Dictionary<int, InterpretedWindow>();
        private readonly Dictionary<string, RowPatchState> _rowPatchStates = new Dictionary<string, RowPatchState>(StringComparer.Ordinal);
        private readonly List<AutomationElement> _observedRoots = new List<AutomationElement>();
        private StructureChangedEventHandler _structureHandler;
        private Bitmap _captureBitmap;
        private byte[] _patchBuffer;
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

        private static uint MillisecondsSinceLastPhysicalInput()
        {
            try
            {
                var lii = new LASTINPUTINFO();
                lii.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
                if (GetLastInputInfo(ref lii))
                {
                    return unchecked((uint)Environment.TickCount - lii.dwTime);
                }
            }
            catch { }
            return uint.MaxValue;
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

        private static AutomationElement FindGeminiWebDocument(AutomationElement win)
        {
            AutomationElement fallback = null;
            AutomationElementCollection docs = win.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));

            for (int i = 0; i < docs.Count; i++)
            {
                AutomationElement d = docs[i];
                try
                {
                    string val = GetValue(d) ?? "";
                    if (val.StartsWith("https://gemini.google.com", StringComparison.OrdinalIgnoreCase))
                        return d;
                    if (fallback == null && !val.StartsWith("app://", StringComparison.OrdinalIgnoreCase))
                        fallback = d;
                }
                catch { }
            }
            return fallback;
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
                    doc = FindGeminiWebDocument(win);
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

        private sealed class ScannedRow
        {
            public RowView View;
            public bool IsConversation;
            public bool IsActive;
            public System.Windows.Rect Bounds;
        }

        private static bool EvaluateComposerState(AutomationElement composerEl, int hwnd, out bool composerBlank)
        {
            composerBlank = false;
            if (composerEl == null) return false;
            try
            {
                var cur = composerEl.Current;
                string cls = cur.ClassName ?? "";
                if (cls.IndexOf("ql-editor", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    // Quill sets "ql-blank" if and only if the editor has zero text and zero inline chips.
                    // Note: ValuePattern.Value on an empty ql-editor returns the placeholder ("接着提问\n").
                    composerBlank = cls.IndexOf("ql-blank", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                else
                {
                    string val = GetValue(composerEl);
                    composerBlank = cls.IndexOf("ql-blank", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    string.IsNullOrEmpty((val ?? "").Trim());
                }

                if (!composerBlank) return false;

                // Electron Gemini keeps default DOM focus inside ql-editor whenever a conversation is open.
                // Only treat focus as active typing if physical keyboard/mouse input occurred in the last 2.5s.
                bool windowForeground = GetForegroundWindow() == new IntPtr(hwnd);
                bool activelyTyping = windowForeground && cur.HasKeyboardFocus && MillisecondsSinceLastPhysicalInput() < 2500;
                return !activelyTyping;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Fast, chat-length-independent UIA snapshot:
        /// Queries Edits (composer), Hyperlinks (sidebar + offscreen PrintWindow badge/spinner check),
        /// Buttons (confirmation cards + send/stop controls), and O(1) trailing chat-history message.
        /// </summary>
        private InterpretedWindow InspectDocumentFast(AutomationElement doc, int hwnd)
        {
            TreeWalker walker = TreeWalker.ControlViewWalker;
            string docName = "";
            string docUrl = "";
            try { docName = doc.Current.Name ?? ""; } catch { }
            try { docUrl = GetValue(doc) ?? ""; } catch { }

            bool docIsConv;
            string docRouteKey = InterfaceModel.ExtractRouteKey(docUrl, out docIsConv);

            // 1. Composer state
            bool composerEmpty = false;
            bool composerBlank = true;
            AutomationElement composerEl = null;
            int? composerKey = null;
            try
            {
                AutomationElementCollection edits = doc.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                for (int i = 0; i < edits.Count; i++)
                {
                    try
                    {
                        string ecls = edits[i].Current.ClassName ?? "";
                        if (ecls.IndexOf("ql-editor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            ecls.IndexOf("textarea", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            composerEl = edits[i];
                            break;
                        }
                    }
                    catch { }
                }
                if (composerEl == null && edits.Count == 1) composerEl = edits[0];
                if (composerEl != null)
                {
                    int cKey = _nextKey++;
                    _elements[cKey] = composerEl;
                    composerKey = cKey;
                    composerEmpty = EvaluateComposerState(composerEl, hwnd, out composerBlank);
                }
            }
            catch { }

            var scannedRows = new List<ScannedRow>();
            var rowKeys = new Dictionary<string, int>(StringComparer.Ordinal);
            var rowIdCounts = new Dictionary<string, int>(StringComparer.Ordinal);

            // 2. Sidebar conversation rows (/app/<id>) and top-level navigation routes (/app, /agent, etc.)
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
                        bool isConversation;
                        string routeKey = InterfaceModel.ExtractRouteKey(val, out isConversation);
                        if (routeKey == null) continue;

                        int cnt;
                        rowIdCounts.TryGetValue(routeKey, out cnt);
                        rowIdCounts[routeKey] = cnt + 1;

                        AutomationElement.AutomationElementInformation cur = link.Current;
                        string cls = cur.ClassName ?? "";
                        bool isActive = cls.IndexOf("is-active", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        cls.IndexOf("mdc-list-item--activated", StringComparison.OrdinalIgnoreCase) >= 0;

                        bool uiaAttention = false;
                        bool uiaInProgress = false;
                        System.Windows.Rect bounds = System.Windows.Rect.Empty;
                        if (isConversation)
                        {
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
                            uiaAttention = _policy.NeedsAttention(badgeTexts);
                            uiaInProgress = _policy.IsInProgress(badgeTexts);

                            try { bounds = cur.BoundingRectangle; }
                            catch { bounds = System.Windows.Rect.Empty; }
                        }

                        int key = _nextKey++;
                        _elements[key] = link;
                        rowKeys[routeKey] = key;

                        bool actionable = cur.IsEnabled && !cur.IsOffscreen &&
                                          (isConversation || !string.Equals(routeKey, "route:/app", StringComparison.Ordinal) || composerBlank);

                        scannedRows.Add(new ScannedRow
                        {
                            View = new RowView
                            {
                                Id = routeKey,
                                Attention = uiaAttention,
                                InProgress = uiaInProgress,
                                Actionable = actionable
                            },
                            IsConversation = isConversation,
                            IsActive = isActive,
                            Bounds = bounds
                        });
                    }
                    catch { }
                }
            }
            catch (Exception ex) { ReadIssues.Add("links:" + ex.GetType().Name); }

            var uniqueScanned = scannedRows
                .Where(r => rowIdCounts.ContainsKey(r.View.Id) && rowIdCounts[r.View.Id] == 1)
                .ToList();

            // 2b. Windows Electron Gemini hides trailing status badges (<remy-goal-status-badge> / .soft-badge-dot)
            // from UIA via aria-hidden="true". Inspect background PrintWindow pixels without stealing focus:
            // - High-saturation accent dot -> Attention = true
            // - Rotating monochrome progress_activity spinner (frame-to-frame pixel delta) -> InProgress = true
            var pixelCandidates = uniqueScanned
                .Where(r => r.IsConversation && r.View.Actionable &&
                            !r.Bounds.IsEmpty && !double.IsInfinity(r.Bounds.Left) &&
                            r.Bounds.Width > 0 && r.Bounds.Height > 0)
                .ToList();

            if (pixelCandidates.Count > 0)
            {
                double nowSec = SpinnerClock.Elapsed.TotalSeconds;
                WinRect winRect;
                if (TryCaptureWindowBitmap(new IntPtr(hwnd), out winRect))
                {
                    WinPoint cursorPt;
                    bool hasCursor = GetCursorPos(out cursorPt);

                    for (int i = 0; i < pixelCandidates.Count; i++)
                    {
                        ScannedRow sr = pixelCandidates[i];
                        bool hovered = hasCursor &&
                                       cursorPt.X >= sr.Bounds.Left - 6 && cursorPt.X <= sr.Bounds.Right + 6 &&
                                       cursorPt.Y >= sr.Bounds.Top - 6 && cursorPt.Y <= sr.Bounds.Bottom + 6;

                        bool hasAttention;
                        bool hasSpinner;
                        string stateKey = hwnd.ToString() + ":" + sr.View.Id;
                        AnalyzeTrailingRowPatch(_captureBitmap, winRect, sr.Bounds, stateKey, sr.IsActive, hovered, nowSec,
                            out hasAttention, out hasSpinner);

                        if (!sr.IsActive && hasAttention)
                        {
                            sr.View.Attention = true;
                        }
                        if (hasSpinner && !sr.View.Attention)
                        {
                            sr.View.InProgress = true;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < pixelCandidates.Count; i++)
                    {
                        ScannedRow sr = pixelCandidates[i];
                        RowPatchState prev;
                        if (_rowPatchStates.TryGetValue(hwnd.ToString() + ":" + sr.View.Id, out prev) &&
                            prev.WasInProgress && nowSec <= prev.MotionActiveUntil && !sr.View.Attention)
                        {
                            sr.View.InProgress = true;
                        }
                    }
                }
            }

            var uniqueRows = uniqueScanned.Select(r => r.View).ToList();
            var activeRows = uniqueScanned.Where(r => r.IsActive).ToList();

            string currentSelection = null;
            ScannedRow activeScannedRow = null;
            if (activeRows.Count == 1)
            {
                activeScannedRow = activeRows[0];
                string activeId = activeScannedRow.View.Id;
                if (string.IsNullOrEmpty(docRouteKey) || string.Equals(docRouteKey, activeId, StringComparison.Ordinal))
                {
                    currentSelection = activeId;
                }
            }
            else if (activeRows.Count == 0)
            {
                if (!string.IsNullOrEmpty(docRouteKey))
                {
                    currentSelection = docRouteKey;
                }
                else if (uniqueRows.Count == 0 && !string.IsNullOrEmpty(docName))
                {
                    currentSelection = "doc:" + docName.Trim();
                }
            }

            // 3. Confirmation cards + Send/Stop/Thinking buttons via single Buttons pass
            var cards = new List<CardView>();
            var bindings = new Dictionary<CardID, ApprovalBinding>();
            int? stopButtonKey = null;
            var sendButtonKeys = new List<int>();
            bool activeThinkingHeader = false;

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

                            string rawName = cur.Name ?? "";
                            string aid = cur.AutomationId ?? "";
                            string[] btnTexts = string.IsNullOrEmpty(rawName) ? new string[0] : new[] { rawName };

                            bool isStopCandidate = cur.IsEnabled && !cur.IsOffscreen &&
                                                   _policy.AutoContinue.IsStopButton(aid, cls, btnTexts);
                            bool isSendCandidate = !isStopCandidate && cur.IsEnabled && !cur.IsOffscreen &&
                                                   _policy.AutoContinue.IsSendButton(aid, cls, btnTexts);
                            bool isThinkingCandidate = cur.IsEnabled &&
                                                       cls.IndexOf("thinking-header", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                                       (rawName.StartsWith("正在深入思考", StringComparison.Ordinal) ||
                                                        rawName.StartsWith("正在思考", StringComparison.Ordinal) ||
                                                        rawName.StartsWith("Thinking", StringComparison.OrdinalIgnoreCase));

                            string label = LabelPolicy.NormalizeLabel(rawName);
                            bool isReject = !string.IsNullOrEmpty(label) && _policy.IsRejectLabel(label);
                            bool isAllow = !string.IsNullOrEmpty(label) && !isReject && _policy.Allow.Contains(label);

                            if (!isStopCandidate && !isSendCandidate && !isThinkingCandidate && !isReject && !isAllow)
                                continue;

                            // Walk ancestors to detect real sidebar container and card banner containers
                            var ancestors = new List<AncestorInfo>();
                            bool inSidebar = false;
                            AutomationElement anc = walker.GetParent(btn);
                            for (int lvl = 0; anc != null && lvl < 14; lvl++)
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
                                    if (lvl < 8) rid = anc.GetRuntimeId();
                                }
                                catch { break; }

                                if (act == "Document" || act == "Window") break;
                                if (act == "Navigation" || InterfaceModel.IsSidebarClassName(acls))
                                {
                                    inSidebar = true;
                                    break;
                                }

                                if (lvl < 8)
                                {
                                    string ridKey = rid != null ? string.Join(".", rid) : ("obj:" + anc.GetHashCode());
                                    ancestors.Add(new AncestorInfo
                                    {
                                        RuntimeKey = ridKey,
                                        Element = anc,
                                        ClassName = acls,
                                        IsBanner = acls.IndexOf("gem-banner-container", StringComparison.OrdinalIgnoreCase) >= 0
                                    });
                                }

                                try { anc = walker.GetParent(anc); }
                                catch { break; }
                            }

                            if (inSidebar) continue;

                            if (isThinkingCandidate)
                            {
                                activeThinkingHeader = true;
                            }

                            if (isStopCandidate && !stopButtonKey.HasValue)
                            {
                                int sKey = _nextKey++;
                                _elements[sKey] = btn;
                                stopButtonKey = sKey;
                            }
                            else if (isSendCandidate)
                            {
                                int sndKey = _nextKey++;
                                _elements[sndKey] = btn;
                                sendButtonKeys.Add(sndKey);
                            }

                            if ((isReject || isAllow) && ancestors.Count > 0)
                            {
                                int key = _nextKey++;
                                _elements[key] = btn;
                                bool actionable = !isReject && cur.IsEnabled &&
                                                  _policy.ApprovalLabel(rawName, null) != null;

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
                        }
                        catch { }
                    }
                }
                catch (Exception ex) { ReadIssues.Add("btns:" + ex.GetType().Name); }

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
                        try
                        {
                            AutomationElement parent = walker.GetParent(container.Element);
                            if (parent != null) body = ExtractContainerBody(walker, parent);
                        }
                        catch { }
                    }
                    if (body.Count == 0)
                    {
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

            bool isGenerating = stopButtonKey.HasValue ||
                                activeThinkingHeader ||
                                (activeScannedRow != null && activeScannedRow.View.InProgress);
            int? sendButtonKey = sendButtonKeys.Count == 1 ? (int?)sendButtonKeys[0] : null;

            // 4. Step-limit auto-continue prompt check on newest assistant turn (O(1) backward walk)
            ContinuePrompt continuePrompt = null;
            int? continueAnchorKey = null;

            if (_policy.AutoContinue.Enabled &&
                !string.IsNullOrEmpty(currentSelection) &&
                !currentSelection.StartsWith("route:", StringComparison.Ordinal) &&
                !isGenerating &&
                cards.Count == 0 &&
                composerEl != null)
            {
                try
                {
                    AutomationElement chatHistory = FindChatHistoryContainer(walker, doc, composerEl);
                    if (chatHistory != null)
                    {
                        AutomationElement anchorEl;
                        List<string> latestLines = ExtractLatestAssistantMarkdownLines(walker, chatHistory, out anchorEl);
                        if (latestLines != null && latestLines.Count > 0 && anchorEl != null &&
                            _policy.AutoContinue.MatchesContinuePrompt(latestLines))
                        {
                            var scope = new Scope(hwnd, currentSelection);
                            continuePrompt = new ContinuePrompt(scope, latestLines);
                            int aKey = _nextKey++;
                            _elements[aKey] = anchorEl;
                            continueAnchorKey = aKey;
                        }
                    }
                }
                catch (Exception ex)
                {
                    ReadIssues.Add("hist:" + ex.GetType().Name);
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
                    Cards = cards,
                    IsGenerating = isGenerating,
                    ContinuePrompt = continuePrompt
                },
                ComposerKey = composerKey,
                SendButtonKey = sendButtonKey,
                StopButtonKey = stopButtonKey,
                ContinueAnchorKey = continueAnchorKey,
                RowKeys = rowKeys,
                ApprovalKeys = bindings
            };
        }

        private static AutomationElement FindChatHistoryContainer(TreeWalker walker, AutomationElement doc, AutomationElement composerEl)
        {
            // Fast path: walk 1..7 parents up from composer (ql-editor -> ... -> chat-container) and inspect direct children
            AutomationElement anc = composerEl;
            for (int up = 0; up < 7 && anc != null; up++)
            {
                try { anc = walker.GetParent(anc); }
                catch { anc = null; }
                if (anc == null) break;

                AutomationElement child = null;
                try { child = walker.GetFirstChild(anc); }
                catch { child = null; }

                int guard = 0;
                while (child != null && guard < 24)
                {
                    guard++;
                    try
                    {
                        string cls = child.Current.ClassName ?? "";
                        if (cls.IndexOf("chat-history", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            cls.IndexOf("chatHistoryImmersive", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            return child;
                        }
                    }
                    catch { }
                    try { child = walker.GetNextSibling(child); }
                    catch { break; }
                }
            }

            // Fallback bounded top-down search
            return FindChatHistoryRecursive(walker, doc, 0, 7);
        }

        private static AutomationElement FindChatHistoryRecursive(TreeWalker walker, AutomationElement el, int depth, int maxDepth)
        {
            if (el == null || depth > maxDepth) return null;
            try
            {
                string cls = el.Current.ClassName ?? "";
                if (InterfaceModel.IsSidebarClassName(cls)) return null;
                if (cls.IndexOf("chat-history", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    cls.IndexOf("chatHistoryImmersive", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return el;
                }
            }
            catch { return null; }

            AutomationElement child = null;
            try { child = walker.GetFirstChild(el); }
            catch { return null; }

            int guard = 0;
            while (child != null && guard < 25)
            {
                guard++;
                AutomationElement found = FindChatHistoryRecursive(walker, child, depth + 1, maxDepth);
                if (found != null) return found;
                try { child = walker.GetNextSibling(child); }
                catch { break; }
            }
            return null;
        }

        private static List<string> ExtractLatestAssistantMarkdownLines(TreeWalker walker, AutomationElement chatHistory, out AutomationElement anchorEl)
        {
            anchorEl = null;
            AutomationElement cur = null;
            try { cur = walker.GetLastChild(chatHistory); }
            catch { return null; }

            int guard = 0;
            while (cur != null && guard < 24)
            {
                guard++;
                string cls = "";
                try { cls = cur.Current.ClassName ?? ""; }
                catch { cls = ""; }

                if (!InterfaceModel.IsVisuallyHiddenClassName(cls))
                {
                    AutomationElement mdEl = FindAssistantMarkdownElement(walker, cur, 0, 6);
                    if (mdEl != null)
                    {
                        List<string> lines = ExtractLiveMarkdownLines(walker, mdEl);
                        anchorEl = mdEl;
                        return lines;
                    }

                    if (ContainsResponseContainerElement(walker, cur, 0, 4) ||
                        ContainsUserQueryElement(walker, cur, 0, 4))
                    {
                        // Newest turn is either an empty response container or a user query without an assistant reply
                        return null;
                    }
                }

                try { cur = walker.GetPreviousSibling(cur); }
                catch { break; }
            }
            return null;
        }

        private static AutomationElement FindAssistantMarkdownElement(TreeWalker walker, AutomationElement el, int depth, int maxDepth)
        {
            if (el == null || depth > maxDepth) return null;
            try
            {
                var cur = el.Current;
                string cls = cur.ClassName ?? "";
                string aid = cur.AutomationId ?? "";
                if (InterfaceModel.IsThinkingClassName(cls) || InterfaceModel.IsVisuallyHiddenClassName(cls))
                    return null;
                if (InterfaceModel.IsAssistantMarkdownNode(aid, cls))
                    return el;
            }
            catch { return null; }

            AutomationElement child = null;
            try { child = walker.GetFirstChild(el); }
            catch { return null; }

            int guard = 0;
            while (child != null && guard < 32)
            {
                guard++;
                AutomationElement found = FindAssistantMarkdownElement(walker, child, depth + 1, maxDepth);
                if (found != null) return found;
                try { child = walker.GetNextSibling(child); }
                catch { break; }
            }
            return null;
        }

        private static bool ContainsResponseContainerElement(TreeWalker walker, AutomationElement el, int depth, int maxDepth)
        {
            if (el == null || depth > maxDepth) return false;
            try
            {
                if (InterfaceModel.IsResponseContainerNode(el.Current.ClassName ?? "")) return true;
            }
            catch { return false; }

            AutomationElement child = null;
            try { child = walker.GetFirstChild(el); }
            catch { return false; }

            int guard = 0;
            while (child != null && guard < 24)
            {
                guard++;
                if (ContainsResponseContainerElement(walker, child, depth + 1, maxDepth)) return true;
                try { child = walker.GetNextSibling(child); }
                catch { break; }
            }
            return false;
        }

        private static bool ContainsUserQueryElement(TreeWalker walker, AutomationElement el, int depth, int maxDepth)
        {
            if (el == null || depth > maxDepth) return false;
            try
            {
                var cur = el.Current;
                if (InterfaceModel.IsUserQueryNode(cur.AutomationId ?? "", cur.ClassName ?? "")) return true;
            }
            catch { return false; }

            AutomationElement child = null;
            try { child = walker.GetFirstChild(el); }
            catch { return false; }

            int guard = 0;
            while (child != null && guard < 24)
            {
                guard++;
                if (ContainsUserQueryElement(walker, child, depth + 1, maxDepth)) return true;
                try { child = walker.GetNextSibling(child); }
                catch { break; }
            }
            return false;
        }

        private static List<string> ExtractLiveMarkdownLines(TreeWalker walker, AutomationElement root)
        {
            var parts = new List<string>();
            int size = 0;

            Action<AutomationElement, int> walk = null;
            walk = (el, depth) =>
            {
                if (el == null || depth > 18 || size > 32768) return;
                try
                {
                    var cur = el.Current;
                    string cls = cur.ClassName ?? "";
                    if (InterfaceModel.IsSidebarClassName(cls) ||
                        InterfaceModel.IsThinkingClassName(cls) ||
                        InterfaceModel.IsVisuallyHiddenClassName(cls))
                    {
                        return;
                    }
                    ControlType ct = cur.ControlType;
                    if (ct == ControlType.Button) return;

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
                while (child != null && guard < 200 && size <= 32768)
                {
                    guard++;
                    walk(child, depth + 1);
                    try { child = walker.GetNextSibling(child); }
                    catch { break; }
                }
            };

            walk(root, 0);
            return parts;
        }

        private bool TryCaptureWindowBitmap(IntPtr hwnd, out WinRect winRect)
        {
            winRect = new WinRect();
            try
            {
                if (hwnd == IntPtr.Zero || IsIconic(hwnd))
                {
                    ReadIssues.Add("window:minimized");
                    return false;
                }

                if (!GetWindowRect(hwnd, out winRect))
                {
                    ReadIssues.Add("window:rect");
                    return false;
                }

                int w = winRect.Right - winRect.Left;
                int h = winRect.Bottom - winRect.Top;
                if (w < 200 || h < 200 || w > 16384 || h > 16384)
                {
                    ReadIssues.Add("window:bounds");
                    return false;
                }

                if (_captureBitmap == null || _captureBitmap.Width != w || _captureBitmap.Height != h)
                {
                    if (_captureBitmap != null) _captureBitmap.Dispose();
                    _captureBitmap = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                }

                bool ok = false;
                using (Graphics g = Graphics.FromImage(_captureBitmap))
                {
                    IntPtr hdc = g.GetHdc();
                    try
                    {
                        ok = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT);
                        if (!ok) ok = PrintWindow(hwnd, hdc, 0);
                    }
                    finally
                    {
                        g.ReleaseHdc(hdc);
                    }
                }

                if (!ok)
                {
                    ReadIssues.Add("printwin:failed");
                    return false;
                }

                Color p1 = _captureBitmap.GetPixel(Math.Min(40, w - 1), Math.Min(100, h - 1));
                Color p2 = _captureBitmap.GetPixel(Math.Min(160, w - 1), Math.Min(200, h - 1));
                Color p3 = _captureBitmap.GetPixel(Math.Min(300, w - 1), Math.Min(300, h - 1));
                if ((p1.R | p1.G | p1.B | p2.R | p2.G | p2.B | p3.R | p3.G | p3.B) == 0)
                {
                    ReadIssues.Add("printwin:blank");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                ReadIssues.Add("printwin:" + ex.GetType().Name);
                return false;
            }
        }

        private void AnalyzeTrailingRowPatch(
            Bitmap bmp,
            WinRect winRect,
            System.Windows.Rect rowBounds,
            string stateKey,
            bool isSelected,
            bool cursorHovered,
            double nowSec,
            out bool hasAttention,
            out bool hasInProgress)
        {
            hasAttention = false;
            hasInProgress = false;
            if (bmp == null) return;

            int rx = (int)Math.Round(rowBounds.Left - winRect.Left);
            int ry = (int)Math.Round(rowBounds.Top - winRect.Top);
            int rw = (int)Math.Round(rowBounds.Width);
            int rh = (int)Math.Round(rowBounds.Height);

            if (rw < 100 || rh < 18 || rh > 140) return;
            if (rx < 0 || ry < 0 || rx + rw > bmp.Width || ry + rh > bmp.Height) return;

            int padRight = Math.Max(4, (int)Math.Round(rh * 0.14));
            int spanW = Math.Max(28, (int)Math.Round(rh * 1.05));
            int xEnd = Math.Min(bmp.Width, rx + rw - padRight);
            int xStart = Math.Max(Math.Max(0, rx), xEnd - spanW);

            int padY = Math.Max(2, (int)Math.Round(rh * 0.08));
            int yStart = Math.Max(0, ry + padY);
            int yEnd = Math.Min(bmp.Height, ry + rh - padY);

            int patchW = xEnd - xStart;
            int patchH = yEnd - yStart;
            if (patchW < 12 || patchH < 12) return;

            BitmapData bd = null;
            int stride;
            int totalBytes;
            try
            {
                bd = bmp.LockBits(new Rectangle(xStart, yStart, patchW, patchH), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                stride = Math.Abs(bd.Stride);
                totalBytes = stride * patchH;
                if (_patchBuffer == null || _patchBuffer.Length < totalBytes)
                {
                    _patchBuffer = new byte[Math.Max(totalBytes, 16384)];
                }
                Marshal.Copy(bd.Scan0, _patchBuffer, 0, totalBytes);
            }
            catch
            {
                return;
            }
            finally
            {
                if (bd != null)
                {
                    try { bmp.UnlockBits(bd); }
                    catch { }
                }
            }

            RowPatchState prev;
            if (!_rowPatchStates.TryGetValue(stateKey, out prev))
            {
                if (_rowPatchStates.Count > 128)
                {
                    var staleKeys = _rowPatchStates
                        .Where(kv => (!kv.Value.WasInProgress || nowSec > kv.Value.MotionActiveUntil) &&
                                     nowSec - kv.Value.ReferenceAt > 120.0)
                        .Select(kv => kv.Key)
                        .ToList();
                    foreach (string sk in staleKeys) _rowPatchStates.Remove(sk);
                    if (_rowPatchStates.Count > 256)
                    {
                        var inactiveKeys = _rowPatchStates
                            .Where(kv => !kv.Value.WasInProgress || nowSec > kv.Value.MotionActiveUntil)
                            .Select(kv => kv.Key)
                            .ToList();
                        foreach (string ik in inactiveKeys) _rowPatchStates.Remove(ik);
                    }
                }
                prev = new RowPatchState();
                _rowPatchStates[stateKey] = prev;
            }

            EvaluatePatchBuffer(_patchBuffer, stride, patchW, patchH, rh, prev, isSelected, cursorHovered, nowSec,
                out hasAttention, out hasInProgress);
        }

        public static void EvaluatePatchBuffer(
            byte[] bgraBuffer,
            int stride,
            int patchW,
            int patchH,
            int rowHeight,
            RowPatchState prev,
            bool isSelected,
            bool cursorHovered,
            double nowSec,
            out bool hasAttention,
            out bool hasInProgress)
        {
            hasAttention = false;
            hasInProgress = false;
            if (bgraBuffer == null || prev == null || patchW < 12 || patchH < 12) return;

            int[] rs = new int[5];
            int[] gs = new int[5];
            int[] bs = new int[5];
            for (int s = 0; s < 5; s++)
            {
                int sx = Math.Min(patchW - 1, Math.Max(0, ((s + 1) * patchW) / 6));
                int off = sx * 4;
                bs[s] = bgraBuffer[off];
                gs[s] = bgraBuffer[off + 1];
                rs[s] = bgraBuffer[off + 2];
            }
            Array.Sort(rs);
            Array.Sort(gs);
            Array.Sort(bs);
            int bgR = rs[2];
            int bgG = gs[2];
            int bgB = bs[2];

            int scanY0 = Math.Max(1, (int)(patchH * 0.12));
            int scanY1 = Math.Min(patchH - 1, (int)Math.Ceiling(patchH * 0.88));
            int accentPixels = 0;
            int monoPixels = 0;

            int packedLen = patchW * patchH * 3;
            int bgShift = Math.Abs(bgR - prev.BgR) + Math.Abs(bgG - prev.BgG) + Math.Abs(bgB - prev.BgB);
            bool hasValidRef = !cursorHovered &&
                               prev.ReferencePixels != null &&
                               prev.ReferencePixels.Length == packedLen &&
                               prev.Width == patchW &&
                               prev.Height == patchH &&
                               prev.IsSelected == isSelected &&
                               bgShift < 12;

            int changedPixels = 0;
            byte[] currentPixels = cursorHovered ? null : new byte[packedLen];

            int dst = 0;
            for (int y = 0; y < patchH; y++)
            {
                int rowOff = y * stride;
                bool inScanBand = y >= scanY0 && y <= scanY1;
                for (int x = 0; x < patchW; x++)
                {
                    int off = rowOff + x * 4;
                    int b = bgraBuffer[off];
                    int g = bgraBuffer[off + 1];
                    int r = bgraBuffer[off + 2];

                    if (inScanBand)
                    {
                        int diff = Math.Abs(r - bgR) + Math.Abs(g - bgG) + Math.Abs(b - bgB);
                        if (hasValidRef)
                        {
                            int refR = prev.ReferencePixels[dst];
                            int refG = prev.ReferencePixels[dst + 1];
                            int refB = prev.ReferencePixels[dst + 2];
                            int refDiff = Math.Abs(refR - prev.BgR) + Math.Abs(refG - prev.BgG) + Math.Abs(refB - prev.BgB);
                            if (diff >= 45 || refDiff >= 45)
                            {
                                int dr = Math.Abs(r - refR) + Math.Abs(g - refG) + Math.Abs(b - refB);
                                if (dr >= 25) changedPixels++;
                            }
                        }

                        if (diff >= 55)
                        {
                            int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
                            int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
                            if ((maxC - minC) >= 65) accentPixels++;
                            else monoPixels++;
                        }
                    }

                    if (currentPixels != null)
                    {
                        currentPixels[dst] = (byte)r;
                        currentPixels[dst + 1] = (byte)g;
                        currentPixels[dst + 2] = (byte)b;
                    }
                    dst += 3;
                }
            }

            int minAccentPixels = Math.Max(10, (int)Math.Round(rowHeight * rowHeight * 0.015));
            int minMonoPixels = Math.Max(12, (int)Math.Round(rowHeight * rowHeight * 0.015));
            int minChangedPixels = Math.Max(10, (int)Math.Round(rowHeight * rowHeight * 0.008));

            hasAttention = accentPixels >= minAccentPixels;

            if (hasAttention)
            {
                prev.MotionActiveUntil = 0;
                prev.WasInProgress = false;
                prev.ReferencePixels = null;
                return;
            }

            if (cursorHovered)
            {
                // Hovering overlays the 3-dots menu button and row highlight; drop reference pixels
                // so hover exit starts clean, and bound hover grace to <=15s after last real rotation.
                prev.ReferencePixels = null;
                if (prev.WasInProgress && monoPixels >= minMonoPixels && nowSec <= prev.MotionActiveUntil)
                {
                    double cappedExtend = Math.Min(nowSec + 5.0, prev.LastRealMotionAt + 15.0);
                    if (cappedExtend > prev.MotionActiveUntil)
                    {
                        prev.MotionActiveUntil = cappedExtend;
                    }
                }
                hasInProgress = prev.WasInProgress && nowSec <= prev.MotionActiveUntil;
                if (!hasInProgress) prev.WasInProgress = false;
                return;
            }

            if (monoPixels >= minMonoPixels)
            {
                if (!hasValidRef)
                {
                    prev.Width = patchW;
                    prev.Height = patchH;
                    prev.IsSelected = isSelected;
                    prev.BgR = bgR;
                    prev.BgG = bgG;
                    prev.BgB = bgB;
                    prev.ReferencePixels = currentPixels;
                    prev.ReferenceAt = nowSec;
                }
                else if (changedPixels >= minChangedPixels)
                {
                    // Anchor-frame motion confirmed: renew active window and advance reference frame.
                    prev.LastRealMotionAt = nowSec;
                    prev.MotionActiveUntil = nowSec + 12.0;
                    prev.WasInProgress = true;
                    prev.BgR = bgR;
                    prev.BgG = bgG;
                    prev.BgB = bgB;
                    prev.ReferencePixels = currentPixels;
                    prev.ReferenceAt = nowSec;
                }
                else if (nowSec - prev.ReferenceAt >= 0.65)
                {
                    // Do not advance ReferencePixels on rapid <650ms UIAObserver bursts when delta is
                    // still below threshold (prevents "boiling frog" sliding-reference decay).
                    prev.BgR = bgR;
                    prev.BgG = bgG;
                    prev.BgB = bgB;
                    prev.ReferencePixels = currentPixels;
                    prev.ReferenceAt = nowSec;
                }

                hasInProgress = prev.WasInProgress && nowSec <= prev.MotionActiveUntil;
                if (!hasInProgress) prev.WasInProgress = false;
            }
            else
            {
                // Trailing slot is visibly blank (no spinner and no accent dot).
                prev.MotionActiveUntil = 0;
                prev.WasInProgress = false;
                prev.ReferencePixels = null;
            }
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

                bool isConv;
                string liveKey = InterfaceModel.ExtractRouteKey(GetValue(link), out isConv);
                if (!string.Equals(liveKey, nav.To, StringComparison.Ordinal))
                    return DispatchFailure.Stale;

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

        public DispatchFailure? SendContinue(ContinueIntent intent)
        {
            if (intent == null || intent.Prompt == null || intent.Prompt.Scope == null)
                return DispatchFailure.Stale;

            int hwnd = intent.Prompt.Scope.Window;
            InterpretedWindow iw;
            if (!_lastWindows.TryGetValue(hwnd, out iw))
                return DispatchFailure.Stale;

            if (iw.View.Scope != intent.Prompt.Scope ||
                iw.View.Cards.Count > 0 ||
                iw.View.IsGenerating ||
                iw.StopButtonKey.HasValue ||
                !iw.ComposerKey.HasValue ||
                !iw.ContinueAnchorKey.HasValue)
            {
                return DispatchFailure.Stale;
            }

            AutomationElement composer;
            if (!_elements.TryGetValue(iw.ComposerKey.Value, out composer) || composer == null)
                return DispatchFailure.Stale;

            AutomationElement anchor;
            if (!_elements.TryGetValue(iw.ContinueAnchorKey.Value, out anchor) || anchor == null)
                return DispatchFailure.Stale;

            TreeWalker walker = TreeWalker.ControlViewWalker;
            try
            {
                // 1. Re-verify active conversation route on the enclosing Web Document
                if (!LiveDocumentMatchesScope(walker, composer, intent.Prompt.Scope.Conversation))
                    return DispatchFailure.Stale;

                // 2. Re-verify composer is still enabled, empty (ql-blank), and user is not typing
                if (!composer.Current.IsEnabled) return DispatchFailure.Stale;
                bool blank;
                if (!EvaluateComposerState(composer, hwnd, out blank) || !blank)
                    return DispatchFailure.Stale;

                // 3. Re-verify no stop button is active in the composer area
                if (HasLiveStopButtonNearComposer(walker, composer))
                    return DispatchFailure.Stale;

                // 4. Re-read the step-limit message anchor to verify it hasn't changed
                List<string> liveLines = ExtractLiveMarkdownLines(walker, anchor);
                if (liveLines == null || liveLines.Count == 0 || !_policy.AutoContinue.MatchesContinuePrompt(liveLines))
                    return DispatchFailure.Stale;

                // 5. Set continue message via ValuePattern (zero focus stealing, zero clipboard pollution)
                object patObj;
                if (!composer.TryGetCurrentPattern(ValuePattern.Pattern, out patObj))
                    return DispatchFailure.Rejected;
                var vp = patObj as ValuePattern;
                if (vp == null) return DispatchFailure.Rejected;

                vp.SetValue(intent.Message);

                // 6. Wait for Angular/Quill to bind text and enable the Send button (poll up to 450ms)
                AutomationElement sendBtn = null;
                Stopwatch waitSw = Stopwatch.StartNew();
                Thread.Sleep(150);

                while (waitSw.ElapsedMilliseconds <= 480)
                {
                    if (!LiveDocumentMatchesScope(walker, composer, intent.Prompt.Scope.Conversation))
                    {
                        try { vp.SetValue(""); } catch { }
                        return DispatchFailure.Stale;
                    }

                    sendBtn = FindEnabledSendButtonNearComposer(walker, composer, iw);
                    if (sendBtn != null) break;
                    Thread.Sleep(60);
                }

                if (sendBtn == null)
                {
                    try { vp.SetValue(""); } catch { }
                    return DispatchFailure.Rejected;
                }

                DispatchFailure? invResult = InvokeElement(sendBtn);
                if (invResult.HasValue)
                {
                    try { vp.SetValue(""); } catch { }
                    return invResult;
                }

                return null;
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

        private static bool LiveDocumentMatchesScope(TreeWalker walker, AutomationElement startEl, string expectedConversation)
        {
            if (string.IsNullOrEmpty(expectedConversation)) return false;
            if (expectedConversation.StartsWith("doc:", StringComparison.Ordinal)) return true;

            AutomationElement cur = startEl;
            for (int i = 0; i < 16 && cur != null; i++)
            {
                try
                {
                    if (cur.Current.ControlType == ControlType.Document)
                    {
                        string url = GetValue(cur) ?? "";
                        bool isConv;
                        string key = InterfaceModel.ExtractRouteKey(url, out isConv);
                        return string.Equals(key, expectedConversation, StringComparison.Ordinal);
                    }
                    cur = walker.GetParent(cur);
                }
                catch { return false; }
            }
            return false;
        }

        private bool HasLiveStopButtonNearComposer(TreeWalker walker, AutomationElement composer)
        {
            AutomationElement container = FindComposerContainer(walker, composer);
            if (container == null) return false;
            try
            {
                AutomationElementCollection btns = container.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                for (int i = 0; i < btns.Count; i++)
                {
                    try
                    {
                        var cur = btns[i].Current;
                        if (!cur.IsEnabled || cur.IsOffscreen) continue;
                        string nm = cur.Name ?? "";
                        if (_policy.AutoContinue.IsStopButton(cur.AutomationId ?? "", cur.ClassName ?? "", new[] { nm }))
                            return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        private AutomationElement FindEnabledSendButtonNearComposer(TreeWalker walker, AutomationElement composer, InterpretedWindow iw)
        {
            if (iw != null && iw.SendButtonKey.HasValue)
            {
                AutomationElement cached;
                if (_elements.TryGetValue(iw.SendButtonKey.Value, out cached) && cached != null)
                {
                    try
                    {
                        var cur = cached.Current;
                        string nm = cur.Name ?? "";
                        if (cur.IsEnabled && !cur.IsOffscreen &&
                            !_policy.AutoContinue.IsStopButton(cur.AutomationId ?? "", cur.ClassName ?? "", new[] { nm }) &&
                            _policy.AutoContinue.IsSendButton(cur.AutomationId ?? "", cur.ClassName ?? "", new[] { nm }))
                        {
                            return cached;
                        }
                    }
                    catch { }
                }
            }

            AutomationElement container = FindComposerContainer(walker, composer);
            if (container == null) return null;

            try
            {
                AutomationElementCollection btns = container.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                for (int i = 0; i < btns.Count; i++)
                {
                    try
                    {
                        var cur = btns[i].Current;
                        if (!cur.IsEnabled || cur.IsOffscreen) continue;
                        string nm = cur.Name ?? "";
                        string aid = cur.AutomationId ?? "";
                        string cls = cur.ClassName ?? "";
                        if (!_policy.AutoContinue.IsStopButton(aid, cls, new[] { nm }) &&
                            _policy.AutoContinue.IsSendButton(aid, cls, new[] { nm }))
                        {
                            return btns[i];
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private static AutomationElement FindComposerContainer(TreeWalker walker, AutomationElement composer)
        {
            AutomationElement cur = composer;
            AutomationElement best = null;
            for (int i = 0; i < 5 && cur != null; i++)
            {
                try { cur = walker.GetParent(cur); }
                catch { break; }
                if (cur == null) break;
                best = cur;
                try
                {
                    string cls = cur.Current.ClassName ?? "";
                    if (cls.IndexOf("text-input-field", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        cls.IndexOf("text-input-field_", StringComparison.OrdinalIgnoreCase) < 0 &&
                        cls.IndexOf("text-input-field-", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        return cur;
                    }
                }
                catch { }
            }
            return best;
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
                    doc = FindGeminiWebDocument(win);
                }
                catch { }

                if (doc == null) continue;
                write("=== Window hwnd=" + hwnd + " title=\"" + title + "\" ===");

                InterpretedWindow iw = InspectDocumentFast(doc, hwnd);
                if (iw == null) continue;

                write("  selection=" + (iw.View.Selection ?? "<none>") +
                      " complete=" + iw.View.Complete +
                      " composerEmpty=" + iw.View.ComposerEmpty +
                      " generating=" + iw.View.IsGenerating +
                      " rows=" + iw.View.Rows.Count +
                      " cards=" + iw.View.Cards.Count +
                      " continue=" + (iw.View.ContinuePrompt != null) +
                      (ReadIssues.Count > 0 ? " issues=" + string.Join(",", ReadIssues.OrderBy(x => x)) : ""));

                foreach (RowView r in iw.View.Rows)
                {
                    write("  [ROW] id=" + r.Id + " attention=" + r.Attention + " inProgress=" + r.InProgress + " actionable=" + r.Actionable);
                }
                foreach (CardView c in iw.View.Cards)
                {
                    string bodyPreview = string.Join(" | ", c.Id.Body.Take(4));
                    if (bodyPreview.Length > 120) bodyPreview = bodyPreview.Substring(0, 120) + "...";
                    write("  [CARD] approval=" + (c.Approval != null ? c.Approval.Label : "<none>") + " body=\"" + bodyPreview + "\"");
                }
                if (iw.View.ContinuePrompt != null)
                {
                    string contPreview = string.Join(" ", iw.View.ContinuePrompt.Body.Skip(Math.Max(0, iw.View.ContinuePrompt.Body.Count - 6)));
                    if (contPreview.Length > 140) contPreview = contPreview.Substring(contPreview.Length - 140);
                    write("  [CONTINUE] msg=\"" + _policy.AutoContinue.Message + "\" tail=\"" + contPreview + "\"");
                }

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
            _rowPatchStates.Clear();
            if (_captureBitmap != null)
            {
                try { _captureBitmap.Dispose(); }
                catch { }
                _captureBitmap = null;
            }
        }
    }
}
