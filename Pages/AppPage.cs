using System;
using System.Net;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>主窗口给页面用的能力</summary>
    internal interface IShell
    {
        /// <summary>写日志（任何线程都可以调）</summary>
        void Log(string message);

        Task<bool> ConfirmAsync(string title, string message, string okText);

        /// <summary>Modbus 从站绑定的本机地址（设置页填的）；不合法返回 false（原因写日志）</summary>
        bool TryGetBindAddress(out IPAddress address);

        /// <summary>跳转到指定页面</summary>
        void NavigateTo(AppPage page);
    }

    /// <summary>页面要的依赖</summary>
    internal sealed record PageServices(DeviceFleet Fleet, ProjectSession Session, IShell Shell);

    /// <summary>
    /// 一个页面：自己带导航项，自己刷新。主窗口只按这个基类管理页面，不认识具体是哪一种。
    /// </summary>
    public abstract class AppPage : UserControl
    {
        internal AppPage(PageServices services, NavItemVm nav)
        {
            Fleet = services.Fleet;
            Session = services.Session;
            Shell = services.Shell;
            Nav = nav;
        }

        internal NavItemVm Nav { get; }

        private protected DeviceFleet Fleet { get; }

        /// <summary>当前加载的项目</summary>
        private protected ProjectSession Session { get; }

        private protected IShell Shell { get; }

        private protected void Log(string message) => Shell.Log(message);

        /// <summary>设备增减了：重新取自己关心的那一类</summary>
        internal virtual void OnFleetChanged()
        {
        }

        /// <summary>换了项目：参数框跟着项目走的默认值在这里填</summary>
        internal virtual void OnProjectsChanged()
        {
        }

        /// <summary>界面定时器每拍都调，不管显不显示：只做导航摘要、采样这些轻活</summary>
        internal virtual void OnTick()
        {
        }

        /// <summary>只在显示着的时候调（每拍一次，切过来时马上一次）：刷新页面内容</summary>
        internal virtual void Render()
        {
        }

        /// <summary>本页当前是否有在跑设备（用于侧边栏自动聚焦与「仅活跃」筛选）</summary>
        internal virtual bool HasDevices => false;

        /// <summary>底部「选中设备操作」页签的标题</summary>
        internal virtual string OpsTabTitle => "选中车操作";

        // ===== 输入框解析 =====

        private protected static int ParseInt(string text, int fallback) => int.TryParse((text ?? "").Trim(), out int value) ? value : fallback;

        private protected static int ParseInt(TextBox box, int fallback, int min, int max) => Math.Clamp(ParseInt(box.Text, fallback), min, max);

        /// <summary>"0,1,2" → 字节；空串得到空数组，有一项不是 0–255 返回 false</summary>
        private protected static bool TryParseBytes(string text, out byte[] bytes)
        {
            var parts = (text ?? "").Split(new[] { ',', ' ', ';', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            bytes = new byte[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!byte.TryParse(parts[i], out bytes[i]))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
