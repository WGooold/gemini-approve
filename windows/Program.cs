using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;

namespace GeminiApprove
{
    public enum RunMode { Observe, Watch, Dump }

    public sealed class ConfigData
    {
        public int? intervalMs { get; set; }
        public int? maxDepth { get; set; }
        public List<string> allowLabels { get; set; }
        public List<string> denyLabels { get; set; }
        public List<string> preferLabels { get; set; }
        public List<string> rejectLabels { get; set; }
        public List<string> attentionMarkers { get; set; }
        public List<double> pressDelay { get; set; }
        public List<double> followDelay { get; set; }
        public bool? follow { get; set; }
        public bool? switchBack { get; set; }
        public double? followCooldown { get; set; }
        public double? followIdleBackoff { get; set; }
        public string windowlessRecovery { get; set; }
    }

    public sealed class AppOptions
    {
        public MachineOptions Machine = new MachineOptions();
        public LabelPolicy Policy = new LabelPolicy();
        public RunMode Mode = RunMode.Observe;
        public int IntervalMs = 3000;
        public int Depth = 40;
        public double[] PressDelay = new[] { 0.4, 1.2 };
        public double[] FollowDelay = new[] { 0.4, 1.2 };
        public string Filter = null;
        public bool All = false;
        public bool Verbose = false;
        public string ConfigPath = null;

        private readonly Random _rng = new Random();

        public void LoadConfig(ConfigData cfg)
        {
            if (cfg == null) return;
            if (cfg.intervalMs.HasValue) IntervalMs = cfg.intervalMs.Value;
            if (cfg.maxDepth.HasValue) Depth = cfg.maxDepth.Value;
            if (cfg.allowLabels != null) Policy.Allow = new List<string>(cfg.allowLabels);
            if (cfg.denyLabels != null) Policy.Deny.AddRange(cfg.denyLabels);
            if (cfg.preferLabels != null) Policy.Prefer = new List<string>(cfg.preferLabels);
            if (cfg.rejectLabels != null) Policy.Reject = new List<string>(cfg.rejectLabels);
            if (cfg.attentionMarkers != null) Policy.Attention = new List<string>(cfg.attentionMarkers);
            if (cfg.pressDelay != null) PressDelay = cfg.pressDelay.ToArray();
            if (cfg.followDelay != null) FollowDelay = cfg.followDelay.ToArray();
            if (cfg.follow.HasValue) Machine.Follow = cfg.follow.Value;
            if (cfg.switchBack.HasValue) Machine.SwitchBack = cfg.switchBack.Value;
            if (cfg.followCooldown.HasValue) Machine.FollowCooldown = cfg.followCooldown.Value;
            if (cfg.followIdleBackoff.HasValue) Machine.FollowIdleBackoff = cfg.followIdleBackoff.Value;
        }

        public void ParseArgs(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "observe", StringComparison.OrdinalIgnoreCase)) { Mode = RunMode.Observe; continue; }
                if (string.Equals(arg, "watch", StringComparison.OrdinalIgnoreCase)) { Mode = RunMode.Watch; continue; }
                if (string.Equals(arg, "dump", StringComparison.OrdinalIgnoreCase)) { Mode = RunMode.Dump; continue; }

                switch (arg)
                {
                    case "--dry-run": Machine.DryRun = true; break;
                    case "--once": Machine.Once = true; break;
                    case "--no-follow": Machine.Follow = false; break;
                    case "--no-switch-back": Machine.SwitchBack = false; break;
                    case "--all": All = true; break;
                    case "--verbose": Verbose = true; break;
                    case "--filter": Filter = NextValue(args, ref i, arg); break;
                    case "--config": ConfigPath = NextValue(args, ref i, arg); break;
                    case "--labels":
                        Policy.Allow = NextValue(args, ref i, arg).Split(',').ToList();
                        break;
                    case "--deny":
                        Policy.Deny.AddRange(NextValue(args, ref i, arg).Split(','));
                        break;
                    case "--follow-cooldown":
                        double cd;
                        if (!double.TryParse(NextValue(args, ref i, arg), NumberStyles.Float, CultureInfo.InvariantCulture, out cd))
                            throw new ArgumentException(arg + " 需要秒数");
                        Machine.FollowCooldown = cd;
                        break;
                    case "--interval-ms":
                        int ms;
                        if (!int.TryParse(NextValue(args, ref i, arg), out ms))
                            throw new ArgumentException(arg + " 需要整数");
                        IntervalMs = ms;
                        break;
                    case "--depth":
                        int dep;
                        if (!int.TryParse(NextValue(args, ref i, arg), out dep))
                            throw new ArgumentException(arg + " 需要整数");
                        Depth = dep;
                        break;
                    case "-h":
                    case "--help":
                        throw new HelpRequestedException();
                    default:
                        throw new ArgumentException("未知参数：" + arg);
                }
            }
        }

        public void Validate()
        {
            if (IntervalMs < 100 || IntervalMs > 60000 || Depth < 1 || Depth > 80)
                throw new ArgumentException("intervalMs 必须在 100..60000，maxDepth 必须在 1..80");
            ValidateDelayRange("pressDelay", PressDelay);
            ValidateDelayRange("followDelay", FollowDelay);
            if (Machine.FollowCooldown < 0 || Machine.FollowCooldown > 86400 ||
                Machine.FollowIdleBackoff < 0 || Machine.FollowIdleBackoff > 86400)
                throw new ArgumentException("切换冷却和退避必须在 0..86400 秒");

            Policy.Allow = CleanLabels(Policy.Allow);
            Policy.Prefer = CleanLabels(Policy.Prefer);
            Policy.Deny = CleanLabels(Policy.Deny);
            Policy.Reject = CleanLabels(Policy.Reject);
            Policy.Attention = CleanLabels(Policy.Attention);
        }

        private static void ValidateDelayRange(string name, double[] range)
        {
            if (range == null || range.Length != 2 || range[0] < 0 || range[0] > 30 || range[1] < range[0] || range[1] > 30)
                throw new ArgumentException(name + " 必须是两个递增的 0..30 秒数值");
        }

        private static List<string> CleanLabels(IEnumerable<string> values)
        {
            return values.Select(LabelPolicy.NormalizeLabel).Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal).ToList();
        }

        private static string NextValue(string[] args, ref int i, string flag)
        {
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException(flag + " 缺少值");
            return args[++i];
        }

        public double IntervalSeconds { get { return IntervalMs / 1000.0; } }

        public Delay NextDelay()
        {
            double p = PressDelay[0] + _rng.NextDouble() * (PressDelay[1] - PressDelay[0]);
            double n = FollowDelay[0] + _rng.NextDouble() * (FollowDelay[1] - FollowDelay[0]);
            return new Delay { Press = p, Navigation = n };
        }
    }

    public sealed class HelpRequestedException : Exception { }

    public sealed class Logger : IDisposable
    {
        private readonly string _logPath;
        private readonly object _lock = new object();
        private readonly bool _hasConsole;

        public Logger(string logPath)
        {
            _logPath = logPath;
            try { _hasConsole = Console.OpenStandardOutput() != Stream.Null; }
            catch { _hasConsole = false; }

            if (!string.IsNullOrEmpty(_logPath))
            {
                try
                {
                    string dir = Path.GetDirectoryName(_logPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                }
                catch { }
            }
        }

        public void Log(string message)
        {
            string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "] " + message;
            lock (_lock)
            {
                if (_hasConsole)
                {
                    try { Console.WriteLine(line); }
                    catch { }
                }
                if (!string.IsNullOrEmpty(_logPath))
                {
                    try
                    {
                        RotateIfNeeded();
                        File.AppendAllText(_logPath, line + Environment.NewLine, new UTF8Encoding(false));
                    }
                    catch { }
                }
            }
        }

        private void RotateIfNeeded()
        {
            try
            {
                var fi = new FileInfo(_logPath);
                if (fi.Exists && fi.Length > 5 * 1024 * 1024)
                {
                    string backup = _logPath + ".1";
                    if (File.Exists(backup)) File.Delete(backup);
                    File.Move(_logPath, backup);
                }
            }
            catch { }
        }

        public void Dispose() { }
    }

    public static class Program
    {
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        private static void EnableHighDpi()
        {
            try
            {
                // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
                if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
            }
            catch { }
            try { SetProcessDPIAware(); }
            catch { }
        }

        private static double Uptime() { return Clock.Elapsed.TotalSeconds; }

        [STAThread]
        public static int Main(string[] args)
        {
            EnableHighDpi();
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }

            string logPath = Environment.GetEnvironmentVariable("GEMINI_APPROVE_LOG");
            bool hasConsole = false;
            try { hasConsole = Console.OpenStandardOutput() != Stream.Null; } catch { }
            if (string.IsNullOrEmpty(logPath) && !hasConsole)
            {
                logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "gemini-approve.log");
            }
            var options = new AppOptions();

            try
            {
                // Pre-scan for --config so config loads before CLI overrides
                string explicitConfig = null;
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (args[i] == "--config") { explicitConfig = args[i + 1]; break; }
                }

                string configPath = ResolveConfigPath(explicitConfig);
                if (!string.IsNullOrEmpty(configPath) && File.Exists(configPath))
                {
                    string json = File.ReadAllText(configPath, Encoding.UTF8);
                    var serializer = new JavaScriptSerializer();
                    ConfigData cfg = serializer.Deserialize<ConfigData>(json);
                    options.LoadConfig(cfg);
                    options.ConfigPath = configPath;
                }

                options.ParseArgs(args);
                options.Validate();
            }
            catch (HelpRequestedException)
            {
                PrintUsage();
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("配置或参数错误：" + ex.Message);
                return 2;
            }

            using (var logger = new Logger(logPath))
            {
                if (options.Mode == RunMode.Dump)
                {
                    using (var session = new UiaSession(options.Policy, options.Depth))
                    {
                        var pids = UiaSession.FindGeminiProcessIds();
                        var windows = UiaSession.FindGeminiWindows(pids);
                        session.Dump(windows, options.All, options.Filter, line => Console.WriteLine(line));
                    }
                    return 0;
                }

                // Single-instance guard for daemon / normal run
                Mutex mutex = null;
                bool acquired = true;
                if (!options.Machine.DryRun && !options.Machine.Once)
                {
                    bool createdNew;
                    mutex = new Mutex(true, @"Local\GeminiApproveAgent", out createdNew);
                    acquired = createdNew;
                }

                if (!acquired)
                {
                    logger.Log("已有 gemini-approve 实例在运行，退出当前实例。");
                    if (mutex != null) mutex.Dispose();
                    return 0;
                }

                try
                {
                    RunLoop(options, logger);
                    return 0;
                }
                finally
                {
                    if (mutex != null)
                    {
                        try { mutex.ReleaseMutex(); } catch { }
                        mutex.Dispose();
                    }
                }
            }
        }

        private static string ResolveConfigPath(string explicitPath)
        {
            if (!string.IsNullOrEmpty(explicitPath)) return explicitPath;

            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string besideExe = Path.Combine(exeDir, "config.json");
            if (File.Exists(besideExe)) return besideExe;

            string localApp = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "gemini-approve", "config.json");
            if (File.Exists(localApp)) return localApp;

            string cwdCfg = Path.Combine(Environment.CurrentDirectory, "config.json");
            if (File.Exists(cwdCfg)) return cwdCfg;

            return null;
        }

        private static void RunLoop(AppOptions options, Logger logger)
        {
            var machine = new ApprovalMachine(options.Machine);
            UiaSession session = null;
            string lastStatus = "";
            string lastSummary = null;
            double lastSummaryAt = 0;
            bool stopping = false;
            var wakeEvent = new AutoResetEvent(false);

            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                stopping = true;
                wakeEvent.Set();
            };

            Action<string> status = msg =>
            {
                if (!string.Equals(lastStatus, msg, StringComparison.Ordinal))
                {
                    lastStatus = msg;
                    logger.Log(msg);
                }
            };

            string activePidKey = null;

            while (!stopping)
            {
                var pids = UiaSession.FindGeminiProcessIds();
                var windows = UiaSession.FindGeminiWindows(pids);

                if (pids.Count == 0 || windows.Count == 0)
                {
                    if (session != null)
                    {
                        session.Dispose();
                        session = null;
                        activePidKey = null;
                        lastSummary = null;
                        Step endStep = machine.SessionEnded();
                        if (!string.IsNullOrEmpty(endStep.Message)) logger.Log(endStep.Message);
                        if (endStep.Done) break;
                    }
                    status(pids.Count == 0 ? "等待 Gemini 启动" : "等待 Gemini 窗口就绪");
                    wakeEvent.WaitOne(2000);
                    continue;
                }

                string pidKey = string.Join(",", windows.Select(w =>
                {
                    try { return w.Current.NativeWindowHandle.ToString(CultureInfo.InvariantCulture); }
                    catch { return "0"; }
                }).OrderBy(x => x));

                if (session == null || !string.Equals(activePidKey, pidKey, StringComparison.Ordinal))
                {
                    if (session != null) session.Dispose();
                    session = new UiaSession(options.Policy, options.Depth);
                    activePidKey = pidKey;
                    if (options.Mode == RunMode.Observe)
                    {
                        session.OnChange = () => wakeEvent.Set();
                        session.StartObserving(windows);
                    }
                    status(options.Mode.ToString().ToLowerInvariant() + " 启动 windows=" + windows.Count +
                           " UIAObserver=" + session.Observing +
                           " dry-run=" + options.Machine.DryRun +
                           (string.IsNullOrEmpty(options.ConfigPath) ? "" : " config=" + options.ConfigPath));
                }

                double scanStart = Uptime();
                Snapshot snapshot = session.TakeSnapshot(windows);
                double now = Uptime();
                int scanMs = (int)((now - scanStart) * 1000);

                if (options.Verbose)
                {
                    string summary = snapshot.Windows != null
                        ? "窗口=" + snapshot.Windows.Count +
                          " 完整=" + snapshot.Windows.Count(w => w.Complete) +
                          " 选中会话=" + snapshot.Windows.Count(w => w.Scope != null) +
                          " 空闲输入框=" + snapshot.Windows.Count(w => w.ComposerEmpty) +
                          " 待处理=" + snapshot.Windows.Sum(w => w.Rows != null ? w.Rows.Count(r => r.Attention) : 0) +
                          " 确认卡=" + snapshot.Windows.Sum(w => w.Cards.Count)
                        : "窗口列表不可读";
                    if (session.ReadIssues.Count > 0)
                        summary += " 诊断=" + string.Join(",", session.ReadIssues.OrderBy(x => x));

                    if (!string.Equals(summary, lastSummary, StringComparison.Ordinal) || now - lastSummaryAt > 30)
                    {
                        logger.Log("UIA 快照：" + summary + " 读取=" + scanMs + "ms");
                        lastSummary = summary;
                        lastSummaryAt = now;
                    }
                }

                Step step = machine.Tick(snapshot, now, options.NextDelay());
                if (!string.IsNullOrEmpty(step.Message)) logger.Log(step.Message);
                if (options.Verbose && step.Timings.Count > 0)
                {
                    foreach (StepTiming t in step.Timings)
                    {
                        int elapsed = (int)((now - t.StartedAt) * 1000);
                        logger.Log("耗时：" + t.Stage + "=" + elapsed + "ms（本轮 UIA=" + scanMs + "ms）");
                    }
                }

                if (step.Action != null)
                {
                    DispatchFailure? failure = null;
                    if (step.Action.Kind == ActionKind.Press)
                        failure = session.Press(step.Action.Approval);
                    else if (step.Action.Kind == ActionKind.Navigate)
                        failure = session.Navigate(step.Action.Navigation);

                    if (failure.HasValue)
                    {
                        step = machine.DispatchFailed(step.Action, failure.Value, Uptime());
                        if (!string.IsNullOrEmpty(step.Message)) logger.Log(step.Message);
                    }
                }

                if (step.Done) break;

                double waitSec = step.Rescan ? 0.08 : machine.WakeInterval(Uptime(), options.IntervalSeconds);
                // Back off gently if UIA scanning itself is slow
                double scanSec = now - scanStart;
                if (machine.Idle && scanSec > 0.5)
                    waitSec = Math.Max(waitSec, Math.Min(15.0, scanSec * 3.0));

                int waitMs = Math.Max(15, (int)(waitSec * 1000));
                wakeEvent.WaitOne(waitMs);
            }

            if (session != null) session.Dispose();
            wakeEvent.Dispose();
        }

        private static void PrintUsage()
        {
            Console.WriteLine("用法: gemini-approve.exe [observe|watch|dump] [选项]");
            Console.WriteLine("  observe              UIA 事件唤醒 + 轮询兜底（默认）");
            Console.WriteLine("  watch                纯轮询模式");
            Console.WriteLine("  dump [--all] [--filter <词>]  打印当前 Gemini 窗口 UIA 节点");
            Console.WriteLine("  --dry-run            仅观察不点击");
            Console.WriteLine("  --once               确认一次卡片消失后退出");
            Console.WriteLine("  --verbose            打印详细快照与耗时日志");
            Console.WriteLine("  --no-follow          不自动切到「需要注意」会话");
            Console.WriteLine("  --no-switch-back     处理后不切回原会话");
            Console.WriteLine("  --interval-ms <ms>   空闲轮询间隔（100..60000）");
            Console.WriteLine("  --depth <n>          UIA 树最大深度（1..80）");
            Console.WriteLine("  --config <path>      指定 config.json 路径");
        }
    }
}
