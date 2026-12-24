using Kean.Tools.RgvSimulatorGui.Pages;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 不点界面也能用：命令行 --scenario 文件（回放用例的 sim 段）启动时按它建设备；--control 端口开本机控制口做故障注入。
    /// 两者都落到设备页同样的入口（填参数框再点启动、选中车面板上的按钮），和人手操作效果一致。
    /// </summary>
    internal sealed class Automation : IDisposable
    {
        /// <summary>sim 段（格式见回归 README 第 2 节）按这个顺序建</summary>
        private static readonly string[] ScenarioOrder = { "hoists", "conveyors", "hffl", "cars" };

        private readonly IReadOnlyList<DevicePage> _pages;
        private readonly Dispatcher _dispatcher;
        private readonly Action<string> _log;
        private ControlServer _control;
        private bool _ready;

        public Automation(IReadOnlyList<DevicePage> pages, Dispatcher dispatcher, Action<string> log)
        {
            _pages = pages;
            _dispatcher = dispatcher;
            _log = log;
        }

        /// <summary>先开控制口：设备建好之前 ping 回“还没建好”</summary>
        public void Listen(int port)
        {
            try
            {
                _control = new ControlServer(port, request => _dispatcher.InvokeAsync(() => Handle(request)).Task);
                _control.Start();
                _log($"控制口已开：127.0.0.1:{port}（回放工具用）");
            }
            catch (Exception ex)
            {
                _log($"控制口 {port} 开不了：{ex.Message}");
            }
        }

        /// <summary>按用例建设备（null = 没给用例），之后 ping 回就绪</summary>
        public async Task RunAsync(JsonObject scenario)
        {
            if (scenario != null)
            {
                try
                {
                    foreach (var key in ScenarioOrder)
                    {
                        if (scenario[key] is JsonObject section)
                        {
                            await _pages.First(p => p.ScenarioKey == key).ApplyScenarioAsync(section);
                        }
                    }
                    _log("已按 --scenario 建好设备");
                }
                catch (Exception ex)
                {
                    _log($"按 --scenario 建设备失败：{ex.Message}");
                }
            }
            _ready = true;
        }

        /// <summary>控制口的一条请求（界面线程）；返回错误原因，null = 成功</summary>
        private string Handle(JsonObject request)
        {
            string op = (string)request["op"];
            if (op == "ping")
            {
                return _ready ? null : "场景还没建好";
            }
            if (op != "inject")
            {
                return $"不认识的 op：{op}";
            }
            string name = (string)request["name"] ?? "";
            var args = request["args"] as JsonObject;
            _log($"控制口注入：{name}{(args != null ? " " + args.ToJsonString() : "")}");
            var page = _pages.FirstOrDefault(p => p.InjectPrefixes.Contains(name.Split('.')[0]));
            return page == null ? $"注入「{name}」不支持" : page.Inject(name, args);
        }

        public void Dispose() => _control?.Dispose();
    }
}
