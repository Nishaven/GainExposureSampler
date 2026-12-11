// ============================================================
// 文件：VidiRecognizer.cs
// 模块：Core/Vidi（ViDi 运行时封装）
// 说明：整个工程中【唯一】允许出现 ViDi 类型的文件。封装：
//       ① 创建运行时（Local.Control，SingleDevicePerTool，与参考工程一致）；
//       ② 加载 .vrws 工作区，收集各 Stream 的 Blue-Read 工具；
//       ③ 单张图推理：LibraryImage(文件路径) → CreateSample → Process("Read") → Matches.FeatureString。
//       公开签名中不含任何 ViDi 类型，调用方（识别引擎/窗口/命令行）不会因此触发 ViDi 程序集加载；
//       调用前必须先执行 VidiRuntime.Prepare()。
//       推理规则沿用参考工程 VINCodeCamera6.cs：匹配数恰为 1 视为读出；按 Stream 顺序，
//       任一 Stream 读出即停止（车型/角度级联）。
// ============================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using GainExposureSampler.Logging;
using ViDi2;
using ViDi2.Runtime;
using IControl = ViDi2.Runtime.IControl;
using IWorkspace = ViDi2.Runtime.IWorkspace;
using IStream = ViDi2.Runtime.IStream;
using ITool = ViDi2.Runtime.ITool;
// ViDi2 命名空间内有同名类型 ViDi2.Exception，显式别名避免歧义
using Exception = System.Exception;

namespace GainExposureSampler.Core.Vidi
{
    /// <summary>工作区内一个 Stream 的描述（不含 ViDi 类型，供界面展示）</summary>
    public sealed class VidiStreamInfo
    {
        /// <summary>Stream 名称（通常为车型/工位，如 V22-G_4）</summary>
        public string Name = string.Empty;
        /// <summary>Stream 内全部工具名</summary>
        public List<string> Tools = new List<string>();
        /// <summary>是否存在 Blue-Read 读码工具</summary>
        public bool HasReadTool;
        /// <summary>实际使用的读码工具名（无则空）</summary>
        public string ReadToolName = string.Empty;
    }

    /// <summary>单张图的 ViDi 读出结果（未经 VIN 校验）</summary>
    public sealed class ReadOutcome
    {
        /// <summary>是否读出唯一字符串（匹配数恰为 1）</summary>
        public bool Read;
        /// <summary>读出的字符串（含 * / ? 占位符的原样串）</summary>
        public string Text = string.Empty;
        /// <summary>全部视图的匹配串（多匹配时用 | 连接，便于排查）</summary>
        public string AllTexts = string.Empty;
        /// <summary>匹配数（多 Stream 时取最接近 1 的那次）</summary>
        public int MatchCount;
        /// <summary>产生该结果的 Stream 名</summary>
        public string StreamName = string.Empty;
        /// <summary>读图耗时 ms</summary>
        public long LoadMs;
        /// <summary>推理耗时 ms</summary>
        public long ProcessMs;
        /// <summary>异常信息（读图失败 / GPU 错误等），正常为空</summary>
        public string Error = string.Empty;

        /// <summary>读图 + 推理总耗时</summary>
        public long TotalMs { get { return LoadMs + ProcessMs; } }
    }

    /// <summary>ViDi 运行时封装：一个实例 = 一个运行时 + 一个已加载模型</summary>
    public sealed class VidiRecognizer : IDisposable
    {
        IControl m_Control;
        IWorkspace m_Workspace;
        readonly List<KeyValuePair<IStream, ITool>> m_Streams = new List<KeyValuePair<IStream, ITool>>();
        readonly List<VidiStreamInfo> m_Infos = new List<VidiStreamInfo>();

        /// <summary>模型文件完整路径</summary>
        public string ModelPath { get; private set; } = string.Empty;
        /// <summary>模型名（文件名去扩展名）</summary>
        public string ModelName { get; private set; } = string.Empty;
        /// <summary>计算设备名（如 NVIDIA GeForce RTX 3090）</summary>
        public string ComputeDeviceName { get; private set; } = string.Empty;
        /// <summary>运行时创建耗时 ms</summary>
        public long RuntimeCreateMs { get; private set; }
        /// <summary>模型加载耗时 ms</summary>
        public long ModelLoadMs { get; private set; }
        /// <summary>工作区内 Stream 描述</summary>
        public IReadOnlyList<VidiStreamInfo> Streams { get { return m_Infos; } }
        /// <summary>参与识别的 Stream 数（含读码工具的）</summary>
        public int ActiveStreamCount { get { return m_Streams.Count; } }

        VidiRecognizer() { }

        /// <summary>
        /// 创建运行时并加载模型。失败时返回 false 并给出可直接展示的原因（许可/模型/GPU）。
        /// </summary>
        /// <param name="modelPath">.vrws 模型文件完整路径</param>
        /// <param name="progress">进度文字回调（可为 null）</param>
        /// <param name="recognizer">成功时的实例</param>
        /// <param name="error">失败原因</param>
        public static bool TryCreate(string modelPath, Action<string> progress, out VidiRecognizer recognizer, out string error)
        {
            recognizer = null;
            error = string.Empty;
            VidiRecognizer r = new VidiRecognizer();
            string step = "检查模型文件";
            try
            {
                if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
                {
                    error = "模型文件不存在：" + (modelPath ?? "(空)");
                    return false;
                }
                modelPath = Path.GetFullPath(modelPath);
                r.ModelPath = modelPath;
                r.ModelName = Path.GetFileNameWithoutExtension(modelPath);

                Stopwatch sw = Stopwatch.StartNew();
                step = "创建运行时 Control";
                if (progress != null) progress.Invoke("正在创建 ViDi 运行时（约 3~10 秒）…");
                // 与官方示例 / 参考工程一致：先以 Deferred 创建 Control（不立即初始化 GPU 与加密锁），
                // 再显式 InitializeComputeDevices。直接传 SingleDevicePerTool 会在构造函数里立即触发
                // Dongle 检查（CodeMeter profiling 共享内存访问），部分许可环境会因此报 UnauthorizedAccessException。
                var localControl = new ViDi2.Runtime.Local.Control(ViDi2.GpuMode.Deferred);
                localControl.InitializeComputeDevices(ViDi2.GpuMode.SingleDevicePerTool, new List<int>());
                r.m_Control = localControl;
                r.RuntimeCreateMs = sw.ElapsedMilliseconds;
                try
                {
                    foreach (ViDi2.IComputeDevice d in r.m_Control.ComputeDevices)
                    {
                        if (string.IsNullOrEmpty(r.ComputeDeviceName)) r.ComputeDeviceName = d.Name;
                        else r.ComputeDeviceName += " / " + d.Name;
                    }
                }
                catch { /* 设备名仅用于展示 */ }

                sw.Restart();
                step = "加载模型工作区";
                if (progress != null) progress.Invoke("正在加载模型 " + r.ModelName + " …");
                r.m_Workspace = r.m_Control.Workspaces.Add(r.ModelName, modelPath);
                r.ModelLoadMs = sw.ElapsedMilliseconds;

                foreach (IStream stream in r.m_Workspace.Streams)
                {
                    VidiStreamInfo info = new VidiStreamInfo();
                    info.Name = stream.Name;
                    ITool chosen = null;
                    foreach (ITool tool in stream.Tools)
                    {
                        info.Tools.Add(tool.Name);
                        if (chosen != null) continue;
                        // 优先与参考工程一致：名为 Read 的工具；否则取类型为 BlueRead 的首个工具
                        if (tool.Name == "Read" || string.Format("{0}", tool.Type).IndexOf("Read", StringComparison.OrdinalIgnoreCase) >= 0)
                            chosen = tool;
                    }
                    info.HasReadTool = chosen != null;
                    info.ReadToolName = chosen == null ? string.Empty : chosen.Name;
                    r.m_Infos.Add(info);
                    if (chosen != null) r.m_Streams.Add(new KeyValuePair<IStream, ITool>(stream, chosen));
                }
                if (r.m_Streams.Count == 0)
                {
                    error = "模型 " + r.ModelName + " 内没有可用的 Blue-Read 读码工具（Stream 数 " + r.m_Infos.Count + "）";
                    r.Dispose();
                    return false;
                }
                recognizer = r;
                return true;
            }
            catch (Exception ex)
            {
                r.Dispose();
                error = DescribeException(ex);
                // 完整堆栈只进日志，便于定位是 ViDi 运行库的哪一步被拒绝
                // （ViDi2 命名空间内有同名 Log 类型，这里必须全限定）
                GainExposureSampler.Logging.Log.Error("ViDi 识别器创建异常（step=" + step + "）：" + SafeDump(ex));
                return false;
            }
        }

        /// <summary>
        /// 对单张图片做读码推理。
        /// </summary>
        public ReadOutcome Recognize(string imagePath)
        {
            ReadOutcome o = new ReadOutcome();
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                using (IImage image = new ViDi2.Local.LibraryImage(imagePath))
                {
                    o.LoadMs = sw.ElapsedMilliseconds;
                    foreach (KeyValuePair<IStream, ITool> pair in m_Streams)
                    {
                        sw.Restart();
                        using (ISample sample = pair.Key.CreateSample(image))
                        {
                            sample.Process(pair.Value);
                            long ms = sw.ElapsedMilliseconds;
                            IMarking marking = sample.Markings[pair.Value.Name];

                            int count = 0;
                            StringBuilder texts = new StringBuilder();
                            foreach (IView view in marking.Views)
                            {
                                IBlueView blue = view as IBlueView;
                                if (blue == null) continue;
                                foreach (IReadModelMatch match in blue.Matches)
                                {
                                    if (count > 0) texts.Append(" | ");
                                    texts.Append(match.FeatureString);
                                    count++;
                                }
                            }

                            bool better = o.StreamName.Length == 0 || (count == 1) ||
                                         (o.MatchCount != 1 && count > o.MatchCount && count <= 3);
                            if (better)
                            {
                                o.MatchCount = count;
                                o.AllTexts = texts.ToString();
                                o.StreamName = pair.Key.Name;
                                o.ProcessMs = ms;
                                if (count == 1) { o.Read = true; o.Text = texts.ToString(); }
                            }
                        }
                        // 参考工程规则：任一 Stream 读出即停止，不再尝试后续 Stream
                        if (o.Read) break;
                    }
                }
            }
            catch (Exception ex)
            {
                o.Error = DescribeException(ex);
            }
            return o;
        }

        /// <summary>异常全貌（类型 / 消息 / 内部链 / 堆栈 / HRESULT），逐段保护，任何一段失败不影响其余</summary>
        static string SafeDump(Exception ex)
        {
            if (ex == null) return "(null)";
            StringBuilder sb = new StringBuilder();
            int depth = 0;
            for (Exception e = ex; e != null && depth < 8; e = e.InnerException, depth++)
            {
                sb.Append(depth == 0 ? "类型：" : "  ← 内部 ").Append(e.GetType().FullName)
                  .Append(" HRESULT=0x").Append(e.HResult.ToString("X8"))
                  .Append(" 消息：").Append(e.Message).Append("\r\n");
                try { if (!string.IsNullOrEmpty(e.StackTrace)) sb.Append(e.StackTrace).Append("\r\n"); } catch { }
                try
                {
                    System.ComponentModel.Win32Exception w32 = e as System.ComponentModel.Win32Exception;
                    if (w32 != null) sb.Append("  Win32 NativeErrorCode=").Append(w32.NativeErrorCode).Append("\r\n");
                }
                catch { }
            }
            return sb.ToString();
        }

        /// <summary>把 ViDi 的英文异常翻译成可操作的中文原因</summary>
        static string DescribeException(Exception ex)
        {
            string msg = ex == null ? string.Empty : ex.Message ?? string.Empty;
            string inner = string.Empty;
            for (Exception e = ex == null ? null : ex.InnerException; e != null; e = e.InnerException)
                inner += " ← " + e.Message;
            string low = (msg + " " + inner).ToLowerInvariant();

            if (low.Contains("texture object") || low.Contains("cuda") || low.Contains("cudnn") || low.Contains("gpu"))
                return "GPU 推理失败：" + msg + inner + "\r\n常见原因：① 系统中其它 CUDA/cuDNN 版本遮蔽了 ViDi 自带运行库（本程序已自动前置 ViDi 目录，若仍失败请检查显卡驱动）；② 显卡不支持或显存不足。";

            if (low.Contains("licen") || low.Contains("dongle") || low.Contains("codemeter") || low.Contains("protection"))
                return "ViDi 运行时许可校验失败：" + msg + inner + "\r\n请确认加密锁已插入、CodeMeter Runtime 服务正在运行。";

            if (ex is FileNotFoundException || low.Contains("could not load file or assembly") || low.Contains("未能加载文件或程序集"))
                return "ViDi 程序集加载失败：" + msg + inner;

            return "ViDi 运行错误：" + (ex == null ? "" : ex.GetType().Name + "：" + msg) + inner;
        }

        /// <summary>释放运行时（工作区随 Control 一并释放）</summary>
        public void Dispose()
        {
            m_Streams.Clear();
            m_Infos.Clear();
            m_Workspace = null;
            if (m_Control != null)
            {
                try { m_Control.Dispose(); }
                catch { }
                m_Control = null;
            }
        }
    }
}
