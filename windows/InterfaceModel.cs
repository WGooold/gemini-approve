using System;
using System.Collections.Generic;
using System.Linq;

namespace GeminiApprove
{
    public sealed class LabelPolicy
    {
        public List<string> Allow = new List<string>
        {
            "允许", "允许一次", "在此对话中允许", "允许在此对话中使用", "始终允许",
            "Allow", "Allow once", "Allow for this chat", "Always allow"
        };

        public List<string> Deny = new List<string>
        {
            "拒绝", "不允许", "取消", "删除", "移除", "卸载", "重置",
            "Deny", "Don't allow", "Cancel", "Delete", "Remove", "Reset", "Uninstall"
        };

        public List<string> Prefer = new List<string>
        {
            "在此对话中允许", "允许在此对话中使用", "Allow for this chat",
            "始终允许", "Always allow",
            "允许一次", "Allow once",
            "允许", "Allow"
        };

        public List<string> Reject = new List<string>
        {
            "拒绝", "不允许", "Deny", "Don't allow"
        };

        public List<string> Attention = new List<string>
        {
            "需要注意", "Needs attention"
        };

        private static readonly string[] ShortcutSuffixes = new[]
        {
            "，键盘快捷键", ", keyboard shortcut", "（键盘快捷键", " (keyboard shortcut"
        };

        public static string NormalizeLabel(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            string s = value;
            foreach (string suffix in ShortcutSuffixes)
            {
                int idx = s.IndexOf(suffix, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0) s = s.Substring(0, idx);
            }
            return s.Replace('\u2019', '\'')
                    .Replace('\u00a0', ' ')
                    .Trim();
        }

        public string ApprovalLabel(string rawName, IEnumerable<string> extraTexts)
        {
            string label = NormalizeLabel(rawName);
            if (string.IsNullOrEmpty(label)) return null;
            if (!Allow.Contains(label)) return null;

            if (ContainsDeny(label)) return null;
            if (extraTexts != null)
            {
                foreach (string t in extraTexts)
                {
                    string norm = NormalizeLabel(t);
                    if (!string.IsNullOrEmpty(norm) && ContainsDeny(norm)) return null;
                }
            }
            return label;
        }

        public bool IsRejectLabel(string rawName)
        {
            string label = NormalizeLabel(rawName);
            return !string.IsNullOrEmpty(label) && Reject.Contains(label);
        }

        private bool ContainsDeny(string text)
        {
            foreach (string d in Deny)
            {
                if (!string.IsNullOrEmpty(d) &&
                    text.IndexOf(d, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        public bool NeedsAttention(IEnumerable<string> texts)
        {
            if (texts == null) return false;
            foreach (string raw in texts)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                string s = raw.Trim();
                foreach (string marker in Attention)
                {
                    if (string.IsNullOrEmpty(marker)) continue;
                    // Exact match on a standalone badge text node
                    if (string.Equals(s, marker, StringComparison.Ordinal)) return true;
                    // Delimited state field appended after quoted title or separator
                    string[] parts = s.Split(new[] { '\n', '\r', ',', '，', '。', '·', '|' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 1)
                    {
                        for (int i = 1; i < parts.Length; i++)
                        {
                            if (string.Equals(parts[i].Trim(), marker, StringComparison.Ordinal))
                                return true;
                        }
                    }
                }
            }
            return false;
        }
    }

    public sealed class Scope : IEquatable<Scope>
    {
        public int Window { get; private set; }
        public string Conversation { get; private set; }

        public Scope(int window, string conversation)
        {
            Window = window;
            Conversation = conversation ?? "";
        }

        public bool Equals(Scope other)
        {
            if (ReferenceEquals(other, null)) return false;
            return Window == other.Window && string.Equals(Conversation, other.Conversation, StringComparison.Ordinal);
        }

        public override bool Equals(object obj) { return Equals(obj as Scope); }

        public override int GetHashCode()
        {
            unchecked { return (Window * 397) ^ Conversation.GetHashCode(); }
        }

        public static bool operator ==(Scope a, Scope b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (ReferenceEquals(a, null) || ReferenceEquals(b, null)) return false;
            return a.Equals(b);
        }

        public static bool operator !=(Scope a, Scope b) { return !(a == b); }
    }

    public sealed class CardID : IEquatable<CardID>
    {
        public Scope Scope { get; private set; }
        public List<string> Body { get; private set; }
        private readonly string _joined;

        public CardID(Scope scope, List<string> body)
        {
            Scope = scope;
            Body = body ?? new List<string>();
            _joined = string.Join("\u001f", Body);
        }

        public bool Equals(CardID other)
        {
            if (ReferenceEquals(other, null)) return false;
            return Scope == other.Scope && string.Equals(_joined, other._joined, StringComparison.Ordinal);
        }

        public override bool Equals(object obj) { return Equals(obj as CardID); }

        public override int GetHashCode()
        {
            unchecked { return (Scope.GetHashCode() * 397) ^ _joined.GetHashCode(); }
        }

        public static bool operator ==(CardID a, CardID b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (ReferenceEquals(a, null) || ReferenceEquals(b, null)) return false;
            return a.Equals(b);
        }

        public static bool operator !=(CardID a, CardID b) { return !(a == b); }
    }

    public sealed class Approval : IEquatable<Approval>
    {
        public CardID Card { get; private set; }
        public string Label { get; private set; }

        public Approval(CardID card, string label)
        {
            Card = card;
            Label = label ?? "";
        }

        public bool Equals(Approval other)
        {
            if (ReferenceEquals(other, null)) return false;
            return Card == other.Card && string.Equals(Label, other.Label, StringComparison.Ordinal);
        }

        public override bool Equals(object obj) { return Equals(obj as Approval); }

        public override int GetHashCode()
        {
            unchecked { return (Card.GetHashCode() * 397) ^ Label.GetHashCode(); }
        }

        public static bool operator ==(Approval a, Approval b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (ReferenceEquals(a, null) || ReferenceEquals(b, null)) return false;
            return a.Equals(b);
        }

        public static bool operator !=(Approval a, Approval b) { return !(a == b); }
    }

    public sealed class CardView
    {
        public CardID Id { get; set; }
        public Approval Approval { get; set; }
        public int? Presentation { get; set; }
    }

    public sealed class RowView
    {
        public string Id { get; set; }
        public bool Attention { get; set; }
        public bool Actionable { get; set; }
    }

    public sealed class WindowView
    {
        public int Id { get; set; }
        public string Selection { get; set; }
        public bool Complete { get; set; }
        public bool ComposerEmpty { get; set; }
        public List<RowView> Rows { get; set; }
        public List<CardView> Cards { get; set; }

        public Scope Scope
        {
            get { return string.IsNullOrEmpty(Selection) ? null : new Scope(Id, Selection); }
        }

        public RowView Row(string id)
        {
            if (Rows == null) return null;
            return Rows.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        }
    }

    public sealed class Snapshot
    {
        // null means no authoritative window inventory; empty list means process has no windows.
        public List<WindowView> Windows { get; set; }

        public WindowView Window(int id)
        {
            if (Windows == null) return null;
            return Windows.FirstOrDefault(w => w.Id == id);
        }

        public bool Lost(Scope scope)
        {
            if (Windows == null || scope == null) return false;
            WindowView w = Window(scope.Window);
            if (w == null) return true;
            if (string.IsNullOrEmpty(w.Selection)) return false;
            return !string.Equals(w.Selection, scope.Conversation, StringComparison.Ordinal);
        }
    }

    public sealed class InterfaceNode
    {
        public int Key;
        public string ControlType = "";
        public string AutomationId = "";
        public string ClassName = "";
        public string Name = "";
        public string Value = null;
        public bool Selected = false;
        public bool Actionable = false;
        public bool Focused = false;
        public List<InterfaceNode> Children = new List<InterfaceNode>();
    }

    public sealed class ApprovalBinding
    {
        public int ButtonKey;
        public int RejectKey;
        public int BodyKey;
    }

    public sealed class InterpretedWindow
    {
        public WindowView View;
        public Dictionary<string, int> RowKeys = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<CardID, ApprovalBinding> ApprovalKeys = new Dictionary<CardID, ApprovalBinding>();
    }

    public static class InterfaceModel
    {
        public const string GeminiOriginPrefix = "https://gemini.google.com/";
        public const string ConversationUrlPrefix = "https://gemini.google.com/app/";

        private static readonly HashSet<string> TopLevelSidebarRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "/app", "/agent", "/library", "/scheduled", "/customize", "/gems/view"
        };

        private static readonly HashSet<string> ContainerTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "Group", "Custom", "Pane", "ListItem", "DataItem", "Region", "Document"
        };

        private static readonly HashSet<string> TextTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "Text", "Header", "Edit"
        };

        private sealed class ControlCandidate
        {
            public int Key;
            public string Label;
            public bool IsReject;
            public bool Actionable;
            public List<int> Ancestors = new List<int>();
        }

        private sealed class RowCandidate
        {
            public RowView Row;
            public int Key;
            public bool IsSelected;
        }

        public static string ExtractConversationId(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            if (!url.StartsWith(ConversationUrlPrefix, StringComparison.OrdinalIgnoreCase)) return null;
            string rest = url.Substring(ConversationUrlPrefix.Length);
            int q = rest.IndexOfAny(new[] { '?', '#', '/' });
            if (q >= 0) rest = rest.Substring(0, q);
            rest = rest.Trim();
            return string.IsNullOrEmpty(rest) ? null : rest;
        }

        public static string ExtractRouteKey(string url, out bool isConversation)
        {
            isConversation = false;
            string convId = ExtractConversationId(url);
            if (convId != null)
            {
                isConversation = true;
                return convId;
            }
            if (string.IsNullOrEmpty(url)) return null;
            if (!url.StartsWith(GeminiOriginPrefix, StringComparison.OrdinalIgnoreCase)) return null;
            string path = url.Substring(GeminiOriginPrefix.Length - 1);
            int q = path.IndexOfAny(new[] { '?', '#' });
            if (q >= 0) path = path.Substring(0, q);
            if (path.Length > 1 && path.EndsWith("/", StringComparison.Ordinal))
                path = path.Substring(0, path.Length - 1);
            path = path.Trim();
            if (TopLevelSidebarRoutes.Contains(path))
            {
                return "route:" + path.ToLowerInvariant();
            }
            return null;
        }

        private static bool IsSidebarNode(InterfaceNode node)
        {
            if (node == null) return false;
            string cls = node.ClassName ?? "";
            if (cls.IndexOf("side-nav", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("sidenav", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("mat-drawer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("conversations-container", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return false;
        }

        private static bool IsNavigationAncestry(List<InterfaceNode> ancestry)
        {
            for (int i = 0; i < ancestry.Count; i++)
            {
                if (IsSidebarNode(ancestry[i])) return true;
                if (string.Equals(ancestry[i].ControlType, "Navigation", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        public static InterpretedWindow Interpret(InterfaceNode root, int windowId, bool complete, LabelPolicy policy)
        {
            var nodes = new Dictionary<int, InterfaceNode>();
            var rows = new List<RowCandidate>();
            var controls = new List<ControlCandidate>();
            var composers = new List<InterfaceNode>();

            Action<InterfaceNode, List<InterfaceNode>> inspect = null;
            inspect = (node, ancestry) =>
            {
                nodes[node.Key] = node;

                // 1. Sidebar conversation links: Hyperlink with https://gemini.google.com/app/<id>
                if (string.Equals(node.ControlType, "Hyperlink", StringComparison.Ordinal))
                {
                    string convId = ExtractConversationId(node.Value);
                    if (convId != null)
                    {
                        string cls = node.ClassName ?? "";
                        bool isActive = node.Selected ||
                                        cls.IndexOf("is-active", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        cls.IndexOf("mdc-list-item--activated", StringComparison.OrdinalIgnoreCase) >= 0;

                        var badgeTexts = new List<string>();
                        if (!string.IsNullOrEmpty(node.Name)) badgeTexts.Add(node.Name);
                        CollectShortTexts(node, badgeTexts, 3);
                        // Also check immediate parent container for sibling attention badge text
                        if (ancestry.Count > 0)
                        {
                            InterfaceNode parent = ancestry[ancestry.Count - 1];
                            foreach (InterfaceNode sib in parent.Children)
                            {
                                if (sib.Key == node.Key) continue;
                                if (string.Equals(sib.ControlType, "Text", StringComparison.Ordinal) && !string.IsNullOrEmpty(sib.Name))
                                    badgeTexts.Add(sib.Name);
                            }
                        }

                        rows.Add(new RowCandidate
                        {
                            Row = new RowView
                            {
                                Id = convId,
                                Attention = policy.NeedsAttention(badgeTexts),
                                Actionable = node.Actionable
                            },
                            Key = node.Key,
                            IsSelected = isActive
                        });
                        return;
                    }
                }

                // 2. Composer edit box
                if (string.Equals(node.ControlType, "Edit", StringComparison.Ordinal))
                {
                    string cls = node.ClassName ?? "";
                    if (cls.IndexOf("ql-editor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        cls.IndexOf("textarea", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        composers.Add(node);
                    }
                }

                // 3. Approval / Reject buttons inside the chat transcript (not sidebar, not window caption)
                if (string.Equals(node.ControlType, "Button", StringComparison.Ordinal) &&
                    !string.Equals(node.ClassName, "WinCaptionButton", StringComparison.Ordinal) &&
                    !IsNavigationAncestry(ancestry))
                {
                    string label = LabelPolicy.NormalizeLabel(node.Name);
                    bool isReject = policy.IsRejectLabel(label);
                    bool isAllow = !isReject && policy.Allow.Contains(label);
                    if (isReject || isAllow)
                    {
                        var containers = new List<int>();
                        for (int i = ancestry.Count - 1; i >= 0 && containers.Count < 8; i--)
                        {
                            InterfaceNode anc = ancestry[i];
                            if (string.Equals(anc.ControlType, "Document", StringComparison.Ordinal) ||
                                string.Equals(anc.ControlType, "Window", StringComparison.Ordinal))
                            {
                                break;
                            }
                            if (ContainerTypes.Contains(anc.ControlType))
                            {
                                containers.Add(anc.Key);
                            }
                        }

                        bool actionable = !isReject && node.Actionable &&
                                          policy.ApprovalLabel(node.Name, null) != null;

                        controls.Add(new ControlCandidate
                        {
                            Key = node.Key,
                            Label = label,
                            IsReject = isReject,
                            Actionable = actionable,
                            Ancestors = containers
                        });
                    }
                }

                ancestry.Add(node);
                for (int i = 0; i < node.Children.Count; i++)
                {
                    inspect(node.Children[i], ancestry);
                }
                ancestry.RemoveAt(ancestry.Count - 1);
            };

            inspect(root, new List<InterfaceNode>());

            // Deduplicate sidebar rows by ID
            var rowCounts = rows.GroupBy(r => r.Row.Id, StringComparer.Ordinal)
                                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var uniqueRows = rows.Where(r => rowCounts[r.Row.Id] == 1).ToList();
            var selectedRows = uniqueRows.Where(r => r.IsSelected).ToList();

            string currentSelection = null;
            if (selectedRows.Count == 1)
            {
                currentSelection = selectedRows[0].Row.Id;
            }
            else if (!string.IsNullOrEmpty(root.Name))
            {
                // Fallback: if sidebar is collapsed (no sidebar rows), use Document title as synthetic scope
                // so inline cards in the currently visible conversation can still be approved safely!
                if (uniqueRows.Count == 0)
                {
                    currentSelection = "doc:" + root.Name.Trim();
                }
            }

            InterfaceNode composer = composers.Count == 1 ? composers[0] : null;
            bool composerEmpty = false;
            if (composer != null && !composer.Focused)
            {
                string cls = composer.ClassName ?? "";
                composerEmpty = cls.IndexOf("ql-blank", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                string.IsNullOrEmpty(composer.Value);
            }

            var cards = new List<CardView>();
            var bindings = new Dictionary<CardID, ApprovalBinding>();
            bool uncertainControls = false;

            if (!string.IsNullOrEmpty(currentSelection))
            {
                var scope = new Scope(windowId, currentSelection);
                var grouped = new Dictionary<int, List<ControlCandidate>>();
                foreach (ControlCandidate c in controls)
                {
                    foreach (int ancKey in c.Ancestors)
                    {
                        List<ControlCandidate> list;
                        if (!grouped.TryGetValue(ancKey, out list))
                        {
                            list = new List<ControlCandidate>();
                            grouped[ancKey] = list;
                        }
                        list.Add(c);
                    }
                }

                var claimed = new HashSet<int>();
                var bodyCache = new Dictionary<int, List<string>>();
                Func<int, List<string>> getBody = key =>
                {
                    List<string> cached;
                    if (bodyCache.TryGetValue(key, out cached)) return cached;
                    InterfaceNode n;
                    List<string> semantic = nodes.TryGetValue(key, out n) ? CardBody(n, policy) : new List<string>();
                    bodyCache[key] = semantic;
                    return semantic;
                };

                Action<ControlCandidate, int, List<ControlCandidate>, bool> record = (c, containerKey, cluster, paired) =>
                {
                    var clusterKeys = new HashSet<int>(cluster.Select(x => x.Key));
                    bool recorded = false;
                    int start = c.Ancestors.IndexOf(containerKey);
                    if (start >= 0)
                    {
                        for (int i = start; i < c.Ancestors.Count; i++)
                        {
                            int ancKey = c.Ancestors[i];
                            List<ControlCandidate> ancControls;
                            if (grouped.TryGetValue(ancKey, out ancControls))
                            {
                                if (!ancControls.All(x => clusterKeys.Contains(x.Key))) break;
                            }
                            List<string> text = getBody(ancKey);
                            if (text.Count == 0) continue;

                            var cardId = new CardID(scope, text);
                            var choices = cluster.Where(x => x.Actionable).ToList();
                            ControlCandidate preferred = null;
                            foreach (string pref in policy.Prefer.Concat(policy.Allow))
                            {
                                preferred = choices.FirstOrDefault(x => string.Equals(x.Label, pref, StringComparison.Ordinal));
                                if (preferred != null) break;
                            }
                            bool unambiguous = choices.Select(x => x.Label).Distinct(StringComparer.Ordinal).Count() == choices.Count;
                            ControlCandidate chosen = (paired && unambiguous) ? preferred : null;
                            Approval approval = chosen != null ? new Approval(cardId, chosen.Label) : null;

                            cards.Add(new CardView { Id = cardId, Approval = approval, Presentation = ancKey });
                            if (chosen != null)
                            {
                                ControlCandidate rej = cluster.FirstOrDefault(x => x.IsReject);
                                if (rej != null)
                                {
                                    bindings[cardId] = new ApprovalBinding
                                    {
                                        ButtonKey = chosen.Key,
                                        RejectKey = rej.Key,
                                        BodyKey = ancKey
                                    };
                                }
                            }
                            recorded = true;
                            break;
                        }
                    }
                    if (!recorded) uncertainControls = true;
                };

                // Deepest/smallest control clusters first
                var possible = grouped.Keys
                    .OrderBy(k => grouped[k].Count)
                    .ThenByDescending(k => k)
                    .ToList();

                foreach (int key in possible)
                {
                    List<ControlCandidate> cluster = grouped[key];
                    ControlCandidate allow = cluster.FirstOrDefault(x => !x.IsReject);
                    bool hasReject = cluster.Any(x => x.IsReject);
                    if (allow == null || !hasReject) continue;
                    if (cluster.Any(x => claimed.Contains(x.Key))) continue;

                    foreach (ControlCandidate x in cluster) claimed.Add(x.Key);
                    record(allow, key, cluster, true);
                }

                // Track unpaired controls for presence, never approve them
                foreach (ControlCandidate c in controls)
                {
                    if (claimed.Contains(c.Key)) continue;
                    if (c.Ancestors.Count > 0) record(c, c.Ancestors[0], new List<ControlCandidate> { c }, false);
                    else uncertainControls = true;
                }
            }

            var result = new InterpretedWindow
            {
                View = new WindowView
                {
                    Id = windowId,
                    Selection = currentSelection,
                    Complete = complete && !uncertainControls,
                    ComposerEmpty = composerEmpty,
                    Rows = uniqueRows.Select(r => r.Row).ToList(),
                    Cards = cards
                }
            };
            foreach (RowCandidate r in uniqueRows) result.RowKeys[r.Row.Id] = r.Key;
            result.ApprovalKeys = bindings;
            return result;
        }

        private static void CollectShortTexts(InterfaceNode node, List<string> target, int maxDepth)
        {
            if (maxDepth <= 0 || node == null) return;
            foreach (InterfaceNode child in node.Children)
            {
                if (!string.IsNullOrEmpty(child.Name) && child.Name.Length <= 80)
                    target.Add(child.Name);
                CollectShortTexts(child, target, maxDepth - 1);
            }
        }

        public static List<string> CardBody(InterfaceNode root, LabelPolicy policy)
        {
            var parts = new List<string>();
            int size = 0;
            bool truncated = false;

            Action<InterfaceNode, int> gather = null;
            gather = (node, depth) =>
            {
                if (size > 32768 || truncated) return;
                if (IsSidebarNode(node)) return;
                if (string.Equals(node.ControlType, "Button", StringComparison.Ordinal))
                {
                    string lbl = LabelPolicy.NormalizeLabel(node.Name);
                    if (policy.Allow.Contains(lbl) || policy.Reject.Contains(lbl)) return;
                }
                if (depth > 10)
                {
                    truncated = true;
                    return;
                }
                if (TextTypes.Contains(node.ControlType))
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    string[] rawTexts = new[] { node.Name, node.Value };
                    foreach (string raw in rawTexts)
                    {
                        if (string.IsNullOrEmpty(raw)) continue;
                        string trimmed = raw.Trim();
                        if (trimmed.Length > 0 && seen.Add(trimmed))
                        {
                            parts.Add(trimmed);
                            size += trimmed.Length * 2;
                        }
                    }
                }
                for (int i = 0; i < node.Children.Count; i++)
                {
                    gather(node.Children[i], depth + 1);
                }
            };

            gather(root, 0);
            return (size <= 32768 && !truncated) ? parts : new List<string>();
        }
    }
}
