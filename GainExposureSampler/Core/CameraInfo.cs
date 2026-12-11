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
        /// <summary>子网掩码（仅 GigE，来自相机网络配置）</summary>
        public string SubNetMask { get; set; } = string.Empty;
        /// <summary>网关（仅 GigE，来自相机网络配置）</summary>
        public string Gateway { get; set; } = string.Empty;
        /// <summary>设备 MAC 物理地址（来自设备信息结构）</summary>
        public string MacAddress { get; set; } = string.Empty;
        /// <summary>
        /// 设备名称：以本机以太网连接命名匹配（相机 IP 与某网卡同网段时取该网卡连接名）；
        /// 无法匹配（经交换机/路由转发、或非网口相机）时显示「交换机协议联入」。
        /// </summary>
        public string DeviceName { get; set; } = string.Empty;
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

        /// <summary>
        /// 按相机 IP 匹配本机网卡连接名（如「以太网」「以太网 2」，即本机对该网口的命名）：
        /// 遍历本机各网卡的 IPv4 单播地址，相机 IP 与网卡 IP 同网段即视为直连该网卡。
        /// 匹配不到（相机经交换机接入且网段不同、或相机无 IP）返回 null。
        /// </summary>
        public static string ResolveAdapterName(string cameraIp)
        {
            if (string.IsNullOrEmpty(cameraIp)) return null;
            try
            {
                System.Net.IPAddress cam;
                if (!System.Net.IPAddress.TryParse(cameraIp, out cam)) return null;
                foreach (System.Net.NetworkInformation.NetworkInterface nic in
                    System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                        || nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                    System.Net.NetworkInformation.IPInterfaceProperties props = nic.GetIPProperties();
                    if (props == null) continue;
                    foreach (System.Net.NetworkInformation.UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address == null || ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                        int prefix = ua.PrefixLength;
                        if (prefix < 0 || prefix > 32) continue;
                        uint mask = prefix == 0 ? 0 : (uint)(0xFFFFFFFF << (32 - prefix));
                        uint camU = IpToUint(cam);
                        uint nicU = IpToUint(ua.Address);
                        if ((camU & mask) == (nicU & mask)) return nic.Name;
                    }
                }
            }
            catch { }
            return null;
        }

        static uint IpToUint(System.Net.IPAddress a)
        {
            byte[] b = a.GetAddressBytes();
            return (uint)((b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]);
        }

        public override string ToString()
        {
            return DisplayName;
        }
    }
}
