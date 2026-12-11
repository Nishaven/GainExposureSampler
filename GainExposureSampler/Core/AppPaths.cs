// ============================================================
// 文件：AppPaths.cs
// 模块：Core（运行期路径）
// 说明：解析软件各类运行期资料（配置、日志、采样图片）的存放根目录：
//       优先取环境变量，其次自 exe 向上查找工程根（含 GainExposureSampler.sln 的目录），
//       都找不到时退化为 exe 所在目录，保证脱离源码目录单独部署也可用。
// ============================================================
using System;
using System.IO;

namespace GainExposureSampler.Core
{
    /// <summary>
    /// 运行期路径解析器：统一提供 配置目录 / 日志目录 / 默认采样图片目录。
    /// </summary>
    public static class AppPaths
    {
        /// <summary>工程根目录下的资料文件夹名（与 exe 分离，便于源码与产物各自归档）</summary>
        public const string DataFolderName = "运行资料";

        static readonly Lazy<PathsInfo> s_Info = new Lazy<PathsInfo>(Resolve);

        /// <summary>
        /// 解析后的路径集合
        /// </summary>
        public class PathsInfo
        {
            /// <summary>exe 所在目录</summary>
            public string ExeDirectory;
            /// <summary>运行期资料根目录</summary>
            public string DataRoot;
            /// <summary>配置目录（DataRoot\Configurations）</summary>
            public string ConfigDirectory;
            /// <summary>日志目录（DataRoot\Log）</summary>
            public string LogDirectory;
            /// <summary>默认采样图片目录（DataRoot\采样图片）</summary>
            public string ImageDirectory;
            /// <summary>VIDI 识别结果输出目录（DataRoot\识别结果）</summary>
            public string RecognitionDirectory;
            /// <summary>VIDI 模型目录（DataRoot\VIDI模型）：放入 .vrws 即可在识别窗口下拉中选择</summary>
            public string VidiModelDirectory;
            /// <summary>资料根目录来源说明（用于日志与界面提示）</summary>
            public string DataRootSource;
        }

        /// <summary>当前路径集合</summary>
        public static PathsInfo Info { get { return s_Info.Value; } }

        /// <summary>
        /// 确保各运行期目录存在（幂等）。
        /// </summary>
        public static void EnsureDirectories()
        {
            EnsureDir(Info.ConfigDirectory);
            EnsureDir(Info.LogDirectory);
        }

        /// <summary>确保 VIDI 相关目录存在（识别结果、模型），并返回识别结果目录</summary>
        public static string EnsureRecognitionDirectories()
        {
            EnsureDir(Info.VidiModelDirectory);
            EnsureDir(Info.RecognitionDirectory);
            return Info.RecognitionDirectory;
        }

        static void EnsureDir(string dir)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
            }
            catch { /* 目录创建失败时由上层日志提示，不阻塞启动 */ }
        }

        static PathsInfo Resolve()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            try { exeDir = Path.GetFullPath(exeDir); } catch { }

            string dataRoot = null;
            string source = "exe 目录";

            // 1) 环境变量显式指定（部署/多实例场景）
            string env = Environment.GetEnvironmentVariable("GES_DATA_ROOT");
            if (!string.IsNullOrEmpty(env))
            {
                try { dataRoot = Path.GetFullPath(env); source = "环境变量 GES_DATA_ROOT"; }
                catch { dataRoot = null; }
            }

            // 2) 自 exe 目录向上查找工程根（存在 sln 或 参考工程 标记），
            //    使开发期直接编译运行时资料落在“增益曝光采样工程\运行资料”下
            if (dataRoot == null)
            {
                DirectoryInfo dir = TryDir(exeDir);
                for (int i = 0; i < 8 && dir != null; i++)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "GainExposureSampler.sln")))
                    {
                        dataRoot = Path.Combine(dir.FullName, DataFolderName);
                        source = "工程根目录（" + dir.FullName + "）";
                        break;
                    }
                    dir = dir.Parent;
                }
            }

            // 3) 退化为 exe 目录
            if (dataRoot == null)
            {
                dataRoot = Path.Combine(exeDir, DataFolderName);
                source = "exe 目录";
            }

            PathsInfo info = new PathsInfo();
            info.ExeDirectory = exeDir;
            info.DataRoot = dataRoot;
            info.DataRootSource = source;
            info.ConfigDirectory = Path.Combine(dataRoot, "Configurations");
            info.LogDirectory = Path.Combine(dataRoot, "Log");
            info.ImageDirectory = Path.Combine(dataRoot, "采样图片");
            info.RecognitionDirectory = Path.Combine(dataRoot, "识别结果");
            info.VidiModelDirectory = Path.Combine(dataRoot, "VIDI模型");
            EnsureDir(info.ConfigDirectory);
            EnsureDir(info.LogDirectory);
            return info;
        }

        static DirectoryInfo TryDir(string path)
        {
            try { return new DirectoryInfo(path); }
            catch { return null; }
        }
    }
}
