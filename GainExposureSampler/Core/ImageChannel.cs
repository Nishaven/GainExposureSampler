// ============================================================
// 文件：ImageChannel.cs
// 模块：Core（图像通道模式）
// 说明：图像输出通道选择：彩色相机可按「彩色原样 / 灰度 / R/G/B 单通道」
//       输出；黑白相机仅按原生灰度输出。批量采样存图与持续软触发预览共用。
// ============================================================
using System;

namespace GainExposureSampler.Core
{
    /// <summary>图像通道输出模式</summary>
    public enum ImageChannelMode
    {
        /// <summary>彩色原样（黑白相机即原生灰度，默认）</summary>
        Color = 0,
        /// <summary>彩色转灰度（亮度加权 0.299R + 0.587G + 0.114B）</summary>
        Gray = 1,
        /// <summary>红通道单色图</summary>
        Red = 2,
        /// <summary>绿通道单色图</summary>
        Green = 3,
        /// <summary>蓝通道单色图</summary>
        Blue = 4
    }

    /// <summary>通道模式与界面下拉项 / 文件名后缀的映射</summary>
    public static class ImageChannelModeText
    {
        /// <summary>界面下拉项文本（顺序与 ImageChannelMode 枚举一致）</summary>
        public static readonly string[] Items =
        {
            "彩色原样",
            "灰度",
            "红通道 R",
            "绿通道 G",
            "蓝通道 B"
        };

        /// <summary>文件名后缀（用于区分同一帧的不同通道输出）</summary>
        public static string Suffix(ImageChannelMode mode)
        {
            switch (mode)
            {
                case ImageChannelMode.Gray: return "_Gray";
                case ImageChannelMode.Red: return "_R";
                case ImageChannelMode.Green: return "_G";
                case ImageChannelMode.Blue: return "_B";
                default: return string.Empty;
            }
        }

        /// <summary>说明文本（清单/日志用）</summary>
        public static string Note(ImageChannelMode mode)
        {
            switch (mode)
            {
                case ImageChannelMode.Gray: return "灰度";
                case ImageChannelMode.Red: return "红通道";
                case ImageChannelMode.Green: return "绿通道";
                case ImageChannelMode.Blue: return "蓝通道";
                default: return "原样";
            }
        }

        /// <summary>下拉索引 → 模式（越界归一到彩色）</summary>
        public static ImageChannelMode FromIndex(int index)
        {
            if (index >= 0 && index < Items.Length) return (ImageChannelMode)index;
            return ImageChannelMode.Color;
        }
    }
}
