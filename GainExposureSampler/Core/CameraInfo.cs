// ============================================================
// 文件：CameraInfo.cs
// 模块：Core（相机信息实体）
// 说明：一次设备枚举的结果项，保存界面展示与后续打开设备所需的
//       传输层类型、序列号、型号、IP 等信息（不持有 SDK 句柄）。
// ============================================================
using System;
using MvCamCtrl.NET;

namespace GainExposureSampler.Core
{
    /// <summary>相机连接类型</summary>
    public enum CameraLinkType
    {
        /// <summary>未知</summary>
        Unknown = 0,
        /// <summary>GigE 千兆网相机</summary>
        GigE,
        /// <summary>USB3 Vision 相机</summary>
        USB3,
        /// <summary>Camera Link 相机</summary>
        CameraLink,
        /// <summary>GenTL 设备</summary>
        GenTL
    }

    /// <summary>
    /// 相机信息实体：枚举阶段的显示数据 + 打开设备所需的信息
    /// </summary>
    public class CameraInfo
    {
        /// <summary>设备在枚举列表中的序号</summary>
        public int Index { get; set; }
        /// <summary>连接类型</summary>
        public CameraLinkType LinkType { get; set; } = CameraLinkType.Unknown;
        /// <summary>序列号（唯一标识，配置按此匹配）</summary>
        public string SerialNumber { get; set; } = string.Empty;
        /// <summary>用户自定义名</summary>
        public string UserDefinedName { get; set; } = string.Empty;
        /// <summary>厂商名</summary>
        public string Manufacturer { get; set; } = string.Empty;
        /// <summary>型号</summary>
        public string Model { get; set; } = string.Empty;
        /// <summary>设备版本 / 固件版本</summary>
        public string DeviceVersion { get; set; } = string.Empty;
        /// <summary>IP 地址（仅 GigE）</summary>
        public string IpAddress { get; set; } = string.Empty;
        /// <summary>当前像素格式（打开设备后刷新）</summary>
        public string PixelFormat { get; set; } = string.Empty;
        /// <summary>图像宽（打开设备后刷新）</summary>
        public int Width { get; set; }
        /// <summary>图像高（打开设备后刷新）</summary>
        public int Height { get; set; }
        /// <summary>SDK 传输层掩码（MV_GIGE_DEVICE 等，打开设备时使用）</summary>
        public UInt32 TLayerType { get; set; }
        /// <summary>枚举得到的设备信息结构（打开设备时使用）</summary>
        public MyCamera.MV_CC_DEVICE_INFO DeviceInfo;

        /// <summary>连接类型中文名</summary>
        public string LinkTypeText
        {
            get
            {
                switch (LinkType)
                {
                    case CameraLinkType.GigE: return "GigE";
                    case CameraLinkType.USB3: return "USB3";
                    case CameraLinkType.CameraLink: return "CameraLink";
                    case CameraLinkType.GenTL: return "GenTL";
                    default: return "未知";
                }
            }
        }

        /// <summary>界面显示名：型号 + 序列号</summary>
        public string DisplayName
        {
            get
            {
                string name = string.IsNullOrEmpty(UserDefinedName) ? Model : UserDefinedName;
                if (string.IsNullOrEmpty(name)) name = "相机" + Index;
                return string.IsNullOrEmpty(SerialNumber) ? name : name + " [" + SerialNumber + "]";
            }
        }

        public override string ToString()
        {
            return DisplayName;
        }
    }
}
