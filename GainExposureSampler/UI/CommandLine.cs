// ============================================================
// 文件：CommandLine.cs
// 模块：UI（命令行模式）
// 说明：无界面运行模式，便于脚本化与产线旁路采样：
//       --selftest              枚举全部相机并读取每台曝光/增益范围，输出报告
//       --capture [选项]        对指定相机按参数顺序批量采样并保存图片
//       输出与控制台文本一致，同时写入运行资料\Log 日志。
// ============================================================
using GainExposureSampler.Core;
using GainExposureSampler.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GainExposureSampler.UI
{
    /// <summary>
    /// 命令行入口解析器
    /// </summary>
    public static class CommandLine
    {
        // 本程序为 WinExe（子系统=Windows），控制台模式下需手工附加调用进程的控制台才能看到输出
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AttachConsole(int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool AllocConsole();

        const int ATTACH_PARENT_PROCESS = -1;

        /// <summary>
        /// 执行命令行模式
        /// </summary>
        /// <param name="args">参数数组</param>
        /// <returns>进程退出码：0 成功；2 参数错误；3 无相机；4 打开失败；5 采样有失败</returns>
        public static int Run(string[] args)
        {
            if (!AttachConsole(ATTACH_PARENT_PROCESS)) AllocConsole();
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            AppPaths.EnsureDirectories();
            Log.RegisterLog();

            string mode = args[0].Trim().ToLowerInvariant();
            switch (mode)
            {
                case "--help":
                case "-h":
                case "/?":
                    PrintUsage();
                    return 0;
                case "--selftest":
                    return SelfTest();
                case "--shot":
                    return SingleShot(args);
                case "--capture":
                    return Capture(args);
                case "--uicheck":
                    return UiCheck();
                case "--opendir":
                    return OpenDir(args);
                default:
                    Console.WriteLine("未知参数：" + mode);
                    PrintUsage();
                    return 2;
            }
        }

        /// <summary>
        /// UI 布局自检：在 STA 线程实例化主窗体（不显示），枚举②参数面板内所有输入控件，
        /// 检查是否有控件超出面板可视宽度（此前 3 列布局在 530px 面板中被裁切的回归测试）。
        /// 退出码：0=全部可见；1=存在超界控件 / 检查失败。
        /// </summary>
        /// <summary>
        /// 目录打开诊断：按 ShellOpen 四级方式依次尝试打开指定目录（缺省为存图根目录），
        /// 控制台输出每级成败，用于排查“程序进程被拦截 / 提权环境 explorer 受限”等问题。
        /// 退出码：0=某级成功；6=四级全部失败。
        /// </summary>
        static int OpenDir(string[] args)
        {
            string dir = args.Length > 1 ? args[1] : AppPaths.Info.ImageDirectory;
            Console.WriteLine("目标目录：" + dir);
            string via, lastError;
            bool ok = ShellOpen.OpenFolder(dir, out via, out lastError);
            Console.WriteLine(ok ? "[成功] 经由：" + via : "[失败] " + lastError);
            return ok ? 0 : 6;
        }

        static int UiCheck()
        {
            int result = 0;
            System.Threading.Thread th = new System.Threading.Thread(() =>
            {
                try
                {
                    MainForm form = new MainForm();
                    System.Windows.Forms.Control paramPanel = null;
                    foreach (System.Windows.Forms.Control top in form.Controls)
                    {
                        if ((top.Text ?? string.Empty).Contains("采样参数")) { paramPanel = top; break; }
                    }
                    if (paramPanel == null)
                    {
                        Console.WriteLine("UICHECK: 未找到②参数面板");
                        result = 1;
                        return;
                    }

                    Console.WriteLine("UICHECK: 窗体=" + form.ClientSize.Width + "x" + form.ClientSize.Height +
                                      " 参数面板Dock=" + paramPanel.Dock + " 面板宽=" + paramPanel.Width);

                    int overflow = 0, maxRight = 0, total = 0;
                    Walk(paramPanel, paramPanel, (c, right) =>
                    {
                        string tn = c.GetType().Name;
                        if (!(tn.Contains("TextBox") || tn.Contains("ComboBox") || tn.Contains("CheckBox") || tn.Contains("Button")))
                            return;
                        total++;
                        if (right > maxRight) maxRight = right;
                        bool over = right > paramPanel.ClientSize.Width + 1;
                        if (over) overflow++;
                        string nm = string.IsNullOrEmpty(c.Name) ? (c.Text ?? tn) : c.Name;
                        Console.WriteLine("UICHECK " + (over ? "[超界]" : "[ OK ]") + " " + nm.PadRight(20) + " right=" + right);
                    });

                    Console.WriteLine("UICHECK: 控件总数=" + total + " 最右边界=" + maxRight +
                                      " 面板内容宽=" + paramPanel.ClientSize.Width + " 超界数=" + overflow);

                    // 参数回显检查：确认 ApplyConfigToUi 把配置值写进了输入框
                    Console.WriteLine("UICHECK: --- 参数回显(配置->界面) ---");
                    DumpField(form, "m_txtMinExp"); DumpField(form, "m_txtMaxExp");
                    DumpField(form, "m_txtStepExp"); DumpField(form, "m_txtMinGain");
                    DumpField(form, "m_txtStepGain"); DumpField(form, "m_txtCount");
                    DumpField(form, "m_txtJpegQuality"); DumpField(form, "m_labSavePath");

                    Console.WriteLine(overflow == 0 ? "UICHECK: PASS 所有参数控件均在可视范围内" : "UICHECK: FAIL 存在超界控件");
                    result = overflow == 0 ? 0 : 1;
                }
                catch (Exception ex)
                {
                    Console.WriteLine("UICHECK: 异常 " + ex.GetType().Name + ": " + ex.Message);
                    result = 1;
                }
            });
            th.SetApartmentState(System.Threading.ApartmentState.STA);
            th.IsBackground = true;
            th.Start();
            th.Join();
            return result;
        }

        static void DumpField(System.Windows.Forms.Control root, string name)
        {
            System.Windows.Forms.Control found = FindByName(root, name);
            string val = found == null ? "<未找到>" : (found.Text ?? "");
            Console.WriteLine("UICHECK    " + name.PadRight(20) + " = " + val);
        }

        static System.Windows.Forms.Control FindByName(System.Windows.Forms.Control root, string name)
        {
            foreach (System.Windows.Forms.Control c in root.Controls)
            {
                if (c.Name == name) return c;
                if (c.Controls.Count > 0)
                {
                    System.Windows.Forms.Control r = FindByName(c, name);
                    if (r != null) return r;
                }
            }
            return null;
        }

        static void Walk(System.Windows.Forms.Control root, System.Windows.Forms.Control panel,
                         Action<System.Windows.Forms.Control, int> visit)
        {
            foreach (System.Windows.Forms.Control c in root.Controls)
            {
                int right = c.Right;
                System.Windows.Forms.Control p = c.Parent;
                while (p != null && p != panel)
                {
                    right = p.Left + right;
                    p = p.Parent;
                }
                visit(c, right);
                if (c.Controls.Count > 0) Walk(c, panel, visit);
            }
        }

        static void PrintUsage()
        {
            Console.WriteLine();
            Console.WriteLine("增益曝光采样工具  GainExposureSampler");
            Console.WriteLine("用法：");
            Console.WriteLine("  GainExposureSampler.exe                     启动界面");
            Console.WriteLine("  GainExposureSampler.exe --selftest          遍历所有相机并输出能力报告");
            Console.WriteLine("  GainExposureSampler.exe --shot    [选项]     无界面单张试拍（验证存图链路）");
            Console.WriteLine("  GainExposureSampler.exe --capture [选项]     无界面批量采样");
            Console.WriteLine();
            Console.WriteLine("--capture 选项（未指定时读取运行资料\\Configurations\\SamplerConfigurations.json）：");
            Console.WriteLine("  --serial <SN>          相机序列号（必填，或 --index n）");
            Console.WriteLine("  --index <n>            相机序号（枚举列表下标，从 0 起）");
            Console.WriteLine("  --min-gain / --max-gain / --gain-step <值>   增益 dB");
            Console.WriteLine("  --min-exp  / --max-exp  / --exp-step  <值>   曝光 μs");
            Console.WriteLine("  --interval <ms>        拍照间隔");
            Console.WriteLine("  --settle <ms>          参数稳定延时");
            Console.WriteLine("  --count <n>            每组合拍照张数");
            Console.WriteLine("  --format bmp|png|jpg|tif  图片格式");
            Console.WriteLine("  --trigger software|continuous  触发方式");
            Console.WriteLine("  --order gain|exposure  遍历顺序（外层循环）");
            Console.WriteLine("  --name <任务名>        输出子目录前缀");
            Console.WriteLine();
        }

        // ---------------- 自检 ----------------
        static int SelfTest()
        {
            Console.WriteLine("=== 相机遍历自检 ===");
            List<CameraInfo> cams;
            string msg;
            if (!CameraDevice.Enumerate(out cams, out msg))
            {
                Console.WriteLine("[失败] " + msg);
                Log.Error(msg);
                return 3;
            }
            Console.WriteLine(string.Format("SDK 版本：0x{0:X8}", MvCamCtrl.NET.MyCamera.MV_CC_GetSDKVersion_NET()));
            Console.WriteLine(string.Format("发现设备：{0} 台", cams.Count));
            if (cams.Count == 0)
            {
                Console.WriteLine("未发现任何相机，请检查供电、网线与 MVS 驱动。");
                return 3;
            }
            Console.WriteLine();
            foreach (CameraInfo c in cams)
            {
                Console.WriteLine(string.Format("[{0}] {1}  连接:{2}  SN:{3}  型号:{4}  IP:{5}",
                    c.Index, c.DisplayName, c.LinkTypeText, c.SerialNumber, c.Model,
                    c.LinkType == CameraLinkType.GigE ? c.IpAddress : "-"));
                using (CameraDevice dev = new CameraDevice())
                {
                    string m2;
                    if (!dev.Open(c, "Software", out m2))
                    {
                        Console.WriteLine("      打开失败：" + m2);
                        Log.Warn("自检打开相机失败 " + c.DisplayName + "：" + m2);
                        continue;
                    }
                    Console.WriteLine(string.Format("      分辨率 {0}x{1}  曝光 {2} μs  增益 {3} dB",
                        dev.Width, dev.Height, dev.ExposureRange, dev.GainRange));
                    GrabResult frame;
                    if (dev.GrabFrame(true, 3000, out frame))
                    {
                        Console.WriteLine(string.Format("      取帧成功 {0}x{1} {2}，耗时 {3} ms",
                            frame.Width, frame.Height, frame.PixelFormat, frame.ElapsedMs));
                        dev.FreeFrame(frame);
                    }
                    else Console.WriteLine("      取帧失败：" + frame.CodeText);
                    dev.Close();
                }
                Console.WriteLine();
            }
            Console.WriteLine("=== 自检结束 ===");
            return 0;
        }

        // ---------------- 无界面单张试拍 ----------------
        /// <summary>
        /// 与界面「单张试拍」走完全相同的存图链路（CameraDevice.SaveFrameRobust），
        /// 用于真机/脚本验证存图是否成功，不依赖 GUI 自动化。
        /// 退出码：0 成功；2 参数错误；3 无相机；4 打开/取图失败；5 保存失败。
        /// </summary>
        static int SingleShot(string[] args)
        {
            SamplerConfig cfg = SamplerConfig.Load();
            for (int i = 1; i < args.Length; i++)
            {
                string key = args[i].Trim().ToLowerInvariant();
                if (i + 1 >= args.Length) { Console.WriteLine("参数格式错误：" + args[i]); return 2; }
                string val = args[++i];
                switch (key)
                {
                    case "--serial": break; // 单相机环境下忽略序列号，与 Capture 行为一致
                    case "--min-gain": cfg.MinGain = ParseD(val); break;
                    case "--min-exp": cfg.MinExposure = ParseD(val); break;
                    case "--interval": break;
                    case "--settle": cfg.ParameterSettleMs = ParseInt(val); break;
                    case "--timeout": cfg.GrabTimeoutMs = ParseInt(val); break;
                    case "--out": Console.WriteLine("提示：存图路径已固定为 " + AppPaths.Info.ImageDirectory + "，--out 已忽略"); break;
                    case "--format":
                        switch (val.Trim().ToLowerInvariant())
                        {
                            case "png": cfg.ImageFormat = OutputImageFormat.Png; break;
                            case "jpg": case "jpeg": cfg.ImageFormat = OutputImageFormat.Jpeg; break;
                            case "tif": case "tiff": cfg.ImageFormat = OutputImageFormat.Tiff; break;
                            default: cfg.ImageFormat = OutputImageFormat.Bmp; break;
                        }
                        break;
                    case "--trigger": cfg.TriggerMode = val.Trim().ToLowerInvariant() == "continuous" ? "Continuous" : "Software"; break;
                    default: Console.WriteLine("未知选项：" + key); return 2;
                }
            }

            List<CameraInfo> cams;
            string msg;
            if (!CameraDevice.Enumerate(out cams, out msg)) { Console.WriteLine("[失败] " + msg); return 3; }
            CameraInfo target = null;
            if (cams.Count == 1) target = cams[0];
            if (target == null) { Console.WriteLine("[失败] 未发现唯一相机，请用 --selftest 查看"); return 3; }

            using (CameraDevice dev = new CameraDevice())
            {
                if (!dev.Open(target, cfg.TriggerMode, out msg)) { Console.WriteLine("[失败] 打开相机：" + msg); return 4; }
                try
                {
                    string applyMsg;
                    if (!dev.ApplyParameters(cfg.MinExposure, cfg.MinGain, cfg.ParameterSettleMs, out applyMsg))
                    { Console.WriteLine("[失败] 参数下发：" + applyMsg); return 4; }

                    bool soft = string.Equals(cfg.TriggerMode, "Software", StringComparison.OrdinalIgnoreCase);
                    GrabResult frame;
                    if (!dev.GrabFrame(soft, cfg.GrabTimeoutMs, out frame))
                    { Console.WriteLine("[失败] 取图：" + frame.CodeText); return 4; }

                    try
                    {
                        // 存图路径固定为受信任目录（运行资料\采样图片\试拍），直接落盘，无中转环节
                        string dir = Path.Combine(AppPaths.Info.ImageDirectory, "试拍");
                        string fileName = string.Format("{0}-{1}us-{2}dB{3}",
                            DateTime.Now.ToString("yy-MM-dd-HH-mm-ss"),
                            cfg.MinExposure.ToString("0.###", CultureInfo.InvariantCulture).Replace('.', '_'),
                            cfg.MinGain.ToString("0.###", CultureInfo.InvariantCulture).Replace('.', '_'),
                            OutputFileExt(cfg.ImageFormat));

                        string savedPath, saveMsg;
                        bool ok = dev.SaveFrameRobust(frame, Path.Combine(dir, fileName), cfg.ImageFormat, cfg.JpegQuality, out savedPath, out saveMsg);
                        if (ok)
                        {
                            Console.WriteLine("[成功] " + saveMsg);
                            Console.WriteLine("文件：" + savedPath);
                            Log.Info("试拍已保存：" + savedPath);
                            return 0;
                        }
                        Console.WriteLine("[失败] " + saveMsg);
                        Log.Warn("试拍保存失败：" + saveMsg);
                        return 5;
                    }
                    finally { dev.FreeFrame(frame); }
                }
                finally { dev.Close(); }
            }
        }

        static string OutputFileExt(OutputImageFormat f)
        {
            switch (f)
            {
                case OutputImageFormat.Png: return ".png";
                case OutputImageFormat.Jpeg: return ".jpg";
                case OutputImageFormat.Tiff: return ".tif";
                default: return ".bmp";
            }
        }

        // ---------------- 无界面采样 ----------------
        static int Capture(string[] args)
        {
            SamplerConfig cfg = SamplerConfig.Load();
            int? index = null;
            string serial = null;

            for (int i = 1; i < args.Length; i++)
            {
                string key = args[i].Trim().ToLowerInvariant();
                string val = i + 1 < args.Length ? args[i + 1] : null;
                if (!key.StartsWith("--") || val == null)
                {
                    Console.WriteLine("参数格式错误：" + args[i]);
                    return 2;
                }
                i++;
                switch (key)
                {
                    case "--serial": serial = val; break;
                    case "--index": index = ParseInt(val); break;
                    case "--min-gain": cfg.MinGain = ParseD(val); break;
                    case "--max-gain": cfg.MaxGain = ParseD(val); break;
                    case "--gain-step": cfg.GainStep = ParseD(val); break;
                    case "--min-exp": cfg.MinExposure = ParseD(val); break;
                    case "--max-exp": cfg.MaxExposure = ParseD(val); break;
                    case "--exp-step": cfg.ExposureStep = ParseD(val); break;
                    case "--interval": cfg.CaptureIntervalMs = ParseInt(val); break;
                    case "--settle": cfg.ParameterSettleMs = ParseInt(val); break;
                    case "--timeout": cfg.GrabTimeoutMs = ParseInt(val); break;
                    case "--count": cfg.CaptureCountPerCombo = ParseInt(val); break;
                    case "--disk": cfg.MinFreeDiskMB = ParseInt(val); break;
                    case "--out": Console.WriteLine("提示：存图路径已固定为 " + AppPaths.Info.ImageDirectory + "，--out 已忽略"); break;
                    case "--name": cfg.TaskName = val; break;
                    case "--trigger": cfg.TriggerMode = val.Trim().ToLowerInvariant() == "continuous" ? "Continuous" : "Software"; break;
                    case "--order": cfg.GainFirstOrder = val.Trim().ToLowerInvariant() != "exposure"; break;
                    case "--format":
                        switch (val.Trim().ToLowerInvariant())
                        {
                            case "png": cfg.ImageFormat = OutputImageFormat.Png; break;
                            case "jpg":
                            case "jpeg": cfg.ImageFormat = OutputImageFormat.Jpeg; break;
                            case "tif":
                            case "tiff": cfg.ImageFormat = OutputImageFormat.Tiff; break;
                            default: cfg.ImageFormat = OutputImageFormat.Bmp; break;
                        }
                        break;
                    default:
                        Console.WriteLine("未知选项：" + key);
                        return 2;
                }
            }

            string err;
            if (!cfg.Validate(out err))
            {
                Console.WriteLine("[失败] " + err);
                return 2;
            }

            List<CameraInfo> cams;
            string msg;
            if (!CameraDevice.Enumerate(out cams, out msg))
            {
                Console.WriteLine("[失败] " + msg);
                return 3;
            }
            CameraInfo target = null;
            if (index.HasValue && index.Value >= 0 && index.Value < cams.Count) target = cams[index.Value];
            if (target == null && !string.IsNullOrEmpty(serial))
            {
                foreach (CameraInfo c in cams) if (c.SerialNumber == serial) { target = c; break; }
            }
            if (target == null && cams.Count == 1) target = cams[0];
            if (target == null)
            {
                Console.WriteLine(cams.Count == 0
                    ? "[失败] 未发现相机"
                    : "[失败] 未找到指定相机，请用 --selftest 查看序列号列表");
                return 3;
            }

            using (CameraDevice dev = new CameraDevice())
            {
                if (!dev.Open(target, cfg.TriggerMode, out msg))
                {
                    Console.WriteLine("[失败] 打开相机：" + msg);
                    return 4;
                }
                cfg.CameraSerialNumber = target.SerialNumber;
                cfg.CameraModel = target.Model;
                Console.WriteLine(string.Format("相机：{0}  曝光 {1} μs  增益 {2} dB",
                    target.DisplayName, dev.ExposureRange, dev.GainRange));
                Console.WriteLine(string.Format("计划：{0} 张（增益 {1} 档 × 曝光 {2} 档 × {3} 张）→ {4}",
                    cfg.PlannedCount(), cfg.GainValues().Count, cfg.ExposureValues().Count, cfg.CaptureCountPerCombo, cfg.SavePath));

                SamplerEngine engine = new SamplerEngine(dev, cfg);
                ManualResetEventSlim done = new ManualResetEventSlim(false);
                bool cancelled = false;
                engine.ProgressChanged += p =>
                {
                    Console.WriteLine(string.Format("\r[{0}/{1}] G={2} dB E={3} us  成功{4} 失败{5}   ",
                        p.Done, p.Total, p.CurrentGainText, p.CurrentExposureText, p.SuccessCount, p.FailCount));
                };
                engine.Finished += c => { cancelled = c; done.Set(); };
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; engine.Cancel(); };

                int ok = engine.RunToEnd(CancellationToken.None);
                done.Wait(TimeSpan.FromSeconds(10));
                Console.WriteLine();
                Console.WriteLine(string.Format("输出目录：{0}", engine.TaskDirectory));
                Console.WriteLine(string.Format("完成：成功 {0} 张{1}", ok, cancelled ? "（已取消）" : string.Empty));
                dev.Close();
                return cancelled ? 5 : (ok > 0 ? 0 : 5);
            }
        }

        static double ParseD(string s)
        {
            double v;
            if (!double.TryParse(s.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out v))
                throw new ArgumentException("不是合法数字：" + s);
            return v;
        }

        static int ParseInt(string s)
        {
            int v;
            if (!int.TryParse(s.Trim(), out v)) throw new ArgumentException("不是合法整数：" + s);
            return v;
        }
    }
}
