// 打分引擎的 UCI 封装：常驻进程 + 读线程 + 超时重拉 + MultiPV 解析。
// 对应 xq/uci.py。
//
// 教训（照抄 Python 版的结论）：
//   * 绝不为每次调用起进程（Windows 下 CreateProcess + 10MB 级 NNUE 加载 300-600ms）
//   * 常驻进程，靠 isready/readyok 做同步屏障
//   * 管道读必须带超时，否则引擎卡死会拖死整个批处理
//
// v2.1.0 起打分引擎换 Pikafish（传统版），但这里刻意不写死引擎品牌：
// 只从 `id name` 里认家族，用来决定"要不要发 usemillisec 这种厂商私有选项"。

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Hulai
{
    internal sealed class EngineError : Exception
    {
        public EngineError(string msg) : base(msg)
        {
        }
    }

    /// <summary>可跨线程置位的取消标志（对应 Python 的 threading.Event）。</summary>
    internal sealed class Canceller
    {
        private volatile bool flag;

        public bool IsSet
        {
            get { return flag; }
        }

        public void Set()
        {
            flag = true;
        }
    }

    internal sealed class Candidate
    {
        public int Rank;
        public string Move;
        public int? Cp;
        public int? Mate;
        public int Depth;
    }

    internal sealed class Engine : IDisposable
    {
        private const string Eof = "\u0000EOF\u0000";
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        /// <summary>引擎启动/同步的硬上限。60 秒太长了：引擎一旦卡住，
        /// 协议循环虽然不阻塞，但 go 会一直等初始化，GUI 早就判超时了。</summary>
        private const double StartTimeoutSec = 15.0;
        private const double SyncTimeoutSec = 15.0;

        /// <summary>到点截断后，发 stop 到拿 bestmove 的收尾窗口。</summary>
        private const double StopDrainMs = 2000.0;

        public string Exe;
        public string Cwd;
        public int HashMb;
        public int Threads;
        public double Timeout;
        public int Multipv;
        public int Calls;

        /// <summary>`id name` 报上来的引擎名（Pikafish 2024-07-24 / Duffish3 ...）。
        /// 用来判断厂商私有选项，不参与打分逻辑。</summary>
        public string EngineId;

        /// <summary>最近一次分析里引擎给出的首选着。搜索卡住时 watchdog 拿它兜底，
        /// 比"随便挑一个合法着"强得多。</summary>
        public volatile string LastBest;

        /// <summary>最近一次 Analyse 是不是"到点截断"结束的（发过 stop、只算完前几层）。
        /// 调用方据此决定要不要把这次耗时记进标定表、要不要如实报 depth。</summary>
        public volatile bool Truncated;

        private int wantMpv;
        private Process proc;
        private BlockingCollection<string> queue;
        private Thread reader;
        private Stream stdinRaw;

        public Engine(string exe, string cwd, int hashMb, int threads, int multipv, double timeout)
        {
            Exe = exe;
            Cwd = cwd;
            HashMb = hashMb;
            Threads = threads;
            Timeout = timeout;
            wantMpv = multipv;
            Multipv = 0;
            Start(multipv);
        }

        // ---------------- 生命周期 ----------------
        private void Start(int multipv)
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = Exe;
            psi.WorkingDirectory = Cwd;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;

            proc = Process.Start(psi);
            if (proc == null) throw new EngineError("cannot start engine: " + Exe);
            Log.Write("engine: spawned pid=" + proc.Id);

            try
            {
                bool ok = Win.AttachToJob(proc);
                Log.Write("engine: job " + (ok ? "ok" : "skip"));
            }
            catch (Exception e)
            {
                Log.Write("engine: job fail " + e.GetType().Name);
            }

            queue = new BlockingCollection<string>();
            reader = new Thread(Pump);
            reader.IsBackground = true;
            reader.Name = "engine-reader";
            reader.Start();

            // 关键：不能用 proc.StandardInput 直接写。
            // 它内部按 Console.InputEncoding 建 StreamWriter，而控制台代码页为 65001
            // 时该编码带 BOM，StreamWriter 会在第一行命令前写入 EF BB BF。
            // Duffish3 收到 "\xEF\xBB\xBFuci" 会当成未知命令，于是永不回应 uciok
            // —— 表现为初始化卡满 60 秒、每个会话都超时（GUI 里就是"引擎未响应"）。
            // 这里改走裸流 + 无 BOM 的 UTF-8，彻底绕开代码页。
            stdinRaw = proc.StandardInput.BaseStream;
            Log.Write("engine: stdin ready");

            // stderr 必须有人读，否则管道写满会把引擎卡死（Python 版用 DEVNULL 达到同样效果）
            Thread errReader = new Thread(DrainStderr);
            errReader.IsBackground = true;
            errReader.Name = "engine-stderr";
            errReader.Start();

            Send("uci");
            Log.Write("engine: sent uci");
            EngineId = Handshake(Clock.NowMs() + StartTimeoutSec * 1000.0);
            Log.Write("engine: uciok id=" + (EngineId == null ? "(未知)" : EngineId));
            Send("setoption name Hash value " + HashMb);
            Send("setoption name Threads value " + Threads);
            SetMultipv(multipv);
            // Duffish3 的私有选项：让 wtime/btime 按毫秒解释。别的引擎没有这个选项，
            // 发了它会在 stdout 回一行 "No such option"，虽然被 Expect 跳过不影响功能，
            // 但没必要往协议流里塞噪声，所以按家族门控。
            if (IsDuffish) Send("setoption name usemillisec value true");
            Sync();

            // 冒烟：一条深度 4 的搜索，确认 NNUE 正常
            List<Candidate> r = Analyse(Board.StartFen, 4, 1, null, null, 8000.0);
            if (r.Count == 0) throw new EngineError("engine smoke test failed");

            // 冒烟会把开局局面的置换表条目留在表里，让"同一局面的第一次真实搜索"
            // 与"冷启动搜索"给出不同的分（Pikafish 在浅深度上尤其敏感：同一局面
            // 重搜一次 cp 能差几十）。清一次表，保证第一手棋与出厂标定一致。
            NewGame();
        }

        /// <summary>发完 uci 后一路读到 uciok，顺手把 `id name` 记下来。</summary>
        private string Handshake(double deadlineMs)
        {
            string id = null;
            while (true)
            {
                string line = ReadLine(deadlineMs, 1000);
                if (line.StartsWith("uciok")) return id;
                if (id == null && line.StartsWith("id name "))
                {
                    id = line.Substring("id name ".Length).Trim();
                }
            }
        }

        /// <summary>Duffish 家族（有 usemillisec 之类的私有选项）。</summary>
        public bool IsDuffish
        {
            get
            {
                if (string.IsNullOrEmpty(EngineId)) return true; // 认不出来就按老引擎发
                return EngineId.IndexOf("duffish", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }

        private void Pump()
        {
            int n = 0;
            try
            {
                string line;
                while ((line = proc.StandardOutput.ReadLine()) != null)
                {
                    if (n < 3)
                    {
                        // 只记前 3 行：足够判断引擎是否在应答，又不会把日志刷爆
                        Log.Write("engine-out: " + line);
                        n++;
                    }
                    queue.Add(line);
                }
                Log.Write("engine-out: EOF");
            }
            catch (Exception e)
            {
                Log.Write("engine-out: 读取异常 " + e.GetType().Name);
            }
            try
            {
                queue.Add(Eof);
            }
            catch (Exception)
            {
            }
        }

        private void DrainStderr()
        {
            try
            {
                string line;
                while ((line = proc.StandardError.ReadLine()) != null)
                {
                    Log.Write("engine-err: " + line);
                }
            }
            catch (Exception)
            {
            }
        }

        public void Close()
        {
            try
            {
                Send("quit");
                proc.WaitForExit(2000);
            }
            catch (Exception)
            {
            }
            try
            {
                proc.Kill();
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            Close();
        }

        public void Restart()
        {
            try
            {
                proc.Kill();
            }
            catch (Exception)
            {
            }
            Start(wantMpv);
        }

        public void RestartWith(int? hashMb, int? threads, int? multipv)
        {
            if (hashMb.HasValue) HashMb = hashMb.Value;
            if (threads.HasValue) Threads = threads.Value;
            if (multipv.HasValue)
            {
                wantMpv = multipv.Value;
                Multipv = 0;
            }
            Restart();
        }

        // ---------------- 底层收发 ----------------
        private void Send(string cmd)
        {
            if (proc.HasExited) throw new EngineError("engine died");
            byte[] b = Utf8NoBom.GetBytes(cmd + "\n");
            stdinRaw.Write(b, 0, b.Length);
            stdinRaw.Flush();
        }

        private string ReadLine(double deadlineMs, int pollMs)
        {
            while (true)
            {
                double remain = deadlineMs - Clock.NowMs();
                if (remain <= 0) throw new TimeoutException("engine read timeout");
                int wait = (int)Math.Min(remain, pollMs);
                if (wait < 1) wait = 1;
                string line;
                if (queue.TryTake(out line, wait))
                {
                    if (line == Eof) throw new EngineError("engine closed pipe");
                    return line;
                }
            }
        }

        private void Expect(string token)
        {
            Expect(token, Clock.NowMs() + StartTimeoutSec * 1000.0);
        }

        private void Expect(string token, double deadlineMs)
        {
            while (true)
            {
                string line = ReadLine(deadlineMs, 1000);
                if (line.StartsWith(token)) return;
            }
        }

        public void Sync()
        {
            Send("isready");
            double t = Timeout > 0 && Timeout < SyncTimeoutSec ? Timeout : SyncTimeoutSec;
            Expect("readyok", Clock.NowMs() + t * 1000.0);
        }

        private void SetMultipv(int k)
        {
            if (Multipv == k) return;
            Send("setoption name MultiPV value " + k);
            Multipv = k;
        }

        public void NewGame()
        {
            Send("ucinewgame");
            Sync();
        }

        // ---------------- 分析 ----------------
        /// <summary>
        /// 返回按引擎排名排序的候选。canceller 置位后会向引擎发 stop，
        /// 用当前已有候选尽快收尾；searchmoves 限定根节点候选集合（用于重复禁令重搜）。
        /// deadlineMs &gt; 0 时是"到点截断"的时刻（从进入本函数算起）：到点发 stop，
        /// 拿引擎已经算完的那一层出分。v2.2.0 起时间由这里守，不再靠预先降深度省时间；
        /// 引擎彻底卡死时读超时仍然兜底（重启管道），GUI 不会静默几十秒。
        /// </summary>
        public List<Candidate> Analyse(string fen, int depth, int multipv, Canceller canceller,
                                       List<string> searchmoves, double deadlineMs)
        {
            SetMultipv(multipv);
            Send("position fen " + fen);
            string go = "go depth " + depth;
            if (searchmoves != null && searchmoves.Count > 0)
            {
                go += " searchmoves " + string.Join(" ", searchmoves.ToArray());
            }
            Send(go);

            Truncated = false;
            double budget = deadlineMs > 0 ? deadlineMs : Timeout * 1000.0;
            double deadline = Clock.NowMs() + budget;
            LastBest = null;
            Dictionary<int, Candidate> best = new Dictionary<int, Candidate>();
            bool stopped = false;

            while (true)
            {
                if (!stopped)
                {
                    bool cancel = canceller != null && canceller.IsSet;
                    // 到点截断：深度按配置搜，时间到就收手，用已完成的那层结果
                    bool timeUp = deadlineMs > 0 && Clock.NowMs() >= deadline;
                    if (cancel || timeUp)
                    {
                        stopped = true;
                        Truncated = timeUp && !cancel;
                        try
                        {
                            Send("stop");
                        }
                        catch (Exception)
                        {
                        }
                        deadline = Clock.NowMs() + StopDrainMs;
                    }
                }
                string line;
                try
                {
                    // 没在收尾时按 100ms 切片读：这样"到点"最迟 100ms 内就能被发现并发出 stop，
                    // 而不是等到引擎下一次吐 info 才发现时间已经用光。
                    double slice = stopped ? deadline : Math.Min(deadline, Clock.NowMs() + 100.0);
                    line = ReadLine(slice, stopped && canceller != null ? 20 : 100);
                }
                catch (TimeoutException)
                {
                    if (stopped)
                    {
                        // 发过 stop 还等不到 bestmove：重启一条干净管道，防止污染下一次分析
                        Restart();
                        break;
                    }
                    if (Clock.NowMs() < deadline) continue;   // 只是切片到期
                    if (deadlineMs > 0) continue;             // 到点截断：下一轮顶部发 stop
                    throw new TimeoutException("engine read timeout");
                }
                if (line.StartsWith("bestmove")) break;
                if (line.IndexOf(" score ", StringComparison.Ordinal) < 0) continue;
                if (line.IndexOf(" pv ", StringComparison.Ordinal) < 0) continue;
                Candidate c = ParseInfo(line);
                if (c != null)
                {
                    best[c.Rank] = c;
                    if (c.Rank == 1) LastBest = c.Move;
                }
            }

            Calls++;
            List<int> ranks = new List<int>(best.Keys);
            ranks.Sort();
            List<Candidate> res = new List<Candidate>(ranks.Count);
            for (int i = 0; i < ranks.Count; i++) res.Add(best[ranks[i]]);
            return res;
        }

        public string BestMove(string fen, int depth)
        {
            List<Candidate> r = Analyse(fen, depth, 1, null, null, 0);
            return r.Count > 0 ? r[0].Move : null;
        }

        private static Candidate ParseInfo(string line)
        {
            string[] tok = line.Split(' ');
            int mpv = 1;
            int? cp = null;
            int? mate = null;
            int d = 0;
            int i = 1;
            while (i < tok.Length)
            {
                string t = tok[i];
                if (t == "depth")
                {
                    if (i + 1 >= tok.Length) return null;
                    int v;
                    if (!int.TryParse(tok[i + 1], out v)) return null;
                    d = v;
                    i += 2;
                }
                else if (t == "multipv")
                {
                    if (i + 1 >= tok.Length) return null;
                    int v;
                    if (!int.TryParse(tok[i + 1], out v)) return null;
                    mpv = v;
                    i += 2;
                }
                else if (t == "score")
                {
                    if (i + 1 >= tok.Length) return null;
                    if (tok[i + 1] == "cp")
                    {
                        if (i + 2 >= tok.Length) return null;
                        int v;
                        if (!int.TryParse(tok[i + 2], out v)) return null;
                        cp = v;
                        i += 3;
                    }
                    else if (tok[i + 1] == "mate")
                    {
                        if (i + 2 >= tok.Length) return null;
                        int v;
                        if (!int.TryParse(tok[i + 2], out v)) return null;
                        mate = v;
                        i += 3;
                    }
                    else
                    {
                        i += 2;
                    }
                }
                else if (t == "pv")
                {
                    if (i + 1 >= tok.Length) return null;
                    Candidate c = new Candidate();
                    c.Rank = mpv;
                    c.Move = tok[i + 1];
                    c.Cp = cp;
                    c.Mate = mate;
                    c.Depth = d;
                    return c;
                }
                else
                {
                    i += 1;
                }
            }
            return null;
        }

        /// <summary>把 mate 分压到 cp 尺度，保持单调且不与普通分混淆。</summary>
        public static int ScoreToCp(Candidate c)
        {
            if (c == null) return -10000;
            if (c.Mate.HasValue)
            {
                int m = c.Mate.Value;
                // Pikafish 会把"按棋规当场判负"的局面报成 `score mate 0`（= -VALUE_MATE），
                // 长将/长捉就落在这里。它是最差分，不是"零步杀"，别让指数把它当成 +9000。
                if (m == 0) return -9000;
                return m > 0 ? 9000 - Math.Abs(m) * 10 : -9000 + Math.Abs(m) * 10;
            }
            return c.Cp.HasValue ? c.Cp.Value : 0;
        }
    }
}
