// ============================================================
// 文件：RecognitionEngine.cs
// 模块：Core/Vidi（批量识别引擎）
// 说明：对一个采样文件夹内的全部图片做 ViDi 读码 + VIN 校验，统计「增益 × 曝光」
//       各组合的正确率并给出推荐组合，最后生成三表 xlsx。识别在后台线程串行执行
//       （与界面「开始采样」可并行，互不占用相机），通过事件回传进度与单条结果。
//       增益/曝光解析：优先读同目录「采样清单.csv」（实际回读值），其次按文件名规则
//       YY-MM-DD-HH-MM-SS-曝光us-增益dB 解析；都失败则留空且不计入组合统计。
//       外部图片来源（全部图片均未解析出增益/曝光，即非本软件采样输出）时同样支持批量
//       识别，但仅保留表1 V码检验结果：结果文件只导出表1，增益/曝光列以「--」代替。
//       注意 JIT 约束：Run() 只做 VidiRuntime.Prepare()，真正使用识别器的代码在 RunCore()
//       ——方法级 JIT 保证了 Prepare 一定先于 ViDi 程序集加载。
// ============================================================
using GainExposureSampler.Logging;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Runtime.CompilerServices;

namespace GainExposureSampler.Core.Vidi
{
    /// <summary>单张图的识别结论</summary>
    public enum RecognitionOutcome
    {
        /// <summary>读出且通过 VIN 校验</summary>
        Correct,
        /// <summary>读出但未通过 VIN 校验</summary>
        Wrong,
        /// <summary>未能读出唯一字符串（无匹配 / 多匹配）</summary>
        ReadFailed,
        /// <summary>处理过程异常（读图失败、GPU 错误等）</summary>
        Error
    }

    /// <summary>单张图的识别记录（表 1 的一行）</summary>
    public sealed class RecognitionRecord
    {
        /// <summary>序号（从 1 起）</summary>
        public int Index;
        /// <summary>图片文件名</summary>
        public string FileName = string.Empty;
        /// <summary>图片完整路径</summary>
        public string FilePath = string.Empty;
        /// <summary>增益 dB（解析失败为 null）</summary>
        public double? Gain;
        /// <summary>曝光 μs（解析失败为 null）</summary>
        public double? Exposure;
        /// <summary>参数来源：「采样清单」/「文件名」/空</summary>
        public string ParamSource = string.Empty;
        /// <summary>ViDi 原始读出串（读取失败时为全部匹配串）</summary>
        public string ReadText = string.Empty;
        /// <summary>规范化后的 VIN 有效串</summary>
        public string VinCode = string.Empty;
        /// <summary>结论</summary>
        public RecognitionOutcome Outcome;
        /// <summary>判定说明</summary>
        public string Reason = string.Empty;
        /// <summary>读图耗时 ms</summary>
        public long LoadMs;
        /// <summary>推理耗时 ms</summary>
        public long ProcessMs;
        /// <summary>产生结果的 Stream 名</summary>
        public string StreamName = string.Empty;
        /// <summary>异常信息</summary>
        public string Error = string.Empty;

        /// <summary>单张总耗时</summary>
        public long TotalMs { get { return LoadMs + ProcessMs; } }

        /// <summary>「是否正确」列文本</summary>
        public string OutcomeText
        {
            get
            {
                switch (Outcome)
                {
                    case RecognitionOutcome.Correct: return "是";
                    case RecognitionOutcome.Wrong: return "否";
                    case RecognitionOutcome.ReadFailed: return "读取失败";
                    default: return "处理异常";
                }
            }
        }
    }

    /// <summary>一个「增益 × 曝光」组合的统计</summary>
    public sealed class ComboStat
    {
        /// <summary>增益 dB</summary>
        public double Gain;
        /// <summary>曝光 μs</summary>
        public double Exposure;
        /// <summary>图片数</summary>
        public int Total;
        /// <summary>正确数</summary>
        public int Correct;
        /// <summary>错误数</summary>
        public int Wrong;
        /// <summary>读取失败数（含处理异常）</summary>
        public int ReadFail;
        /// <summary>正确率 = 正确数 / 图片数</summary>
        public double CorrectRate { get { return Total > 0 ? (double)Correct / Total : 0; } }
        /// <summary>平均单张耗时 ms</summary>
        public double AvgMs;
        /// <summary>是否推荐组合</summary>
        public bool Recommended;

        /// <summary>组合文本，如「增益 17.99 dB / 曝光 42000 μs」</summary>
        public string ComboText { get { return "增益 " + Num(Gain) + " dB / 曝光 " + Num(Exposure) + " μs"; } }

        static string Num(double v) { return v.ToString("0.###", CultureInfo.InvariantCulture); }
    }

    /// <summary>一次识别任务的汇总（表 3）</summary>
    public sealed class RecognitionSummary
    {
        /// <summary>源文件夹</summary>
        public string Folder = string.Empty;
        /// <summary>源文件夹名</summary>
        public string FolderName = string.Empty;
        /// <summary>模型文件路径</summary>
        public string ModelPath = string.Empty;
        /// <summary>模型名</summary>
        public string ModelName = string.Empty;
        /// <summary>模型内 Stream 数</summary>
        public int StreamCount;
        /// <summary>计算设备</summary>
        public string ComputeDevice = string.Empty;
        /// <summary>ViDi 运行库说明</summary>
        public string Runtime = string.Empty;
        /// <summary>开始时间</summary>
        public DateTime StartTime;
        /// <summary>结束时间</summary>
        public DateTime EndTime;
        /// <summary>图片总数</summary>
        public int Total;
        /// <summary>正确数</summary>
        public int Correct;
        /// <summary>错误数</summary>
        public int Wrong;
        /// <summary>读取失败数</summary>
        public int ReadFail;
        /// <summary>处理异常数</summary>
        public int Error;
        /// <summary>未能解析出增益/曝光的图片数（不参与组合统计）</summary>
        public int Unparsed;
        /// <summary>
        /// 是否为外部图片来源（文件夹内全部图片均未解析出增益/曝光，即非本软件采样输出）。
        /// 此时仅保留表1 V码检验结果：结果文件只导出表1，增益/曝光列以「--」代替。
        /// </summary>
        public bool ExternalSource;
        /// <summary>是否启用年份码检查</summary>
        public bool YearCheckEnabled = true;
        /// <summary>年份码规则（国标 / 参考工程原样）</summary>
        public VinRuleMode RuleMode = VinRuleMode.Standard;
        /// <summary>是否中途停止</summary>
        public bool Cancelled;
        /// <summary>平均单张耗时 ms</summary>
        public double AvgMs;
        /// <summary>最长单张耗时 ms</summary>
        public long MaxMs;
        /// <summary>识别总耗时（不含模型加载）ms</summary>
        public long TotalMs;
        /// <summary>模型加载耗时（含运行时创建）ms</summary>
        public long ModelLoadMs;
        /// <summary>各组合统计（已排序，推荐组合在前）</summary>
        public List<ComboStat> Combos = new List<ComboStat>();
        /// <summary>推荐组合（可与并列）</summary>
        public List<ComboStat> Recommended = new List<ComboStat>();
        /// <summary>推荐结论文本</summary>
        public string RecommendationText = string.Empty;
        /// <summary>结果文件路径（生成失败为空）</summary>
        public string OutputFile = string.Empty;
        /// <summary>结果文件生成失败原因</summary>
        public string OutputError = string.Empty;

        /// <summary>正确率 = 正确数 / 图片总数</summary>
        public double CorrectRate { get { return Total > 0 ? (double)Correct / Total : 0; } }
        /// <summary>识别率 = 非读取失败占比</summary>
        public double ReadRate { get { return Total > 0 ? (double)(Total - ReadFail - Error) / Total : 0; } }
        /// <summary>读出正确率 = 正确数 / 读出数</summary>
        public double CorrectOfReadRate
        {
            get { int read = Total - ReadFail - Error; return read > 0 ? (double)Correct / read : 0; }
        }
        /// <summary>识别耗时（不含模型加载）</summary>
        public TimeSpan Elapsed { get { return EndTime - StartTime; } }

        /// <summary>汇总条文本（界面显示）</summary>
        public string BriefText
        {
            get
            {
                return string.Format(CultureInfo.InvariantCulture,
                    "总数 {0} ｜ 正确 {1} ｜ 错误 {2} ｜ 读取失败 {3}{4} ｜ 正确率 {5:0.0}% ｜ 识别率 {6:0.0}%",
                    Total, Correct, Wrong, ReadFail, Error > 0 ? " ｜ 异常 " + Error : string.Empty,
                    CorrectRate * 100, ReadRate * 100);
            }
        }
    }

    /// <summary>批量识别引擎</summary>
    public sealed class RecognitionEngine
    {
        /// <summary>支持的图片扩展名（与采样产物一致）</summary>
        public static readonly string[] ImageExtensions = { ".bmp", ".png", ".jpg", ".jpeg", ".tif", ".tiff" };

        readonly string m_Folder;
        readonly string m_ModelPath;
        readonly VidiSettings m_Settings;
        readonly List<RecognitionRecord> m_Records = new List<RecognitionRecord>();
        Thread m_Thread;
        volatile bool m_Cancel;

        /// <summary>状态文字变化（加载模型、正在识别…）</summary>
        public event Action<string> StatusChanged;
        /// <summary>单张识别完成</summary>
        public event Action<RecognitionRecord> ItemCompleted;
        /// <summary>进度：已完成数 / 总数</summary>
        public event Action<int, int> Progress;
        /// <summary>任务结束（成功时带汇总；启动失败时为 null，原因见 Error）</summary>
        public event Action<RecognitionSummary> Finished;

        /// <summary>是否运行中</summary>
        public bool IsRunning { get { return m_Thread != null && m_Thread.IsAlive; } }
        /// <summary>启动/运行失败的顶层原因</summary>
        public string Error { get; private set; } = string.Empty;
        /// <summary>汇总（结束后有效）</summary>
        public RecognitionSummary Summary { get; private set; }
        /// <summary>全部记录（只读视图）</summary>
        public IReadOnlyList<RecognitionRecord> Records { get { return m_Records; } }
        /// <summary>被识别的文件夹</summary>
        public string Folder { get { return m_Folder; } }
        /// <summary>使用的模型</summary>
        public string ModelPath { get { return m_ModelPath; } }

        public RecognitionEngine(string folder, string modelPath, VidiSettings settings)
        {
            m_Folder = folder;
            m_ModelPath = modelPath;
            m_Settings = settings ?? new VidiSettings();
        }

        /// <summary>枚举文件夹内的图片（按文件名排序，不递归）</summary>
        public static List<string> EnumerateImages(string folder)
        {
            List<string> files = new List<string>();
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return files;
            try
            {
                foreach (string f in Directory.GetFiles(folder))
                {
                    if (IsImage(f)) files.Add(f);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("枚举图片失败：" + folder + " → " + ex.Message);
            }
            files.Sort(StringComparer.OrdinalIgnoreCase);
            return files;
        }

        /// <summary>是否为支持的图片扩展名</summary>
        public static bool IsImage(string path)
        {
            string ext = Path.GetExtension(path ?? string.Empty).ToLowerInvariant();
            return Array.IndexOf(ImageExtensions, ext) >= 0;
        }

        /// <summary>列出存图根目录（运行资料\采样图片）下的一级子文件夹（任务目录 + 试拍），不递归</summary>
        public static List<string> ListImageFolders()
        {
            List<string> dirs = new List<string>();
            string root = AppPaths.Info.ImageDirectory;
            try
            {
                if (Directory.Exists(root))
                    foreach (string d in Directory.GetDirectories(root)) dirs.Add(d);
            }
            catch (Exception ex)
            {
                Log.Warn("枚举采样图片子目录失败：" + ex.Message);
            }
            dirs.Sort(StringComparer.OrdinalIgnoreCase);
            // 新任务在前
            dirs.Reverse();
            return dirs;
        }

        /// <summary>启动后台识别</summary>
        public void Start()
        {
            if (IsRunning) return;
            m_Cancel = false;
            Error = string.Empty;
            Summary = null;
            m_Records.Clear();
            m_Thread = new Thread(Run);
            m_Thread.IsBackground = true;
            m_Thread.Name = "VidiRecognition";
            // 与参考工程一致：ViDi 调用放在 STA 线程
            m_Thread.SetApartmentState(ApartmentState.STA);
            m_Thread.Start();
        }

        /// <summary>请求停止（当前张识别完后停止，已识别部分照常统计与导出）</summary>
        public void Cancel()
        {
            m_Cancel = true;
            Status("正在停止（当前张识别完成后停止）…");
        }

        /// <summary>等待任务结束（用于窗口关闭/命令行同步等待）</summary>
        public bool Join(int millisecondsTimeout)
        {
            Thread t = m_Thread;
            if (t == null) return true;
            if (t.ManagedThreadId == Thread.CurrentThread.ManagedThreadId) return true;
            return t.Join(millisecondsTimeout);
        }

        void Status(string text)
        {
            Action<string> h = StatusChanged;
            if (h != null) h(text);
        }

        // 工作线程入口：只做运行环境准备，不引用识别器类型
        void Run()
        {
            string err;
            if (!VidiRuntime.Prepare(m_Settings, out err))
            {
                Error = err;
                Log.Error("VIDI 识别启动失败：" + err);
                RaiseFinished(null);
                return;
            }
            try
            {
                RunCore();
            }
            catch (Exception ex)
            {
                Error = "识别过程异常：" + ex.GetType().Name + "：" + ex.Message;
                Log.Error(Error);
                RaiseFinished(null);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void RunCore()
        {
            RecognitionSummary summary = new RecognitionSummary();
            summary.StartTime = DateTime.Now;
            summary.Folder = m_Folder;
            summary.FolderName = Path.GetFileName(m_Folder.TrimEnd('\\', '/'));
            summary.ModelPath = m_ModelPath;
            summary.Runtime = VidiRuntime.Describe();
            summary.YearCheckEnabled = m_Settings.CheckYearCode;
            summary.RuleMode = m_Settings.GetRuleMode();

            VidiRecognizer recognizer;
            string err;
            if (!VidiRecognizer.TryCreate(m_ModelPath, s => Status(s), out recognizer, out err))
            {
                Error = err;
                Log.Error("ViDi 识别器创建失败：" + err);
                RaiseFinished(null);
                return;
            }

            using (recognizer)
            {
                summary.ModelName = recognizer.ModelName;
                summary.StreamCount = recognizer.ActiveStreamCount;
                summary.ComputeDevice = recognizer.ComputeDeviceName;
                summary.ModelLoadMs = recognizer.RuntimeCreateMs + recognizer.ModelLoadMs;
                Status(string.Format(CultureInfo.InvariantCulture, "模型 {0} 已加载（{1} 个 Stream，设备 {2}）",
                    recognizer.ModelName, summary.StreamCount, summary.ComputeDevice));
                Log.Info(string.Format("ViDi 模型已加载：{0}（Stream {1}，设备 {2}，运行时 {3} ms + 模型 {4} ms）",
                    recognizer.ModelName, summary.StreamCount, summary.ComputeDevice,
                    recognizer.RuntimeCreateMs, recognizer.ModelLoadMs));

                List<string> files = EnumerateImages(m_Folder);
                Dictionary<string, KeyValuePair<double, double>> csv = LoadManifest(m_Folder);
                int total = files.Count;
                DateTime startRec = DateTime.Now;

                for (int i = 0; i < total; i++)
                {
                    if (m_Cancel) { summary.Cancelled = true; break; }
                    string file = files[i];
                    RecognitionRecord rec = new RecognitionRecord();
                    rec.Index = i + 1;
                    rec.FilePath = file;
                    rec.FileName = Path.GetFileName(file);
                    ParseParams(rec, csv);

                    ReadOutcome o = recognizer.Recognize(file);
                    rec.LoadMs = o.LoadMs;
                    rec.ProcessMs = o.ProcessMs;
                    rec.StreamName = o.StreamName;
                    if (!string.IsNullOrEmpty(o.Error))
                    {
                        rec.Outcome = RecognitionOutcome.Error;
                        rec.Error = o.Error;
                        rec.Reason = "处理异常：" + FirstLine(o.Error);
                        Log.Warn(string.Format("[{0}/{1}] {2} 处理异常：{3}", rec.Index, total, rec.FileName, FirstLine(o.Error)));
                    }
                    else if (!o.Read)
                    {
                        rec.Outcome = RecognitionOutcome.ReadFailed;
                        rec.ReadText = o.AllTexts;
                        rec.Reason = o.MatchCount == 0 ? "读取失败：无匹配" : "读取失败：匹配数 " + o.MatchCount + "（结果不唯一）";
                        Log.Warn(string.Format("[{0}/{1}] {2} {3}（增益 {4} / 曝光 {5}，{6} ms）", rec.Index, total, rec.FileName, rec.Reason,
                            Num(rec.Gain), Num(rec.Exposure), rec.TotalMs));
                    }
                    else
                    {
                        rec.ReadText = o.Text;
                        VinCheckResult v = VinValidator.Validate(o.Text, m_Settings.CheckYearCode, summary.RuleMode);
                        rec.VinCode = v.Code;
                        rec.Outcome = v.IsOk ? RecognitionOutcome.Correct : RecognitionOutcome.Wrong;
                        rec.Reason = v.Reason;
                        if (v.IsOk)
                            Log.Info(string.Format("[{0}/{1}] {2} → {3}（{4}，{5} ms）", rec.Index, total, rec.FileName, v.Code, v.Reason, rec.TotalMs));
                        else
                            Log.Warn(string.Format("[{0}/{1}] {2} → '{3}' {4}（{5} ms）", rec.Index, total, rec.FileName, o.Text, v.Reason, rec.TotalMs));
                    }

                    m_Records.Add(rec);
                    Action<RecognitionRecord> item = ItemCompleted;
                    if (item != null) item(rec);
                    Action<int, int> prog = Progress;
                    if (prog != null) prog(i + 1, total);
                    Status(string.Format(CultureInfo.InvariantCulture, "正在识别 {0}/{1}：{2}", i + 1, total, rec.FileName));
                }

                summary.EndTime = DateTime.Now;
                summary.TotalMs = (long)(summary.EndTime - startRec).TotalMilliseconds;
            }

            BuildSummary(summary);
            WriteResult(summary);
            Summary = summary;
            RaiseFinished(summary);
        }

        void RaiseFinished(RecognitionSummary s)
        {
            Log.Info(s == null
                ? "VIDI 识别未完成：" + Error
                : string.Format("VIDI 识别完成：{0}；结果文件：{1}", s.BriefText, string.IsNullOrEmpty(s.OutputFile) ? "（未生成：" + s.OutputError + "）" : s.OutputFile));
            Action<RecognitionSummary> h = Finished;
            if (h != null) h(s);
        }

        /// <summary>统计各组合并给出推荐</summary>
        void BuildSummary(RecognitionSummary s)
        {
            double sumMs = 0;
            foreach (RecognitionRecord r in m_Records)
            {
                s.Total++;
                switch (r.Outcome)
                {
                    case RecognitionOutcome.Correct: s.Correct++; break;
                    case RecognitionOutcome.Wrong: s.Wrong++; break;
                    case RecognitionOutcome.ReadFailed: s.ReadFail++; break;
                    default: s.Error++; break;
                }
                if (!r.Gain.HasValue || !r.Exposure.HasValue) s.Unparsed++;
                sumMs += r.TotalMs;
                if (r.TotalMs > s.MaxMs) s.MaxMs = r.TotalMs;
            }
            s.AvgMs = s.Total > 0 ? sumMs / s.Total : 0;
            // 全部图片均无增益/曝光 → 外部来源（非本软件采样输出），只保留表1结果
            s.ExternalSource = s.Total > 0 && s.Unparsed == s.Total;

            // 按「增益 × 曝光」分组（聚合与排序见 AggregateCombos，界面实时表也复用它）
            List<ComboStat> combos = AggregateCombos(m_Records);
            s.Combos = combos;

            // 推荐：与最高正确率并列的全部组合
            s.Recommended.Clear();
            foreach (ComboStat c in combos) if (c.Recommended) s.Recommended.Add(c);
            s.RecommendationText = BuildRecommendationText(combos, s.Unparsed, s.Total);
        }

        /// <summary>
        /// 按「增益 × 曝光」聚合并排序（ Recommended 标记需调用方按最高正确率自行置位）。
        /// 排序：正确率降序 → 读取失败数升序 → 平均耗时升序 → 曝光升序（便于查看）。
        /// 未能解析出增益/曝光的记录不计入。识别进行中界面刷新表 2 时也调用本方法。
        /// </summary>
        public static List<ComboStat> AggregateCombos(IEnumerable<RecognitionRecord> records)
        {
            Dictionary<string, ComboStat> groups = new Dictionary<string, ComboStat>();
            foreach (RecognitionRecord r in records)
            {
                if (!r.Gain.HasValue || !r.Exposure.HasValue) continue;
                string key = r.Gain.Value.ToString("R", CultureInfo.InvariantCulture) + "|" + r.Exposure.Value.ToString("R", CultureInfo.InvariantCulture);
                ComboStat c;
                if (!groups.TryGetValue(key, out c))
                {
                    c = new ComboStat { Gain = r.Gain.Value, Exposure = r.Exposure.Value };
                    groups[key] = c;
                }
                c.Total++;
                if (r.Outcome == RecognitionOutcome.Correct) c.Correct++;
                else if (r.Outcome == RecognitionOutcome.Wrong) c.Wrong++;
                else c.ReadFail++;
                c.AvgMs += r.TotalMs;
            }
            List<ComboStat> combos = new List<ComboStat>(groups.Values);
            foreach (ComboStat c in combos) c.AvgMs = c.Total > 0 ? c.AvgMs / c.Total : 0;
            combos.Sort((a, b) =>
            {
                int cmp = b.CorrectRate.CompareTo(a.CorrectRate);
                if (cmp != 0) return cmp;
                cmp = a.ReadFail.CompareTo(b.ReadFail);
                if (cmp != 0) return cmp;
                cmp = a.AvgMs.CompareTo(b.AvgMs);
                if (cmp != 0) return cmp;
                return a.Exposure.CompareTo(b.Exposure);
            });
            return combos;
        }

        /// <summary>推荐结论文本：与最高正确率并列的全部组合</summary>
        public static string BuildRecommendationText(List<ComboStat> combos, int unparsed, int total)
        {
            List<ComboStat> recommended = new List<ComboStat>();
            foreach (ComboStat c in combos) c.Recommended = false;
            if (combos.Count > 0)
            {
                double best = combos[0].CorrectRate;
                // 没有任何组合正确识别时不给推荐（否则会输出「N 组并列，正确率 0%」误导使用者），
                // 并按「全部读不出 / 全部判错 / 混合」给出排查方向
                if (best <= 0)
                {
                    int wrong = 0, comboTotal = 0;
                    foreach (ComboStat c in combos) { wrong += c.Wrong; comboTotal += c.Total; }
                    string detail = wrong == 0
                        ? "全部读取失败：请确认画面中有 VIN、模型与车型匹配，或调整增益/曝光范围。"
                        : wrong == comboTotal
                            ? "全部读出但未通过 VIN 校验：请检查 VIN 规则设置（年份码规则 / 是否检查年份码）。"
                            : "均未通过：部分读取失败、部分未通过 VIN 校验。";
                    return "没有正确识别的组合（最高正确率 0.0%），不给出推荐。" + detail;
                }
                foreach (ComboStat c in combos)
                    if (Math.Abs(c.CorrectRate - best) < 1e-9) { c.Recommended = true; recommended.Add(c); }
                string pct = (best * 100).ToString("0.0", CultureInfo.InvariantCulture);
                if (recommended.Count == 1)
                    return string.Format(CultureInfo.InvariantCulture, "推荐：{0}（正确率 {1}%，共 {2} 张）", recommended[0].ComboText, pct, recommended[0].Total);
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < recommended.Count; i++)
                {
                    if (i > 0) sb.Append("；");
                    sb.Append(recommended[i].ComboText).Append("（").Append(recommended[i].Total).Append(" 张）");
                }
                return "推荐（" + recommended.Count + " 组并列，正确率 " + pct + "%）：" + sb + " —— 多组均可，建议取曝光居中的一组";
            }
            return total == 0
                ? "文件夹内没有可识别的图片，无法给出推荐"
                : "未能从「采样清单.csv」或文件名解析出增益/曝光，无法给出推荐";
        }

        /// <summary>外部来源（非本软件采样输出）时的提示文本</summary>
        public static string ExternalSourceText()
        {
            return "图片来源非本软件输出：缺少曝光/增益信息，仅保留表1 V码检验结果（增益/曝光列以「--」代替），无组合统计与推荐。";
        }

        void WriteResult(RecognitionSummary s)
        {
            try
            {
                string dir = AppPaths.EnsureRecognitionDirectories();
                string name = "识别结果_" + Sanitize(s.FolderName) + "_" + s.EndTime.ToString("yyyyMMdd_HHmmss") + ".xlsx";
                s.OutputFile = Path.Combine(dir, name);
                ResultWorkbook.Write(s, m_Records, s.OutputFile);
                Log.Info("识别结果已生成：" + s.OutputFile);
            }
            catch (Exception ex)
            {
                s.OutputFile = string.Empty;
                s.OutputError = ex.GetType().Name + "：" + ex.Message;
                Log.Error("识别结果文件生成失败：" + s.OutputError);
            }
        }

        // ---------------- 参数解析 ----------------

        static readonly Regex FileNamePattern = new Regex(@"-(\d+(?:_\d+)?)us-(\d+(?:_\d+)?)dB", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>读取同目录「采样清单.csv」：文件名 → 实际(或计划) 增益/曝光</summary>
        static Dictionary<string, KeyValuePair<double, double>> LoadManifest(string folder)
        {
            Dictionary<string, KeyValuePair<double, double>> map = new Dictionary<string, KeyValuePair<double, double>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string csv = Path.Combine(folder, "采样清单.csv");
                if (!File.Exists(csv)) return map;
                string[] lines = File.ReadAllLines(csv, Encoding.UTF8);
                if (lines.Length < 2) return map;
                string[] head = SplitCsv(lines[0]);
                int iGainA = -1, iExpA = -1, iGainP = -1, iExpP = -1, iFile = -1;
                for (int i = 0; i < head.Length; i++)
                {
                    string h = head[i].Trim().TrimStart('\uFEFF');
                    if (h == "实际增益dB") iGainA = i; else if (h == "实际曝光us") iExpA = i;
                    else if (h == "计划增益dB") iGainP = i; else if (h == "计划曝光us") iExpP = i;
                    else if (h == "文件名") iFile = i;
                }
                if (iFile < 0) return map;
                for (int n = 1; n < lines.Length; n++)
                {
                    if (string.IsNullOrWhiteSpace(lines[n])) continue;
                    string[] col = SplitCsv(lines[n]);
                    if (col.Length <= iFile) continue;
                    double g, e;
                    bool okG = TryPick(col, iGainA, iGainP, out g);
                    bool okE = TryPick(col, iExpA, iExpP, out e);
                    if (okG && okE) map[col[iFile].Trim()] = new KeyValuePair<double, double>(g, e);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取采样清单失败（改用文件名解析参数）：" + ex.Message);
            }
            return map;
        }

        static bool TryPick(string[] col, int primary, int fallback, out double value)
        {
            value = 0;
            if (primary >= 0 && primary < col.Length && NumTry(col[primary], out value)) return true;
            if (fallback >= 0 && fallback < col.Length && NumTry(col[fallback], out value)) return true;
            return false;
        }

        static bool NumTry(string s, out double v)
        {
            return double.TryParse((s ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v >= 0;
        }

        /// <summary>简单 CSV 拆分（采样清单无引号字段；说明列即使含逗号也不影响前面的参数列）</summary>
        static string[] SplitCsv(string line)
        {
            return line.Split(',');
        }

        static void ParseParams(RecognitionRecord rec, Dictionary<string, KeyValuePair<double, double>> csv)
        {
            KeyValuePair<double, double> kv;
            if (csv.TryGetValue(rec.FileName, out kv))
            {
                rec.Gain = kv.Key;
                rec.Exposure = kv.Value;
                rec.ParamSource = "采样清单";
                return;
            }
            Match m = FileNamePattern.Match(rec.FileName);
            if (m.Success)
            {
                rec.Exposure = ParseNum(m.Groups[1].Value);
                rec.Gain = ParseNum(m.Groups[2].Value);
                rec.ParamSource = "文件名";
            }
        }

        static double ParseNum(string s)
        {
            double v;
            if (double.TryParse(s.Replace('_', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
            return 0;
        }

        static string Num(double? v)
        {
            return v.HasValue ? v.Value.ToString("0.###", CultureInfo.InvariantCulture) : "-";
        }

        static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            int i = s.IndexOfAny(new[] { '\r', '\n' });
            return i < 0 ? s : s.Substring(0, i);
        }

        static string Sanitize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "未命名";
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s;
        }
    }
}
