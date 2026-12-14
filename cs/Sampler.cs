// 三层采样器 + UCI/UCCI 协议壳。对应 xq/uci_engine.py。
//
// 设计要点（与 Python 版一致）：
//   * stdout 只允许协议行，任何调试信息走 stderr 与日志文件
//   * 握手不等初始化：重活丢后台线程，isready 最多等 1.5s
//   * 任何异常都要退化成一个合法 bestmove，绝不能让 GUI 等死
//   * 搜索跑在工作线程，stop / position 能立刻生效

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace Hulai
{
    internal sealed class OptionDef
    {
        public string Name;
        public string Type;
        public string Def;
        public int Min;
        public int Max;
        public bool Ranged;

        public OptionDef(string name, string type, string def, int min, int max, bool ranged)
        {
            Name = name;
            Type = type;
            Def = def;
            Min = min;
            Max = max;
            Ranged = ranged;
        }
    }

    internal sealed class SampleResult
    {
        public string Move;
        public int Cp;
        public int? Mate;
        public double P;
        /// <summary>实际搜到的层数（到点截断时可能小于配置的 Depth）。</summary>
        public int Depth;
    }

    internal sealed class Sampler
    {
        public const string Name = "hulai";
        public const string Version = "2.2.0";
        public const string Author = "xiangqi_hulai";

        // 握手必须在 GUI 的超时窗口内回，所以重活全部丢到后台线程
        private const int HandshakeDeadlineMs = 500;

        // isready 最多为初始化等这么久。原值 1500ms 太贪：GUI 的"加载超时"常见是 1-2 秒，
        // 慢机器上初始化一旦超过它，GUI 就直接报「引擎未在预期时间内响应」。
        // 现在宁可先回 readyok，把等待挪到第一步棋（有上限、有兜底）。
        private const int ReadyWaitMs = 900;

        // go 最多为初始化等这么久（有预算时还会被预算夹住）。等不到就给合法着，绝不让 GUI 干等。
        private const int GoInitWaitMs = 4000;

        // 让在途搜索退出的上限。超时就放弃 join：结果靠 gen 作废，bestmove 靠 watchdog 兜底。
        private const int HaltJoinMs = 2000;

        // 单步搜索的硬上限（watchdog 兜底点）= 目标时长 + 这个余量
        private const int SearchWatchdogSlackMs = 1200;

        // 补齐时提前收手：GUI 的计时从"它发出 go"开始算，管道往返还有 10~15ms。
        // 固定 15ms 在 1000ms 预算下会被 GUI 的计时器正好卡住（实测 3 次被判到时限），
        // 改成按预算取 8%，夹在 [20,200] ms。
        private const int PadGuardMinMs = 20;
        private const int PadGuardMaxMs = 200;

        // v2.2.0：深度不再被"预算"压低。下限只挡 0 / 负数，上限 64 是个理智值
        // （象棋里没有哪个局面在 64 层前就"搜不完还算得动"，超了只是耗电）。
        private const int MinDepth = 1;
        private const int MaxDepth = 64;

        private const int ThinkMinMs = 100;
        private const int ThinkMaxMs = 30000;
        private const int MaxDeltaCp = 300;
        private const int MaxMateDelta = 1500;

        // ---- 换引擎的尺度换算（v2.1.0）----
        // τ（63~78）是在 Duffish3 的 cp 尺度上拟合的。Pikafish 报的 Δcp 更小更平
        // （depth 8 / MultiPV 16 中位 Δ≈84，Duffish3 depth 6 / MultiPV 8 中位 Δ≈57），
        // 直接把它的 Δ 丢进 exp(−Δ/τ) 等于偷偷把温度调高：着法分布明显变散、top1 掉 4pp。
        // 这个系数把 Δ 换算回 Duffish3 那把尺子，取法是「分布熵对齐」：在留出集
        // 1800 个局面上令平均熵等于 Duffish3 版基线的 1.436 nat，解得 4.11。
        // 熵不涉及人类着法，所以这不是拿验收指标反调参数（推导见 docs/技术说明.md §5）。
        private const double DeltaScale = 4.11;

        private static readonly int[] DepthTable = new int[]
        {
            2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16
        };

        private static readonly double[] CostTable = new double[]
        {
            1, 3, 6, 10, 20, 45, 100, 200, 400, 800, 1600, 3200, 6400, 12800, 25600
        };

        public static readonly OptionDef[] OptionDefs = new OptionDef[]
        {
            new OptionDef("Hash", "spin", "64", 1, 4096, true),
            new OptionDef("Threads", "spin", "1", 1, 32, true),
            new OptionDef("Depth", "spin", "8", 1, 64, true),
            new OptionDef("MultiPV", "spin", "16", 2, 32, true),
            new OptionDef("Level", "spin", "2", 1, 3, true),
            new OptionDef("Temperature", "spin", "100", 10, 1000, true),
            new OptionDef("BookWeight", "spin", "-1", -1, 100, true),
            new OptionDef("BookEnabled", "check", "true", 0, 0, false),
            new OptionDef("BookFile", "string", "auto", 0, 0, false),
            new OptionDef("RepeatBan", "spin", "3", 0, 20, true),
            new OptionDef("ThinkRandomMin", "spin", "0", -30000, 30000, true),
            new OptionDef("ThinkRandMax", "spin", "0", -30000, 30000, true),
            new OptionDef("Seed", "spin", "0", 0, 999999, true)
        };

        private static readonly Dictionary<string, string> OptCanon = BuildCanon();

        private static Dictionary<string, string> BuildCanon()
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            for (int i = 0; i < OptionDefs.Length; i++)
            {
                d[OptionDefs[i].Name.ToLowerInvariant()] = OptionDefs[i].Name;
            }
            return d;
        }

        public Dictionary<string, object> Opt;
        public Dictionary<string, BucketParams> Buckets;
        public Hulai.Book Prior;
        public Random Rng;
        public Random PadRng;
        public Dictionary<int, double> Cost;
        public List<string> Banned;
        public Board Pos;
        public Board AfterMy;
        public Engine Eng;
        public readonly object EngLock = new object();
        public readonly ManualResetEventSlim Ready = new ManualResetEventSlim(false);
        public Thread SearchThread;
        public volatile bool StopFlag;
        public Canceller Cancel;
        public string Pending;
        public int Gen;
        public bool OptDirty;

        // ---- 兜底设施：保证每条 go 都一定有 bestmove ----
        // 单步硬截止时刻（Clock.NowMs 绝对值，0 = 不设）；用 long 以便跨线程读写
        private long searchDeadlineMs;
        // 已经为哪一代发过 bestmove（每个 gen 只允许一条）
        private int bestmoveGen = -1;
        // ucinewgame 提前到达时先记账，等引擎起来再补发
        private volatile bool pendingNewGame;

        // 诊断：握手完成时刻 / 最后一条命令的时刻与内容
        private double handshakeMs;
        private double lastCmdMs;
        private string lastCmd;
        private string lastProto = "uci";
        private bool handshakeRetried;
        private bool proactiveReadySent;

        public Sampler()
        {
            Opt = new Dictionary<string, object>();
            for (int i = 0; i < OptionDefs.Length; i++)
            {
                OptionDef d = OptionDefs[i];
                if (d.Type == "check") Opt[d.Name] = d.Def == "true";
                else if (d.Type == "string") Opt[d.Name] = d.Def;
                else Opt[d.Name] = int.Parse(d.Def, CultureInfo.InvariantCulture);
            }
            Rng = new Random();
            PadRng = new Random();
            Cost = new Dictionary<int, double>();
            for (int i = 0; i < DepthTable.Length; i++) Cost[DepthTable[i]] = CostTable[i];
            Banned = new List<string>();
            Pos = Board.Start();
            AfterMy = null;
            Cancel = new Canceller();
            StopFlag = true;
            Buckets = ParamSet.Defaults();
            Prior = new Hulai.Book();

            // 看门狗：常驻一个 50ms 粒度的线程，专治"搜索卡住 / 引擎不回"导致整步静默。
            Thread wd = new Thread(Watchdog);
            wd.IsBackground = true;
            wd.Name = "watchdog";
            wd.Start();

            // 沉默看门狗：握手之后 GUI 一条命令都不发，是最典型的"它没认出 ucciok"。
            Thread sw = new Thread(SilenceWatch);
            sw.IsBackground = true;
            sw.Name = "silence-watch";
            sw.Start();
        }

        /// <summary>
        /// 握手后 GUI 一直不说话 → 记一笔。这条日志能把"我们没回"和"回了但 GUI 没认"
        /// 彻底分开：日志里有 << ucciok、随后没有 >> 任何命令，就是后者。
        /// </summary>
        private void SilenceWatch()
        {
            bool warned3 = false;
            bool warned15 = false;
            while (true)
            {
                Thread.Sleep(250);
                double hs = handshakeMs;
                if (hs <= 0) continue;
                if (lastCmdMs > hs) continue;
                double idle = Clock.NowMs() - hs;

                // 主动补一发 readyok：GUI 发完 uci 后如果 isready 没能送进我们的 stdin
                // （实测揭棋连线界面就是这种情况：它日志说发了，我们一个字节没收到），
                // 它会一直等 readyok 直到判超时。这里等 400ms 仍无命令就替它补上。
                if (!proactiveReadySent && idle >= 400.0 && Ready.IsSet)
                {
                    proactiveReadySent = true;
                    Log.Write("握手后 400ms 无命令且已初始化 → 主动补发 readyok"
                              + "（GUI 的 isready 可能没送进来）");
                    Stdio.Out("readyok");
                }

                if (!warned3 && idle >= 2000.0)
                {
                    warned3 = true;
                    Log.Write("握手后 2s 没收到任何命令（最后一条 " + lastCmd + "）。"
                              + "若 GUI 报「引擎未在预期时间内响应」，说明它没解析到我们的回复；"
                              + "上面的 << 行就是实际写进管道的字节。");
                    // 自愈：有的 GUI 是按 "\n" 切完直接做相等比较的，那样 "uciok\r" 就不匹配；
                    // 反过来也有按 #13#10 切行的。换一种行尾再发一遍，两种都能覆盖。
                    if (!handshakeRetried)
                    {
                        handshakeRetried = true;
                        Stdio.Eol = Stdio.Eol == "\n" ? "\r\n" : "\n";
                        Log.Write("握手重发：行尾切换为 " + (Stdio.Eol == "\n" ? "lf" : "crlf"));
                        try
                        {
                            CmdUci(lastProto);
                        }
                        catch (Exception e)
                        {
                            Log.Write("握手重发失败 " + e.GetType().Name + ": " + e.Message);
                        }
                    }
                }
                else if (!warned15 && idle >= 12000.0)
                {
                    warned15 = true;
                    Log.Write("握手后 12s 仍无命令；进程还活着，仍在等 stdin。");
                }
            }
        }

        // ---------- 选项读取 ----------
        private int OptInt(string name)
        {
            object v;
            if (Opt.TryGetValue(name, out v))
            {
                if (v is int) return (int)v;
                int i;
                if (v != null && int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out i)) return i;
            }
            return 0;
        }

        private bool OptBool(string name)
        {
            object v;
            if (Opt.TryGetValue(name, out v))
            {
                if (v is bool) return (bool)v;
                string s = Convert.ToString(v, CultureInfo.InvariantCulture);
                return s != null && (s.ToLowerInvariant() == "true" || s == "1");
            }
            return false;
        }

        private string OptStr(string name)
        {
            object v;
            if (Opt.TryGetValue(name, out v)) return v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture);
            return "";
        }

        // ---------- 初始化（后台线程，握手不等它） ----------
        public void StartInit(string[] argv)
        {
            Thread t = new Thread(delegate() { InitHeavy(argv); });
            t.IsBackground = true;
            t.Name = "init";
            t.Start();
        }

        private void InitHeavy(string[] argv)
        {
            double tAll = Clock.NowMs();
            try
            {
                // 会话头也放这里：它会做路径探测（DataDir/EngineHint），
                // 慢盘上可能要几百毫秒，绝不能排在 ucciok 前面。
                Log.SessionHeader(argv);
                Stdio.Err("[hulai] v" + Version + " 日志: " + Log.Path);

                double t = Clock.NowMs();
                LoadParams();
                Log.Write("init 参数 " + F0(Clock.NowMs() - t) + "ms");
                t = Clock.NowMs();
                LoadBook("auto");
                Log.Write("init 先验表 " + F0(Clock.NowMs() - t) + "ms（" + Prior.States + " 局面）");

                // 关键：等 GUI 把"握手后的第一条命令"发进来，再拉引擎。
                // 实测揭棋连线界面 V3.6.5：它收到 uciok 后 ~2ms 就写 isready，而
                // 那几毫秒我们正在 CreateProcess + 加载 NNUE——它写出的命令会丢，
                // 我们一个字节都收不到，它等 readyok 3 秒后判「未在预期时间内响应」。
                // 先让协议安静 120ms 再起子进程，把这个窗口让开。
                double tw = Clock.NowMs();
                while (Clock.NowMs() - tw < 2000.0)
                {
                    if (handshakeMs > 0 || lastCmdMs > 0) break;
                    Thread.Sleep(5);
                }
                Thread.Sleep(120);

                t = Clock.NowMs();
                StartEngine();
                Log.Write("init 引擎 " + F0(Clock.NowMs() - t) + "ms");
                Log.Write("stdio 拉完子进程复查 " + Stdio.Snapshot());
                SyncEngineOptions();

                // GUI 常常在 ucci 之后立刻发 ucinewgame（那会儿引擎还没起来），
                // 当时只记了账，现在补上，避免第一步棋吃到上一局的哈希。
                if (pendingNewGame)
                {
                    Engine eng;
                    lock (EngLock) { eng = Eng; }
                    if (eng != null)
                    {
                        try
                        {
                            eng.NewGame();
                            Log.Write("init 后补发 ucinewgame");
                        }
                        catch (Exception e)
                        {
                            Log.Write("init 后补发 ucinewgame 失败: " + e.Message);
                        }
                    }
                    pendingNewGame = false;
                }
            }
            catch (Exception e)
            {
                Log.Write("init 异常 " + e.GetType().Name + ": " + e.Message);
                Stdio.Err("[hulai] 初始化异常: " + e.Message);
            }
            finally
            {
                Ready.Set();
                Log.Write("init 完成 total=" + F0(Clock.NowMs() - tAll) + "ms");
                Stdio.Err("[hulai] 初始化完成 " + F0(Clock.NowMs() - tAll) + "ms");
            }
        }

        private void SyncEngineOptions()
        {
            Engine eng = Eng;
            if (eng == null) return;
            try
            {
                int wantHash = OptInt("Hash");
                int wantThreads = OptInt("Threads");
                if (wantHash != eng.HashMb || wantThreads != eng.Threads)
                {
                    Log.Write("init 后补重启引擎 Hash=" + wantHash + " Threads=" + wantThreads);
                    eng.RestartWith(wantHash, wantThreads, null);
                }
            }
            catch (Exception e)
            {
                Stdio.Err("[hulai] 引擎重启失败: " + e.Message);
            }
        }

        public bool EnsureReady(double timeoutSec, bool quiet)
        {
            if (Ready.IsSet) return true;
            double t = Clock.NowMs();
            bool ok = Ready.Wait(TimeSpan.FromSeconds(timeoutSec));
            Log.Write("等待初始化 " + F0(Clock.NowMs() - t) + "ms ok=" + ok);
            if (!ok && !quiet) Stdio.Err("[hulai] 初始化超时，退化成合法随机着");
            return ok;
        }

        public void CmdIsReady()
        {
            double t = Clock.NowMs();
            bool ok = EnsureReady(ReadyWaitMs / 1000.0, true);
            Stdio.Out("readyok");
            double waited = Clock.NowMs() - t;
            if (!ok)
            {
                Log.Write("isready 等满 " + ReadyWaitMs + "ms 仍未就绪，先回 readyok");
                Stdio.Err("[hulai] isready 等满 " + ReadyWaitMs + "ms 仍未就绪，后续首步会慢");
            }
            else if (waited > 300)
            {
                Log.Write("isready 因初始化等待 " + F0(waited) + "ms");
                Stdio.Err("[hulai] isready 等待初始化 " + F0(waited) + "ms");
            }
        }

        // ---------- 资源 ----------
        public void LoadParams()
        {
            string dir = Win.DataDir();
            string p = System.IO.Path.Combine(dir, "params.json");
            if (!System.IO.File.Exists(p))
            {
                Log.Write("参数文件不存在（" + p + "），用内置默认值");
                return;
            }
            try
            {
                string json = System.IO.File.ReadAllText(p, System.Text.Encoding.UTF8);
                Dictionary<string, BucketParams> d = ParamSet.Parse(json);
                if (d != null && d.Count > 0)
                {
                    Buckets = d;
                    Log.Write("参数载入 " + p);
                }
            }
            catch (Exception e)
            {
                Stdio.Err("[hulai] params.json 解析失败，用内置默认值: " + e.Message);
            }
        }

        public void LoadBook(string path)
        {
            if (!OptBool("BookEnabled"))
            {
                Prior = new Hulai.Book();
                return;
            }
            bool auto = string.IsNullOrEmpty(path) || path == "auto";
            if (!auto && !System.IO.File.Exists(path))
            {
                // 显式指定的文件不存在：告警并关闭先验层，不偷偷换成内置表
                Stdio.Err("[hulai] 棋谱先验文件不存在: " + path + "，先验层关闭");
                Prior = new Hulai.Book();
                return;
            }
            try
            {
                Prior = Hulai.Book.Load(path);
                if (Prior.Loaded) Stdio.Err("[hulai] 先验表载入 " + Prior.States + " 个局面（" + Prior.Source + "）");
                else Stdio.Err("[hulai] 先验表不可用，先验层关闭");
            }
            catch (Exception e)
            {
                Stdio.Err("[hulai] 先验表载入失败: " + e.Message);
                Prior = new Hulai.Book();
            }
        }

        public void StartEngine()
        {
            string exe = Win.EngineExe();
            if (string.IsNullOrEmpty(exe) || !System.IO.File.Exists(exe))
            {
                Stdio.Err("[hulai] 找不到引擎（只能下合法但很弱的随机着）");
                Stdio.Err("[hulai] 单文件版内置了 Pikafish，通常不该出现这行；" +
                          "若确实报错，把 pikafish.exe 放到 exe 同级，或设 XIANGQI_ENGINE_EXE");
                lock (EngLock) { Eng = null; }
                return;
            }
            try
            {
                Stdio.Err("[hulai] 引擎 " + exe);
                double t = Clock.NowMs();
                string cwd = System.IO.Path.GetDirectoryName(exe);
                Engine eng = new Engine(exe, cwd, OptInt("Hash"), OptInt("Threads"),
                                        OptInt("MultiPV"), 60.0);
                lock (EngLock) { Eng = eng; }
                Log.Write("引擎就绪 " + F0(Clock.NowMs() - t) + "ms");
            }
            catch (Exception e)
            {
                Stdio.Err("[hulai] 引擎启动失败: " + e.Message + "（只能下合法但很弱的随机着）");
                lock (EngLock) { Eng = null; }
            }
        }

        public string CurrentBucket()
        {
            int lv = OptInt("Level");
            if (lv == 3) return "t1";
            if (lv == 1) return "t3";
            return "t2";
        }

        public void CurrentParams(out string bucket, out double T, out double wb, out double tau)
        {
            bucket = CurrentBucket();
            BucketParams p;
            if (!Buckets.TryGetValue(bucket, out p))
            {
                p = new BucketParams();
                p.T = 1.0;
                p.Wb = 0.5;
                p.Tau = 100.0;
            }
            double g = OptInt("Temperature") / 100.0;
            T = p.T * g;
            int bw = OptInt("BookWeight");
            wb = bw < 0 ? p.Wb : bw / 100.0;
            tau = p.Tau;
        }

        // ---------- 时间控制 ----------
        private double EstMs(int depth, int mpv)
        {
            double baseMs;
            if (!Cost.TryGetValue(depth, out baseMs)) baseMs = CostTable[CostTable.Length - 1];
            double m = mpv / 8.0;
            if (m < 1.0) m = 1.0;
            return baseMs * m;
        }

        /// <summary>把实测耗时回灌进标定表（非对称 EMA：涨得快、落得慢）。</summary>
        private void NoteCost(int depth, double ms)
        {
            if (ms < 0.5) ms = 0.5;
            if (ms > 60000.0) ms = 60000.0;
            double old;
            if (!Cost.TryGetValue(depth, out old))
            {
                Cost[depth] = ms;
                return;
            }
            double w = ms > old ? 0.40 : 0.20;
            double v = old + w * (ms - old);
            if (v < 0.5) v = 0.5;
            if (v > 60000.0) v = 60000.0;
            Cost[depth] = v;
        }

        private int? MoveBudget(Dictionary<string, int> times)
        {
            if (times == null || times.Count == 0) return null;
            int v;
            if (times.TryGetValue("movetime", out v)) return Math.Max(1, v);
            if (times.TryGetValue("time", out v)) return Math.Max(1, v);

            bool red = Pos.Side == Board.Red;
            string remainKey = red ? "wtime" : "btime";
            if (!times.TryGetValue(remainKey, out v)) return null;
            int remain = v;
            if (remain <= 0) return 1;

            int inc = 0;
            if (times.TryGetValue(red ? "winc" : "binc", out v) && v > 0) inc = v;
            int mtg = 0;
            if (times.TryGetValue("movestogo", out v)) mtg = v;
            if (mtg <= 0) mtg = remain > 20000 ? 30 : 20;

            double budget = remain / (double)mtg + 0.7 * inc;
            double cap = remain * (remain > 5000 ? 0.20 : 0.12);
            if (budget > cap) budget = cap;
            int r = (int)budget;
            return Math.Max(5, r);
        }

        /// <summary>
        /// B 补齐：目标时长 = 棋软预算 + 随机抖动，再夹进 [100, 30000]。
        /// 另外减去 PadGuardMs：GUI 从"它发出 go"开始计时，我们贴着预算回就是踩线，
        /// 少这十几毫秒换的是"永远不判超时"。
        /// </summary>
        private double? PadTarget(int? budget)
        {
            if (!budget.HasValue) return null;
            int lo = OptInt("ThinkRandomMin");
            int hi = OptInt("ThinkRandMax");
            if (lo > hi)
            {
                int tmp = lo;
                lo = hi;
                hi = tmp;
            }
            int jitter = hi > lo ? PadRng.Next(lo, hi + 1) : lo;
            int guard = (int)(budget.Value * 0.08);
            if (guard < PadGuardMinMs) guard = PadGuardMinMs;
            if (guard > PadGuardMaxMs) guard = PadGuardMaxMs;
            double t = budget.Value + jitter - guard;
            if (t < ThinkMinMs) t = ThinkMinMs;
            if (t > ThinkMaxMs) t = ThinkMaxMs;
            return t;
        }

        private void PadUntil(double t0, double targetMs)
        {
            while (!StopFlag)
            {
                double left = targetMs - (Clock.NowMs() - t0);
                if (left <= 0) return;
                int ms = (int)Math.Min(left, 5.0);
                if (ms < 1) ms = 1;
                Thread.Sleep(ms);
            }
        }

        // ---------- 协议 ----------
        public void CmdUci(string proto)
        {
            lastProto = proto;
            // 逐行写，别攒成一大块。Python 版就是每行一次 write+flush，同一个 GUI 一切正常；
            // 我们 v2.0.3/2.0.4 把 16 行攒成 792 字节一次写出去，GUI 的读缓冲一旦小于这个长度
            // 就会在行中间切断、留下半行残留，后面的 readyok 跟着错位——它日志里
            // "收到 readyok" 打了但状态机不认，正是这个症状。
            Stdio.Out("id name " + Name + " " + Version);
            Stdio.Out("id author " + Author);
            for (int i = 0; i < OptionDefs.Length; i++)
            {
                OptionDef d = OptionDefs[i];
                if (d.Ranged)
                {
                    Stdio.Out("option name " + d.Name + " type spin default " + d.Def
                              + " min " + d.Min + " max " + d.Max);
                }
                else
                {
                    Stdio.Out("option name " + d.Name + " type " + d.Type + " default " + d.Def);
                }
            }
            Stdio.Out(proto == "uci" ? "uciok" : "ucciok");

            double el = Clock.NowMs();
            handshakeMs = el;
            Log.Write("握手 " + proto + " 回复于 " + F0(el) + "ms，" + (OptionDefs.Length + 3)
                      + " 行逐行写出 / 累计 " + Stdio.OutBytes + " 字节，行尾 "
                      + (Stdio.Eol == "\n" ? "lf" : "crlf") + "（阈值 "
                      + HandshakeDeadlineMs + "ms）");
            if (el > HandshakeDeadlineMs)
            {
                Stdio.Err("[hulai] 握手耗时 " + F0(el) + "ms，若 GUI 判超时请检查杀软或改用目录版");
            }
        }

        public void CmdSetOption(string line)
        {
            int idx = line.IndexOf("setoption", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return;
            string body = line.Substring(idx + "setoption".Length).Trim();
            if (body.Length == 0) return;

            string namePart;
            string val;
            int vp = body.IndexOf(" value ", StringComparison.OrdinalIgnoreCase);
            if (vp >= 0)
            {
                namePart = body.Substring(0, vp);
                val = body.Substring(vp + 7);
            }
            else
            {
                string[] toks = body.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                List<string> list = new List<string>(toks);
                if (list.Count > 0 && list[0].ToLowerInvariant() == "name") list.RemoveAt(0);
                if (list.Count == 0) return;
                namePart = list[0];
                list.RemoveAt(0);
                val = string.Join(" ", list.ToArray());
            }

            string name = RemoveFirst(namePart, "name").Trim();
            string canon;
            if (!OptCanon.TryGetValue(name.ToLowerInvariant(), out canon))
            {
                Stdio.Err("[hulai] 未知选项，忽略: " + line);
                return;
            }
            val = val.Trim();

            if (canon == "BookEnabled")
            {
                string low = val.ToLowerInvariant();
                Opt[canon] = (low == "true" || low == "1");
                LoadBook(OptStr("BookFile"));
                return;
            }
            if (canon == "BookFile")
            {
                Opt[canon] = val;
                LoadBook(val);
                return;
            }

            int iv;
            if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv)) Opt[canon] = iv;
            else Opt[canon] = val;

            if (canon == "Hash" || canon == "Threads") ApplyEngineOptions(false);
            if (canon == "Seed")
            {
                int seed = OptInt("Seed");
                Rng = new Random(seed);
                PadRng = new Random(seed ^ 0x5EED5EED);
            }
        }

        private static string RemoveFirst(string s, string token)
        {
            int i = s.IndexOf(token, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return s;
            return s.Substring(0, i) + s.Substring(i + token.Length);
        }

        /// <summary>
        /// Hash/Threads 改动需要重拉引擎（约 400ms）。这条路径只在两个地方跑：
        ///   force=false（setoption）：只记账，推迟到下一步棋之前，由搜索线程重启——
        ///     否则 GUI 一改参数，协议循环就被堵半秒，isready 都要排队。
        ///   force=true（搜索线程里）：真正重启。
        /// </summary>
        private void ApplyEngineOptions(bool force)
        {
            Engine eng;
            lock (EngLock) { eng = Eng; }
            if (eng == null) return;
            if (!force)
            {
                OptDirty = true;
                Log.Write("引擎参数变更推迟到下一步棋之前应用");
                return;
            }
            try
            {
                eng.RestartWith(OptInt("Hash"), OptInt("Threads"), null);
                OptDirty = false;
                Log.Write("引擎重启 Hash=" + OptInt("Hash") + " Threads=" + OptInt("Threads"));
            }
            catch (Exception e)
            {
                Stdio.Err("[hulai] 引擎重启失败: " + e.Message);
                StartEngine();
            }
        }

        public void CmdPosition(string line)
        {
            int idx = line.IndexOf("position", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return;
            string body = line.Substring(idx + "position".Length).Trim();

            List<string> moves = new List<string>();
            string head;
            int mp = body.IndexOf(" moves ", StringComparison.Ordinal);
            if (mp >= 0)
            {
                head = body.Substring(0, mp);
                string tail = body.Substring(mp + 7);
                string[] toks = tail.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < toks.Length; i++) moves.Add(toks[i]);
            }
            else
            {
                head = body;
            }
            head = head.Trim();

            Board bd;
            try
            {
                if (head.StartsWith("startpos", StringComparison.OrdinalIgnoreCase))
                {
                    bd = Board.Start();
                }
                else if (head.StartsWith("fen", StringComparison.OrdinalIgnoreCase))
                {
                    string fen = head.Substring(3).Trim();
                    if (fen.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length < 2)
                    {
                        fen = (fen + " w - - 0 1").Trim();
                    }
                    bd = Board.FromFen(fen);
                }
                else if (CountChar(head, '/') == 9)
                {
                    // 少数 UCCI 软件直接扔 FEN 不给 fen 关键字
                    bd = Board.FromFen(head);
                }
                else
                {
                    bd = Board.Start();
                }
            }
            catch (Exception e)
            {
                Stdio.Err("[hulai] position 解析失败: " + e.Message + " | " + line);
                bd = Board.Start();
            }

            for (int i = 0; i < moves.Count; i++)
            {
                string mv = moves[i].Trim().ToLowerInvariant();
                if (mv == "0000" || mv == "(none)" || mv == "none" || mv == "null" || mv == "--") continue;
                if (!Board.IsUciMove(mv))
                {
                    Stdio.Err("[hulai] 跳过无法识别的着法: " + mv);
                    continue;
                }
                try
                {
                    bd.ApplyUci(mv);
                }
                catch (Exception e)
                {
                    Stdio.Err("[hulai] 着法 " + mv + " 无法执行（" + e.Message + "），其后着法一并放弃");
                    break;
                }
            }

            bd.History = MergeHistory(bd);
            Pos = bd;
        }

        private static int CountChar(string s, char c)
        {
            int n = 0;
            for (int i = 0; i < s.Length; i++) if (s[i] == c) n++;
            return n;
        }

        // ---------- 历史重建 ----------
        /// <summary>
        /// 把新局面的 hash 链接到已知历史上，尽量不丢重复计数。
        ///   ① startpos + 全量 moves  -> 从根重建（命中 idx=0）
        ///   ② fen + 增量 moves       -> 从该 fen 续接
        ///   ③ 只发当前 fen           -> 反推对面刚走的那一步（AfterMy 一层推断）
        ///   ④ 悔棋 / 换局            -> 回退截断，或彻底重置
        /// </summary>
        private List<ulong> MergeHistory(Board bd)
        {
            List<ulong> oldList = Pos != null ? Pos.History : new List<ulong>();
            List<ulong> newList = bd.History;
            if (oldList.Count == 0 || newList.Count == 0) return newList;

            for (int i = oldList.Count - 1; i >= 0; i--)
            {
                if (oldList[i] == newList[0])
                {
                    List<ulong> merged = new List<ulong>(i + newList.Count);
                    for (int k = 0; k < i; k++) merged.Add(oldList[k]);
                    for (int k = 0; k < newList.Count; k++) merged.Add(newList[k]);
                    return merged;
                }
            }

            if (newList.Count == 1)
            {
                Board[] sources = new Board[] { AfterMy, Pos };
                for (int s = 0; s < sources.Length; s++)
                {
                    if (sources[s] == null) continue;
                    if (InferMove(sources[s], newList[0]) != null)
                    {
                        List<ulong> merged = new List<ulong>(oldList);
                        merged.Add(newList[0]);
                        return merged;
                    }
                }
            }

            Log.Write("历史无法续接（旧 " + oldList.Count + " 步），重置为 " + newList.Count + " 步");
            return newList;
        }

        /// <summary>在 bd 的所有合法着里，找出走完 hash 等于 targetHash 的那一步。</summary>
        private static string InferMove(Board bd, ulong targetHash)
        {
            try
            {
                List<string> moves = bd.GenMoves();
                for (int i = 0; i < moves.Count; i++)
                {
                    Board b = bd.Copy();
                    b.ApplyUci(moves[i]);
                    if (b.Hash == targetHash) return moves[i];
                }
            }
            catch (Exception)
            {
                return null;
            }
            return null;
        }

        /// <summary>走 mv 之后该局面是第几次出现；达到 n 次即触犯重复禁令。</summary>
        private bool RepeatBan(Board bd, string mv, int n)
        {
            if (n <= 0) return false;
            try
            {
                Board b = bd.Copy();
                b.ApplyUci(mv);
                int cnt = 0;
                for (int i = 0; i < bd.History.Count; i++) if (bd.History[i] == b.Hash) cnt++;
                return cnt + 1 >= n;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void CmdBanMoves(string line)
        {
            Banned = new List<string>();
            string[] toks = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < toks.Length; i++)
            {
                string mv = toks[i].ToLowerInvariant();
                if (Board.IsUciMove(mv)) Banned.Add(mv);
            }
        }

        // ---------- 走子 ----------
        private List<Candidate> ApplyRepeatBan(Board bd, List<Candidate> cands, List<string> legal,
                                               int depth, Canceller cancel, double analyseDeadlineMs)
        {
            int n = OptInt("RepeatBan");
            if (n <= 0 || cands.Count == 0) return cands;

            List<string> hit = new List<string>();
            for (int i = 0; i < cands.Count; i++)
            {
                if (RepeatBan(bd, cands[i].Move, n)) hit.Add(cands[i].Move);
            }
            if (hit.Count == 0) return cands;

            if (!Contains(hit, cands[0].Move))
            {
                List<Candidate> rest = new List<Candidate>();
                for (int i = 0; i < cands.Count; i++)
                {
                    if (!Contains(hit, cands[i].Move)) rest.Add(cands[i]);
                }
                Log.Write("重复禁令 N=" + n + "：摘掉 " + hit.Count + " 个候选");
                return rest.Count > 0 ? rest : cands;
            }

            List<string> allow = new List<string>();
            List<string> sortedLegal = new List<string>(legal);
            sortedLegal.Sort(StringComparer.Ordinal);
            for (int i = 0; i < sortedLegal.Count; i++)
            {
                string m = sortedLegal[i];
                if (Contains(Banned, m)) continue;
                if (RepeatBan(bd, m, n)) continue;
                allow.Add(m);
            }
            if (allow.Count == 0)
            {
                Log.Write("重复禁令 N=" + n + "：无合法变着，按原候选走");
                return cands;
            }

            Log.Write("重复禁令 N=" + n + "：首选 " + cands[0].Move + " 被禁，在 " + allow.Count + " 个合法着里重搜");
            Engine eng;
            lock (EngLock) { eng = Eng; }
            if (eng == null) return FilterOut(cands, hit);

            double t2 = Clock.NowMs();
            List<Candidate> more;
            try
            {
                int mpv = Math.Max(2, Math.Min(allow.Count, OptInt("MultiPV")));
                more = eng.Analyse(bd.ToFen(), depth, mpv, cancel, allow, analyseDeadlineMs);
            }
            catch (Exception e)
            {
                Log.Write("重搜失败 " + e.GetType().Name + "，退化为摘候选");
                return FilterOut(cands, hit);
            }
            NoteCost(depth, Clock.NowMs() - t2);

            List<Candidate> ok = new List<Candidate>();
            for (int i = 0; i < more.Count; i++)
            {
                if (Contains(allow, more[i].Move)) ok.Add(more[i]);
            }
            if (ok.Count > 0) return ok;
            return FilterOut(cands, hit);
        }

        private static List<Candidate> FilterOut(List<Candidate> cands, List<string> drop)
        {
            List<Candidate> res = new List<Candidate>();
            for (int i = 0; i < cands.Count; i++)
            {
                if (!Contains(drop, cands[i].Move)) res.Add(cands[i]);
            }
            return res.Count > 0 ? res : cands;
        }

        private static bool Contains(List<string> list, string s)
        {
            for (int i = 0; i < list.Count; i++) if (list[i] == s) return true;
            return false;
        }

        // ---------- 兜底：任何情况下都要有一条 bestmove ----------
        /// <summary>随便给一个合法着（不追求质量，只追求"有回应"）。</summary>
        private SampleResult RandomLegal()
        {
            SampleResult res = new SampleResult();
            res.Cp = 0;
            res.Mate = null;
            res.P = 0.0;
            try
            {
                List<string> legal = Pos.GenMoves();
                legal.Sort(StringComparer.Ordinal);
                res.Move = legal.Count > 0 ? legal[Rng.Next(legal.Count)] : null;
            }
            catch (Exception e)
            {
                Log.Write("兜底 GenMoves 异常 " + e.GetType().Name + ": " + e.Message);
                res.Move = null;
            }
            return res;
        }

        /// <summary>
        /// 兜底着法：优先用引擎已经搜到的最优着（质量最好），
        /// 其次用排序后的第一个合法着，无着可走回 0000。
        /// </summary>
        private string FallbackMove()
        {
            try
            {
                List<string> legal = Pos.GenMoves();
                if (legal.Count == 0) return "0000";
                Engine eng;
                lock (EngLock) { eng = Eng; }
                string lb = eng == null ? null : eng.LastBest;
                if (lb != null)
                {
                    for (int i = 0; i < legal.Count; i++)
                    {
                        if (legal[i] == lb) return lb;
                    }
                }
                legal.Sort(StringComparer.Ordinal);
                return legal[0];
            }
            catch (Exception e)
            {
                Log.Write("兜底着法计算失败 " + e.GetType().Name + ": " + e.Message);
                return "0000";
            }
        }

        /// <summary>
        /// 每个 gen 只允许一条 bestmove：抢占成功返回 true。
        /// 用 CAS 循环而不是 CompareExchange(ref f, gen, gen)——后者只有"当前值恰好等于 gen"
        /// 才会写入，第一次抢占（当前值 -1）根本不会落库，看门狗与搜索线程就会各发一条。
        /// </summary>
        private bool ClaimBestmove(int gen)
        {
            while (true)
            {
                int cur = Thread.VolatileRead(ref bestmoveGen);
                if (cur >= gen) return false;        // 本代或更晚的一代已经发过
                if (Interlocked.CompareExchange(ref bestmoveGen, gen, cur) == cur) return true;
            }
        }

        private bool IsBestmoveClaimed(int gen)
        {
            return Thread.VolatileRead(ref bestmoveGen) >= gen;
        }

        /// <summary>看门狗：单步超过硬上限就自己吐 bestmove，别指望卡住的搜索线程。</summary>
        private void Watchdog()
        {
            while (true)
            {
                Thread.Sleep(50);
                long dl = Interlocked.Read(ref searchDeadlineMs);
                if (dl <= 0) continue;
                if (Clock.NowMs() < dl) continue;

                int gen = Gen;
                if (!ClaimBestmove(gen))
                {
                    Interlocked.Exchange(ref searchDeadlineMs, 0);
                    continue;
                }
                Interlocked.Exchange(ref searchDeadlineMs, 0);

                string mv = FallbackMove();
                StopFlag = true;
                Cancel.Set();

                Log.Write("watchdog: gen=" + gen + " 超过硬上限，兜底 bestmove " + mv);
                Stdio.Err("[hulai] 单步搜索超过硬上限，已兜底回 " + mv);
                Stdio.Out("bestmove " + mv);
            }
        }

        /// <summary>
        /// 三层融合 + 温度采样，返回 (move, cp, mate, p)。mate 为 null 表示普通分。
        /// initWaitMs：为初始化最多等多久（等不到就退化成合法着，绝不让 GUI 干等）。
        /// analyseDeadlineMs &gt; 0：单步分析的硬上限；&lt;= 0 用引擎默认（go infinite 走这条）。
        /// </summary>
        public SampleResult SampleMove(int depth, Canceller cancel, int initWaitMs, double analyseDeadlineMs)
        {
            if (initWaitMs > 0 && !EnsureReady(initWaitMs / 1000.0, true))
            {
                Log.Write("go 时初始化未就绪（已等 " + initWaitMs + "ms），先回合法着");
                Stdio.Err("[hulai] 初始化未就绪，先回合法着（本步可能偏弱）");
                return RandomLegal();
            }

            Board bd = Pos;
            List<string> legalList;
            try
            {
                legalList = bd.GenMoves();
            }
            catch (Exception e)
            {
                Log.Write("GenMoves 异常 " + e.GetType().Name + ": " + e.Message);
                return RandomLegal();
            }
            List<string> legal = new List<string>(legalList);
            legal.Sort(StringComparer.Ordinal);

            SampleResult res = new SampleResult();
            if (legal.Count == 0)
            {
                res.Move = null;
                res.Cp = 0;
                res.Mate = null;
                res.P = 0.0;
                return res;
            }

            Engine eng;
            lock (EngLock) { eng = Eng; }
            if (eng == null)
            {
                res.Move = legal[Rng.Next(legal.Count)];
                res.Cp = 0;
                res.Mate = null;
                res.P = 0.0;
                return res;
            }

            double tEng = Clock.NowMs();
            List<Candidate> cands = eng.Analyse(bd.ToFen(), depth, OptInt("MultiPV"), cancel, null, analyseDeadlineMs);
            // 到点截断的那次不进标定表：它记下的是"半截耗时"，会把 Cost 表带偏，
            // 进而把下一次无预算那步的宽限估错。
            if ((cancel == null || !cancel.IsSet) && !eng.Truncated) NoteCost(depth, Clock.NowMs() - tEng);
            res.Depth = 0;
            for (int i = 0; i < cands.Count; i++) if (cands[i].Depth > res.Depth) res.Depth = cands[i].Depth;

            List<Candidate> kept = new List<Candidate>();
            for (int i = 0; i < cands.Count; i++)
            {
                if (Contains(legal, cands[i].Move) && !Contains(Banned, cands[i].Move)) kept.Add(cands[i]);
            }
            if (kept.Count == 0) return RandomLegal();

            kept = ApplyRepeatBan(bd, kept, legal, depth, cancel, analyseDeadlineMs);
            if (kept.Count == 0) return RandomLegal();

            int[] cps = new int[kept.Count];
            int best = int.MinValue;
            for (int i = 0; i < kept.Count; i++)
            {
                cps[i] = Engine.ScoreToCp(kept[i]);
                if (cps[i] > best) best = cps[i];
            }

            int[] deltas = new int[kept.Count];
            for (int i = 0; i < kept.Count; i++)
            {
                int d = best - cps[i];
                if (d < 0) d = 0;
                if (d > MaxMateDelta) d = MaxMateDelta;
                deltas[i] = d;
            }

            // 保险丝仍按引擎原始 cp 判：Δ > 300 的「大漏着」整批剔除
            List<int> keep = new List<int>();
            for (int i = 0; i < deltas.Length; i++)
            {
                if (deltas[i] <= MaxDeltaCp) keep.Add(i);
            }
            if (keep.Count == 0) keep.Add(0);

            string bucket;
            double T;
            double wb;
            double tau;
            CurrentParams(out bucket, out T, out wb, out tau);
            double we = 1.0 - wb;
            // 尺度换算只对 Pikafish 生效：Duffish3 这条链路（multi 版 / 用户自备引擎）
            // 的 Δcp 本来就是 τ 拟合时那把尺子，再乘就成了改温度。
            double dscale = eng.IsDuffish ? 1.0 : DeltaScale;

            int lo = 0;
            int hi = 0;
            bool hasBook = false;
            if (Prior != null && Prior.Loaded) hasBook = Prior.TrySlice(bd.Hash, out lo, out hi);
            int total = 0;
            if (hasBook)
            {
                for (int i = lo; i < hi; i++) total += Prior.Counts[i];
            }

            double[] z = new double[keep.Count];
            for (int k = 0; k < keep.Count; k++)
            {
                int idx = keep[k];
                if (hasBook)
                {
                    int c = 0;
                    int mvId = Hulai.Book.MoveId(kept[idx].Move);
                    for (int i = lo; i < hi; i++)
                    {
                        if (Prior.Moves[i] == mvId)
                        {
                            c = Prior.Counts[i];
                            break;
                        }
                    }
                    double lb = Math.Log((c + 1.0) / (total + 1.0 * keep.Count));
                    z[k] = (wb * lb - (we / tau) * (deltas[idx] * dscale)) / T;
                }
                else
                {
                    z[k] = (-(we / tau) * (deltas[idx] * dscale)) / T;
                }
            }

            double m = z[0];
            for (int i = 1; i < z.Length; i++) if (z[i] > m) m = z[i];
            double s = 0.0;
            double[] ex = new double[z.Length];
            for (int i = 0; i < z.Length; i++)
            {
                ex[i] = Math.Exp(z[i] - m);
                s += ex[i];
            }
            double[] pr = new double[z.Length];
            for (int i = 0; i < pr.Length; i++) pr[i] = ex[i] / s;

            double x = Rng.NextDouble();
            double acc = 0.0;
            int pick = pr.Length - 1;
            for (int k = 0; k < pr.Length; k++)
            {
                acc += pr[k];
                if (x <= acc)
                {
                    pick = k;
                    break;
                }
            }

            Candidate chosen = kept[keep[pick]];
            res.Move = chosen.Move;
            res.Cp = chosen.Cp.HasValue ? chosen.Cp.Value : 0;
            res.Mate = chosen.Mate;
            res.P = pr[pick];
            return res;
        }

        /// <summary>
        /// 内部自测用：HULAI_TEST_HARD_MS=200 会把单步硬上限钉死在这个值，
        /// 用来验证 watchdog 兜底路径（正常使用不要设）。0 = 不干预。
        /// </summary>
        private static int ForcedHardMs()
        {
            string s = Environment.GetEnvironmentVariable("HULAI_TEST_HARD_MS");
            int v;
            if (!string.IsNullOrEmpty(s) && int.TryParse(s, out v) && v > 0) return v;
            return 0;
        }

        public void CmdGo(string line)
        {
            double tGo = Clock.NowMs();
            string[] toks = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

            int depth = OptInt("Depth");
            string waitMode = null;
            Dictionary<string, int> times = new Dictionary<string, int>();
            bool explicitDepth = false;

            int i = 1;
            while (i < toks.Length)
            {
                string t = toks[i];
                if (t == "depth" && i + 1 < toks.Length)
                {
                    int v;
                    if (int.TryParse(toks[i + 1], out v))
                    {
                        // v2.2.0：棋软要多少深度就搜多少深度，只挡 0/负数。
                        // 以前这里把 go depth N 夹到 [2,16]，等于偷偷替棋软降强度。
                        if (v < MinDepth) v = MinDepth;
                        if (v > MaxDepth) v = MaxDepth;
                        depth = v;
                        explicitDepth = true;
                    }
                    i += 2;
                }
                else if (t == "infinite" || t == "ponder")
                {
                    waitMode = t;
                    i += 1;
                }
                else if (t == "movetime" || t == "wtime" || t == "btime" || t == "winc"
                         || t == "binc" || t == "time" || t == "nodes" || t == "mate"
                         || t == "movestogo")
                {
                    if (i + 1 < toks.Length)
                    {
                        double dv;
                        int iv;
                        if (int.TryParse(toks[i + 1], out iv)) times[t] = iv;
                        else if (double.TryParse(toks[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out dv))
                        {
                            times[t] = (int)dv;
                        }
                    }
                    i += 2;
                }
                else
                {
                    i += 1;
                }
            }

            // v2.2.0：不再"预算装不下就降深度"。深度只由棋软/配置决定，
            // 时间是靠"到点截断"守的（Analyse 到 target 就发 stop，用已完成的那一层出分）。
            int? budget = (explicitDepth || waitMode != null) ? (int?)null : MoveBudget(times);
            double? target = PadTarget(budget);

            HaltSearch();
            StopFlag = false;
            Cancel = new Canceller();
            Pending = null;
            int gen = Gen;

            // 单步硬上限：到点由 watchdog 直接吐 bestmove。
            //   go infinite / ponder 不设（本来就要等 stop）
            //   有预算：目标时长 + 余量
            //   只有 depth：按标定表估一个宽松上限，绝不无限等
            int hardMs = 0;
            if (waitMode == null)
            {
                if (target.HasValue)
                {
                    hardMs = (int)target.Value + SearchWatchdogSlackMs;
                }
                else
                {
                    double est = EstMs(depth, Math.Max(2, OptInt("MultiPV")));
                    hardMs = (int)Math.Min(20000.0, est * 4.0 + 2500.0);
                }
            }
            int forcedHard = ForcedHardMs();
            if (forcedHard > 0 && waitMode == null)
            {
                hardMs = forcedHard;
                Log.Write("HULAI_TEST_HARD_MS 生效：单步硬上限 " + hardMs + "ms");
            }
            if (hardMs > 0) Interlocked.Exchange(ref searchDeadlineMs, (long)(Clock.NowMs() + hardMs));
            else Interlocked.Exchange(ref searchDeadlineMs, 0);
            int d = depth;
            string wm = waitMode;
            int? bud = budget;
            double? tgt = target;
            double t0 = tGo;
            int hard = hardMs;
            Thread th = new Thread(delegate()
            {
                RunSearch(d, wm, gen, tgt, bud, t0, hard);
            });
            th.IsBackground = true;
            th.Name = "search";
            SearchThread = th;

            Log.Write("go depth=" + depth + " wait=" + (waitMode == null ? "-" : waitMode)
                      + " gen=" + gen + " budget=" + (budget.HasValue ? budget.Value.ToString() : "-")
                      + " target=" + (target.HasValue ? F0(target.Value) : "-")
                      + " hard=" + (hardMs > 0 ? hardMs.ToString() : "-"));
            th.Start();
        }

        /// <summary>
        /// 让在途搜索作废并收干净，避免两路搜索交叉吐 bestmove。
        /// join 是有上限的：搜索线程要是卡在引擎读上，不能把协议循环一起拖死
        /// （结果靠 gen 作废，bestmove 靠 watchdog 兜底）。
        /// </summary>
        private void HaltSearch()
        {
            Gen++;
            StopFlag = true;
            Cancel.Set();
            Interlocked.Exchange(ref searchDeadlineMs, 0);
            Thread t = SearchThread;
            if (t != null && t.IsAlive && !t.Join(HaltJoinMs))
            {
                Log.Write("在途搜索 " + HaltJoinMs + "ms 未退出，放弃等待（结果按 gen 作废）");
            }
            SearchThread = null;
        }

        private void RunSearch(int depth, string waitMode, int gen, double? target, int? budget, double t0, int hardMs)
        {
            Board bd0 = Pos;
            SampleResult r = null;
            try
            {
                // Hash/Threads 的重启推迟到这里做：它要 400ms 左右，
                // 放在协议循环里会让"下一步棋"直接超时。
                if (OptDirty) ApplyEngineOptions(true);
                if (pendingNewGame)
                {
                    Engine ne;
                    lock (EngLock) { ne = Eng; }
                    if (ne != null)
                    {
                        try
                        {
                            ne.NewGame();
                        }
                        catch (Exception e)
                        {
                            Log.Write("补发 ucinewgame 失败: " + e.Message);
                        }
                    }
                    pendingNewGame = false;
                }

                int initWait = GoInitWaitMs;
                if (budget.HasValue && budget.Value < initWait) initWait = Math.Max(800, budget.Value);
                // 有预算：分析到 target 就收手（到点截断），深度按配置来，不再预先压低。
                // 没预算：用标定表估个宽松上限，引擎卡死也绝不让 GUI 干等。
                double analyseDeadline = 0;
                if (target.HasValue)
                {
                    analyseDeadline = target.Value - (Clock.NowMs() - t0);
                }
                else if (hardMs > 0)
                {
                    analyseDeadline = hardMs - (Clock.NowMs() - t0);
                    if (analyseDeadline < 500) analyseDeadline = 500;
                }
                // 硬上限（含 HULAI_TEST_HARD_MS 强制值）永远优先：它比 target 早就在此收手，
                // 剩下的交给 watchdog 与补齐——这也是「到点必有 bestmove」那条不变量的落点。
                if (hardMs > 0)
                {
                    double cap = hardMs - (Clock.NowMs() - t0);
                    if (analyseDeadline <= 0 || cap < analyseDeadline) analyseDeadline = cap;
                }
                if (analyseDeadline < 1.0) analyseDeadline = 1.0;
                r = SampleMove(depth, Cancel, initWait, analyseDeadline);
            }
            catch (Exception e)
            {
                Log.Write("搜索异常 " + e.GetType().Name + ": " + e.Message);
                Stdio.Err("[hulai] 搜索异常: " + e.Message);
                r = RandomLegal();
            }

            if (gen != Gen)
            {
                Log.Write("搜索 gen=" + gen + " 结果作废（当前 gen=" + Gen + "）");
                return;
            }
            if (r == null) r = RandomLegal();

            if (r.Move == null)
            {
                // 被将死/困毙：不管 GUI 发的是 go 还是 go infinite，都必须立刻回
                if (ClaimBestmove(gen))
                {
                    AfterMy = null;
                    Stdio.Out("bestmove 0000");
                    Log.Write("bestmove 0000（无合法着）用时 " + F0(Clock.NowMs() - t0) + "ms");
                }
                return;
            }

            // watchdog 已经兜底发过 bestmove：这条搜索结果直接丢掉，避免出现两条
            if (IsBestmoveClaimed(gen))
            {
                Log.Write("搜索 gen=" + gen + " 已被 watchdog 兜底，丢弃");
                return;
            }

            // v2.2.0：报实际搜到的那一层。配置 16 层、预算只够 11 层时如实写 11，
            // 不拿"配置深度"冒充成绩（以前降深度后这里写的就是降完的值，看不出区别）。
            int shown = r.Depth > 0 ? r.Depth : depth;
            if (r.Mate.HasValue)
            {
                Stdio.Out("info depth " + shown + " score mate " + r.Mate.Value + " pv " + r.Move);
            }
            else
            {
                Stdio.Out("info depth " + shown + " score cp " + r.Cp + " pv " + r.Move);
            }

            string b0;
            double T0;
            double wb0;
            double tau0;
            CurrentParams(out b0, out T0, out wb0, out tau0);
            Stdio.Out("info string bucket=" + b0
                      + " T=" + F3(T0)
                      + " w_b=" + F2(wb0)
                      + " p=" + F4(r.P)
                      + " budget=" + (budget.HasValue ? budget.Value.ToString() : "-")
                      + " target=" + (target.HasValue ? ((int)target.Value).ToString() : "-")
                      + " hist=" + bd0.History.Count
                      + " rep=" + OptInt("RepeatBan"));

            if (target.HasValue && waitMode == null)
            {
                PadUntil(t0, target.Value);
                if (gen != Gen)
                {
                    Log.Write("补齐期间 gen=" + gen + " 已过期，丢弃 bestmove");
                    return;
                }
                if (IsBestmoveClaimed(gen))
                {
                    Log.Write("补齐期间 gen=" + gen + " 已被 watchdog 兜底，丢弃");
                    return;
                }
            }

            if (waitMode != null)
            {
                Pending = r.Move;
                while (!StopFlag) Thread.Sleep(5);
                Pending = null;
                if (gen != Gen)
                {
                    Log.Write(waitMode + " gen=" + gen + " 已过期，丢弃 bestmove");
                    return;
                }
            }

            if (!ClaimBestmove(gen)) return;
            Stdio.Out("bestmove " + r.Move);

            if (object.ReferenceEquals(Pos, bd0))
            {
                try
                {
                    Board after = bd0.Copy();
                    after.ApplyUci(r.Move);
                    AfterMy = after;
                }
                catch (Exception)
                {
                    AfterMy = null;
                }
            }
            Log.Write("bestmove " + r.Move + " 用时 " + F0(Clock.NowMs() - t0) + "ms depth=" + depth
                      + " budget=" + (budget.HasValue ? budget.Value.ToString() : "-")
                      + " target=" + (target.HasValue ? F0(target.Value) : "-"));
        }

        public void CmdStop()
        {
            StopFlag = true;
            Cancel.Set();
            Interlocked.Exchange(ref searchDeadlineMs, 0);
            Thread t = SearchThread;
            if (t != null && t.IsAlive && !t.Join(HaltJoinMs))
            {
                Log.Write("stop：搜索线程 " + HaltJoinMs + "ms 未退出，先放行协议循环");
            }
            SearchThread = null;
            Pending = null;
        }

        // ---------- 主循环 ----------
        public bool Dispatch(string line)
        {
            string[] toks = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (toks.Length == 0) return true;
            string head = toks[0].ToLowerInvariant();

            if (head == "uci") CmdUci("uci");
            else if (head == "ucci") CmdUci("ucci");
            else if (head == "isready") CmdIsReady();
            else if (head == "ucinewgame")
            {
                // 注意：这里绝不能等初始化。GUI 常常 ucci 之后立刻发 ucinewgame，
                // 原来那句 EnsureReady(120s) 会把协议循环焊死——isready 收不到、
                // 超时后 GUI 就报「引擎未在预期时间内响应」。
                HaltSearch();
                Pos = Board.Start();
                Banned = new List<string>();
                AfterMy = null;
                pendingNewGame = true;
                Engine eng;
                lock (EngLock) { eng = Eng; }
                if (eng != null && Ready.IsSet)
                {
                    try
                    {
                        eng.NewGame();
                        pendingNewGame = false;
                    }
                    catch (Exception)
                    {
                        StartEngine();
                    }
                }
                else
                {
                    Log.Write("ucinewgame 早于初始化完成，记账待补发");
                }
            }
            else if (head == "setoption") CmdSetOption(line);
            else if (head == "position")
            {
                HaltSearch();
                CmdPosition(line);
            }
            else if (head == "banmoves") CmdBanMoves(line);
            else if (head == "go")
            {
                try
                {
                    CmdGo(line);
                }
                catch (Exception e)
                {
                    // go 自己炸了也必须回一条 bestmove，不能让 GUI 干等
                    Log.Write("go 处理异常 " + e.GetType().Name + ": " + e.Message);
                    Stdio.Err("[hulai] go 处理异常: " + e.Message);
                    Stdio.Out("bestmove " + FallbackMove());
                }
            }
            else if (head == "stop") CmdStop();
            else if (head == "ponderhit")
            {
                StopFlag = true;
            }
            else if (head == "nobestmove" || head == "debug" || head == "register"
                     || head == "setboard" || head == "eval" || head == "ping")
            {
            }
            else if (head == "quit") return false;
            return true;
        }

        public void Loop()
        {
            while (true)
            {
                string raw;
                if (!Stdio.TryReadLine(out raw)) break;
                string line = raw.Trim();
                if (line.Length == 0) continue;
                lastCmdMs = Clock.NowMs();
                lastCmd = line.Length > 60 ? line.Substring(0, 60) + "…" : line;
                Log.Write(">> " + line);
                double tCmd = Clock.NowMs();
                try
                {
                    if (!Dispatch(line)) break;
                }
                catch (Exception e)
                {
                    Log.Write("命令异常 " + e.GetType().Name + ": " + e.Message + " | " + line);
                    Stdio.Err("[hulai] 命令处理异常: " + e.Message + " | " + line);
                }
                // 埋点：任何命令把协议循环卡住超过 150ms 都值得记一笔
                // （GUI 判"未响应"基本都长这样）。isready 例外——它本来就按设计
                // 为初始化等最多 ReadyWaitMs，另有 "isready 因初始化等待" 一行。
                double el = Clock.NowMs() - tCmd;
                if (el > 150.0)
                {
                    int sp = line.IndexOf(' ');
                    string head = sp > 0 ? line.Substring(0, sp) : line;
                    if (!string.Equals(head, "isready", StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Write("慢命令 " + head + " 用时 " + F0(el) + "ms（期间协议循环被阻塞）");
                    }
                }
            }

            HaltSearch();
            Engine eng;
            lock (EngLock) { eng = Eng; }
            if (eng != null)
            {
                try
                {
                    eng.Close();
                }
                catch (Exception)
                {
                }
            }
        }

        // ---------- 格式化 ----------
        public static string F0(double v)
        {
            return v.ToString("F0", CultureInfo.InvariantCulture);
        }

        public static string F2(double v)
        {
            return v.ToString("F2", CultureInfo.InvariantCulture);
        }

        public static string F3(double v)
        {
            return v.ToString("F3", CultureInfo.InvariantCulture);
        }

        public static string F4(double v)
        {
            return v.ToString("F4", CultureInfo.InvariantCulture);
        }
    }
}
