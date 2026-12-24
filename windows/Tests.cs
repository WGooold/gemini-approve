using System;
using System.Collections.Generic;
using System.Linq;

namespace GeminiApprove
{
    public static class Tests
    {
        private const string SourceConv = "conv_source";
        private const string TargetConv = "conv_target";
        private const string OtherConv = "conv_other";

        private static void Check(bool cond, string message)
        {
            if (!cond) throw new Exception("TEST FAILED: " + message);
        }

        private static CardView MakeCard(string body, string conv = SourceConv, int win = 1, string label = "始终允许")
        {
            var id = new CardID(new Scope(win, conv), new List<string> { body });
            return new CardView { Id = id, Approval = new Approval(id, label) };
        }

        private static WindowView MakeWindow(
            int id = 1,
            string selected = SourceConv,
            List<CardView> cards = null,
            bool attention = false,
            bool targetInProgress = false,
            bool draft = false,
            bool isGenerating = false,
            ContinuePrompt continuePrompt = null)
        {
            return new WindowView
            {
                Id = id,
                Selection = selected,
                Complete = true,
                ComposerEmpty = !draft,
                Rows = new List<RowView>
                {
                    new RowView { Id = SourceConv, Attention = false, InProgress = false, Actionable = true },
                    new RowView { Id = TargetConv, Attention = attention, InProgress = targetInProgress, Actionable = true },
                    new RowView { Id = OtherConv, Attention = false, InProgress = false, Actionable = true }
                },
                Cards = cards ?? new List<CardView>(),
                IsGenerating = isGenerating,
                ContinuePrompt = continuePrompt
            };
        }

        private static Snapshot Snap(WindowView w)
        {
            return new Snapshot { Windows = new List<WindowView> { w } };
        }

        public static int Main()
        {
            var suite = new Tuple<string, Action>[]
            {
                Tuple.Create<string, Action>("auto-continue schedules, verifies, respects cooldown and guards", AutoContinueFlow),
                Tuple.Create<string, Action>("Electron UIA chat-history detects real step-limit prompts & excludes thinking/user/normal text", AutoContinueElectronParsing),
                Tuple.Create<string, Action>("background attention badge follow dispatches auto-continue and switches back", BackgroundAttentionAutoContinueFlow),
                Tuple.Create<string, Action>("completion check follows finished long background task once & resists spinner dropouts", CompletionCheckFollowFlow),
                Tuple.Create<string, Action>("switchBack=false preserves empty-visit backoff ladder & restores origin on false alarms", EmptyVisitBackoffAndFalseAlarmReturn),
                Tuple.Create<string, Action>("spinner pixel tracker resists 45ms bursts, selection bg tint shifts, and unbounded hover", SpinnerPixelTrackerSimulation),
                Tuple.Create<string, Action>("adaptive minRunSeconds uses bounded sliding-window median", AdaptiveMinRunThreshold)
            };

            foreach (var t in suite)
            {
                t.Item2();
                Console.WriteLine("PASS " + t.Item1);
            }
            Console.WriteLine(suite.Length + " tests passed");
            return 0;
        }

        private static void AutoContinueFlow()
        {
            var scope = new Scope(1, SourceConv);
            var prompt1 = new ContinuePrompt(scope, new List<string> { "已达到单轮步骤上限，请回复「继续」" });
            var prompt2 = new ContinuePrompt(scope, new List<string> { "再次达到步数上限，请回复继续" });
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 1.0 };

            var opts = new MachineOptions
            {
                AutoContinue = true,
                ContinueMessage = "继续",
                ContinueCooldown = 10.0,
                ContinueMaxConsecutive = 2
            };
            var m = new ApprovalMachine(opts);

            // 1. Confirmation card must preempt auto-continue
            CardView c = MakeCard("Run shell command");
            m.Tick(Snap(MakeWindow(cards: new List<CardView> { c }, continuePrompt: prompt1)), 0.0, d);
            Step s1 = m.Tick(Snap(MakeWindow(cards: new List<CardView> { c }, continuePrompt: prompt1)), 0.5, d);
            Check(s1.Action != null && s1.Action.Kind == ActionKind.Press && s1.Action.Approval == c.Approval,
                "approval card must preempt auto-continue");
            m.Tick(Snap(MakeWindow()), 0.7, d);
            m.Tick(Snap(MakeWindow()), 1.1, d);

            // 2. Non-empty composer cancels scheduled auto-continue
            m.Tick(Snap(MakeWindow(continuePrompt: prompt1)), 2.0, d);
            Step s2 = m.Tick(Snap(MakeWindow(draft: true, continuePrompt: prompt1)), 2.5, d);
            Check(s2.Action == null && m.Idle, "non-empty composer cancels auto-continue and returns to idle");

            // 3. Schedule, dispatch, and verify auto-continue
            m.Tick(Snap(MakeWindow(continuePrompt: prompt1)), 3.0, d);
            Check(m.Tick(Snap(MakeWindow(continuePrompt: prompt1)), 3.5, d).Action == null, "wait for continue delay");
            Step dispatch1 = m.Tick(Snap(MakeWindow(continuePrompt: prompt1)), 4.1, d);
            Check(dispatch1.Action != null &&
                  dispatch1.Action.Kind == ActionKind.SendContinue &&
                  dispatch1.Action.Continue == new ContinueIntent(prompt1, "继续"),
                "dispatch auto-continue after stable recheck");
            Check(m.Tick(Snap(MakeWindow(isGenerating: true)), 4.3, d).Message == null, "first generating sample starts confirm window");
            Step confirmed = m.Tick(Snap(MakeWindow(isGenerating: true)), 4.7, d);
            Check(confirmed.Message != null && confirmed.Message.Contains("已自动发送「继续」"), "confirmed auto-continue");

            // 4. Cooldown blocks immediate second continue
            m.Tick(Snap(MakeWindow(continuePrompt: prompt2)), 10.0, d);
            Check(m.Tick(Snap(MakeWindow(continuePrompt: prompt2)), 11.5, d).Action == null, "cooldown blocks early continue");

            // 5. Second continue succeeds after cooldown
            m.Tick(Snap(MakeWindow(continuePrompt: prompt2)), 15.0, d);
            Step dispatch2 = m.Tick(Snap(MakeWindow(continuePrompt: prompt2)), 16.1, d);
            Check(dispatch2.Action != null && dispatch2.Action.Kind == ActionKind.SendContinue, "second auto-continue allowed after cooldown");
            m.Tick(Snap(MakeWindow(isGenerating: true)), 16.3, d);
            m.Tick(Snap(MakeWindow(isGenerating: true)), 16.7, d);

            // 6. maxConsecutive cap blocks runaway 3rd continue
            var prompt3 = new ContinuePrompt(scope, new List<string> { "第三次步骤上限，请回复继续" });
            m.Tick(Snap(MakeWindow(continuePrompt: prompt3)), 30.0, d);
            Check(m.Tick(Snap(MakeWindow(continuePrompt: prompt3)), 31.5, d).Action == null, "maxConsecutive cap stops runaway loops");

            // 7. dry-run --once reports candidate without dispatching
            var dryMachine = new ApprovalMachine(new MachineOptions { AutoContinue = true, DryRun = true, Once = true });
            Step dryStep = dryMachine.Tick(Snap(MakeWindow(continuePrompt: prompt1)), 0.0, d);
            Check(dryStep.Done && dryStep.Action == null && dryStep.Message != null && dryStep.Message.Contains("dry-run"),
                "dry-run reports auto-continue candidate without sending");
        }

        private static void AutoContinueElectronParsing()
        {
            var policy = new LabelPolicy();
            policy.AutoContinue.Enabled = true;

            Func<List<InterfaceNode>, bool, string, InterfaceNode> buildElectronTree = (historyChildren, stopBtn, qlClass) =>
            {
                return new InterfaceNode
                {
                    Key = 1,
                    ControlType = "Document",
                    Name = "Google Gemini",
                    Children = new List<InterfaceNode>
                    {
                        new InterfaceNode
                        {
                            Key = 2,
                            ControlType = "Group",
                            ClassName = "chat-app-side-nav-open sidenav-mavatar-migration-enabled",
                            Children = new List<InterfaceNode>
                            {
                                new InterfaceNode
                                {
                                    Key = 3,
                                    ControlType = "Group",
                                    ClassName = "sidenav-with-history-container expanded",
                                    Children = new List<InterfaceNode>
                                    {
                                        new InterfaceNode
                                        {
                                            Key = 4,
                                            ControlType = "Hyperlink",
                                            ClassName = "gem-nav-list-item is-active mdc-list-item--activated",
                                            Name = "测试任务",
                                            Value = "https://gemini.google.com/app/" + SourceConv,
                                            Selected = true,
                                            Actionable = true
                                        }
                                    }
                                },
                                new InterfaceNode
                                {
                                    Key = 5,
                                    ControlType = "Group",
                                    ClassName = "xap-uploader-dropzone chat-container ng-trigger-chatHistoryImmersiveTransitions",
                                    Children = new List<InterfaceNode>
                                    {
                                        new InterfaceNode
                                        {
                                            Key = 6,
                                            ControlType = "Group",
                                            ClassName = "chat-history enable-lm-fast-follows",
                                            Children = historyChildren
                                        },
                                        new InterfaceNode
                                        {
                                            Key = 7,
                                            ControlType = "Group",
                                            ClassName = "text-input-field",
                                            Children = new List<InterfaceNode>
                                            {
                                                new InterfaceNode
                                                {
                                                    Key = 8,
                                                    ControlType = "Edit",
                                                    ClassName = qlClass,
                                                    Name = "为 Gemini 输入提示",
                                                    Value = "接着提问\n"
                                                },
                                                new InterfaceNode
                                                {
                                                    Key = 9,
                                                    ControlType = "Button",
                                                    Name = stopBtn ? "停止回答" : "发送",
                                                    Actionable = true
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                };
            };

            // Case A: Real Turn-5 phrasing with inline <strong><code>@Orbis Workstation 继续</code></strong> split across Text nodes!
            var realTurn5History = new List<InterfaceNode>
            {
                new InterfaceNode
                {
                    Key = 10,
                    ControlType = "Group",
                    ClassName = "query-content",
                    AutomationId = "user-query-content-0",
                    Children = new List<InterfaceNode>
                    {
                        new InterfaceNode { Key = 11, ControlType = "Text", Name = "手动回归后再review两轮" }
                    }
                },
                new InterfaceNode
                {
                    Key = 12,
                    ControlType = "Group",
                    ClassName = "response-container",
                    Children = new List<InterfaceNode>
                    {
                        new InterfaceNode
                        {
                            Key = 13,
                            ControlType = "Group",
                            ClassName = "thinking-collapsible",
                            Children = new List<InterfaceNode>
                            {
                                new InterfaceNode { Key = 14, ControlType = "Text", Name = "正在整理最终回复" }
                            }
                        },
                        new InterfaceNode
                        {
                            Key = 15,
                            ControlType = "Group",
                            ClassName = "markdown markdown-main-panel",
                            AutomationId = "model-response-message-contentr_1",
                            Children = new List<InterfaceNode>
                            {
                                new InterfaceNode { Key = 16, ControlType = "Text", Name = "由于单轮工具步数即将触顶，后台任务仍在运行。" },
                                new InterfaceNode { Key = 17, ControlType = "Text", Name = "请回复" },
                                new InterfaceNode { Key = 18, ControlType = "Text", Name = "@Orbis Workstation 继续" },
                                new InterfaceNode { Key = 19, ControlType = "Text", Name = "，我立即读取后台结果。" }
                            }
                        }
                    }
                }
            };

            InterpretedWindow parsedA = InterfaceModel.Interpret(
                buildElectronTree(realTurn5History, false, "ql-editor textarea ql-blank"), 1, true, policy);
            Check(parsedA.View.ContinuePrompt != null && !parsedA.View.IsGenerating &&
                  parsedA.View.ComposerEmpty && parsedA.ContinueAnchorKey == 15 && parsedA.SendButtonKey == 9,
                "detects Electron split-span step-limit prompt and ignores root chat-app-side-nav-open class");

            // Case B: Generating (stop button present) suppresses continuePrompt
            InterpretedWindow parsedGen = InterfaceModel.Interpret(
                buildElectronTree(realTurn5History, true, "ql-editor textarea ql-blank"), 1, true, policy);
            Check(parsedGen.View.IsGenerating && parsedGen.View.ContinuePrompt == null,
                "stop button marks generating and suppresses continuePrompt");

            // Case C: Non-blank ql-editor (draft present) marks ComposerEmpty = false even if Value is placeholder
            InterpretedWindow parsedDraft = InterfaceModel.Interpret(
                buildElectronTree(realTurn5History, false, "ql-editor textarea"), 1, true, policy);
            Check(!parsedDraft.View.ComposerEmpty, "missing ql-blank marks ComposerEmpty=false");

            // Case D: Thinking block mentions "步骤上限" while actual markdown reply is a normal finished answer -> MUST NOT trigger
            var thinkingOnlyHistory = new List<InterfaceNode>
            {
                new InterfaceNode
                {
                    Key = 20,
                    ControlType = "Group",
                    ClassName = "response-container",
                    Children = new List<InterfaceNode>
                    {
                        new InterfaceNode
                        {
                            Key = 21,
                            ControlType = "Group",
                            ClassName = "thinking-collapsible",
                            Children = new List<InterfaceNode>
                            {
                                new InterfaceNode { Key = 22, ControlType = "Text", Name = "检查步骤上限与回复继续逻辑" }
                            }
                        },
                        new InterfaceNode
                        {
                            Key = 23,
                            ControlType = "Group",
                            ClassName = "markdown markdown-main-panel",
                            AutomationId = "model-response-message-contentr_2",
                            Children = new List<InterfaceNode>
                            {
                                new InterfaceNode { Key = 24, ControlType = "Text", Name = "需要我现在继续把这 3 个收尾点修完并跑过 Round 13 吗？" }
                            }
                        }
                    }
                }
            };
            InterpretedWindow parsedThinkingOnly = InterfaceModel.Interpret(
                buildElectronTree(thinkingOnlyHistory, false, "ql-editor textarea ql-blank"), 1, true, policy);
            Check(parsedThinkingOnly.View.ContinuePrompt == null,
                "thinking-collapsible text and normal '需要我现在继续...' question must never false-trigger");

            // Case E: User query at bottom (after an older step-limit assistant reply) -> MUST NOT trigger
            var userNewestHistory = new List<InterfaceNode>(realTurn5History)
            {
                new InterfaceNode
                {
                    Key = 30,
                    ControlType = "Group",
                    ClassName = "query-content",
                    AutomationId = "user-query-content-1",
                    Children = new List<InterfaceNode>
                    {
                        new InterfaceNode { Key = 31, ControlType = "Text", Name = "@Orbis WIN 9RVK58I9KJU 步数上限继续功能好像没起效果" }
                    }
                }
            };
            InterpretedWindow parsedUserNewest = InterfaceModel.Interpret(
                buildElectronTree(userNewestHistory, false, "ql-editor textarea ql-blank"), 1, true, policy);
            Check(parsedUserNewest.View.ContinuePrompt == null,
                "newest user query mentioning step limit or following old reply must never trigger");

            // Case F: Technical changelog / report quoting step-limit phrases or discussing 步数上限监测 -> MUST NOT self-trigger
            var metaReportLines = new List<string>
            {
                "之前未生效的根本原因：完全没有步数上限监测与自动发送逻辑。",
                "且近期模型触顶常输出 \"由于单轮工具步数即将触顶\" + \"请回复 @... 继续\"，旧词表无法命中。",
                "新增 \"单轮工具步数\"、\"步数即将触顶\" 及 请回复 [@MCP] 继续 正则匹配。"
            };
            Check(!policy.AutoContinue.MatchesContinuePrompt(metaReportLines),
                "technical report quoting step-limit keywords must never self-trigger");

            // Case G: Diagnostic discussion asking user about checkOnComplete / "没发现步数上限时" -> MUST NOT self-trigger!
            var diagnosticQuestionLines = new List<string>
            {
                "checkOnComplete 的设计初衷是“后台长任务结束后偷瞄一眼有没有卡在步数上限，没有就立刻切回原会话”。",
                "要不要我现在按这三点修改代码并热重启 gemini-approve？（另外针对第 3 点：你是希望 checkOnComplete 没发现步数上限时自动切回原页面，还是干脆关掉“结束后盲切检查”？）"
            };
            Check(!policy.AutoContinue.MatchesContinuePrompt(diagnosticQuestionLines),
                "diagnostic question mentioning '没发现步数上限时' must never self-trigger");

            // Case H: Generic engineering sentence mentioning bare '步数上限' without continuation ask -> MUST NOT trigger
            Check(!policy.AutoContinue.MatchesContinuePrompt(new List<string> { "该求解器的最大迭代步数上限默认设为 1000 步。" }),
                "bare limit noun without continuation cue must not trigger");
        }

        private static void BackgroundAttentionAutoContinueFlow()
        {
            var targetScope = new Scope(1, TargetConv);
            var prompt = new ContinuePrompt(targetScope, new List<string> { "受单轮工具调用步数上限限制，直接回一句「继续」" });
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 0.6 };

            var m = new ApprovalMachine(new MachineOptions
            {
                Follow = true,
                SwitchBack = true,
                AutoContinue = true,
                ContinueMessage = "继续",
                ContinueCooldown = 10.0
            });

            // Background target row lights up attention badge
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 0.0, d);
            Step navTo = m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 0.5, d);
            Check(navTo.Action != null && navTo.Action.Kind == ActionKind.Navigate &&
                  navTo.Action.Navigation.To == TargetConv && !navTo.Action.Navigation.Returning,
                "navigates to attention-badged background conversation");

            // Arrives at target; transcript loads 0.5s later with step-limit prompt
            m.Tick(Snap(MakeWindow(selected: TargetConv)), 1.0, d);
            m.Tick(Snap(MakeWindow(selected: TargetConv, continuePrompt: prompt)), 1.5, d);
            Step send = m.Tick(Snap(MakeWindow(selected: TargetConv, continuePrompt: prompt)), 2.2, d);
            Check(send.Action != null && send.Action.Kind == ActionKind.SendContinue &&
                  send.Action.Continue == new ContinueIntent(prompt, "继续"),
                "dispatches auto-continue during background visit");

            // Verifies generation resumed, then switches back to SourceConv without false '未发现确认卡' message
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 2.4, d);
            Step confirmed = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 2.8, d);
            Check(confirmed.Message != null && confirmed.Message.Contains("已自动发送「继续」"), "confirms send during visit");

            Step preReturn = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 3.7, d);
            Check(preReturn.Message == null, "must not emit '目标未发现确认卡' when auto-continue succeeded");
            Step navBack = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 4.2, d);
            Check(navBack.Action != null && navBack.Action.Kind == ActionKind.Navigate &&
                  navBack.Action.Navigation.Returning && navBack.Action.Navigation.To == SourceConv,
                "switches back to origin conversation after continuing");
        }

        private static void CompletionCheckFollowFlow()
        {
            var targetScope = new Scope(1, TargetConv);
            var prompt = new ContinuePrompt(targetScope, new List<string> { "由于单轮工具步数即将触顶，请回复继续" });
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 0.5 };

            var m = new ApprovalMachine(new MachineOptions
            {
                Follow = true,
                SwitchBack = true,
                AutoContinue = true,
                CheckOnComplete = true,
                CompletionConfirmSeconds = 4.5,
                ContinueMinRunSeconds = 180.0,
                ContinueCooldown = 5.0
            });

            Check(m.Tick(Snap(MakeWindow(targetInProgress: false)), 0.0, d).Action == null, "idle at startup does not switch");

            // Short 60s run (< 180s) is skipped even after debounce confirm window
            m.Tick(Snap(MakeWindow(targetInProgress: true)), 10.0, d);
            m.Tick(Snap(MakeWindow(targetInProgress: false)), 70.0, d);
            m.Tick(Snap(MakeWindow(targetInProgress: false)), 75.0, d);
            Check(m.Tick(Snap(MakeWindow(targetInProgress: false)), 76.0, d).Action == null, "short run under minRunSeconds is skipped");

            // Long run starts at t=100; transient spinner dropouts (< 4.5s), offscreen rows, and incomplete snapshots MUST NOT trigger
            m.Tick(Snap(MakeWindow(targetInProgress: true)), 100.0, d);
            m.Tick(Snap(MakeWindow(targetInProgress: false)), 290.0, d); // 190s elapsed, 1-frame dropout starts
            Check(m.Tick(Snap(MakeWindow(targetInProgress: false)), 293.0, d).Action == null, "3.0s spinner dropout within 4.5s debounce does not switch");
            m.Tick(Snap(MakeWindow(targetInProgress: true)), 293.5, d);  // spinner recovers!

            // Offscreen row (user scrolled sidebar) or PrintWindow glitch (Complete=false) must reset _inactiveSince
            // so returning into view for 1 frame before spinner diff locks in does NOT immediately fire completion check!
            m.Tick(Snap(MakeWindow(targetInProgress: false)), 299.0, d); // starts _inactiveSince=299
            WindowView offscreenWin = MakeWindow(targetInProgress: false);
            offscreenWin.Rows[1].Actionable = false;
            m.Tick(Snap(offscreenWin), 300.0, d); // clears _inactiveSince!
            m.Tick(Snap(offscreenWin), 310.0, d);
            Check(m.Tick(Snap(MakeWindow(targetInProgress: false)), 311.0, d).Action == null,
                "single observable inactive frame after 10s offscreen must restart 4.5s debounce");
            WindowView incompleteWin = MakeWindow(targetInProgress: false);
            incompleteWin.Complete = false;
            m.Tick(Snap(incompleteWin), 315.0, d);
            Check(m.Tick(Snap(MakeWindow(targetInProgress: true)), 318.0, d).Action == null, "offscreen/incomplete snapshots preserve active run");

            // Genuine completion at t=320.0 (220s elapsed from original t=100.0!) sustained >= 4.5s -> triggers one-shot completion check
            m.Tick(Snap(MakeWindow(targetInProgress: false)), 320.0, d);
            Check(m.Tick(Snap(MakeWindow(targetInProgress: false)), 324.0, d).Action == null, "still inside 4.5s completion confirm window");
            m.Tick(Snap(MakeWindow(targetInProgress: false)), 324.6, d);
            Step nav = m.Tick(Snap(MakeWindow(targetInProgress: false)), 325.1, d);
            Check(nav.Action != null && nav.Action.Kind == ActionKind.Navigate &&
                  nav.Action.Navigation.CompletionCheck && nav.Action.Navigation.To == TargetConv,
                "switches to background task after sustained inProgress -> idle transition");

            // Arrives, sees step-limit prompt, sends continue, verifies, and records exact 220s pre-debounce run duration
            m.Tick(Snap(MakeWindow(selected: TargetConv, continuePrompt: prompt)), 325.6, d);
            Step send = m.Tick(Snap(MakeWindow(selected: TargetConv, continuePrompt: prompt)), 326.2, d);
            Check(send.Action != null && send.Action.Kind == ActionKind.SendContinue, "sends continue on finished background task");
            m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: true, isGenerating: true)), 326.4, d);
            Step conf = m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: true, isGenerating: true)), 326.8, d);
            Check(conf.RecordedContinueRun.HasValue && Math.Abs(conf.RecordedContinueRun.Value - 220.0) < 0.01,
                "records actual 220s run duration (excluding 4.5s debounce) on confirmed continue");

            // Follow-up normal completion (no step limit) followed by a new 45s step-limit run records 45s, not stale prior duration
            m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: true, isGenerating: true)), 340.0, d);
            m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: false, isGenerating: false)), 370.0, d);
            m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: false, isGenerating: false)), 375.0, d); // normal finish records 43.6s
            m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: true, isGenerating: true)), 380.0, d);   // new run starts
            m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: true, isGenerating: true)), 386.0, d);   // >5s clears unconsumed old record
            var promptNext = new ContinuePrompt(targetScope, new List<string> { "再次触及单轮工具步数上限，请回复继续" });
            m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: false, isGenerating: false, continuePrompt: promptNext)), 455.0, d);
            Step sendNext = m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: false, isGenerating: false, continuePrompt: promptNext)), 455.6, d);
            Check(sendNext.Action != null && sendNext.Action.Kind == ActionKind.SendContinue, "dispatches continue on new turn");
            m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: true, isGenerating: true)), 455.8, d);
            Step confNext = m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: true, isGenerating: true)), 456.2, d);
            Check(confNext.RecordedContinueRun.HasValue && Math.Abs(confNext.RecordedContinueRun.Value - 75.0) < 0.01,
                "records fresh 75s run duration rather than stale unconsumed prior turn");
        }

        private static void EmptyVisitBackoffAndFalseAlarmReturn()
        {
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 0.5 };
            var m = new ApprovalMachine(new MachineOptions
            {
                Follow = true,
                SwitchBack = false,
                FollowCooldown = 120.0,
                FollowIdleBackoff = 600.0,
                AutoContinue = true,
                CheckOnComplete = true,
                CompletionConfirmSeconds = 4.5,
                ContinueMinRunSeconds = 180.0
            });

            // 1. False-alarm blue dot on auto-approved generating background task (switchBack=false):
            //    Must fast-exit within ~1.5s, log 30s backoff, AND return to SourceConv instead of stranding user!
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 0.0, d);
            Step nav1 = m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 0.5, d);
            Check(nav1.Action != null && nav1.Action.Kind == ActionKind.Navigate && nav1.Action.Navigation.To == TargetConv,
                "follows attention badge");

            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 1.0, d);
            Step empty1 = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 3.5, d);
            Check(empty1.Message != null && empty1.Message.Contains("30 秒后再看"),
                "fast-exits generating false alarm with 30s first ladder step");
            Step ret1 = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 4.0, d);
            Check(ret1.Action != null && ret1.Action.Kind == ActionKind.Navigate &&
                  ret1.Action.Navigation.Returning && ret1.Action.Navigation.To == SourceConv,
                "switchBack=false still restores Origin when visit was a false alarm (!SawCard)");
            Step back1 = m.Tick(Snap(MakeWindow(selected: SourceConv, attention: false)), 4.4, d);
            Check(back1.Message == "已切回原会话", "confirms return to Origin");

            // 2. Gemini cleared unread blue dot (!attention) when TargetConv was opened;
            //    Maintain() MUST NOT clear cooldown or reset empty-visit ladder!
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: false)), 10.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 15.0, d);
            Check(m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 15.6, d).Action == null,
                "cleared unread dot does not wipe 30s empty-visit cooldown");

            // 3. After 30s cooldown expires, next false-alarm escalates to 60s (not reset to 30s!)
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 35.0, d);
            Step nav2 = m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 35.5, d);
            Check(nav2.Action != null && nav2.Action.Kind == ActionKind.Navigate && nav2.Action.Navigation.To == TargetConv,
                "re-checks after 30s ladder step expires");
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 36.0, d);
            Step empty2 = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 38.5, d);
            Check(empty2.Message != null && empty2.Message.Contains("60 秒后再看"),
                "escalates backoff ladder to 60s instead of resetting to 30s");
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 39.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: false)), 39.4, d);

            // 4. After 60s expires, user manually clicks back during Visiting -> still records 120s backoff!
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 100.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 100.5, d);
            m.Tick(Snap(MakeWindow(selected: TargetConv)), 101.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: false)), 101.5, d); // user manually clicked back!
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 112.0, d);
            Check(m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 112.6, d).Action == null,
                "manual user switch-back during empty visit still enforces 120s backoff");

            // 5. Real confirmation card with switchBack=false MUST stay on TargetConv (no switch back!)
            CardView realCard = MakeCard("Execute tool", conv: TargetConv);
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 230.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 230.5, d);
            m.Tick(Snap(MakeWindow(selected: TargetConv, cards: new List<CardView> { realCard })), 231.0, d);
            Step press = m.Tick(Snap(MakeWindow(selected: TargetConv, cards: new List<CardView> { realCard })), 231.5, d);
            Check(press.Action != null && press.Action.Kind == ActionKind.Press, "presses real card");
            m.Tick(Snap(MakeWindow(selected: TargetConv)), 231.7, d);
            Step pressDone = m.Tick(Snap(MakeWindow(selected: TargetConv)), 232.1, d);
            Check(pressDone.Message != null && pressDone.Message.Contains("已确认卡片消失"), "confirms card gone");
            Step afterReal = m.Tick(Snap(MakeWindow(selected: TargetConv)), 233.5, d);
            Check(afterReal.Action == null && m.Idle, "switchBack=false stays on TargetConv when a real card was handled");

            // 6. Completion check that finds no step-limit prompt ALSO returns to Origin even when switchBack=false
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: true)), 300.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 500.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 504.6, d);
            Step compNav = m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 505.1, d);
            Check(compNav.Action != null && compNav.Action.Navigation.CompletionCheck, "starts completion check");
            m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: false)), 505.5, d);
            Step compDone = m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: false)), 509.1, d);
            Check(compDone.Message == "刚结束的会话无需继续，准备切回", "logs completion check return");
            Step compRet = m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: false)), 509.6, d);
            Check(compRet.Action != null && compRet.Action.Kind == ActionKind.Navigate && compRet.Action.Navigation.Returning,
                "completion check with no step-limit prompt switches back to Origin even when switchBack=false");
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 510.0, d);

            // 7. Approval pause (InProgress -> Attention -> InProgress) must NOT wipe _runningSince after 4.5s!
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: true)), 600.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true, targetInProgress: false)), 730.0, d); // paused at 130s
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true, targetInProgress: false)), 750.0, d); // paused for 20s (>4.5s)
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: false, targetInProgress: true)), 751.0, d); // resumed!
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 800.0, d); // finished at 200s total (>= 180s)
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 804.6, d);
            Step postPauseComp = m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 805.1, d);
            Check(postPauseComp.Action != null && postPauseComp.Action.Navigation.CompletionCheck,
                "run timer survives mid-run approval pause (Attention=true) without fragmenting below minRunSeconds");
        }

        private static byte[] RenderSyntheticPatch(int w, int h, byte bgR, byte bgG, byte bgB, string iconKind, double angleDeg)
        {
            byte[] buf = new byte[w * h * 4];
            double cx = w * 0.5, cy = h * 0.5;
            double radOffset = angleDeg * Math.PI / 180.0;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int off = (y * w + x) * 4;
                    byte r = bgR, g = bgG, b = bgB;
                    double dx = x - cx, dy = y - cy;
                    double dist = Math.Sqrt(dx * dx + dy * dy);

                    if (iconKind == "spinner")
                    {
                        if (dist >= 7.2 && dist <= 10.2)
                        {
                            double ang = Math.Atan2(dy, dx) - radOffset;
                            while (ang < 0) ang += 2 * Math.PI;
                            while (ang >= 2 * Math.PI) ang -= 2 * Math.PI;
                            if (ang <= 1.45 * Math.PI)
                            {
                                r = g = b = 140;
                            }
                        }
                    }
                    else if (iconKind == "pin" || iconKind == "dots")
                    {
                        if (Math.Abs(dx) <= 2.5 && Math.Abs(dy) <= 8.0)
                        {
                            r = g = b = 135;
                        }
                    }
                    else if (iconKind == "blue_dot")
                    {
                        if (dist <= 4.5)
                        {
                            r = 49; g = 134; b = 255;
                        }
                    }

                    buf[off] = b;
                    buf[off + 1] = g;
                    buf[off + 2] = r;
                    buf[off + 3] = 255;
                }
            }
            return buf;
        }

        private static void SpinnerPixelTrackerSimulation()
        {
            int pw = 50, ph = 40, rh = 48, stride = pw * 4;
            var state = new UiaSession.RowPatchState();
            bool att, prog;

            // 1. Rapid 45ms UIAObserver streaming bursts over 20 seconds (445 frames, 1.5s spinner period):
            //    Previously suffered "boiling frog" decay at 6.5s; must now stay continuously InProgress!
            for (int step = 0; step <= 445; step++)
            {
                double t = step * 0.045;
                double angle = (t / 1.5) * 360.0;
                byte[] frame = RenderSyntheticPatch(pw, ph, 255, 255, 255, "spinner", angle);
                UiaSession.EvaluatePatchBuffer(frame, stride, pw, ph, rh, state, false, false, t, out att, out prog);
                Check(!att, "spinner never triggers attention");
                if (t >= 0.40)
                {
                    Check(prog, "spinner stays continuously InProgress across 20s of 45ms bursts (failed at t=" + t + ")");
                }
            }

            // 2. Selection highlight switch (inactive white 255,255,255 <-> active 242,240,240) on a STATIC pin icon:
            //    Must NEVER trigger false InProgress!
            var pinState = new UiaSession.RowPatchState();
            byte[] pinWhite = RenderSyntheticPatch(pw, ph, 255, 255, 255, "pin", 0);
            byte[] pinSelected = RenderSyntheticPatch(pw, ph, 242, 240, 240, "pin", 0);
            UiaSession.EvaluatePatchBuffer(pinWhite, stride, pw, ph, rh, pinState, false, false, 1.0, out att, out prog);
            Check(!prog, "static pin frame 1 not inProgress");
            UiaSession.EvaluatePatchBuffer(pinSelected, stride, pw, ph, rh, pinState, true, false, 2.0, out att, out prog);
            Check(!prog, "selection bg shift white->active on static pin must NOT false-trigger inProgress");
            UiaSession.EvaluatePatchBuffer(pinWhite, stride, pw, ph, rh, pinState, false, false, 3.0, out att, out prog);
            Check(!prog, "selection bg shift active->white on static pin must NOT false-trigger inProgress");

            // 3. Hover grace holds active spinner briefly (<15s) but caps extension so parked cursor eventually expires
            byte[] hoverDots = RenderSyntheticPatch(pw, ph, 238, 238, 238, "dots", 0);
            UiaSession.EvaluatePatchBuffer(hoverDots, stride, pw, ph, rh, state, false, true, 22.0, out att, out prog);
            Check(prog, "short cursor hover preserves active spinner state");
            UiaSession.EvaluatePatchBuffer(hoverDots, stride, pw, ph, rh, state, false, true, 30.0, out att, out prog);
            Check(prog, "10s hover still within 15s cap from last real motion at t=20s");
            UiaSession.EvaluatePatchBuffer(hoverDots, stride, pw, ph, rh, state, false, true, 36.0, out att, out prog);
            Check(!prog, "parked cursor beyond 15s cap expires cleanly instead of holding InProgress forever");

            // 4. Blue attention dot immediately reports Attention=true, InProgress=false
            byte[] blueDot = RenderSyntheticPatch(pw, ph, 255, 255, 255, "blue_dot", 0);
            UiaSession.EvaluatePatchBuffer(blueDot, stride, pw, ph, rh, state, false, false, 37.0, out att, out prog);
            Check(att && !prog, "blue dot sets Attention=true and InProgress=false");
        }

        private static void AdaptiveMinRunThreshold()
        {
            var stats = new ContinueTimingStats
            {
                WindowSize = 5,
                MinSamples = 5,
                Ratio = 0.5,
                FloorSeconds = 180.0,
                CeilingSeconds = 900.0
            };
            for (int i = 0; i < 4; i++) stats.Record(1200.0);
            Check(Math.Abs(stats.EffectiveMinRunSeconds - 180.0) < 0.01, "under minSamples stays at floor");
            stats.Record(1200.0);
            Check(Math.Abs(stats.EffectiveMinRunSeconds - 600.0) < 0.01, "20m median yields 10m threshold");

            var outlier = new ContinueTimingStats { WindowSize = 5, MinSamples = 5, Ratio = 0.5, FloorSeconds = 180.0, CeilingSeconds = 900.0 };
            foreach (double v in new[] { 800.0, 800.0, 800.0, 800.0, 7200.0 }) outlier.Record(v);
            Check(Math.Abs(outlier.EffectiveMinRunSeconds - 400.0) < 0.01, "median resists single 2h outlier");
        }
    }
}
