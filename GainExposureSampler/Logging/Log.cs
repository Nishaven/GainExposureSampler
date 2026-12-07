// ============================================================
// 文件：Log.cs
// 模块：Log（日志门面）
// 说明：对 log4net 的静态门面封装：等级日志（Debug~Fatal）、UI 表格输出注册、
//       日志清理与运行时等级调整；日志文件写入“运行资料\Log”目录，
//       同时通过 UiAppender 把日志推送到界面日志表格（事件订阅方式）。
// ============================================================
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Layout;
using log4net.Repository.Hierarchy;
using GainExposureSampler.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace GainExposureSampler.Logging
{
    /// <summary>
    /// 日志静态门面：全局各模块统一通过 Log.Info / Log.Error 等方法写日志，
    /// 输出同时落盘（log4net RollingFileAppender）与推送界面（UiAppender）。
    /// </summary>
    public static class Log
    {
        /// <summary>程序正在加载：该阶段的 Warn/Error/Fatal 额外收集，启动完成后弹窗提示</summary>
        public static bool s_IsStarting = false;
        /// <summary>加载期收集的错误信息</summary>
        public static List<string> s_ErrMsg = new List<string>();

        private static readonly ILog log4Net = LogManager.GetLogger("logLogger");
        private static readonly ILog LogModify = LogManager.GetLogger("modifyLogger");

        /// <summary>界面日志条目：时间文本 + 等级 + 内容</summary>
        public class UiLogEntry
        {
            public string Time;
            public string Level;
            public string Message;
        }

        /// <summary>界面日志推送事件（由日志页订阅，把日志写入表格）</summary>
        public static event Action<UiLogEntry> UiLogPublished;

        /// <summary>供 UiAppender 回调，把一条日志转发给界面订阅者</summary>
        internal static void PublishUi(UiLogEntry entry)
        {
            Action<UiLogEntry> handler = UiLogPublished;
            if (handler != null) handler(entry);
        }

        /// <summary>
        /// 注册日志系统：把日志目录写入 log4net 全局属性后加载 exe 目录下 log4net.config，
        /// 并进入“程序加载中”状态。
        /// </summary>
        public static void RegisterLog()
        {
            s_IsStarting = true;
            // 日志文件路径由运行期路径解析器提供（支持脱离源码目录部署）
            string logDir = AppPaths.Info.LogDirectory;
            log4net.GlobalContext.Properties["LogPath"] = logDir;
            log4net.GlobalContext.Properties["ModifyLogPath"] = Path.Combine(logDir, "modify");
            try
            {
                if (!Directory.Exists(logDir)) Directory.CreateDirectory(logDir);
                string modifyDir = Path.Combine(logDir, "modify");
                if (!Directory.Exists(modifyDir)) Directory.CreateDirectory(modifyDir);
            }
            catch { }

            // ① 优先读取 exe 旁的 log4net.config（允许现场改日志配置）
            FileInfo config = new FileInfo(Path.Combine(AppPaths.Info.ExeDirectory, "log4net.config"));
            if (config.Exists)
            {
                log4net.Config.XmlConfigurator.ConfigureAndWatch(config);
                return;
            }

            // ② 单文件 EXE 场景：配置文件可能未随附，先在当前程序集内嵌资源中找
            try
            {
                System.Reflection.Assembly asm = System.Reflection.Assembly.GetExecutingAssembly();
                foreach (string name in asm.GetManifestResourceNames())
                {
                    if (!name.EndsWith("log4net.config", StringComparison.OrdinalIgnoreCase)) continue;
                    using (Stream s = asm.GetManifestResourceStream(name))
                    {
                        if (s != null)
                        {
                            log4net.Config.XmlConfigurator.Configure(s);
                            return;
                        }
                    }
                }
            }
            catch { }

            // ③ 最后兜底：程序化配置一个按日滚动的文件 Appender，确保日志一定落盘
            ConfigureFallbackFileAppender(logDir);
        }

        /// <summary>
        /// 程序化配置兜底日志（无 log4net.config 时使用）：按日滚动的文件输出，
        /// 保证单文件 EXE 部署也能把日志写进「运行资料\Log」。
        /// </summary>
        static void ConfigureFallbackFileAppender(string logDir)
        {
            try
            {
                log4net.Repository.Hierarchy.Hierarchy hierarchy =
                    (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository();
                hierarchy.Root.RemoveAllAppenders();

                log4net.Appender.RollingFileAppender appender = new log4net.Appender.RollingFileAppender();
                appender.File = Path.Combine(logDir, "app.log");
                appender.AppendToFile = true;
                appender.RollingStyle = log4net.Appender.RollingFileAppender.RollingMode.Composite;
                appender.MaxSizeRollBackups = 10;
                appender.MaximumFileSize = "10MB";
                appender.StaticLogFileName = false;
                appender.DatePattern = "yyyy-MM-dd'.log'";
                appender.Layout = new log4net.Layout.PatternLayout("%d{yyyy-MM-dd HH:mm:ss} --%-5p-- %m%n");
                appender.ActivateOptions();

                hierarchy.Root.AddAppender(appender);
                hierarchy.Root.Level = log4net.Core.Level.Debug;
                hierarchy.Configured = true;

                // 让 logLogger/modifyLogger 都挂到该 appender
                foreach (string loggerName in new[] { "logLogger", "modifyLogger" })
                {
                    log4net.Repository.Hierarchy.Logger logger =
                        (log4net.Repository.Hierarchy.Logger)log4net.LogManager.GetLogger(loggerName);
                    logger.Level = log4net.Core.Level.Debug;
                    if (logger.Parent == null || logger.Parent.Name != hierarchy.Root.Name)
                        logger.AddAppender(appender);
                }
            }
            catch
            {
                log4net.Config.BasicConfigurator.Configure();
            }
        }

        /// <summary>输出 Debug 等级日志</summary>
        public static void Debug(string str)
        {
            log4Net.Debug(str);
        }

        /// <summary>输出 Info 等级日志</summary>
        public static void Info(string str)
        {
            log4Net.Info(str);
        }

        /// <summary>输出 Warn 等级日志（加载期额外收集用于弹窗提示）</summary>
        public static void Warn(string str)
        {
            if (s_IsStarting && !s_ErrMsg.Contains(str)) s_ErrMsg.Add(str);
            log4Net.Warn(str);
        }

        /// <summary>输出 Error 等级日志（加载期额外收集用于弹窗提示）</summary>
        public static void Error(string str)
        {
            if (s_IsStarting && !s_ErrMsg.Contains(str)) s_ErrMsg.Add(str);
            log4Net.Error(str);
        }

        /// <summary>输出 Fatal 等级日志（加载期额外收集用于弹窗提示）</summary>
        public static void Fatal(string str)
        {
            if (s_IsStarting && !s_ErrMsg.Contains(str)) s_ErrMsg.Add(str);
            log4Net.Fatal(str);
        }

        /// <summary>记录参数修改日志（单独文件，便于追溯谁在什么时候改了什么）</summary>
        public static void ModullParamModify(string str)
        {
            LogModify.Info(str);
        }

        /// <summary>按等级分发输出日志</summary>
        public static void Print(LogLevel level, string str)
        {
            switch (level)
            {
                case LogLevel.Debug: Log.Debug(str); break;
                case LogLevel.Info: Log.Info(str); break;
                case LogLevel.Warn: Log.Warn(str); break;
                case LogLevel.Error: Log.Error(str); break;
                case LogLevel.Fatal: Log.Fatal(str); break;
                default: Log.Debug(str); break;
            }
        }

        /// <summary>
        /// 注册界面日志输出：给 logLogger 挂一个 UiAppender，
        /// 之后所有等级日志在落盘的同时推送到界面表格。
        /// </summary>
        public static void InitializeUiLog()
        {
            Logger logger = log4Net.Logger as Logger;
            if (logger == null) return;
            if (logger.Appenders != null)
            {
                foreach (IAppender exist in logger.Appenders)
                {
                    if (exist is UiAppender) return;
                }
            }
            UiAppender appender = new UiAppender();
            appender.Name = "UiLog";
            logger.AddAppender(appender);
        }

        /// <summary>异步清理过期日志文件（删除最后写入时间早于指定天数的日志）</summary>
        public static void DeleteLog(int dayNum)
        {
            Task.Run(() =>
            {
                try
                {
                    DirectoryInfo dir = new DirectoryInfo(AppPaths.Info.LogDirectory);
                    if (!dir.Exists) return;
                    foreach (FileInfo file in dir.GetFiles("*", SearchOption.AllDirectories))
                    {
                        if ((DateTime.Now - file.LastWriteTime).Days > dayNum)
                        {
                            try { File.Delete(file.FullName); } catch { }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Error(ex.ToString());
                }
            });
        }

        /// <summary>更新日志等级</summary>
        public static void UpdateLogLevel(string str)
        {
            try
            {
                LogLevel parsed = (LogLevel)Enum.Parse(typeof(LogLevel), str);
                Level level = Level.Info;
                switch (parsed)
                {
                    case LogLevel.Debug: level = Level.Debug; break;
                    case LogLevel.Info: level = Level.Info; break;
                    case LogLevel.Warn: level = Level.Warn; break;
                    case LogLevel.Error: level = Level.Error; break;
                    case LogLevel.Fatal: level = Level.Fatal; break;
                }
                Logger logger = log4Net.Logger as Logger;
                if (logger != null) logger.Level = level;
            }
            catch (Exception ex)
            {
                Log.Error(ex.ToString());
            }
        }
    }
}
