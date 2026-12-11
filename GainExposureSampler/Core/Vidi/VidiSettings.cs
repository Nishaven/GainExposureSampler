// ============================================================
// 文件：VidiSettings.cs
// 模块：Core/Vidi（识别设置）
// 说明：VIDI 识别功能的轻量设置，保存到「运行资料\Configurations\VidiSettings.json」：
//       上次使用的模型路径、上次选择的文件夹、可选的 ViDi 运行库目录覆盖、是否检查年份码。
//       仅识别窗口与命令行 --recognize 读写，与采样配置（SamplerConfig）互不影响。
// ============================================================
using GainExposureSampler.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GainExposureSampler.Core.Vidi
{
    /// <summary>VIDI 识别设置</summary>
    public sealed class VidiSettings
    {
        /// <summary>设置文件完整路径</summary>
        public static readonly string SettingsFilePath = Path.Combine(AppPaths.Info.ConfigDirectory, "VidiSettings.json");

        /// <summary>上次使用的模型文件（.vrws）完整路径；为空则用默认模型</summary>
        public string LastModelPath { get; set; } = string.Empty;
        /// <summary>上次选择的采样文件夹名（位于 运行资料\采样图片 下）</summary>
        public string LastFolderName { get; set; } = string.Empty;
        /// <summary>
        /// ViDi 托管程序集目录覆盖（内含 ViDi.NET.dll / ViDi.NET.Local.dll）。
        /// 留空则自动探测 VisionPro Deep Learning 安装目录；非默认安装位置时在此填写。
        /// </summary>
        public string RuntimeDirectory { get; set; } = string.Empty;
        /// <summary>是否检查 VIN 年份码（产线默认开启；样件车龄超出窗口时识别会被判否）</summary>
        public bool CheckYearCode { get; set; } = true;
        /// <summary>
        /// VIN 年份码规则："standard"=国标（第 10 位 + 标准码表，默认）；"reference"=参考工程原样（第 11 位）。
        /// 存字符串而非枚举，避免日后枚举改名导致旧设置文件反序列化失败。
        /// </summary>
        public string VinRule { get; set; } = "standard";

        /// <summary>年份码规则枚举（未知值按国标处理）。不做成属性，避免被序列化成只读的枚举数字</summary>
        public VinRuleMode GetRuleMode()
        {
            return string.Equals(VinRule, "reference", StringComparison.OrdinalIgnoreCase) ? VinRuleMode.Reference : VinRuleMode.Standard;
        }

        /// <summary>写回规则枚举（保存 "standard" / "reference" 字符串）</summary>
        public void SetRuleMode(VinRuleMode mode)
        {
            VinRule = mode == VinRuleMode.Reference ? "reference" : "standard";
        }
        /// <summary>设置生成时间（写盘时刷新）</summary>
        public string UpdateTime { get; set; } = string.Empty;

        // ---------------- 模型定位 ----------------

        /// <summary>
        /// 参考工程自带的测试模型（用户指定：测试阶段暂时使用
        /// 参考工程\SmartVisionSystem\bin\x64\CameraVisionTool\VINCodeCamera6\VINCodeCamera6.vrws）。
        /// 正式模型请放入「运行资料\VIDI模型」，存在时优先于本测试模型。
        /// </summary>
        public static string FindTestModel()
        {
            try
            {
                string p = Path.GetFullPath(Path.Combine(AppPaths.Info.DataRoot, "..",
                    "参考工程", "SmartVisionSystem", "bin", "x64", "CameraVisionTool", "VINCodeCamera6", "VINCodeCamera6.vrws"));
                return File.Exists(p) ? p : null;
            }
            catch { return null; }
        }

        /// <summary>列出「运行资料\VIDI模型」下的全部 .vrws（按文件名排序）</summary>
        public static List<string> ListModelDirectory()
        {
            List<string> list = new List<string>();
            try
            {
                string dir = AppPaths.Info.VidiModelDirectory;
                if (Directory.Exists(dir))
                    foreach (string f in Directory.GetFiles(dir, "*.vrws")) list.Add(f);
                list.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                Log.Warn("枚举 VIDI 模型目录失败：" + ex.Message);
            }
            return list;
        }

        /// <summary>
        /// 解析默认模型：上次使用且仍存在 → 「运行资料\VIDI模型」下第一个 → 测试模型；都没有返回 null。
        /// </summary>
        public static string ResolveDefaultModel(string lastModelPath)
        {
            if (!string.IsNullOrEmpty(lastModelPath) && File.Exists(lastModelPath)) return lastModelPath;
            List<string> own = ListModelDirectory();
            if (own.Count > 0) return own[0];
            return FindTestModel();
        }

        /// <summary>从 JSON 加载；文件不存在或解析失败时返回默认设置</summary>
        public static VidiSettings Load()
        {
            try
            {
                if (File.Exists(SettingsFilePath))
                {
                    VidiSettings s = Sunny.UI.Json.DeserializeFromFile<VidiSettings>(SettingsFilePath, Encoding.UTF8);
                    if (s != null) return s;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取 VIDI 设置失败，使用默认设置：" + ex.Message);
            }
            return new VidiSettings();
        }

        /// <summary>保存到 JSON（尽力而为，失败只记日志）</summary>
        public void Save()
        {
            try
            {
                UpdateTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                string dir = Path.GetDirectoryName(SettingsFilePath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                Sunny.UI.Json.SerializeToFile(this, SettingsFilePath, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                Log.Warn("VIDI 设置保存失败：" + ex.Message);
            }
        }
    }
}
