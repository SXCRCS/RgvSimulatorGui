using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 不点界面也能用：命令行 --scenario 文件（回放用例的 sim 段）启动时按它建设备；--control 端口开本机控制口做故障注入。
    /// 两者都落到界面上同样的入口（填参数框再点启动、选中车面板上的按钮），和人手操作效果一致。
    /// </summary>
    public partial class MainWindow
    {
        private ControlServer _control;
        private volatile bool _scenarioReady = true;
        private int _carBusyHoldMs = 600;

        /// <summary>启动参数：--scenario 的内容（null = 没给）、--control 端口（0 = 不开）</summary>
        internal JsonObject Scenario { get; init; }

        internal int ControlPort { get; init; }

        /// <summary>窗口加载完调用：先开控制口（ping 在场景建好之前回"未就绪"），再按场景建设备</summary>
        private async Task StartAutomationAsync()
        {
            if (ControlPort > 0)
            {
                try
                {
                    _control = new ControlServer(ControlPort, request => Dispatcher.InvokeAsync(() => HandleControlAsync(request)).Task.Unwrap());
                    _control.Start();
                    Log($"控制口已开：127.0.0.1:{ControlPort}（回放工具用）");
                }
                catch (Exception ex)
                {
                    Log($"控制口 {ControlPort} 开不了：{ex.Message}");
                }
            }
            if (Scenario != null)
            {
                _scenarioReady = false;
                try
                {
                    await ApplyScenarioAsync(Scenario);
                }
                catch (Exception ex)
                {
                    Log($"按 --scenario 建设备失败：{ex.Message}");
                }
                _scenarioReady = true;
            }
        }

        private void StopAutomation() => _control?.Dispose();

        /// <summary>sim 段（格式见回归 README 第 2 节）：按提升机、输送线、世仓车、智世车的顺序建</summary>
        private async Task ApplyScenarioAsync(JsonObject sim)
        {
            static string Text(JsonNode value, object fallback) => value?.ToString() ?? fallback.ToString();
            if (sim["hoists"] is JsonObject hoists)
            {
                HoistCountBox.Text = Text(hoists["count"], 2);
                HoistPortBox.Text = Text(hoists["port"], 502);
                HoistLayerBox.Text = Text(hoists["layers"], 3);
                HoistStartLayerBox.Text = Text(hoists["startLayer"], 1);
                StartHoists();
            }
            if (sim["conveyors"] is JsonObject conveyors)
            {
                ConveyorPortBox.Text = Text(conveyors["port"], 55100);
                ConveyorServerBox.Text = Text(conveyors["server"], "S7 connection_19");
                ConveyorStartIdBox.Text = Text(conveyors["startId"], 12001);
                ConveyorCountBox.Text = Text(conveyors["count"], 23);
                ConveyorRunBox.Text = Text(conveyors["runMs"], 1500);
                await StartConveyorsAsync();
            }
            if (sim["hffl"] is JsonObject hffl)
            {
                HfflPortBox.Text = Text(hffl["port"], 55101);
                HfflStartIdBox.Text = Text(hffl["startId"], 1001);
                HfflCountBox.Text = Text(hffl["count"], 1);
                HfflServerPrefixBox.Text = Text(hffl["serverPrefix"], "S7 connection_");
                HfflServerIndexBox.Text = Text(hffl["serverIndex"], 1);
                HfflPositionsBox.Text = Text(hffl["positions"], "01-01-01");
                HfflStepBox.Text = Text(hffl["stepMs"], 1000);
                HfflWorkBox.Text = Text(hffl["workMs"], 1500);
                await StartHfflAsync();
            }
            if (sim["cars"] is JsonObject cars)
            {
                PortBox.Text = Text(cars["port"], 504);
                UnitBox.Text = Text(cars["unit"], 1);
                LocationsBox.Text = Text(cars["locations"], "8267");
                CountBox.Text = Text(cars["count"], 1);
                StepBox.Text = Text(cars["stepMs"], 1000);
                WorkDurBox.Text = Text(cars["workMs"], 1500);
                // 可选：work=1 最短保持（缺省 600，验证"改"的规则时可以临时调回 300 和老模拟器逐帧比）
                _carBusyHoldMs = (int?)cars["busyHoldMs"] ?? 600;
                StartCars();
            }
            Log("已按 --scenario 建好设备");
        }

        /// <summary>控制口的一条请求（界面线程）</summary>
        private Task<string> HandleControlAsync(JsonObject request)
        {
            string op = (string)request["op"];
            if (op == "ping")
            {
                return Task.FromResult(_scenarioReady ? null : "场景还没建好");
            }
            if (op != "inject")
            {
                return Task.FromResult($"不认识的 op：{op}");
            }
            string name = (string)request["name"];
            var args = request["args"] as JsonObject;
            bool on = (bool?)args?["on"] ?? true;
            Log($"控制口注入：{name}{(args != null ? " " + args.ToJsonString() : "")}");
            string error = null;
            switch (name)
            {
                // ===== 智世车：作用于表里选中的车（启动后默认选中第一台）=====
                case "car.emptyLift": error = OnCar(c => c.EmptyLift = on); break;
                case "car.chargeNotConnected": error = OnCar(c => c.ChargeNotConnected = on); break;
                case "car.split": error = OnCar(c => c.Split = on); break;
                case "car.fault": error = OnCar(c => CarAction(c, "fault")); break;
                case "car.clearFault": error = OnCar(c => CarAction(c, "clear")); break;
                case "car.dropConnection": error = OnCar(c => CarAction(c, "drop")); break;
                case "car.mute": error = OnCar(c => CarAction(c, "mute")); break;
                case "car.resume": error = OnCar(c => CarAction(c, "resume")); break;
                case "car.dropResponse": error = OnCar(c => CarAction(c, "dropresp")); break;
                case "car.delayResponse": error = OnCar(c => CarAction(c, "delayresp")); break;

                // ===== 世仓车：作用于选中的车 =====
                case "hffl.emptyPick": error = OnHffl(v => v.EmptyPick = on); break;
                case "hffl.chargeNotConnected": error = OnHffl(v => v.ChargeNotConnected = on); break;
                case "hffl.strictStart": error = OnHffl(v => v.StrictStart = on); break;
                case "hffl.estop": error = OnHffl(v => v.EStop = on); break;
                case "hffl.failNextCheck": error = OnHffl(v => HfflAction(v, "checkfail")); break;
                case "hffl.failNextExec": error = OnHffl(v => HfflAction(v, "execfail")); break;
                case "hffl.abort": error = OnHffl(v => HfflAction(v, "abort")); break;
                case "hffl.fault": error = OnHffl(v => HfflAction(v, "fault")); break;
                case "hffl.clearFault": error = OnHffl(v => HfflAction(v, "clear")); break;

                // ===== 输送线：args.device 指定哪一节 =====
                case "conveyor.cargo":
                case "conveyor.fault":
                case "conveyor.clearFault":
                    {
                        int device = (int?)args?["device"] ?? 0;
                        var vm = _conveyors.FirstOrDefault(c => c.Device.DeviceId == device);
                        if (vm == null)
                        {
                            error = $"没有输送线 {device}";
                            break;
                        }
                        if (name == "conveyor.cargo")
                        {
                            vm.HasCargo = on;
                        }
                        else
                        {
                            ConveyorGrid.SelectedItem = vm;
                            ConveyorAction(vm, name == "conveyor.fault" ? "fault" : "clear");
                        }
                        break;
                    }

                // ===== 标准提升机（OPC）：args.device 指定哪台，args.code 故障码（缺省 150）；清故障由 RCS 复位（头先 0 后 4）=====
                case "elevator.fault":
                    {
                        int device = (int?)args?["device"] ?? 0;
                        var elevator = _elevators.FirstOrDefault(h => h.Device == device);
                        if (elevator == null)
                        {
                            error = $"没有提升机 {device}";
                            break;
                        }
                        elevator.Host.Update(b => b.TrySetField("state", (int?)args?["code"] ?? 150, out error));
                        break;
                    }
                default:
                    error = $"注入「{name}」不支持";
                    break;
            }
            return Task.FromResult(error);
        }

        private string OnCar(Action<CarVm> action)
        {
            var car = SelectedCar ?? _cars.FirstOrDefault();
            if (car == null)
            {
                return "没有智世车";
            }
            action(car);
            return null;
        }

        private string OnHffl(Action<HfflCarVm> action)
        {
            var vm = SelectedHfflCar ?? _hfflCars.FirstOrDefault();
            if (vm == null)
            {
                return "没有世仓车";
            }
            action(vm);
            return null;
        }
    }
}
