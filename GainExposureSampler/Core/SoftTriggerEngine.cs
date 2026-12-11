// ============================================================
// 文件：SoftTriggerEngine.cs
// 模块：Core（持续软触发引擎）
// 说明：手动点击「启动软触发」后，循环执行「软触发 → 取帧 → 转预览位图」，
//       全程不保存任何图片（仅刷新预览）。曝光/增益目标值可由界面在运行中
//       随时修改，工作线程在下一帧触发前检测到变化即下发给相机并等待稳定，
//       实现「实时根据设定值更新采样参数」。与 SamplerEngine 互斥使用相机。
// ============================================================
using GainExposureSampler.Logging;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;

namespace GainExposureSampler.Core
{
    /// <summary>持续软触发统计快照</summary>
    public class SoftTriggerStats
    {
        /// <summary>已采帧数（未存盘）</summary>
        public long Frames;
        /// <summary>失败次数（取帧/参数下发失败合计）</summary>
        public long Errors;
        /// <summary>平均帧率</summary>
        public double Fps;
        /// <summary>当前已下发生效的曝光（μs）</summary>
        public double AppliedExposure;
        /// <summary>当前已下发生效的增益（dB）</summary>
        public double AppliedGain;
        /// <summary>累计运行时长</summary>
        public TimeSpan Elapsed;
    }

    /// <summary>
    /// 持续软触发引擎：一台已打开相机 = 一个持续软触发会话（不落盘）。
    /// </summary>
    public class SoftTriggerEngine
    {
        readonly CameraDevice m_device;
        readonly Stopwatch m_watch = new Stopwatch();
        CancellationTokenSource m_cts = new CancellationTokenSource();
        int m_running;

        // 目标参数（UI 实时写入，工作线程只读；double 不能用 volatile，统一走 Volatile.Read/Write）
        double m_expTarget = 1000;
        double m_gainTarget;
        volatile int m_intervalMs = 100;
        volatile int m_settleMs = 50;

        // 输出通道（枚举不能 volatile，按 int 存储并统一走 Volatile.Read/Write；运行中可实时切换）
        int m_channelIdx = (int)ImageChannelMode.Color;

        // 已下发生效参数（仅工作线程写入，供统计展示）
        double m_expApplied;
        double m_gainApplied;

        long m_frames, m_errors;

        /// <summary>预览帧事件（后台线程触发；参数为已转换的位图，UI 显示后负责 Dispose）</summary>
        public event Action<Bitmap> FrameReady;

        /// <summary>结束事件（无论正常停止还是异常退出都会触发一次）</summary>
        public event Action Finished;

        /// <summary>是否正在运行</summary>
        public bool IsRunning { get { return Volatile.Read(ref m_running) == 1; } }

        /// <summary>目标曝光（μs）：界面随时可改，下一帧前生效</summary>
        public double ExposureUs { get { return Volatile.Read(ref m_expTarget); } set { Volatile.Write(ref m_expTarget, value); } }

        /// <summary>目标增益（dB）：界面随时可改，下一帧前生效</summary>
        public double GainDb { get { return Volatile.Read(ref m_gainTarget); } set { Volatile.Write(ref m_gainTarget, value); } }

        /// <summary>触发间隔（ms）：两次软触发之间的节流等待，0=最快连拍</summary>
        public int IntervalMs { get { return m_intervalMs; } set { m_intervalMs = Math.Max(0, value); } }

        /// <summary>参数下发后的稳定延时（ms）</summary>
        public int SettleMs { get { return m_settleMs; } set { m_settleMs = Math.Max(0, value); } }

        /// <summary>预览输出通道：彩色相机可实时切换 彩色/灰度/R/G/B；黑白相机固定原样</summary>
        public ImageChannelMode Channel
        {
            get { return (ImageChannelMode)Volatile.Read(ref m_channelIdx); }
            set { Volatile.Write(ref m_channelIdx, (int)value); }
        }

        public SoftTriggerEngine(CameraDevice device)
        {
            m_device = device;
        }

        /// <summary>取统计快照（可在任意线程调用）</summary>
        public SoftTriggerStats Snapshot()
        {
            SoftTriggerStats s = new SoftTriggerStats();
            s.Frames = Volatile.Read(ref m_frames);
            s.Errors = Volatile.Read(ref m_errors);
            s.Elapsed = m_watch.Elapsed;
            s.Fps = s.Elapsed.TotalSeconds > 0.3 ? s.Frames / s.Elapsed.TotalSeconds : 0;
            s.AppliedExposure = Volatile.Read(ref m_expApplied);
            s.AppliedGain = Volatile.Read(ref m_gainApplied);
            return s;
        }

        /// <summary>
        /// 启动持续软触发（后台线程执行循环）。相机需已打开且处于软触发模式。
        /// </summary>
        public bool Start(out string message)
        {
            message = string.Empty;
            if (Interlocked.CompareExchange(ref m_running, 1, 0) != 0)
            {
                message = "持续软触发已在运行中";
                return false;
            }
            if (m_device == null || !m_device.IsOpen)
            {
                message = "相机未打开，请先选择并打开相机";
                Interlocked.Exchange(ref m_running, 0);
                return false;
            }
            if (m_expTarget <= 0)
            {
                message = "曝光值必须大于 0（μs）";
                Interlocked.Exchange(ref m_running, 0);
                return false;
            }
            if (m_gainTarget < 0)
            {
                message = "增益值不能为负（dB）";
                Interlocked.Exchange(ref m_running, 0);
                return false;
            }
            m_watch.Restart();
            m_frames = m_errors = 0;
            m_cts = new CancellationTokenSource();
            CancellationToken token = m_cts.Token;
            Task.Run(() =>
            {
                try { RunLoop(token); }
                finally { Interlocked.Exchange(ref m_running, 0); }
            });
            return true;
        }

        /// <summary>请求停止（当前这帧处理完后退出循环）</summary>
        public void Stop()
        {
            if (IsRunning)
            {
                try { m_cts.Cancel(); } catch { }
            }
        }

        void RunLoop(CancellationToken token)
        {
            Log.Info(string.Format("持续软触发开始：曝光 {0} μs / 增益 {1} dB / 间隔 {2} ms（不存图，参数可实时修改）",
                Num(Volatile.Read(ref m_expTarget)), Num(Volatile.Read(ref m_gainTarget)), m_intervalMs));
            while (!token.IsCancellationRequested)
            {
                double expTarget = Volatile.Read(ref m_expTarget);
                double gainTarget = Volatile.Read(ref m_gainTarget);
                // ① 参数实时更新：目标值与已生效值不一致 → 先下发再拍，确保「所见即所拍」
                if (Math.Abs(expTarget - Volatile.Read(ref m_expApplied)) > 1e-6 ||
                    Math.Abs(gainTarget - Volatile.Read(ref m_gainApplied)) > 1e-6)
                {
                    string applyMsg;
                    if (!m_device.ApplyParameters(expTarget, gainTarget, m_settleMs, out applyMsg))
                    {
                        Interlocked.Increment(ref m_errors);
                        Log.Warn("软触发参数下发失败：" + applyMsg + "，500ms 后重试");
                        SleepInterruptible(500, token);
                        continue;
                    }
                    Volatile.Write(ref m_expApplied, expTarget);
                    Volatile.Write(ref m_gainApplied, gainTarget);
                    Log.Info(string.Format("软触发参数已生效：曝光 {0} μs / 增益 {1} dB", Num(expTarget), Num(gainTarget)));
                }

                // ② 软触发取帧 → 仅转预览位图，不落盘
                GrabResult frame;
                if (!m_device.GrabFrame(true, 3000, out frame))
                {
                    long errs = Interlocked.Increment(ref m_errors);
                    // 取帧失败常见为拔线/占用：前 3 次与之后每 20 次记一条，避免刷屏
                    if (errs <= 3 || errs % 20 == 0)
                        Log.Warn(string.Format("软触发取帧失败（累计第 {0} 次）：{1}", errs, frame.CodeText));
                    m_device.FreeFrame(frame);
                    SleepInterruptible(300, token);
                    continue;
                }

                Interlocked.Increment(ref m_frames);
                Bitmap bmp = null;
                try { bmp = m_device.ToBitmap(frame, Channel); }
                catch (Exception ex) { Log.Warn("软触发预览转换失败：" + ex.Message); }
                m_device.FreeFrame(frame);

                if (bmp != null)
                {
                    Action<Bitmap> h = FrameReady;
                    if (h != null) h(bmp);
                    else bmp.Dispose();
                }

                // ③ 节流间隔
                int iv = m_intervalMs;
                if (iv > 0) SleepInterruptible(iv, token);
            }

            m_watch.Stop();
            Log.Info(string.Format("持续软触发结束：共采帧 {0}，失败 {1}，耗时 {2:0.0} 秒（未保存任何图片）",
                m_frames, m_errors, m_watch.Elapsed.TotalSeconds));
            Action fin = Finished;
            if (fin != null) fin();
        }

        static void SleepInterruptible(int ms, CancellationToken token)
        {
            try
            {
                if (token.WaitHandle.WaitOne(ms)) return;
            }
            catch { Thread.Sleep(ms); }
        }

        static string Num(double v)
        {
            return v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture).Replace('.', '_');
        }
    }
}
