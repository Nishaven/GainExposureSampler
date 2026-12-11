// ============================================================
// 文件：VidiRecognizer.Stub.cs
// 模块：Core/Vidi（ViDi 运行时封装 —— 占位实现）
// 说明：当编译机未安装 VisionPro Deep Learning（找不到 ViDi.NET.*.dll）时，
//       csproj 会排除 VidiRecognizer.cs 而编译本文件，保证采样功能照常可编译、可运行；
//       仅「VIDI 识别」在运行时提示不可用。本文件的公开签名与正式实现保持一致。
// ============================================================
using System;
using System.Collections.Generic;

namespace GainExposureSampler.Core.Vidi
{
    /// <summary>工作区内一个 Stream 的描述（不含 ViDi 类型，供界面展示）</summary>
    public sealed class VidiStreamInfo
    {
        /// <summary>Stream 名称</summary>
        public string Name = string.Empty;
        /// <summary>Stream 内全部工具名</summary>
        public List<string> Tools = new List<string>();
        /// <summary>是否存在 Blue-Read 读码工具</summary>
        public bool HasReadTool;
        /// <summary>实际使用的读码工具名（无则空）</summary>
        public string ReadToolName = string.Empty;
    }

    /// <summary>单张图的读出结果（未经 VIN 校验）</summary>
    public sealed class ReadOutcome
    {
        /// <summary>是否读出唯一字符串</summary>
        public bool Read;
        /// <summary>读出的字符串</summary>
        public string Text = string.Empty;
        /// <summary>全部视图的匹配串</summary>
        public string AllTexts = string.Empty;
        /// <summary>匹配数</summary>
        public int MatchCount;
        /// <summary>产生该结果的 Stream 名</summary>
        public string StreamName = string.Empty;
        /// <summary>读图耗时 ms</summary>
        public long LoadMs;
        /// <summary>推理耗时 ms</summary>
        public long ProcessMs;
        /// <summary>异常信息</summary>
        public string Error = string.Empty;

        /// <summary>读图 + 推理总耗时</summary>
        public long TotalMs { get { return LoadMs + ProcessMs; } }
    }

    /// <summary>ViDi 运行时封装（占位：本构建未包含 ViDi 运行库）</summary>
    public sealed class VidiRecognizer : IDisposable
    {
        /// <summary>模型文件完整路径</summary>
        public string ModelPath { get; private set; } = string.Empty;
        /// <summary>模型名</summary>
        public string ModelName { get; private set; } = string.Empty;
        /// <summary>计算设备名</summary>
        public string ComputeDeviceName { get; private set; } = string.Empty;
        /// <summary>运行时创建耗时 ms</summary>
        public long RuntimeCreateMs { get; private set; }
        /// <summary>模型加载耗时 ms</summary>
        public long ModelLoadMs { get; private set; }
        /// <summary>工作区内 Stream 描述</summary>
        public IReadOnlyList<VidiStreamInfo> Streams { get { return new List<VidiStreamInfo>(); } }
        /// <summary>参与识别的 Stream 数</summary>
        public int ActiveStreamCount { get { return 0; } }

        /// <summary>占位实现：始终返回 false</summary>
        public static bool TryCreate(string modelPath, Action<string> progress, out VidiRecognizer recognizer, out string error)
        {
            recognizer = null;
            error = "本程序在未安装 Cognex VisionPro Deep Learning 的机器上编译，未包含 ViDi 运行库。\r\n" +
                    "请在已安装 ViDi 2.x 的机器上重新编译（或用 -p:VidiDir=<安装目录> 指定）后再使用识别功能。";
            return false;
        }

        /// <summary>占位实现：返回错误结果</summary>
        public ReadOutcome Recognize(string imagePath)
        {
            ReadOutcome o = new ReadOutcome();
            o.Error = "本构建未包含 ViDi 运行库";
            return o;
        }

        /// <summary>无资源可释放</summary>
        public void Dispose() { }
    }
}
