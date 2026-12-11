// ============================================================
// 文件：VidiRuntime.cs
// 模块：Core/Vidi（ViDi 运行库定位与按需加载）
// 说明：本文件【不引用任何 ViDi 类型】。职责：
//       ① 探测 VisionPro Deep Learning 的托管程序集目录（ViDi.NET.*.dll 所在处）；
//       ② Prepare()：把运行库原生目录（..\bin，含 CUDA 11.0 / cuDNN 8.0）前置到本进程 PATH，
//          并注册 AssemblyResolve 按需加载 ViDi 程序集。
//       设计要点（均为 2026-12-07 实测结论）：
//       - ViDi 程序集不随 exe 拷贝、也不内嵌：主程序启动完全不触碰 ViDi，未安装 ViDi 的
//         机器采样功能照常，仅在打开识别窗口时才按需解析。
//       - 任何引用 ViDi 类型的代码必须在本类 Prepare() 之后才被 JIT 编译，
//         因此 ViDi 类型只允许出现在 VidiRecognizer.cs 内部。
//       - PATH 前置是必须的：开发机系统 PATH 里 CUDA 12.1 工具包排在最前，其同名
//         cuDNN 8.9 会遮蔽 ViDi 自带的 cuDNN 8.0，导致推理报
//         “Failed to create texture object: invalid argument”（参考工程在本机自 2025-07 起即如此）。
// ============================================================
using GainExposureSampler.Logging;
using System;
using System.IO;
using System.Reflection;

namespace GainExposureSampler.Core.Vidi
{
    /// <summary>ViDi 运行库定位与按需加载（无 ViDi 类型依赖）</summary>
    public static class VidiRuntime
    {
        const string ManagedAssemblyName = "ViDi.NET.Local.dll";
        const string ProductFolderName = "VisionPro Deep Learning";
        const string StudioFolderName = "Cognex Deep Learning Studio";

        static readonly object s_Lock = new object();
        static string s_ManagedDir;      // 托管程序集目录
        static string s_NativeBinDir;    // 原生运行库目录（..\bin）
        static bool s_ResolveRegistered;
        static bool s_PathPrepended;

        /// <summary>当前生效的托管程序集目录（Prepare 后有效；未准备时为探测结果）</summary>
        public static string ManagedDirectory { get { lock (s_Lock) return s_ManagedDir ?? FindManagedDirectory(null); } }

        /// <summary>原生运行库目录（CUDA / cuDNN / vidi_*.dll）</summary>
        public static string NativeBinDirectory { get { lock (s_Lock) return s_NativeBinDir; } }

        /// <summary>本进程是否为 64 位（ViDi 运行库仅有 x64 版本）</summary>
        public static bool Is64BitProcess { get { return Environment.Is64BitProcess; } }

        /// <summary>
        /// 进程初始化前置检查：返回 false 时给出可直接展示给用户的原因。
        /// </summary>
        public static bool CheckAvailable(VidiSettings settings, out string error)
        {
            error = string.Empty;
            if (!Environment.Is64BitProcess)
            {
                error = "ViDi 运行库只有 64 位版本，当前进程为 32 位。请用 x64 / AnyCPU(64 位) 方式编译运行。";
                return false;
            }
            string dir = FindManagedDirectory(settings == null ? null : settings.RuntimeDirectory);
            if (dir == null)
            {
                error = "未找到 Cognex VisionPro Deep Learning 运行库（ViDi.NET.Local.dll）。\r\n" +
                        "请确认已安装 VisionPro Deep Learning 2.x；若安装在非默认位置，\r\n" +
                        "请在「运行资料\\Configurations\\VidiSettings.json」的 RuntimeDirectory 中填写其\r\n" +
                        "'" + StudioFolderName + "' 目录后重试。";
                return false;
            }
            return true;
        }

        /// <summary>
        /// 准备 ViDi 运行环境（幂等）：定位程序集目录 → 原生库目录前置到 PATH → 注册按需解析。
        /// 必须在任何引用 ViDi 类型的代码被执行之前调用。
        /// </summary>
        public static bool Prepare(VidiSettings settings, out string error)
        {
            lock (s_Lock)
            {
                string dir = FindManagedDirectory(settings == null ? null : settings.RuntimeDirectory);
                if (dir == null) { error = "未找到 ViDi 运行库，请确认已安装 Cognex VisionPro Deep Learning。"; return false; }
                s_ManagedDir = dir;

                if (!s_PathPrepended)
                {
                    try
                    {
                        string bin = Path.GetFullPath(Path.Combine(dir, "..", "bin"));
                        if (HasVidiNative(bin))
                        {
                            string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                            s_NativeBinDir = bin;
                            if (!path.StartsWith(bin + ";", StringComparison.OrdinalIgnoreCase))
                                Environment.SetEnvironmentVariable("PATH", bin + ";" + path);
                            Log.Info("ViDi 运行库目录已前置到 PATH：" + bin);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("ViDi 原生库目录前置失败（继续尝试加载）：" + ex.Message);
                    }
                    s_PathPrepended = true;
                }

                if (!s_ResolveRegistered)
                {
                    AppDomain.CurrentDomain.AssemblyResolve += ResolveVidiAssembly;
                    s_ResolveRegistered = true;
                }
                error = string.Empty;
                return true;
            }
        }

        /// <summary>运行环境简述（写入汇总表）</summary>
        public static string Describe()
        {
            string dir = s_ManagedDir ?? FindManagedDirectory(null);
            return dir == null ? "未找到 ViDi 运行库" : "ViDi 运行库：" + dir + (s_NativeBinDir != null ? "（原生库：" + s_NativeBinDir + "）" : string.Empty);
        }

        /// <summary>
        /// 探测托管程序集目录。顺序：设置覆盖 → exe 目录 → exe\ViDi → 默认安装根下各版本（取最高版本）。
        /// </summary>
        static string FindManagedDirectory(string overrideDir)
        {
            if (!string.IsNullOrEmpty(overrideDir))
            {
                try
                {
                    string full = Path.GetFullPath(overrideDir);
                    if (File.Exists(Path.Combine(full, ManagedAssemblyName))) return full;
                }
                catch { }
            }
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            if (File.Exists(Path.Combine(exeDir, ManagedAssemblyName))) return exeDir;
            string sub = Path.Combine(exeDir, "ViDi");
            if (File.Exists(Path.Combine(sub, ManagedAssemblyName))) return sub;

            // 环境变量显式指定（部署场景）
            string env = Environment.GetEnvironmentVariable("GES_VIDI_DIR");
            if (!string.IsNullOrEmpty(env))
            {
                try { string e = Path.GetFullPath(env); if (File.Exists(Path.Combine(e, ManagedAssemblyName))) return e; } catch { }
            }

            try
            {
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Cognex", ProductFolderName);
                if (!Directory.Exists(root)) return null;
                string best = null; Version bestVer = null;
                foreach (string verDir in Directory.GetDirectories(root))
                {
                    string cand = Path.Combine(verDir, StudioFolderName);
                    if (!File.Exists(Path.Combine(cand, ManagedAssemblyName))) continue;
                    Version v;
                    if (!Version.TryParse(Path.GetFileName(verDir), out v)) v = new Version(0, 0);
                    if (bestVer == null || v > bestVer) { bestVer = v; best = cand; }
                }
                return best;
            }
            catch { return null; }
        }

        static bool HasVidiNative(string bin)
        {
            try
            {
                if (!Directory.Exists(bin)) return false;
                foreach (string f in Directory.GetFiles(bin, "vidi_*.dll")) return true;
            }
            catch { }
            return false;
        }

        static Assembly ResolveVidiAssembly(object sender, ResolveEventArgs args)
        {
            string name;
            try { name = new AssemblyName(args.Name).Name; } catch { return null; }
            bool isVidi = name.StartsWith("ViDi", StringComparison.OrdinalIgnoreCase);
            if (!isVidi && !name.Equals("WibuCmNET", StringComparison.OrdinalIgnoreCase)) return null;

            string dir = s_ManagedDir;
            if (dir != null)
            {
                string path = Path.Combine(dir, name + ".dll");
                try
                {
                    if (File.Exists(path))
                    {
                        Log.Debug("按需加载 ViDi 程序集：" + path);
                        return Assembly.LoadFrom(path);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("加载 ViDi 程序集失败 " + path + "：" + ex.Message);
                }
            }
            // 兜底：已在内存中的同名程序集直接复用
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { if (string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase)) return a; }
                catch { }
            }
            return null;
        }
    }
}
