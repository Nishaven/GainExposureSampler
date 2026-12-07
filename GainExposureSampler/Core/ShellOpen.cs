// ============================================================
// 文件：ShellOpen.cs
// 模块：Core
// 说明：用系统资源管理器打开文件夹的多级兜底实现。
//       背景：本工具常以管理员（提权）运行，部分环境（安全软件按
//       发起进程拦截、explorer 拒绝提权令牌等）会让单一打开方式
//       失败甚至弹系统错误框。这里按成本从低到高依次尝试，每一级
//       都做结果可验证的探测（进程退出码/异常），全部写日志。
// ============================================================
using GainExposureSampler.Logging;
using System;
using System.Diagnostics;

namespace GainExposureSampler.Core
{
    /// <summary>
    /// 文件夹打开助手：ShellExecute → cmd start → runas 低信任级，三级依次兜底。
    /// 故意不用 Shell.Application COM（其内部 ShellExecuteEx 失败时会弹系统错误框
    /// 且吞掉异常返回“成功”，产生假成功）；也把 explorer.exe 直接子进程启动放在
    /// 最后（提权环境下 explorer 可能弹 0xc0000142 初始化失败）。
    /// </summary>
    public static class ShellOpen
    {
        /// <summary>
        /// 打开文件夹。成功返回 true 并给出经由的方式；失败返回 false 并给出末次错误。
        /// </summary>
        public static bool OpenFolder(string dir, out string via, out string lastError)
        {
            via = null;
            lastError = null;
            Exception last = null;

            // 1) ShellExecute 直接打开目录：普通环境下的标准方式，失败即抛异常（无系统弹窗）。
            try
            {
                Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
                via = "ShellExecute";
                Log.Info("已打开目录（方式1 ShellExecute）：" + dir);
                return true;
            }
            catch (Exception ex)
            {
                last = ex;
                lastError = "ShellExecute：" + ex.GetType().Name + "：" + ex.Message;
                Log.Warn("方式1 ShellExecute 打开目录失败：" + lastError);
            }

            // 2) cmd /c start：ShellExecute 由 cmd 子进程执行。成败用退出码验证——
            //    start 打不开时会向隐藏控制台打印错误并返回非 0，不会弹窗挂死；
            //    15 秒超时强杀，避免隐藏模态框阻塞界面线程。
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c start \"\" \"" + dir + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    if (!p.WaitForExit(15000))
                    {
                        try { p.Kill(); } catch { }
                        throw new TimeoutException("cmd start 超时 15 秒未返回（疑似隐藏模态框，已强杀）");
                    }
                    if (p.ExitCode != 0)
                        throw new InvalidOperationException("cmd start 退出码 " + p.ExitCode + "（start 内部 ShellExecute 失败）");
                }
                via = "cmd start";
                Log.Info("已打开目录（方式2 cmd start）：" + dir);
                return true;
            }
            catch (Exception ex)
            {
                last = ex;
                lastError = "cmd start：" + ex.GetType().Name + "：" + ex.Message;
                Log.Warn("方式2 cmd start 打开目录失败：" + lastError);
            }

            // 3) runas /trustlevel:0x20000：以受限（非提权）信任级启动 explorer，
            //    同时更换发起父进程为 runas.exe，规避“提权令牌 + 按发起进程拦截”两种封锁。
            //    runas 为控制台工具：失败打印文本并返回非 0，同样用退出码验证。
            try
            {
                using (Process p = Process.Start(new ProcessStartInfo
                {
                    FileName = "runas.exe",
                    Arguments = "/trustlevel:0x20000 \"explorer.exe \\\"" + dir + "\\\"\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    if (!p.WaitForExit(15000))
                    {
                        try { p.Kill(); } catch { }
                        throw new TimeoutException("runas 超时 15 秒未返回，已强杀");
                    }
                    if (p.ExitCode != 0)
                        throw new InvalidOperationException("runas 退出码 " + p.ExitCode + "（受限令牌创建失败）");
                }
                via = "runas 0x20000";
                Log.Info("已打开目录（方式3 runas 低信任级）：" + dir);
                return true;
            }
            catch (Exception ex)
            {
                last = ex;
                lastError = "runas：" + ex.GetType().Name + "：" + ex.Message;
                Log.Warn("方式3 runas 打开目录失败：" + lastError);
            }

            // 4) explorer.exe 直接子进程（最后手段）：普通环境可用；提权环境下
            //    explorer 可能弹 0xc0000142 后自毁——放在最后，仅当前面全部失败时尝试。
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "\"" + dir + "\"",
                    UseShellExecute = true
                });
                via = "explorer.exe";
                Log.Info("已打开目录（方式4 explorer.exe 子进程）：" + dir);
                return true;
            }
            catch (Exception ex)
            {
                last = ex;
                lastError = "explorer.exe：" + ex.GetType().Name + "：" + ex.Message;
                Log.Warn("方式4 explorer.exe 启动失败：" + lastError);
            }

            lastError = (last != null ? last.GetType().Name + "：" + last.Message : "未知错误");
            Log.Error("打开目录四级方式全部失败：" + dir);
            return false;
        }
    }
}
