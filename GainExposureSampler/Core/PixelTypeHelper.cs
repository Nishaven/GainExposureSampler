// ============================================================
// 文件：PixelTypeHelper.cs
// 模块：Core（像素格式工具）
// 说明：海康像素格式枚举的文本名、Mono8 判定，以及界面输出格式到
//       SDK 保存类型枚举的映射。
// ============================================================
using System;
using static MvCamCtrl.NET.MyCamera;

namespace GainExposureSampler.Core
{
    /// <summary>采样图片输出格式</summary>
    public enum OutputImageFormat
    {
        /// <summary>BMP 无损位图</summary>
        Bmp = 0,
        /// <summary>PNG 无损压缩</summary>
        Png,
        /// <summary>JPEG 有损压缩（可选质量）</summary>
        Jpeg,
        /// <summary>TIFF</summary>
        Tiff
    }

    /// <summary>
    /// 像素格式工具
    /// </summary>
    public static class PixelTypeHelper
    {
        /// <summary>像素格式枚举转可读名</summary>
        public static string Name(MvGvspPixelType type)
        {
            try { return type.ToString().Replace("PixelType_Gvsp_", ""); }
            catch { return "0x" + ((int)type).ToString("X8"); }
        }

        /// <summary>是否为 Mono8（可直接建 8 位索引位图）</summary>
        public static bool IsMono8(MvGvspPixelType type)
        {
            return type == MvGvspPixelType.PixelType_Gvsp_Mono8;
        }

        /// <summary>
        /// 是否为彩色像素格式（Bayer / YUV / RGB / YCoCg 系列）。
        /// 用于打开相机时按规格识别彩色/黑白，决定通道选择是否可用。
        /// </summary>
        public static bool IsColor(MvGvspPixelType type)
        {
            string name = Name(type);
            return name.IndexOf("Bayer", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("Yuv", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("RGB", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("YCoCg", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>界面输出格式 → SDK 保存类型</summary>
        public static MV_SAVE_IAMGE_TYPE ToSaveType(OutputImageFormat format)
        {
            switch (format)
            {
                case OutputImageFormat.Bmp: return MV_SAVE_IAMGE_TYPE.MV_Image_Bmp;
                case OutputImageFormat.Png: return MV_SAVE_IAMGE_TYPE.MV_Image_Png;
                case OutputImageFormat.Jpeg: return MV_SAVE_IAMGE_TYPE.MV_Image_Jpeg;
                case OutputImageFormat.Tiff: return MV_SAVE_IAMGE_TYPE.MV_Image_Tif;
                default: return MV_SAVE_IAMGE_TYPE.MV_Image_Bmp;
            }
        }

        /// <summary>界面输出格式 → 文件扩展名</summary>
        public static string Extension(OutputImageFormat format)
        {
            switch (format)
            {
                case OutputImageFormat.Bmp: return ".bmp";
                case OutputImageFormat.Png: return ".png";
                case OutputImageFormat.Jpeg: return ".jpg";
                case OutputImageFormat.Tiff: return ".tif";
                default: return ".bmp";
            }
        }
    }
}
