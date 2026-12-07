// ============================================================
// 文件：Program.cs
// 模块：程序入口
// 说明：应用入口：单实例互斥 → 路径与日志初始化 → 解析命令行。
//       无参数时启动主窗体（界面模式）；带 --selftest / --capture 时
//       以控制台自检或无界面批量采样模式运行，便于脚本化与调试。
// ============================================================
using GainExposureSampler.Core;
using GainExposureSampler.Logging;
using GainExposureSampler.UI;
using System;
using System.Threading;
using System.Windows.Forms;

namespace GainExposureSampler
{
    /// <summary>应用程序入口类</summary>
    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // 命令行模式（控制台/脚本调用）优先，不进入界面
            if (args != null && args.Length > 0)
            {
                int code = CommandLine.Run(args);
                Environment.Exit(code);
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // 单实例互斥：避免两个实例同时占用同一台相机
            Mutex mutex = new Mutex(true, "GainExposureSampler");
            if (!mutex.WaitOne(0, false))
            {
                MessageBox.Show("采样工具已在运行中，请勿重复开启，以免相机被占用。",
                    "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            AppPaths.EnsureDirectories();
            Log.RegisterLog();
            Log.Info(string.Format("采样工具启动，运行资料目录：{0}（来源：{1}）",
                AppPaths.Info.DataRoot, AppPaths.Info.DataRootSource));
            // 记录本次运行是否提权：写入磁盘根目录（如 D:\存图）需要管理员权限。
            // 若此处显示「普通权限」，说明 exe 未以管理员身份运行，可能被安全软件拦截存图。
            Log.Info("运行权限：" + PrivilegeText());

            Application.Run(new MainForm());
        }

        /// <summary>返回当前进程是否已提权（管理员）的可读文本，用于启动日志自查。</summary>
        static string PrivilegeText()
        {
            try
            {
                using (var wi = System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    var principal = new System.Security.Principal.WindowsPrincipal(wi);
                    bool admin = principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                    return admin ? "管理员（已提权，可写磁盘根目录）" : "普通权限（未提权，写磁盘根目录可能被安全软件拦截，请右键以管理员身份运行）";
                }
            }
            catch (Exception ex) { return "未知（" + ex.GetType().Name + "）"; }
        }
    }
}
