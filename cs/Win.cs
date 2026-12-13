// 运行时路径解析 + Job Object（子进程随父进程一起结束）。
// 对应 xq/paths.py 与 xq/winjob.py。
//
// 查找优先级（先命中先用）：
//   1. 环境变量 XIANGQI_ENGINE_EXE / XIANGQI_ENGINE_DIR / XIANGQI_DATA_DIR
//   2. exe 同级目录 —— 想换引擎/换先验表，直接改这里，不必重新编译
//        <exe>/engine/、<exe>/引擎/Pikafish传统版/、<exe>/引擎/Duffish3/、<exe>/引擎/
//   3. 打包内置资源（/resource: 嵌进来的引擎），首次运行解到 %LOCALAPPDATA% 缓存
//
// 单文件版（v2.1.0 起）：发布包里只有 hulai.exe 一个文件。引擎是 Pikafish 传统版
// ——它的 NNUE 权重编译进了自己的 exe，所以「引擎 + 权重」只占一个文件，
// 整个发布包才能真正是一个 exe。旧包（exe + engine/Duffish3 + .nnue）仍然照常工作：
// 同级目录存在引擎时优先用同级的，内置的那份只作兜底。
//
// 与 Python 版的差异：C# 版没有 PyInstaller 的"引导进程 + 真身进程"两段式，
// 所以不需要 xq/watchdog.py 的父进程看门狗；子进程回收靠 Job Object 就够了。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Hulai
{
    internal static class Win
    {
        /// <summary>内置引擎在资源里的文件名（发布包唯一那个 exe 的解包名）。</summary>
        public const string EmbeddedEngineName = "pikafish.exe";

        /// <summary>同级目录探测用的已知引擎名，按优先级排列。</summary>
        public static readonly string[] EngineExeNames = new string[]
        {
            EmbeddedEngineName, "Pikafish传统版.exe", "Pikafish.exe",
            "Duffish3_bmi2.exe", "Duffish3.exe"
        };

        public static readonly string[] EngineDirNames = new string[]
        {
            "engine", "引擎/Pikafish传统版", "引擎/Duffish3", "引擎"
        };

        // ---------------- 路径 ----------------
        public static string ExePath()
        {
            try
            {
                return Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
            }
            catch (Exception)
            {
                return Process.GetCurrentProcess().MainModule.FileName;
            }
        }

        /// <summary>exe 所在目录；拿不到时退回当前工作目录。</summary>
        public static string AppDir()
        {
            try
            {
                string p = Path.GetDirectoryName(ExePath());
                if (!string.IsNullOrEmpty(p)) return p;
            }
            catch (Exception)
            {
            }
            return Environment.CurrentDirectory;
        }

        private static bool HasParams(string dir)
        {
            try
            {
                return Directory.Exists(dir) && File.Exists(Path.Combine(dir, "params.json"));
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 只按已知引擎文件名探测（纯 stat，不枚举目录）。
        /// 握手阶段只能走这条路：GUI 的加载超时通常只有 1-3 秒，
        /// 而 <c>Directory.GetFiles</c> 在慢盘、网络路径、杀软钩子上能卡几百毫秒到几秒。
        /// </summary>
        private static bool HasKnownExe(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return false;
                for (int i = 0; i < EngineExeNames.Length; i++)
                {
                    if (File.Exists(Path.Combine(dir, EngineExeNames[i]))) return true;
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>任意 *.exe 都算（支持用户自备引擎），代价是一次目录枚举。</summary>
        private static bool HasAnyExe(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return false;
                return Directory.GetFiles(dir, "*.exe").Length > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>data/：含 params.json 的目录；都没有时退回 exe 同级（便于报错提示）。</summary>
        public static string DataDir()
        {
            string env = Environment.GetEnvironmentVariable("XIANGQI_DATA_DIR");
            if (!string.IsNullOrEmpty(env) && HasParams(env)) return env;
            string app = AppDir();
            string cand = Path.Combine(app, "data");
            if (HasParams(cand)) return cand;
            return cand;
        }

        public static string EngineDir()
        {
            return EngineDir(true);
        }

        /// <summary>
        /// allowScan=false 时只做精确文件名探测，绝不枚举目录——握手前用它，
        /// 保证"回 ucciok"这件事与磁盘/网络速度无关。
        /// </summary>
        public static string EngineDir(bool allowScan)
        {
            string env = Environment.GetEnvironmentVariable("XIANGQI_ENGINE_DIR");
            if (!string.IsNullOrEmpty(env) && HasKnownExe(env)) return env;

            // 第一轮：已知文件名（pikafish.exe / Pikafish传统版.exe / Duffish3*.exe），纯 stat
            string dir = AppDir();
            for (int up = 0; up < 3 && !string.IsNullOrEmpty(dir); up++)
            {
                for (int i = 0; i < EngineDirNames.Length; i++)
                {
                    string cand = Path.Combine(dir, EngineDirNames[i].Replace('/', Path.DirectorySeparatorChar));
                    if (HasKnownExe(cand)) return cand;
                }
                DirectoryInfo parent = Directory.GetParent(dir);
                if (parent == null) break;
                dir = parent.FullName;
            }
            if (!allowScan) return null;

            // 第二轮：任意 *.exe（用户自备引擎）。只有第一轮没命中才付枚举的代价。
            dir = AppDir();
            for (int up = 0; up < 3 && !string.IsNullOrEmpty(dir); up++)
            {
                for (int i = 0; i < EngineDirNames.Length; i++)
                {
                    string cand = Path.Combine(dir, EngineDirNames[i].Replace('/', Path.DirectorySeparatorChar));
                    if (HasAnyExe(cand)) return cand;
                }
                DirectoryInfo parent = Directory.GetParent(dir);
                if (parent == null) break;
                dir = parent.FullName;
            }
            return null;
        }

        /// <summary>引擎可执行文件全路径；找不到返回 null。</summary>
        public static string EngineExe()
        {
            string env = Environment.GetEnvironmentVariable("XIANGQI_ENGINE_EXE");
            if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;

            string dir = EngineDir();
            if (dir != null)
            {
                for (int i = 0; i < EngineExeNames.Length; i++)
                {
                    string cand = Path.Combine(dir, EngineExeNames[i]);
                    if (File.Exists(cand)) return cand;
                }
                try
                {
                    string[] exes = Directory.GetFiles(dir, "*.exe");
                    Array.Sort(exes, StringComparer.OrdinalIgnoreCase);
                    if (exes.Length > 0) return exes[0];
                }
                catch (Exception)
                {
                }
            }

            // 内置资源（/resource: 打进来的引擎）：解到 %LOCALAPPDATA% 缓存后使用
            return ExtractEmbeddedEngine();
        }

        /// <summary>只报告引擎位置，不触发内置资源解包、也不枚举目录（写日志头用）。</summary>
        public static string EngineHint()
        {
            string env = Environment.GetEnvironmentVariable("XIANGQI_ENGINE_EXE");
            if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
            string dir = EngineDir(false);
            if (dir != null) return dir;
            return HasResource(EmbeddedEngineName) ? "embedded " + EmbeddedEngineName + "（首次运行解包到 %LOCALAPPDATA%）" : "(未找到)";
        }

        // ---------------- 内置资源 ----------------
        public static Assembly Self()
        {
            return Assembly.GetExecutingAssembly();
        }

        public static bool HasResource(string name)
        {
            try
            {
                string[] names = Self().GetManifestResourceNames();
                for (int i = 0; i < names.Length; i++)
                {
                    if (names[i] == name || names[i].EndsWith("." + name, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch (Exception)
            {
            }
            return false;
        }

        public static Stream OpenResource(string name)
        {
            string[] names = Self().GetManifestResourceNames();
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i] == name || names[i].EndsWith("." + name, StringComparison.OrdinalIgnoreCase))
                {
                    return Self().GetManifestResourceStream(names[i]);
                }
            }
            return null;
        }

        /// <summary>把内置资源解到缓存目录；已存在且大小一致就直接复用。</summary>
        public static string ExtractResource(string resName, string fileName)
        {
            try
            {
                Stream src = OpenResource(resName);
                if (src == null) return null;
                using (src)
                {
                    string dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "hulai",
                        "engine-" + src.Length.ToString("x"));
                    string dest = Path.Combine(dir, fileName);
                    if (File.Exists(dest))
                    {
                        FileInfo fi = new FileInfo(dest);
                        if (fi.Length == src.Length) return dest;
                    }
                    Directory.CreateDirectory(dir);
                    string tmp = dest + ".tmp" + Environment.TickCount.ToString();
                    using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                    {
                        byte[] buf = new byte[81920];
                        int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0) fs.Write(buf, 0, n);
                    }
                    if (File.Exists(dest)) File.Delete(dest);
                    File.Move(tmp, dest);
                    return dest;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string ExtractEmbeddedEngine()
        {
            if (HasResource(EmbeddedEngineName))
            {
                // Pikafish 传统版：NNUE 权重在它自己的 exe 里，解出来一个文件就能跑
                return ExtractResource(EmbeddedEngineName, EmbeddedEngineName);
            }
            if (!HasResource("Duffish3_bmi2.exe")) return null;
            string exe = ExtractResource("Duffish3_bmi2.exe", "Duffish3_bmi2.exe");
            if (exe == null) return null;
            // 分离版引擎的权重必须和 exe 同目录（引擎自己按相对路径找）
            ExtractResource("xiangqi-agg20260512.nnue", "xiangqi-agg20260512.nnue");
            return exe;
        }

        // ---------------- 父进程（谁在调用我们） ----------------
        private const uint TH32CS_SNAPPROCESS = 0x00000002;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

        /// <summary>
        /// 父进程名 + pid。GUI 报「未响应」时，日志里有这一行就能直接知道是哪个棋软在调用，
        /// 不必再猜。
        /// </summary>
        public static string ParentProcess()
        {
            try
            {
                int me = Process.GetCurrentProcess().Id;
                IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
                if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return "(未知)";
                try
                {
                    PROCESSENTRY32W pe = new PROCESSENTRY32W();
                    pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                    if (!Process32FirstW(snap, ref pe)) return "(未知)";
                    uint parent = 0;
                    do
                    {
                        if ((int)pe.th32ProcessID == me)
                        {
                            parent = pe.th32ParentProcessID;
                            break;
                        }
                    }
                    while (Process32NextW(snap, ref pe));
                    if (parent == 0) return "(无)";

                    pe = new PROCESSENTRY32W();
                    pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                    if (!Process32FirstW(snap, ref pe)) return "pid=" + parent;
                    do
                    {
                        if (pe.th32ProcessID == parent)
                        {
                            return pe.szExeFile + " (pid " + parent + ")";
                        }
                    }
                    while (Process32NextW(snap, ref pe));
                    return "pid=" + parent;
                }
                finally
                {
                    CloseHandle(snap);
                }
            }
            catch (Exception e)
            {
                return "(读取失败 " + e.GetType().Name + ")";
            }
        }

        // ---------------- Job Object ----------------
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x2000;
        private const uint ProcessSetQuota = 0x0100;
        private const uint ProcessTerminate = 0x0001;

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimitInformation
        {
            public BasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObjectW(IntPtr attrs, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint len);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        private static IntPtr jobHandle = IntPtr.Zero;
        private static bool jobFailed;

        private static IntPtr EnsureJob()
        {
            if (jobHandle != IntPtr.Zero) return jobHandle;
            if (jobFailed) return IntPtr.Zero;
            try
            {
                IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
                if (job == IntPtr.Zero) throw new InvalidOperationException("CreateJobObject failed");

                ExtendedLimitInformation info = new ExtendedLimitInformation();
                info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
                int size = Marshal.SizeOf(typeof(ExtendedLimitInformation));
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr((object)info, buf, false);
                    if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, buf, (uint)size))
                    {
                        throw new InvalidOperationException("SetInformationJobObject failed");
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
                jobHandle = job;
            }
            catch (Exception)
            {
                jobFailed = true;
                jobHandle = IntPtr.Zero;
            }
            return jobHandle;
        }

        /// <summary>把子进程挂进带 KILL_ON_JOB_CLOSE 的 Job，父进程一死就连带清理。</summary>
        public static bool AttachToJob(Process p)
        {
            IntPtr job = EnsureJob();
            if (job == IntPtr.Zero || p == null) return false;
            try
            {
                IntPtr h = OpenProcess(ProcessSetQuota | ProcessTerminate, false, p.Id);
                if (h == IntPtr.Zero) return false;
                try
                {
                    return AssignProcessToJobObject(job, h);
                }
                finally
                {
                    CloseHandle(h);
                }
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
