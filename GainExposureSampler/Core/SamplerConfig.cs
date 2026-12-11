// ============================================================
// 文件：SamplerConfig.cs
// 模块：Core（采样配置）
// 说明：采样工具的参数实体与 JSON 持久化：增益/曝光上下限与步进、拍照间隔、
//       保存路径、输出格式、相机序列号等；保存到「运行资料\Configurations\
//       SamplerConfigurations.json」，保存前自动备份旧配置。
// ============================================================
using GainExposureSampler.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GainExposureSampler.Core
{
    /// <summary>
    /// 采样配置实体（单台相机的采样任务参数）
    /// </summary>
    public class SamplerConfig
    {
        /// <summary>配置文件完整路径</summary>
        public static readonly string ConfigFilePath = Path.Combine(AppPaths.Info.ConfigDirectory, "SamplerConfigurations.json");

        /// <summary>任务名（用于子目录名，留空则用时间）</summary>
        public string TaskName { get; set; } = "采样任务";
        /// <summary>目标相机序列号</summary>
        public string CameraSerialNumber { get; set; } = string.Empty;
        /// <summary>目标相机型号（仅记录展示）</summary>
        public string CameraModel { get; set; } = string.Empty;

        /// <summary>最小曝光（μs，与相机 SDK 原生单位一致）</summary>
        public double MinExposure { get; set; } = 1000.0;
        /// <summary>最大曝光（μs）</summary>
        public double MaxExposure { get; set; } = 20000.0;
        /// <summary>曝光步进（μs）</summary>
        public double ExposureStep { get; set; } = 1000.0;

        /// <summary>最小增益（dB）</summary>
        public double MinGain { get; set; } = 0.0;
        /// <summary>最大增益（dB）</summary>
        public double MaxGain { get; set; } = 18.0;
        /// <summary>增益步进（dB）</summary>
        public double GainStep { get; set; } = 3.0;

        /// <summary>拍照间隔（ms）：同一增益/曝光组合两次拍照之间的等待时间</summary>
        public int CaptureIntervalMs { get; set; } = 500;
        /// <summary>参数下发后的稳定延时（ms）：曝光/增益写入相机后到触发之间的等待</summary>
        public int ParameterSettleMs { get; set; } = 50;
        /// <summary>单张取图超时（ms）</summary>
        public int GrabTimeoutMs { get; set; } = 3000;

        /// <summary>
        /// 图片保存根路径。2026-12-07 起固定为 运行资料\采样图片（程序受信任目录），
        /// 不再提供自定义路径功能（自定义路径会被安全软件拦截导致移动失败）。
        /// 保留字段仅为兼容旧配置文件反序列化，文件中的旧值一律被覆盖。
        /// </summary>
        public string SavePath { get; set; } = AppPaths.Info.ImageDirectory;
        /// <summary>输出图片格式</summary>
        public OutputImageFormat ImageFormat { get; set; } = OutputImageFormat.Bmp;
        /// <summary>JPEG 质量（ImageFormat=Jpeg 时生效，50~99）</summary>
        public int JpegQuality { get; set; } = 95;

        /// <summary>每个组合拍照张数（同一增益/曝光重复拍几张）</summary>
        public int CaptureCountPerCombo { get; set; } = 1;
        /// <summary>遍历顺序：true=增益外层（每个增益下遍历全部曝光），false=曝光外层</summary>
        public bool GainFirstOrder { get; set; } = true;
        /// <summary>触发方式："Continuous"=连续采集丢弃旧帧，"Software"=软触发</summary>
        public string TriggerMode { get; set; } = "Software";
        /// <summary>
        /// 图像输出通道（对应 ImageChannelMode 枚举值，0=彩色原样）。
        /// 彩色相机可选 灰度/R/G/B 单通道；黑白相机固定原样（该值被忽略）。
        /// </summary>
        public int ImageChannelIndex { get; set; } = 0;
        /// <summary>是否在文件名中写入实际回读的曝光/增益值</summary>
        public bool UseActualValueInFileName { get; set; } = true;
        /// <summary>磁盘剩余空间低于该值(MB)时自动停止；0=不检查</summary>
        public int MinFreeDiskMB { get; set; } = 1024;

        /// <summary>
        /// 曝光单位标记（恒为 μs，与相机 SDK 原生单位一致）。
        /// 仅作配置版本标识用：2026-12-03 起软件统一用 μs，旧版 ms 配置不会自动换算
        /// （自动换算易与用户手填的 μs 值混淆），如沿用旧文件请手动把曝光三项 ×1000。
        /// </summary>
        public bool ExposureUnitUs { get; set; } = true;

        /// <summary>配置生成时间（写盘时刷新）</summary>
        public string UpdateTime { get; set; } = string.Empty;

        /// <summary>
        /// 生成默认配置（曝光 1000~20000μs 步进 1000μs，增益 0~18dB 步进 3dB）
        /// </summary>
        public static SamplerConfig CreateDefault()
        {
            SamplerConfig c = new SamplerConfig();
            c.UpdateTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            return c;
        }

        /// <summary>
        /// 从 JSON 加载配置；文件不存在或解析失败时返回默认配置。
        /// </summary>
        public static SamplerConfig Load()
        {
            try
            {
                if (File.Exists(ConfigFilePath))
                {
                    SamplerConfig c = Sunny.UI.Json.DeserializeFromFile<SamplerConfig>(ConfigFilePath, Encoding.UTF8);
                    if (c != null)
                    {
                        // 自定义存图路径：为空时回退到默认存图路径
                        if (string.IsNullOrWhiteSpace(c.SavePath)) c.SavePath = AppPaths.Info.ImageDirectory;
                        return c;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取配置文件失败，使用默认配置：" + ex.Message);
            }
            SamplerConfig def = CreateDefault();
            def.Save();
            Log.Info("已生成默认配置文件：" + ConfigFilePath);
            return def;
        }

        /// <summary>
        /// 保存配置到 JSON（旧文件先移入 Configurations\备份）
        /// </summary>
        public void Save()
        {
            try
            {
                UpdateTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                string dir = Path.GetDirectoryName(ConfigFilePath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(ConfigFilePath))
                {
                    string backupDir = Path.Combine(dir, "备份");
                    if (!Directory.Exists(backupDir)) Directory.CreateDirectory(backupDir);
                    string backup = Path.Combine(backupDir, "SamplerConfigurations" + DateTime.Now.ToString("_yyyy_MM_dd_HH_mm_ss_ffff") + ".json");
                    File.Move(ConfigFilePath, backup);
                }
                Sunny.UI.Json.SerializeToFile(this, ConfigFilePath, Encoding.UTF8);
                Log.Info("配置保存完成：" + ConfigFilePath);
            }
            catch (Exception ex)
            {
                Log.Error("配置保存失败：" + ex.Message);
            }
        }

        /// <summary>
        /// 校验参数合法性。
        /// </summary>
        /// <param name="message">错误说明</param>
        public bool Validate(out string message)
        {
            if (ExposureStep <= 0) { message = "曝光步进必须大于 0"; return false; }
            if (GainStep <= 0) { message = "增益步进必须大于 0"; return false; }
            if (MinExposure <= 0) { message = "最小曝光必须大于 0（μs）"; return false; }
            if (MaxExposure < MinExposure) { message = "最大曝光不能小于最小曝光"; return false; }
            if (MinGain < 0) { message = "最小增益不能为负"; return false; }
            if (MaxGain < MinGain) { message = "最大增益不能小于最小增益"; return false; }
            if (CaptureIntervalMs < 0) { message = "拍照间隔不能为负"; return false; }
            if (ParameterSettleMs < 0) { message = "参数稳定延时不能为负"; return false; }
            if (GrabTimeoutMs < 100) { message = "取图超时必须不小于 100ms"; return false; }
            if (CaptureCountPerCombo < 1) { message = "每组拍照张数必须不小于 1"; return false; }
            // 保存路径已固定为受信任目录（AppPaths.ImageDirectory），无需再校验用户填写路径
            message = string.Empty;
            return true;
        }

        /// <summary>
        /// 列出本次配置将要拍摄的曝光值序列（μs，含上限截断）
        /// </summary>
        public List<double> ExposureValues()
        {
            return BuildSequence(MinExposure, MaxExposure, ExposureStep);
        }

        /// <summary>
        /// 列出本次配置将要拍摄的增益值序列（dB，含上限截断）
        /// </summary>
        public List<double> GainValues()
        {
            return BuildSequence(MinGain, MaxGain, GainStep);
        }

        /// <summary>
        /// 按起点/上限/步长构建序列：包含上限值（末项不超过 Max），浮点误差按 1e-6 归整
        /// </summary>
        static List<double> BuildSequence(double min, double max, double step)
        {
            List<double> list = new List<double>();
            if (step <= 0 || max < min) { if (max >= min) list.Add(Math.Round(min, 6)); return list; }
            double v = min;
            int guard = 0;
            while (v < max - 1e-6 && guard < 100000)
            {
                list.Add(Math.Round(v, 6));
                v += step;
                guard++;
            }
            list.Add(Math.Round(max, 6));
            return list;
        }

        /// <summary>
        /// 计划拍摄的总张数（增益数 × 曝光数 × 每组张数）
        /// </summary>
        public int PlannedCount()
        {
            int g = GainValues().Count;
            int e = ExposureValues().Count;
            if (g == 0 || e == 0) return 0;
            return g * e * Math.Max(1, CaptureCountPerCombo);
        }

        /// <summary>
        /// 预估耗时（分钟）：每张 ≈ 稳定延时 + 间隔 + 平均取图(约 100ms)
        /// </summary>
        public double EstimatedMinutes()
        {
            int n = PlannedCount();
            if (n == 0) return 0;
            double per = ParameterSettleMs + CaptureIntervalMs + 100.0;
            return n * per / 60000.0;
        }
    }
}
