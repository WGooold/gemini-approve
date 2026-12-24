using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace GeminiApprove
{
    public sealed class AutoContinuePolicy
    {
        public bool Enabled = false;
        public string Message = "继续";

        public List<string> McpHandles = new List<string>
        {
            "Orbis MCC",
            "Orbis WIN 9RVK58I9KJU",
            "Orbis Workstation"
        };

        public bool AutoDiscoverMcps = true;

        public List<string> MatchPhrases = new List<string>
        {
            "步骤上限", "步数上限", "步骤限制", "步数限制",
            "单轮步骤", "单轮步数", "单轮工具步数", "单轮工具调用步数",
            "工具调用步数上限", "调用步数上限", "单步上限",
            "操作次数上限", "调用次数上限", "轮次上限",
            "步骤过多", "步数过多",
            "步数即将触顶", "步骤即将触顶", "步数触顶", "步骤触顶",
            "步数已达", "步骤已达", "达到最大步数", "达到最大步骤",
            "回复“继续”", "回复「继续」", "回复 \"继续\"", "回复'继续'", "回复继续",
            "回一句“继续”", "回一句「继续」", "回一句 \"继续\"", "回一句'继续'", "回一句继续",
            "发送“继续”", "发送「继续」", "发送 \"继续\"", "发送'继续'", "发送继续",
            "输入“继续”", "输入「继续」", "输入 \"继续\"", "输入'继续'", "输入继续",
            "step limit", "maximum number of steps", "max steps", "too many steps",
            "turn limit", "iteration limit",
            "reply \"continue\"", "reply 'continue'",
            "say \"continue\"", "say 'continue'",
            "type \"continue\"", "type 'continue'",
            "send \"continue\"", "send 'continue'"
        };

        public List<string> SendButtonLabels = new List<string>
        {
            "发送", "发送消息", "提交", "Send", "Send message", "Submit"
        };

        public List<string> StopButtonLabels = new List<string>
        {
            "停止回答", "停止生成", "Stop response", "Stop generating", "Stop"
        };

        private static readonly Regex ExplicitReplyContinueRegex = new Regex(
            @"(?:请|直接|只需)(?:再)?(?:回复|回一句|发送|输入)(?:一句)?[\s\""'“”「」『』`*]*继续(?:即可|就行|以继续|[""'”」』`*\s，,。！!：:]|$)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex ExplicitReplyContinueEnRegex = new Regex(
            @"\b(?:please\s+)(?:reply|say|type|send)(?:\s+with)?[\s\""'`*]+continue\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex NonReplyQuotedLiteralRegex = new Regex(
            @"(?<!(?:回复|回一句|发送|输入|reply\s*|say\s*|type\s*|send\s*)[\s一句]*)(?:\""[^\""\r\n]{1,80}\""|“[^”\r\n]{1,80}”|「[^」\r\n]{1,80}」|『[^』\r\n]{1,80}』|`[^`\r\n]{1,80}`)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex MetaFeatureMentionRegex = new Regex(
            @"(?:(?:没发现|未发现|没有|并未|不会|是否|有没有|如果|若|当|防|避免)[^，。！？\r\n]{0,14}(?:步数|步骤|单轮|轮次|工具调用|调用)(?:上限|限制|触顶|过多))|(?:(?:步数|步骤|单轮|轮次|工具调用|调用)(?:上限|限制|触顶)(?:监测|检测|自动|功能|逻辑|规则|配置|词表|匹配|移植|代码|问题|提示|检查|判定|触发|误触|样本|耗时|阈值|时))|(?:(?:已|曾|不会|并未|不要|不用|无需|避免|防止|误|自动)(?:误|自动|重复)?(?:回复|回一句|发送|输入)(?:一句)?[\s\""'“”「」『』`*]*继续[\s\""'“”「」『』`*]*)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex HumanPrerequisiteContinueRegex = new Regex(
            @"(?:(?:然后|之后|完成后|开启后|打开后|勾选后|挂载后|授权后|配置后|重启后|连接后|登录后|修改后|设置后|安装后|启用后|添加后|刷新后)|(?:(?:打开|开启|勾选|挂载|启用|配置|设置|授权|连接|重启|安装|刷新)[^。！？\r\n]{0,36}?后)|\b(?:then|afterwards)\b|\bafter\s+[A-Za-z0-9_\-\s]{1,32}?\b)[\s，,]*?(?:请|直接|只需|再)*(?:回复|回一句|发送|输入|\breply\b|\bsay\b|\btype\b|\bsend\b)(?:[\s一句with]*?)[\s\""'“”「」『』`*]*?(?:@[A-Za-z0-9_\-\.:·•\u4e00-\u9fff ]{1,48}?[\s\""'“”「」『』`*]+)?(?:继续|\bcontinue\b)[\s\""'“”「」『』`*]*",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex MentionReplyContinueRegex = new Regex(
            @"(?:请|直接|只需|再)*(?:回复|回一句|发送|输入|\breply\b|\bsay\b|\btype\b|\bsend\b)(?:[\s一句with]*?)[\s\""'“”「」『』`*]*@[A-Za-z0-9_\-\.:·•\u4e00-\u9fff ]{1,48}?[\s\""'“”「」『』`*]+(?:继续|\bcontinue\b)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex BuiltinNonMcpMentionRegex = new Regex(
            @"^(?:google(?:\s*(?:workspace|flights|hotels|maps|drive|docs|sheets|slides|keep|tasks|calendar|photos|云端硬盘|文档|表格|幻灯片|日历|地图))?|youtube(?:\s*music)?|gmail|workspace|upload(?:\s*(?:files?|images?|&\s*tools))?|上传(?:文件|图片|和工具|文件和工具)?|task\s*mode|任务模式|对话模式|agent(?:\s*new)?|deep\s*research|深度研究|canvas|gems?|saved\s*info|monochrome|goldenhour|motionblur|bluehour|nighttime|mcp|mcps|handle|server|host|主机名|扩展|工具)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex McpNormalizeSeparatorRegex = new Regex(
            @"[\s·•\-_:]+",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex McpLikelyCustomNameRegex = new Regex(
            @"^(?:orbis\s+[A-Za-z0-9_\- ]{2,40}|[A-Za-z0-9_\-\u4e00-\u9fff ]{2,36}\s+mcp)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex LimitReasonRegex = new Regex(
            @"(?:(?:步数|步骤|单轮|轮次|工具调用|调用次数|操作次数|输出|篇幅|字数|长度)(?:已达|达到|即将|触顶|上限|限制|过多|超限))|(?:达到最大(?:步数|步骤|轮次|调用))|\b(?:step|turn|iteration|tool[\s\-]*call|output|length|token)\s+limit\b|\b(?:maximum\s+number\s+of\s+steps|max\s+steps|too\s+many\s+steps)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex ContinuationCueRegex = new Regex(
            @"(?:继续|接着|下一轮|\bcontinue\b|\bresume\b|\bnext\s+turn\b)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex ExplicitReplyPhraseKeywordRegex = new Regex(
            @"^(?:回复|回一句|发送|输入|reply\b|say\b|type\b|send\b)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        public static string NormalizeTextForMatch(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            return raw
                .Replace('\u2018', '\'')
                .Replace('\u2019', '\'')
                .Replace('\u00a0', ' ');
        }

        private static bool IsCjkOrQuote(char c)
        {
            if (c >= '\u4e00' && c <= '\u9fff') return true;
            return c == '“' || c == '”' || c == '「' || c == '」' || c == '『' || c == '』' || c == '"' || c == '\'';
        }

        private static string CollapseCjkInlineBreaks(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    int j = i + 1;
                    while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
                    char prev = sb.Length > 0 ? sb[sb.Length - 1] : '\0';
                    char next = j < text.Length ? text[j] : '\0';
                    if (IsCjkOrQuote(prev) && IsCjkOrQuote(next))
                    {
                    }
                    else if (sb.Length > 0 && prev != ' ')
                    {
                        sb.Append(' ');
                    }
                    i = j;
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }
            return sb.ToString();
        }

        private static string TailSlice(string s, int maxChars)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxChars) return s ?? "";
            return s.Substring(s.Length - maxChars);
        }

        public bool HasConfiguredMcpHandles
        {
            get { return McpHandles != null && McpHandles.Count > 0; }
        }

        public static string CleanMcpHandle(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = raw.Replace("\uFEFF", "").Replace('\u00a0', ' ').Trim();
            while (s.StartsWith("@", StringComparison.Ordinal)) s = s.Substring(1).TrimStart();
            if (s.Length == 0 || s.IndexOf('\r') >= 0 || s.IndexOf('\n') >= 0) return "";
            s = Regex.Replace(s, @"\s+", " ").Trim();
            if (s.Length < 2 || s.Length > 96) return "";
            return s;
        }

        public static string NormalizeMcpKey(string raw)
        {
            string clean = CleanMcpHandle(raw);
            if (string.IsNullOrEmpty(clean)) return "";
            return McpNormalizeSeparatorRegex.Replace(clean, " ").Trim().ToLowerInvariant();
        }

        public static bool IsBuiltinNonMcpMention(string raw)
        {
            string clean = CleanMcpHandle(raw);
            if (string.IsNullOrEmpty(clean)) return true;
            string norm = NormalizeMcpKey(clean);
            return string.IsNullOrEmpty(norm) ||
                   BuiltinNonMcpMentionRegex.IsMatch(clean) ||
                   BuiltinNonMcpMentionRegex.IsMatch(norm);
        }

        public static string FirstFilterToken(string rawHandle)
        {
            string clean = CleanMcpHandle(rawHandle);
            if (string.IsNullOrEmpty(clean)) return "";
            int splitIdx = clean.IndexOfAny(new[] { ' ', '-', '_', ':', '·', '•', '.' });
            string token = splitIdx > 0 ? clean.Substring(0, splitIdx).Trim() : clean;
            return string.IsNullOrEmpty(token) ? clean : token;
        }

        public static string ExtractMentionOptionTitle(string rawMenuItemName)
        {
            if (string.IsNullOrEmpty(rawMenuItemName)) return "";
            string[] lines = rawMenuItemName.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            string firstLine = "";
            for (int i = 0; i < lines.Length; i++)
            {
                string candidate = lines[i].Replace("\uFEFF", "").Trim();
                if (candidate.Length > 0)
                {
                    firstLine = candidate;
                    break;
                }
            }
            if (string.IsNullOrEmpty(firstLine)) return "";
            int commaIdx = firstLine.IndexOfAny(new[] { ',', '，' });
            string head = commaIdx > 0 ? firstLine.Substring(0, commaIdx) : firstLine;
            return CleanMcpHandle(head);
        }

        public static int FindMatchingMcpOptionIndex(IList<string> optionNames, string targetHandle)
        {
            if (optionNames == null || optionNames.Count == 0) return -1;
            string targetKey = NormalizeMcpKey(targetHandle);
            if (string.IsNullOrEmpty(targetKey)) return -1;

            for (int i = 0; i < optionNames.Count; i++)
            {
                string title = ExtractMentionOptionTitle(optionNames[i]);
                if (string.IsNullOrEmpty(title) || IsBuiltinNonMcpMention(title)) continue;
                if (string.Equals(NormalizeMcpKey(title), targetKey, StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }

        private static bool IsMentionRightBoundaryChar(char c)
        {
            if (char.IsWhiteSpace(c)) return true;
            if (c >= '\u4e00' && c <= '\u9fff') return true;
            return c == ',' || c == '，' || c == '.' || c == '。' || c == '!' || c == '！' ||
                   c == '?' || c == '？' || c == ':' || c == '：' || c == ';' || c == '；' ||
                   c == ')' || c == '）' || c == ']' || c == '】' || c == '”' || c == '"' ||
                   c == '」' || c == '』' || c == '…';
        }

        public static List<string> FilterVerifiedUserQueryMcpChips(IList<string> rawChipCandidates, IList<string> screenReaderLabels)
        {
            var verified = new List<string>();
            if (rawChipCandidates == null || rawChipCandidates.Count == 0 ||
                screenReaderLabels == null || screenReaderLabels.Count == 0)
            {
                return verified;
            }

            var normalizedSr = new List<string>();
            var claimedAtOffsets = new List<HashSet<int>>();
            for (int i = 0; i < screenReaderLabels.Count; i++)
            {
                string sr = Regex.Replace(NormalizeTextForMatch(screenReaderLabels[i] ?? ""), @"\s+", " ");
                normalizedSr.Add(sr);
                claimedAtOffsets.Add(new HashSet<int>());
            }

            // Evaluate longest chip candidates first so "@Orbis MCC" claims its '@' offset before a shorter prose token "Orbis".
            var indexed = new List<Tuple<int, string, string>>();
            for (int i = 0; i < rawChipCandidates.Count; i++)
            {
                string raw = rawChipCandidates[i];
                if (string.IsNullOrEmpty(raw)) continue;
                string trimmedRaw = raw.Replace("\uFEFF", "").Trim();
                if (trimmedRaw.Length < 2 || trimmedRaw.Length > 80 || trimmedRaw.StartsWith("@", StringComparison.Ordinal))
                    continue;
                string clean = CleanMcpHandle(trimmedRaw);
                if (string.IsNullOrEmpty(clean) || IsBuiltinNonMcpMention(clean))
                    continue;
                indexed.Add(Tuple.Create(i, trimmedRaw, clean));
            }

            var byLengthDesc = indexed
                .OrderByDescending(t => t.Item3.Length)
                .ThenBy(t => t.Item1)
                .ToList();

            var acceptedIndices = new HashSet<int>();
            for (int c = 0; c < byLengthDesc.Count; c++)
            {
                int origIdx = byLengthDesc[c].Item1;
                string clean = byLengthDesc[c].Item3;
                string needle = "@" + clean;
                bool matched = false;

                for (int sIdx = 0; sIdx < normalizedSr.Count && !matched; sIdx++)
                {
                    string sr = normalizedSr[sIdx];
                    if (string.IsNullOrEmpty(sr)) continue;
                    int pos = sr.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
                    while (pos >= 0)
                    {
                        bool leftOk = pos == 0 || char.IsWhiteSpace(sr[pos - 1]) ||
                                      sr[pos - 1] == '“' || sr[pos - 1] == '"' ||
                                      sr[pos - 1] == '「' || sr[pos - 1] == '(' ||
                                      sr[pos - 1] == '（';
                        int endPos = pos + needle.Length;
                        bool rightOk = endPos == sr.Length || IsMentionRightBoundaryChar(sr[endPos]);
                        if (leftOk && rightOk && !claimedAtOffsets[sIdx].Contains(pos))
                        {
                            claimedAtOffsets[sIdx].Add(pos);
                            matched = true;
                            break;
                        }
                        pos = sr.IndexOf(needle, pos + 1, StringComparison.OrdinalIgnoreCase);
                    }

                    if (!matched)
                    {
                        string srTrim = sr.TrimEnd();
                        if ((srTrim.EndsWith("…", StringComparison.Ordinal) || srTrim.EndsWith("...", StringComparison.Ordinal)) &&
                            clean.Length <= 44 &&
                            McpLikelyCustomNameRegex.IsMatch(clean))
                        {
                            matched = true;
                        }
                    }
                }

                if (matched)
                {
                    acceptedIndices.Add(origIdx);
                }
            }

            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int c = 0; c < indexed.Count; c++)
            {
                if (!acceptedIndices.Contains(indexed[c].Item1)) continue;
                string clean = indexed[c].Item3;
                string key = NormalizeMcpKey(clean);
                if (!string.IsNullOrEmpty(key) && seenKeys.Add(key))
                {
                    verified.Add(clean);
                }
            }
            return verified;
        }

        public static bool IsVerifiedUserQueryMcpChip(string rawChipText, IList<string> screenReaderLabels)
        {
            if (string.IsNullOrEmpty(rawChipText)) return false;
            return FilterVerifiedUserQueryMcpChips(new[] { rawChipText }, screenReaderLabels).Count > 0;
        }

        private static string SanitizeContinueText(string raw, bool allowMcpMentionReply)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            string s = NonReplyQuotedLiteralRegex.Replace(raw, " ");
            s = MetaFeatureMentionRegex.Replace(s, " ");
            s = HumanPrerequisiteContinueRegex.Replace(s, " ");
            if (!allowMcpMentionReply)
            {
                s = MentionReplyContinueRegex.Replace(s, " ");
            }
            return s;
        }

        public bool MatchesContinuePrompt(IList<string> lines)
        {
            return MatchesContinuePrompt(lines, HasConfiguredMcpHandles);
        }

        public bool MatchesContinuePrompt(IList<string> lines, bool canAttachMcp)
        {
            if (!Enabled || lines == null || lines.Count == 0) return false;

            string rawJoined = NormalizeTextForMatch(string.Join("\n", lines));
            if (string.IsNullOrWhiteSpace(rawJoined)) return false;

            string trimmed = rawJoined.Trim();

            // 1. Require a genuine step / turn / tool-call / output-length limit reason in the closing 1000 chars.
            //    Bare "然后回复“继续”" / "打开后直接回复“继续”" instructions waiting on user actions have no limit reason.
            string limitWindow = SanitizeContinueText(TailSlice(trimmed, 1000), canAttachMcp);
            string limitSpace = Regex.Replace(limitWindow, @"\s+", " ").Trim();
            string limitCompact = CollapseCjkInlineBreaks(limitWindow);
            string limitAsciiQuotes = limitCompact.Replace('“', '"').Replace('”', '"');

            bool hasLimitReason = LimitReasonRegex.IsMatch(limitSpace) ||
                                  LimitReasonRegex.IsMatch(limitCompact);
            if (!hasLimitReason && MatchPhrases != null)
            {
                for (int i = 0; i < MatchPhrases.Count; i++)
                {
                    string phrase = NormalizeTextForMatch(MatchPhrases[i]);
                    if (string.IsNullOrEmpty(phrase)) continue;
                    if (ExplicitReplyPhraseKeywordRegex.IsMatch(phrase)) continue;

                    string phraseAsciiQuotes = phrase.Replace('“', '"').Replace('”', '"');
                    if (limitWindow.IndexOf(phrase, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        limitSpace.IndexOf(phrase, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        limitCompact.IndexOf(phrase, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        limitAsciiQuotes.IndexOf(phraseAsciiQuotes, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        hasLimitReason = true;
                        break;
                    }
                }
            }
            if (!hasLimitReason) return false;

            // 2. Require an active, non-prerequisite continuation cue in the closing 360 chars.
            return HasContinuationCueInTail(trimmed, canAttachMcp);
        }

        public static bool HasPlainContinuationCue(IList<string> lines)
        {
            if (lines == null || lines.Count == 0) return false;
            string rawJoined = NormalizeTextForMatch(string.Join("\n", lines));
            if (string.IsNullOrWhiteSpace(rawJoined)) return false;
            return HasContinuationCueInTail(rawJoined.Trim(), false);
        }

        private static bool HasContinuationCueInTail(string trimmed, bool canAttachMcp)
        {
            string sanitized = SanitizeContinueText(TailSlice(trimmed, 360), canAttachMcp);
            string spaceJoined = Regex.Replace(sanitized, @"\s+", " ").Trim();
            string cjkCompact = CollapseCjkInlineBreaks(sanitized);

            if (ExplicitReplyContinueRegex.IsMatch(spaceJoined) ||
                ExplicitReplyContinueRegex.IsMatch(cjkCompact) ||
                ExplicitReplyContinueEnRegex.IsMatch(spaceJoined))
            {
                return true;
            }

            return ContinuationCueRegex.IsMatch(spaceJoined) ||
                   ContinuationCueRegex.IsMatch(cjkCompact);
        }

        public static string ButtonLabel(string value)
        {
            string cleaned = LabelPolicy.NormalizeLabel(value);
            if (string.IsNullOrEmpty(cleaned)) return "";
            string[] parens = new[] { "（", "(" };
            foreach (string open in parens)
            {
                int idx = cleaned.IndexOf(open, StringComparison.Ordinal);
                if (idx > 0)
                {
                    cleaned = cleaned.Substring(0, idx).Trim();
                }
            }
            return cleaned;
        }

        public bool IsSendButton(string automationId, string className, IEnumerable<string> texts)
        {
            string id = automationId ?? "";
            if (string.Equals(id, "send_button", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "submit_button", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, "chat_input_send_button", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (texts != null)
            {
                foreach (string raw in texts)
                {
                    string lbl = ButtonLabel(raw);
                    if (!string.IsNullOrEmpty(lbl) && SendButtonLabels.Contains(lbl))
                        return true;
                }
            }
            return false;
        }

        public bool IsStopButton(string automationId, string className, IEnumerable<string> texts)
        {
            string id = automationId ?? "";
            if (string.Equals(id, "stop_button", StringComparison.OrdinalIgnoreCase))
                return true;

            if (texts != null)
            {
                foreach (string raw in texts)
                {
                    string lbl = ButtonLabel(raw);
                    if (!string.IsNullOrEmpty(lbl) && StopButtonLabels.Contains(lbl))
                        return true;
                }
            }
            return false;
        }
    }

    public sealed class LabelPolicy
    {
        public List<string> Allow = new List<string>
        {
            "允许", "允许一次", "在此对话中允许", "允许在此对话中使用", "始终允许",
            "Allow", "Allow once", "Allow for this chat", "Allow in this chat", "Allow for this session", "Always allow"
        };

        public List<string> Deny = new List<string>
        {
            "拒绝", "不允许", "取消", "删除", "移除", "卸载", "重置",
            "Deny", "Don't allow", "Cancel", "Delete", "Remove", "Reset", "Uninstall"
        };

        public List<string> Prefer = new List<string>
        {
            "在此对话中允许", "允许在此对话中使用", "Allow for this chat", "Allow in this chat", "Allow for this session",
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

        public List<string> InProgress = new List<string>
        {
            "进行中", "In progress"
        };

        public AutoContinuePolicy AutoContinue = new AutoContinuePolicy();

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

        public static bool HasSidebarMarker(IEnumerable<string> texts, IEnumerable<string> markers)
        {
            if (texts == null || markers == null) return false;
            foreach (string raw in texts)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                string s = raw.Trim();
                foreach (string marker in markers)
                {
                    if (string.IsNullOrEmpty(marker)) continue;
                    if (string.Equals(s, marker, StringComparison.Ordinal)) return true;

                    int closeIdx = -1;
                    if (s.StartsWith("“", StringComparison.Ordinal)) closeIdx = s.LastIndexOf('”');
                    else if (s.StartsWith("\"", StringComparison.Ordinal) && s.Length > 1) closeIdx = s.LastIndexOf('"');
                    else if (s.StartsWith("「", StringComparison.Ordinal)) closeIdx = s.LastIndexOf('」');

                    if (closeIdx > 0 && closeIdx + 1 < s.Length)
                    {
                        string tail = s.Substring(closeIdx + 1);
                        string[] qParts = tail.Split(new[] { '\n', '\r', ',', '，', '。', '·', '|' }, StringSplitOptions.RemoveEmptyEntries);
                        for (int i = 0; i < qParts.Length; i++)
                        {
                            if (string.Equals(qParts[i].Trim(), marker, StringComparison.Ordinal))
                                return true;
                        }
                        continue;
                    }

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

        public bool NeedsAttention(IEnumerable<string> texts)
        {
            return HasSidebarMarker(texts, Attention);
        }

        public bool IsInProgress(IEnumerable<string> texts)
        {
            return HasSidebarMarker(texts, InProgress);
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
            unchecked { return ((Scope != null ? Scope.GetHashCode() : 0) * 397) ^ _joined.GetHashCode(); }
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
            unchecked { return ((Card != null ? Card.GetHashCode() : 0) * 397) ^ Label.GetHashCode(); }
        }

        public static bool operator ==(Approval a, Approval b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (ReferenceEquals(a, null) || ReferenceEquals(b, null)) return false;
            return a.Equals(b);
        }

        public static bool operator !=(Approval a, Approval b) { return !(a == b); }
    }

    public sealed class ContinuePrompt : IEquatable<ContinuePrompt>
    {
        public Scope Scope { get; private set; }
        public List<string> Body { get; private set; }
        private readonly string _joined;

        public ContinuePrompt(Scope scope, List<string> body)
        {
            Scope = scope;
            Body = body ?? new List<string>();
            _joined = string.Join("\u001f", Body);
        }

        public bool Equals(ContinuePrompt other)
        {
            if (ReferenceEquals(other, null)) return false;
            return Scope == other.Scope && string.Equals(_joined, other._joined, StringComparison.Ordinal);
        }

        public override bool Equals(object obj) { return Equals(obj as ContinuePrompt); }

        public override int GetHashCode()
        {
            unchecked { return ((Scope != null ? Scope.GetHashCode() : 0) * 397) ^ _joined.GetHashCode(); }
        }

        public static bool operator ==(ContinuePrompt a, ContinuePrompt b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (ReferenceEquals(a, null) || ReferenceEquals(b, null)) return false;
            return a.Equals(b);
        }

        public static bool operator !=(ContinuePrompt a, ContinuePrompt b) { return !(a == b); }
    }

    public sealed class ContinueIntent : IEquatable<ContinueIntent>
    {
        public ContinuePrompt Prompt { get; private set; }
        public string Message { get; private set; }
        public List<string> McpHandles { get; private set; }
        private readonly string _mcpJoined;

        public ContinueIntent(ContinuePrompt prompt, string message, IEnumerable<string> mcpHandles = null)
        {
            Prompt = prompt;
            Message = message ?? "";
            McpHandles = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (mcpHandles != null)
            {
                foreach (string raw in mcpHandles)
                {
                    string clean = AutoContinuePolicy.CleanMcpHandle(raw);
                    string key = AutoContinuePolicy.NormalizeMcpKey(clean);
                    if (!string.IsNullOrEmpty(clean) &&
                        !string.IsNullOrEmpty(key) &&
                        !AutoContinuePolicy.IsBuiltinNonMcpMention(clean) &&
                        seen.Add(key))
                    {
                        McpHandles.Add(clean);
                    }
                }
            }
            _mcpJoined = string.Join("\u001f", McpHandles);
        }

        public string DisplayText
        {
            get
            {
                if (McpHandles == null || McpHandles.Count == 0) return Message;
                var sb = new StringBuilder();
                for (int i = 0; i < McpHandles.Count; i++)
                {
                    if (i > 0) sb.Append(' ');
                    sb.Append('@').Append(McpHandles[i]);
                }
                if (!string.IsNullOrEmpty(Message))
                {
                    sb.Append(' ').Append(Message);
                }
                return sb.ToString();
            }
        }

        public bool Equals(ContinueIntent other)
        {
            if (ReferenceEquals(other, null)) return false;
            return Prompt == other.Prompt &&
                   string.Equals(Message, other.Message, StringComparison.Ordinal) &&
                   string.Equals(_mcpJoined, other._mcpJoined, StringComparison.Ordinal);
        }

        public override bool Equals(object obj) { return Equals(obj as ContinueIntent); }

        public override int GetHashCode()
        {
            unchecked
            {
                int h = Prompt != null ? Prompt.GetHashCode() : 0;
                h = (h * 397) ^ Message.GetHashCode();
                h = (h * 397) ^ _mcpJoined.GetHashCode();
                return h;
            }
        }

        public static bool operator ==(ContinueIntent a, ContinueIntent b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (ReferenceEquals(a, null) || ReferenceEquals(b, null)) return false;
            return a.Equals(b);
        }

        public static bool operator !=(ContinueIntent a, ContinueIntent b) { return !(a == b); }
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
        public bool ApprovalFlag { get; set; }
        public bool Actionable { get; set; }
        public bool Returnable { get; set; }
        public bool InProgress { get; set; }
    }

    public sealed class WindowView
    {
        public int Id { get; set; }
        public string Selection { get; set; }
        public bool Complete { get; set; }
        public bool ComposerEmpty { get; set; }
        public List<RowView> Rows { get; set; }
        public List<CardView> Cards { get; set; }
        public bool IsGenerating { get; set; }
        public bool HasHumanPrompt { get; set; }
        public ContinuePrompt ContinuePrompt { get; set; }
        public List<string> ActiveMcpHandles { get; set; }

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
        public int? ComposerKey;
        public int? SendButtonKey;
        public int? StopButtonKey;
        public int? ContinueAnchorKey;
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

        public static bool IsSidebarClassName(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            if (cls.IndexOf("sidenav-with-history-container", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("mystuff-side-nav", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("bard-sidenav", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("mat-sidenav", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("mat-drawer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cls.IndexOf("conversations-container", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return false;
        }

        public static bool IsVisuallyHiddenClassName(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            return cls.IndexOf("cdk-visually-hidden", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cls.IndexOf("screen-reader-", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cls.IndexOf("sr-only", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsThinkingClassName(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            return cls.IndexOf("thinking-collapsible", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cls.IndexOf("thinking-header", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cls.IndexOf("thoughts-container", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cls.IndexOf("code-block", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsUserQueryNode(string automationId, string cls)
        {
            string id = automationId ?? "";
            string c = cls ?? "";
            if (id.StartsWith("user-query-content", StringComparison.OrdinalIgnoreCase)) return true;
            if (c.IndexOf("query-content", StringComparison.OrdinalIgnoreCase) >= 0 ||
                c.IndexOf("user-query-bubble", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return false;
        }

        public static bool IsAssistantMarkdownNode(string automationId, string cls)
        {
            string id = automationId ?? "";
            string c = cls ?? "";
            if (id.StartsWith("model-response-message-content", StringComparison.OrdinalIgnoreCase)) return true;
            if (c.IndexOf("markdown-main-panel", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        public static bool IsResponseContainerNode(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            return cls.IndexOf("response-container", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsHumanQuestionClassName(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            return cls.IndexOf("ask-question", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cls.IndexOf("question-card", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cls.IndexOf("clarification", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cls.IndexOf("multi-choice", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cls.IndexOf("structured-question", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cls.IndexOf("user-question", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool IsTranscriptQuestionButtonLabel(string normalizedLabel)
        {
            if (string.IsNullOrEmpty(normalizedLabel)) return false;
            string cleaned = AutoContinuePolicy.ButtonLabel(normalizedLabel);
            return string.Equals(cleaned, "提交", StringComparison.Ordinal) ||
                   string.Equals(cleaned, "跳过", StringComparison.Ordinal) ||
                   string.Equals(cleaned, "下一步", StringComparison.Ordinal) ||
                   string.Equals(cleaned, "上一步", StringComparison.Ordinal) ||
                   string.Equals(cleaned, "确认选择", StringComparison.Ordinal) ||
                   string.Equals(cleaned, "Submit", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cleaned, "Skip", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cleaned, "Next", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cleaned, "Previous", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(cleaned, "Confirm", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsChatHistoryClassName(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            return cls.IndexOf("chat-history", StringComparison.OrdinalIgnoreCase) >= 0 &&
                   cls.IndexOf("chatHistoryImmersive", StringComparison.OrdinalIgnoreCase) < 0 &&
                   cls.IndexOf("chat-historyImmersive", StringComparison.OrdinalIgnoreCase) < 0;
        }

        public static bool IsComposerContainerClassName(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            return cls.IndexOf("text-input-field", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cls.IndexOf("input-area", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsSidebarNode(InterfaceNode node)
        {
            if (node == null) return false;
            if (string.Equals(node.ControlType, "Navigation", StringComparison.Ordinal)) return true;
            return IsSidebarClassName(node.ClassName);
        }

        private static bool IsNavigationAncestry(List<InterfaceNode> ancestry)
        {
            for (int i = 0; i < ancestry.Count; i++)
            {
                if (IsSidebarNode(ancestry[i])) return true;
            }
            return false;
        }

        private static bool HasChatHistoryAncestor(List<InterfaceNode> ancestry)
        {
            for (int i = 0; i < ancestry.Count; i++)
            {
                if (IsChatHistoryClassName(ancestry[i].ClassName ?? "")) return true;
            }
            return false;
        }

        private static bool HasUserQueryAncestor(List<InterfaceNode> ancestry, InterfaceNode node)
        {
            if (node != null && IsUserQueryNode(node.AutomationId, node.ClassName)) return true;
            for (int i = 0; i < ancestry.Count; i++)
            {
                if (IsUserQueryNode(ancestry[i].AutomationId, ancestry[i].ClassName)) return true;
            }
            return false;
        }

        private static bool ContainsHumanQuestionInNodeTree(InterfaceNode root, LabelPolicy policy, ref int checkboxCount)
        {
            if (root == null) return false;
            string cls = root.ClassName ?? "";
            if (IsThinkingClassName(cls) || IsVisuallyHiddenClassName(cls) || IsUserQueryNode(root.AutomationId, cls))
                return false;

            if (root.Actionable)
            {
                if (IsHumanQuestionClassName(cls)) return true;
                if (string.Equals(root.ControlType, "Edit", StringComparison.Ordinal) ||
                    string.Equals(root.ControlType, "RadioButton", StringComparison.Ordinal))
                {
                    return true;
                }
                if (string.Equals(root.ControlType, "CheckBox", StringComparison.Ordinal))
                {
                    checkboxCount++;
                    if (checkboxCount >= 2) return true;
                }
                if (string.Equals(root.ControlType, "Button", StringComparison.Ordinal))
                {
                    string lbl = LabelPolicy.NormalizeLabel(root.Name);
                    bool isReject = !string.IsNullOrEmpty(lbl) && policy.IsRejectLabel(lbl);
                    bool isAllow = !string.IsNullOrEmpty(lbl) && !isReject && policy.Allow.Contains(lbl);
                    string[] texts = string.IsNullOrEmpty(root.Name) ? new string[0] : new[] { root.Name };
                    bool isStop = policy.AutoContinue.IsStopButton(root.AutomationId, cls, texts);
                    if (!isReject && !isAllow && !isStop && IsTranscriptQuestionButtonLabel(lbl))
                        return true;
                }
            }
            else if (IsHumanQuestionClassName(cls))
            {
                for (int i = 0; i < root.Children.Count; i++)
                {
                    if (ContainsHumanQuestionInNodeTree(root.Children[i], policy, ref checkboxCount))
                        return true;
                }
                return false;
            }

            for (int i = 0; i < root.Children.Count; i++)
            {
                if (ContainsHumanQuestionInNodeTree(root.Children[i], policy, ref checkboxCount))
                    return true;
            }
            return false;
        }

        private static bool HasHumanQuestionInLatestHistoryTurn(InterfaceNode chatHistory, LabelPolicy policy)
        {
            if (chatHistory == null || chatHistory.Children == null) return false;
            int inspected = 0;
            for (int i = chatHistory.Children.Count - 1; i >= 0 && inspected < 2; i--)
            {
                InterfaceNode child = chatHistory.Children[i];
                if (IsVisuallyHiddenClassName(child.ClassName)) continue;
                inspected++;
                int cbCount = 0;
                if (ContainsHumanQuestionInNodeTree(child, policy, ref cbCount)) return true;

                bool isTurnBoundary = FindFirstAssistantMarkdown(child, 0, 6) != null ||
                                      ContainsResponseContainer(child, 0, 4) ||
                                      ContainsUserQuery(child, 0, 4);
                if (isTurnBoundary) break;
            }
            return false;
        }

        public static InterpretedWindow Interpret(InterfaceNode root, int windowId, bool complete, LabelPolicy policy)
        {
            var nodes = new Dictionary<int, InterfaceNode>();
            var rows = new List<RowCandidate>();
            var controls = new List<ControlCandidate>();
            var composers = new List<InterfaceNode>();
            var sendButtons = new List<InterfaceNode>();
            var stopButtons = new List<InterfaceNode>();
            bool hasActiveUserQueryEdit = false;
            InterfaceNode chatHistoryNode = null;

            Action<InterfaceNode, List<InterfaceNode>> inspect = null;
            inspect = (node, ancestry) =>
            {
                nodes[node.Key] = node;
                bool inSidebar = IsNavigationAncestry(ancestry) || IsSidebarNode(node);

                if (!inSidebar && chatHistoryNode == null && IsChatHistoryClassName(node.ClassName))
                {
                    chatHistoryNode = node;
                }

                if (string.Equals(node.ControlType, "Hyperlink", StringComparison.Ordinal))
                {
                    bool isConv;
                    string routeKey = ExtractRouteKey(node.Value, out isConv);
                    if (routeKey != null)
                    {
                        string cls = node.ClassName ?? "";
                        bool isActive = node.Selected ||
                                        cls.IndexOf("is-active", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                        cls.IndexOf("mdc-list-item--activated", StringComparison.OrdinalIgnoreCase) >= 0;

                        var badgeTexts = new List<string>();
                        if (isConv)
                        {
                            if (!string.IsNullOrEmpty(node.Name)) badgeTexts.Add(node.Name);
                            CollectShortTexts(node, badgeTexts, 3);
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
                        }

                        rows.Add(new RowCandidate
                        {
                            Row = new RowView
                            {
                                Id = routeKey,
                                Attention = isConv && policy.NeedsAttention(badgeTexts),
                                InProgress = isConv && policy.IsInProgress(badgeTexts),
                                Actionable = node.Actionable,
                                Returnable = node.Actionable
                            },
                            Key = node.Key,
                            IsSelected = isActive
                        });
                        return;
                    }
                }

                bool inChatHistory = !inSidebar && HasChatHistoryAncestor(ancestry);

                if (!inSidebar && string.Equals(node.ControlType, "Edit", StringComparison.Ordinal))
                {
                    if (inChatHistory)
                    {
                        if (node.Actionable && HasUserQueryAncestor(ancestry, node))
                            hasActiveUserQueryEdit = true;
                    }
                    else
                    {
                        string cls = node.ClassName ?? "";
                        if (cls.IndexOf("ql-editor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            cls.IndexOf("textarea", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            composers.Add(node);
                        }
                    }
                }

                if (!inSidebar &&
                    string.Equals(node.ControlType, "Button", StringComparison.Ordinal) &&
                    !string.Equals(node.ClassName, "WinCaptionButton", StringComparison.Ordinal))
                {
                    string[] btnTexts = string.IsNullOrEmpty(node.Name) ? new string[0] : new[] { node.Name };
                    if (node.Actionable && policy.AutoContinue.IsStopButton(node.AutomationId, node.ClassName, btnTexts))
                    {
                        stopButtons.Add(node);
                    }
                    else if (!inChatHistory && node.Actionable && policy.AutoContinue.IsSendButton(node.AutomationId, node.ClassName, btnTexts))
                    {
                        sendButtons.Add(node);
                    }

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

            var rowCounts = rows.GroupBy(r => r.Row.Id, StringComparer.Ordinal)
                                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var uniqueRows = rows.Where(r => rowCounts[r.Row.Id] == 1).ToList();
            var selectedRows = uniqueRows.Where(r => r.IsSelected).ToList();

            string currentSelection = null;
            RowCandidate currentRow = null;
            if (selectedRows.Count == 1)
            {
                currentRow = selectedRows[0];
                currentSelection = currentRow.Row.Id;
            }
            else if (!string.IsNullOrEmpty(root.Name) && uniqueRows.Count == 0)
            {
                currentSelection = "doc:" + root.Name.Trim();
            }

            InterfaceNode composer = composers.Count == 1 ? composers[0] : null;
            bool composerEmpty = false;
            if (composer != null && !composer.Focused && !hasActiveUserQueryEdit)
            {
                string cls = composer.ClassName ?? "";
                if (cls.IndexOf("ql-editor", StringComparison.OrdinalIgnoreCase) >= 0)
                    composerEmpty = cls.IndexOf("ql-blank", StringComparison.OrdinalIgnoreCase) >= 0;
                else
                    composerEmpty = cls.IndexOf("ql-blank", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                    string.IsNullOrEmpty(composer.Value);
            }

            InterfaceNode stopButton = stopButtons.FirstOrDefault();
            InterfaceNode sendButton = sendButtons.Count == 1 ? sendButtons[0] : null;
            bool isGenerating = stopButton != null || (currentRow != null && currentRow.Row.InProgress);

            var cards = new List<CardView>();
            var bindings = new Dictionary<CardID, ApprovalBinding>();
            bool uncertainControls = false;
            bool hasHumanPrompt = false;
            ContinuePrompt continuePrompt = null;
            int? continueAnchorKey = null;
            List<string> activeMcpHandles = new List<string>();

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

                foreach (ControlCandidate c in controls)
                {
                    if (claimed.Contains(c.Key)) continue;
                    if (c.Ancestors.Count > 0) record(c, c.Ancestors[0], new List<ControlCandidate> { c }, false);
                    else uncertainControls = true;
                }

                if (!isGenerating && cards.Count == 0 &&
                    !currentSelection.StartsWith("route:", StringComparison.Ordinal) &&
                    chatHistoryNode != null)
                {
                    hasHumanPrompt = HasHumanQuestionInLatestHistoryTurn(chatHistoryNode, policy);

                    if (policy.AutoContinue.Enabled && !hasHumanPrompt && composer != null)
                    {
                        int anchorKey;
                        List<string> assistantLines = ExtractLatestAssistantReplyFromHistory(chatHistoryNode, policy, out anchorKey);
                        if (assistantLines != null && assistantLines.Count > 0)
                        {
                            List<string> discoveredMcps = policy.AutoContinue.AutoDiscoverMcps
                                ? ExtractActiveMcpHandlesFromHistory(chatHistoryNode)
                                : new List<string>();
                            bool canAttachMcp = policy.AutoContinue.HasConfiguredMcpHandles || discoveredMcps.Count > 0;
                            if (policy.AutoContinue.MatchesContinuePrompt(assistantLines, canAttachMcp))
                            {
                                continuePrompt = new ContinuePrompt(scope, assistantLines);
                                continueAnchorKey = anchorKey;
                                activeMcpHandles = discoveredMcps;
                            }
                        }
                    }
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
                    Cards = cards,
                    IsGenerating = isGenerating,
                    HasHumanPrompt = hasHumanPrompt,
                    ContinuePrompt = continuePrompt,
                    ActiveMcpHandles = activeMcpHandles
                },
                ComposerKey = composer != null ? (int?)composer.Key : null,
                SendButtonKey = sendButton != null ? (int?)sendButton.Key : null,
                StopButtonKey = stopButton != null ? (int?)stopButton.Key : null,
                ContinueAnchorKey = continueAnchorKey
            };
            foreach (RowCandidate r in uniqueRows) result.RowKeys[r.Row.Id] = r.Key;
            result.ApprovalKeys = bindings;
            return result;
        }

        public static List<string> ExtractActiveMcpHandlesFromHistory(InterfaceNode chatHistory)
        {
            var found = new List<string>();
            if (chatHistory == null) return found;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Action<InterfaceNode> collectFromQuery = uq =>
            {
                var srLabels = new List<string>();
                var chipCandidates = new List<string>();
                Action<InterfaceNode, bool> walkUq = null;
                walkUq = (n, parentHidden) =>
                {
                    if (n == null) return;
                    string cls = n.ClassName ?? "";
                    bool selfHidden = parentHidden ||
                                      IsVisuallyHiddenClassName(cls) ||
                                      cls.IndexOf("screen-reader-user-query-label", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (string.Equals(n.ControlType, "Text", StringComparison.Ordinal) && !string.IsNullOrEmpty(n.Name))
                    {
                        if (selfHidden) srLabels.Add(n.Name);
                        else chipCandidates.Add(n.Name);
                    }
                    for (int i = 0; i < n.Children.Count; i++)
                    {
                        walkUq(n.Children[i], selfHidden);
                    }
                };
                walkUq(uq, false);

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

            Action<InterfaceNode, int> scan = null;
            scan = (node, depth) =>
            {
                if (node == null || depth > 8) return;
                string cls = node.ClassName ?? "";
                if (IsResponseContainerNode(cls) ||
                    IsAssistantMarkdownNode(node.AutomationId, cls) ||
                    IsThinkingClassName(cls) ||
                    IsVisuallyHiddenClassName(cls))
                {
                    return;
                }
                if (IsUserQueryNode(node.AutomationId, cls))
                {
                    collectFromQuery(node);
                    return;
                }
                for (int i = node.Children.Count - 1; i >= 0; i--)
                {
                    scan(node.Children[i], depth + 1);
                }
            };
            scan(chatHistory, 0);
            return found;
        }

        public static List<string> ExtractLatestAssistantReplyFromHistory(InterfaceNode chatHistory, LabelPolicy policy, out int anchorKey)
        {
            anchorKey = 0;
            if (chatHistory == null || chatHistory.Children == null) return null;

            for (int i = chatHistory.Children.Count - 1; i >= 0; i--)
            {
                InterfaceNode child = chatHistory.Children[i];
                if (IsVisuallyHiddenClassName(child.ClassName)) continue;

                InterfaceNode mdNode = FindFirstAssistantMarkdown(child, 0, 6);
                if (mdNode != null)
                {
                    List<string> body = ExtractMarkdownTexts(mdNode, policy);
                    anchorKey = mdNode.Key;
                    return body;
                }

                if (ContainsResponseContainer(child, 0, 4))
                {
                    return null;
                }

                if (ContainsUserQuery(child, 0, 4))
                {
                    return null;
                }
            }
            return null;
        }

        private static InterfaceNode FindFirstAssistantMarkdown(InterfaceNode node, int depth, int maxDepth)
        {
            if (node == null || depth > maxDepth) return null;
            if (IsThinkingClassName(node.ClassName) || IsVisuallyHiddenClassName(node.ClassName)) return null;
            if (IsAssistantMarkdownNode(node.AutomationId, node.ClassName)) return node;
            for (int i = 0; i < node.Children.Count; i++)
            {
                InterfaceNode found = FindFirstAssistantMarkdown(node.Children[i], depth + 1, maxDepth);
                if (found != null) return found;
            }
            return null;
        }

        private static bool ContainsResponseContainer(InterfaceNode node, int depth, int maxDepth)
        {
            if (node == null || depth > maxDepth) return false;
            if (IsResponseContainerNode(node.ClassName)) return true;
            for (int i = 0; i < node.Children.Count; i++)
            {
                if (ContainsResponseContainer(node.Children[i], depth + 1, maxDepth)) return true;
            }
            return false;
        }

        private static bool ContainsUserQuery(InterfaceNode node, int depth, int maxDepth)
        {
            if (node == null || depth > maxDepth) return false;
            if (IsUserQueryNode(node.AutomationId, node.ClassName)) return true;
            for (int i = 0; i < node.Children.Count; i++)
            {
                if (ContainsUserQuery(node.Children[i], depth + 1, maxDepth)) return true;
            }
            return false;
        }

        public static List<string> ExtractMarkdownTexts(InterfaceNode root, LabelPolicy policy)
        {
            var parts = new List<string>();
            int size = 0;

            Action<InterfaceNode, int> gather = null;
            gather = (node, depth) =>
            {
                if (node == null || depth > 18 || size > 32768) return;
                if (IsSidebarNode(node) || IsThinkingClassName(node.ClassName) || IsVisuallyHiddenClassName(node.ClassName))
                    return;
                if (string.Equals(node.ControlType, "Button", StringComparison.Ordinal)) return;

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
            return parts;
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
