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
                    new RowView { Id = SourceConv, Attention = false, InProgress = false, Actionable = true, Returnable = true },
                    new RowView { Id = TargetConv, Attention = attention, InProgress = targetInProgress, Actionable = true, Returnable = true },
                    new RowView { Id = OtherConv, Attention = false, InProgress = false, Actionable = true, Returnable = true }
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
                SwitchBack = true,
                AutoContinue = true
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

            byte[] blueDot = RenderSyntheticPatch(32, 28, 30, 31, 34, "dot", 0.0);
            UiaSession.EvaluatePatchBuffer(blueDot, 32 * 4, 32, 28, 36, state, false, false, 20.0, out att, out spin);
            Check(att && !spin, "detects blue attention dot and clears spinner");
        }

        private static void AdaptiveMinRunThreshold()
        {
            var stats = new ContinueTimingStats
            {
                FloorSeconds = 180.0,
                CeilingSeconds = 900.0,
                Ratio = 0.5,
                MinSamples = 5,
                WindowSize = 20
            };
            foreach (double s in new[] { 400.0, 420.0, 500.0, 520.0, 600.0 }) stats.Record(s);
            Check(Math.Abs(stats.EffectiveMinRunSeconds - 250.0) < 0.01, "50% of 500s median = 250s");
        }
    }
}
