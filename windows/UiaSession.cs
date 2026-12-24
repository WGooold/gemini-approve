using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace GeminiApprove
{
    public sealed class UiaSession : IDisposable
    {
        private const uint PW_RENDERFULLCONTENT = 0x00000002;
        private const uint WM_SETFOCUS = 0x0007;
        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_KEYUP = 0x0101;
        private const uint WM_CHAR = 0x0102;
        private const int VK_BACK = 0x08;
        private const int VK_ESCAPE = 0x1B;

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

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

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

        private static WindowView UnobservedWindow(int hwnd)
        {
            return new WindowView
            {
                Id = hwnd,
                Selection = null,
                Complete = false,
                ComposerEmpty = false,
                Rows = new List<RowView>(),
                Cards = new List<CardView>()
            };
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
                    views.Add(UnobservedWindow(hwnd));
                    continue;
                }

                if (doc == null)
                {
                    ReadIssues.Add("doc:missing");
                    views.Add(UnobservedWindow(hwnd));
                    continue;
                }

                InterpretedWindow interpreted = null;
                try
                {
                    var windowIssues = new HashSet<string>(StringComparer.Ordinal);
                    interpreted = InspectDocumentFast(doc, hwnd, windowIssues);
                    foreach (string issue in windowIssues) ReadIssues.Add(issue);
                }
                catch (Exception ex)
                {
                    ReadIssues.Add("inspect:" + ex.GetType().Name);
                }
                if (interpreted == null)
                {
                    views.Add(UnobservedWindow(hwnd));
                    continue;
                }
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
                    composerBlank = cls.IndexOf("ql-blank", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                else
                {
                    string val = GetValue(composerEl);
                    composerBlank = cls.IndexOf("ql-blank", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    string.IsNullOrEmpty((val ?? "").Trim());
                }

                if (!composerBlank) return false;

                bool windowForeground = GetForegroundWindow() == new IntPtr(hwnd);
                bool activelyTyping = windowForeground && cur.HasKeyboardFocus && MillisecondsSinceLastPhysicalInput() < 2500;
                return !activelyTyping;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSidebarElement(AutomationElement.AutomationElementInformation cur)
        {
            string cls = cur.ClassName ?? "";
            if (InterfaceModel.IsSidebarClassName(cls)) return true;
            string loc = cur.LocalizedControlType ?? "";
            if (string.Equals(loc, "navigation", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(loc, "导航", StringComparison.Ordinal))
            {
                return true;
            }
            string act = cur.ControlType != null ? cur.ControlType.ProgrammaticName : "";
            return act.EndsWith("Navigation", StringComparison.Ordinal);
        }

        private static void ClassifyElementZone(
            TreeWalker walker,
            AutomationElement el,
            out bool inSidebar,
            out bool inChatHistory,
            out bool inComposerArea,
            out bool inUserQuery,
            out AutomationElement chatHistoryEl)
        {
            inSidebar = false;
            inChatHistory = false;
            inComposerArea = false;
            inUserQuery = false;
            chatHistoryEl = null;

            if (el == null) return;
            try
            {
                var selfCur = el.Current;
                if (InterfaceModel.IsUserQueryNode(selfCur.AutomationId ?? "", selfCur.ClassName ?? ""))
                    inUserQuery = true;
            }
            catch { }

            AutomationElement anc = el;
            for (int lvl = 0; anc != null && lvl < 16; lvl++)
            {
                try { anc = walker.GetParent(anc); }
                catch { break; }
                if (anc == null) break;
                try
                {
                    var acur = anc.Current;
                    string act = acur.ControlType != null ? acur.ControlType.ProgrammaticName : "";
                    if (act.EndsWith("Document", StringComparison.Ordinal) || act.EndsWith("Window", StringComparison.Ordinal))
                        break;
                    if (IsSidebarElement(acur))
                    {
                        inSidebar = true;
                        break;
                    }
                    string acls = acur.ClassName ?? "";
                    string aaid = acur.AutomationId ?? "";
                    if (InterfaceModel.IsComposerContainerClassName(acls))
                        inComposerArea = true;
                    if (InterfaceModel.IsChatHistoryClassName(acls))
                    {
                        inChatHistory = true;
                        if (chatHistoryEl == null) chatHistoryEl = anc;
                    }
                    if (InterfaceModel.IsUserQueryNode(aaid, acls))
                        inUserQuery = true;
                }
                catch { break; }
            }
        }

        private InterpretedWindow InspectDocumentFast(AutomationElement doc, int hwnd, HashSet<string> windowIssues)
        {
            if (windowIssues == null) windowIssues = new HashSet<string>(StringComparer.Ordinal);
            TreeWalker walker = TreeWalker.ControlViewWalker;
            string docName = "";
            string docUrl = "";
            try { docName = doc.Current.Name ?? ""; } catch { }
            try { docUrl = GetValue(doc) ?? ""; } catch { }

            bool docIsConv;
            string docRouteKey = InterfaceModel.ExtractRouteKey(docUrl, out docIsConv);

            // 1. Composer state (+ classify in-transcript Edit boxes separately so they never steal composerEl)
            bool composerEmpty = false;
            bool composerBlank = true;
            bool hasActiveUserQueryEdit = false;
            var transcriptEdits = new List<AutomationElement>();
            var nonTranscriptEdits = new List<AutomationElement>();
            AutomationElement capturedChatHistoryEl = null;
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
                        AutomationElement ed = edits[i];
                        var ecur = ed.Current;
                        string ecls = ecur.ClassName ?? "";
                        bool inSidebar;
                        bool inChatHistory;
                        bool inComposerArea;
                        bool inUserQuery;
                        AutomationElement foundHist;
                        ClassifyElementZone(walker, ed, out inSidebar, out inChatHistory, out inComposerArea, out inUserQuery, out foundHist);
                        if (inSidebar) continue;
                        if (foundHist != null && capturedChatHistoryEl == null) capturedChatHistoryEl = foundHist;

                        if (inChatHistory)
                        {
                            if (ecur.IsEnabled && !ecur.IsOffscreen)
                            {
                                if (inUserQuery) hasActiveUserQueryEdit = true;
                                else transcriptEdits.Add(ed);
                            }
                            continue;
                        }

                        nonTranscriptEdits.Add(ed);
                        if (composerEl == null &&
                            (inComposerArea ||
                             ecls.IndexOf("ql-editor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             ecls.IndexOf("textarea", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            composerEl = ed;
                        }
                    }
                    catch { }
                }
                if (composerEl == null && nonTranscriptEdits.Count == 1)
                    composerEl = nonTranscriptEdits[0];
                if (composerEl != null)
                {
                    int cKey = _nextKey++;
                    _elements[cKey] = composerEl;
                    composerKey = cKey;
                    composerEmpty = EvaluateComposerState(composerEl, hwnd, out composerBlank);
                    if (hasActiveUserQueryEdit) composerEmpty = false;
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

                        bool enabledRoute = cur.IsEnabled &&
                                            (isConversation || !string.Equals(routeKey, "route:/app", StringComparison.Ordinal) || composerBlank);
                        bool actionable = enabledRoute && !cur.IsOffscreen;

                        scannedRows.Add(new ScannedRow
                        {
                            View = new RowView
                            {
                                Id = routeKey,
                                Attention = uiaAttention,
                                ApprovalFlag = uiaAttention,
                                InProgress = uiaInProgress,
                                Actionable = actionable,
                                Returnable = enabledRoute
                            },
                            IsConversation = isConversation,
                            IsActive = isActive,
                            Bounds = bounds
                        });
                    }
                    catch { }
                }
            }
            catch (Exception ex) { windowIssues.Add("links:" + ex.GetType().Name); }

            var uniqueScanned = scannedRows
                .Where(r => rowIdCounts.ContainsKey(r.View.Id) && rowIdCounts[r.View.Id] == 1)
                .ToList();

            var pixelCandidates = uniqueScanned
                .Where(r => r.IsConversation && r.View.Actionable &&
                            !r.Bounds.IsEmpty && !double.IsInfinity(r.Bounds.Left) &&
                            r.Bounds.Width > 0 && r.Bounds.Height > 0)
                .ToList();

            if (pixelCandidates.Count > 0)
            {
                double nowSec = SpinnerClock.Elapsed.TotalSeconds;
                WinRect winRect;
                if (TryCaptureWindowBitmap(new IntPtr(hwnd), windowIssues, out winRect))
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
                        bool hasApprovalFlag;
                        bool hasSpinner;
                        string stateKey = hwnd.ToString() + ":" + sr.View.Id;
                        AnalyzeTrailingRowPatch(_captureBitmap, winRect, sr.Bounds, stateKey, sr.IsActive, hovered, nowSec,
                            out hasAttention, out hasApprovalFlag, out hasSpinner);

                        if (!sr.IsActive && hasAttention)
                        {
                            sr.View.Attention = true;
                            if (hasApprovalFlag) sr.View.ApprovalFlag = true;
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
            var transcriptQuestionButtons = new List<AutomationElement>();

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
                            bool isQuestionBtnCandidate = cur.IsEnabled && !cur.IsOffscreen && !isReject && !isAllow &&
                                                          !isStopCandidate && !isThinkingCandidate &&
                                                          (InterfaceModel.IsHumanQuestionClassName(cls) ||
                                                           InterfaceModel.IsTranscriptQuestionButtonLabel(label));

                            if (!isStopCandidate && !isSendCandidate && !isThinkingCandidate &&
                                !isReject && !isAllow && !isQuestionBtnCandidate)
                                continue;

                            var ancestors = new List<AncestorInfo>();
                            bool inSidebar = false;
                            bool inChatHistory = false;
                            bool inUserQuery = InterfaceModel.IsUserQueryNode(aid, cls);
                            bool inQuestionContainer = InterfaceModel.IsHumanQuestionClassName(cls);
                            AutomationElement anc = walker.GetParent(btn);
                            for (int lvl = 0; anc != null && lvl < 16; lvl++)
                            {
                                string act = "";
                                string acls = "";
                                string aaid = "";
                                int[] rid = null;
                                try
                                {
                                    var acur = anc.Current;
                                    act = acur.ControlType != null ? acur.ControlType.ProgrammaticName : "";
                                    if (act.StartsWith("ControlType.", StringComparison.Ordinal))
                                        act = act.Substring("ControlType.".Length);
                                    if (act == "Document" || act == "Window") break;
                                    if (IsSidebarElement(acur))
                                    {
                                        inSidebar = true;
                                        break;
                                    }
                                    acls = acur.ClassName ?? "";
                                    aaid = acur.AutomationId ?? "";
                                    if (lvl < 8) rid = anc.GetRuntimeId();
                                }
                                catch { break; }

                                if (InterfaceModel.IsChatHistoryClassName(acls))
                                {
                                    inChatHistory = true;
                                    if (capturedChatHistoryEl == null) capturedChatHistoryEl = anc;
                                }
                                if (InterfaceModel.IsUserQueryNode(aaid, acls))
                                    inUserQuery = true;
                                if (InterfaceModel.IsHumanQuestionClassName(acls))
                                    inQuestionContainer = true;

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

                            if (inChatHistory && !inUserQuery &&
                                cur.IsEnabled && !cur.IsOffscreen &&
                                (isQuestionBtnCandidate || inQuestionContainer))
                            {
                                transcriptQuestionButtons.Add(btn);
                            }

                            if (isStopCandidate && !stopButtonKey.HasValue)
                            {
                                int sKey = _nextKey++;
                                _elements[sKey] = btn;
                                stopButtonKey = sKey;
                            }
                            else if (isSendCandidate && !inChatHistory)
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
                catch (Exception ex) { windowIssues.Add("btns:" + ex.GetType().Name); }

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
            bool hasHumanPrompt = false;

            // 4. Newest assistant turn check: latest-turn-scoped ask_question controls + step-limit auto-continue
            ContinuePrompt continuePrompt = null;
            int? continueAnchorKey = null;
            List<string> activeMcpHandles = new List<string>();

            if (ApprovalMachine.IsRealConversationId(currentSelection) &&
                !isGenerating &&
                cards.Count == 0)
            {
                try
                {
                    AutomationElement chatHistory = FindChatHistoryContainer(walker, doc, composerEl, capturedChatHistoryEl);
                    if (chatHistory != null)
                    {
                        List<AutomationElement> latestTurnRoots = GetLatestTurnContainers(walker, chatHistory);
                        hasHumanPrompt = HasHumanPromptInLatestTurn(
                            walker, latestTurnRoots, transcriptEdits, transcriptQuestionButtons);

                        if (_policy.AutoContinue.Enabled && !hasHumanPrompt && composerEl != null)
                        {
                            AutomationElement anchorEl;
                            List<string> latestLines = ExtractLatestAssistantMarkdownLines(walker, chatHistory, out anchorEl);
                            if (latestLines != null && latestLines.Count > 0 && anchorEl != null)
                            {
                                // Quick check with canAttachMcp=true before optionally scanning <user-query> MCP chips
                                if (_policy.AutoContinue.MatchesContinuePrompt(latestLines, _policy.AutoContinue.HasConfiguredMcpHandles || _policy.AutoContinue.AutoDiscoverMcps))
                                {
                                    List<string> discoveredMcps = _policy.AutoContinue.AutoDiscoverMcps
                                        ? ExtractConversationMcpHandles(walker, chatHistory)
                                        : new List<string>();
                                    bool canAttachMcp = _policy.AutoContinue.HasConfiguredMcpHandles || discoveredMcps.Count > 0;
                                    if (_policy.AutoContinue.MatchesContinuePrompt(latestLines, canAttachMcp))
                                    {
                                        var scope = new Scope(hwnd, currentSelection);
                                        continuePrompt = new ContinuePrompt(scope, latestLines);
                                        int aKey = _nextKey++;
                                        _elements[aKey] = anchorEl;
                                        continueAnchorKey = aKey;
                                        activeMcpHandles = discoveredMcps;
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        hasHumanPrompt = transcriptEdits.Count > 0 || transcriptQuestionButtons.Count > 0;
                    }
                }
                catch (Exception ex)
                {
                    windowIssues.Add("hist:" + ex.GetType().Name);
                }
            }

            return new InterpretedWindow
            {
                View = new WindowView
                {
                    Id = hwnd,
                    Selection = currentSelection,
                    Complete = windowIssues.Count == 0,
                    ComposerEmpty = composerEmpty,
                    Rows = uniqueRows,
                    Cards = cards,
                    IsGenerating = isGenerating,
                    HasHumanPrompt = hasHumanPrompt,
                    ContinuePrompt = continuePrompt,
                    ActiveMcpHandles = activeMcpHandles
                },
                ComposerKey = composerKey,
                SendButtonKey = sendButtonKey,
                StopButtonKey = stopButtonKey,
                ContinueAnchorKey = continueAnchorKey,
                RowKeys = rowKeys,
                ApprovalKeys = bindings
            };
        }

        private static AutomationElement FindChatHistoryContainer(
            TreeWalker walker,
            AutomationElement doc,
            AutomationElement composerEl,
            AutomationElement capturedChatHistoryEl)
        {
            if (capturedChatHistoryEl != null) return capturedChatHistoryEl;

            AutomationElement anc = composerEl;
            for (int up = 0; up < 10 && anc != null; up++)
            {
                try { anc = walker.GetParent(anc); }
                catch { anc = null; }
                if (anc == null) break;

                AutomationElement child = null;
                try { child = walker.GetFirstChild(anc); }
                catch { child = null; }

                int guard = 0;
                while (child != null && guard < 32)
                {
                    guard++;
                    try
                    {
                        string cls = child.Current.ClassName ?? "";
                        if (InterfaceModel.IsChatHistoryClassName(cls))
                        {
                            return child;
                        }
                    }
                    catch { }
                    try { child = walker.GetNextSibling(child); }
                    catch { break; }
                }
            }

            return FindChatHistoryRecursive(walker, doc, 0, 16);
        }

        private static AutomationElement FindChatHistoryRecursive(TreeWalker walker, AutomationElement el, int depth, int maxDepth)
        {
            if (el == null || depth > maxDepth) return null;
            try
            {
                var cur = el.Current;
                if (IsSidebarElement(cur)) return null;
                string cls = cur.ClassName ?? "";
                if (InterfaceModel.IsChatHistoryClassName(cls))
                {
                    return el;
                }
                if (InterfaceModel.IsComposerContainerClassName(cls)) return null;
                ControlType ct = cur.ControlType;
                if (ct == ControlType.Button || ct == ControlType.Hyperlink ||
                    ct == ControlType.Text || ct == ControlType.Edit || ct == ControlType.Image)
                {
                    return null;
                }
            }
            catch { return null; }

            AutomationElement child = null;
            try { child = walker.GetFirstChild(el); }
            catch { return null; }

            int guard = 0;
            while (child != null && guard < 40)
            {
                guard++;
                AutomationElement found = FindChatHistoryRecursive(walker, child, depth + 1, maxDepth);
                if (found != null) return found;
                try { child = walker.GetNextSibling(child); }
                catch { break; }
            }
            return null;
        }

        private static List<AutomationElement> GetLatestTurnContainers(TreeWalker walker, AutomationElement chatHistory)
        {
            var roots = new List<AutomationElement>();
            AutomationElement cur = null;
            try { cur = walker.GetLastChild(chatHistory); }
            catch { return roots; }

            int guard = 0;
            while (cur != null && guard < 12 && roots.Count < 2)
            {
                guard++;
                string cls = "";
                try { cls = cur.Current.ClassName ?? ""; }
                catch { cls = ""; }

                if (!InterfaceModel.IsVisuallyHiddenClassName(cls))
                {
                    roots.Add(cur);
                    bool isTurnBoundary = FindAssistantMarkdownElement(walker, cur, 0, 6) != null ||
                                          ContainsResponseContainerElement(walker, cur, 0, 4) ||
                                          ContainsUserQueryElement(walker, cur, 0, 4);
                    if (isTurnBoundary) break;
                }

                try { cur = walker.GetPreviousSibling(cur); }
                catch { break; }
            }
            return roots;
        }

        private static bool IsDescendantOfAny(TreeWalker walker, AutomationElement el, List<AutomationElement> roots)
        {
            if (el == null || roots == null || roots.Count == 0) return false;
            AutomationElement cur = el;
            for (int lvl = 0; cur != null && lvl < 18; lvl++)
            {
                for (int r = 0; r < roots.Count; r++)
                {
                    try
                    {
                        if (Automation.Compare(cur, roots[r])) return true;
                    }
                    catch { }
                }
                try { cur = walker.GetParent(cur); }
                catch { break; }
            }
            return false;
        }

        private static bool HasHumanPromptInLatestTurn(
            TreeWalker walker,
            List<AutomationElement> latestTurnRoots,
            List<AutomationElement> transcriptEdits,
            List<AutomationElement> transcriptQuestionButtons)
        {
            if (latestTurnRoots == null || latestTurnRoots.Count == 0) return false;

            if (transcriptEdits != null)
            {
                for (int i = 0; i < transcriptEdits.Count; i++)
                {
                    if (IsDescendantOfAny(walker, transcriptEdits[i], latestTurnRoots))
                        return true;
                }
            }

            if (transcriptQuestionButtons != null)
            {
                for (int i = 0; i < transcriptQuestionButtons.Count; i++)
                {
                    if (IsDescendantOfAny(walker, transcriptQuestionButtons[i], latestTurnRoots))
                        return true;
                }
            }

            int checkboxCount = 0;
            for (int r = 0; r < latestTurnRoots.Count; r++)
            {
                if (ContainsActiveQuestionControl(walker, latestTurnRoots[r], 0, 10, ref checkboxCount))
                    return true;
            }
            return false;
        }

        private static bool ContainsActiveQuestionControl(
            TreeWalker walker,
            AutomationElement el,
            int depth,
            int maxDepth,
            ref int checkboxCount)
        {
            if (el == null || depth > maxDepth) return false;
            try
            {
                var cur = el.Current;
                string cls = cur.ClassName ?? "";
                string aid = cur.AutomationId ?? "";
                if (InterfaceModel.IsThinkingClassName(cls) ||
                    InterfaceModel.IsVisuallyHiddenClassName(cls) ||
                    InterfaceModel.IsUserQueryNode(aid, cls))
                {
                    return false;
                }
                if (cur.IsEnabled && !cur.IsOffscreen)
                {
                    ControlType ct = cur.ControlType;
                    if (ct == ControlType.RadioButton) return true;
                    if (ct == ControlType.CheckBox)
                    {
                        checkboxCount++;
                        if (checkboxCount >= 2) return true;
                    }
                    if (InterfaceModel.IsHumanQuestionClassName(cls))
                        return true;
                }
            }
            catch { return false; }

            AutomationElement child = null;
            try { child = walker.GetFirstChild(el); }
            catch { return false; }

            int guard = 0;
            while (child != null && guard < 40)
            {
                guard++;
                if (ContainsActiveQuestionControl(walker, child, depth + 1, maxDepth, ref checkboxCount))
                    return true;
                try { child = walker.GetNextSibling(child); }
                catch { break; }
            }
            return false;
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
                    if (IsSidebarElement(cur) ||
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

        private bool TryCaptureWindowBitmap(IntPtr hwnd, HashSet<string> windowIssues, out WinRect winRect)
        {
            winRect = new WinRect();
            try
            {
                if (hwnd == IntPtr.Zero || IsIconic(hwnd))
                {
                    if (windowIssues != null) windowIssues.Add("window:minimized");
                    return false;
                }

                if (!GetWindowRect(hwnd, out winRect))
                {
                    if (windowIssues != null) windowIssues.Add("window:rect");
                    return false;
                }

                int w = winRect.Right - winRect.Left;
                int h = winRect.Bottom - winRect.Top;
                if (w < 200 || h < 200 || w > 16384 || h > 16384)
                {
                    if (windowIssues != null) windowIssues.Add("window:bounds");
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
                    if (windowIssues != null) windowIssues.Add("printwin:failed");
                    return false;
                }

                Color p1 = _captureBitmap.GetPixel(Math.Min(40, w - 1), Math.Min(100, h - 1));
                Color p2 = _captureBitmap.GetPixel(Math.Min(160, w - 1), Math.Min(200, h - 1));
                Color p3 = _captureBitmap.GetPixel(Math.Min(300, w - 1), Math.Min(300, h - 1));
                if ((p1.R | p1.G | p1.B | p2.R | p2.G | p2.B | p3.R | p3.G | p3.B) == 0)
                {
                    if (windowIssues != null) windowIssues.Add("printwin:blank");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                if (windowIssues != null) windowIssues.Add("printwin:" + ex.GetType().Name);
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
            out bool hasApprovalFlag,
            out bool hasInProgress)
        {
            hasAttention = false;
            hasApprovalFlag = false;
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
                out hasAttention, out hasApprovalFlag, out hasInProgress);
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
            bool unusedApprovalFlag;
            EvaluatePatchBuffer(bgraBuffer, stride, patchW, patchH, rowHeight, prev, isSelected, cursorHovered, nowSec,
                out hasAttention, out unusedApprovalFlag, out hasInProgress);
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
            out bool hasApprovalFlag,
            out bool hasInProgress)
        {
            hasAttention = false;
            hasApprovalFlag = false;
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
            int warmAccentPixels = 0;
            int accMinX = patchW;
            int accMaxX = -1;
            int accMinY = patchH;
            int accMaxY = -1;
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
                            if ((maxC - minC) >= 55)
                            {
                                accentPixels++;
                                if (r - b >= 45) warmAccentPixels++;
                                if (x < accMinX) accMinX = x;
                                if (x > accMaxX) accMaxX = x;
                                if (y < accMinY) accMinY = y;
                                if (y > accMaxY) accMaxY = y;
                            }
                            else
                            {
                                monoPixels++;
                            }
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
                int bw = accMaxX - accMinX + 1;
                int bh = accMaxY - accMinY + 1;
                double fill = (double)accentPixels / Math.Max(1, bw * bh);

                // 1. Color cue: Gemini pending-confirmation flag renders in warm orange-red (#FE4A00 / coral),
                //    whereas normal unread completion dot renders in Google Blue (#3186FF / #0B57D0).
                bool isWarmIcon = bw >= 5 && bh >= 6 && warmAccentPixels * 2 >= accentPixels;

                // 2. Theme-agnostic morphology cue: Material 'flag' icon is taller/hollow (fill ~0.35, hollow center,
                //    left flagpole stem with empty bottom-right), whereas '.blue-dot' is a compact solid circle (fill ~0.80).
                bool isFlagShape = false;
                if (bw >= 6 && bh >= 8 && bh >= bw - 1 && fill <= 0.58)
                {
                    int midX = accMinX + (bw - 1) / 2;
                    int midY = accMinY + (bh - 1) / 2;
                    int stemTopY = accMaxY - Math.Max(1, bh / 4);
                    int centerHits = 0;
                    int bottomLeft = 0;
                    int bottomRight = 0;

                    for (int yy = accMinY; yy <= accMaxY; yy++)
                    {
                        int rOff = yy * stride;
                        for (int xx = accMinX; xx <= accMaxX; xx++)
                        {
                            int pOff = rOff + xx * 4;
                            int pb = bgraBuffer[pOff];
                            int pg = bgraBuffer[pOff + 1];
                            int pr = bgraBuffer[pOff + 2];
                            int pDiff = Math.Abs(pr - bgR) + Math.Abs(pg - bgG) + Math.Abs(pb - bgB);
                            if (pDiff < 55) continue;
                            int pMax = pr > pg ? (pr > pb ? pr : pb) : (pg > pb ? pg : pb);
                            int pMin = pr < pg ? (pr < pb ? pr : pb) : (pg < pb ? pg : pb);
                            if ((pMax - pMin) < 55) continue;

                            if (Math.Abs(xx - midX) <= 1 && Math.Abs(yy - midY) <= 1)
                                centerHits++;
                            if (yy >= stemTopY)
                            {
                                if (xx <= midX) bottomLeft++;
                                else bottomRight++;
                            }
                        }
                    }

                    isFlagShape = centerHits <= 4 || (bottomLeft >= 2 && bottomRight == 0);
                }

                hasApprovalFlag = isWarmIcon || isFlagShape;
                prev.MotionActiveUntil = 0;
                prev.WasInProgress = false;
                prev.ReferencePixels = null;
                return;
            }

            if (cursorHovered)
            {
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

        private static void TryScrollIntoViewWithAncestors(TreeWalker walker, AutomationElement el)
        {
            AutomationElement cur = el;
            for (int lvl = 0; cur != null && lvl < 4; lvl++)
            {
                try
                {
                    object scrollObj;
                    if (cur.TryGetCurrentPattern(ScrollItemPattern.Pattern, out scrollObj))
                    {
                        var sip = scrollObj as ScrollItemPattern;
                        if (sip != null)
                        {
                            sip.ScrollIntoView();
                            return;
                        }
                    }
                }
                catch { }
                try { cur = walker.GetParent(cur); }
                catch { break; }
            }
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
                    TryScrollIntoViewWithAncestors(TreeWalker.ControlViewWalker, btn);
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
                if (!cur.IsEnabled) return DispatchFailure.Stale;
                if (cur.IsOffscreen)
                {
                    if (!nav.Returning) return DispatchFailure.Stale;
                    TryScrollIntoViewWithAncestors(TreeWalker.ControlViewWalker, link);
                    if (!link.Current.IsEnabled) return DispatchFailure.Stale;
                }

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

        private static List<string> ExtractConversationMcpHandles(TreeWalker walker, AutomationElement chatHistory)
        {
            var found = new List<string>();
            if (chatHistory == null) return found;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            TreeWalker rawWalker = TreeWalker.RawViewWalker;

            Action<AutomationElement> collectFromQuery = uq =>
            {
                var srLabels = new List<string>();
                var chipCandidates = new List<string>();
                int visited = 0;

                Action<AutomationElement, int, bool> walkUq = null;
                walkUq = (el, depth, parentHidden) =>
                {
                    if (el == null || depth > 10 || visited > 120) return;
                    visited++;
                    bool selfHidden = parentHidden;
                    try
                    {
                        var cur = el.Current;
                        string cls = cur.ClassName ?? "";
                        if (InterfaceModel.IsVisuallyHiddenClassName(cls) ||
                            cls.IndexOf("screen-reader-user-query-label", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            selfHidden = true;
                        }
                        if (cur.ControlType == ControlType.Text)
                        {
                            string nm = cur.Name ?? "";
                            if (nm.Length > 0)
                            {
                                if (selfHidden) srLabels.Add(nm);
                                else chipCandidates.Add(nm);
                            }
                        }
                    }
                    catch { return; }

                    AutomationElement ch = null;
                    try { ch = rawWalker.GetFirstChild(el); }
                    catch { return; }
                    int guard = 0;
                    while (ch != null && guard < 40)
                    {
                        guard++;
                        walkUq(ch, depth + 1, selfHidden);
                        try { ch = rawWalker.GetNextSibling(ch); }
                        catch { break; }
                    }
                };

                walkUq(uq, 0, false);

                List<string> verifiedQueryChips = AutoContinuePolicy.FilterVerifiedUserQueryMcpChips(chipCandidates, srLabels);
                for (int i = 0; i < verifiedQueryChips.Count; i++)
                {
                    string clean = verifiedQueryChips[i];
                    string key = AutoContinuePolicy.NormalizeMcpKey(clean);
                    if (!string.IsNullOrEmpty(clean) && !string.IsNullOrEmpty(key) && seen.Add(key))
                    {
                        found.Add(clean);
                    }
                }
            };

            int scanned = 0;
            Action<AutomationElement, int> scan = null;
            scan = (el, depth) =>
            {
                if (el == null || depth > 7 || scanned > 400) return;
                scanned++;
                try
                {
                    var cur = el.Current;
                    string cls = cur.ClassName ?? "";
                    string aid = cur.AutomationId ?? "";
                    if (InterfaceModel.IsResponseContainerNode(cls) ||
                        InterfaceModel.IsAssistantMarkdownNode(aid, cls) ||
                        InterfaceModel.IsThinkingClassName(cls) ||
                        InterfaceModel.IsVisuallyHiddenClassName(cls))
                    {
                        return;
                    }
                    if (InterfaceModel.IsUserQueryNode(aid, cls))
                    {
                        collectFromQuery(el);
                        return;
                    }
                    ControlType ct = cur.ControlType;
                    if (ct == ControlType.Button || ct == ControlType.Text || ct == ControlType.Hyperlink ||
                        ct == ControlType.Image || ct == ControlType.ListItem)
                    {
                        return;
                    }
                }
                catch { return; }

                AutomationElement ch = null;
                try { ch = walker.GetLastChild(el); }
                catch { return; }
                int guard = 0;
                while (ch != null && guard < 120)
                {
                    guard++;
                    scan(ch, depth + 1);
                    try { ch = walker.GetPreviousSibling(ch); }
                    catch { break; }
                }
            };

            scan(chatHistory, 0);
            return found;
        }

        private static AutomationElement FindAncestorDocument(TreeWalker walker, AutomationElement startEl)
        {
            AutomationElement cur = startEl;
            for (int i = 0; i < 16 && cur != null; i++)
            {
                try
                {
                    if (cur.Current.ControlType == ControlType.Document) return cur;
                    cur = walker.GetParent(cur);
                }
                catch { return null; }
            }
            return null;
        }

        private static int CountChar(string s, char target)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int count = 0;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == target) count++;
            }
            return count;
        }

        private static bool IsComposerBlankFast(AutomationElement composer)
        {
            try
            {
                string cls = composer.Current.ClassName ?? "";
                return cls.IndexOf("ql-blank", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        private static void PostChar(IntPtr hwnd, char ch)
        {
            PostMessageW(hwnd, WM_CHAR, new IntPtr((int)ch), new IntPtr(1));
        }

        private static void PostString(IntPtr hwnd, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            for (int i = 0; i < text.Length; i++)
            {
                PostChar(hwnd, text[i]);
                if (text.Length > 1) Thread.Sleep(2);
            }
        }

        private static void PostVirtualKey(IntPtr hwnd, int vk)
        {
            PostMessageW(hwnd, WM_KEYDOWN, new IntPtr(vk), new IntPtr(1));
            PostMessageW(hwnd, WM_KEYUP, new IntPtr(vk), new IntPtr(unchecked((int)0xC0000001)));
        }

        private static void PostBackspaces(IntPtr hwnd, int count)
        {
            for (int i = 0; i < count; i++)
            {
                PostVirtualKey(hwnd, VK_BACK);
                if (count > 4 && (i & 3) == 3) Thread.Sleep(2);
            }
        }

        private static bool NormalizeBootstrapAtInComposer(
            IntPtr hwndPtr,
            AutomationElement composer,
            ValuePattern vp)
        {
            if (vp == null) return false;
            string val = (GetValue(composer) ?? "").Trim('\r', '\n');
            if (string.Equals(val, "@", StringComparison.Ordinal)) return true;

            // If a delayed WM_CHAR from an earlier focus tier produced "@@", reset cleanly to "" then a single "@"
            try { vp.SetValue(""); }
            catch { return false; }

            bool cleared = false;
            for (int cPoll = 0; cPoll < 5; cPoll++)
            {
                Thread.Sleep(25);
                string emptyCheck = (GetValue(composer) ?? "").Trim('\r', '\n');
                if (emptyCheck.Length == 0 || IsComposerBlankFast(composer))
                {
                    cleared = true;
                    break;
                }
            }
            if (!cleared) return false;

            PostChar(hwndPtr, '@');
            for (int poll = 0; poll < 6; poll++)
            {
                Thread.Sleep(35);
                string check = (GetValue(composer) ?? "").Trim('\r', '\n');
                if (string.Equals(check, "@", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static bool EnsureComposerCharChannel(
            IntPtr hwndPtr,
            AutomationElement composer,
            ValuePattern vp)
        {
            // Tier 0: Pure background ValuePattern("") + PostMessageW(WM_CHAR '@') without focus steal
            vp.SetValue("");
            Thread.Sleep(35);
            PostChar(hwndPtr, '@');
            for (int poll = 0; poll < 6; poll++)
            {
                Thread.Sleep(35);
                string v = GetValue(composer) ?? "";
                if (!IsComposerBlankFast(composer) || v.IndexOf('@') >= 0)
                    return NormalizeBootstrapAtInComposer(hwndPtr, composer, vp);
            }

            // Tier 1: Background WM_SETFOCUS nudge on Chrome_WidgetWin_1 + ValuePattern("") + '@'
            PostMessageW(hwndPtr, WM_SETFOCUS, IntPtr.Zero, IntPtr.Zero);
            Thread.Sleep(30);
            vp.SetValue("");
            Thread.Sleep(35);
            PostChar(hwndPtr, '@');
            for (int poll = 0; poll < 6; poll++)
            {
                Thread.Sleep(35);
                string v = GetValue(composer) ?? "";
                if (!IsComposerBlankFast(composer) || v.IndexOf('@') >= 0)
                    return NormalizeBootstrapAtInComposer(hwndPtr, composer, vp);
            }

            // Tier 2: Explicit UIA composer.SetFocus() fallback when Chromium blurred IME in background
            try { composer.SetFocus(); } catch { }
            Thread.Sleep(45);
            vp.SetValue("");
            Thread.Sleep(35);
            PostChar(hwndPtr, '@');
            for (int poll = 0; poll < 6; poll++)
            {
                Thread.Sleep(35);
                string v = GetValue(composer) ?? "";
                if (!IsComposerBlankFast(composer) || v.IndexOf('@') >= 0)
                    return NormalizeBootstrapAtInComposer(hwndPtr, composer, vp);
            }

            return false;
        }

        private static bool EraseTrailingUnmountedMention(
            IntPtr hwndPtr,
            AutomationElement composer,
            int beforeFeff,
            int fallbackMaxChars)
        {
            // Progress-verified capsule-safe erasure: waits for UIA Value change after each backspace step
            // so delayed IPC never double-queues backspaces across a previously mounted '\uFEFF' capsule.
            int maxSteps = Math.Max(6, fallbackMaxChars + 6);
            for (int step = 0; step < maxSteps; step++)
            {
                string curVal = (GetValue(composer) ?? "").TrimEnd('\r', '\n');
                int curFeff = CountChar(curVal, '\uFEFF');
                if (curFeff > beforeFeff)
                {
                    return true; // Delayed InvokePattern just completed mounting the capsule!
                }
                if (curFeff < beforeFeff)
                {
                    return false; // Stop-loss guard: never backspace further if capsule count ever dropped
                }

                int lastFeff = curVal.LastIndexOf('\uFEFF');
                string tail = lastFeff >= 0 ? curVal.Substring(lastFeff + 1) : curVal;
                if (lastFeff >= 0 && tail.StartsWith(" ", StringComparison.Ordinal))
                {
                    tail = tail.Substring(1); // Preserve the single trailing space after the last capsule
                }

                if (tail.Length == 0)
                {
                    return false;
                }

                int burst = tail.Length > 2 ? Math.Min(tail.Length - 1, 3) : 1;
                PostBackspaces(hwndPtr, burst);

                bool changed = false;
                for (int w = 0; w < 5; w++)
                {
                    Thread.Sleep(25);
                    string nextVal = (GetValue(composer) ?? "").TrimEnd('\r', '\n');
                    if (!string.Equals(nextVal, curVal, StringComparison.Ordinal))
                    {
                        changed = true;
                        break;
                    }
                }
                if (!changed)
                {
                    return CountChar(GetValue(composer) ?? "", '\uFEFF') > beforeFeff;
                }
            }
            return CountChar(GetValue(composer) ?? "", '\uFEFF') > beforeFeff;
        }

        private static AutomationElement FindMatchingMentionMenuItem(
            AutomationElement doc,
            string targetHandle,
            out string matchedTitle,
            out bool sawAnyMentionOption)
        {
            matchedTitle = "";
            sawAnyMentionOption = false;
            if (doc == null) return null;

            ControlType[] candidateTypes = new[] { ControlType.MenuItem, ControlType.ListItem };
            for (int t = 0; t < candidateTypes.Length; t++)
            {
                AutomationElementCollection items = null;
                try
                {
                    items = doc.FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, candidateTypes[t]));
                }
                catch { items = null; }
                if (items == null || items.Count == 0) continue;

                var elements = new List<AutomationElement>();
                var names = new List<string>();

                for (int i = 0; i < items.Count; i++)
                {
                    try
                    {
                        AutomationElement item = items[i];
                        var cur = item.Current;
                        if (!cur.IsEnabled) continue;
                        string cls = cur.ClassName ?? "";
                        bool isMentionClass =
                            cls.IndexOf("at-mentions", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            cls.IndexOf("mat-mdc-option", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            cls.IndexOf("mention", StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!isMentionClass) continue;

                        string nm = cur.Name ?? "";
                        if (string.IsNullOrEmpty(nm)) continue;
                        sawAnyMentionOption = true;
                        elements.Add(item);
                        names.Add(nm);
                    }
                    catch { }
                }

                if (names.Count > 0)
                {
                    int idx = AutoContinuePolicy.FindMatchingMcpOptionIndex(names, targetHandle);
                    if (idx >= 0 && idx < elements.Count)
                    {
                        matchedTitle = AutoContinuePolicy.ExtractMentionOptionTitle(names[idx]);
                        return elements[idx];
                    }
                }
            }

            return null;
        }

        private static bool HasOpenMentionMenu(AutomationElement doc)
        {
            if (doc == null) return false;
            try
            {
                AutomationElementCollection menus = doc.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu));
                for (int i = 0; i < menus.Count; i++)
                {
                    try
                    {
                        var cur = menus[i].Current;
                        string cls = cur.ClassName ?? "";
                        if (!cur.IsOffscreen && cls.IndexOf("at-mentions", StringComparison.OrdinalIgnoreCase) >= 0)
                            return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        private static void RollbackComposer(IntPtr hwndPtr, AutomationElement doc, AutomationElement composer, ValuePattern vp)
        {
            try
            {
                if (HasOpenMentionMenu(doc))
                {
                    PostVirtualKey(hwndPtr, VK_ESCAPE);
                    Thread.Sleep(35);
                }
            }
            catch { }

            try
            {
                if (vp != null) vp.SetValue("");
            }
            catch { }
            Thread.Sleep(60);

            if (!IsComposerBlankFast(composer))
            {
                PostVirtualKey(hwndPtr, VK_ESCAPE);
                Thread.Sleep(25);
                PostBackspaces(hwndPtr, 48);
                Thread.Sleep(60);
                try
                {
                    if (vp != null) vp.SetValue("");
                }
                catch { }
            }
        }

        public DispatchFailure? SendContinue(ContinueIntent intent)
        {
            if (intent == null || intent.Prompt == null || intent.Prompt.Scope == null)
                return DispatchFailure.Stale;

            int hwnd = intent.Prompt.Scope.Window;
            string expectedConv = intent.Prompt.Scope.Conversation;
            InterpretedWindow iw;
            if (!_lastWindows.TryGetValue(hwnd, out iw))
                return DispatchFailure.Stale;

            if (iw.View.Scope != intent.Prompt.Scope ||
                iw.View.Cards.Count > 0 ||
                iw.View.IsGenerating ||
                iw.View.HasHumanPrompt ||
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
            AutomationElement doc = null;
            ValuePattern vp = null;
            IntPtr hwndPtr = new IntPtr(hwnd);
            bool modifiedComposer = false;
            try
            {
                if (!LiveDocumentMatchesScope(walker, composer, expectedConv))
                    return DispatchFailure.Stale;

                if (!composer.Current.IsEnabled) return DispatchFailure.Stale;
                bool blank;
                if (!EvaluateComposerState(composer, hwnd, out blank) || !blank)
                    return DispatchFailure.Stale;

                if (HasLiveStopButtonNearComposer(walker, composer))
                    return DispatchFailure.Stale;

                bool hasMcpTargets = intent.McpHandles != null && intent.McpHandles.Count > 0;
                List<string> liveLines = ExtractLiveMarkdownLines(walker, anchor);
                if (liveLines == null || liveLines.Count == 0 || !_policy.AutoContinue.MatchesContinuePrompt(liveLines, hasMcpTargets))
                    return DispatchFailure.Stale;

                object patObj;
                if (!composer.TryGetCurrentPattern(ValuePattern.Pattern, out patObj))
                    return DispatchFailure.Rejected;
                vp = patObj as ValuePattern;
                if (vp == null) return DispatchFailure.Rejected;

                doc = FindAncestorDocument(walker, composer);

                if (!hasMcpTargets)
                {
                    modifiedComposer = true;
                    vp.SetValue(intent.Message);
                }
                else
                {
                    if (doc == null) return DispatchFailure.Stale;

                    modifiedComposer = true;
                    if (!EnsureComposerCharChannel(hwndPtr, composer, vp))
                    {
                        RollbackComposer(hwndPtr, doc, composer, vp);
                        return DispatchFailure.Rejected;
                    }

                    int mountedCount = 0;
                    bool pendingBootstrapAt = true;
                    for (int hIdx = 0; hIdx < intent.McpHandles.Count; hIdx++)
                    {
                        string handle = AutoContinuePolicy.CleanMcpHandle(intent.McpHandles[hIdx]);
                        if (string.IsNullOrEmpty(handle)) continue;

                        if (!LiveDocumentMatchesScope(walker, composer, expectedConv) ||
                            HasLiveStopButtonNearComposer(walker, composer))
                        {
                            RollbackComposer(hwndPtr, doc, composer, vp);
                            return DispatchFailure.Stale;
                        }

                        bool alreadyTypedLeadingAt = pendingBootstrapAt;
                        pendingBootstrapAt = false;
                        for (int round = 0; round < 2; round++)
                        {
                            int beforeFeff = CountChar(GetValue(composer) ?? "", '\uFEFF');
                            int typedChars = 1;
                            if (!alreadyTypedLeadingAt)
                            {
                                string preVal = (GetValue(composer) ?? "").TrimEnd('\r', '\n');
                                if (preVal.Length > 0 && !char.IsWhiteSpace(preVal[preVal.Length - 1]))
                                {
                                    PostChar(hwndPtr, ' ');
                                    typedChars++;
                                    Thread.Sleep(15);
                                }
                                PostChar(hwndPtr, '@');
                            }
                            alreadyTypedLeadingAt = false;

                            string firstToken = AutoContinuePolicy.FirstFilterToken(handle);
                            string remainder = "";
                            if (handle.Length > firstToken.Length)
                            {
                                string rawRem = Regex.Replace(handle.Substring(firstToken.Length), @"[\s·•\-_:]+", " ").Trim();
                                if (!string.IsNullOrEmpty(rawRem)) remainder = " " + rawRem;
                            }
                            if (!string.IsNullOrEmpty(firstToken))
                            {
                                PostString(hwndPtr, firstToken);
                                typedChars += firstToken.Length;
                            }

                            AutomationElement matchedOption = null;
                            string matchedTitle = "";
                            bool sawAnyMention = false;
                            bool typedRemainder = string.IsNullOrEmpty(remainder);

                            for (int poll = 0; poll < 9; poll++)
                            {
                                Thread.Sleep(65);
                                bool pollSawAny;
                                matchedOption = FindMatchingMentionMenuItem(doc, handle, out matchedTitle, out pollSawAny);
                                if (pollSawAny) sawAnyMention = true;
                                if (matchedOption != null) break;

                                if (!typedRemainder && poll == 2)
                                {
                                    PostString(hwndPtr, remainder);
                                    typedChars += remainder.Length;
                                    typedRemainder = true;
                                }
                            }

                            bool chipMounted = false;
                            if (matchedOption != null)
                            {
                                DispatchFailure? optFailure = DispatchFailure.Rejected;
                                try { optFailure = InvokeElement(matchedOption); }
                                catch { optFailure = DispatchFailure.Stale; }

                                if (optFailure == null)
                                {
                                    for (int vPoll = 0; vPoll < 10; vPoll++)
                                    {
                                        Thread.Sleep(45);
                                        string afterVal = GetValue(composer) ?? "";
                                        if (CountChar(afterVal, '\uFEFF') > beforeFeff)
                                        {
                                            chipMounted = true;
                                            break;
                                        }
                                    }
                                }
                            }

                            if (chipMounted)
                            {
                                mountedCount++;
                                break;
                            }

                            PostVirtualKey(hwndPtr, VK_ESCAPE);
                            Thread.Sleep(40);
                            if (EraseTrailingUnmountedMention(hwndPtr, composer, beforeFeff, typedChars))
                            {
                                mountedCount++;
                                break;
                            }
                            Thread.Sleep(30);

                            if (round == 0 && !sawAnyMention)
                            {
                                try { composer.SetFocus(); } catch { }
                                Thread.Sleep(40);
                                continue;
                            }
                            break;
                        }
                    }

                    // Hard guarantee: never send plain "继续" without MCP capsules when MCPs are configured!
                    if (mountedCount == 0 || CountChar(GetValue(composer) ?? "", '\uFEFF') == 0)
                    {
                        RollbackComposer(hwndPtr, doc, composer, vp);
                        return DispatchFailure.Rejected;
                    }

                    if (HasOpenMentionMenu(doc))
                    {
                        PostVirtualKey(hwndPtr, VK_ESCAPE);
                        Thread.Sleep(35);
                    }

                    if (!string.IsNullOrEmpty(intent.Message))
                    {
                        string preMsg = (GetValue(composer) ?? "").TrimEnd('\r', '\n');
                        if (preMsg.Length > 0 && !char.IsWhiteSpace(preMsg[preMsg.Length - 1]))
                        {
                            PostChar(hwndPtr, ' ');
                            Thread.Sleep(15);
                        }
                        PostString(hwndPtr, intent.Message);

                        bool msgReady = false;
                        for (int mPoll = 0; mPoll < 6; mPoll++)
                        {
                            Thread.Sleep(40);
                            string curVal = GetValue(composer) ?? "";
                            if (curVal.IndexOf(intent.Message, StringComparison.Ordinal) >= 0 &&
                                CountChar(curVal, '\uFEFF') > 0)
                            {
                                msgReady = true;
                                break;
                            }
                        }
                        if (!msgReady)
                        {
                            RollbackComposer(hwndPtr, doc, composer, vp);
                            return DispatchFailure.Rejected;
                        }
                    }
                }

                AutomationElement sendBtn = null;
                Stopwatch waitSw = Stopwatch.StartNew();
                Thread.Sleep(140);

                while (waitSw.ElapsedMilliseconds <= 540)
                {
                    if (!LiveDocumentMatchesScope(walker, composer, expectedConv) ||
                        HasLiveStopButtonNearComposer(walker, composer))
                    {
                        RollbackComposer(hwndPtr, doc, composer, vp);
                        return DispatchFailure.Stale;
                    }

                    sendBtn = FindEnabledSendButtonNearComposer(walker, composer, iw);
                    if (sendBtn != null) break;
                    Thread.Sleep(60);
                }

                if (sendBtn == null)
                {
                    RollbackComposer(hwndPtr, doc, composer, vp);
                    return DispatchFailure.Rejected;
                }

                DispatchFailure? invResult = InvokeElement(sendBtn);
                if (invResult.HasValue)
                {
                    RollbackComposer(hwndPtr, doc, composer, vp);
                    return invResult;
                }

                return null;
            }
            catch (ElementNotAvailableException)
            {
                if (modifiedComposer) RollbackComposer(hwndPtr, doc, composer, vp);
                return DispatchFailure.Stale;
            }
            catch
            {
                if (modifiedComposer) RollbackComposer(hwndPtr, doc, composer, vp);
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

                var windowIssues = new HashSet<string>(StringComparer.Ordinal);
                InterpretedWindow iw = InspectDocumentFast(doc, hwnd, windowIssues);
                if (iw == null) continue;

                write("  selection=" + (iw.View.Selection ?? "<none>") +
                      " complete=" + iw.View.Complete +
                      " composerEmpty=" + iw.View.ComposerEmpty +
                      " generating=" + iw.View.IsGenerating +
                      " humanPrompt=" + iw.View.HasHumanPrompt +
                      " rows=" + iw.View.Rows.Count +
                      " cards=" + iw.View.Cards.Count +
                      " continue=" + (iw.View.ContinuePrompt != null) +
                      (windowIssues.Count > 0 ? " issues=" + string.Join(",", windowIssues.OrderBy(x => x)) : ""));

                foreach (RowView r in iw.View.Rows)
                {
                    write("  [ROW] id=" + r.Id + " attention=" + r.Attention + " inProgress=" + r.InProgress + " actionable=" + r.Actionable + " returnable=" + r.Returnable);
                }
                foreach (CardView c in iw.View.Cards)
                {
                    string bodyPreview = string.Join(" | ", c.Id.Body.Take(4));
                    if (bodyPreview.Length > 120) bodyPreview = bodyPreview.Substring(0, 120) + "...";
                    write("  [CARD] approval=" + (c.Approval != null ? c.Approval.Label : "<none>") + " body=\"" + bodyPreview + "\"");
                }
                if (iw.View.ContinuePrompt != null)
                {
                    var dumpMcps = new List<string>();
                    if (_policy.AutoContinue.McpHandles != null) dumpMcps.AddRange(_policy.AutoContinue.McpHandles);
                    if (_policy.AutoContinue.AutoDiscoverMcps && iw.View.ActiveMcpHandles != null) dumpMcps.AddRange(iw.View.ActiveMcpHandles);
                    var previewIntent = new ContinueIntent(iw.View.ContinuePrompt, _policy.AutoContinue.Message, dumpMcps);
                    string contPreview = string.Join(" ", iw.View.ContinuePrompt.Body.Skip(Math.Max(0, iw.View.ContinuePrompt.Body.Count - 6)));
                    if (contPreview.Length > 140) contPreview = contPreview.Substring(contPreview.Length - 140);
                    write("  [CONTINUE] msg=\"" + previewIntent.DisplayText + "\" tail=\"" + contPreview + "\"");
                }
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
