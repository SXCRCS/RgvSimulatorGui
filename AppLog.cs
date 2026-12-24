using System;
using System.IO;
using System.Windows.Threading;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 运行日志：任何线程都能写，转到界面线程后写进按天的日志文件并通知窗口。
    /// 不在调用线程上写文件，免得拖慢 50 ms 时钟和报文收发
    /// </summary>
    internal sealed class AppLog
    {
        private readonly Dispatcher _dispatcher;
        private bool _fileFailed;

        public AppLog(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
        }

        /// <summary>写了一行（界面线程）</summary>
        public event Action<string> Written;

        public string FilePath { get; } = Path.Combine(AppPaths.LogFolder, $"{DateTime.Now:yyyyMMdd}.log");

        public void Write(string message)
        {
            string line = $"{DateTime.Now:HH:mm:ss.fff} {message}";
            if (_dispatcher.CheckAccess())
            {
                Append(line);
            }
            else
            {
                _dispatcher.BeginInvoke(new Action(() => Append(line)));
            }
        }

        private void Append(string line)
        {
            Written?.Invoke(line);
            if (_fileFailed)
            {
                return;
            }
            try
            {
                Directory.CreateDirectory(AppPaths.LogFolder);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _fileFailed = true;   // 写不了不影响模拟，只提示一次
                Written?.Invoke($"日志文件写不了，之后只显示在窗口里：{ex.Message}");
            }
        }
    }
}
