// 公共设施：单调时钟 + 运行日志。对应 xq/uilog.py。

using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Hulai
{
    internal static class Clock
    {
        private static readonly Stopwatch Sw = Stopwatch.StartNew();

        /// <summary>进程启动以来的毫秒数（单调，不受系统时间调整影响）。</summary>
        public static double NowMs()
        {
            return Sw.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>
    /// 运行日志：GUI 报"引擎未在预期时间内响应"时，靠它定位卡在哪一步。
    /// 落点按顺序尝试：HULAI_LOG 环境变量 → exe 同级 hulai.log → %TEMP%。
    /// 每条带毫秒时间戳，>2MB 自动轮转。
    /// </summary>
    internal static class Log
    {
        private const long MaxBytes = 2L * 1024 * 1024;
        private static readonly object Sync = new object();
        private static StreamWriter writer;
        private static string logPath;
        private static bool failed;

        public static string Path
        {
            get
            {
                Open();
                return logPath;
            }
        }

        private static string[] Candidates()
        {
            string spec = (Environment.GetEnvironmentVariable("HULAI_LOG") ?? "").Trim();
            string low = spec.ToLowerInvariant();
            if (low == "off" || low == "0" || low == "false" || low == "no" || low == "none")
            {
                return new string[0];
            }
            if (spec.Length > 0 && low != "on" && low != "1" && low != "true" && low != "yes")
            {
                if (low.EndsWith(".log") || low.EndsWith(".txt")) return new string[] { spec };
                return new string[] { System.IO.Path.Combine(spec, "hulai.log") };
            }
            string app = Win.AppDir();
            string tmp = System.IO.Path.GetTempPath();
            return new string[]
            {
                System.IO.Path.Combine(app, "hulai.log"),
                System.IO.Path.Combine(tmp, "hulai.log")
            };
        }

        private static void Open()
        {
            if (writer != null || failed) return;
            string[] cands = Candidates();
            for (int i = 0; i < cands.Length; i++)
            {
                try
                {
                    string p = cands[i];
                    string dir = System.IO.Path.GetDirectoryName(p);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    FileInfo fi = new FileInfo(p);
                    if (fi.Exists && fi.Length > MaxBytes)
                    {
                        try
                        {
                            string bak = p + ".1";
                            if (File.Exists(bak)) File.Delete(bak);
                            File.Move(p, bak);
                        }
                        catch (Exception)
                        {
                        }
                    }
                    FileStream fs = new FileStream(p, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    writer = new StreamWriter(fs, new UTF8Encoding(false));
                    logPath = p;
                    return;
                }
                catch (Exception)
                {
                }
            }
            failed = true;
        }

        public static void Write(string msg)
        {
            Open();
            if (writer == null) return;
            string stamp = "[" + DateTime.Now.ToString("HH:mm:ss.fff")
                           + " +" + string.Format("{0,8:F0}", Clock.NowMs()) + "ms]";
            try
            {
                lock (Sync)
                {
                    writer.Write(stamp + " " + msg + "\n");
                    writer.Flush();
                }
            }
            catch (Exception)
            {
            }
        }

        /// <summary>写会话分隔头，方便在长日志里按次切分。</summary>
        public static void SessionHeader(string[] argv)
        {
            Write(new string('=', 72));
            Write("session pid=" + Process.GetCurrentProcess().Id
                  + " argv=" + (argv == null ? "[]" : string.Join(" ", argv)));
            Write("parent=" + Win.ParentProcess());
            Write("cwd=" + Environment.CurrentDirectory);
            Write("mode=csharp app_dir=" + Win.AppDir());
            Write("exe=" + Win.ExePath());
            Write("data=" + Win.DataDir());
            Write("engine=" + Win.EngineHint());
            Write("env XIANGQI_DATA_DIR=" + Environment.GetEnvironmentVariable("XIANGQI_DATA_DIR")
                  + " XIANGQI_ENGINE_EXE=" + Environment.GetEnvironmentVariable("XIANGQI_ENGINE_EXE")
                  + " HULAI_LOG=" + Environment.GetEnvironmentVariable("HULAI_LOG"));
        }
    }
}
