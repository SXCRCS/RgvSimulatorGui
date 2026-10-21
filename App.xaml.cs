using System;
using System.Linq;
using System.Windows;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 四向车 Modbus 模拟器的可视化外壳（WPF）：一屏起 N 台车，实时看/改反馈寄存器。
    /// 协议层在同工程 Simulator 目录（ModbusTcpSlave / RgvTrack），本工程只做界面。
    /// </summary>
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            // yzc 字段表加载时校验：越界、重叠、缺行为类要用的字段，任一项不通过就拒绝启动
            try
            {
                Protocol.ProtocolCatalog.Current = Protocol.ProtocolCatalog.Load();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"字段表校验不通过，模拟器不启动：{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                    "RGV 模拟器", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
                return;
            }
            Trace.MessageTrace.Enabled = e.Args?.Any(a => string.Equals(a, "--no-trace", StringComparison.OrdinalIgnoreCase)) != true;
            bool autoStart = e.Args?.Any(a => string.Equals(a, "--start", StringComparison.OrdinalIgnoreCase)) == true;
            new MainWindow(autoStart).Show();
        }
    }
}
