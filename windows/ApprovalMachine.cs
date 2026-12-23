using System;
using System.Collections.Generic;
using System.Linq;

namespace GeminiApprove
{
    public sealed class MachineOptions
    {
        public bool Follow = true;
        public bool SwitchBack = true;
        public bool DryRun = false;
        public bool Once = false;
        public double FollowCooldown = 120.0;
        public double FollowIdleBackoff = 600.0;
    }

    public sealed class Navigation : IEquatable<Navigation>
    {
        public Scope From;
        public string To;
        public bool Returning;

        public bool Equals(Navigation other)
        {
            if (ReferenceEquals(other, null)) return false;
            return From == other.From &&
                   string.Equals(To, other.To, StringComparison.Ordinal) &&
                   Returning == other.Returning;
        }
    }

    public enum ActionKind { Press, Navigate }

    public sealed class MachineAction
    {
        public ActionKind Kind;
        public Approval Approval;
        public Navigation Navigation;

        public static MachineAction Press(Approval approval)
        {
            return new MachineAction { Kind = ActionKind.Press, Approval = approval };
        }

        public static MachineAction Navigate(Navigation nav)
        {
            return new MachineAction { Kind = ActionKind.Navigate, Navigation = nav };
        }
    }

    public enum DispatchFailure { Stale, Rejected }

    public struct Delay
    {
        public double Press;
        public double Navigation;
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
            public double? ArrivedAt;
            public double End;
            public double QuietUntil;
            public bool SawCard;
            public bool StopAfterReturn;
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

        private enum StateKind
        {
            Idle,
            PressScheduled,
            VerifyingPress,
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
        private const double RecheckGap = 0.12;
        private const double ActivePoll = 0.15;

        private readonly MachineOptions _options;
        private StateKind _state = StateKind.Idle;
        private PressPlan _pressPlan;
        private PressAttempt _pressAttempt;
        private Trip _trip;
        private double _due;
        private double _deadline;

        private readonly Dictionary<CardID, Suppression> _suppressed = new Dictionary<CardID, Suppression>();
        private readonly Dictionary<Scope, double> _followAfter = new Dictionary<Scope, double>();
        private readonly Dictionary<Scope, double> _followClearableAt = new Dictionary<Scope, double>();
        private readonly Dictionary<Scope, int> _emptyVisits = new Dictionary<Scope, int>();
        private readonly Dictionary<int, double> _navigationQuietUntil = new Dictionary<int, double>();

        public ApprovalMachine(MachineOptions options)
        {
            _options = options;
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
            _trip = null;
            _suppressed.Clear();
            _followAfter.Clear();
            _followClearableAt.Clear();
            _emptyVisits.Clear();
            _navigationQuietUntil.Clear();
            return new Step();
        }

        public Step Tick(Snapshot snapshot, double now, Delay delay)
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
                        if (SchedulePress(card, w, null, now, delay)) return new Step();
                    }
                    if (!_options.Follow || _options.DryRun) return new Step();
                    foreach (WindowView w in readable)
                    {
                        double quietUntil;
                        if (_navigationQuietUntil.TryGetValue(w.Id, out quietUntil) && now < quietUntil) continue;
                        Scope origin = w.Scope;
                        if (origin == null || w.Cards.Count > 0) continue;
                        RowView originRow = w.Row(origin.Conversation);
                        if (originRow == null || !originRow.Actionable) continue;

                        RowView targetRow = w.Rows.FirstOrDefault(r =>
                        {
                            var t = new Scope(w.Id, r.Id);
                            double after;
                            bool cooled = !_followAfter.TryGetValue(t, out after) || now >= after;
                            return t != origin && r.Actionable && r.Attention && cooled;
                        });
                        if (targetRow != null)
                        {
                            var target = new Scope(w.Id, targetRow.Id);
                            double due = now + Math.Max(RecheckGap, delay.Navigation);
                            _trip = new Trip { Origin = origin, Target = target, DiscoveredAt = now };
                            _due = due;
                            _deadline = due + RefreshBudget;
                            _state = StateKind.FollowScheduled;
                            return new Step();
                        }
                    }
                    return new Step();

                case StateKind.PressScheduled:
                    {
                        PressPlan plan = _pressPlan;
                        Scope scope = plan.Approval.Card.Scope;
                        if (snapshot.Lost(scope))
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
                        if (snapshot.Lost(card.Scope))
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

                case StateKind.FollowScheduled:
                    {
                        Trip trip = _trip;
                        if (snapshot.Lost(trip.Origin) || now >= _deadline) return Reset();
                        WindowView w = snapshot.Window(trip.Origin.Window);
                        if (w == null || w.Scope != trip.Origin) return new Step();
                        RowView originRow = w.Row(trip.Origin.Conversation);
                        RowView targetRow = w.Row(trip.Target.Conversation);
                        if (w.Cards.Count > 0 || originRow == null || !originRow.Actionable ||
                            targetRow == null || !targetRow.Attention || !targetRow.Actionable)
                        {
                            return Reset();
                        }
                        if (now < _due) return new Step();

                        _followAfter[trip.Target] = now + _options.FollowCooldown;
                        _followClearableAt[trip.Target] = now + 3.0;
                        trip.SwitchRequestedAt = now;
                        _deadline = now + RefreshBudget;
                        _state = StateKind.AwaitingArrival;
                        var step = new Step
                        {
                            Action = MachineAction.Navigate(new Navigation { From = trip.Origin, To = trip.Target.Conversation, Returning = false }),
                            Message = "尝试切到待处理会话 [" + trip.Target.Conversation + "]"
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
                            trip.ArrivedAt = now;
                            trip.QuietUntil = now + 4.0;
                            trip.End = now + 20.0;
                            _state = StateKind.Visiting;

                            var step = new Step { Message = "已到达待处理会话 [" + trip.Target.Conversation + "]" };
                            if (trip.SwitchRequestedAt.HasValue)
                                step.Timings.Add(new StepTiming { Stage = "切换请求→选中目标", StartedAt = trip.SwitchRequestedAt.Value });

                            Approval candidate = NextCard(w, now);
                            if (candidate != null)
                            {
                                trip.SawCard = true;
                                _emptyVisits[trip.Target] = 0;
                                double? arr = trip.ArrivedAt;
                                trip.ArrivedAt = null;
                                if (SchedulePress(candidate, w, trip, now, delay) && arr.HasValue)
                                    step.Timings.Add(new StepTiming { Stage = "选中目标→首张可按卡片", StartedAt = arr.Value });
                            }
                            return step;
                        }
                        if (now >= _deadline || (snapshot.Lost(trip.Origin) && snapshot.Lost(trip.Target)))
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
                        if (snapshot.Lost(trip.Target)) return Finish(trip, "会话已变化，不自动切回");
                        WindowView w = snapshot.Window(trip.Target.Window);
                        if (w != null && w.Scope == trip.Target)
                        {
                            if (w.Cards.Count > 0) trip.SawCard = true;
                            if (!trip.StopAfterReturn && now < trip.End)
                            {
                                Approval card = NextCard(w, now);
                                if (card != null)
                                {
                                    var step = new Step();
                                    if (trip.ArrivedAt.HasValue)
                                    {
                                        step.Timings.Add(new StepTiming { Stage = "选中目标→首张可按卡片", StartedAt = trip.ArrivedAt.Value });
                                        trip.ArrivedAt = null;
                                    }
                                    if (SchedulePress(card, w, trip, now, delay)) return step;
                                }
                            }
                        }
                        if (!trip.StopAfterReturn && now < Math.Min(trip.QuietUntil, trip.End)) return new Step();

                        int attemptCount;
                        _emptyVisits.TryGetValue(trip.Target, out attemptCount);
                        double[] ladder = new[] { 30.0, 60.0, 120.0, Math.Max(120.0, _options.FollowIdleBackoff) };
                        double retry = trip.SawCard ? _options.FollowCooldown : ladder[Math.Min(attemptCount, ladder.Length - 1)];
                        _emptyVisits[trip.Target] = trip.SawCard ? 0 : attemptCount + 1;
                        _followAfter[trip.Target] = now + retry;
                        _followClearableAt[trip.Target] = now + 3.0;
                        string msg = trip.SawCard ? null : "目标未发现确认卡，" + (int)retry + " 秒后再看";
                        if (!_options.SwitchBack) return Finish(trip, msg);

                        _due = now + Math.Max(RecheckGap, delay.Navigation);
                        _deadline = _due + RefreshBudget;
                        _state = StateKind.ReturnScheduled;
                        return new Step { Message = msg };
                    }

                case StateKind.ReturnScheduled:
                    {
                        Trip trip = _trip;
                        if (snapshot.Lost(trip.Target) || now >= _deadline)
                            return Finish(trip, "未自动切回：原访问信息已变化或不可读");
                        WindowView w = snapshot.Window(trip.Target.Window);
                        if (w == null || w.Scope != trip.Target) return new Step();
                        RowView originRow = w.Row(trip.Origin.Conversation);
                        if (originRow == null || !originRow.Actionable)
                            return Finish(trip, "未自动切回：输入框正在使用或原会话不可用");

                        if (!trip.StopAfterReturn && now < trip.End)
                        {
                            Approval card = NextCard(w, now);
                            if (card != null)
                            {
                                trip.SawCard = true;
                                var step = new Step();
                                if (trip.ArrivedAt.HasValue)
                                {
                                    step.Timings.Add(new StepTiming { Stage = "选中目标→首张可按卡片", StartedAt = trip.ArrivedAt.Value });
                                    trip.ArrivedAt = null;
                                }
                                if (SchedulePress(card, w, trip, now, delay)) return step;
                            }
                        }
                        if (now < _due) return new Step();

                        _deadline = now + RefreshBudget;
                        _state = StateKind.VerifyingReturn;
                        return new Step
                        {
                            Action = MachineAction.Navigate(new Navigation { From = trip.Target, To = trip.Origin.Conversation, Returning = true })
                        };
                    }

                case StateKind.VerifyingReturn:
                    {
                        Trip trip = _trip;
                        WindowView w = snapshot.Window(trip.Origin.Window);
                        if (w != null && w.Scope == trip.Origin && now <= _deadline)
                            return Finish(trip, "已切回原会话");
                        if (now >= _deadline || (snapshot.Lost(trip.Origin) && snapshot.Lost(trip.Target)))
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

        private void Maintain(Snapshot snapshot, double now)
        {
            if (snapshot.Windows == null) return;
            var open = new HashSet<int>(snapshot.Windows.Select(w => w.Id));

            foreach (int k in _navigationQuietUntil.Keys.Where(k => !open.Contains(k) || now >= _navigationQuietUntil[k]).ToList())
                _navigationQuietUntil.Remove(k);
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
                double clearAt;
                if (_followClearableAt.TryGetValue(k, out clearAt) && now < clearAt) continue;
                WindowView w = snapshot.Window(k.Window);
                if (w != null && w.Complete && w.Scope != null && w.Scope != k)
                {
                    RowView r = w.Row(k.Conversation);
                    if (r != null && !r.Attention)
                    {
                        _followAfter.Remove(k);
                        _followClearableAt.Remove(k);
                        _emptyVisits.Remove(k);
                    }
                }
            }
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
        }

        private bool SchedulePress(Approval approval, WindowView w, Trip trip, double now, Delay delay)
        {
            CardView cv = w.Cards.FirstOrDefault(c => c.Approval == approval);
            if (cv == null) return false;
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
            _trip = null;
            return new Step { Message = message, Rescan = true };
        }
    }
}
