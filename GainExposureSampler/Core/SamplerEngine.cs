// ============================================================
// 文件：SamplerEngine.cs
// 模块：Core（采样引擎）
// 说明：按配置顺序遍历「增益 × 曝光」组合逐张拍照落盘的后台引擎：
//       下发参数 → 稳定延时 → 触发取帧 → 保存图片 → 写清单 CSV → 拍照间隔，
//       支持中途取消、失败重试、磁盘空间保护与进度事件回调。
//       既可被界面异步驱动（Start/Cancel/事件），也可被自检模式同步驱动（RunToEnd）。
// ============================================================
using GainExposureSampler.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GainExposureSampler.Core
{
    /// <summary>采样进度快照</summary>
    public class SampleProgress
    {
        public int Done;
        public int Total;
        public double Percent { get { return Total <= 0 ? 0 : Math.Round(100.0 * Done / Total, 1); } }
        public string CurrentGainText = string.Empty;
        public string CurrentExposureText = string.Empty;
        public int SuccessCount;
        public int FailCount;
        public string Status = "空闲";
        public TimeSpan Elapsed;
        public TimeSpan Eta;
    }

    /// <summary>
    /// 采样引擎：一台已打开相机 + 一份配置 = 一个采样任务
    /// </summary>
    public class SamplerEngine
    {
        readonly CameraDevice m_device;
        readonly SamplerConfig m_config;
        CancellationTokenSource m_cts = new CancellationTokenSource();
        int m_running;

        string m_taskDir = string.Empty;
        StreamWriter m_manifest;
        readonly object m_manifestSync = new object();
        readonly Stopwatch m_watch = new Stopwatch();

        int m_done, m_total, m_ok, m_fail;
        double m_currentGain, m_currentExposure;

        /// <summary>进度更新事件（后台线程触发，UI 侧需自行 Invoke）</summary>
        public event Action<SampleProgress> ProgressChanged;

        /// <summary>任务结束事件（参数：是否被取消）</summary>
        public event Action<bool> Finished;

        /// <summary>是否正在运行</summary>
        public bool IsRunning { get { return Volatile.Read(ref m_running) == 1; } }

        /// <summary>本次任务输出目录</summary>
        public string TaskDirectory { get { return m_taskDir; } }

        public SamplerEngine(CameraDevice device, SamplerConfig config)
        {
            m_device = device;
            m_config = config;
        }

        /// <summary>取一份当前进度快照</summary>
        public SampleProgress Snapshot()
        {
            SampleProgress p = new SampleProgress();
            p.Done = Volatile.Read(ref m_done);
            p.Total = Volatile.Read(ref m_total);
            p.SuccessCount = Volatile.Read(ref m_ok);
            p.FailCount = Volatile.Read(ref m_fail);
            p.CurrentGainText = Num(Volatile.Read(ref m_currentGain));
            p.CurrentExposureText = Num(Volatile.Read(ref m_currentExposure));
            p.Elapsed = m_watch.Elapsed;
            if (p.Done > 0 && m_watch.IsRunning)
            {
                double per = m_watch.Elapsed.TotalSeconds / p.Done;
                p.Eta = TimeSpan.FromSeconds(Math.Max(0, (p.Total - p.Done) * per));
            }
            return p;
        }

        void Publish(string status)
        {
            SampleProgress p = Snapshot();
            p.Status = status;
            Action<SampleProgress> h = ProgressChanged;
            if (h != null) h(p);
        }

        /// <summary>
        /// 启动采样任务（后台线程执行）。
        /// </summary>
        public bool Start(out string message)
        {
            message = string.Empty;
            if (Interlocked.CompareExchange(ref m_running, 1, 0) != 0)
            {
                message = "采样任务已在运行中";
                return false;
            }
            if (m_device == null || !m_device.IsOpen)
            {
                message = "相机未打开，请先选择并打开相机";
                Interlocked.Exchange(ref m_running, 0);
                return false;
            }
            if (!m_config.Validate(out message))
            {
                Interlocked.Exchange(ref m_running, 0);
                return false;
            }
            // 启动前预检：真实探测保存路径是否可写，不可写就直接拦下并给出原因，
            // 避免拍了一半才失败或数据被写到别处找不到。
            if (!Preflight(out message))
            {
                Interlocked.Exchange(ref m_running, 0);
                return false;
            }
            // 关键修复：输出目录在「同步启动阶段」就准备好并锁定到 m_taskDir。
            // 旧版把目录准备放在后台 RunCore 里，且失败时静默回退到「运行资料\采样图片」，
            // 导致用户填写的路径失效、图片被写到别处却无任何提示——这正是「实际存图路径
            // 不是填写路径」的根因。现在失败即明确返回错误，绝不私自换目录。
            if (!PrepareDirectories(out message))
            {
                Interlocked.Exchange(ref m_running, 0);
                return false;
            }
            m_cts = new CancellationTokenSource();
            CancellationToken token = m_cts.Token;
            Task.Run(() =>
            {
                try { RunCore(token); }
                finally { Interlocked.Exchange(ref m_running, 0); }
            });
            return true;
        }

        /// <summary>请求取消当前任务（当前这张拍完后停止）</summary>
        public void Cancel()
        {
            if (IsRunning)
            {
                try { m_cts.Cancel(); } catch { }
            }
        }

        /// <summary>
        /// 启动前预检：探测保存路径可写性与磁盘空间。
        /// 关键设计：可写性探测【只警告、不拦截】。原因——探测本身要调用 Directory.CreateDirectory，
        /// 这正是火绒/管家等安全软件最敏感的行为；若探测被拦就直接拦死任务，用户会看到
        /// 「保存路径不可用」却不知图片其实可能存得进去。真正的成败交给后续的 TryPrepareDir
        /// 与 SaveFrameRobust（二者内含目录创建与换名兜底），失败时给出精确原因。
        /// 只有明确不合法的相对路径/空路径才硬拦（这类改代码也没用）。
        /// </summary>
        bool Preflight(out string message)
        {
            message = string.Empty;
            string err;
            if (!PathAccess.ProbeWritable(m_config.SavePath, out err))
            {
                // 空路径、相对路径属于配置错误，必须拦下
                if (string.IsNullOrWhiteSpace(m_config.SavePath) || !Path.IsPathRooted(m_config.SavePath))
                {
                    message = "保存路径不可用：" + err + "\r\n路径：" + m_config.SavePath +
                        "\r\n存图路径已固定为程序目录下的 运行资料\\采样图片，请勿手工改动配置文件。";
                    Log.Error(message);
                    return false;
                }
                // 绝对路径但探测失败：多为安全软件拦截预检建目录，放行让实际存图去验证
                Log.Warn("保存路径预检提示（不拦截，继续尝试实际存图）：" + err + "；路径：" + m_config.SavePath +
                         "。若后续存图失败，请把程序目录加入火绒、腾讯管家白名单。");
            }
            if (m_config.MinFreeDiskMB > 0)
            {
                long free = PathAccess.FreeBytesOf(m_config.SavePath);
                if (free >= 0 && free < (long)m_config.MinFreeDiskMB * 1024 * 1024)
                {
                    message = string.Format("保存路径所在磁盘剩余 {0:0.0} GB，低于设定下限 {1} MB，请先清理磁盘或调低「磁盘下限」。",
                        free / 1024.0 / 1024.0 / 1024.0, m_config.MinFreeDiskMB);
                    Log.Error(message);
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// 同步执行整个采样流程（自检模式用），返回成功张数。
        /// </summary>
        public int RunToEnd(CancellationToken token)
        {
            if (Interlocked.CompareExchange(ref m_running, 1, 0) != 0)
            {
                Log.Error("采样任务已在运行中");
                return 0;
            }
            string msg;
            if (!m_config.Validate(out msg))
            {
                Log.Error("配置校验失败：" + msg);
                Interlocked.Exchange(ref m_running, 0);
                return 0;
            }
            if (!Preflight(out msg))
            {
                Console.WriteLine("[失败] " + msg.Replace("\r\n", " "));
                Interlocked.Exchange(ref m_running, 0);
                return 0;
            }
            // 与界面模式一致：同步准备好输出目录，失败即明确报错，不静默回退到别处。
            if (!PrepareDirectories(out msg))
            {
                Console.WriteLine("[失败] " + msg.Replace("\r\n", " "));
                Interlocked.Exchange(ref m_running, 0);
                return 0;
            }
            try { return RunCore(token); }
            finally { Interlocked.Exchange(ref m_running, 0); }
        }

        enum ShotResult { Ok, Failed, Cancelled }

        int RunCore(CancellationToken token)
        {
            m_watch.Restart();
            m_done = m_total = m_ok = m_fail = 0;
            try
            {
                // 输出目录已在 Start()/RunToEnd() 的同步阶段由 PrepareDirectories 准备并锁定，
                // 此处不再重复创建，更不允许失败时切换到其他目录。
                List<double> gains = m_config.GainValues();
                List<double> exposures = m_config.ExposureValues();
                int per = Math.Max(1, m_config.CaptureCountPerCombo);
                m_total = gains.Count * exposures.Count * per;

                Log.Info(string.Format("采样任务开始：增益 {0} 档({1}~{2}) × 曝光 {3} 档({4}~{5} μs) × 每组 {6} 张 = {7} 张；顺序={8}；触发={9}；输出={10}",
                    gains.Count, Num(gains.Count > 0 ? gains[0] : 0), Num(gains.Count > 0 ? gains[gains.Count - 1] : 0),
                    exposures.Count, Num(exposures.Count > 0 ? exposures[0] : 0), Num(exposures.Count > 0 ? exposures[exposures.Count - 1] : 0),
                    per, m_total, m_config.GainFirstOrder ? "增益外层" : "曝光外层", m_config.TriggerMode, m_taskDir));
                Publish("运行中");

                bool cancelled = false;
                if (m_config.GainFirstOrder)
                {
                    foreach (double g in gains)
                    {
                        foreach (double e in exposures)
                        {
                            if (CaptureCombo(g, e, per, token) == ShotResult.Cancelled) { cancelled = true; goto end; }
                        }
                    }
                }
                else
                {
                    foreach (double e in exposures)
                    {
                        foreach (double g in gains)
                        {
                            if (CaptureCombo(g, e, per, token) == ShotResult.Cancelled) { cancelled = true; goto end; }
                        }
                    }
                }
            end:
                string status = cancelled ? "已取消" : (m_fail == 0 ? "已完成" : "已完成(有失败)");
                Publish(status);
                Log.Info(string.Format("采样任务{0}：成功 {1} 张，失败 {2} 张，耗时 {3:0.0} 秒，输出目录 {4}",
                    cancelled ? "已取消" : "结束", m_ok, m_fail, m_watch.Elapsed.TotalSeconds, m_taskDir));
                Action<bool> fin = Finished;
                if (fin != null) fin(cancelled);
                return m_ok;
            }
            catch (Exception ex)
            {
                Log.Error("采样任务异常：" + ex);
                Publish("异常终止");
                Action<bool> fin = Finished;
                if (fin != null) fin(true);
                return 0;
            }
            finally
            {
                CloseManifest();
                m_watch.Stop();
            }
        }

        ShotResult CaptureCombo(double gain, double exposure, int count, CancellationToken token)
        {
            Volatile.Write(ref m_currentGain, gain);
            Volatile.Write(ref m_currentExposure, exposure);

            string pmsg;
            if (!m_device.ApplyParameters(exposure, gain, m_config.ParameterSettleMs, out pmsg))
            {
                Log.Warn(string.Format("参数下发失败（增益 {0} dB / 曝光 {1} μs）：{2}，跳过该组合", Num(gain), Num(exposure), pmsg));
                for (int i = 0; i < count; i++)
                {
                    Interlocked.Increment(ref m_done);
                    Interlocked.Increment(ref m_fail);
                    WriteRow(gain, exposure, string.Empty, 0, 0, string.Empty, "跳过", pmsg);
                }
                Publish("运行中");
                return token.IsCancellationRequested ? ShotResult.Cancelled : ShotResult.Failed;
            }

            for (int i = 0; i < count; i++)
            {
                if (token.IsCancellationRequested) return ShotResult.Cancelled;

                bool softTrigger = string.Equals(m_config.TriggerMode, "Software", StringComparison.OrdinalIgnoreCase);
                GrabResult frame;
                bool grabbed = m_device.GrabFrame(softTrigger, m_config.GrabTimeoutMs, out frame);

                // 软触发超时重试：等待正在曝光的帧流出（不重复触发，避免重复计帧）
                if (!grabbed && softTrigger)
                {
                    GrabResult again;
                    bool gotAgain = m_device.GrabFrame(false, Math.Max(500, m_config.GrabTimeoutMs / 2), out again);
                    if (gotAgain)
                    {
                        m_device.FreeFrame(frame);
                        frame = again;
                        grabbed = true;
                    }
                    else m_device.FreeFrame(again);
                }

                Interlocked.Increment(ref m_done);
                if (!grabbed)
                {
                    Interlocked.Increment(ref m_fail);
                    Log.Warn(string.Format("取图失败（增益 {0} dB / 曝光 {1} μs）：{2}", Num(gain), Num(exposure), frame.CodeText));
                    WriteRow(gain, exposure, string.Empty, frame.ElapsedMs, 0, string.Empty, "失败", frame.CodeText);
                    m_device.FreeFrame(frame);
                    Publish("运行中");
                    continue;
                }

                string fileName = BuildFileName(gain, exposure, frame);
                // 2026-12-10：图像通道选择——非「彩色原样」时文件名追加通道后缀（_Gray/_R/_G/_B）
                ImageChannelMode channel = ImageChannelModeText.FromIndex(m_config.ImageChannelIndex);
                fileName = AddChannelSuffix(fileName, channel);
                string channelNote = channel == ImageChannelMode.Color ? string.Empty : ImageChannelModeText.Note(channel);
                // 2026-12-07 起存图路径固定为受信任目录（运行资料\采样图片\任务子目录），
                // 直接落盘，不再走「先写中转再移动」——自定义路径功能已删除，
                // 也就不存在安全软件拦截目标目录导致移动失败的问题。
                string targetPath = Path.Combine(m_taskDir, fileName);
                // 统一走稳健存图：内部完成「挑可用名 → SDK 存图 → 失败换名 GDI 兜底」，
                // 彻底避开 SDK 失败残留文件被 GDI 覆盖时触发的「GDI+ 一般性错误」。
                string saveMsg;
                string savedPath;
                bool saved = m_device.SaveFrameRobust(frame, targetPath, m_config.ImageFormat, m_config.JpegQuality,
                                                      channel, out savedPath, out saveMsg);
                if (saved)
                {
                    targetPath = savedPath;
                    fileName = Path.GetFileName(targetPath);
                }

                long bytes = 0;
                if (saved) { try { bytes = new FileInfo(targetPath).Length; } catch { } }
                long grabMs = frame.ElapsedMs;
                string pixel = frame.PixelFormat;
                m_device.FreeFrame(frame);

                if (saved)
                {
                    Interlocked.Increment(ref m_ok);
                    WriteRow(gain, exposure, fileName, grabMs, bytes, pixel, "成功", channelNote);
                    Log.Info(string.Format("[{0}/{1}] 增益 {2} dB / 曝光 {3} μs → {4}（{5:0.#} KB，取图 {6} ms）",
                        m_done, m_total, Num(GainActual(gain)), Num(ExposureActual(exposure)), fileName,
                        bytes / 1024.0, grabMs));
                }
                else
                {
                    Interlocked.Increment(ref m_fail);
                    WriteRow(gain, exposure, fileName, grabMs, 0, pixel, "失败", ChannelFailNote(saveMsg, channelNote));
                    Log.Warn(string.Format("[{0}/{1}] 存图失败：{2}", m_done, m_total, saveMsg));
                }

                Publish("运行中");

                if (CheckDiskStopped()) return ShotResult.Cancelled;

                if (m_config.CaptureIntervalMs > 0 && !token.IsCancellationRequested)
                    SleepInterruptible(m_config.CaptureIntervalMs, token);
                if (token.IsCancellationRequested) return ShotResult.Cancelled;
            }
            return ShotResult.Ok;
        }

        static void SleepInterruptible(int ms, CancellationToken token)
        {
            try
            {
                if (token.WaitHandle.WaitOne(ms)) return;
            }
            catch { Thread.Sleep(ms); }
        }

        double GainActual(double planned)
        {
            return m_device != null && m_device.GainRange.Valid ? m_device.GainRange.Current : planned;
        }

        double ExposureActual(double planned)
        {
            return m_device != null && m_device.ExposureRange.Valid ? m_device.ExposureRange.Current : planned;
        }

        /// <summary>
        /// 生成文件名：YY-MM-DD-HH-MM-SS-曝光-增益.扩展名
        /// 例：26-12-03-16-35-07-2000us-3dB.bmp
        /// 取拍摄时刻保证可追溯；同一秒内多次拍摄时自动追加毫秒后缀避免重名。
        /// </summary>
        string BuildFileName(double gain, double exposure, GrabResult frame)
        {
            double g = m_config.UseActualValueInFileName ? GainActual(gain) : gain;
            double e = m_config.UseActualValueInFileName ? ExposureActual(exposure) : exposure;
            DateTime now = DateTime.Now;
            string stamp = now.ToString("yy-MM-dd-HH-mm-ss");
            string ext = PixelTypeHelper.Extension(m_config.ImageFormat);
            string name = string.Format("{0}-{1}us-{2}dB", stamp, TrimNum(e), TrimNum(g));

            // 同一秒内重复（如间隔 0 的连拍）时补毫秒，最大 999 次仍不重名
            string candidate = name + ext;
            if (File.Exists(Path.Combine(m_taskDir, candidate)))
            {
                candidate = name + "-" + now.ToString("fff") + ext;
            }
            return candidate;
        }

        /// <summary>数值转文件名片段：去掉多余 0 与小数点，确保 Windows 文件名合法</summary>
        static string TrimNum(double v)
        {
            string s = v.ToString("0.###", CultureInfo.InvariantCulture);
            // 小数点用 _ 代替，避免与扩展名分隔混淆（也兼容部分工具解析）
            return s.Replace('.', '_').Trim();
        }

        /// <summary>在扩展名前插入通道后缀（_Gray/_R/_G/_B），彩色原样不追加</summary>
        static string AddChannelSuffix(string fileName, ImageChannelMode channel)
        {
            string suffix = ImageChannelModeText.Suffix(channel);
            if (string.IsNullOrEmpty(suffix)) return fileName;
            string ext = Path.GetExtension(fileName);
            return fileName.Substring(0, fileName.Length - ext.Length) + suffix + ext;
        }

        /// <summary>失败说明拼接通道信息，便于排查「哪个通道出的问题」</summary>
        static string ChannelFailNote(string failMsg, string channelNote)
        {
            if (string.IsNullOrEmpty(channelNote)) return failMsg;
            return failMsg + "（通道：" + channelNote + "）";
        }

        static string Num(double v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture).Replace('.', '_');
        }

        /// <summary>
        /// 准备本次任务的输出目录：固定根 = 运行资料\采样图片（程序受信任目录），
        /// 任务子目录 = 任务名_yyyyMMdd_HHmmss。目录必须创建成功才允许开始任务，
        /// 失败即明确报错，绝不私自换目录（保证「所见即所得」）。
        /// </summary>
        bool PrepareDirectories(out string message)
        {
            message = string.Empty;
            string baseDir = m_config.SavePath;
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string task = Sanitize(string.IsNullOrEmpty(m_config.TaskName) ? "采样任务" : m_config.TaskName);
            string subDir = task + "_" + stamp;

            string err;
            if (!TryPrepareDir(baseDir, task, stamp, out err))
            {
                message = "无法创建输出目录（存图路径已固定为 " + baseDir + "）：\r\n原因：" + err;
                Log.Error(message);
                return false;
            }
            Log.Info(string.Format("输出目录（最终存放）：{0}", m_taskDir));
            WriteTaskSummary();
            return true;
        }

        /// <summary>
        /// 在指定根目录下创建任务子目录并打开采样清单 CSV。
        /// 成功时提交 m_taskDir / m_manifest；任何写入异常都捕获并返回 false + 中文原因。
        /// </summary>
        bool TryPrepareDir(string root, string task, string stamp, out string error)
        {
            error = string.Empty;
            string dir = Path.Combine(root, task + "_" + stamp);

            // 第一步：创建输出目录。这是存图的前提，必须成功。
            // 路径固定在受信任的程序目录链上，普通权限即可创建。
            try
            {
                if (!Directory.Exists(root)) Directory.CreateDirectory(root);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            }
            catch (UnauthorizedAccessException ex)
            {
                error = "没有写入权限（访问被拒绝）。请把程序目录加入火绒/腾讯管家的白名单。（" + ex.Message + "）";
                return false;
            }
            catch (IOException ex)
            {
                error = "磁盘或路径错误：" + ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + "：" + ex.Message;
                return false;
            }

            // 先锁定输出目录：即使 CSV 清单写不了，图片也必须存到用户指定路径。
            m_taskDir = dir;

            // 第二步：写采样清单 CSV —— 尽力而为，不再作为任务成功的前提。
            // 火绒/管家可能拦截「新建 CSV 并持续写入」这类行为；清单只是附加台账，
            // 绝不能因为清单被拦就阻断核心存图（这正是历史上多次「存图失败」的根因）。
            try
            {
                string csvPath = Path.Combine(dir, "采样清单.csv");
                StreamWriter w = new StreamWriter(csvPath, false, new UTF8Encoding(true));
                w.WriteLine("序号,计划增益dB,实际增益dB,计划曝光us,实际曝光us,文件名,宽,高,像素格式,文件大小字节,取图耗时ms,时间,结果,说明");
                w.Flush();
                lock (m_manifestSync) { m_manifest = w; }
            }
            catch (Exception ex)
            {
                m_manifest = null;
                Log.Warn("采样清单 CSV 创建失败（不影响图片保存，本次不生成清单）：" + ex.GetType().Name + "：" + ex.Message);
            }
            return true;
        }

        /// <summary>把本次任务的全部配置写入同目录的 task.txt，便于事后复现</summary>
        void WriteTaskSummary()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("任务名称," + m_config.TaskName);
                sb.AppendLine("生成时间," + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("相机型号," + (m_config.CameraModel ?? string.Empty));
                sb.AppendLine("相机序列号," + (m_config.CameraSerialNumber ?? string.Empty));
                sb.AppendLine("最小增益dB," + Num(m_config.MinGain));
                sb.AppendLine("最大增益dB," + Num(m_config.MaxGain));
                sb.AppendLine("增益步进dB," + Num(m_config.GainStep));
                sb.AppendLine("最小曝光us," + Num(m_config.MinExposure));
                sb.AppendLine("最大曝光us," + Num(m_config.MaxExposure));
                sb.AppendLine("曝光步进us," + Num(m_config.ExposureStep));
                sb.AppendLine("每组拍照张数," + m_config.CaptureCountPerCombo);
                sb.AppendLine("拍照间隔ms," + m_config.CaptureIntervalMs);
                sb.AppendLine("参数稳定延时ms," + m_config.ParameterSettleMs);
                sb.AppendLine("取图超时ms," + m_config.GrabTimeoutMs);
                sb.AppendLine("遍历顺序," + (m_config.GainFirstOrder ? "增益外层" : "曝光外层"));
                sb.AppendLine("触发方式," + m_config.TriggerMode);
                sb.AppendLine("图像通道," + ImageChannelModeText.Note(ImageChannelModeText.FromIndex(m_config.ImageChannelIndex)));
                sb.AppendLine("图片格式," + m_config.ImageFormat);
                sb.AppendLine("JPEG质量," + m_config.JpegQuality);
                sb.AppendLine("保存根路径," + m_config.SavePath + "（已固定）");
                sb.AppendLine("计划总张数," + m_config.PlannedCount());
                // task.txt 与图片同目录直接落盘（存图路径固定，无中转环节）
                string summaryPath = Path.Combine(m_taskDir, "task.txt");
                File.WriteAllText(summaryPath, sb.ToString(), new UTF8Encoding(true));
            }
            catch (Exception ex)
            {
                Log.Warn("任务说明文件写入失败：" + ex.Message);
            }
        }

        static string Sanitize(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c, '_');
            return s;
        }

        void WriteRow(double gain, double exposure, string fileName, long grabMs, long bytes, string pixelFormat, string result, string note)
        {
            lock (m_manifestSync)
            {
                if (m_manifest == null) return;
                try
                {
                    m_manifest.WriteLine(string.Format("{0},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11},{12},{13}",
                        m_done,
                        Num(gain), Num(GainActual(gain)),
                        Num(exposure), Num(ExposureActual(exposure)),
                        fileName,
                        m_device.Width, m_device.Height,
                        string.IsNullOrEmpty(pixelFormat) ? "-" : pixelFormat,
                        bytes, grabMs,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                        result, note));
                    m_manifest.Flush();
                }
                catch (Exception ex)
                {
                    Log.Warn("清单写入失败：" + ex.Message);
                }
            }
        }

        void CloseManifest()
        {
            lock (m_manifestSync)
            {
                if (m_manifest != null)
                {
                    try { m_manifest.Flush(); m_manifest.Dispose(); } catch { }
                    m_manifest = null;
                }
            }
        }

        bool CheckDiskStopped()
        {
            if (m_config.MinFreeDiskMB <= 0) return false;
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(m_taskDir));
                if (string.IsNullOrEmpty(root)) return false;
                DriveInfo drive = new DriveInfo(root);
                if (drive.IsReady && drive.AvailableFreeSpace < (long)m_config.MinFreeDiskMB * 1024 * 1024)
                {
                    Log.Error(string.Format("磁盘 {0} 剩余空间低于 {1} MB，任务自动停止", root, m_config.MinFreeDiskMB));
                    return true;
                }
            }
            catch { }
            return false;
        }
    }
}
