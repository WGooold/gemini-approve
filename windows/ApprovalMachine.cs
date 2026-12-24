using System;
using System.Collections.Generic;
using System.Linq;

namespace GeminiApprove
{
    public sealed class ContinueTimingStats
    {
        public List<double> Samples = new List<double>();
        public int WindowSize = 20;
        public int MinSamples = 5;
        public double Ratio = 0.5;
        public double FloorSeconds = 1800.0;
        public double CeilingSeconds = 3600.0;

        public double EffectiveMinRunSeconds
        {
            get
            {
                double floor = Math.Max(0.0, FloorSeconds);
                if (Samples == null || Samples.Count < MinSamples || Samples.Count == 0)
                    return floor;

                List<double> sorted = Samples.OrderBy(x => x).ToList();
                int mid = sorted.Count / 2;
                double median = (sorted.Count % 2 == 0)
                    ? (sorted[mid - 1] + sorted[mid]) / 2.0
                    : sorted[mid];
                double ceiling = Math.Max(floor, CeilingSeconds);
                return Math.Min(Math.Max(median * Ratio, floor), ceiling);
            }
        }

        public void Record(double duration)
        {
            if (double.IsNaN(duration) || double.IsInfinity(duration) || duration <= 0.0)
                return;
            Samples.Add(duration);
            int cap = Math.Max(1, WindowSize);
            if (Samples.Count > cap)
            {
                Samples.RemoveRange(0, Samples.Count - cap);
            }
        }
    }

    public sealed class MachineOptions
    {
        public bool Follow = true;
        public bool SwitchBack = true;
        public bool DryRun = false;
        public bool Once = false;
        public double FollowMinRunSeconds = 1800.0;
        public double FollowCooldown = 120.0;
        public double FollowIdleBackoff = 600.0;

        public bool AutoContinue = false;
        public bool CheckOnComplete = false;
        public double CompletionConfirmSeconds = 4.5;
        public double[] EmptyVisitLadder = new[] { 120.0, 600.0, 1800.0 };
        public double ContinueMinRunSeconds = 1800.0;
        public bool ContinueAdaptiveMinRun = true;
        public double ContinueMaxMinRunSeconds = 3600.0;
        public double ContinueAdaptiveRatio = 0.5;
        public int ContinueAdaptiveMinSamples = 5;
        public int ContinueAdaptiveWindow = 20;
        public string ContinueMessage = "继续";
        public List<string> ContinueMcpHandles = new List<string>
        {
            "Orbis MCC",
            "Orbis WIN 9RVK58I9KJU",
            "Orbis Workstation"
        };
        public bool ContinueAutoDiscoverMcps = true;
        public double ContinueCooldown = 20.0;
        public int ContinueMaxConsecutive = 10;
    }

    public sealed class Navigation : IEquatable<Navigation>
    {
        public Scope From;
        public string To;
        public bool Returning;
        public bool CompletionCheck;

        public bool Equals(Navigation other)
        {
            if (ReferenceEquals(other, null)) return false;
            return From == other.From &&
                   string.Equals(To, other.To, StringComparison.Ordinal) &&
                   Returning == other.Returning &&
                   CompletionCheck == other.CompletionCheck;
        }

        public override bool Equals(object obj) { return Equals(obj as Navigation); }

        public override int GetHashCode()
        {
            unchecked
            {
                int h = From != null ? From.GetHashCode() : 0;
                h = (h * 397) ^ (To != null ? To.GetHashCode() : 0);
                h = (h * 397) ^ (Returning ? 1 : 0);
                h = (h * 397) ^ (CompletionCheck ? 1 : 0);
                return h;
            }
        }
    }

    public enum ActionKind { Press, Navigate, SendContinue }

    public sealed class MachineAction
    {
        public ActionKind Kind;
        public Approval Approval;
        public Navigation Navigation;
        public ContinueIntent Continue;

        public static MachineAction Press(Approval approval)
        {
            return new MachineAction { Kind = ActionKind.Press, Approval = approval };
        }

        public static MachineAction Navigate(Navigation nav)
        {
            return new MachineAction { Kind = ActionKind.Navigate, Navigation = nav };
        }

        public static MachineAction SendContinue(ContinueIntent intent)
        {
            return new MachineAction { Kind = ActionKind.SendContinue, Continue = intent };
        }
    }

    public enum DispatchFailure { Stale, Rejected }

    public struct Delay
    {
        public double Press;
        public double Navigation;
        public double SendContinue;
    }

    public sealed class StepTiming
    {
        public string Stage;
        public double StartedAt;
    }

    public sealed class Step
    {
        public MachineAction Action;
        public string Message;
        public bool Done;
        public bool Rescan;
        public bool MutedConversationsChanged;
        public double? RecordedContinueRun;
        public List<StepTiming> Timings = new List<StepTiming>();
    }

    public sealed class ApprovalMachine
    {
        private sealed class Trip
        {
            public Scope Origin;
            public Scope Target;
            public double DiscoveredAt;
            public double? SwitchRequestedAt;
            public double? EnteredTargetAt;
            public double? ArrivedAt;
            public double End;
            public double QuietUntil;
            public bool SawCard;
            public bool SawHumanPrompt;
            public bool StopAfterReturn;
            public bool IsCompletionCheck;
        }

        private sealed class MutedConversationState
        {
            public bool SawHumanPrompt;
            public double? AttentionAbsentSince;
            public double? PromptAbsentWhileSelectedSince;
        }

        private sealed class PressPlan
        {
            public Approval Approval;
            public int? Presentation;
            public Trip Trip;
            public double DiscoveredAt;
            public double Due;
        }

        private sealed class PressAttempt
        {
            public PressPlan Plan;
            public double Deadline;
            public double? AbsentSince;
        }

        private sealed class ContinuePlan
        {
            public ContinueIntent Intent;
            public Trip Trip;
            public double DiscoveredAt;
            public double Due;
        }

        private sealed class ContinueAttempt
        {
            public ContinuePlan Plan;
            public double Deadline;
            public double? ConfirmedSince;
        }

        private sealed class ConsecutiveRecord
        {
            public int Count;
            public double LastAt;
        }

        private sealed class RunDurationRecord
        {
            public double Duration;
            public double EndedAt;
        }

        private enum StateKind
        {
            Idle,
            PressScheduled,
            VerifyingPress,
            ContinueScheduled,
            VerifyingContinue,
            FollowScheduled,
            AwaitingArrival,
            Visiting,
            ReturnScheduled,
            VerifyingReturn,
            Finished
        }

        private sealed class Suppression
        {
            public bool UntilGone;
            public double RetryAt;
            public double? AbsentSince;
        }

        private const double RefreshBudget = 15.0;
        private const double VerificationBudget = 12.0;
        private const double ConsecutiveResetWindow = 600.0;
        private const double LastRunRetentionSeconds = 7200.0;
        public const double WindowCloseGraceSeconds = 15.0;
        private const double MutedAttentionClearSeconds = 15.0;
        private const double MutedSelectedClearSeconds = 1.0;
        private const double RecheckGap = 0.12;
        private const double ActivePoll = 0.15;

        private readonly MachineOptions _options;
        private StateKind _state = StateKind.Idle;
        private PressPlan _pressPlan;
        private PressAttempt _pressAttempt;
        private ContinuePlan _continuePlan;
        private ContinueAttempt _continueAttempt;
        private Trip _trip;
        private double _due;
        private double _deadline;

        private readonly Dictionary<CardID, Suppression> _suppressed = new Dictionary<CardID, Suppression>();
        private readonly Dictionary<ContinuePrompt, Suppression> _suppressedContinues = new Dictionary<ContinuePrompt, Suppression>();
        private readonly Dictionary<Scope, double> _continueAfter = new Dictionary<Scope, double>();
        private readonly Dictionary<Scope, ConsecutiveRecord> _consecutiveContinues = new Dictionary<Scope, ConsecutiveRecord>();
        private readonly Dictionary<Scope, double> _followAfter = new Dictionary<Scope, double>();
        private readonly Dictionary<Scope, double> _followClearableAt = new Dictionary<Scope, double>();
        private readonly Dictionary<Scope, double> _runningSince = new Dictionary<Scope, double>();
        private readonly Dictionary<Scope, double> _inactiveSince = new Dictionary<Scope, double>();
        private readonly HashSet<Scope> _pausedWithCard = new HashSet<Scope>();
        private readonly Dictionary<Scope, RunDurationRecord> _lastRunDuration = new Dictionary<Scope, RunDurationRecord>();
        private readonly List<Scope> _pendingCompletionChecks = new List<Scope>();
        private readonly ContinueTimingStats _timingStats;
        private readonly Dictionary<Scope, int> _emptyVisits = new Dictionary<Scope, int>();
        private readonly Dictionary<Scope, double> _emptyVisitLastAt = new Dictionary<Scope, double>();
        private readonly Dictionary<string, MutedConversationState> _mutedConversations = new Dictionary<string, MutedConversationState>(StringComparer.Ordinal);
        private readonly Dictionary<int, double> _windowMissingSince = new Dictionary<int, double>();
        private readonly Dictionary<int, double> _navigationQuietUntil = new Dictionary<int, double>();
        private bool _mutedDirty = false;

        public ApprovalMachine(
            MachineOptions options,
            IEnumerable<double> initialTimingSamples = null,
            IEnumerable<string> initialMutedConversations = null)
        {
            _options = options;
            _timingStats = new ContinueTimingStats
            {
                WindowSize = options.ContinueAdaptiveWindow,
                MinSamples = options.ContinueAdaptiveMinSamples,
                Ratio = options.ContinueAdaptiveRatio,
                FloorSeconds = options.ContinueMinRunSeconds,
                CeilingSeconds = options.ContinueMaxMinRunSeconds
            };
            if (initialTimingSamples != null)
            {
                foreach (double s in initialTimingSamples) _timingStats.Record(s);
            }
            if (initialMutedConversations != null)
            {
                foreach (string conv in initialMutedConversations)
                {
                    if (IsRealConversationId(conv))
                    {
                        _mutedConversations[conv] = new MutedConversationState
                        {
                            SawHumanPrompt = true,
                            AttentionAbsentSince = null,
                            PromptAbsentWhileSelectedSince = null
                        };
                    }
                }
            }
        }

        public List<double> ContinueTimingSamples { get { return new List<double>(_timingStats.Samples); } }

        public List<string> MutedConversations
        {
            get { return _mutedConversations.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList(); }
        }

        public double EffectiveMinRunSeconds
        {
            get
            {
                return _options.ContinueAdaptiveMinRun
                    ? _timingStats.EffectiveMinRunSeconds
                    : _options.ContinueMinRunSeconds;
            }
        }

        public bool Idle { get { return _state == StateKind.Idle; } }

        public int? ActiveWindowId
        {
            get
            {
                switch (_state)
                {
                    case StateKind.PressScheduled: return _pressPlan.Approval.Card.Scope.Window;
                    case StateKind.VerifyingPress: return _pressAttempt.Plan.Approval.Card.Scope.Window;
                    case StateKind.ContinueScheduled: return _continuePlan.Intent.Prompt.Scope.Window;
                    case StateKind.VerifyingContinue: return _continueAttempt.Plan.Intent.Prompt.Scope.Window;
                    case StateKind.FollowScheduled:
                    case StateKind.AwaitingArrival:
                    case StateKind.Visiting:
                    case StateKind.ReturnScheduled:
                    case StateKind.VerifyingReturn:
                        return _trip.Origin.Window;
                    default:
                        return null;
                }
            }
        }

        public double WakeInterval(double now, double idleInterval)
        {
            double active = Math.Min(ActivePoll, idleInterval);
            switch (_state)
            {
                case StateKind.Idle:
                case StateKind.Finished:
                    return idleInterval;
                case StateKind.PressScheduled:
                    return ScheduledWake(_pressPlan.Due, now, active);
                case StateKind.ContinueScheduled:
                    return ScheduledWake(_continuePlan.Due, now, active);
                case StateKind.FollowScheduled:
                case StateKind.ReturnScheduled:
                    return ScheduledWake(_due, now, active);
                default:
                    return active;
            }
        }

        private static double ScheduledWake(double due, double now, double active)
        {
            double remaining = due - now;
            return remaining > 0 ? Math.Max(0.015, Math.Min(active, remaining)) : active;
        }

        private static WindowView WindowShowing(string conversation, Snapshot snapshot)
        {
            if (snapshot.Windows == null) return null;
            return snapshot.Windows.FirstOrDefault(w => string.Equals(w.Selection, conversation, StringComparison.Ordinal));
        }

        public Step SessionEnded()
        {
            if ((_state == StateKind.Visiting || _state == StateKind.ReturnScheduled || _state == StateKind.VerifyingReturn) &&
                _trip != null && _trip.StopAfterReturn)
            {
                return Finish(_trip, "Gemini 会话已结束，不再尝试切回");
            }
            if (_state == StateKind.Finished) return new Step { Done = true };

            _state = StateKind.Idle;
            _pressPlan = null;
            _pressAttempt = null;
            _continuePlan = null;
            _continueAttempt = null;
            _trip = null;
            _suppressed.Clear();
            _suppressedContinues.Clear();
            _continueAfter.Clear();
            _consecutiveContinues.Clear();
            _followAfter.Clear();
            _followClearableAt.Clear();
            _runningSince.Clear();
            _inactiveSince.Clear();
            _pausedWithCard.Clear();
            _lastRunDuration.Clear();
            _pendingCompletionChecks.Clear();
            _emptyVisits.Clear();
            _emptyVisitLastAt.Clear();
            _windowMissingSince.Clear();
            _navigationQuietUntil.Clear();
            return new Step();
        }

        public static bool IsRealConversationId(string id)
        {
            return !string.IsNullOrEmpty(id) &&
                   !id.StartsWith("route:", StringComparison.Ordinal) &&
                   !id.StartsWith("doc:", StringComparison.Ordinal);
        }

        private static bool CanReturnToRow(RowView r)
        {
            return r != null && (r.Actionable || r.Returnable);
        }

        private bool IsScopeLost(Snapshot snapshot, Scope scope)
        {
            if (snapshot == null || snapshot.Windows == null || scope == null) return false;
            WindowView w = snapshot.Window(scope.Window);
            if (w == null)
            {
                return !_windowMissingSince.ContainsKey(scope.Window);
            }
            if (string.IsNullOrEmpty(w.Selection)) return false;
            return !string.Equals(w.Selection, scope.Conversation, StringComparison.Ordinal);
        }

        public Step Tick(Snapshot snapshot, double now, Delay delay)
        {
            Step step = TickCore(snapshot, now, delay);
            if (_mutedDirty)
            {
                step.MutedConversationsChanged = true;
                _mutedDirty = false;
            }
            return step;
        }

        private Step TickCore(Snapshot snapshot, double now, Delay delay)
        {
            Maintain(snapshot, now);

            switch (_state)
            {
                case StateKind.Idle:
                    if (snapshot.Windows == null) return new Step();
                    var readable = snapshot.Windows.Where(w => w.Scope != null).ToList();
                    foreach (WindowView w in readable)
                    {
                        Approval card = NextCard(w, now);
                        if (card == null) continue;
                        if (_options.DryRun)
                        {
                            _suppressed[card.Card] = new Suppression { UntilGone = true, AbsentSince = null };
                            if (_options.Once) _state = StateKind.Finished;
                            return new Step
                            {
                                Message = "dry-run：发现可按的确认卡「" + card.Label + "」",
                                Done = _options.Once
                            };
                        }
                        if (SchedulePress(card, w, null, now, delay))
                        {
                            ClearEmptyVisitHistory(w.Scope);
                            return new Step();
                        }
                    }
                    foreach (WindowView w in readable)
                    {
                        ContinueIntent intent = NextContinue(w, now);
                        if (intent == null) continue;
                        if (_options.DryRun)
                        {
                            _suppressedContinues[intent.Prompt] = new Suppression { UntilGone = true, AbsentSince = null };
                            if (_options.Once) _state = StateKind.Finished;
                            return new Step
                            {
                                Message = "dry-run：发现步数上限提示，将自动发送「" + intent.DisplayText + "」",
                                Done = _options.Once
                            };
                        }
                        ClearEmptyVisitHistory(w.Scope);
                        ScheduleContinue(intent, null, now, delay);
                        return new Step();
                    }
                    if (!_options.Follow || _options.DryRun) return new Step();
                    foreach (WindowView w in readable)
                    {
                        double quietUntil;
                        if (_navigationQuietUntil.TryGetValue(w.Id, out quietUntil) && now < quietUntil) continue;
                        Scope origin = w.Scope;
                        if (origin == null || w.Cards.Count > 0 || NextContinue(w, now) != null) continue;
                        RowView originRow = w.Row(origin.Conversation);
                        bool originCanReturn = _options.SwitchBack
                            ? (originRow != null && originRow.Actionable)
                            : CanReturnToRow(originRow);
                        if (!originCanReturn) continue;

                        Func<RowView, bool> isRowEligible = r =>
                        {
                            if (!IsRealConversationId(r.Id)) return false;
                            var t = new Scope(w.Id, r.Id);
                            double after;
                            bool cooled = !_followAfter.TryGetValue(t, out after) || now >= after;
                            bool muted = _mutedConversations.ContainsKey(r.Id);
                            bool hasSignal = r.Attention || r.ApprovalFlag;
                            bool passesRunGate = r.ApprovalFlag || HasMetFollowMinRun(t, now);
                            return t != origin && r.Actionable && hasSignal && cooled && !muted && passesRunGate;
                        };
                        RowView targetRow = w.Rows.FirstOrDefault(r => r.ApprovalFlag && isRowEligible(r)) ??
                                            w.Rows.FirstOrDefault(isRowEligible);
                        if (targetRow != null)
                        {
                            var target = new Scope(w.Id, targetRow.Id);
                            double due = now + Math.Max(RecheckGap, delay.Navigation);
                            _trip = new Trip { Origin = origin, Target = target, DiscoveredAt = now, IsCompletionCheck = false };
                            _due = due;
                            _deadline = due + RefreshBudget;
                            _state = StateKind.FollowScheduled;
                            return new Step();
                        }

                        if (_options.AutoContinue && _options.CheckOnComplete)
                        {
                            Scope completionTarget = _pendingCompletionChecks.FirstOrDefault(candidate =>
                            {
                                if (candidate.Window != w.Id || candidate == origin || !IsRealConversationId(candidate.Conversation))
                                    return false;
                                RowView cr = w.Row(candidate.Conversation);
                                return cr != null && cr.Actionable && !cr.InProgress;
                            });
                            if (completionTarget != null)
                            {
                                double due = now + Math.Max(RecheckGap, delay.Navigation);
                                _trip = new Trip
                                {
                                    Origin = origin,
                                    Target = completionTarget,
                                    DiscoveredAt = now,
                                    IsCompletionCheck = true
                                };
                                _due = due;
                                _deadline = due + RefreshBudget;
                                _state = StateKind.FollowScheduled;
                                return new Step();
                            }
                        }
                    }
                    return new Step();

                case StateKind.PressScheduled:
                    {
                        PressPlan plan = _pressPlan;
                        Scope scope = plan.Approval.Card.Scope;
                        if (IsScopeLost(snapshot, scope))
                        {
                            if (plan.Trip != null) return Finish(plan.Trip, "会话已变化，不自动切回");
                            return Reset();
                        }
                        if (now >= plan.Due + RefreshBudget) return Resume(plan.Trip, now);
                        WindowView w = snapshot.Window(scope.Window);
                        if (w == null || w.Scope != scope) return new Step();
                        var matches = w.Cards.Where(c => c.Id == plan.Approval.Card).ToList();
                        if (matches.Count != 1 || matches[0].Approval != plan.Approval)
                            return Resume(plan.Trip, now);
                        if (now < plan.Due) return new Step();

                        _pressAttempt = new PressAttempt { Plan = plan, Deadline = now + VerificationBudget, AbsentSince = null };
                        _state = StateKind.VerifyingPress;
                        var step = new Step { Action = MachineAction.Press(plan.Approval) };
                        step.Timings.Add(new StepTiming { Stage = "发现卡片→按压复核", StartedAt = plan.DiscoveredAt });
                        return step;
                    }

                case StateKind.VerifyingPress:
                    {
                        PressAttempt attempt = _pressAttempt;
                        PressPlan plan = attempt.Plan;
                        CardID card = plan.Approval.Card;
                        if (IsScopeLost(snapshot, card.Scope))
                        {
                            if (plan.Trip != null) return Finish(plan.Trip, "按压未确认：会话或窗口已变化，不自动切回");
                            return Reset("按压未确认：会话或窗口已变化");
                        }
                        WindowView w = snapshot.Window(card.Scope.Window);
                        bool isReadable = w != null && w.Scope == card.Scope;
                        bool present = isReadable && w.Cards.Any(c => c.Id == card);
                        if (now <= attempt.Deadline && isReadable && !present)
                        {
                            if (attempt.AbsentSince.HasValue && now - attempt.AbsentSince.Value >= 0.30)
                            {
                                return Resume(plan.Trip, now, true, "已确认卡片消失「" + plan.Approval.Label + "」");
                            }
                            if (!attempt.AbsentSince.HasValue) attempt.AbsentSince = now;
                            return new Step();
                        }
                        if (now >= attempt.Deadline)
                        {
                            if (isReadable && present)
                            {
                                _suppressed[card] = new Suppression { UntilGone = false, RetryAt = now + 8.0 };
                                return Resume(plan.Trip, now, false, "按压未确认：卡片仍在，退避后才重试");
                            }
                            return Resume(plan.Trip, now, false, "按压未确认：本次观察不足以判断卡片是否消失");
                        }
                        attempt.AbsentSince = null;
                        return new Step();
                    }

                case StateKind.ContinueScheduled:
                    {
                        ContinuePlan plan = _continuePlan;
                        Scope scope = plan.Intent.Prompt.Scope;
                        if (IsScopeLost(snapshot, scope))
                        {
                            if (plan.Trip != null) return Finish(plan.Trip, "会话已变化，不自动切回");
                            return Reset();
                        }
                        if (now >= plan.Due + RefreshBudget) return Resume(plan.Trip, now);
                        WindowView w = snapshot.Window(scope.Window);
                        if (w == null || w.Scope != scope) return new Step();
                        if (w.Cards.Count > 0 || w.IsGenerating || !w.ComposerEmpty ||
                            w.ContinuePrompt != plan.Intent.Prompt)
                        {
                            return Resume(plan.Trip, now);
                        }
                        if (now < plan.Due) return new Step();

                        _continueAttempt = new ContinueAttempt
                        {
                            Plan = plan,
                            Deadline = now + VerificationBudget,
                            ConfirmedSince = null
                        };
                        _state = StateKind.VerifyingContinue;
                        var step = new Step { Action = MachineAction.SendContinue(plan.Intent) };
                        step.Timings.Add(new StepTiming { Stage = "发现步数上限→自动继续复核", StartedAt = plan.DiscoveredAt });
                        return step;
                    }

                case StateKind.VerifyingContinue:
                    {
                        ContinueAttempt attempt = _continueAttempt;
                        ContinuePlan plan = attempt.Plan;
                        ContinuePrompt prompt = plan.Intent.Prompt;
                        Scope scope = prompt.Scope;
                        if (IsScopeLost(snapshot, scope))
                        {
                            if (plan.Trip != null) return Finish(plan.Trip, "自动继续未确认：会话或窗口已变化，不自动切回");
                            return Reset("自动继续未确认：会话或窗口已变化");
                        }
                        WindowView w = snapshot.Window(scope.Window);
                        bool isReadable = w != null && w.Scope == scope;
                        bool progressed = isReadable && (w.IsGenerating || w.ContinuePrompt != prompt);
                        if (now <= attempt.Deadline && progressed)
                        {
                            if (attempt.ConfirmedSince.HasValue && now - attempt.ConfirmedSince.Value >= 0.30)
                            {
                                _suppressedContinues[prompt] = new Suppression { UntilGone = true, AbsentSince = null };
                                _continueAfter[scope] = now + _options.ContinueCooldown;

                                ConsecutiveRecord prev;
                                int prevCount = (_consecutiveContinues.TryGetValue(scope, out prev) &&
                                                 now - prev.LastAt <= ConsecutiveResetWindow)
                                    ? prev.Count
                                    : 0;
                                int nextCount = prevCount + 1;
                                _consecutiveContinues[scope] = new ConsecutiveRecord { Count = nextCount, LastAt = now };

                                double? recorded = null;
                                FinalizeActiveRunDuration(scope, now);
                                RunDurationRecord lastRun;
                                if (_lastRunDuration.TryGetValue(scope, out lastRun))
                                {
                                    _lastRunDuration.Remove(scope);
                                    if (now - lastRun.EndedAt <= LastRunRetentionSeconds &&
                                        lastRun.Duration >= Math.Max(1.0, _options.ContinueMinRunSeconds))
                                    {
                                        _timingStats.Record(lastRun.Duration);
                                        recorded = lastRun.Duration;
                                    }
                                }

                                Step step = Resume(plan.Trip, now, true,
                                    "已自动发送「" + plan.Intent.DisplayText + "」（连续第 " + nextCount + " 次）");
                                step.RecordedContinueRun = recorded;
                                return step;
                            }
                            if (!attempt.ConfirmedSince.HasValue) attempt.ConfirmedSince = now;
                            return new Step();
                        }
                        if (now >= attempt.Deadline)
                        {
                            double retryWait = Math.Max(8.0, _options.ContinueCooldown);
                            _suppressedContinues[prompt] = new Suppression { UntilGone = false, RetryAt = now + retryWait };
                            return Resume(plan.Trip, now, false,
                                "自动继续未确认：界面未开始生成，" + (int)retryWait + " 秒后再检查");
                        }
                        attempt.ConfirmedSince = null;
                        return new Step();
                    }

                case StateKind.FollowScheduled:
                    {
                        Trip trip = _trip;
                        if (IsScopeLost(snapshot, trip.Origin) || now >= _deadline) return Reset();
                        WindowView w = snapshot.Window(trip.Origin.Window);
                        if (w == null || w.Scope != trip.Origin) return new Step();
                        RowView originRow = w.Row(trip.Origin.Conversation);
                        RowView targetRow = w.Row(trip.Target.Conversation);
                        bool originEligible = _options.SwitchBack
                            ? (originRow != null && originRow.Actionable)
                            : CanReturnToRow(originRow);
                        bool targetMuted = !trip.IsCompletionCheck &&
                                           !string.IsNullOrEmpty(trip.Target.Conversation) &&
                                           _mutedConversations.ContainsKey(trip.Target.Conversation);
                        bool targetEligible = targetRow != null && targetRow.Actionable && !targetMuted &&
                                              (trip.IsCompletionCheck
                                                  ? !targetRow.InProgress
                                                  : ((targetRow.Attention || targetRow.ApprovalFlag) &&
                                                     (targetRow.ApprovalFlag || HasMetFollowMinRun(trip.Target, now))));
                        if (w.Cards.Count > 0 || NextContinue(w, now) != null || !originEligible || !targetEligible)
                        {
                            if (trip.IsCompletionCheck)
                                _pendingCompletionChecks.RemoveAll(s => s == trip.Target);
                            return Reset();
                        }
                        if (now < _due) return new Step();

                        if (trip.IsCompletionCheck)
                        {
                            _pendingCompletionChecks.RemoveAll(s => s == trip.Target);
                        }
                        else
                        {
                            _followAfter[trip.Target] = now + _options.FollowCooldown;
                            int priorEmpty;
                            if (_emptyVisits.TryGetValue(trip.Target, out priorEmpty) && priorEmpty > 0)
                                _followClearableAt.Remove(trip.Target);
                            else
                                _followClearableAt[trip.Target] = now + 3.0;
                        }
                        trip.SwitchRequestedAt = now;
                        _deadline = now + RefreshBudget;
                        _state = StateKind.AwaitingArrival;
                        var step = new Step
                        {
                            Action = MachineAction.Navigate(new Navigation
                            {
                                From = trip.Origin,
                                To = trip.Target.Conversation,
                                Returning = false,
                                CompletionCheck = trip.IsCompletionCheck
                            }),
                            Message = (trip.IsCompletionCheck ? "尝试切到刚结束的会话检查 [" : "尝试切到待处理会话 [") +
                                      trip.Target.Conversation + "]"
                        };
                        step.Timings.Add(new StepTiming { Stage = "发现徽标→切换复核", StartedAt = trip.DiscoveredAt });
                        return step;
                    }

                case StateKind.AwaitingArrival:
                    {
                        Trip trip = _trip;
                        WindowView w = WindowShowing(trip.Target.Conversation, snapshot);
                        if (w == null)
                        {
                            WindowView tw = snapshot.Window(trip.Target.Window);
                            if (tw != null && tw.Scope == trip.Target) w = tw;
                        }
                        if (w != null && now <= _deadline)
                        {
                            trip.EnteredTargetAt = now;
                            trip.ArrivedAt = now;
                            trip.QuietUntil = now + (trip.IsCompletionCheck ? 3.5 : 4.0);
                            trip.End = now + 20.0;
                            if (w.Cards.Count == 0 && w.HasHumanPrompt)
                            {
                                trip.SawHumanPrompt = true;
                                trip.QuietUntil = Math.Min(trip.QuietUntil, now + 0.20);
                            }
                            _state = StateKind.Visiting;

                            var step = new Step
                            {
                                Message = (trip.IsCompletionCheck ? "已到达刚结束的会话 [" : "已到达待处理会话 [") +
                                          trip.Target.Conversation + "]"
                            };
                            if (trip.SwitchRequestedAt.HasValue)
                                step.Timings.Add(new StepTiming { Stage = "切换请求→选中目标", StartedAt = trip.SwitchRequestedAt.Value });

                            Approval candidate = NextCard(w, now);
                            if (candidate != null)
                            {
                                trip.SawCard = true;
                                ClearEmptyVisitHistory(trip.Target);
                                double? arr = trip.ArrivedAt;
                                trip.ArrivedAt = null;
                                if (SchedulePress(candidate, w, trip, now, delay) && arr.HasValue)
                                    step.Timings.Add(new StepTiming { Stage = "选中目标→首张可按卡片", StartedAt = arr.Value });
                            }
                            else
                            {
                                ContinueIntent intent = NextContinue(w, now);
                                if (intent != null)
                                {
                                    trip.SawCard = true;
                                    ClearEmptyVisitHistory(trip.Target);
                                    ScheduleContinue(intent, trip, now, delay);
                                }
                            }
                            return step;
                        }
                        if (now >= _deadline || (IsScopeLost(snapshot, trip.Origin) && IsScopeLost(snapshot, trip.Target)))
                        {
                            _followAfter[trip.Target] = now + 20.0;
                            _followClearableAt[trip.Target] = now + 3.0;
                            DeferNavigation(trip.Origin.Window, now);
                            return Reset("未确认到达目标，结束本次切换 [" + trip.Target.Conversation + "]");
                        }
                        return new Step();
                    }

                case StateKind.Visiting:
                    {
                        Trip trip = _trip;
                        if (IsScopeLost(snapshot, trip.Target))
                        {
                            if (!trip.IsCompletionCheck && !trip.SawCard)
                            {
                                if (trip.SawHumanPrompt)
                                {
                                    MuteConversation(trip.Target.Conversation, true);
                                    ConsumeObservedRunDuration(trip.Target);
                                }
                                else
                                {
                                    RecordEmptyVisit(trip.Target, now);
                                }
                            }
                            return Finish(trip, "会话已变化，不自动切回");
                        }
                        WindowView w = snapshot.Window(trip.Target.Window);
                        if (w != null && w.Scope == trip.Target)
                        {
                            if (w.Cards.Count > 0) trip.SawCard = true;
                            if (!trip.StopAfterReturn && now < trip.End)
                            {
                                Approval card = NextCard(w, now);
                                if (card != null)
                                {
                                    trip.SawCard = true;
                                    ClearEmptyVisitHistory(trip.Target);
                                    var step = new Step();
                                    if (trip.ArrivedAt.HasValue)
                                    {
                                        step.Timings.Add(new StepTiming { Stage = "选中目标→首张可按卡片", StartedAt = trip.ArrivedAt.Value });
                                        trip.ArrivedAt = null;
                                    }
                                    if (SchedulePress(card, w, trip, now, delay)) return step;
                                }

                                ContinueIntent intent = NextContinue(w, now);
                                if (intent != null)
                                {
                                    trip.SawCard = true;
                                    ClearEmptyVisitHistory(trip.Target);
                                    ScheduleContinue(intent, trip, now, delay);
                                    return new Step();
                                }
                            }

                            if (!trip.SawCard && w.Cards.Count == 0 && trip.EnteredTargetAt.HasValue)
                            {
                                if (w.HasHumanPrompt)
                                {
                                    trip.SawHumanPrompt = true;
                                    double qExit = trip.EnteredTargetAt.Value + 0.20;
                                    if (qExit < trip.QuietUntil) trip.QuietUntil = qExit;
                                }
                                else if (w.Complete)
                                {
                                    double fastSettle = trip.IsCompletionCheck
                                        ? (w.IsGenerating ? 0.50 : 1.35)
                                        : (w.IsGenerating ? 1.50 : 1.35);
                                    double fastExitAt = trip.EnteredTargetAt.Value + fastSettle;
                                    if (fastExitAt < trip.QuietUntil)
                                    {
                                        trip.QuietUntil = fastExitAt;
                                    }
                                }
                            }
                        }
                        if (!trip.StopAfterReturn && now < Math.Min(trip.QuietUntil, trip.End)) return new Step();
                        if (!trip.StopAfterReturn && (w == null || w.Scope != trip.Target) && now < trip.End) return new Step();

                        bool targetReadable = w != null && w.Scope == trip.Target;
                        RowView originRow = (targetReadable && trip.Target.Window == trip.Origin.Window)
                            ? w.Row(trip.Origin.Conversation)
                            : null;
                        bool originReturnable = _options.SwitchBack
                            ? (originRow != null && originRow.Actionable)
                            : CanReturnToRow(originRow);
                        bool shouldReturn = (_options.SwitchBack || !trip.SawCard) && originReturnable;

                        string msg;
                        if (trip.IsCompletionCheck)
                        {
                            if (trip.SawCard)
                            {
                                msg = null;
                            }
                            else if (targetReadable && w.IsGenerating)
                            {
                                msg = shouldReturn ? "目标会话仍在运行，准备切回" : "目标会话仍在运行";
                            }
                            else
                            {
                                msg = shouldReturn ? "刚结束的会话无需继续，准备切回" : "刚结束的会话无需继续";
                            }
                        }
                        else
                        {
                            if (trip.SawCard)
                            {
                                ClearEmptyVisitHistory(trip.Target);
                                _followAfter[trip.Target] = now + _options.FollowCooldown;
                                _followClearableAt[trip.Target] = now + 3.0;
                                msg = null;
                            }
                            else if (!targetReadable && !trip.SawHumanPrompt)
                            {
                                _followAfter[trip.Target] = now + 20.0;
                                _followClearableAt[trip.Target] = now + 3.0;
                                DeferNavigation(trip.Origin.Window, now);
                                msg = "目标会话暂不可读，稍后再检查";
                            }
                            else
                            {
                                bool stoppedWithoutCard = trip.SawHumanPrompt ||
                                    (targetReadable && w.Complete &&
                                     !w.IsGenerating && w.Cards.Count == 0 && NextContinue(w, now) == null);
                                if (stoppedWithoutCard)
                                {
                                    MuteConversation(trip.Target.Conversation, trip.SawHumanPrompt || (targetReadable && w.HasHumanPrompt));
                                    ConsumeObservedRunDuration(trip.Target);
                                    _followAfter.Remove(trip.Target);
                                    _followClearableAt.Remove(trip.Target);
                                    msg = trip.SawHumanPrompt
                                        ? "目标为提问/待人工输入卡片，暂停自动切入直至会话继续运行"
                                        : "目标无确认卡且处于待人工状态，暂停自动切入直至会话继续运行";
                                }
                                else
                                {
                                    int retrySec = RecordEmptyVisit(trip.Target, now);
                                    msg = "目标未发现确认卡，" + retrySec + " 秒后再看";
                                }
                            }
                        }

                        if (!shouldReturn) return Finish(trip, msg);

                        _due = now + (trip.SawCard ? Math.Max(RecheckGap, delay.Navigation) : RecheckGap);
                        _deadline = _due + RefreshBudget;
                        _state = StateKind.ReturnScheduled;
                        return new Step { Message = msg };
                    }

                case StateKind.ReturnScheduled:
                    {
                        Trip trip = _trip;
                        if (IsScopeLost(snapshot, trip.Target) || now >= _deadline)
                            return Finish(trip, "未自动切回：原访问信息已变化或不可读");
                        WindowView w = snapshot.Window(trip.Target.Window);
                        if (w == null || w.Scope != trip.Target) return new Step();
                        RowView originRow = w.Row(trip.Origin.Conversation);
                        bool originCanReturn = _options.SwitchBack
                            ? (originRow != null && originRow.Actionable)
                            : CanReturnToRow(originRow);
                        if (!originCanReturn)
                            return Finish(trip, "未自动切回：输入框正在使用或原会话不可用");

                        if (!trip.StopAfterReturn && now < trip.End)
                        {
                            Approval card = NextCard(w, now);
                            if (card != null)
                            {
                                trip.SawCard = true;
                                ClearEmptyVisitHistory(trip.Target);
                                var step = new Step();
                                if (trip.ArrivedAt.HasValue)
                                {
                                    step.Timings.Add(new StepTiming { Stage = "选中目标→首张可按卡片", StartedAt = trip.ArrivedAt.Value });
                                    trip.ArrivedAt = null;
                                }
                                if (SchedulePress(card, w, trip, now, delay)) return step;
                            }

                            ContinueIntent intent = NextContinue(w, now);
                            if (intent != null)
                            {
                                trip.SawCard = true;
                                ClearEmptyVisitHistory(trip.Target);
                                ScheduleContinue(intent, trip, now, delay);
                                return new Step();
                            }
                        }
                        if (now < _due) return new Step();

                        _deadline = now + RefreshBudget;
                        _state = StateKind.VerifyingReturn;
                        return new Step
                        {
                            Action = MachineAction.Navigate(new Navigation
                            {
                                From = trip.Target,
                                To = trip.Origin.Conversation,
                                Returning = true
                            })
                        };
                    }

                case StateKind.VerifyingReturn:
                    {
                        Trip trip = _trip;
                        WindowView w = snapshot.Window(trip.Origin.Window);
                        if (w != null && w.Scope == trip.Origin && now <= _deadline)
                            return Finish(trip, "已切回原会话");
                        if (now >= _deadline || (IsScopeLost(snapshot, trip.Origin) && IsScopeLost(snapshot, trip.Target)))
                        {
                            DeferNavigation(trip.Origin.Window, now);
                            return Finish(trip, "未确认切回原会话");
                        }
                        return new Step();
                    }

                case StateKind.Finished:
                    return new Step { Done = true };

                default:
                    return new Step();
            }
        }

        public Step DispatchFailed(MachineAction action, DispatchFailure reason, double now)
        {
            if (_state == StateKind.VerifyingPress && action.Kind == ActionKind.Press &&
                _pressAttempt != null && _pressAttempt.Plan.Approval == action.Approval)
            {
                PressPlan plan = _pressAttempt.Plan;
                if (reason == DispatchFailure.Rejected)
                {
                    _suppressed[action.Approval.Card] = new Suppression { UntilGone = false, RetryAt = now + 8.0 };
                    return Resume(plan.Trip, now, false, "按压被辅助功能接口拒绝，退避后再检查");
                }
                if (plan.Trip != null) return Finish(plan.Trip, "已取消按压及切回：界面在发出动作前变化");
                return Reset("已取消按压：界面在发出动作前变化");
            }
            if (_state == StateKind.VerifyingContinue && action.Kind == ActionKind.SendContinue &&
                _continueAttempt != null && _continueAttempt.Plan.Intent == action.Continue)
            {
                ContinuePlan plan = _continueAttempt.Plan;
                if (reason == DispatchFailure.Rejected)
                {
                    double retryWait = Math.Max(8.0, _options.ContinueCooldown);
                    _suppressedContinues[action.Continue.Prompt] = new Suppression { UntilGone = false, RetryAt = now + retryWait };
                    return Resume(plan.Trip, now, false, "自动发送被辅助功能接口拒绝，退避后再检查");
                }
                if (plan.Trip != null) return Finish(plan.Trip, "已取消自动继续及切回：界面在发出动作前变化");
                return Reset("已取消自动继续：界面在发出动作前变化");
            }
            if (_state == StateKind.AwaitingArrival && action.Kind == ActionKind.Navigate &&
                _trip != null && !action.Navigation.Returning &&
                action.Navigation.From == _trip.Origin && action.Navigation.To == _trip.Target.Conversation)
            {
                return Reset(reason == DispatchFailure.Rejected ? "切换被辅助功能接口拒绝" : "已取消切换：界面在发出动作前变化");
            }
            if (_state == StateKind.VerifyingReturn && action.Kind == ActionKind.Navigate &&
                _trip != null && action.Navigation.Returning &&
                action.Navigation.From == _trip.Target && action.Navigation.To == _trip.Origin.Conversation)
            {
                return Finish(_trip, reason == DispatchFailure.Rejected ? "切回被辅助功能接口拒绝" : "已取消切回：界面在发出动作前变化");
            }
            return new Step();
        }

        private void MuteConversation(string conversationId, bool sawHumanPrompt)
        {
            if (!IsRealConversationId(conversationId)) return;
            MutedConversationState existing;
            if (_mutedConversations.TryGetValue(conversationId, out existing))
            {
                bool nextHuman = existing.SawHumanPrompt || sawHumanPrompt;
                if (existing.SawHumanPrompt != nextHuman)
                {
                    existing.SawHumanPrompt = nextHuman;
                    _mutedDirty = true;
                }
                existing.AttentionAbsentSince = null;
                existing.PromptAbsentWhileSelectedSince = null;
            }
            else
            {
                _mutedConversations[conversationId] = new MutedConversationState
                {
                    SawHumanPrompt = sawHumanPrompt,
                    AttentionAbsentSince = null,
                    PromptAbsentWhileSelectedSince = null
                };
                _mutedDirty = true;
            }
        }

        private void UnmuteConversation(string conversationId)
        {
            if (string.IsNullOrEmpty(conversationId)) return;
            if (_mutedConversations.Remove(conversationId))
            {
                _mutedDirty = true;
            }
        }

        private int RecordEmptyVisit(Scope target, double now)
        {
            int attemptCount;
            _emptyVisits.TryGetValue(target, out attemptCount);
            double[] configured = (_options.EmptyVisitLadder != null && _options.EmptyVisitLadder.Length > 0)
                ? _options.EmptyVisitLadder
                : new[] { 120.0, 600.0, 1800.0 };
            double retry = configured[Math.Min(attemptCount, configured.Length - 1)];
            if (attemptCount >= configured.Length - 1)
            {
                retry = Math.Max(retry, _options.FollowIdleBackoff);
            }
            _emptyVisits[target] = attemptCount + 1;
            _emptyVisitLastAt[target] = now;
            _followAfter[target] = now + retry;
            _followClearableAt.Remove(target);
            return (int)retry;
        }

        private void ClearEmptyVisitHistory(Scope scope)
        {
            if (scope == null) return;
            _emptyVisits.Remove(scope);
            _emptyVisitLastAt.Remove(scope);
            UnmuteConversation(scope.Conversation);
        }

        private void FinalizeActiveRunDuration(Scope scope, double now)
        {
            if (scope == null || _lastRunDuration.ContainsKey(scope)) return;
            double startedAt;
            if (_runningSince.TryGetValue(scope, out startedAt))
            {
                double endRef;
                if (!_inactiveSince.TryGetValue(scope, out endRef)) endRef = now;
                double elapsed = Math.Max(0.0, endRef - startedAt);
                if (elapsed >= 10.0)
                {
                    _runningSince.Remove(scope);
                    _inactiveSince.Remove(scope);
                    _lastRunDuration[scope] = new RunDurationRecord { Duration = elapsed, EndedAt = now };
                }
            }
        }

        private void DeferNavigation(int windowId, double now)
        {
            _navigationQuietUntil[windowId] = now + RefreshBudget;
        }

        private Approval NextCard(WindowView w, double now)
        {
            var counts = w.Cards.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.Count());
            foreach (CardView cv in w.Cards)
            {
                if (cv.Approval == null) continue;
                if (counts[cv.Approval.Card] != 1) continue;
                Suppression sup;
                if (!_suppressed.TryGetValue(cv.Approval.Card, out sup)) return cv.Approval;
                if (!sup.UntilGone && now >= sup.RetryAt) return cv.Approval;
            }
            return null;
        }

        private void ConsumeObservedRunDuration(Scope scope)
        {
            if (scope == null) return;
            _runningSince.Remove(scope);
            _inactiveSince.Remove(scope);
            _pausedWithCard.Remove(scope);
            _lastRunDuration.Remove(scope);
        }

        public bool HasMetFollowMinRun(Scope scope, double now)
        {
            double required = Math.Max(0.0, _options.FollowMinRunSeconds);
            if (required <= 0.0) return true;
            return GetObservedRunDuration(scope, now) >= required;
        }

        public double GetObservedRunDuration(Scope scope, double now)
        {
            if (scope == null) return 0.0;
            double activeDur = 0.0;
            double startedAt;
            if (_runningSince.TryGetValue(scope, out startedAt))
            {
                double inactiveAt;
                double endRef = _inactiveSince.TryGetValue(scope, out inactiveAt) ? inactiveAt : now;
                activeDur = Math.Max(0.0, endRef - startedAt);
            }
            double lastDur = 0.0;
            RunDurationRecord lastRec;
            if (_lastRunDuration.TryGetValue(scope, out lastRec) && now - lastRec.EndedAt <= LastRunRetentionSeconds)
            {
                lastDur = lastRec.Duration;
            }
            return Math.Max(activeDur, lastDur);
        }

        private ContinueIntent NextContinue(WindowView w, double now)
        {
            if (!_options.AutoContinue || string.IsNullOrEmpty(_options.ContinueMessage)) return null;
            Scope scope = w.Scope;
            if (scope == null || w.Cards.Count > 0 || w.IsGenerating || !w.ComposerEmpty) return null;
            ContinuePrompt prompt = w.ContinuePrompt;
            if (prompt == null || prompt.Scope != scope) return null;

            double requiredMinRun = Math.Max(0.0, EffectiveMinRunSeconds);
            if (requiredMinRun > 0.0 && GetObservedRunDuration(scope, now) < requiredMinRun)
            {
                return null;
            }

            double after;
            if (_continueAfter.TryGetValue(scope, out after) && now < after) return null;

            ConsecutiveRecord rec;
            if (_consecutiveContinues.TryGetValue(scope, out rec) &&
                now - rec.LastAt <= ConsecutiveResetWindow &&
                rec.Count >= _options.ContinueMaxConsecutive)
            {
                return null;
            }

            Suppression sup;
            if (_suppressedContinues.TryGetValue(prompt, out sup))
            {
                if (sup.UntilGone || now < sup.RetryAt) return null;
            }

            List<string> resolvedMcps = ResolveContinueMcpHandles(w);
            if (resolvedMcps.Count == 0 && prompt.Body != null && prompt.Body.Count > 0 &&
                !AutoContinuePolicy.HasPlainContinuationCue(prompt.Body))
            {
                return null;
            }

            return new ContinueIntent(prompt, _options.ContinueMessage, resolvedMcps);
        }

        private List<string> ResolveContinueMcpHandles(WindowView w)
        {
            var merged = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_options.ContinueMcpHandles != null)
            {
                for (int i = 0; i < _options.ContinueMcpHandles.Count; i++)
                {
                    string clean = AutoContinuePolicy.CleanMcpHandle(_options.ContinueMcpHandles[i]);
                    string key = AutoContinuePolicy.NormalizeMcpKey(clean);
                    if (!string.IsNullOrEmpty(clean) && !string.IsNullOrEmpty(key) &&
                        !AutoContinuePolicy.IsBuiltinNonMcpMention(clean) && seen.Add(key))
                    {
                        merged.Add(clean);
                    }
                }
            }

            if (_options.ContinueAutoDiscoverMcps && w != null && w.ActiveMcpHandles != null)
            {
                for (int i = 0; i < w.ActiveMcpHandles.Count; i++)
                {
                    string clean = AutoContinuePolicy.CleanMcpHandle(w.ActiveMcpHandles[i]);
                    string key = AutoContinuePolicy.NormalizeMcpKey(clean);
                    if (!string.IsNullOrEmpty(clean) && !string.IsNullOrEmpty(key) &&
                        !AutoContinuePolicy.IsBuiltinNonMcpMention(clean) && seen.Add(key))
                    {
                        merged.Add(clean);
                    }
                }
            }

            return merged;
        }

        private bool IsWindowRetained(int windowId, HashSet<int> currentlyPresent, double now)
        {
            if (currentlyPresent.Contains(windowId))
            {
                _windowMissingSince.Remove(windowId);
                return true;
            }
            double missingAt;
            if (!_windowMissingSince.TryGetValue(windowId, out missingAt))
            {
                _windowMissingSince[windowId] = now;
                return true;
            }
            return now - missingAt < WindowCloseGraceSeconds;
        }

        private void Maintain(Snapshot snapshot, double now)
        {
            if (snapshot.Windows == null) return;
            var presentWindows = new HashSet<int>(snapshot.Windows.Select(w => w.Id));
            foreach (int wid in presentWindows) _windowMissingSince.Remove(wid);

            var allTrackedWindows = new HashSet<int>(presentWindows);
            int? activeWid = ActiveWindowId;
            if (activeWid.HasValue) allTrackedWindows.Add(activeWid.Value);
            if (_trip != null)
            {
                allTrackedWindows.Add(_trip.Origin.Window);
                allTrackedWindows.Add(_trip.Target.Window);
            }
            foreach (int k in _windowMissingSince.Keys) allTrackedWindows.Add(k);
            foreach (int k in _navigationQuietUntil.Keys) allTrackedWindows.Add(k);
            foreach (Scope k in _followAfter.Keys) allTrackedWindows.Add(k.Window);
            foreach (Scope k in _followClearableAt.Keys) allTrackedWindows.Add(k.Window);
            foreach (Scope k in _emptyVisitLastAt.Keys) allTrackedWindows.Add(k.Window);
            foreach (Scope k in _emptyVisits.Keys) allTrackedWindows.Add(k.Window);
            foreach (Scope k in _runningSince.Keys) allTrackedWindows.Add(k.Window);
            foreach (Scope k in _inactiveSince.Keys) allTrackedWindows.Add(k.Window);
            foreach (Scope k in _pausedWithCard) allTrackedWindows.Add(k.Window);
            foreach (Scope k in _lastRunDuration.Keys) allTrackedWindows.Add(k.Window);
            foreach (Scope k in _pendingCompletionChecks) allTrackedWindows.Add(k.Window);
            foreach (Scope k in _continueAfter.Keys) allTrackedWindows.Add(k.Window);
            foreach (Scope k in _consecutiveContinues.Keys) allTrackedWindows.Add(k.Window);
            foreach (CardID k in _suppressed.Keys) allTrackedWindows.Add(k.Scope.Window);
            foreach (ContinuePrompt k in _suppressedContinues.Keys) allTrackedWindows.Add(k.Scope.Window);

            var open = new HashSet<int>();
            foreach (int wid in allTrackedWindows)
            {
                if (IsWindowRetained(wid, presentWindows, now)) open.Add(wid);
                else _windowMissingSince.Remove(wid);
            }

            foreach (int k in _navigationQuietUntil.Keys.Where(k => !open.Contains(k) || now >= _navigationQuietUntil[k]).ToList())
                _navigationQuietUntil.Remove(k);
            double emptyExpiry = Math.Max(7200.0, _options.FollowIdleBackoff * 4.0);
            foreach (Scope k in _emptyVisitLastAt.Keys.Where(k => !open.Contains(k.Window) || now - _emptyVisitLastAt[k] > emptyExpiry).ToList())
            {
                _emptyVisitLastAt.Remove(k);
                _emptyVisits.Remove(k);
            }
            foreach (Scope k in _followClearableAt.Keys.Where(k => !open.Contains(k.Window)).ToList())
                _followClearableAt.Remove(k);
            foreach (Scope k in _followAfter.Keys.ToList())
            {
                if (!open.Contains(k.Window) || now >= _followAfter[k])
                {
                    _followAfter.Remove(k);
                    _followClearableAt.Remove(k);
                    continue;
                }
                int emptyCount;
                if (_emptyVisits.TryGetValue(k, out emptyCount) && emptyCount > 0)
                {
                    continue;
                }
                double clearAt;
                if (_followClearableAt.TryGetValue(k, out clearAt) && now < clearAt) continue;
                WindowView w = snapshot.Window(k.Window);
                if (w != null && w.Complete && w.Scope != null && w.Scope != k)
                {
                    RowView r = w.Row(k.Conversation);
                    if (r != null && !r.Attention && !r.ApprovalFlag)
                    {
                        _followAfter.Remove(k);
                        _followClearableAt.Remove(k);
                    }
                }
            }

            foreach (Scope k in _runningSince.Keys.Where(k => !open.Contains(k.Window)).ToList())
                _runningSince.Remove(k);
            foreach (Scope k in _inactiveSince.Keys.Where(k => !open.Contains(k.Window)).ToList())
                _inactiveSince.Remove(k);
            _pausedWithCard.RemoveWhere(k => !open.Contains(k.Window));
            foreach (Scope k in _lastRunDuration.Keys.Where(k => !open.Contains(k.Window) || now - _lastRunDuration[k].EndedAt > LastRunRetentionSeconds).ToList())
                _lastRunDuration.Remove(k);
            _pendingCompletionChecks.RemoveAll(s => !open.Contains(s.Window));

            foreach (WindowView w in snapshot.Windows.Where(x => x.Scope != null))
            {
                if (w.Rows == null) continue;
                foreach (RowView row in w.Rows)
                {
                    if (!IsRealConversationId(row.Id)) continue;
                    var scope = new Scope(w.Id, row.Id);
                    bool isSelected = string.Equals(w.Selection, row.Id, StringComparison.Ordinal);
                    bool active = row.InProgress || (isSelected && w.IsGenerating);
                    if (isSelected)
                    {
                        _pendingCompletionChecks.RemoveAll(s => s == scope);
                        if (w.Cards.Count > 0) _pausedWithCard.Add(scope);
                    }
                    if (active)
                    {
                        UnmuteConversation(row.Id);
                        bool hadCardPause = _pausedWithCard.Remove(scope);
                        double activeStart;
                        if (!_runningSince.TryGetValue(scope, out activeStart))
                        {
                            _runningSince[scope] = now;
                            activeStart = now;
                        }
                        else
                        {
                            double pausedAt;
                            if (_inactiveSince.TryGetValue(scope, out pausedAt))
                            {
                                double pausedSpan = Math.Max(0.0, now - pausedAt);
                                if (pausedSpan >= Math.Max(0.0, _options.CompletionConfirmSeconds))
                                {
                                    if (hadCardPause)
                                    {
                                        activeStart += pausedSpan;
                                        _runningSince[scope] = activeStart;
                                    }
                                    else
                                    {
                                        activeStart = now;
                                        _runningSince[scope] = now;
                                        _lastRunDuration.Remove(scope);
                                    }
                                }
                            }
                        }
                        if ((_state != StateKind.VerifyingContinue && now - activeStart >= 1.0) || now - activeStart >= 5.0)
                        {
                            // Clear any unconsumed duration record from an earlier normal turn once a new turn
                            // is underway (preserving it during VerifyingContinue's 0.30s confirmation window).
                            _lastRunDuration.Remove(scope);
                        }
                        _inactiveSince.Remove(scope);
                        _pendingCompletionChecks.RemoveAll(s => s == scope);
                    }
                    else
                    {
                        MutedConversationState mutedState;
                        if (_mutedConversations.TryGetValue(row.Id, out mutedState))
                        {
                            bool machineVisitingThisRow = _state != StateKind.Idle &&
                                                          _trip != null && _trip.Target != null &&
                                                          string.Equals(_trip.Target.Conversation, row.Id, StringComparison.Ordinal);
                            if (isSelected)
                            {
                                mutedState.AttentionAbsentSince = null;
                                if (w.HasHumanPrompt)
                                {
                                    if (!mutedState.SawHumanPrompt)
                                    {
                                        mutedState.SawHumanPrompt = true;
                                        _mutedDirty = true;
                                    }
                                    mutedState.PromptAbsentWhileSelectedSince = null;
                                }
                                else if (!machineVisitingThisRow && w.Complete)
                                {
                                    if (w.Cards.Count > 0 || w.ContinuePrompt != null)
                                    {
                                        UnmuteConversation(row.Id);
                                    }
                                    else if (!mutedState.PromptAbsentWhileSelectedSince.HasValue)
                                    {
                                        mutedState.PromptAbsentWhileSelectedSince = now;
                                    }
                                    else if (now - mutedState.PromptAbsentWhileSelectedSince.Value >= MutedSelectedClearSeconds)
                                    {
                                        UnmuteConversation(row.Id);
                                    }
                                }
                            }
                            else
                            {
                                mutedState.PromptAbsentWhileSelectedSince = null;
                                if (w.Complete && row.Actionable)
                                {
                                    if (!row.Attention && !row.ApprovalFlag)
                                    {
                                        if (!mutedState.AttentionAbsentSince.HasValue)
                                            mutedState.AttentionAbsentSince = now;
                                        else if (now - mutedState.AttentionAbsentSince.Value >= MutedAttentionClearSeconds)
                                            UnmuteConversation(row.Id);
                                    }
                                    else
                                    {
                                        mutedState.AttentionAbsentSince = null;
                                    }
                                }
                            }
                        }

                        double startedAt;
                        if (!_runningSince.TryGetValue(scope, out startedAt))
                        {
                            _inactiveSince.Remove(scope);
                            if (!(isSelected && w.Cards.Count > 0)) _pausedWithCard.Remove(scope);
                            if (_state == StateKind.Idle && isSelected && w.Complete &&
                                !w.IsGenerating && w.Cards.Count == 0 && w.ContinuePrompt == null)
                            {
                                _lastRunDuration.Remove(scope);
                            }
                            continue;
                        }

                        bool visibleStepLimit = isSelected && !w.IsGenerating && w.Cards.Count == 0 && w.ContinuePrompt != null;
                        if (!visibleStepLimit && (!w.Complete || (!isSelected && !row.Actionable)))
                        {
                            continue;
                        }

                        double inactiveStart;
                        if (!_inactiveSince.TryGetValue(scope, out inactiveStart))
                        {
                            _inactiveSince[scope] = now;
                            inactiveStart = now;
                        }

                        bool pausedForApproval = (!isSelected && (row.Attention || row.ApprovalFlag)) || (isSelected && w.Cards.Count > 0);
                        if (!visibleStepLimit && pausedForApproval)
                        {
                            continue;
                        }

                        double confirmWindow = visibleStepLimit ? 0.0 : Math.Max(0.0, _options.CompletionConfirmSeconds);
                        if (now - inactiveStart < confirmWindow)
                        {
                            continue;
                        }

                        _inactiveSince.Remove(scope);
                        _runningSince.Remove(scope);
                        _pausedWithCard.Remove(scope);
                        double elapsed = Math.Max(0.0, inactiveStart - startedAt);
                        bool normalSelectedIdle = isSelected && !visibleStepLimit &&
                                                  w.Complete && !w.IsGenerating && w.Cards.Count == 0;
                        if (elapsed >= 10.0 && !normalSelectedIdle)
                        {
                            _lastRunDuration[scope] = new RunDurationRecord { Duration = elapsed, EndedAt = now };
                        }
                        else
                        {
                            _lastRunDuration.Remove(scope);
                        }
                        if (_options.AutoContinue && _options.CheckOnComplete &&
                            elapsed >= EffectiveMinRunSeconds &&
                            !isSelected &&
                            !row.Attention &&
                            !row.ApprovalFlag &&
                            !_pendingCompletionChecks.Contains(scope))
                        {
                            _pendingCompletionChecks.Add(scope);
                        }
                    }
                }
            }

            foreach (Scope k in _continueAfter.Keys.Where(k => !open.Contains(k.Window) || now >= _continueAfter[k]).ToList())
                _continueAfter.Remove(k);
            foreach (Scope k in _consecutiveContinues.Keys.Where(k => !open.Contains(k.Window) || now - _consecutiveContinues[k].LastAt > ConsecutiveResetWindow).ToList())
                _consecutiveContinues.Remove(k);

            if (_emptyVisits.Count > 32)
            {
                foreach (Scope k in _emptyVisits.Keys.Where(k => !open.Contains(k.Window)).ToList())
                    _emptyVisits.Remove(k);
            }

            foreach (CardID card in _suppressed.Keys.ToList())
            {
                if (!open.Contains(card.Scope.Window))
                {
                    _suppressed.Remove(card);
                    continue;
                }
                WindowView w = snapshot.Window(card.Scope.Window);
                if (w == null || w.Scope != card.Scope) continue;
                bool present = w.Cards.Any(c => c.Id == card);
                Suppression sup = _suppressed[card];
                if (!sup.UntilGone)
                {
                    if (!present || now >= sup.RetryAt) _suppressed.Remove(card);
                }
                else
                {
                    if (present)
                    {
                        sup.AbsentSince = null;
                    }
                    else if (sup.AbsentSince.HasValue && now - sup.AbsentSince.Value >= 0.30)
                    {
                        _suppressed.Remove(card);
                    }
                    else if (!sup.AbsentSince.HasValue)
                    {
                        sup.AbsentSince = now;
                    }
                }
            }

            foreach (ContinuePrompt prompt in _suppressedContinues.Keys.ToList())
            {
                if (!open.Contains(prompt.Scope.Window))
                {
                    _suppressedContinues.Remove(prompt);
                    continue;
                }
                WindowView w = snapshot.Window(prompt.Scope.Window);
                if (w == null || w.Scope != prompt.Scope) continue;
                bool present = w.ContinuePrompt == prompt;
                Suppression sup = _suppressedContinues[prompt];
                if (!sup.UntilGone)
                {
                    if (!present || now >= sup.RetryAt) _suppressedContinues.Remove(prompt);
                }
                else
                {
                    if (present)
                    {
                        sup.AbsentSince = null;
                    }
                    else if (sup.AbsentSince.HasValue && now - sup.AbsentSince.Value >= 0.30)
                    {
                        _suppressedContinues.Remove(prompt);
                    }
                    else if (!sup.AbsentSince.HasValue)
                    {
                        sup.AbsentSince = now;
                    }
                }
            }
        }

        private bool SchedulePress(Approval approval, WindowView w, Trip trip, double now, Delay delay)
        {
            CardView cv = w.Cards.FirstOrDefault(c => c.Approval == approval);
            if (cv == null) return false;
            _pausedWithCard.Add(approval.Card.Scope);
            _pressPlan = new PressPlan
            {
                Approval = approval,
                Presentation = cv.Presentation,
                Trip = trip,
                DiscoveredAt = now,
                Due = now + Math.Max(RecheckGap, delay.Press)
            };
            _state = StateKind.PressScheduled;
            return true;
        }

        private void ScheduleContinue(ContinueIntent intent, Trip trip, double now, Delay delay)
        {
            _continuePlan = new ContinuePlan
            {
                Intent = intent,
                Trip = trip,
                DiscoveredAt = now,
                Due = now + Math.Max(RecheckGap, delay.SendContinue)
            };
            _state = StateKind.ContinueScheduled;
        }

        private Step Resume(Trip trip, double now, bool completed = false, string message = null)
        {
            if (trip != null)
            {
                trip.QuietUntil = now + 0.75;
                trip.StopAfterReturn = completed && _options.Once;
                _trip = trip;
                _state = StateKind.Visiting;
                return new Step { Message = message, Rescan = true };
            }
            if (completed && _options.Once)
            {
                _state = StateKind.Finished;
                return new Step { Message = message, Done = true };
            }
            return Reset(message);
        }

        private Step Finish(Trip trip, string message)
        {
            if (trip.StopAfterReturn)
            {
                _state = StateKind.Finished;
                return new Step { Message = message, Done = true };
            }
            return Reset(message);
        }

        private Step Reset(string message = null)
        {
            _state = StateKind.Idle;
            _pressPlan = null;
            _pressAttempt = null;
            _continuePlan = null;
            _continueAttempt = null;
            _trip = null;
            return new Step { Message = message, Rescan = true };
        }
    }
}
