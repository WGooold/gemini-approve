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
                Tuple.Create<string, Action>("completion check follows finished long background task once", CompletionCheckFollowFlow),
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
                ContinueMinRunSeconds = 180.0,
                ContinueCooldown = 5.0
            });

            Check(m.Tick(Snap(MakeWindow(targetInProgress: false)), 0.0, d).Action == null, "idle at startup does not switch");

            // Short 60s run (< 180s) is skipped
            m.Tick(Snap(MakeWindow(targetInProgress: true)), 10.0, d);
            m.Tick(Snap(MakeWindow(targetInProgress: false)), 70.0, d);
            Check(m.Tick(Snap(MakeWindow(targetInProgress: false)), 71.0, d).Action == null, "short run under minRunSeconds is skipped");

            // Long 220s run (>= 180s) finishes without attention badge -> triggers one-shot completion check
            m.Tick(Snap(MakeWindow(targetInProgress: true)), 100.0, d);
            m.Tick(Snap(MakeWindow(targetInProgress: false)), 320.0, d);
            Step nav = m.Tick(Snap(MakeWindow(targetInProgress: false)), 320.5, d);
            Check(nav.Action != null && nav.Action.Kind == ActionKind.Navigate &&
                  nav.Action.Navigation.CompletionCheck && nav.Action.Navigation.To == TargetConv,
                "switches to background task after long inProgress -> idle transition");

            // Arrives, sees step-limit prompt, sends continue, verifies, returns
            m.Tick(Snap(MakeWindow(selected: TargetConv, continuePrompt: prompt)), 321.0, d);
            Step send = m.Tick(Snap(MakeWindow(selected: TargetConv, continuePrompt: prompt)), 321.6, d);
            Check(send.Action != null && send.Action.Kind == ActionKind.SendContinue, "sends continue on finished background task");
            m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: true, isGenerating: true)), 321.8, d);
            Step conf = m.Tick(Snap(MakeWindow(selected: TargetConv, targetInProgress: true, isGenerating: true)), 322.2, d);
            Check(conf.RecordedContinueRun.HasValue && Math.Abs(conf.RecordedContinueRun.Value - 220.0) < 0.01,
                "records actual run duration on confirmed continue");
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
