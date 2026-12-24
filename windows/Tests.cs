using System;
using System.Collections.Generic;

namespace GeminiApprove
{
    public static class Tests
    {
        private const string SourceConv = "conv_source_1111";
        private const string TargetConv = "conv_target_2222";
        private const string OtherConv = "conv_other_3333";

        private static void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException("ASSERTION FAILED: " + label);
        }

        private static Snapshot Snap(params WindowView[] windows)
        {
            return new Snapshot { Windows = new List<WindowView>(windows) };
        }

        private static WindowView MakeWindow(
            int id = 1,
            string selected = SourceConv,
            bool complete = true,
            bool attention = false,
            bool approvalFlag = false,
            bool targetInProgress = false,
            bool draft = false,
            bool isGenerating = false,
            bool hasHumanPrompt = false,
            List<CardView> cards = null,
            ContinuePrompt continuePrompt = null)
        {
            return new WindowView
            {
                Id = id,
                Selection = selected,
                Complete = complete,
                ComposerEmpty = !draft,
                Rows = new List<RowView>
                {
                    new RowView { Id = SourceConv, Attention = false, ApprovalFlag = false, InProgress = false, Actionable = true, Returnable = true },
                    new RowView { Id = TargetConv, Attention = attention || approvalFlag, ApprovalFlag = approvalFlag, InProgress = targetInProgress, Actionable = true, Returnable = true },
                    new RowView { Id = OtherConv, Attention = false, ApprovalFlag = false, InProgress = false, Actionable = true, Returnable = true }
                },
                Cards = cards ?? new List<CardView>(),
                IsGenerating = isGenerating,
                HasHumanPrompt = hasHumanPrompt,
                ContinuePrompt = continuePrompt
            };
        }

        public static int Main(string[] args)
        {
            var suites = new List<Tuple<string, Action>>
            {
                Tuple.Create<string, Action>("auto-continue schedules, verifies, respects cooldown and guards", AutoContinueCoreFlow),
                Tuple.Create<string, Action>("Electron UIA chat-history detects real step-limit prompts & excludes thinking/user/normal text", ElectronHistoryContinueDetection),
                Tuple.Create<string, Action>("in-transcript ask_question / textarea never steals composer & scopes strictly to latest turn", TranscriptQuestionDomScoping),
                Tuple.Create<string, Action>("background attention badge follow dispatches auto-continue and switches back", BackgroundAttentionAutoContinueFlow),
                Tuple.Create<string, Action>("completion check follows finished long background task once & resists spinner dropouts", CompletionCheckFollowFlow),
                Tuple.Create<string, Action>("switchBack=false preserves empty-visit backoff ladder & restores origin on false alarms", EmptyVisitBackoffAndFalseAlarmReturn),
                Tuple.Create<string, Action>("ask_question mutes while blue-dot persists & unmutes on fast <2.75s replies without deadlock", HumanQuestionMuteAndFastReplyUnmute),
                Tuple.Create<string, Action>("active trips & verifications survive missing-hwnd and unobserved-window UIA blips", ActiveStateWindowGraceAndUnobservedSurvival),
                Tuple.Create<string, Action>("auto-continue enforces 30-min (1800s) run floor & rejects human-prerequisite prompts", AutoContinueEnforces30MinFloorAndRejectsHumanPrerequisites),
                Tuple.Create<string, Action>("auto-continue attaches connected @MCP capsules (Orbis MCC / WIN / Workstation) & merges live chat chips", AutoContinueAttachesConnectedMcpHandles),
                Tuple.Create<string, Action>("spinner pixel tracker resists 45ms bursts, selection bg tint shifts, and unbounded hover", SpinnerPixelTrackerSimulation),
                Tuple.Create<string, Action>("adaptive minRunSeconds uses bounded sliding-window median", AdaptiveMinRunThreshold)
            };

            foreach (var suite in suites)
            {
                suite.Item2();
                Console.WriteLine("PASS " + suite.Item1);
            }
            Console.WriteLine(suites.Count + " tests passed");
            return 0;
        }

        private static void AutoContinueCoreFlow()
        {
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 0.5 };
            var m = new ApprovalMachine(new MachineOptions
            {
                AutoContinue = true,
                ContinueMinRunSeconds = 0.0,
                ContinueMaxMinRunSeconds = 0.0,
                ContinueMessage = "继续",
                ContinueCooldown = 20.0,
                ContinueMaxConsecutive = 2
            });

            var scope = new Scope(1, SourceConv);
            var prompt1 = new ContinuePrompt(scope, new List<string> { "已达到单轮步数上限，请回复“继续”。" });

            // Draft in composer blocks auto-continue
            Check(m.Tick(Snap(MakeWindow(draft: true, continuePrompt: prompt1)), 0.0, d).Action == null,
                "draft in composer blocks auto-continue");

            // Empty composer schedules and dispatches SendContinue
            m.Tick(Snap(MakeWindow(continuePrompt: prompt1)), 1.0, d);
            Step send1 = m.Tick(Snap(MakeWindow(continuePrompt: prompt1)), 1.6, d);
            Check(send1.Action != null && send1.Action.Kind == ActionKind.SendContinue && send1.Action.Continue.Message == "继续",
                "dispatches SendContinue");

            // Missing-window 1-frame blip right after SendContinue must NOT abort VerifyingContinue!
            Check(m.Tick(new Snapshot { Windows = new List<WindowView>() }, 1.75, d).Message == null,
                "1-frame missing hwnd during VerifyingContinue waits instead of resetting");

            m.Tick(Snap(MakeWindow(isGenerating: true)), 1.9, d);
            Step done1 = m.Tick(Snap(MakeWindow(isGenerating: true)), 2.3, d);
            Check(done1.Message != null && done1.Message.Contains("连续第 1 次"), "confirms first continue");

            // Cooldown blocks immediate re-trigger on a second prompt
            var prompt2 = new ContinuePrompt(scope, new List<string> { "达到最大步数，回复「继续」以继续执行。" });
            Check(m.Tick(Snap(MakeWindow(continuePrompt: prompt2)), 10.0, d).Action == null, "cooldown blocks early re-send");

            // After 20s cooldown, second consecutive continue succeeds
            m.Tick(Snap(MakeWindow(continuePrompt: prompt2)), 25.0, d);
            Step send2 = m.Tick(Snap(MakeWindow(continuePrompt: prompt2)), 25.6, d);
            Check(send2.Action != null && send2.Action.Kind == ActionKind.SendContinue, "dispatches second continue after cooldown");
            m.Tick(Snap(MakeWindow(isGenerating: true)), 25.8, d);
            m.Tick(Snap(MakeWindow(isGenerating: true)), 26.2, d);

            // Third consecutive continue is blocked by ContinueMaxConsecutive = 2
            var prompt3 = new ContinuePrompt(scope, new List<string> { "本轮步数触顶，请发送“继续”。" });
            m.Tick(Snap(MakeWindow(continuePrompt: prompt3)), 55.0, d);
            Check(m.Tick(Snap(MakeWindow(continuePrompt: prompt3)), 55.7, d).Action == null,
                "maxConsecutive blocks unbounded continue loop");
        }

        private static void ElectronHistoryContinueDetection()
        {
            var policy = new LabelPolicy();
            policy.AutoContinue.Enabled = true;

            Check(policy.AutoContinue.MatchesContinuePrompt(new List<string>
            {
                "本轮工具调用已达到步数上限，请直接回复「继续」完成剩余部署。"
            }), "matches real Chinese step-limit prompt");

            Check(policy.AutoContinue.MatchesContinuePrompt(new List<string>
            {
                "I hit the tool step limit for this turn. Please reply \"continue\" to finish."
            }), "matches real English step-limit prompt");

            Check(!policy.AutoContinue.MatchesContinuePrompt(new List<string>
            {
                "当后台会话结束但没发现步数上限时，服务会自动切回原会话，不会误发送“继续”。"
            }), "excludes meta/negated explanation about step-limit feature");

            Check(!policy.AutoContinue.MatchesContinuePrompt(new List<string>
            {
                "这次乱切页面的原因是侧边栏蓝点退避被重置，我已经定位了根因。"
            }), "excludes normal technical answer");
        }

        private static InterfaceNode Node(
            int key,
            string controlType,
            string className = "",
            string name = "",
            string value = null,
            string automationId = "",
            bool actionable = true,
            bool selected = false,
            params InterfaceNode[] children)
        {
            var n = new InterfaceNode
            {
                Key = key,
                ControlType = controlType,
                ClassName = className,
                Name = name,
                Value = value,
                AutomationId = automationId,
                Actionable = actionable,
                Selected = selected
            };
            if (children != null) n.Children.AddRange(children);
            return n;
        }

        private static void TranscriptQuestionDomScoping()
        {
            var policy = new LabelPolicy();
            policy.AutoContinue.Enabled = true;
            string chatUrl = InterfaceModel.ConversationUrlPrefix + "c111";

            // Case 1: Latest turn has an ask_question free-text <textarea> BEFORE the bottom .ql-editor composer.
            // The in-transcript textarea MUST NOT steal ComposerKey, and HasHumanPrompt MUST be true!
            InterfaceNode docWithLatestQuestion = Node(1, "Document", "", "Gemini", chatUrl, "", true, false,
                Node(2, "Navigation", "bard-sidenav", "", null, "", true, false,
                    Node(3, "Hyperlink", "is-active", "Chat 1", chatUrl, "", true, true)
                ),
                Node(10, "Group", "chat-history", "", null, "", true, false,
                    Node(11, "Group", "conversation-container", "", null, "", true, false,
                        Node(12, "Group", "user-query-bubble", "", null, "user-query-content-1", true, false,
                            Node(13, "Text", "", "帮我配置分支")
                        ),
                        Node(14, "Group", "response-container", "", null, "", true, false,
                            Node(15, "Group", "markdown-main-panel", "", null, "model-response-message-content-1", true, false,
                                Node(16, "Text", "", "请选择安装分支（如已达到步数上限请回复“继续”）：")
                            ),
                            Node(17, "Group", "question-card input-area text-input-field", "", null, "", true, false,
                                Node(18, "Edit", "cdk-textarea-autosize textarea", "自由输入", "", "", true, false),
                                Node(19, "Button", "", "提交", null, "", true, false)
                            )
                        )
                    )
                ),
                Node(30, "Group", "input-area text-input-field", "", null, "", true, false,
                    Node(31, "Edit", "ql-editor ql-blank", "", "", "", true, false),
                    Node(32, "Button", "", "发送", null, "send_button", true, false)
                )
            );

            InterpretedWindow iw1 = InterfaceModel.Interpret(docWithLatestQuestion, 100, true, policy);
            Check(iw1.ComposerKey == 31, "bottom ql-editor remains ComposerKey even when chat-history contains an earlier <textarea>");
            Check(iw1.SendButtonKey == 32, "in-transcript 提交 button does not pollute bottom SendButtonKey");
            Check(iw1.View.HasHumanPrompt, "latest-turn ask_question sets HasHumanPrompt=true");
            Check(iw1.View.ContinuePrompt == null, "HasHumanPrompt suppresses false step-limit ContinuePrompt");

            // Case 2: Turn 1 had an ask_question (still on-screen!), user answered it, and Turn 2 hits a real step-limit stop
            // (plus a single stray checkbox in Turn 2). Historical Turn 1 MUST NOT set HasHumanPrompt!
            InterfaceNode docWithHistoricalQuestion = Node(1, "Document", "", "Gemini", chatUrl, "", true, false,
                Node(2, "Navigation", "bard-sidenav", "", null, "", true, false,
                    Node(3, "Hyperlink", "is-active", "Chat 1", chatUrl, "", true, true)
                ),
                Node(10, "Group", "chat-history", "", null, "", true, false,
                    Node(11, "Group", "conversation-container", "", null, "", true, false,
                        Node(12, "Group", "response-container", "", null, "", true, false,
                            Node(17, "Group", "ask-question", "", null, "", true, false,
                                Node(18, "Edit", "textarea", "旧提问输入框", "", "", true, false),
                                Node(19, "Button", "", "提交", null, "", true, false),
                                Node(20, "RadioButton", "", "选项A", null, "", true, false)
                            )
                        )
                    ),
                    Node(21, "Group", "conversation-container", "", null, "", true, false,
                        Node(22, "Group", "user-query-bubble", "", null, "user-query-content-2", true, false,
                            Node(23, "Text", "", "选 A，继续部署")
                        ),
                        Node(24, "Group", "response-container", "", null, "", true, false,
                            Node(25, "Group", "markdown-main-panel", "", null, "model-response-message-content-2", true, false,
                                Node(26, "Text", "", "已达到单轮步数上限，请直接回复「继续」。"),
                                Node(27, "CheckBox", "", "单个普通复选框", null, "", true, false)
                            )
                        )
                    )
                ),
                Node(30, "Group", "input-area text-input-field", "", null, "", true, false,
                    Node(31, "Edit", "ql-editor ql-blank", "", "", "", true, false),
                    Node(32, "Button", "", "发送", null, "send_button", true, false)
                )
            );

            InterpretedWindow iw2 = InterfaceModel.Interpret(docWithHistoricalQuestion, 100, true, policy);
            Check(!iw2.View.HasHumanPrompt, "historical Turn-1 ask_question & single stray checkbox do not set HasHumanPrompt on Turn 2");
            Check(iw2.View.ContinuePrompt != null, "real step-limit prompt on Turn 2 still triggers ContinuePrompt");

            // Case 3: Gemini hides bottom composer while ask_question multi-select (>=2 CheckBoxes) is active
            InterfaceNode docHiddenComposerQuestion = Node(1, "Document", "", "Gemini", chatUrl, "", true, false,
                Node(2, "Navigation", "bard-sidenav", "", null, "", true, false,
                    Node(3, "Hyperlink", "is-active", "Chat 1", chatUrl, "", true, true)
                ),
                Node(10, "Group", "chat-history", "", null, "", true, false,
                    Node(11, "Group", "conversation-container", "", null, "", true, false,
                        Node(14, "Group", "response-container", "", null, "", true, false,
                            Node(15, "CheckBox", "", "选项 1", null, "", true, false),
                            Node(16, "CheckBox", "", "选项 2", null, "", true, false)
                        )
                    )
                )
            );
            InterpretedWindow iw3 = InterfaceModel.Interpret(docHiddenComposerQuestion, 100, true, policy);
            Check(iw3.ComposerKey == null && iw3.View.HasHumanPrompt,
                "detects multi-select ask_question even when Gemini hides the bottom composer");

            // Case 4: User actively editing their own prior query inside <user-query> blocks ComposerEmpty without marking HasHumanPrompt
            InterfaceNode docEditingUserQuery = Node(1, "Document", "", "Gemini", chatUrl, "", true, false,
                Node(2, "Navigation", "bard-sidenav", "", null, "", true, false,
                    Node(3, "Hyperlink", "is-active", "Chat 1", chatUrl, "", true, true)
                ),
                Node(10, "Group", "chat-history", "", null, "", true, false,
                    Node(11, "Group", "conversation-container", "", null, "", true, false,
                        Node(12, "Group", "user-query-bubble", "", null, "user-query-content-1", true, false,
                            Node(13, "Edit", "textarea", "修改问题", "修改中", "", true, false),
                            Node(14, "Button", "", "提交", null, "", true, false)
                        ),
                        Node(15, "Group", "response-container", "", null, "", true, false,
                            Node(16, "Group", "markdown-main-panel", "", null, "model-response-message-content-1", true, false,
                                Node(17, "Text", "", "已达到步数上限，请回复“继续”。")
                            )
                        )
                    )
                ),
                Node(30, "Group", "input-area text-input-field", "", null, "", true, false,
                    Node(31, "Edit", "ql-editor ql-blank", "", "", "", true, false)
                )
            );
            InterpretedWindow iw4 = InterfaceModel.Interpret(docEditingUserQuery, 100, true, policy);
            Check(!iw4.View.HasHumanPrompt && !iw4.View.ComposerEmpty,
                "editing user's own query blocks ComposerEmpty without falsely marking HasHumanPrompt");
        }

        private static void BackgroundAttentionAutoContinueFlow()
        {
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 0.5 };
            var m = new ApprovalMachine(new MachineOptions
            {
                Follow = true,
                FollowMinRunSeconds = 0.0,
                SwitchBack = true,
                AutoContinue = true,
                ContinueMinRunSeconds = 0.0,
                ContinueMaxMinRunSeconds = 0.0
            });

            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 0.0, d);
            Step nav = m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 0.5, d);
            Check(nav.Action != null && nav.Action.Kind == ActionKind.Navigate && nav.Action.Navigation.To == TargetConv,
                "navigates to background attention row");

            var targetScope = new Scope(1, TargetConv);
            var prompt = new ContinuePrompt(targetScope, new List<string> { "已达到步数上限，请回复“继续”。" });
            m.Tick(Snap(MakeWindow(selected: TargetConv, continuePrompt: prompt)), 1.0, d);
            Step send = m.Tick(Snap(MakeWindow(selected: TargetConv, continuePrompt: prompt)), 1.6, d);
            Check(send.Action != null && send.Action.Kind == ActionKind.SendContinue, "sends continue on target");
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 1.8, d);
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 2.2, d);
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 3.0, d);
            Step ret = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 3.5, d);
            Check(ret.Action != null && ret.Action.Kind == ActionKind.Navigate && ret.Action.Navigation.Returning,
                "returns to Origin when switchBack=true");
        }

        private static void CompletionCheckFollowFlow()
        {
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 0.5 };
            var m = new ApprovalMachine(new MachineOptions
            {
                Follow = true,
                SwitchBack = false,
                AutoContinue = true,
                CheckOnComplete = true,
                CompletionConfirmSeconds = 4.5,
                ContinueMinRunSeconds = 180.0
            });

            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: true)), 0.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 200.0, d);
            Check(m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 203.0, d).Action == null,
                "ignores <4.5s spinner dropout");
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: true)), 203.5, d);

            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 220.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 224.6, d);
            Step nav = m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 225.1, d);
            Check(nav.Action != null && nav.Action.Navigation.CompletionCheck, "follows confirmed completion");
        }

        private static void EmptyVisitBackoffAndFalseAlarmReturn()
        {
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 0.5 };
            var m = new ApprovalMachine(new MachineOptions
            {
                Follow = true,
                FollowMinRunSeconds = 0.0,
                SwitchBack = false,
                FollowCooldown = 120.0,
                FollowIdleBackoff = 600.0,
                EmptyVisitLadder = new[] { 30.0, 60.0, 120.0, 600.0 },
                AutoContinue = true,
                CheckOnComplete = false
            });

            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 0.0, d);
            Step nav1 = m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 0.5, d);
            Check(nav1.Action != null && nav1.Action.Navigation.To == TargetConv, "follows attention badge");

            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 1.0, d);
            Step empty1 = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 2.6, d);
            Check(empty1.Message != null && empty1.Message.Contains("30 秒后再看"), "30s first ladder step");
            Step ret1 = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 2.8, d);
            Check(ret1.Action != null && ret1.Action.Navigation.Returning && ret1.Action.Navigation.To == SourceConv,
                "restores Origin on false alarm");
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: false)), 3.1, d);

            m.Tick(new Snapshot { Windows = new List<WindowView>() }, 8.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: false)), 10.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 15.0, d);
            Check(m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 15.6, d).Action == null,
                "30s ladder survives UIA blip and unread dot clear");

            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 34.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 34.5, d);
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 35.0, d);
            Step empty2 = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 36.6, d);
            Check(empty2.Message != null && empty2.Message.Contains("60 秒后再看"), "escalates to 60s");
        }

        private static void HumanQuestionMuteAndFastReplyUnmute()
        {
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 0.5 };
            var m = new ApprovalMachine(new MachineOptions
            {
                Follow = true,
                FollowMinRunSeconds = 0.0,
                SwitchBack = false,
                AutoContinue = true
            });

            WindowView withPseudoRow = MakeWindow(selected: SourceConv, attention: false);
            withPseudoRow.Rows.Add(new RowView { Id = "route:/app", Attention = true, Actionable = true, Returnable = true });
            m.Tick(Snap(withPseudoRow), 0.0, d);
            Check(m.Tick(Snap(withPseudoRow), 0.6, d).Action == null, "never follows route: pseudo-rows");

            WindowView unreturnableOrigin = MakeWindow(selected: "conv_unlisted", attention: true);
            m.Tick(Snap(unreturnableOrigin), 1.0, d);
            Check(m.Tick(Snap(unreturnableOrigin), 1.6, d).Action == null, "never leaves unreturnable Origin");

            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 2.0, d);
            Step nav = m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 2.5, d);
            Check(nav.Action != null && nav.Action.Navigation.To == TargetConv, "peeks TargetConv once");

            WindowView targetQ = MakeWindow(selected: TargetConv, isGenerating: false, hasHumanPrompt: true);
            targetQ.Rows[0].Actionable = false;
            targetQ.Rows[0].Returnable = true;
            m.Tick(Snap(targetQ), 2.8, d);
            Step mutedStep = m.Tick(Snap(targetQ), 3.05, d);
            Check(mutedStep.MutedConversationsChanged && m.MutedConversations.Contains(TargetConv),
                "mutes TargetConv on ask_question in 0.20s");

            WindowView targetReturning = MakeWindow(selected: TargetConv, isGenerating: false, hasHumanPrompt: false);
            targetReturning.Rows[0].Actionable = false;
            targetReturning.Rows[0].Returnable = true;
            Step ret = m.Tick(Snap(targetReturning), 3.25, d);
            Check(ret.Action != null && ret.Action.Navigation.Returning && m.MutedConversations.Contains(TargetConv),
                "returns to offscreen Origin and keeps TargetConv muted during ReturnScheduled");
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 4.5, d);
            Check(m.MutedConversations.Contains(TargetConv), "remains muted after returning to Origin");

            foreach (double t in new[] { 30.0, 180.0, 900.0, 3600.0 })
            {
                m.Tick(Snap(MakeWindow(selected: SourceConv, complete: false, attention: false)), t - 20.0, d);
                m.Tick(Snap(MakeWindow(selected: SourceConv, complete: false, attention: false)), t - 2.0, d);
                m.Tick(Snap(MakeWindow(selected: SourceConv, complete: true, attention: true)), t, d);
                Check(m.Tick(Snap(MakeWindow(selected: SourceConv, complete: true, attention: true)), t + 0.6, d).Action == null,
                    "stays muted across incomplete snapshots & persistent blue dot at t=" + t);
            }

            var restartedA = new ApprovalMachine(
                new MachineOptions { Follow = true, SwitchBack = false, AutoContinue = true },
                null,
                new[] { TargetConv, "route:/app", "doc:Gemini" });
            Check(restartedA.MutedConversations.Count == 1 && restartedA.MutedConversations[0] == TargetConv,
                "constructor filters out pseudo-IDs from persisted muted list");

            restartedA.Tick(Snap(MakeWindow(selected: TargetConv, hasHumanPrompt: true)), 10.0, d);
            restartedA.Tick(Snap(MakeWindow(selected: TargetConv, hasHumanPrompt: true)), 12.0, d);
            Check(restartedA.MutedConversations.Contains(TargetConv), "stays muted while user views unanswered question");

            restartedA.Tick(Snap(MakeWindow(selected: TargetConv, hasHumanPrompt: false)), 13.0, d);
            Step unmuteA = restartedA.Tick(Snap(MakeWindow(selected: TargetConv, hasHumanPrompt: false)), 14.2, d);
            Check(unmuteA.MutedConversationsChanged && restartedA.MutedConversations.Count == 0,
                "fast <2.75s reply while selected unmutes cleanly without deadlock");

            var restartedB = new ApprovalMachine(
                new MachineOptions { Follow = true, SwitchBack = false, AutoContinue = true },
                null,
                new[] { TargetConv });
            restartedB.Tick(Snap(MakeWindow(selected: SourceConv, complete: true, attention: false)), 50.0, d);
            Check(restartedB.MutedConversations.Contains(TargetConv), "still muted before 15s clear window");
            Step unmuteB = restartedB.Tick(Snap(MakeWindow(selected: SourceConv, complete: true, attention: false)), 65.5, d);
            Check(unmuteB.MutedConversationsChanged && restartedB.MutedConversations.Count == 0,
                "15s of confirmed absent blue dot unmutes cleanly so future cards are followed");
        }

        private static void ActiveStateWindowGraceAndUnobservedSurvival()
        {
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 0.5 };
            var m = new ApprovalMachine(new MachineOptions
            {
                Follow = true,
                FollowMinRunSeconds = 0.0,
                SwitchBack = false,
                AutoContinue = true
            });

            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 0.0, d);
            Step nav = m.Tick(Snap(MakeWindow(selected: SourceConv, attention: true)), 0.5, d);
            Check(nav.Action != null && nav.Action.Navigation.To == TargetConv, "dispatches navigate to TargetConv");

            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 1.0, d);

            Check(m.Tick(new Snapshot { Windows = new List<WindowView>() }, 2.6, d).Action == null,
                "Visiting survives 1-frame missing hwnd past QuietUntil");
            var unobserved = new WindowView
            {
                Id = 1,
                Selection = null,
                Complete = false,
                Rows = new List<RowView>(),
                Cards = new List<CardView>()
            };
            Check(m.Tick(Snap(unobserved), 2.8, d).Action == null,
                "Visiting waits through UnobservedWindow past QuietUntil instead of stranding user");

            Step recovered = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 3.0, d);
            Check(recovered.Message != null && recovered.Message.Contains("秒后再看"),
                "Visiting completes cleanly once snapshot is readable again");
            Step ret = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 3.2, d);
            Check(ret.Action != null && ret.Action.Kind == ActionKind.Navigate &&
                  ret.Action.Navigation.Returning && ret.Action.Navigation.To == SourceConv,
                "still switches back to Origin after surviving UnobservedWindow");
        }

        private static byte[] RenderSyntheticPatch(int w, int h, byte bgR, byte bgG, byte bgB, string iconKind, double angleDeg)
        {
            byte[] buf = new byte[w * h * 4];
            double cx = w * 0.5;
            double cy = h * 0.5;
            double rad = angleDeg * Math.PI / 180.0;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int off = (y * w + x) * 4;
                    byte r = bgR, g = bgG, b = bgB;
                    double dx = x - cx;
                    double dy = y - cy;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    if (iconKind == "dot" && dist <= 4.2)
                    {
                        r = 0x31; g = 0x86; b = 0xFF;
                    }
                    else if (iconKind == "spinner" && dist >= 4.5 && dist <= 7.2)
                    {
                        double a = Math.Atan2(dy, dx) - rad;
                        while (a < 0) a += 2 * Math.PI;
                        while (a >= 2 * Math.PI) a -= 2 * Math.PI;
                        if (a <= 4.2)
                        {
                            r = 185; g = 190; b = 198;
                        }
                    }
                    else if (iconKind == "flag_orange" || iconKind == "flag_blue")
                    {
                        byte fr = iconKind == "flag_orange" ? (byte)0xFE : (byte)0x31;
                        byte fg = iconKind == "flag_orange" ? (byte)0x4A : (byte)0x86;
                        byte fb = iconKind == "flag_orange" ? (byte)0x00 : (byte)0xFF;
                        int x0 = (w - 15) / 2;
                        int y0 = (h - 19) / 2;
                        int lx = x - x0;
                        int ly = y - y0;
                        if (lx >= 0 && lx < 15 && ly >= 0 && ly < 19)
                        {
                            bool pole = lx <= 1 && ly >= 1;
                            bool topBar = (ly == 1 && lx <= 7) || (ly == 2 && lx <= 14);
                            bool rightEdge = lx >= 13 && ly >= 2 && ly <= 12;
                            bool bottomBar = (ly == 11 && lx <= 7) || (ly == 12 && lx <= 14) || (ly == 13 && lx >= 7 && lx <= 12);
                            if (pole || topBar || rightEdge || bottomBar)
                            {
                                r = fr; g = fg; b = fb;
                            }
                        }
                    }
                    else if (iconKind == "clipped_dot")
                    {
                        if (Math.Abs(dx) <= 5.5 && dy >= -1.5 && dy <= 1.5)
                        {
                            r = 0x31; g = 0x86; b = 0xFF;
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
            var state = new UiaSession.RowPatchState();
            bool att, spin;

            double angle = 0.0;
            bool everSpinning = false;
            for (int step = 0; step < 20; step++)
            {
                double t = step * 0.045;
                angle += 16.2;
                byte[] frame = RenderSyntheticPatch(32, 28, 30, 31, 34, "spinner", angle);
                UiaSession.EvaluatePatchBuffer(frame, 32 * 4, 32, 28, 36, state, false, false, t, out att, out spin);
                Check(!att, "monochrome spinner is not misclassified as blue attention dot");
                if (spin) everSpinning = true;
            }
            Check(everSpinning, "anchor-frame tracker detects rotating spinner even under 45ms burst polling");

            var staticState = new UiaSession.RowPatchState();
            byte[] static1 = RenderSyntheticPatch(32, 28, 30, 31, 34, "spinner", 0.0);
            byte[] staticSelected = RenderSyntheticPatch(32, 28, 48, 52, 62, "spinner", 0.0);
            UiaSession.EvaluatePatchBuffer(static1, 32 * 4, 32, 28, 36, staticState, false, false, 10.0, out att, out spin);
            UiaSession.EvaluatePatchBuffer(staticSelected, 32 * 4, 32, 28, 36, staticState, true, false, 11.0, out att, out spin);
            Check(!spin, "selection background tint change does not trigger false spinner motion");

            bool flag;
            byte[] blueDot = RenderSyntheticPatch(32, 28, 30, 31, 34, "dot", 0.0);
            UiaSession.EvaluatePatchBuffer(blueDot, 32 * 4, 32, 28, 36, state, false, false, 20.0, out att, out flag, out spin);
            Check(att && !flag && !spin, "unread blue round dot sets Attention=true and ApprovalFlag=false");

            byte[] blueDotLight = RenderSyntheticPatch(44, 40, 255, 255, 255, "dot", 0.0);
            UiaSession.EvaluatePatchBuffer(blueDotLight, 44 * 4, 44, 40, 48, state, false, false, 21.0, out att, out flag, out spin);
            Check(att && !flag && !spin, "1.5x light-theme unread blue dot keeps ApprovalFlag=false");

            byte[] clippedDot = RenderSyntheticPatch(44, 40, 255, 255, 255, "clipped_dot", 0.0);
            UiaSession.EvaluatePatchBuffer(clippedDot, 44 * 4, 44, 40, 48, state, false, false, 22.0, out att, out flag, out spin);
            Check(!flag, "scroll-clipped blue dot fragment is never misclassified as approval flag");

            byte[] orangeFlagLight = RenderSyntheticPatch(44, 40, 255, 255, 255, "flag_orange", 0.0);
            UiaSession.EvaluatePatchBuffer(orangeFlagLight, 44 * 4, 44, 40, 48, state, false, false, 23.0, out att, out flag, out spin);
            Check(att && flag && !spin, "live 1.5x #FE4A00 pending-confirmation flag sets ApprovalFlag=true");

            byte[] orangeFlagDark = RenderSyntheticPatch(44, 40, 30, 31, 34, "flag_orange", 0.0);
            UiaSession.EvaluatePatchBuffer(orangeFlagDark, 44 * 4, 44, 40, 48, state, false, false, 24.0, out att, out flag, out spin);
            Check(att && flag && !spin, "dark-theme pending-confirmation flag sets ApprovalFlag=true");

            byte[] blueFlagShape = RenderSyntheticPatch(44, 40, 30, 31, 34, "flag_blue", 0.0);
            UiaSession.EvaluatePatchBuffer(blueFlagShape, 44 * 4, 44, 40, 48, state, false, false, 25.0, out att, out flag, out spin);
            Check(att && flag && !spin, "hollow Material flag silhouette sets ApprovalFlag=true even if colored blue");
        }

        private static void AutoContinueEnforces30MinFloorAndRejectsHumanPrerequisites()
        {
            var policy = new LabelPolicy();
            policy.AutoContinue.Enabled = true;

            // 1. Human-prerequisite prompts ("先勾选/打开 XXX，然后回复“继续”") and @MCP capsule requests MUST NOT match!
            Check(!policy.AutoContinue.MatchesContinuePrompt(new List<string>
            {
                "解除阻塞方式（二选一）：",
                "1. 在当前对话中重新勾选/挂载 Orbis Workstation MCP（或确认 Mac mini 上 Orbis Host 的 MCP 授权未暂停），然后回复“继续”，我即可直接在 Mac mini 上运行并修绿测试。"
            }), "rejects MCP mount prerequisite '然后回复“继续”'");

            Check(!policy.AutoContinue.MatchesContinuePrompt(new List<string>
            {
                "在 Mac mini 上打开 系统设置 → 通用 → 共享 → 远程登录 → 打开「允许远程用户完全磁盘访问」。打开后直接回复“继续”，我就能立刻通过 SSH 跑测试。"
            }), "rejects system settings prerequisite '打开后直接回复“继续”'");

            Check(!policy.AutoContinue.MatchesContinuePrompt(new List<string>
            {
                "1. 让我继续自动跑完测试、热更新与 Git 提交：直接回复 @Orbis MCC 继续（输入 @ 点选弹出菜单里的 Orbis MCC 胶囊即可）。"
            }), "rejects @MCP mention reply requirement");

            // 2. Real multi-item closing summary where step-limit header is ~500 chars above final '回复“继续”' MUST match!
            Check(policy.AutoContinue.MatchesContinuePrompt(new List<string>
            {
                "### 待执行的最后收尾动作（本轮步数已达上限，下一条消息输入“继续”即可自动跑完并提交）",
                "1. 同步单测与构建产物：将正则修正同步至工作树，并移除跨平台符号引用后重跑 swift test 与 Android 单测（首次分发包已完成下载）。",
                "2. 热更新本地运行环境：执行 npm run build，将编译后的产物同步至运行目录，并保留现有配置更新浏览器扩展目录（随后刷新并重启即可生效）。",
                "3. 独立终审与 Git 提交：执行独立代码审查确认零可达缺陷后提交至特性分支并推送归档。",
                "回复“继续”即可立即完成上述最后构建部署、双端测试收敛与提交。"
            }), "accepts real step-limit header ~500 chars above closing continuation instruction");

            // 3. Default MachineOptions MUST enforce >= 1800s (30 minutes) observed run duration on ALL auto-continues!
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 0.5 };
            var m = new ApprovalMachine(new MachineOptions
            {
                Follow = true,
                SwitchBack = false,
                AutoContinue = true
            });
            Check(Math.Abs(m.EffectiveMinRunSeconds - 1800.0) < 0.01, "default minRunSeconds floor is 1800s (30 min)");

            var fgScope = new Scope(1, SourceConv);
            var fgPrompt = new ContinuePrompt(fgScope, new List<string> { "本轮步数已达上限，请直接回复「继续」。" });

            // 3a. 195s (3m15s) foreground run (< 30 min) MUST NOT trigger auto-continue!
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: true)), 0.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: false, continuePrompt: fgPrompt)), 195.0, d);
            Check(m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: false, continuePrompt: fgPrompt)), 196.0, d).Action == null,
                "195s (<30min) foreground run never auto-sends continue");

            // 3b. 1790s (29m50s < 30 min) background run that lights up Attention MUST NOT EVEN SWITCH TABS,
            //     AND sitting unread with a blue dot for another 40 minutes (idle wall clock > 69 min!) MUST NOT mature into >=30min!
            var bgScope = new Scope(1, TargetConv);
            var bgPrompt = new ContinuePrompt(bgScope, new List<string> { "本轮步数已达上限，请直接回复「继续」。" });
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: true)), 200.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, attention: true)), 1990.0, d); // 1790s active < 1800s
            Step noNavShort = m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, attention: true)), 1990.6, d);
            Check(noNavShort.Action == null, "1790s (<30min) background run never switches tabs on blue dot");
            Check(m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, attention: true)), 4400.0, d).Action == null &&
                  Math.Abs(m.GetObservedRunDuration(bgScope, 4400.0) - 1790.0) < 0.01,
                "idle unread blue dot freezes run duration at 1790s and never hijacks screen 40min later");

            // If a brand-new user prompt starts on TargetConv WITHOUT any approval card (e.g. sent from mobile/web or fast-pasted
            // between polls after sitting unread on blue dot!), it MUST reset _runningSince to 0s rather than inheriting 1790s:
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: true)), 4405.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, attention: true)), 4465.0, d); // new 60s turn < 1800s!
            Check(m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, attention: true)), 4465.7, d).Action == null &&
                  Math.Abs(m.GetObservedRunDuration(bgScope, 4465.7) - 60.0) < 0.01,
                "new 60s prompt after unread 1790s turn resets stopwatch to 60s instead of leaking 1790+60=1850s");

            // Whereas if TargetConv ran 60s (4405..4465), paused on a REAL confirmation card that was viewed & approved at 4500,
            // and then ran another 1760s (4501..6261 -> 60s + 1760s = 1820s active >= 1800s, excluding the 36s card wait!),
            // it DOES preserve pre-card active duration and allows Follow:
            var bgCardId = new CardID(bgScope, new List<string> { "Allow Orbis WIN tool execution?" });
            var bgCard = new CardView { Id = bgCardId, Approval = new Approval(bgCardId, "在此对话中允许") };
            m.Tick(Snap(MakeWindow(selected: TargetConv, cards: new List<CardView> { bgCard })), 4500.0, d);
            Step bgCardPress = m.Tick(Snap(MakeWindow(selected: TargetConv, cards: new List<CardView> { bgCard })), 4500.6, d);
            Check(bgCardPress.Action != null && bgCardPress.Action.Kind == ActionKind.Press,
                "clicking into paused <30min background chat immediately auto-approves its visible card");
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 4501.0, d);
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 4501.5, d);
            // User switches back to SourceConv while TargetConv runs 1760s more (total active = 60 + 1760 = 1820s >= 1800s):
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: true)), 4502.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, attention: true)), 6261.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, attention: true)), 6261.1, d);
            Step navLongBg = m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, attention: true)), 6261.7, d);
            Check(navLongBg.Action != null && navLongBg.Action.Kind == ActionKind.Navigate && navLongBg.Action.Navigation.To == TargetConv,
                "1820s (60s pre-card + 1760s post-card >=30min active) background run IS allowed to switch tabs");
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: false)), 6262.0, d); // normal finished reply (no card, no prompt)
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: false)), 6263.5, d); // mutes & consumes 1820s duration
            Step retAfterNormal = m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: false)), 6263.7, d);
            Check(retAfterNormal.Action != null && retAfterNormal.Action.Navigation.Returning, "returns to Origin");
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: false)), 6264.1, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, attention: false)), 6280.0, d); // 15s clears mute
            // Later short 5s background turn on TargetConv with UNREAD BLUE DOT (approvalFlag=false) NEVER switches tabs:
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: true)), 6285.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, attention: true, approvalFlag: false)), 6290.0, d); // 5s < 1800s
            Check(m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, attention: true, approvalFlag: false)), 6290.6, d).Action == null &&
                  m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, attention: true, approvalFlag: false)), 8100.0, d).Action == null,
                "subsequent 5s background turn with unread blue dot never switches tabs immediately or after 30min+ unread idle");

            // 3b-flag. HOWEVER, a short 4s (<30min!) background turn that lights up APPROVAL FLAG (approvalFlag=true, "小旗子")
            //          MUST bypass the 30-min gate, immediately switch to TargetConv, click the confirmation card, and resume!
            var fastBgCardId = new CardID(bgScope, new List<string> { "Allow Orbis MCC run_command?" });
            var fastBgCard = new CardView { Id = fastBgCardId, Approval = new Approval(fastBgCardId, "在此对话中允许") };
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: true)), 8101.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, approvalFlag: true)), 8105.0, d); // only 4s (< 1800s), but has ApprovalFlag!
            Step navFastFlag = m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false, approvalFlag: true)), 8105.6, d);
            Check(navFastFlag.Action != null && navFastFlag.Action.Kind == ActionKind.Navigate && navFastFlag.Action.Navigation.To == TargetConv,
                "4s (<30min) background conversation with ApprovalFlag ('小旗子') immediately switches tabs to approve");
            m.Tick(Snap(MakeWindow(selected: TargetConv, cards: new List<CardView> { fastBgCard })), 8106.0, d);
            Step pressFastFlag = m.Tick(Snap(MakeWindow(selected: TargetConv, cards: new List<CardView> { fastBgCard })), 8106.6, d);
            Check(pressFastFlag.Action != null && pressFastFlag.Action.Kind == ActionKind.Press,
                "auto-clicks background confirmation card after following ApprovalFlag");
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 8107.0, d);
            m.Tick(Snap(MakeWindow(selected: TargetConv, isGenerating: true)), 8107.5, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, targetInProgress: false)), 8109.0, d); // back to Idle on SourceConv

            // 3c. Foreground confirmation card on currently visible conversation STILL clicks immediately (<30min) without switching!
            var fgCardId = new CardID(fgScope, new List<string> { "Allow Orbis MCC tool execution?" });
            var fgCard = new CardView { Id = fgCardId, Approval = new Approval(fgCardId, "在此对话中允许") };
            m.Tick(Snap(MakeWindow(selected: SourceConv, cards: new List<CardView> { fgCard })), 8110.0, d);
            Step fgPress = m.Tick(Snap(MakeWindow(selected: SourceConv, cards: new List<CardView> { fgCard })), 8110.6, d);
            Check(fgPress.Action != null && fgPress.Action.Kind == ActionKind.Press,
                "foreground confirmation card on current visible tab still auto-approves immediately without 30min wait");
            m.Tick(Snap(MakeWindow(selected: SourceConv)), 8111.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv)), 8111.5, d); // confirms card gone -> returns to Idle

            // 3d. Genuine 2100s (35m >= 30m) run DOES trigger auto-continue!
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: true)), 8200.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: false, continuePrompt: fgPrompt)), 10300.0, d); // 2100s >= 1800s
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: false, continuePrompt: fgPrompt)), 10300.1, d);
            Step sendLong = m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: false, continuePrompt: fgPrompt)), 10300.8, d);
            Check(sendLong.Action != null && sendLong.Action.Kind == ActionKind.SendContinue,
                "2100s (>=30min) run dispatches SendContinue on real step-limit prompt");
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: true)), 10301.1, d);
            Step doneLong = m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: true)), 10301.5, d);
            Check(doneLong.RecordedContinueRun.HasValue && doneLong.RecordedContinueRun.Value >= 2099.0,
                "records >=30min step-limit duration sample");

            // 3e. If a 2000s run finishes normally (no prompt), neither a subsequent 3s foreground turn
            //     NOR a sub-poll (<2.75s) background blue dot after switching tabs may inherit Turn 1's 2000s duration!
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: true)), 11000.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: false)), 13000.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: false)), 13005.0, d); // finalizes 2000s normal run on visible tab
            Check(m.GetObservedRunDuration(fgScope, 13005.0) == 0.0,
                "normal visible completion clears run duration instead of retaining a 2h poison pill");
            // User switches to TargetConv, and SourceConv finishes a sub-poll 1s quick reply with blue dot:
            var srcAttentionWin = MakeWindow(selected: TargetConv, isGenerating: false);
            srcAttentionWin.Rows[0].Attention = true;
            m.Tick(Snap(srcAttentionWin), 13010.0, d);
            Check(m.Tick(Snap(srcAttentionWin), 13010.6, d).Action == null,
                "sub-poll quick background reply after prior 2000s foreground normal run never switches tabs");
            // New short 3s foreground turn starts at 13100 and ends at 13103:
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: true)), 13100.0, d);
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: true)), 13102.0, d);
            var fgPrompt2 = new ContinuePrompt(fgScope, new List<string> { "已达到最大步数，请回复“继续”。" });
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: false, continuePrompt: fgPrompt2)), 13103.0, d);
            Check(m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: false, continuePrompt: fgPrompt2)), 13104.0, d).Action == null,
                "short subsequent turn clears prior turn's 30-min duration record");
        }

        private static void AutoContinueAttachesConnectedMcpHandles()
        {
            // 1. Default MachineOptions carries all 3 connected Orbis MCPs + merges newly discovered <user-query> MCP chips without duplicates
            var d = new Delay { Press = 0.4, Navigation = 0.4, SendContinue = 0.5 };
            var m = new ApprovalMachine(new MachineOptions
            {
                AutoContinue = true,
                ContinueMinRunSeconds = 1800.0,
                ContinueMaxMinRunSeconds = 3600.0
            });

            var scope = new Scope(1, SourceConv);
            var prompt = new ContinuePrompt(scope, new List<string>
            {
                "本轮工具调用已达步数上限，请直接回复 @Orbis MCC 继续，我将完成剩余收尾。"
            });

            var policy = new LabelPolicy();
            policy.AutoContinue.Enabled = true;
            Check(policy.AutoContinue.MatchesContinuePrompt(prompt.Body),
                "genuine step-limit prompt mentioning @Orbis MCC 继续 matches when MCP capsule mounting is enabled");

            // Non-step-limit prompt mentioning @Orbis MCC 继续 MUST STILL be rejected!
            Check(!policy.AutoContinue.MatchesContinuePrompt(new List<string>
            {
                "1. 让我继续自动跑完测试、热更新与 Git 提交：直接回复 @Orbis MCC 继续（输入 @ 点选弹出菜单里的 Orbis MCC 胶囊即可）。"
            }), "non-step-limit @Orbis MCC 继续 prompt remains rejected");

            // Step-limit prompt combined with a human prerequisite + @Orbis MCC 继续 MUST STILL be rejected!
            Check(!policy.AutoContinue.MatchesContinuePrompt(new List<string>
            {
                "本轮步数已达上限，但请先在系统设置里打开完全磁盘访问权限，打开后直接回复 @Orbis·MCC 继续。"
            }), "human-prerequisite + @Orbis·MCC 继续 prompt remains rejected");

            // B1 regression: When mcpHandles=[] and autoDiscoverMcps=true, if the chat used NO MCPs (resolvedMcps=[]),
            // a prompt explicitly asking for "@Orbis MCC 继续" MUST NOT match or send naked plain-text "继续"!
            var discoverOnlyPolicy = new LabelPolicy();
            discoverOnlyPolicy.AutoContinue.Enabled = true;
            discoverOnlyPolicy.AutoContinue.McpHandles.Clear();
            discoverOnlyPolicy.AutoContinue.AutoDiscoverMcps = true;
            Check(!discoverOnlyPolicy.AutoContinue.MatchesContinuePrompt(prompt.Body),
                "empty configured McpHandles without discovered chat MCPs rejects @Orbis MCC 继续");
            var discoverOnlyMachine = new ApprovalMachine(new MachineOptions
            {
                AutoContinue = true,
                ContinueMinRunSeconds = 1800.0,
                ContinueMaxMinRunSeconds = 3600.0,
                ContinueMcpHandles = new List<string>(),
                ContinueAutoDiscoverMcps = true
            });
            discoverOnlyMachine.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: true)), 0.0, d);
            discoverOnlyMachine.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: false, continuePrompt: prompt)), 2000.0, d);
            Check(discoverOnlyMachine.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: false, continuePrompt: prompt)), 2001.0, d).Action == null,
                "NextContinue blocks naked plain-text continue when prompt requires @MCP and resolvedMcps is empty");

            // When MCP support is explicitly disabled (--no-continue-mcp), prompts requiring @MCP are rejected
            var noMcpPolicy = new LabelPolicy();
            noMcpPolicy.AutoContinue.Enabled = true;
            noMcpPolicy.AutoContinue.McpHandles.Clear();
            noMcpPolicy.AutoContinue.AutoDiscoverMcps = false;
            Check(!noMcpPolicy.AutoContinue.MatchesContinuePrompt(prompt.Body),
                "step-limit prompt explicitly requiring @MCP is rejected when MCP mounting is disabled");

            // Run >= 1800s (2000s) and verify emitted ContinueIntent carries all 3 connected MCPs + extra chat MCP chip
            m.Tick(Snap(MakeWindow(selected: SourceConv, isGenerating: true)), 0.0, d);
            WindowView readyWin = MakeWindow(selected: SourceConv, isGenerating: false, continuePrompt: prompt);
            readyWin.ActiveMcpHandles = new List<string> { "Orbis MCC", "Custom Dev MCP", "Gmail" };
            m.Tick(Snap(readyWin), 2000.0, d);
            Step sendStep = m.Tick(Snap(readyWin), 2000.7, d);
            Check(sendStep.Action != null && sendStep.Action.Kind == ActionKind.SendContinue,
                "dispatches SendContinue after >= 30min run");
            ContinueIntent intent = sendStep.Action.Continue;
            Check(intent.McpHandles.Count == 4 &&
                  intent.McpHandles[0] == "Orbis MCC" &&
                  intent.McpHandles[1] == "Orbis WIN 9RVK58I9KJU" &&
                  intent.McpHandles[2] == "Orbis Workstation" &&
                  intent.McpHandles[3] == "Custom Dev MCP",
                "attaches all 3 configured Orbis MCPs + deduplicated live chat MCP while filtering built-in Gmail");
            Check(intent.DisplayText == "@Orbis MCC @Orbis WIN 9RVK58I9KJU @Orbis Workstation @Custom Dev MCP 继续",
                "formats DisplayText with all @MCP handles followed by 继续");

            // 2. Verify at-mentions-v2-panel MenuItem option matching accuracy
            var menuOptions = new List<string>
            {
                "deep-chain-bug-review, 深度全链路代码审查",
                "Google Keep, Create and edit notes",
                "Gmail, Interact with Gmail",
                "Orbis MCC",
                "Orbis WIN 9RVK58I9KJU, Local Windows workstation",
                "Orbis Workstation",
                "monochrome"
            };
            Check(AutoContinuePolicy.FindMatchingMcpOptionIndex(menuOptions, "Orbis MCC") == 3, "exact match Orbis MCC");
            Check(AutoContinuePolicy.FindMatchingMcpOptionIndex(menuOptions, "@Orbis WIN 9RVK58I9KJU") == 4, "exact match Orbis WIN with description");
            Check(AutoContinuePolicy.FindMatchingMcpOptionIndex(menuOptions, "Orbis Workstation") == 5, "exact match Orbis Workstation");
            Check(AutoContinuePolicy.FindMatchingMcpOptionIndex(menuOptions, "Orbis") == -1, "refuses ambiguous 'Orbis' prefix across 3 Orbis MCPs");
            Check(AutoContinuePolicy.FindMatchingMcpOptionIndex(new List<string> { "Orbis" }, "Orbis Laptop") == -1,
                "refuses reverse partial prefix match against shorter option");
            Check(AutoContinuePolicy.FindMatchingMcpOptionIndex(menuOptions, "Gmail") == -1, "refuses built-in Gmail");

            // 3. Verify <user-query> DOM extraction distinguishes real @MCP capsules from @MainActor / bold **Orbis** prose
            string chatUrl = InterfaceModel.ConversationUrlPrefix + "c_mcp_chat";
            InterfaceNode docTree = Node(1, "Document", "", "Gemini", chatUrl, "", true, false,
                Node(2, "Navigation", "bard-sidenav", "", null, "", true, false,
                    Node(3, "Hyperlink", "is-active", "MCP Chat", chatUrl, "", true, true)
                ),
                Node(10, "Group", "chat-history", "", null, "", true, false,
                    Node(11, "Group", "conversation-container", "", null, "", true, false,
                        Node(12, "Group", "query-content", "", null, "user-query-content-1", true, false,
                            Node(13, "Text", "cdk-visually-hidden screen-reader-user-query-label",
                                "你说 @Orbis MCC 帮我排查 Orbis 中 @MainActor 并发问题并同步到 @Orbis Extra MCP"),
                            Node(14, "Group", "query-text-line", "", null, "", true, false,
                                Node(15, "Text", "", "Orbis MCC"),
                                Node(16, "Text", "", " 帮我排查 "),
                                Node(17, "Text", "", "Orbis"),
                                Node(18, "Text", "", " 中 @MainActor 并发问题并同步到 "),
                                Node(19, "Text", "", "Orbis Extra MCP")
                            )
                        ),
                        Node(20, "Group", "response-container", "", null, "", true, false,
                            Node(21, "Group", "markdown-main-panel", "", null, "model-response-message-content-1", true, false,
                                Node(22, "Text", "", "本轮工具调用步数已达上限，请直接回复「继续」。")
                            )
                        )
                    )
                ),
                Node(30, "Group", "input-area text-input-field", "", null, "", true, false,
                    Node(31, "Edit", "ql-editor ql-blank", "", "", "", true, false),
                    Node(32, "Button", "", "发送", null, "send_button", true, false)
                )
            );
            InterpretedWindow iw = InterfaceModel.Interpret(docTree, 100, true, policy);
            Check(iw.View.ContinuePrompt != null &&
                  iw.View.ActiveMcpHandles != null &&
                  iw.View.ActiveMcpHandles.Count == 2 &&
                  iw.View.ActiveMcpHandles[0] == "Orbis MCC" &&
                  iw.View.ActiveMcpHandles[1] == "Orbis Extra MCP",
                "extracts real mounted @MCP chips while ignoring bold 'Orbis' prefix and @MainActor in prose");
        }

        private static void AdaptiveMinRunThreshold()
        {
            var stats = new ContinueTimingStats
            {
                FloorSeconds = 1800.0,
                CeilingSeconds = 3600.0,
                Ratio = 0.5,
                MinSamples = 5,
                WindowSize = 20
            };
            foreach (double s in new[] { 4000.0, 4200.0, 4600.0, 5000.0, 5400.0 }) stats.Record(s);
            Check(Math.Abs(stats.EffectiveMinRunSeconds - 2300.0) < 0.01, "50% of 4600s median = 2300s (bounded in 1800..3600s)");
        }
    }
}
