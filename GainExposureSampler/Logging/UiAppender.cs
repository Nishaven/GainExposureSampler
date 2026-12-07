// ============================================================
// 文件：UiAppender.cs
// 模块：Log（界面日志附加器）
// 说明：自定义 log4net AppenderSkeleton：把日志事件转换为界面条目后
//       通过 Log.UiLogPublished 事件广播；实际表格刷新由日志页
//       按 200ms 周期批量完成，避免高频日志阻塞取流线程。
// ============================================================
using log4net.Appender;
using log4net.Core;
using System;

namespace GainExposureSampler.Logging
{
    /// <summary>
    /// 界面日志附加器：不做任何 UI 操作，只把日志转成 UiLogEntry 广播出去，
    /// 由订阅方（日志页面）负责跨线程批量刷新表格。
    /// </summary>
    public class UiAppender : AppenderSkeleton
    {
        protected override void Append(LoggingEvent loggingEvent)
        {
            string message = loggingEvent.RenderedMessage;
            if (loggingEvent.ExceptionObject != null)
                message = message + " " + loggingEvent.ExceptionObject.GetType().Name + ": " + loggingEvent.GetExceptionString();

            Log.PublishUi(new Log.UiLogEntry
            {
                Time = loggingEvent.TimeStamp.ToString("HH:mm:ss.fff"),
                Level = loggingEvent.Level == null ? "INFO" : loggingEvent.Level.DisplayName,
                Message = message
            });
        }

        /// <summary>关闭时释放资源（无自定义资源）</summary>
        protected override void OnClose()
        {
            base.OnClose();
        }
    }
}
