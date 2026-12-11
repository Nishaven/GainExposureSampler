// ============================================================
// 文件：CameraDevice.cs
// 模块：Core（单台相机操作封装）
// 说明：基于海康 MVS SDK 的相机操作封装：枚举在线设备、按信息打开/关闭设备，
//       读取曝光与增益的可设范围、下发曝光/增益参数（自动模式强制关闭）、
//       设置触发方式、取一帧并按所选格式落盘为图片，同时给出预览用 Bitmap。
//       与母版 SmartVisionSystem 一致使用 MyCamera 封装，不引入 VisionPro/ViDi。
// ============================================================
using GainExposureSampler.Core.Mvcam;
using GainExposureSampler.Logging;
using MvCamCtrl.NET;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using static MvCamCtrl.NET.MyCamera;

namespace GainExposureSampler.Core
{
    /// <summary>参数可设范围（来自相机自身能力）</summary>
    public class ParameterRange
    {
        /// <summary>最小值</summary>
        public double Min { get; set; }
        /// <summary>最大值</summary>
        public double Max { get; set; }
        /// <summary>当前值</summary>
        public double Current { get; set; }
        /// <summary>是否成功读取</summary>
        public bool Valid { get; set; }

        public override string ToString()
        {
            return Valid
                ? string.Format("{0} ~ {1}（当前 {2}）", Fmt(Min), Fmt(Max), Fmt(Current))
                : "未读取";
        }

        /// <summary>截断到 3 位小数（不四舍五入）：整数去小数、0 显示为 0，非整数固定 3 位小数。</summary>
        static string Fmt(double v)
        {
            decimal d = (decimal)v;
            decimal t = decimal.Truncate(d * 1000m) / 1000m;
            if (t == decimal.Truncate(t)) return t.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
            return t.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>取帧结果</summary>
    public class GrabResult
    {
        /// <summary>是否取到图像</summary>
        public bool Success { get; set; }
        /// <summary>SDK 返回码</summary>
        public int Code { get; set; }
        /// <summary>返回码文本</summary>
        public string CodeText { get; set; }
        /// <summary>宽</summary>
        public int Width { get; set; }
        /// <summary>高</summary>
        public int Height { get; set; }
        /// <summary>像素格式名</summary>
        public string PixelFormat { get; set; }
        /// <summary>取图耗时（ms）</summary>
        public long ElapsedMs { get; set; }
        /// <summary>帧数据指针（仅在 GrabFrameBuffer 返回且未 Free 前有效）</summary>
        public IntPtr Buffer { get; set; }
        /// <summary>帧数据长度</summary>
        public uint BufferLength { get; set; }
        /// <summary>帧像素格式枚举</summary>
        public MvGvspPixelType PixelTypeEnum { get; set; }
        /// <summary>SDK 帧结构（释放缓存用；需以字段形式提供 ref 传参）</summary>
        public MV_FRAME_OUT FrameHandle;
    }

    /// <summary>
    /// 相机操作封装：一台已打开的相机的全部能力入口
    /// </summary>
    public class CameraDevice : IDisposable
    {
        MyCamera m_camera;
        MV_CC_DEVICE_INFO m_device;
        readonly object m_sync = new object();

        /// <summary>是否已打开</summary>
        public bool IsOpen { get; private set; }
        /// <summary>是否正在取流</summary>
        public bool IsGrabbing { get; private set; }
        /// <summary>当前相机信息</summary>
        public CameraInfo Info { get; private set; }
        /// <summary>曝光时间范围（μs，与相机 SDK 原生单位一致）</summary>
        public ParameterRange ExposureRange { get; private set; } = new ParameterRange();
        /// <summary>增益范围（dB）</summary>
        public ParameterRange GainRange { get; private set; } = new ParameterRange();
        /// <summary>图像宽</summary>
        public int Width { get; private set; }
        /// <summary>图像高</summary>
        public int Height { get; private set; }
        /// <summary>帧数据最大长度</summary>
        public uint PayloadSize { get; private set; }
        /// <summary>是否彩色相机（打开时按相机像素格式规格识别）</summary>
        public bool IsColorCamera { get; private set; }
        /// <summary>相机当前像素格式名（如 BayerRG8 / Mono8）</summary>
        public string CameraPixelFormatText { get; private set; } = string.Empty;

        // 转换缓存（供预览/保存用，尺寸变化时重新分配）
        IntPtr m_convertBuffer = IntPtr.Zero;
        int m_convertBufferSize;

        /// <summary>转换缓存访问锁（取流线程与 UI 预览线程共用同一相机实例）</summary>
        readonly object m_bufferSync = new object();

        /// <summary>
        /// 枚举在线相机（GigE + USB3 + CameraLink）
        /// </summary>
        /// <param name="devices">输出：相机信息列表</param>
        /// <param name="message">输出：失败原因</param>
        /// <returns>是否枚举成功</returns>
        public static bool Enumerate(out System.Collections.Generic.List<CameraInfo> devices, out string message)
        {
            devices = new System.Collections.Generic.List<CameraInfo>();
            message = string.Empty;
            try
            {
                MV_CC_DEVICE_INFO_LIST list = new MV_CC_DEVICE_INFO_LIST();
                UInt32 tLayer = (UInt32)(MV_GIGE_DEVICE | MV_USB_DEVICE | MV_CAMERALINK_DEVICE);
                int nRet = MV_CC_EnumDevices_NET(tLayer, ref list);
                if (!MvCamError.Ok(nRet))
                {
                    message = "枚举设备失败：" + MvCamError.Text(nRet);
                    return false;
                }
                for (int i = 0; i < list.nDeviceNum; i++)
                {
                    MV_CC_DEVICE_INFO device = (MV_CC_DEVICE_INFO)Marshal.PtrToStructure(list.pDeviceInfo[i], typeof(MV_CC_DEVICE_INFO));
                    CameraInfo info = new CameraInfo();
                    info.Index = i;
                    info.DeviceInfo = device;
                    info.TLayerType = device.nTLayerType;

                    if (device.nTLayerType == MV_GIGE_DEVICE)
                    {
                        info.LinkType = CameraLinkType.GigE;
                        IntPtr buffer = Marshal.UnsafeAddrOfPinnedArrayElement(device.SpecialInfo.stGigEInfo, 0);
                        MV_GIGE_DEVICE_INFO gige = (MV_GIGE_DEVICE_INFO)Marshal.PtrToStructure(buffer, typeof(MV_GIGE_DEVICE_INFO));
                        info.SerialNumber = SafeStr(gige.chSerialNumber);
                        info.Model = SafeStr(gige.chModelName);
                        info.Manufacturer = SafeStr(gige.chManufacturerName);
                        info.DeviceVersion = SafeStr(gige.chDeviceVersion);
                        info.UserDefinedName = SafeStr(gige.chUserDefinedName);
                        info.IpAddress = UIntIpToString(gige.nCurrentIp);
                        info.SubNetMask = UIntIpToString(gige.nCurrentSubNetMask);
                        info.Gateway = UIntIpToString(gige.nDefultGateWay);
                        info.MacAddress = FormatMac(device.nMacAddrHigh, device.nMacAddrLow);
                        // 设备名称：相机 IP 与本机某网卡同网段 → 该网卡连接名（本机以太网命名）；
                        // 否则视为经交换机接入（或读不到 IP），显示固定文案。
                        info.DeviceName = CameraInfo.ResolveAdapterName(info.IpAddress) ?? "交换机协议联入";
                    }
                    else if (device.nTLayerType == MV_USB_DEVICE)
                    {
                        info.LinkType = CameraLinkType.USB3;
                        IntPtr buffer = Marshal.UnsafeAddrOfPinnedArrayElement(device.SpecialInfo.stUsb3VInfo, 0);
                        MV_USB3_DEVICE_INFO usb = (MV_USB3_DEVICE_INFO)Marshal.PtrToStructure(buffer, typeof(MV_USB3_DEVICE_INFO));
                        info.SerialNumber = SafeStr(usb.chSerialNumber);
                        info.Model = SafeStr(usb.chModelName);
                        info.Manufacturer = SafeStr(usb.chManufacturerName);
                        info.DeviceVersion = SafeStr(usb.chDeviceVersion);
                        info.UserDefinedName = SafeStr(usb.chUserDefinedName);
                        // USB 设备无 IP/掩码/网关（结构体里没有这些字段），MAC 一般也为 0
                        info.MacAddress = FormatMac(device.nMacAddrHigh, device.nMacAddrLow);
                        info.DeviceName = "交换机协议联入";
                    }
                    else
                    {
                        info.LinkType = CameraLinkType.CameraLink;
                        info.Model = "CameraLink 设备";
                        info.DeviceName = "交换机协议联入";
                    }
                    devices.Add(info);
                }
                return true;
            }
            catch (DllNotFoundException ex)
            {
                message = "未找到 MvCameraControl.dll，请确认已安装海康机器人 MVS SDK（" + ex.Message + "）";
                return false;
            }
            catch (Exception ex)
            {
                message = "枚举设备异常：" + ex.Message;
                return false;
            }
        }

        static string SafeStr(string s)
        {
            return string.IsNullOrEmpty(s) ? string.Empty : s.Trim('\0', ' ');
        }

        static string UIntIpToString(UInt32 ip)
        {
            try
            {
                return string.Format("{0}.{1}.{2}.{3}",
                    (ip >> 24) & 0xFF, (ip >> 16) & 0xFF, (ip >> 8) & 0xFF, ip & 0xFF);
            }
            catch { return string.Empty; }
        }

        /// <summary>
        /// 把 SDK 的 MAC 高/低 32 位拼成 6 字节物理地址文本（AA-BB-CC-DD-EE-FF）。
        /// 全 0 视为无 MAC（USB 等设备常见），返回空。
        /// </summary>
        static string FormatMac(UInt32 high, UInt32 low)
        {
            if (high == 0 && low == 0) return string.Empty;
            byte[] mac = new byte[6];
            mac[0] = (byte)((high >> 8) & 0xFF);
            mac[1] = (byte)(high & 0xFF);
            mac[2] = (byte)((low >> 24) & 0xFF);
            mac[3] = (byte)((low >> 16) & 0xFF);
            mac[4] = (byte)((low >> 8) & 0xFF);
            mac[5] = (byte)(low & 0xFF);
            bool allZero = true;
            foreach (byte b in mac) { if (b != 0) { allZero = false; break; } }
            if (allZero) return string.Empty;
            return string.Format("{0:X2}-{1:X2}-{2:X2}-{3:X2}-{4:X2}-{5:X2}",
                mac[0], mac[1], mac[2], mac[3], mac[4], mac[5]);
        }

        /// <summary>
        /// 打开指定相机（创建句柄 → 打开设备 → 读取能力范围 → 关闭自动曝光/增益 → 配置触发方式 → 开始取流）
        /// </summary>
        /// <param name="info">相机信息</param>
        /// <param name="triggerMode">"Continuous"=连续采集，"Software"=软触发</param>
        /// <param name="message">输出：失败原因</param>
        /// <returns>是否成功</returns>
        public bool Open(CameraInfo info, string triggerMode, out string message)
        {
            message = string.Empty;
            lock (m_sync)
            {
                if (IsOpen) Close();
                int nRet;
                m_camera = new MyCamera();
                m_device = info.DeviceInfo;
                nRet = m_camera.MV_CC_CreateDevice_NET(ref m_device);
                if (!MvCamError.Ok(nRet))
                {
                    message = "创建设备句柄失败：" + MvCamError.Text(nRet);
                    m_camera = null;
                    return false;
                }
                nRet = m_camera.MV_CC_OpenDevice_NET();
                if (!MvCamError.Ok(nRet))
                {
                    message = "打开设备失败：" + MvCamError.Text(nRet);
                    m_camera.MV_CC_DestroyDevice_NET();
                    m_camera = null;
                    return false;
                }
                IsOpen = true;
                Info = info;

                // 图像尺寸与包大小
                MVCC_INTVALUE stInt = new MVCC_INTVALUE();
                if (MvCamError.Ok(m_camera.MV_CC_GetIntValue_NET("PayloadSize", ref stInt)))
                    PayloadSize = stInt.nCurValue;
                if (MvCamError.Ok(m_camera.MV_CC_GetIntValue_NET("Width", ref stInt)))
                    Width = (int)stInt.nCurValue;
                if (MvCamError.Ok(m_camera.MV_CC_GetIntValue_NET("Height", ref stInt)))
                    Height = (int)stInt.nCurValue;
                info.Width = Width;
                info.Height = Height;

                // GigE 优化包大小
                if (info.LinkType == CameraLinkType.GigE)
                {
                    int nSize = m_camera.MV_CC_GetOptimalPacketSize_NET();
                    if (nSize > 0)
                        m_camera.MV_CC_SetIntValueEx_NET("GevSCPSPacketSize", nSize);
                }

                // 曝光/增益能力范围
                ReadParameterRanges();

                // 按相机规格识别彩色/黑白（像素格式含 Bayer/YUV/RGB/YCoCg 即彩色），
                // 供界面决定图像通道选择是否可用，以及默认按相机原生通道显示。
                MVCC_ENUMVALUE stFmt = new MVCC_ENUMVALUE();
                if (MvCamError.Ok(m_camera.MV_CC_GetEnumValue_NET("PixelFormat", ref stFmt)))
                {
                    MvGvspPixelType fmt = (MvGvspPixelType)stFmt.nCurValue;
                    CameraPixelFormatText = PixelTypeHelper.Name(fmt);
                    IsColorCamera = PixelTypeHelper.IsColor(fmt);
                }
                else
                {
                    CameraPixelFormatText = string.Empty;
                    IsColorCamera = false;
                }

                // 关闭自动曝光与自动增益，保证采样值可控
                m_camera.MV_CC_SetEnumValue_NET("ExposureAuto", (uint)MV_CAM_EXPOSURE_AUTO_MODE.MV_EXPOSURE_AUTO_MODE_OFF);
                m_camera.MV_CC_SetEnumValue_NET("GainAuto", (uint)MV_CAM_GAIN_MODE.MV_GAIN_MODE_OFF);

                // 触发方式
                ApplyTriggerMode(triggerMode);

                // 取流缓存与策略
                m_camera.MV_CC_SetImageNodeNum_NET(6);
                try { m_camera.MV_CC_SetGrabStrategy_NET(MV_GRAB_STRATEGY.MV_GrabStrategy_LatestImagesOnly); } catch { }

                nRet = m_camera.MV_CC_StartGrabbing_NET();
                if (!MvCamError.Ok(nRet))
                {
                    message = "开始取流失败：" + MvCamError.Text(nRet);
                    Close();
                    return false;
                }
                IsGrabbing = true;
                Log.Info(string.Format("相机已打开：{0} 连接:{1} IP:{2} 分辨率:{3}x{4}",
                    info.DisplayName, info.LinkTypeText, info.IpAddress, Width, Height));
                return true;
            }
        }

        /// <summary>
        /// 应用触发方式："Continuous" 连续采集 / "Software" 软触发（Source=Software）
        /// </summary>
        public void ApplyTriggerMode(string triggerMode)
        {
            if (!IsOpen || m_camera == null) return;
            if (string.Equals(triggerMode, "Software", StringComparison.OrdinalIgnoreCase))
            {
                m_camera.MV_CC_SetEnumValue_NET("TriggerMode", (uint)MV_CAM_TRIGGER_MODE.MV_TRIGGER_MODE_ON);
                m_camera.MV_CC_SetEnumValue_NET("TriggerSource", (uint)MV_CAM_TRIGGER_SOURCE.MV_TRIGGER_SOURCE_SOFTWARE);
            }
            else
            {
                m_camera.MV_CC_SetEnumValue_NET("TriggerMode", (uint)MV_CAM_TRIGGER_MODE.MV_TRIGGER_MODE_OFF);
            }
        }

        /// <summary>
        /// 重新读取曝光/增益可设范围（单位：曝光 μs、增益 dB，与 SDK 原生一致）
        /// </summary>
        public void ReadParameterRanges()
        {
            if (!IsOpen || m_camera == null) return;
            MVCC_FLOATVALUE f = new MVCC_FLOATVALUE();
            if (MvCamError.Ok(m_camera.MV_CC_GetFloatValue_NET("ExposureTime", ref f)))
            {
                ExposureRange = new ParameterRange { Valid = true, Min = f.fMin, Max = f.fMax, Current = f.fCurValue };
            }
            else ExposureRange = new ParameterRange();
            if (MvCamError.Ok(m_camera.MV_CC_GetFloatValue_NET("Gain", ref f)))
            {
                GainRange = new ParameterRange { Valid = true, Min = f.fMin, Max = f.fMax, Current = f.fCurValue };
            }
            else GainRange = new ParameterRange();
        }

        /// <summary>
        /// 设置曝光时间（μs）。超出相机范围时返回 false 并给出提示，不做静默截断。
        /// </summary>
        public bool SetExposureUs(double us, out string message)
        {
            message = string.Empty;
            if (!IsOpen || m_camera == null) { message = "相机未打开"; return false; }
            if (ExposureRange.Valid && (us < ExposureRange.Min || us > ExposureRange.Max))
            {
                message = string.Format("曝光 {0:0.###} μs 超出相机范围 {1}", us, ExposureRange);
                return false;
            }
            int nRet = m_camera.MV_CC_SetExposureTime_NET((float)us);
            if (!MvCamError.Ok(nRet))
            {
                message = "设置曝光失败：" + MvCamError.Text(nRet);
                return false;
            }
            MVCC_FLOATVALUE f = new MVCC_FLOATVALUE();
            if (MvCamError.Ok(m_camera.MV_CC_GetFloatValue_NET("ExposureTime", ref f)))
                ExposureRange.Current = f.fCurValue;
            return true;
        }

        /// <summary>
        /// 设置增益（dB）。超出相机范围时返回 false 并给出提示。
        /// </summary>
        public bool SetGain(double gain, out string message)
        {
            message = string.Empty;
            if (!IsOpen || m_camera == null) { message = "相机未打开"; return false; }
            if (GainRange.Valid && (gain < GainRange.Min || gain > GainRange.Max))
            {
                message = string.Format("增益 {0:0.###} dB 超出相机范围 {1}", gain, GainRange);
                return false;
            }
            int nRet = m_camera.MV_CC_SetGain_NET((float)gain);
            if (!MvCamError.Ok(nRet))
            {
                message = "设置增益失败：" + MvCamError.Text(nRet);
                return false;
            }
            MVCC_FLOATVALUE f = new MVCC_FLOATVALUE();
            if (MvCamError.Ok(m_camera.MV_CC_GetFloatValue_NET("Gain", ref f)))
                GainRange.Current = f.fCurValue;
            return true;
        }

        /// <summary>
        /// 下发一组曝光/增益参数（先曝光后增益，各带一次稳定延时）
        /// </summary>
        /// <param name="exposureUs">曝光（μs）</param>
        /// <param name="gainDb">增益（dB）</param>
        /// <param name="settleMs">参数下发后的稳定延时（ms）</param>
        /// <param name="message">输出：失败原因</param>
        public bool ApplyParameters(double exposureUs, double gainDb, int settleMs, out string message)
        {
            if (!SetExposureUs(exposureUs, out message)) return false;
            if (!SetGain(gainDb, out message)) return false;
            if (settleMs > 0) System.Threading.Thread.Sleep(settleMs);
            return true;
        }

        /// <summary>
        /// 触发一帧并等待取到图像
        /// </summary>
        /// <param name="triggerFirst">是否先软触发（连续采集模式传 false）</param>
        /// <param name="timeoutMs">取图超时（ms）</param>
        /// <param name="result">输出：取帧结果（Buffer 需由调用方 FreeFrame 释放）</param>
        public bool GrabFrame(bool triggerFirst, int timeoutMs, out GrabResult result)
        {
            result = new GrabResult();
            if (!IsOpen || m_camera == null)
            {
                result.CodeText = "相机未打开";
                return false;
            }
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                if (triggerFirst)
                {
                    int nTrigger = m_camera.MV_CC_TriggerSoftwareExecute_NET();
                    if (!MvCamError.Ok(nTrigger))
                    {
                        result.Code = nTrigger;
                        result.CodeText = "软触发失败：" + MvCamError.Text(nTrigger);
                        result.ElapsedMs = sw.ElapsedMilliseconds;
                        return false;
                    }
                }
                MV_FRAME_OUT frame = new MV_FRAME_OUT();
                int nRet = m_camera.MV_CC_GetImageBuffer_NET(ref frame, timeoutMs);
                result.ElapsedMs = sw.ElapsedMilliseconds;
                if (!MvCamError.Ok(nRet))
                {
                    result.Code = nRet;
                    result.CodeText = "取图失败：" + MvCamError.Text(nRet);
                    return false;
                }
                result.Success = true;
                result.Code = nRet;
                result.CodeText = "成功";
                result.Width = frame.stFrameInfo.nWidth;
                result.Height = frame.stFrameInfo.nHeight;
                result.PixelTypeEnum = frame.stFrameInfo.enPixelType;
                result.PixelFormat = PixelTypeHelper.Name(frame.stFrameInfo.enPixelType);
                result.Buffer = frame.pBufAddr;
                result.BufferLength = frame.stFrameInfo.nFrameLen;
                if (Info != null)
                {
                    Info.PixelFormat = result.PixelFormat;
                    Info.Width = result.Width;
                    Info.Height = result.Height;
                }
                // 记录当前帧的宽高，供后续帧缓存释放判断
                result.FrameHandle = frame;
                return true;
            }
            catch (Exception ex)
            {
                result.CodeText = "取图异常：" + ex.Message;
                Log.Error(ex.ToString());
                return false;
            }
        }

        /// <summary>
        /// 释放 GrabFrame 取到的帧缓存
        /// </summary>
        public void FreeFrame(GrabResult result)
        {
            if (result == null || m_camera == null) return;
            if (result.Buffer == IntPtr.Zero) return;
            try { m_camera.MV_CC_FreeImageBuffer_NET(ref result.FrameHandle); } catch { }
            result.Buffer = IntPtr.Zero;
        }

        /// <summary>
        /// 用 SDK 直接把帧存为图片文件（BMP/JPEG/PNG/TIF）
        /// </summary>
        /// <param name="result">GrabFrame 的结果</param>
        /// <param name="filePath">目标文件完整路径</param>
        /// <param name="format">图片格式</param>
        /// <param name="quality">JPEG 质量（0=用默认）</param>
        /// <param name="message">输出：失败原因</param>
        public bool SaveFrame(GrabResult result, string filePath, OutputImageFormat format, int quality, out string message)
        {
            message = string.Empty;
            if (result == null || !result.Success || result.Buffer == IntPtr.Zero)
            {
                message = "无有效帧数据";
                return false;
            }
            try
            {
                // 存图前确保目录存在（目录可能不存在、被外部删除或换了新路径）
                if (!PathAccess.EnsureDirectoryFor(filePath, out message))
                {
                    message = "存图失败：" + message;
                    return false;
                }
                MV_SAVE_IMG_TO_FILE_PARAM p = new MV_SAVE_IMG_TO_FILE_PARAM();
                p.enPixelType = result.PixelTypeEnum;
                p.pData = result.Buffer;
                p.nDataLen = result.BufferLength;
                p.nWidth = (UInt16)result.Width;
                p.nHeight = (UInt16)result.Height;
                p.enImageType = PixelTypeHelper.ToSaveType(format);
                p.nQuality = (UInt32)(quality > 0 ? quality : 95);
                p.iMethodValue = 2;
                p.pImagePath = filePath;
                int nRet = m_camera.MV_CC_SaveImageToFile_NET(ref p);
                if (!MvCamError.Ok(nRet))
                {
                    message = "SDK 存图失败：" + MvCamError.Text(nRet);
                    // 关键：SDK 失败时可能已创建半成品文件并短暂持有句柄，
                    // 若不清理，随后 GDI+ 兜底写同一路径会因“文件被占用”抛
                    // 「GDI+ 中发生一般性错误」。这里主动删除残留文件。
                    TryDeletePartialFile(filePath);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                message = "SDK 存图异常：" + ex.Message;
                Log.Error(ex.ToString());
                return false;
            }
        }

        /// <summary>
        /// 删除存图失败后可能残留的半成品文件（忽略一切异常）。
        /// SDK 存图失败常留下 0 字节或被占用的残file，导致随后 GDI+ 兜底无法覆盖。
        /// </summary>
        static void TryDeletePartialFile(string filePath)
        {
            try
            {
                if (string.IsNullOrEmpty(filePath)) return;
                // 给 SDK 内部句柄一点释放时间（Windows 文件句柄通常很快关闭）
                for (int i = 0; i < 3; i++)
                {
                    if (!File.Exists(filePath)) return;
                    try { File.Delete(filePath); return; }
                    catch { System.Threading.Thread.Sleep(30); }
                }
            }
            catch { }
        }

        /// <summary>
        /// 稳健存图（试拍与采样共用）：SDK 原生存图优先，失败后换一个全新文件名再走 GDI+ 兜底。
        /// 这是「GDI+ 中发生一般性错误」反复复发的根治点：SDK 存图失败会在目标路径留下
        /// 半成品文件或短暂持有句柄，旧实现让 GDI+ 兜底写【同一个路径】，等于撞上程序自己
        /// 占用的文件；即便 TryDeletePartialFile 重试 90ms 也常常删不掉。改为换名后，
        /// GDI+ 永远写到一个未被触碰过的新路径，从根本上消除自占用。
        /// </summary>
        /// <param name="result">取帧结果</param>
        /// <param name="desiredPath">期望保存的完整文件路径</param>
        /// <param name="format">输出格式</param>
        /// <param name="quality">JPEG 质量</param>
        /// <param name="savedPath">输出：实际保存成功的完整路径（失败时为空）</param>
        /// <param name="message">输出：结果说明或失败原因</param>
        /// <returns>成功返回 true</returns>
        public bool SaveFrameRobust(GrabResult result, string desiredPath, OutputImageFormat format, int quality,
                                    out string savedPath, out string message)
        {
            savedPath = string.Empty;
            message = string.Empty;
            if (result == null || !result.Success || result.Buffer == IntPtr.Zero)
            {
                message = "无有效帧数据";
                return false;
            }

            // ① 挑一个期望文件名
            string sdkPath;
            string err;
            if (!PathAccess.ResolveAvailableFile(desiredPath, out sdkPath, out err))
            {
                message = "无法生成可用文件名：" + err;
                return false;
            }

            // ② SDK 原生存图
            string sdkMsg;
            if (SaveFrame(result, sdkPath, format, quality, out sdkMsg))
            {
                savedPath = sdkPath;
                message = "已保存：" + sdkPath;
                return true;
            }

            // ③ SDK 失败：把刚用过的路径加入排除集，换一个完全不同的文件名再走 GDI+ 兜底。
            //    这样 GDI+ 写的是全新路径，不会撞上 SDK 可能仍持有句柄的残留文件。
            var rejected = new System.Collections.Generic.List<string>();
            rejected.Add(sdkPath);
            string gdiPath;
            if (!PathAccess.ResolveAvailableFile(desiredPath, rejected, out gdiPath, out err))
            {
                message = "SDK 存图失败（" + sdkMsg + "），且 GDI 兜底无法生成文件名：" + err;
                return false;
            }

            string gdiMsg;
            if (SaveFrameByGdi(result, gdiPath, format, out gdiMsg))
            {
                savedPath = gdiPath;
                message = "SDK 存图失败（" + sdkMsg + "），已用 GDI 兜底保存：" + gdiPath;
                return true;
            }

            message = "SDK 存图失败（" + sdkMsg + "）；GDI 兜底也失败（" + gdiMsg + "）";
            return false;
        }

        /// <summary>
        /// 稳健存图（带通道选择）：彩色原样走 SDK 原生存图；灰度/R/G/B 单通道先经
        /// ToBitmap 转出目标通道位图，再用 GDI+ 落盘（黑白帧任何通道均等价原生灰度，
        /// 直接走原生存图）。文件名冲突换名逻辑与无通道版本一致。
        /// </summary>
        public bool SaveFrameRobust(GrabResult result, string desiredPath, OutputImageFormat format, int quality,
                                    ImageChannelMode channel, out string savedPath, out string message)
        {
            savedPath = string.Empty;
            message = string.Empty;
            if (channel == ImageChannelMode.Color || PixelTypeHelper.IsMono8(result.PixelTypeEnum))
            {
                return SaveFrameRobust(result, desiredPath, format, quality, out savedPath, out message);
            }

            // 单通道 / 灰度：转位图后 GDI 落盘
            string err;
            string path;
            if (!PathAccess.ResolveAvailableFile(desiredPath, out path, out err))
            {
                message = "无法生成可用文件名：" + err;
                return false;
            }
            Bitmap bmp = null;
            try
            {
                bmp = ToBitmap(result, channel);
                if (bmp == null) { message = "通道转换失败（像素格式不支持）"; return false; }
                if (SaveBitmapByGdi(bmp, path, format, out message))
                {
                    savedPath = path;
                    message = "已保存（" + ImageChannelModeText.Note(channel) + "）：" + path;
                    return true;
                }
                return false;
            }
            finally
            {
                if (bmp != null) bmp.Dispose();
            }
        }

        /// <summary>
        /// 把已转换好的位图按所选格式落盘（GDI+）。
        /// 8 位索引位图对 JPEG/TIFF 编码器不兼容时，升为 24 位灰度复制后重存。
        /// </summary>
        bool SaveBitmapByGdi(Bitmap bmp, string filePath, OutputImageFormat format, out string message)
        {
            message = string.Empty;
            try
            {
                string dirErr;
                if (!PathAccess.EnsureDirectoryFor(filePath, out dirErr))
                {
                    message = dirErr;
                    return false;
                }
                ImageFormat fmt;
                switch (format)
                {
                    case OutputImageFormat.Png: fmt = ImageFormat.Png; break;
                    case OutputImageFormat.Jpeg: fmt = ImageFormat.Jpeg; break;
                    case OutputImageFormat.Tiff: fmt = ImageFormat.Tiff; break;
                    default: fmt = ImageFormat.Bmp; break;
                }
                try
                {
                    bmp.Save(filePath, fmt);
                    return true;
                }
                catch (ExternalException)
                {
                    // 8bpp 索引位图存 JPEG/TIFF 可能抛「GDI+ 一般性错误」：升 24 位后重存
                    using (Bitmap up = new Bitmap(bmp.Width, bmp.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                    using (Graphics g = Graphics.FromImage(up))
                    {
                        g.DrawImage(bmp, 0, 0, bmp.Width, bmp.Height);
                        up.Save(filePath, fmt);
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                message = "GDI+ 存图失败：" + ex.GetType().Name + "：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 用 GDI+ 把帧保存成图片（兜底路径）。错误原因逐层判定，避免一律误报为「文件被占用」。
        /// </summary>
        bool SaveFrameByGdi(GrabResult result, string filePath, OutputImageFormat format, out string message)
        {
            message = string.Empty;
            try
            {
                string dirErr;
                if (!PathAccess.EnsureDirectoryFor(filePath, out dirErr))
                {
                    message = dirErr;
                    return false;
                }
                using (Bitmap bmp = ToBitmap(result))
                {
                    if (bmp == null) { message = "像素转换失败"; return false; }
                    ImageFormat fmt;
                    switch (format)
                    {
                        case OutputImageFormat.Png: fmt = ImageFormat.Png; break;
                        case OutputImageFormat.Jpeg: fmt = ImageFormat.Jpeg; break;
                        case OutputImageFormat.Tiff: fmt = ImageFormat.Tiff; break;
                        default: fmt = ImageFormat.Bmp; break;
                    }
                    bmp.Save(filePath, fmt);
                }
                return true;
            }
            catch (ExternalException ex)
            {
                // Bitmap.Save 抛「GDI+ 一般性错误」是通用码，先做针对性诊断再给结论
                string detail = DiagnoseGdiFailure(filePath);
                message = string.IsNullOrEmpty(detail)
                    ? "GDI+ 存图失败：" + ex.Message
                    : detail + "（原始错误：" + ex.Message + "）";
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                message = "没有写入权限：" + ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                message = "GDI+ 存图失败：" + ex.GetType().Name + "：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 针对 GDI+ 一般性错误做现场诊断：目录是否存在/可写、目标文件是否只读/被占用、
        /// 路径及文件名是否合法（含非法字符或超长）。给出可操作结论，避免误导用户。
        /// </summary>
        static string DiagnoseGdiFailure(string filePath)
        {
            try
            {
                string dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    return "目标目录不存在：" + dir;

                if (!string.IsNullOrEmpty(dir))
                {
                    string derr;
                    if (!PathAccess.ProbeDirectoryWritableForDiagnose(dir, out derr)) return derr;
                }

                if (File.Exists(filePath))
                {
                    if ((File.GetAttributes(filePath) & FileAttributes.ReadOnly) != 0)
                        return "目标文件是只读属性：" + filePath;

                    try
                    {
                        using (new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    }
                    catch (IOException)
                    {
                        return "目标文件被其他程序占用：" + filePath;
                    }
                }

                string name = Path.GetFileName(filePath);
                if (string.IsNullOrEmpty(name)) return "文件名无效";
                foreach (char c in Path.GetInvalidFileNameChars())
                    if (name.IndexOf(c) >= 0) return "文件名包含非法字符 '" + c + "'";

                return "目标路径不可写或格式不被 GDI+ 支持：" + filePath;
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// 把帧转为 GDI+ Bitmap（调用方负责 Dispose）。
        /// </summary>
        public Bitmap ToBitmap(GrabResult result)
        {
            return ToBitmap(result, ImageChannelMode.Color);
        }

        /// <summary>
        /// 把帧转为 GDI+ Bitmap，可指定输出通道（彩色原样 / 灰度 / R/G/B 单通道）。
        /// 彩色帧统一先经 SDK 转 RGB8，再按通道生成位图；黑白帧任何模式均输出原生灰度。
        /// </summary>
        public Bitmap ToBitmap(GrabResult result, ImageChannelMode channel)
        {
            if (result == null || !result.Success || result.Buffer == IntPtr.Zero) return null;
            try
            {
                lock (m_bufferSync)
                {
                    int w = result.Width, h = result.Height;
                    if (w <= 0 || h <= 0) return null;
                    if (PixelTypeHelper.IsMono8(result.PixelTypeEnum))
                    {
                        Bitmap bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format8bppIndexed);
                        System.Drawing.Imaging.ColorPalette palette = bmp.Palette;
                        for (int i = 0; i < 256; i++) palette.Entries[i] = Color.FromArgb(i, i, i);
                        bmp.Palette = palette;
                        BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format8bppIndexed);
                        try
                        {
                            if (data.Stride == w)
                            {
                                CopyMemory(data.Scan0, result.Buffer, (uint)(w * h));
                            }
                            else
                            {
                                for (int y = 0; y < h; y++)
                                {
                                    IntPtr dst = IntPtr.Add(data.Scan0, y * data.Stride);
                                    IntPtr src = IntPtr.Add(result.Buffer, y * w);
                                    CopyMemory(dst, src, (uint)w);
                                }
                            }
                        }
                        finally { bmp.UnlockBits(data); }
                        return bmp;
                    }
                    else
                    {
                        // 彩色：统一转 RGB8 再按所选通道输出
                        int need = w * h * 3;
                        if (m_convertBufferSize < need)
                        {
                            if (m_convertBuffer != IntPtr.Zero) Marshal.FreeHGlobal(m_convertBuffer);
                            m_convertBuffer = Marshal.AllocHGlobal(need);
                            m_convertBufferSize = need;
                        }
                        MV_PIXEL_CONVERT_PARAM cvt = new MV_PIXEL_CONVERT_PARAM();
                        cvt.nWidth = (UInt16)w;
                        cvt.nHeight = (UInt16)h;
                        cvt.enSrcPixelType = result.PixelTypeEnum;
                        cvt.pSrcData = result.Buffer;
                        cvt.nSrcDataLen = result.BufferLength;
                        cvt.enDstPixelType = MvGvspPixelType.PixelType_Gvsp_RGB8_Packed;
                        cvt.pDstBuffer = m_convertBuffer;
                        cvt.nDstBufferSize = (UInt32)need;
                        int nRet = m_camera.MV_CC_ConvertPixelType_NET(ref cvt);
                        if (!MvCamError.Ok(nRet)) return null;

                        if (channel == ImageChannelMode.Color)
                        {
                            // 关键修复（2026-12-10 彩色相机颜色不对）：SDK 的 RGB8_Packed
                            // 按「自上而下、R-G-B」排列，而 GDI+ 24bppRgb 位图按「B-G-R」存储；
                            // 旧实现整行直拷导致红蓝互换。现在逐行拷贝时交换 R/B 字节
                            // （并保留原有的上下翻转处理）。
                            Bitmap bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                            try
                            {
                                int bytesPerRow = w * 3;
                                byte[] row = new byte[bytesPerRow];
                                for (int y = 0; y < h; y++)
                                {
                                    IntPtr src = IntPtr.Add(m_convertBuffer, (h - 1 - y) * bytesPerRow);
                                    Marshal.Copy(src, row, 0, bytesPerRow);
                                    for (int x = 0; x < bytesPerRow; x += 3)
                                    {
                                        byte r = row[x];
                                        row[x] = row[x + 2];
                                        row[x + 2] = r;
                                    }
                                    IntPtr dst = IntPtr.Add(data.Scan0, y * data.Stride);
                                    Marshal.Copy(row, 0, dst, bytesPerRow);
                                }
                            }
                            finally { bmp.UnlockBits(data); }
                            return bmp;
                        }

                        // 灰度 / R / G / B 单通道：从 RGB8 中抽通道或做亮度加权，输出 8 位灰度图
                        int chOffset = channel == ImageChannelMode.Red ? 0 : (channel == ImageChannelMode.Green ? 1 : 2);
                        bool luma = channel == ImageChannelMode.Gray;
                        Bitmap gray = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format8bppIndexed);
                        System.Drawing.Imaging.ColorPalette palette = gray.Palette;
                        for (int i = 0; i < 256; i++) palette.Entries[i] = Color.FromArgb(i, i, i);
                        gray.Palette = palette;
                        BitmapData gdata = gray.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format8bppIndexed);
                        try
                        {
                            int bytesPerRow = w * 3;
                            byte[] srcRow = new byte[bytesPerRow];
                            byte[] dstRow = new byte[w];
                            for (int y = 0; y < h; y++)
                            {
                                IntPtr src = IntPtr.Add(m_convertBuffer, (h - 1 - y) * bytesPerRow);
                                Marshal.Copy(src, srcRow, 0, bytesPerRow);
                                if (luma)
                                {
                                    for (int x = 0; x < w; x++)
                                        dstRow[x] = (byte)((srcRow[x * 3] * 299 + srcRow[x * 3 + 1] * 587 + srcRow[x * 3 + 2] * 114) / 1000);
                                }
                                else
                                {
                                    for (int x = 0; x < w; x++) dstRow[x] = srcRow[x * 3 + chOffset];
                                }
                                IntPtr dst = IntPtr.Add(gdata.Scan0, y * gdata.Stride);
                                Marshal.Copy(dstRow, 0, dst, w);
                            }
                        }
                        finally { gray.UnlockBits(gdata); }
                        return gray;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("图像转换失败：" + ex.Message);
                return null;
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "CopyMemory")]
        static extern void CopyMemory(IntPtr dest, IntPtr src, uint count);

        /// <summary>停止取流并关闭设备</summary>
        public void Close()
        {
            lock (m_sync)
            {
                if (m_camera == null) { IsOpen = false; IsGrabbing = false; return; }
                try
                {
                    if (IsGrabbing) m_camera.MV_CC_StopGrabbing_NET();
                }
                catch { }
                IsGrabbing = false;
                try { m_camera.MV_CC_CloseDevice_NET(); } catch { }
                try { m_camera.MV_CC_DestroyDevice_NET(); } catch { }
                m_camera = null;
                IsOpen = false;
                if (Info != null) Log.Info("相机关闭：" + Info.DisplayName);
            }
            lock (m_bufferSync)
            {
                if (m_convertBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(m_convertBuffer);
                    m_convertBuffer = IntPtr.Zero;
                    m_convertBufferSize = 0;
                }
            }
        }

        public void Dispose()
        {
            Close();
        }
    }
}
