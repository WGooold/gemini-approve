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

    public sealed class AutoContinueConfigData
    {
        public bool? enabled { get; set; }
        public bool? checkOnComplete { get; set; }
        public double? completionConfirmSeconds { get; set; }
        public double? minRunSeconds { get; set; }
        public bool? adaptiveMinRun { get; set; }
        public double? maxMinRunSeconds { get; set; }
        public double? adaptiveRatio { get; set; }
        public int? adaptiveMinSamples { get; set; }
        public int? adaptiveWindow { get; set; }
        public string message { get; set; }
        public List<string> mcpHandles { get; set; }
        public bool? autoDiscoverMcps { get; set; }
        public List<string> matchPhrases { get; set; }
        public List<string> sendButtonLabels { get; set; }
        public List<string> stopButtonLabels { get; set; }
        public double? cooldown { get; set; }
        public int? maxConsecutive { get; set; }
        public List<double> delay { get; set; }
    }

    public sealed class PersistedContinueStats
    {
        public List<double> samples { get; set; }
        public List<string> mutedConversations { get; set; }
        public string updatedAt { get; set; }
    }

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
        public double? followMinRunSeconds { get; set; }
        public double? followCooldown { get; set; }
        public double? followIdleBackoff { get; set; }
        public string windowlessRecovery { get; set; }
        public AutoContinueConfigData autoContinue { get; set; }
    }

    public sealed class AppOptions
    {
        public MachineOptions Machine = new MachineOptions();
        public LabelPolicy Policy = new LabelPolicy();
        public RunMode Mode = RunMode.Observe;
        public int IntervalMs = 2750;
        public int Depth = 40;
        public double[] PressDelay = new[] { 0.4, 1.2 };
        public double[] FollowDelay = new[] { 0.4, 1.2 };
        public double[] ContinueDelay = new[] { 1.0, 2.0 };
        public string Filter = null;
        public bool All = false;
        public bool Verbose = false;
        public string ConfigPath = null;
        public string StatsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "gemini-approve", "continue-stats.json");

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
            if (cfg.followMinRunSeconds.HasValue) Machine.FollowMinRunSeconds = cfg.followMinRunSeconds.Value;
            if (cfg.followCooldown.HasValue) Machine.FollowCooldown = cfg.followCooldown.Value;
            if (cfg.followIdleBackoff.HasValue) Machine.FollowIdleBackoff = cfg.followIdleBackoff.Value;

            if (cfg.autoContinue != null)
            {
                AutoContinueConfigData ac = cfg.autoContinue;
                bool enabled = ac.enabled.HasValue ? ac.enabled.Value : Policy.AutoContinue.Enabled;
                Policy.AutoContinue.Enabled = enabled;
                Machine.AutoContinue = enabled;

                if (ac.checkOnComplete.HasValue) Machine.CheckOnComplete = ac.checkOnComplete.Value;
                if (ac.completionConfirmSeconds.HasValue) Machine.CompletionConfirmSeconds = ac.completionConfirmSeconds.Value;
                if (ac.minRunSeconds.HasValue) Machine.ContinueMinRunSeconds = ac.minRunSeconds.Value;
                if (ac.adaptiveMinRun.HasValue) Machine.ContinueAdaptiveMinRun = ac.adaptiveMinRun.Value;
                if (ac.maxMinRunSeconds.HasValue) Machine.ContinueMaxMinRunSeconds = ac.maxMinRunSeconds.Value;
                if (ac.adaptiveRatio.HasValue) Machine.ContinueAdaptiveRatio = ac.adaptiveRatio.Value;
                if (ac.adaptiveMinSamples.HasValue) Machine.ContinueAdaptiveMinSamples = ac.adaptiveMinSamples.Value;
                if (ac.adaptiveWindow.HasValue) Machine.ContinueAdaptiveWindow = ac.adaptiveWindow.Value;
                if (ac.message != null)
                {
                    Policy.AutoContinue.Message = ac.message;
                    Machine.ContinueMessage = ac.message;
                }
                if (ac.mcpHandles != null)
                {
                    List<string> cleanedMcps = CleanMcpHandles(ac.mcpHandles);
                    Policy.AutoContinue.McpHandles = new List<string>(cleanedMcps);
                    Machine.ContinueMcpHandles = new List<string>(cleanedMcps);
                }
                if (ac.autoDiscoverMcps.HasValue)
                {
                    Policy.AutoContinue.AutoDiscoverMcps = ac.autoDiscoverMcps.Value;
                    Machine.ContinueAutoDiscoverMcps = ac.autoDiscoverMcps.Value;
                }
                if (ac.matchPhrases != null) Policy.AutoContinue.MatchPhrases = new List<string>(ac.matchPhrases);
                if (ac.sendButtonLabels != null) Policy.AutoContinue.SendButtonLabels = new List<string>(ac.sendButtonLabels);
                if (ac.stopButtonLabels != null) Policy.AutoContinue.StopButtonLabels = new List<string>(ac.stopButtonLabels);
                if (ac.cooldown.HasValue) Machine.ContinueCooldown = ac.cooldown.Value;
                if (ac.maxConsecutive.HasValue) Machine.ContinueMaxConsecutive = ac.maxConsecutive.Value;
                if (ac.delay != null) ContinueDelay = ac.delay.ToArray();
            }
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
                    case "--auto-continue":
                        Machine.AutoContinue = true;
                        Policy.AutoContinue.Enabled = true;
                        break;
                    case "--no-auto-continue":
                        Machine.AutoContinue = false;
                        Policy.AutoContinue.Enabled = false;
                        break;
                    case "--continue-message":
                        string cmsg = NextValue(args, ref i, arg);
                        Machine.ContinueMessage = cmsg;
                        Policy.AutoContinue.Message = cmsg;
                        break;
                    case "--continue-mcp":
                        List<string> cliMcps = CleanMcpHandles(NextValue(args, ref i, arg).Split(','));
                        Machine.ContinueMcpHandles = new List<string>(cliMcps);
                        Policy.AutoContinue.McpHandles = new List<string>(cliMcps);
                        break;
                    case "--no-continue-mcp":
                        Machine.ContinueMcpHandles = new List<string>();
                        Policy.AutoContinue.McpHandles = new List<string>();
                        Machine.ContinueAutoDiscoverMcps = false;
                        Policy.AutoContinue.AutoDiscoverMcps = false;
                        break;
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
                    case "--follow-min-run":
                        double fmr;
                        if (!double.TryParse(NextValue(args, ref i, arg), NumberStyles.Float, CultureInfo.InvariantCulture, out fmr))
                            throw new ArgumentException(arg + " 需要秒数");
                        Machine.FollowMinRunSeconds = fmr;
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
            ValidateDelayRange("autoContinue.delay", ContinueDelay);

            double[] durations = new[]
            {
                Machine.FollowMinRunSeconds,
                Machine.FollowCooldown,
                Machine.FollowIdleBackoff,
                Machine.ContinueCooldown,
                Machine.ContinueMinRunSeconds,
                Machine.ContinueMaxMinRunSeconds
            };
            foreach (double d in durations)
            {
                if (d < 0 || d > 86400)
                    throw new ArgumentException("冷却和退避必须在 0..86400 秒");
            }
            if (Machine.CompletionConfirmSeconds < 0 || Machine.CompletionConfirmSeconds > 120)
                throw new ArgumentException("autoContinue.completionConfirmSeconds 必须在 0..120 秒");
            if (Machine.ContinueMaxMinRunSeconds < Machine.ContinueMinRunSeconds)
                throw new ArgumentException("autoContinue.maxMinRunSeconds 不能小于 minRunSeconds");
            if (Machine.ContinueAdaptiveRatio < 0.1 || Machine.ContinueAdaptiveRatio > 1.0)
                throw new ArgumentException("autoContinue.adaptiveRatio 必须在 0.1..1.0");
            if (Machine.ContinueAdaptiveMinSamples < 1 || Machine.ContinueAdaptiveMinSamples > 100 ||
                Machine.ContinueAdaptiveWindow < 1 || Machine.ContinueAdaptiveWindow > 200)
                throw new ArgumentException("autoContinue 自适应样本数/窗口大小超出有效范围");
            if (Machine.ContinueMaxConsecutive < 1 || Machine.ContinueMaxConsecutive > 100)
                throw new ArgumentException("autoContinue.maxConsecutive 必须在 1..100");

            Machine.ContinueMessage = (Machine.ContinueMessage ?? "").Trim();
            Policy.AutoContinue.Message = Machine.ContinueMessage;
            if (Machine.AutoContinue && string.IsNullOrEmpty(Machine.ContinueMessage))
                throw new ArgumentException("autoContinue.message 不能为空");

            Machine.ContinueMcpHandles = CleanMcpHandles(Machine.ContinueMcpHandles);
            Policy.AutoContinue.McpHandles = new List<string>(Machine.ContinueMcpHandles);
            Policy.AutoContinue.AutoDiscoverMcps = Machine.ContinueAutoDiscoverMcps;

            Policy.Allow = CleanLabels(Policy.Allow);
            Policy.Prefer = CleanLabels(Policy.Prefer);
            Policy.Deny = CleanLabels(Policy.Deny);
            Policy.Reject = CleanLabels(Policy.Reject);
            Policy.Attention = CleanLabels(Policy.Attention);

            Policy.AutoContinue.MatchPhrases = (Policy.AutoContinue.MatchPhrases ?? new List<string>())
                .Select(s => (s ?? "").Trim())
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            Policy.AutoContinue.SendButtonLabels = (Policy.AutoContinue.SendButtonLabels ?? new List<string>())
                .Select(AutoContinuePolicy.ButtonLabel)
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            Policy.AutoContinue.StopButtonLabels = (Policy.AutoContinue.StopButtonLabels ?? new List<string>())
                .Select(AutoContinuePolicy.ButtonLabel)
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.Ordinal)
                .ToList();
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

        private static List<string> CleanMcpHandles(IEnumerable<string> values)
        {
            var result = new List<string>();
            if (values == null) return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in values)
            {
                string clean = AutoContinuePolicy.CleanMcpHandle(raw);
                string key = AutoContinuePolicy.NormalizeMcpKey(clean);
                if (!string.IsNullOrEmpty(clean) && !string.IsNullOrEmpty(key) &&
                    !AutoContinuePolicy.IsBuiltinNonMcpMention(clean) && seen.Add(key))
                {
                    result.Add(clean);
                }
            }
            return result;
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
            double c = ContinueDelay[0] + _rng.NextDouble() * (ContinueDelay[1] - ContinueDelay[0]);
            return new Delay { Press = p, Navigation = n, SendContinue = c };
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
                    string cfgDir = Path.GetDirectoryName(configPath);
                    if (!string.IsNullOrEmpty(cfgDir))
                    {
                        options.StatsPath = Path.Combine(cfgDir, "continue-stats.json");
                    }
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

        private static void LoadContinueStats(string path, double minRunFloor, out List<double> samples, out List<string> mutedConversations)
        {
            samples = new List<double>();
            mutedConversations = new List<string>();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            double minValid = Math.Max(1.0, minRunFloor);
            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                var serializer = new JavaScriptSerializer();
                PersistedContinueStats stats = serializer.Deserialize<PersistedContinueStats>(json);
                if (stats != null)
                {
                    if (stats.samples != null)
                    {
                        foreach (double s in stats.samples)
                        {
                            if (!double.IsNaN(s) && !double.IsInfinity(s) && s >= minValid)
                                samples.Add(s);
                        }
                    }
                    if (stats.mutedConversations != null)
                    {
                        foreach (string cid in stats.mutedConversations)
                        {
                            if (!string.IsNullOrWhiteSpace(cid))
                            {
                                string trimmed = cid.Trim();
                                if (ApprovalMachine.IsRealConversationId(trimmed))
                                    mutedConversations.Add(trimmed);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private static bool SaveContinueStats(string path, List<double> samples, List<string> mutedConversations, Logger logger)
        {
            if (string.IsNullOrEmpty(path)) return true;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var payload = new PersistedContinueStats
                {
                    samples = samples ?? new List<double>(),
                    mutedConversations = mutedConversations ?? new List<string>(),
                    updatedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
                };
                var serializer = new JavaScriptSerializer();
                string json = serializer.Serialize(payload);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(tmp, path, null, true);
                    }
                    catch
                    {
                        File.Copy(tmp, path, true);
                        try { File.Delete(tmp); } catch { }
                    }
                }
                else
                {
                    File.Move(tmp, path);
                }
                return true;
            }
            catch (Exception ex)
            {
                if (logger != null) logger.Log("保存自动继续统计失败：" + ex.Message);
                return false;
            }
        }

        private static void RunLoop(AppOptions options, Logger logger)
        {
            List<double> initialSamples;
            List<string> initialMuted;
            LoadContinueStats(options.StatsPath, options.Machine.ContinueMinRunSeconds, out initialSamples, out initialMuted);
            var machine = new ApprovalMachine(options.Machine, initialSamples, initialMuted);
            UiaSession session = null;
            string lastStatus = "";
            string lastSummary = null;
            double lastSummaryAt = 0;
            bool stopping = false;
            bool pendingStatsSave = false;
            double? windowsMissingSince = null;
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
            double lastScanCompletedAt = -10.0;
            bool pendingRescan = false;

            while (!stopping)
            {
                if (session != null && machine.Idle && !pendingRescan)
                {
                    double minIdleGap = Math.Min(0.45, options.IntervalSeconds);
                    while (!stopping)
                    {
                        double rem = minIdleGap - (Uptime() - lastScanCompletedAt);
                        if (rem <= 0.005) break;
                        Thread.Sleep(Math.Min(50, Math.Max(10, (int)(rem * 1000))));
                    }
                    if (stopping) break;
                    wakeEvent.Reset();
                }

                var pids = UiaSession.FindGeminiProcessIds();
                var windows = UiaSession.FindGeminiWindows(pids);

                if (pids.Count == 0 || windows.Count == 0)
                {
                    double missingNow = Uptime();
                    if (pids.Count > 0 && session != null)
                    {
                        if (!windowsMissingSince.HasValue) windowsMissingSince = missingNow;
                        if (missingNow - windowsMissingSince.Value < ApprovalMachine.WindowCloseGraceSeconds)
                        {
                            Step graceStep = machine.Tick(new Snapshot { Windows = new List<WindowView>() }, missingNow, options.NextDelay());
                            if (!string.IsNullOrEmpty(graceStep.Message)) logger.Log(graceStep.Message);
                            if (graceStep.RecordedContinueRun.HasValue || graceStep.MutedConversationsChanged)
                                pendingStatsSave = true;
                            if (pendingStatsSave && SaveContinueStats(options.StatsPath, machine.ContinueTimingSamples, machine.MutedConversations, logger))
                                pendingStatsSave = false;
                            if (graceStep.Done) break;
                            wakeEvent.WaitOne(500);
                            continue;
                        }
                    }

                    windowsMissingSince = null;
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

                windowsMissingSince = null;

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
                    int sampleCount = machine.ContinueTimingSamples.Count;
                    string sampleInfo = sampleCount > 0 ? "(" + sampleCount + "样本)" : "";
                    string mcpInfo = options.Machine.ContinueMcpHandles != null && options.Machine.ContinueMcpHandles.Count > 0
                        ? string.Join(",", options.Machine.ContinueMcpHandles.Select(h => "@" + h))
                        : (options.Machine.ContinueAutoDiscoverMcps ? "auto" : "off");
                    status(options.Mode.ToString().ToLowerInvariant() + " 启动 windows=" + windows.Count +
                           " UIAObserver=" + session.Observing +
                           " dry-run=" + options.Machine.DryRun +
                           " follow=" + options.Machine.Follow +
                           " follow-min-run=" + (int)options.Machine.FollowMinRunSeconds + "s" +
                           " switch-back=" + options.Machine.SwitchBack +
                           " auto-continue=" + options.Machine.AutoContinue +
                           " min-run=" + (int)machine.EffectiveMinRunSeconds + "s" + sampleInfo +
                           " mcp=[" + mcpInfo + "]" +
                           (string.IsNullOrEmpty(options.ConfigPath) ? "" : " config=" + options.ConfigPath));
                }

                double scanStart = Uptime();
                Snapshot snapshot = session.TakeSnapshot(windows);
                double now = Uptime();
                lastScanCompletedAt = now;
                int scanMs = (int)((now - scanStart) * 1000);

                if (options.Verbose)
                {
                    string summary = snapshot.Windows != null
                        ? "窗口=" + snapshot.Windows.Count +
                          " 完整=" + snapshot.Windows.Count(w => w.Complete) +
                          " 选中会话=" + snapshot.Windows.Count(w => w.Scope != null) +
                          " 空闲输入框=" + snapshot.Windows.Count(w => w.ComposerEmpty) +
                          " 生成中=" + snapshot.Windows.Count(w => w.IsGenerating) +
                          " 待确认旗标=" + snapshot.Windows.Sum(w => w.Rows != null ? w.Rows.Count(r => r.ApprovalFlag) : 0) +
                          " 未读蓝点=" + snapshot.Windows.Sum(w => w.Rows != null ? w.Rows.Count(r => r.Attention && !r.ApprovalFlag) : 0) +
                          " 后台运行=" + snapshot.Windows.Sum(w => w.Rows != null ? w.Rows.Count(r => r.InProgress) : 0) +
                          " 确认卡=" + snapshot.Windows.Sum(w => w.Cards.Count) +
                          " 自动继续候选=" + snapshot.Windows.Count(w => w.ContinuePrompt != null)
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
                if (step.RecordedContinueRun.HasValue || step.MutedConversationsChanged)
                {
                    pendingStatsSave = true;
                    if (step.RecordedContinueRun.HasValue)
                    {
                        logger.Log("已记录单轮上限耗时 " + (int)step.RecordedContinueRun.Value + "s（样本=" +
                                   machine.ContinueTimingSamples.Count + "，当前切屏阈值=" +
                                   (int)machine.EffectiveMinRunSeconds + "s）");
                    }
                }
                if (pendingStatsSave)
                {
                    if (SaveContinueStats(options.StatsPath, machine.ContinueTimingSamples, machine.MutedConversations, logger))
                        pendingStatsSave = false;
                }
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
                    else if (step.Action.Kind == ActionKind.SendContinue)
                        failure = session.SendContinue(step.Action.Continue);

                    if (failure.HasValue)
                    {
                        step = machine.DispatchFailed(step.Action, failure.Value, Uptime());
                        if (!string.IsNullOrEmpty(step.Message)) logger.Log(step.Message);
                    }
                }

                if (step.Done) break;

                pendingRescan = step.Rescan;
                double waitSec = step.Rescan ? 0.08 : machine.WakeInterval(Uptime(), options.IntervalSeconds);
                double scanSec = now - scanStart;
                if (machine.Idle && scanSec > 0.5)
                    waitSec = Math.Max(waitSec, Math.Min(15.0, scanSec * 3.0));

                int waitMs = Math.Max(15, (int)(waitSec * 1000));
                wakeEvent.WaitOne(waitMs);
            }

            if (pendingStatsSave)
            {
                SaveContinueStats(options.StatsPath, machine.ContinueTimingSamples, machine.MutedConversations, logger);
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
            Console.WriteLine("  --dry-run            仅观察不点击、不切换、不自动发送");
            Console.WriteLine("  --once               确认一次卡片消失或自动继续后退出");
            Console.WriteLine("  --verbose            打印详细快照与耗时日志");
            Console.WriteLine("  --no-follow          不自动切到「需要注意」会话");
            Console.WriteLine("  --follow-min-run <s> 后台会话至少运行 s 秒才允许自动切入（默认：1800）");
            Console.WriteLine("  --no-switch-back     处理后不切回原会话");
            Console.WriteLine("  --auto-continue      启用步数上限自动发送「继续」");
            Console.WriteLine("  --no-auto-continue   禁用步数上限自动发送「继续」");
            Console.WriteLine("  --continue-message <词>  自定义自动继续发送文本（默认：继续）");
            Console.WriteLine("  --continue-mcp <列表>    自动继续时挂载的 @MCP 名称列表（逗号分隔）");
            Console.WriteLine("  --no-continue-mcp        自动继续时不挂载 @MCP");
            Console.WriteLine("  --interval-ms <ms>   空闲轮询间隔（100..60000）");
            Console.WriteLine("  --depth <n>          UIA 树最大深度（1..80）");
            Console.WriteLine("  --config <path>      指定 config.json 路径");
        }
    }
}
