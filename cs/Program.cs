// 入口：协议主循环 / --version / --diag / --selftest。
// 对应 Python 版（python-runtime 分支的入口）与 xq/uci_engine.py 的 main() / diag()。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Hulai
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            Stdio.Init();
            string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";

            if (mode == "--version" || mode == "-v" || mode == "/version")
            {
                Stdio.Out(Sampler.Name + " " + Sampler.Version);
                return 0;
            }
            if (mode == "--selftest" || mode == "/selftest")
            {
                return SelfTest();
            }
            if (mode == "--diag" || mode == "/diag")
            {
                return Diag();
            }

            // 握手路径必须一尘不染：日志头、路径探测、初始化全部丢到后台线程，
            // 主线程第一件事就是进协议循环等 uci/ucci。否则慢盘/网络路径/杀软
            // 会把 "回 ucciok" 拖到 GUI 的加载超时之外（=「引擎未在预期时间内响应」）。
            Sampler sampler = new Sampler();
            sampler.StartInit(args);
            try
            {
                sampler.Loop();
            }
            catch (Exception e)
            {
                Log.Write("FATAL " + e.GetType().Name + ": " + e.Message);
                Stdio.Err("[hulai] 致命错误: " + e.GetType().Name + ": " + e.Message);
                return 1;
            }
            finally
            {
                Log.Write("会话结束");
            }
            return 0;
        }

        private static string Pad6(double v)
        {
            string s = v.ToString("F0", CultureInfo.InvariantCulture);
            return s.PadLeft(6);
        }

        /// <summary>启动各阶段耗时自检，用来判断 GUI 报"加载超时"到底卡在哪一步。</summary>
        private static int Diag()
        {
            Log.SessionHeader(new string[] { "--diag" });
            double t0 = Clock.NowMs();

            Stdio.Out(Sampler.Name + " " + Sampler.Version);
            Stdio.Out("exe      " + Win.ExePath());
            Stdio.Out("mode     csharp " + (Win.HasResource(Win.EmbeddedEngineName)
                      ? "单文件（引擎与先验表都已内嵌）"
                      : "多文件（引擎在同级 engine/ 目录）"));
            Stdio.Out("data     " + Win.DataDir());
            Stdio.Out("engine   " + Win.EngineExe());
            Stdio.Out("log      " + Log.Path);
            Stdio.Out(new string('-', 60));

            Sampler s = new Sampler();
            s.LoadParams();
            double t1 = Clock.NowMs();
            s.LoadBook("auto");
            double t2 = Clock.NowMs();
            s.StartEngine();
            double t3 = Clock.NowMs();
            s.Ready.Set();

            Stdio.Out("参数     " + Pad6(t1 - t0) + " ms");
            Stdio.Out("先验表   " + Pad6(t2 - t1) + " ms（" + s.Prior.States + " 局面）");
            Stdio.Out("引擎就绪 " + Pad6(t3 - t2) + " ms（含 NNUE 载入）");

            if (s.Eng != null)
            {
                double t4 = Clock.NowMs();
                SampleResult r = s.SampleMove(6, null, 120000, 20000);
                Stdio.Out("试搜索   " + Pad6(Clock.NowMs() - t4) + " ms  depth 6 -> " + r.Move);
                try
                {
                    s.Eng.Close();
                }
                catch (Exception)
                {
                }
            }
            else
            {
                Stdio.Out("引擎未启动：只能走合法随机着");
            }
            Stdio.Out("合计     " + Pad6(t3 - t0) + " ms（首次运行含引擎解包，之后通常 < 100 ms）");
            Stdio.Out("");
            Stdio.Out("GUI 报「引擎未在预期时间内响应」时，看日志里每条命令的 +ms：");
            Stdio.Out("  " + Log.Path);
            return 0;
        }

        private static string LoadSelftest()
        {
            string beside = Path.Combine(Win.DataDir(), "selftest.txt");
            if (File.Exists(beside))
            {
                try
                {
                    return File.ReadAllText(beside, Encoding.UTF8);
                }
                catch (Exception)
                {
                }
            }
            Stream res = Win.OpenResource("selftest.txt");
            if (res == null) return null;
            using (res)
            using (StreamReader sr = new StreamReader(res, Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        /// <summary>
        /// 黄金数据自检：用 Python 侧生成的期望值校验 C# 移植是否逐位一致。
        /// 覆盖 MT19937/Zobrist、FEN 解析、合法着生成、先验表查表四条链路。
        /// </summary>
        private static int SelfTest()
        {
            string text = LoadSelftest();
            if (text == null)
            {
                Stdio.Out("SELFTEST FAIL: 找不到 selftest.txt（内置资源或 data/selftest.txt）");
                return 2;
            }

            Hulai.Book book = Hulai.Book.Load("auto");
            int pass = 0;
            int fail = 0;
            int shown = 0;

            string[] lines = text.Replace("\r", "").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0) continue;
                string[] f = line.Split('\t');
                if (f.Length < 2) continue;

                try
                {
                    if (f[0] == "KAT")
                    {
                        ulong want = ulong.Parse(f[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        ulong got;
                        if (f[1] == "K0") got = Zobrist.Table[0];
                        else if (f[1] == "p89") got = Zobrist.Table[13 * 90 + 89];
                        else got = Zobrist.Side;
                        if (got == want) pass++;
                        else
                        {
                            fail++;
                            if (shown++ < 5) Stdio.Out("KAT " + f[1] + " 期望 " + want.ToString("x16") + " 实际 " + got.ToString("x16"));
                        }
                    }
                    else if (f[0] == "ZOB")
                    {
                        Board bd = Board.FromFen(f[1]);
                        ulong want = ulong.Parse(f[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        if (bd.Hash == want) pass++;
                        else
                        {
                            fail++;
                            if (shown++ < 5) Stdio.Out("ZOB " + f[1] + " 期望 " + want.ToString("x16") + " 实际 " + bd.Hash.ToString("x16"));
                        }
                    }
                    else if (f[0] == "MOV")
                    {
                        Board bd = Board.FromFen(f[1]);
                        List<string> got = bd.GenMoves();
                        got.Sort(StringComparer.Ordinal);
                        string[] wantArr = f[2].Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                        List<string> want = new List<string>(wantArr);
                        want.Sort(StringComparer.Ordinal);
                        if (got.Count == want.Count)
                        {
                            bool same = true;
                            for (int k = 0; k < got.Count; k++)
                            {
                                if (got[k] != want[k])
                                {
                                    same = false;
                                    break;
                                }
                            }
                            if (same)
                            {
                                pass++;
                                continue;
                            }
                        }
                        fail++;
                        if (shown++ < 5)
                        {
                            Stdio.Out("MOV " + f[1] + " 期望 " + want.Count + " 个，实际 " + got.Count + " 个");
                            Stdio.Out("    多出: " + Diff(got, want) + " / 缺少: " + Diff(want, got));
                        }
                    }
                    else if (f[0] == "BOK")
                    {
                        Board bd = Board.FromFen(f[1]);
                        string[] pairs = f[2].Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                        int bad = 0;
                        for (int k = 0; k < pairs.Length; k++)
                        {
                            string[] kv = pairs[k].Split(':');
                            if (kv.Length != 2) continue;
                            int want = int.Parse(kv[1], CultureInfo.InvariantCulture);
                            int got = book.CountOf(bd.Hash, Hulai.Book.MoveId(kv[0]));
                            if (got != want)
                            {
                                bad++;
                                if (shown++ < 5) Stdio.Out("BOK " + f[1] + " " + kv[0] + " 期望 " + want + " 实际 " + got);
                            }
                        }
                        if (bad == 0) pass++;
                        else fail++;
                    }
                }
                catch (Exception e)
                {
                    fail++;
                    if (shown++ < 5) Stdio.Out("解析失败 " + line + " : " + e.Message);
                }
            }

            Stdio.Out("先验表 " + book.States + " 局面（" + (book.Source == null ? "不可用" : book.Source) + "）");
            Stdio.Out("SELFTEST " + (fail == 0 ? "PASS" : "FAIL") + "  pass=" + pass + " fail=" + fail);
            return fail == 0 ? 0 : 1;
        }

        private static string Diff(List<string> a, List<string> b)
        {
            StringBuilder sb = new StringBuilder();
            int n = 0;
            for (int i = 0; i < a.Count && n < 6; i++)
            {
                bool found = false;
                for (int k = 0; k < b.Count; k++)
                {
                    if (b[k] == a[i])
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    if (n > 0) sb.Append(',');
                    sb.Append(a[i]);
                    n++;
                }
            }
            return sb.ToString();
        }
    }
}
