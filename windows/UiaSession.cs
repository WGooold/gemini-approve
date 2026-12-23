using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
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

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out WinRect lpRect);

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);

        private readonly LabelPolicy _policy;
        private readonly int _maxDepth;
        private readonly Dictionary<int, AutomationElement> _elements = new Dictionary<int, AutomationElement>();
        private readonly Dictionary<int, InterpretedWindow> _lastWindows = new Dictionary<int, InterpretedWindow>();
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

        /// <summary>
        /// Fast, chat-length-independent UIA snapshot:
        /// Queries Edits (composer), Hyperlinks (sidebar + offscreen PrintWindow badge check),
        /// and Buttons (confirmation cards) without hitting a tree node budget.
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

            // 1. Composer state (evaluated first so unseeded route:/app rows know if a draft is being typed)
            bool composerEmpty = false;
            bool composerBlank = true;
            try
            {
                bool windowForeground = GetForegroundWindow() == new IntPtr(hwnd);
                AutomationElementCollection edits = doc.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
                AutomationElement composerEl = null;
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
                    var cur = composerEl.Current;
                    string cls = cur.ClassName ?? "";
                    string val = GetValue(composerEl);
                    composerBlank = cls.IndexOf("ql-blank", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    string.IsNullOrEmpty((val ?? "").Trim());
                    composerEmpty = composerBlank && !(windowForeground && cur.HasKeyboardFocus);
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

            // Deduplicate rows
            var uniqueScanned = scannedRows
                .Where(r => rowIdCounts.ContainsKey(r.View.Id) && rowIdCounts[r.View.Id] == 1)
                .ToList();

            // 2b. Windows Electron Gemini hides trailing status badges (<remy-goal-status-badge> / .soft-badge-dot)
            // from UIA via aria-hidden="true". Inspect background PrintWindow pixels without stealing focus.
            var badgeCandidates = uniqueScanned
                .Where(r => r.IsConversation && !r.IsActive && r.View.Actionable && !r.View.Attention &&
                            !r.Bounds.IsEmpty && !double.IsInfinity(r.Bounds.Left) &&
                            r.Bounds.Width > 0 && r.Bounds.Height > 0)
                .ToList();

            if (badgeCandidates.Count > 0)
            {
                WinRect winRect;
                if (TryCaptureWindowBitmap(new IntPtr(hwnd), out winRect))
                {
                    for (int i = 0; i < badgeCandidates.Count; i++)
                    {
                        ScannedRow sr = badgeCandidates[i];
                        if (HasTrailingAttentionBadge(_captureBitmap, winRect, sr.Bounds))
                        {
                            sr.View.Attention = true;
                        }
                    }
                }
            }

            var uniqueRows = uniqueScanned.Select(r => r.View).ToList();
            var activeRows = uniqueScanned.Where(r => r.IsActive).ToList();

            string currentSelection = null;
            if (activeRows.Count == 1)
            {
                string activeId = activeRows[0].View.Id;
                // Require URL and sidebar .is-active to agree when URL has a known route key,
                // avoiding transient torn frames mid-navigation.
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

                // Sanity-check that DWM actually rendered non-zero pixels (not screen-locked blank surface)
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

        private bool HasTrailingAttentionBadge(Bitmap bmp, WinRect winRect, System.Windows.Rect rowBounds)
        {
            if (bmp == null) return false;

            int rx = (int)Math.Round(rowBounds.Left - winRect.Left);
            int ry = (int)Math.Round(rowBounds.Top - winRect.Top);
            int rw = (int)Math.Round(rowBounds.Width);
            int rh = (int)Math.Round(rowBounds.Height);

            if (rw < 100 || rh < 18 || rh > 140) return false;
            if (rx < 0 || ry < 0 || rx + rw > bmp.Width || ry + rh > bmp.Height) return false;

            int padRight = Math.Max(4, (int)Math.Round(rh * 0.14));
            int spanW = Math.Max(28, (int)Math.Round(rh * 1.15));
            int xEnd = Math.Min(bmp.Width, rx + rw - padRight);
            int xStart = Math.Max(Math.Max(0, rx), xEnd - spanW);

            int padY = Math.Max(2, (int)Math.Round(rh * 0.08));
            int yStart = Math.Max(0, ry + padY);
            int yEnd = Math.Min(bmp.Height, ry + rh - padY);

            int patchW = xEnd - xStart;
            int patchH = yEnd - yStart;
            if (patchW < 12 || patchH < 12) return false;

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
                return false;
            }
            finally
            {
                if (bd != null)
                {
                    try { bmp.UnlockBits(bd); }
                    catch { }
                }
            }

            // Sample 5 points along the top interior strip of the row (localY = 0) to determine median row background
            int[] rs = new int[5];
            int[] gs = new int[5];
            int[] bs = new int[5];
            for (int s = 0; s < 5; s++)
            {
                int sx = Math.Min(patchW - 1, Math.Max(0, ((s + 1) * patchW) / 6));
                int off = sx * 4;
                bs[s] = _patchBuffer[off];
                gs[s] = _patchBuffer[off + 1];
                rs[s] = _patchBuffer[off + 2];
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

            for (int y = scanY0; y <= scanY1; y++)
            {
                int rowOff = y * stride;
                for (int x = 0; x < patchW; x++)
                {
                    int off = rowOff + x * 4;
                    int b = _patchBuffer[off];
                    int g = _patchBuffer[off + 1];
                    int r = _patchBuffer[off + 2];

                    int diff = Math.Abs(r - bgR) + Math.Abs(g - bgG) + Math.Abs(b - bgB);
                    if (diff < 55) continue;

                    int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
                    int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
                    if ((maxC - minC) >= 65)
                    {
                        accentPixels++;
                    }
                }
            }

            // Scale minimum badge pixel area with DPI row height:
            // rh=32 (100%) -> 15 px; rh=40 (125%) -> 24 px; rh=48 (150%) -> 35 px (actual 12x12 dot = 120 px)
            int minAccentPixels = Math.Max(10, (int)Math.Round(rh * rh * 0.015));
            return accentPixels >= minAccentPixels;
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
                      " rows=" + iw.View.Rows.Count +
                      " cards=" + iw.View.Cards.Count +
                      (ReadIssues.Count > 0 ? " issues=" + string.Join(",", ReadIssues.OrderBy(x => x)) : ""));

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
            if (_captureBitmap != null)
            {
                try { _captureBitmap.Dispose(); }
                catch { }
                _captureBitmap = null;
            }
        }
    }
}
