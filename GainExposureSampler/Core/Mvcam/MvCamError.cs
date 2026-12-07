// ============================================================
// 文件：MvCamError.cs
// 模块：Core\Mvcam（错误码解析）
// 说明：把海康 MVS SDK 返回的 Int32 错误码翻译成中文说明，
//       用于日志与界面提示；未收录的错误码返回带十六进制的通用文本。
// ============================================================
using System;
using System.Collections.Generic;
using MvCamCtrl.NET;

namespace GainExposureSampler.Core.Mvcam
{
    /// <summary>
    /// MVS SDK 错误码文本化助手
    /// </summary>
    public static class MvCamError
    {
        static readonly Dictionary<Int32, string> s_Map = new Dictionary<Int32, string>
        {
            { MyCamera.MV_OK, "成功" },
            { MyCamera.MV_E_HANDLE, "无效的句柄" },
            { MyCamera.MV_E_SUPPORT, "不支持的功能" },
            { MyCamera.MV_E_BUFOVER, "缓存已满" },
            { MyCamera.MV_E_CALLORDER, "函数调用顺序错误" },
            { MyCamera.MV_E_PARAMETER, "错误的参数" },
            { MyCamera.MV_E_RESOURCE, "资源申请失败" },
            { MyCamera.MV_E_NODATA, "无数据" },
            { MyCamera.MV_E_PRECONDITION, "预先条件不满足，或运行环境已发生变化" },
            { MyCamera.MV_E_VERSION, "接口版本不匹配" },
            { MyCamera.MV_E_NOENOUGH_BUF, "传入的内存空间不足" },
            { MyCamera.MV_E_ABNORMAL_IMAGE, "异常图像" },
            { MyCamera.MV_E_LOAD_LIBRARY, "动态载入 DLL 失败" },
            { MyCamera.MV_E_NOOUTBUF, "没有可输出的缓存" },
            { MyCamera.MV_E_ENCRYPT, "加密错误" },
            { MyCamera.MV_E_UNKNOW, "未知的错误" },
            { MyCamera.MV_E_GC_GENERIC, "通用错误" },
            { MyCamera.MV_E_GC_ARGUMENT, "非法参数" },
            { MyCamera.MV_E_GC_RANGE, "参数超出范围" },
            { MyCamera.MV_E_GC_PROPERTY, "属性不符合条件" },
            { MyCamera.MV_E_GC_RUNTIME, "运行环境出现异常" },
            { MyCamera.MV_E_GC_LOGICAL, "参数设置逻辑出现错误" },
            { MyCamera.MV_E_GC_ACCESS, "节点访问条件有误" },
            { MyCamera.MV_E_GC_TIMEOUT, "超时" },
            { MyCamera.MV_E_GC_DYNAMICCAST, "类型转换出现异常" },
            { MyCamera.MV_E_NOT_IMPLEMENTED, "未实现" },
            { MyCamera.MV_E_INVALID_ADDRESS, "传输命令寻址异常" },
            { MyCamera.MV_E_WRITE_PROTECT, "属性写入权限异常" },
            { MyCamera.MV_E_ACCESS_DENIED, "属性读写权限异常" },
            { MyCamera.MV_E_BUSY, "设备资源被占用，操作失败" },
            { MyCamera.MV_E_PACKET, "无网络包" },
            { MyCamera.MV_E_NETER, "网络异常" },
            { MyCamera.MV_E_IP_CONFLICT, "设备 IP 冲突" },
            { MyCamera.MV_E_USB_READ, "读取 USB 异常" },
            { MyCamera.MV_E_USB_WRITE, "写入 USB 异常" },
            { MyCamera.MV_E_USB_DEVICE, "USB 设备异常" },
            { MyCamera.MV_E_USB_GENICAM, "设备 GenICam 接口不匹配" },
            { MyCamera.MV_E_USB_BANDWIDTH, "带宽不足" },
            { MyCamera.MV_E_USB_DRIVER, "驱动不匹配或未装驱动" },
        };

        /// <summary>
        /// 错误码转中文说明
        /// </summary>
        /// <param name="code">SDK 返回码</param>
        /// <returns>可读文本，形如「0x80000007 无数据」</returns>
        public static string Text(Int32 code)
        {
            if (code == MyCamera.MV_OK) return "成功(0)";
            string desc;
            if (s_Map.TryGetValue(code, out desc))
                return string.Format("0x{0:X8} {1}", code, desc);
            return string.Format("0x{0:X8} 未收录错误码，请参考 MVS SDK 错误码表", code);
        }

        /// <summary>是否成功</summary>
        public static bool Ok(Int32 code)
        {
            return code == MyCamera.MV_OK;
        }
    }
}
