using System;
using System.IO;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 运行数据目录：证书、日志、报文追踪、外观设置统一放在项目目录下的 data。
    /// 优先用环境变量 RGV_SIM_DATA 覆盖；否则从程序目录往上找工程文件，找不到（发布目录）就用程序目录下的 data。
    /// </summary>
    public static class AppPaths
    {
        private static readonly Lazy<string> Root = new(ResolveRoot);

        /// <summary>运行数据根目录，例如 D:\...\RCS.Tools.RgvSimulatorGui\data</summary>
        public static string DataRoot => Root.Value;

        /// <summary>OPC UA 证书目录</summary>
        public static string PkiRoot => Path.Combine(DataRoot, "pki");

        /// <summary>按天日志目录</summary>
        public static string LogFolder => Path.Combine(DataRoot, "logs");

        /// <summary>报文追踪目录</summary>
        public static string TraceFolder => Path.Combine(DataRoot, "trace");

        /// <summary>界面配色 / 主题设置</summary>
        public static string AppearanceFile => Path.Combine(DataRoot, "appearance.txt");

        /// <summary>界面里上次选的项目（config 下的目录名，一行一个）</summary>
        public static string ProjectsFile => Path.Combine(DataRoot, "projects.txt");

        private static string ResolveRoot()
        {
            string overridden = Environment.GetEnvironmentVariable("RGV_SIM_DATA");
            if (!string.IsNullOrWhiteSpace(overridden))
            {
                return Path.GetFullPath(overridden);
            }

            // Debug 运行：从 bin\Debug\net8.0-windows 往上找到工程目录；发布目录找不到工程文件时落在程序目录下。
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "RCS.Tools.RgvSimulatorGui.csproj")))
                {
                    return Path.Combine(dir.FullName, "data");
                }
            }
            return Path.Combine(AppContext.BaseDirectory, "data");
        }
    }
}
