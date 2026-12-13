// 标准输入输出的严格管理：协议流绝不能被调试信息污染，也绝不能因编码崩掉。
//
// 与 Python 版的对应关系（xq/uci_engine.py 的 setup_stdio / input_lines / out / log）：
//   * 输出固定 UTF-8 无 BOM，行尾一律 "\r\n"（Python 的文本模式在 Windows 上就是 CRLF）
//   * 输出走 WriteFile 直写标准句柄，并把"实际写了多少字节"记进日志——
//     这样"GUI 没反应"到底是没写出去、还是写出去 GUI 没读，日志能分开
//   * 输出失败（管道已断）立刻退出，由 Job Object 连带收掉引擎子进程
//   * 输入逐行嗅探：先按 UTF-8 严格解码，失败退到本机 ANSI（中文 Windows 是 GBK/936）；
//     再剥掉 BOM 与 NUL（有的 GUI 会写 BOM，UTF-16LE 的纯 ASCII 命令剥完 NUL 也能用）
//   * 诊断默认只进日志文件：有的 GUI 会把 stderr 并进 stdout，多写一行就可能把协议流搅乱。
//     需要 stderr 时设 HULAI_VERBOSE=1。
//   * 启动时把三个标准句柄的类型（pipe / char / console / disk）记下来，
//     这是判断"我们写的东西到底进了哪根管子"最直接的证据。

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Threading;
using System.Text;

namespace Hulai
{
    internal static class Stdio
    {
        private static readonly object Sync = new object();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly UTF8Encoding Utf8Strict = new UTF8Encoding(false, true);
        private static Stream stdout;
        private static Encoding fallback;
        private static IEnumerator<string> lines;
        private static bool firstChunkLogged;
        private static double lastDataMs = Clock.NowMs();
        private static bool verbose;
        private static bool verboseRead;
        private static long outBytes;
        private static IntPtr outHandle;
        private static bool outHandleReady;

        /// <summary>
        /// 协议流行尾。默认 CRLF（Python 版在 Windows 上就是这个）。
        /// 少数 GUI 是按 "\n" 切完直接做字符串相等比较的，那样 "uciok\r" 就不等于 "uciok"，
        /// 所以留一个可切换的口子：HULAI_EOL=lf，或由握手重试自动翻转（见 Sampler）。
        /// </summary>
        public static string Eol = "\r\n";

        // ---------------- Win32：句柄诊断 + 直写 ----------------
        private const int STD_INPUT_HANDLE = -10;
        private const int STD_OUTPUT_HANDLE = -11;
        private const int STD_ERROR_HANDLE = -12;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(IntPtr hFile, byte[] lpBuffer, uint nBytesToWrite,
                                             out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetFileType(IntPtr hFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetHandleInformation(IntPtr hObject, out uint lpdwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DuplicateHandle(IntPtr hSourceProcessHandle, IntPtr hSourceHandle,
                                                   IntPtr hTargetProcessHandle, out IntPtr lpTargetHandle,
                                                   uint dwDesiredAccess, bool bInheritHandle, uint dwOptions);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PeekNamedPipe(IntPtr hNamedPipe, IntPtr lpBuffer, uint nBufferSize,
                                                 IntPtr lpBytesRead, out uint lpTotalBytesAvail,
                                                 IntPtr lpBytesLeftThisMessage);

        private static bool Verbose
        {
            get
            {
                if (!verboseRead)
                {
                    verboseRead = true;
                    string v = Environment.GetEnvironmentVariable("HULAI_VERBOSE");
                    verbose = !string.IsNullOrEmpty(v) && v != "0" && v != "false" && v != "off";
                }
                return verbose;
            }
        }

        public static void Init()
        {
            // 控制台代码页为 65001 时，Console.InputEncoding 是"带 BOM 的 UTF-8"，
            // .NET 给子进程建 stdin 的 StreamWriter 会用它，可能把 EF BB BF 写进管道。
            // 引擎收到 BOM 开头的命令会当未知命令、永不回应。这里先钉死成无 BOM 版本。
            try
            {
                Console.InputEncoding = Utf8NoBom;
            }
            catch (Exception)
            {
            }
            try
            {
                stdout = Console.OpenStandardOutput();
            }
            catch (Exception)
            {
                stdout = null;
            }

            string eol = (Environment.GetEnvironmentVariable("HULAI_EOL") ?? "").Trim().ToLowerInvariant();
            if (eol == "lf" || eol == "unix") Eol = "\n";
            else if (eol == "crlf" || eol == "dos") Eol = "\r\n";

            // 句柄体检：GUI 到底给了我们什么管子。pipe = 正常；char/console = 写进控制台
            // 屏幕了（GUI 永远收不到）；invalid = 没给。
            // 协议管道不能被我们自己的子进程（Duffish3）继承。
            // GUI 建管道时通常带 HANDLE_FLAG_INHERIT，而 Process.Start 是
            // bInheritHandles=TRUE——子进程会把我们这根管子也一起继承过去。
            // 实测现象：GUI 日志明确写了「发送就绪检查」，我们这边一个字节都没收到，
            // 而它发出的时刻正好是我们在拉 Duffish3 的那几毫秒。先把继承位清掉。
            ClearInherit(STD_INPUT_HANDLE, "in");
            ClearInherit(STD_OUTPUT_HANDLE, "out");
            ClearInherit(STD_ERROR_HANDLE, "err");

            Log.Write("stdio " + HandleInfo(STD_INPUT_HANDLE, "in") + " "
                      + HandleInfo(STD_OUTPUT_HANDLE, "out") + " "
                      + HandleInfo(STD_ERROR_HANDLE, "err")
                      + " verbose=" + (Verbose ? "1" : "0")
                      + " eol=" + (Eol == "\n" ? "lf" : "crlf"));
        }

        /// <summary>句柄快照（诊断用）：拉完子进程后再打一次，看协议管道有没有被动过。</summary>
        public static string Snapshot()
        {
            return HandleInfo(STD_INPUT_HANDLE, "in") + " "
                   + HandleInfo(STD_OUTPUT_HANDLE, "out") + " "
                   + HandleInfo(STD_ERROR_HANDLE, "err");
        }

        private static void ClearInherit(int which, string name)
        {
            try
            {
                IntPtr h = GetStdHandle(which);
                if (h == IntPtr.Zero || h == new IntPtr(-1)) return;
                if (!SetHandleInformation(h, 1 /*HANDLE_FLAG_INHERIT*/, 0))
                {
                    Log.Write("stdio " + name + " 取消继承失败 err=" + Marshal.GetLastWin32Error());
                }
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 决定协议往哪根管子写。正常情况 stdout 就是管道；
        /// 万一 GUI 只把 stderr 接成管道（stdout 给了控制台），这里自动改走 stderr——
        /// 否则我们写进控制台屏幕，GUI 永远等不到 ucciok。
        /// </summary>
        private static IntPtr OutHandle()
        {
            if (outHandleReady) return outHandle;
            outHandleReady = true;
            IntPtr h = IntPtr.Zero;
            try
            {
                h = GetStdHandle(STD_OUTPUT_HANDLE);
                if (GetFileType(h) == 3)          // FILE_TYPE_PIPE
                {
                    outHandle = h;
                    return outHandle;
                }
                IntPtr e = GetStdHandle(STD_ERROR_HANDLE);
                if (GetFileType(e) == 3)
                {
                    Log.Write("stdout 不是管道，改用 stderr 管道输出协议");
                    outHandle = e;
                    return outHandle;
                }
                outHandle = h;
            }
            catch (Exception)
            {
                outHandle = h;
            }
            return outHandle;
        }

        private static string HandleInfo(int which, string name)
        {
            try
            {
                IntPtr h = GetStdHandle(which);
                if (h == IntPtr.Zero) return name + "=null";
                if (h == new IntPtr(-1)) return name + "=invalid";
                uint t = GetFileType(h);
                string ts;
                if (t == 1) ts = "disk";
                else if (t == 2) ts = "char";
                else if (t == 3) ts = "pipe";
                else ts = "type" + t;
                uint mode;
                bool console = GetConsoleMode(h, out mode);
                uint flags;
                bool ok = GetHandleInformation(h, out flags);
                bool inherit = ok && (flags & 1u) != 0;   // HANDLE_FLAG_INHERIT = 1
                return name + "=0x" + h.ToInt64().ToString("x") + "/" + ts
                       + (console ? "/console" : "") + (inherit ? "/inherit" : "/private");
            }
            catch (Exception e)
            {
                return name + "=err:" + e.GetType().Name;
            }
        }

        // ---------------- 输出 ----------------
        /// <summary>协议流唯一出口。行尾固定 CRLF（见文件头说明，这是兼容性的底线）。</summary>
        public static void Out(string line)
        {
            OutBlock(new string[] { line });
        }

        /// <summary>
        /// 一次 WriteFile 写完整块。握手（id/option/uciok 十几行）用它：
        /// 有些 GUI 发完命令只读一次，按行分十几次写它可能只拿到头几行。
        /// </summary>
        public static void OutBlock(string[] block)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < block.Length; i++)
            {
                sb.Append(block[i]);
                sb.Append(Eol);
            }
            byte[] b = Utf8NoBom.GetBytes(sb.ToString());
            if (!RawWrite(b))
            {
                Log.Write("stdout 管道已断，退出");
                Environment.Exit(0);
            }
            for (int i = 0; i < block.Length; i++) Log.Write("<< " + block[i]);
        }

        private static bool RawWrite(byte[] b)
        {
            lock (Sync)
            {
                IntPtr h = OutHandle();
                if (h != IntPtr.Zero && h != new IntPtr(-1))
                {
                    try
                    {
                        uint wrote;
                        if (WriteFile(h, b, (uint)b.Length, out wrote, IntPtr.Zero))
                        {
                            Interlocked.Add(ref outBytes, wrote);
                            if (wrote != b.Length)
                            {
                                Log.Write("stdout 只写出 " + wrote + "/" + b.Length + " 字节");
                            }
                            return true;
                        }
                        int err = Marshal.GetLastWin32Error();
                        Log.Write("WriteFile 失败 err=" + err + "（共写出 " + outBytes + " 字节）");
                        return false;
                    }
                    catch (Exception e)
                    {
                        Log.Write("WriteFile 异常 " + e.GetType().Name + ": " + e.Message);
                        return false;
                    }
                }

                // 拿不到句柄时退回托管流
                try
                {
                    if (stdout == null) stdout = Console.OpenStandardOutput();
                    stdout.Write(b, 0, b.Length);
                    stdout.Flush();
                    Interlocked.Add(ref outBytes, b.Length);
                    return true;
                }
                catch (Exception e)
                {
                    Log.Write("stdout 写入异常 " + e.GetType().Name + ": " + e.Message);
                    return false;
                }
            }
        }

        /// <summary>累计写进协议管道的字节数（诊断用：证明字节确实离开了进程）。</summary>
        public static long OutBytes
        {
            get { return Interlocked.Read(ref outBytes); }
        }

        /// <summary>诊断信息。默认只进日志：有的 GUI 把 stderr 并进 stdout，多写一行就可能
        /// 把 ucciok 前后的协议流搅乱，所以 stderr 要显式 HULAI_VERBOSE=1 才写。</summary>
        public static void Err(string msg)
        {
            if (Verbose)
            {
                try
                {
                    Stream s = Console.OpenStandardError();
                    byte[] b = Utf8NoBom.GetBytes(msg + Eol);
                    s.Write(b, 0, b.Length);
                    s.Flush();
                }
                catch (Exception)
                {
                }
            }
            Log.Write("!! " + msg);
        }

        // ---------------- 输入 ----------------
        public static bool TryReadLine(out string line)
        {
            if (lines == null) lines = Lines().GetEnumerator();
            try
            {
                if (lines.MoveNext())
                {
                    line = lines.Current;
                    return true;
                }
            }
            catch (Exception)
            {
            }
            line = null;
            return false;
        }

        private static Encoding Fallback()
        {
            if (fallback == null)
            {
                try
                {
                    fallback = Encoding.GetEncoding(936);   // 中文 Windows ANSI
                }
                catch (Exception)
                {
                    try
                    {
                        fallback = Encoding.GetEncoding(28591);  // latin-1
                    }
                    catch (Exception)
                    {
                        fallback = Encoding.UTF8;
                    }
                }
            }
            return fallback;
        }

        private static IEnumerable<string> Lines()
        {
            // 自己复制一份 stdin 句柄来读。
            // Console.OpenStandardInput() 内部是 SafeFileHandle(ownsHandle:true)，
            // 而 Process.StandardInput 会触发 Console.InputEncoding getter，在同一个
            // 句柄值上再建一个拥有型流；任何一次终结/替换都可能把这根管道关掉——
            // 管道一关，GUI 的写入就报 ERROR_NO_DATA，它的写通道直接死掉，
            // 后续 position/go 全丢（现象正是"GUI 说发了、我们一个字节收不到"）。
            // 复制一份自己持有，原句柄怎么被折腾都不影响读取，管道也始终有人读。
            IntPtr hIn = GetStdHandle(STD_INPUT_HANDLE);
            IntPtr hRead = hIn;
            IntPtr dup;
            if (DuplicateHandle(GetCurrentProcess(), hIn, GetCurrentProcess(), out dup,
                                0, false, 2 /*DUPLICATE_SAME_ACCESS*/))
            {
                hRead = dup;
                Log.Write("stdin 已复制句柄 0x" + dup.ToInt64().ToString("x"));
            }
            else
            {
                Log.Write("DuplicateHandle 失败 err=" + Marshal.GetLastWin32Error() + "，直接用原句柄");
            }

            Stream s;
            try
            {
                s = new FileStream(new SafeFileHandle(hRead, true), FileAccess.Read, 4096, false);
            }
            catch (Exception e)
            {
                Log.Write("stdin 打开失败 " + e.GetType().Name + ": " + e.Message);
                yield break;
            }

            // 管道就用 PeekNamedPipe 轮询：既能给心跳，又能在"GUI 说发了、我们收不到"时
            // 直接看到管道里到底有没有字节（avail>0 说明数据到了但没读出来；avail=0 说明
            // 对方根本没写进来）。不是管道（控制台）就退回阻塞读。
            bool poll = GetFileType(hRead) == 3;
            Log.Write("stdin 句柄 0x" + hRead.ToInt64().ToString("x") + (poll ? " 按管道轮询" : " 按阻塞读"));

            byte[] buf = new byte[65536];
            MemoryStream cur = new MemoryStream(256);
            double lastBeat = Clock.NowMs();
            double beatGap = 5000.0;
            while (true)
            {
                int n = 0;
                bool got = false;
                if (poll)
                {
                    uint avail;
                    if (!PeekNamedPipe(hRead, IntPtr.Zero, 0, IntPtr.Zero, out avail, IntPtr.Zero))
                    {
                        int err = Marshal.GetLastWin32Error();
                        Log.Write("PeekNamedPipe 失败 err=" + err + "，退回阻塞读");
                        poll = false;
                    }
                    else if (avail == 0)
                    {
                        double now = Clock.NowMs();
                        if (now - lastBeat >= beatGap)
                        {
                            lastBeat = now;
                            beatGap = 60000.0;      // 之后每分钟一条，别刷爆日志
                            Log.Write("stdin 空闲 " + ((now - lastDataMs) / 1000.0).ToString("F0")
                                      + "s（自最后一个数据块），管道内 0 字节");
                        }
                        Thread.Sleep(5);
                        continue;
                    }
                    else
                    {
                        int want = avail > buf.Length ? buf.Length : (int)avail;
                        try
                        {
                            n = s.Read(buf, 0, want);
                        }
                        catch (Exception e)
                        {
                            Log.Write("stdin 读取异常 " + e.GetType().Name + ": " + e.Message);
                            break;
                        }
                        got = true;
                    }
                }
                if (!got)
                {
                    try
                    {
                        n = s.Read(buf, 0, buf.Length);
                    }
                    catch (Exception e)
                    {
                        Log.Write("stdin 读取异常 " + e.GetType().Name + ": " + e.Message);
                        break;
                    }
                }
                if (n <= 0)
                {
                    Log.Write("stdin 读到 EOF");
                    break;
                }
                lastDataMs = Clock.NowMs();
                if (!firstChunkLogged)
                {
                    // GUI 发的是 UTF-8 / GBK / UTF-16、有没有 BOM、是不是压根没发换行，
                    // 看这一行 hex 就知道（最多 64 字节）。
                    firstChunkLogged = true;
                    Log.Write("stdin 首个数据块 " + n + " 字节 hex=" + Hex(buf, n));
                }
                else
                {
                    // 后续每个数据块都记：排查"GUI 说发了、我们没收到"时，
                    // 这条能证明字节到底有没有到进程里。
                    Log.Write("stdin 收到 " + n + " 字节 hex=" + Hex(buf, n));
                }
                for (int i = 0; i < n; i++)
                {
                    byte c = buf[i];
                    if (c == (byte)'\n')
                    {
                        yield return Decode(cur);
                        cur.SetLength(0);
                    }
                    else if (c == (byte)'\r')
                    {
                        // 忽略，行尾统一按 \n 切
                    }
                    else
                    {
                        cur.WriteByte(c);
                    }
                }
            }
            if (cur.Length > 0) yield return Decode(cur);
        }

        private static string Decode(MemoryStream ms)
        {
            byte[] b = ms.ToArray();
            if (b.Length == 0) return "";
            string s;
            try
            {
                s = Utf8Strict.GetString(b);
            }
            catch (Exception)
            {
                s = Fallback().GetString(b);
            }
            return Sanitize(s);
        }

        /// <summary>剥掉 BOM 与 NUL。UTF-16LE 的纯 ASCII 命令剥完 NUL 正好还原成原文。</summary>
        private static string Sanitize(string s)
        {
            if (s.IndexOf('\uFEFF') < 0 && s.IndexOf('\0') < 0) return s;
            StringBuilder sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\0' || c == '\uFEFF') continue;
                sb.Append(c);
            }
            return sb.ToString();
        }

        private static string Hex(byte[] b, int n)
        {
            if (n > 64) n = 64;
            StringBuilder sb = new StringBuilder(n * 2);
            for (int i = 0; i < n; i++) sb.Append(b[i].ToString("x2"));
            return sb.ToString();
        }
    }
}
