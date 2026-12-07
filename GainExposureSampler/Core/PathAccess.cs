// ============================================================
// 文件：PathAccess.cs
// 模块：Core（路径可用性探测）
// 说明：启动采样前先自动创建整条保存目录链（文件夹不存在时新建），再做轻量可写判定。
//       重要：不再创建/删除任何临时探针文件。旧版本写随机名 .tmp 再删除，这种
//       「创建后立即删除临时文件」的行为是火绒/腾讯管家/EDR 的典型可疑特征，
//       会触发 UnauthorizedAccessException，导致目录其实可写却被误判无权限、
//       采样被拒。真正的写入结果由 SaveFrameRobust 实际存图验证（含 GDI 兜底）。
// ============================================================
using System;
using System.Collections.Generic;
using System.IO;

namespace GainExposureSampler.Core
{
    /// <summary>
    /// 路径写入可用性探测
    /// </summary>
    public static class PathAccess
    {
        /// <summary>
        /// 探测目录是否可创建且可写入。
        /// </summary>
        /// <param name="root">目标目录（不存在时会尝试创建）</param>
        /// <param name="error">失败时的中文原因</param>
        /// <returns>true=可写</returns>
        public static bool ProbeWritable(string root, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(root))
            {
                error = "保存路径为空";
                return false;
            }
            try
            {
                // 路径合法性（含盘符是否存在）
                if (!Path.IsPathRooted(root))
                {
                    error = "必须是绝对路径（含盘符），当前为：" + root;
                    return false;
                }
                string root2 = Path.GetPathRoot(root);
                if (!string.IsNullOrEmpty(root2) && !Directory.Exists(root2))
                {
                    error = "磁盘或网络位置不存在：" + root2;
                    return false;
                }

                // 关键：把整条目录链创建出来（支持多级目录一次建成）。
                // Directory.CreateDirectory 会自动创建所有缺失的父目录，且目录已存在时不报错。
                // 这是「存图文件夹不存在时自动新建」的核心。
                // 注意：绝不写任何探针文件。「创建后立即删除临时文件」会被安全软件当作
                // 可疑行为拦截，这正是历史上存图被误判「无权限」的根源。
                if (!Directory.Exists(root)) Directory.CreateDirectory(root);

                if (!Directory.Exists(root))
                {
                    error = "目录创建失败：" + root;
                    return false;
                }
                // 只读目录直接判定不可写（此处只读属性能可靠读取，不触发杀软行为拦截）
                try
                {
                    if ((File.GetAttributes(root) & FileAttributes.ReadOnly) != 0)
                    {
                        error = "保存目录是只读属性：" + root;
                        return false;
                    }
                }
                catch { /* 属性读取失败不作为判据，交给实际存图验证 */ }

                return true;
            }
            catch (UnauthorizedAccessException ex)
            {
                error = "没有写入权限（访问被拒绝）。请换一个你有写权限的目录，或以管理员身份授予该文件夹「修改」权限（" + ex.Message + "）";
                return false;
            }
            catch (IOException ex)
            {
                error = "磁盘或路径不可用：" + ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + "：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 确保某个文件路径所在的目录存在（用于存图前兜底）。
        /// 典型场景：保存目录被外部删除/移动、换到新路径、网络盘短暂掉线后重连。
        /// 相对路径或无法解析目录时按当前工作目录处理，绝不抛异常。
        /// </summary>
        /// <param name="filePath">目标文件完整路径</param>
        /// <param name="error">失败原因（成功时为空）</param>
        /// <returns>目录可用返回 true</returns>
        public static bool EnsureDirectoryFor(string filePath, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                error = "目标文件路径为空";
                return false;
            }
            try
            {
                string dir = null;
                try { dir = Path.GetDirectoryName(filePath); } catch { dir = null; }

                // 只有文件名（无目录）时落在当前目录，无需创建
                if (string.IsNullOrEmpty(dir)) return true;

                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                error = "无法创建目录（没有写入权限）：" + SafeDirOf(filePath);
                return false;
            }
            catch (IOException ex)
            {
                error = "无法创建目录：" + ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                error = "无法创建目录：" + ex.GetType().Name + "：" + ex.Message;
                return false;
            }
        }

        static string SafeDirOf(string filePath)
        {
            try { return Path.GetDirectoryName(filePath) ?? filePath; }
            catch { return filePath; }
        }

        /// <summary>
        /// 轻量判定目录是否可用于存图：确保目录存在 + 检查只读属性。
        /// 与 ProbeWritable 的区别：不检查盘符、不建多级目录。
        /// 重要：绝不创建临时文件。「创建后立即删除临时文件」是安全软件（火绒/管家/EDR）
        /// 判定可疑行为的典型特征，会触发 UnauthorizedAccessException 误报无权限。
        /// 目录是否真的可写由随后的实际存图（SDK / GDI+）来验证。
        /// </summary>
        static bool ProbeDirectoryWritable(string dir, out string error)
        {
            error = string.Empty;
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                if (!Directory.Exists(dir))
                {
                    error = "目录无法创建：" + dir;
                    return false;
                }
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReadOnly) != 0)
                    {
                        error = "目录是只读属性：" + dir;
                        return false;
                    }
                }
                catch { /* 属性读取失败不作为判据，交给实际存图验证 */ }
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                error = "目录没有写入权限（访问被拒绝）：" + dir;
                return false;
            }
            catch (IOException ex)
            {
                error = "目录不可用：" + ex.Message + "（" + dir + "）";
                return false;
            }
            catch (Exception ex)
            {
                error = "目录检查失败：" + ex.GetType().Name + "：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// ProbeDirectoryWritable 的公开诊断版本，供 GDI+ 失败现场定位原因。
        /// </summary>
        public static bool ProbeDirectoryWritableForDiagnose(string dir, out string error)
        {
            return ProbeDirectoryWritable(dir, out error);
        }

        /// <summary>
        /// 探测某文件是否可被独占写入（用于 GDI+/SDK 保存前预判）。
        /// 目标已存在且被其他进程独占时返回 false —— 这正是 Bitmap.Save 抛
        /// “GDI+ 中发生一般性错误”的典型原因（错误信息极具误导性）。
        /// 文件不存在时改为真实探测其父目录是否可写（原实现直接 return true，
        /// 会把「目录只读/权限拒绝」误判为可写，导致后续保存仍失败）。
        /// </summary>
        /// <param name="filePath">目标文件路径</param>
        /// <param name="error">不可写时的中文原因</param>
        public static bool ProbeWritableFile(string filePath, out string error)
        {
            error = string.Empty;
            try
            {
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    error = "目标文件路径为空";
                    return false;
                }
                if (!File.Exists(filePath))
                {
                    // 文件不存在：不能无条件放行，必须真实探测父目录可写性。
                    // 否则「保存路径是只读目录 / 权限被拒」会被误判为可写，
                    // SDK/GDI+ 保存时抛「一般性错误」，用户却被误导去关杀软。
                    string dir = null;
                    try { dir = Path.GetDirectoryName(filePath); } catch { dir = null; }
                    if (string.IsNullOrEmpty(dir)) return true; // 仅文件名，落当前目录
                    return ProbeDirectoryWritable(dir, out error);
                }
                // 以独占方式短暂打开：能被我们打开说明没有其他进程持有，可覆盖
                using (new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                error = "目标文件被占用或只读（可能正在其他程序中打开）";
                return false;
            }
            catch (IOException)
            {
                error = "目标文件正被其他程序占用（请关闭预览/图片查看器后重试）";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + "：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 为保存操作挑一个可用的文件名：若目标已存在或被占用，则追加 _1/_2… 直到可用。
        /// 仅修改文件名部分，目录与扩展名保持不变。
        /// </summary>
        /// <param name="desiredPath">期望的完整文件路径</param>
        /// <param name="finalPath">输出：实际可用的完整路径</param>
        /// <param name="error">失败原因</param>
        /// <returns>找到可用文件名返回 true</returns>
        public static bool ResolveAvailableFile(string desiredPath, out string finalPath, out string error)
        {
            return ResolveAvailableFile(desiredPath, null, out finalPath, out error);
        }

        /// <summary>
        /// 为保存操作挑一个可用的文件名，并可显式排除若干「已知不可用」的路径。
        /// 典型场景：SDK 存图失败后在目标路径留下半成品/未释放句柄，GDI 兜底必须
        /// 换一个不同文件名才不会撞上「自己占用的文件」（GDI+ 一般性错误的真因）。
        /// </summary>
        /// <param name="desiredPath">期望的完整文件路径</param>
        /// <param name="rejected">需要跳过的完整路径集合（可为 null）</param>
        /// <param name="finalPath">输出：实际可用的完整路径</param>
        /// <param name="error">失败原因</param>
        /// <returns>找到可用文件名返回 true</returns>
        public static bool ResolveAvailableFile(string desiredPath, ICollection<string> rejected, out string finalPath, out string error)
        {
            finalPath = desiredPath;
            error = string.Empty;
            try
            {
                if (string.IsNullOrWhiteSpace(desiredPath))
                {
                    error = "目标文件路径为空";
                    return false;
                }
                string dir = Path.GetDirectoryName(desiredPath);
                string name = Path.GetFileNameWithoutExtension(desiredPath);
                string ext = Path.GetExtension(desiredPath);

                // 先确保目录存在，否则后续探测全部无意义
                if (!EnsureDirectoryFor(desiredPath, out error)) return false;

                HashSet<string> rejectedSet = null;
                if (rejected != null && rejected.Count > 0)
                {
                    rejectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string r in rejected) if (!string.IsNullOrEmpty(r)) rejectedSet.Add(r);
                }

                string candidate = desiredPath;
                for (int i = 0; i <= 100; i++)
                {
                    if (i > 0)
                    {
                        candidate = Path.Combine(dir ?? string.Empty, name + "_" + i + ext);
                    }
                    // 被显式排除的路径（SDK 失败残留）直接跳过
                    if (rejectedSet != null && rejectedSet.Contains(candidate)) continue;
                    // 文件名被占用则换下一个；未被占用即采用
                    if (ProbeWritableFile(candidate, out error))
                    {
                        finalPath = candidate;
                        error = string.Empty;
                        return true;
                    }
                }
                error = "连续 100 个候选文件名均不可用：" + error;
                return false;
            }
            catch (Exception ex)
            {
                error = "生成可用文件名失败：" + ex.GetType().Name + "：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 估算指定目录所在盘的剩余空间（字节）；取不到返回 -1。
        /// </summary>
        public static long FreeBytesOf(string path)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(path));
                if (string.IsNullOrEmpty(root)) return -1;
                DriveInfo d = new DriveInfo(root);
                return d.IsReady ? d.AvailableFreeSpace : -1;
            }
            catch { return -1; }
        }
    }
}
