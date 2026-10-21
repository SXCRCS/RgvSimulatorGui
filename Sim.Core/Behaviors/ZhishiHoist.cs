using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;
using System;
using System.Linq;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    /// <summary>
    /// 直接按字段名读写报文区（PLC 型设备用）：握手位要立即写，WCS 还会写反馈区（提升机的 taskUpdate=2 写在反馈区）。
    /// 由 Modbus 宿主在扫描模式下提供。
    /// </summary>
    internal interface IFieldPort
    {
        long Command(string name);
        void SetCommand(string name, long value);
        long Feedback(string name);
        void SetFeedback(string name, long value);
    }

    /// <summary>扫描型设备：宿主把报文区交给它，它每个扫描周期自己去读写区</summary>
    internal interface IScannedDevice
    {
        IFieldPort Port { get; set; }
    }

    /// <summary>
    /// 智世提升机（协议 V2.3，字段表 zhishi-hoist-2.3），由原 Devices/Hoist.cs 的 HoistBehavior 原样迁来：
    /// <para>PLC 每 <see cref="ScanMs"/>（250 ms）扫描一次：跳生命计数、处理 WCS 写区（任务 / 交互握手 / 暂停 / 复位 / 任务初始化）、推进平台，
    /// 然后整块刷新反馈区。握手位（updateCode、taskType、taskStatus、stepType、taskUpdate、stepUpdate）是立即写的，其余反馈字段只在扫描时刷新——
    /// 和老代码一样，所以 <see cref="Fill"/> 给的是上一次扫描时的快照。</para>
    /// <para>输送线呼叫（交互规则的 hoist.call）：占用提升机（反馈区显示 10 万起的搬运号）、升降到层，交接由规则的 transfer 完成；
    /// 卸货完成时写完成并释放（老代码 HoistTransferLink 的 BeginLocal / MoveLocal / EndLocal）。</para>
    /// </summary>
    internal sealed class ZhishiHoist : IDeviceBehavior, IScannedDevice, ICargoHolder, IOperationStatus, IFieldEditable
    {
        private const int DockMs = 500;                 // 提升机已在本层时，从呼叫到"对接到位 + 允许"的应答时间（老代码 2 个周期）
        private static uint _localSequence = 100000;    // 输送线 PLC 的搬运号段，不与 WCS 的 1001–30000 冲突

        private bool _taskAckPending;
        private bool _completionPending;
        private bool _localMove;
        private double _scanMs;
        private double _dockLeftMs;
        private Fields _lastCommand;                    // 上一次扫描结束时的写区（判断 WCS 新写入）
        private bool _ackSeen;                          // 上一次扫描已看到 WCS 在反馈区写的 taskUpdate=2
        private Fields _snapshot = new();
        private Cargo _cargo;

        public ZhishiHoist(int lifterCode, int layerCount, int currentLayer, Action<string> log = null)
        {
            LifterCode = lifterCode;
            LayerCount = Math.Max(1, layerCount);
            CurrentLayer = Math.Clamp(currentLayer, 1, LayerCount);
            TargetLayer = CurrentLayer;
            PlatformPos = (CurrentLayer - 1) * 3000;
            Log = log ?? (_ => { });
            Capture();
        }

        public DeviceKind Kind => DeviceKind.Hoist;

        public event Action<string, object> Raised;

        public Action<string> Log { get; }

        public IFieldPort Port
        {
            get => _port;
            set
            {
                _port = value;
                _port?.SetCommand("lifterCode", LifterCode);
                _lastCommand = ReadCommand();
            }
        }
        private IFieldPort _port;

        // ===== 参数 =====

        /// <summary>PLC 扫描周期（反馈区整块刷新的间隔）</summary>
        public int ScanMs { get; set; } = 250;

        /// <summary>每个扫描周期平台移动量（250 ms 一轮 ≈ 1.2 m/s，随速度倍率缩放）</summary>
        public int MmPerScan { get; set; } = 300;

        // ===== 状态 =====

        public int LifterCode { get; }
        public int Model { get; set; } = 1;            // 1 WCS 模式
        public int LayerCount { get; set; }
        public int CurrentLayer { get; private set; }
        public int TargetLayer { get; private set; }
        public int PlatformPos { get; private set; }
        public int ChainRun { get; private set; } = 3;  // 1 正转 2 反转 3 静止
        public int Cargo { get; set; } = 1;             // 1 无托盘 2 有托盘
        public int Vehicle { get; set; } = 1;           // 1 无车 2 有车
        public int WarnType { get; set; }
        public int WarnCode { get; set; }
        public int SysStatus { get; private set; } = 1; // 1 正常/执行 2 暂停 3 急停
        public bool LifeCountEnabled { get; set; } = true;
        public bool Busy { get; private set; }
        public uint TaskCode { get; private set; }
        public int TaskType { get; private set; }
        public int LastStepType { get; private set; }
        public int LifeCount { get; private set; }
        public int Paused { get; private set; }

        /// <summary>被输送线呼叫占用（交接进行中，不是 WCS 任务）：期间不接 WCS 任务、反馈非就绪</summary>
        public bool Held { get; private set; }

        /// <summary>WCS 换层任务到层后在等的交互：1 等上料完成、2 等下料完成、0 不在等</summary>
        public int AwaitingStep { get; private set; }

        public bool Moving => Busy && CurrentLayer != TargetLayer;

        /// <summary>交接进度（界面显示用）</summary>
        public string TransferText { get; set; } = "—";

        /// <summary>就绪：model=1、无报警、不在搬运、未被输送线占用、有层位</summary>
        public int Ready => Model == 1 && WarnType == 0 && !Busy && !Held && CurrentLayer != 0 ? 1 : 2;

        // ===== IDeviceBehavior =====

        /// <summary>扫描型：WCS 写入在扫描时自己读写区，这里不处理</summary>
        public void OnWrite(Fields command)
        {
        }

        public void Tick(TimeSpan elapsed)
        {
            double ms = elapsed.TotalMilliseconds;
            if (_dockLeftMs > 0)
            {
                _dockLeftMs -= ms;
            }
            _scanMs += ms;
            if (_scanMs < ScanMs)
            {
                return;
            }
            // yzc 一拍只扫描一次（卡顿后不补扫，避免几次变化合成一帧）
            _scanMs = Math.Min(_scanMs - ScanMs, ScanMs);
            Scan();
        }

        /// <summary>一次 PLC 扫描（老代码 HoistBehavior.Tick + AckTaskUpdateIfRead）</summary>
        private void Scan()
        {
            if (LifeCountEnabled)
            {
                LifeCount = (LifeCount + 1) & 0xFFFF;
            }

            if (_port != null)
            {
                // yzc WCS 写区有新写入：这一拍只记下，下一拍再处理（至少隔一拍，回放 50 ms 采样能先看到写入本身；消掉阶段 2 的 cq-06 时序竞争）
                var command = ReadCommand();
                if (SameCommand(command, _lastCommand))
                {
                    HandleWcsWrites();
                }
                _lastCommand = command;

                if (_taskAckPending)
                {
                    _port.SetCommand("taskUpdate", 0);    // 上一轮给 WCS 的"已读"只保留一个周期（同一拍里就清掉，和老代码一样）
                    _taskAckPending = false;
                }
            }

            // 暂停或报警时平台停住（报警复位后继续）
            if (Busy && Paused == 0 && WarnType == 0 && CurrentLayer != TargetLayer)
            {
                int step = Math.Max(1, (int)Math.Round(MmPerScan * World.SimClock.Speed));
                int target = (TargetLayer - 1) * 3000;
                if (PlatformPos < target)
                {
                    PlatformPos = Math.Min(target, PlatformPos + step);
                    ChainRun = 1;
                }
                else if (PlatformPos > target)
                {
                    PlatformPos = Math.Max(target, PlatformPos - step);
                    ChainRun = 2;
                }
                if (PlatformPos == target)
                {
                    CurrentLayer = TargetLayer;
                    ChainRun = 3;
                    if (_localMove)
                    {
                        _localMove = false;               // 输送线呼叫的升降：到层即可，交接由规则接着做
                        Busy = false;
                    }
                    else
                    {
                        ArriveWcsTask();
                    }
                    Raised?.Invoke("arrive", CurrentLayer);
                }
            }

            Capture();
            if (_port != null)
            {
                _lastCommand = ReadCommand();
                AckTaskUpdateIfRead();
            }
        }

        private Fields ReadCommand()
        {
            var fields = new Fields();
            if (_port != null)
            {
                foreach (var name in new[] { "taskCode", "taskType", "direction", "layer", "taskUpdate", "stepType", "stepUpdate", "longLevel", "sysStop", "sysRest", "taskInit" })
                {
                    fields[name] = _port.Command(name);
                }
            }
            return fields;
        }

        private static bool SameCommand(Fields a, Fields b) => b != null && a.All(p => b.TryGetValue(p.Key, out var v) && Fields.Same(p.Value, v));

        /// <summary>处理 WCS 写区：taskUpdate / stepUpdate 握手、暂停、复位（老代码原样）</summary>
        private void HandleWcsWrites()
        {
            var p = _port;
            if (p.Command("sysRest") == 1)
            {
                WarnType = 0;
                WarnCode = 0;
                Paused = 0;
                SysStatus = 1;
                p.SetCommand("sysRest", 0);
            }

            long stop = p.Command("sysStop");
            if (stop == 1)
            {
                Paused = 1;
                SysStatus = 2;
            }
            else if (stop == 2)
            {
                Paused = 0;
                SysStatus = 1;
            }

            // 新任务：WCS 写 taskUpdate=1（被输送线占用时不接，等交接结束、就绪后再接）
            if (p.Command("taskUpdate") == 1 && !Busy && !Held)
            {
                TaskCode = (uint)p.Command("taskCode");
                TaskType = (int)p.Command("taskType");
                int layer = (int)p.Command("layer");
                p.SetCommand("taskUpdate", 2);         // 已读任务
                _taskAckPending = true;
                if (layer >= 1 && layer <= LayerCount && layer != CurrentLayer)
                {
                    TargetLayer = layer;
                    Busy = true;
                    SysStatus = 1;
                    Raised?.Invoke("depart", CurrentLayer);
                }
                else
                {
                    ArriveWcsTask();
                }
            }

            // 换层任务等交互完成：WCS 写 stepType=1/2 + stepUpdate=1 → 置 stepUpdate=2（已读），任务完成
            if (AwaitingStep != 0 && p.Command("stepUpdate") == 1 && p.Command("stepType") == AwaitingStep)
            {
                p.SetCommand("stepUpdate", 2);
                AwaitingStep = 0;
                TransferText = "—";
                FinishTask();
            }

            // 任务初始化：放弃当前 WCS 任务，回到就绪
            if (p.Command("taskInit") == 1)
            {
                p.SetCommand("taskInit", 0);
                if (!_localMove)
                {
                    Busy = false;
                    TargetLayer = CurrentLayer;
                    ChainRun = 3;
                }
                AwaitingStep = 0;
                TransferText = "—";
                p.SetFeedback("stepType", 0);
                p.SetFeedback("stepUpdate", 0);
            }

            // WCS 已读交互（stepUpdate=2）→ 清掉交互位
            if (p.Command("stepUpdate") == 2)
            {
                p.SetCommand("stepUpdate", 0);
                p.SetCommand("stepType", 0);
                p.SetFeedback("stepUpdate", 0);
                p.SetFeedback("stepType", 0);
            }
        }

        /// <summary>WCS 任务到层：换层 2、3 报上料就绪，4、5 报下料就绪，等 WCS 写交互完成；其他类型到层即完成</summary>
        private void ArriveWcsTask()
        {
            ChainRun = 3;
            int step = TaskType switch { 2 or 3 => 1, 4 or 5 => 2, _ => 0 };
            if (step == 0)
            {
                FinishTask();
                return;
            }
            Busy = true;
            TargetLayer = CurrentLayer;
            AwaitingStep = step;
            TransferText = step == 1 ? $"换层任务 {TaskCode}：等车进入（上料完成）" : $"换层任务 {TaskCode}：等车离开（下料完成）";
            LastStepType = step;
            _port?.SetFeedback("stepType", step);
            _port?.SetFeedback("stepUpdate", 1);
        }

        private void FinishTask()
        {
            Busy = false;
            ChainRun = 3;
            if (_port != null)
            {
                _port.SetFeedback("updateCode", TaskCode);
                _port.SetFeedback("taskType", TaskType);
                _port.SetFeedback("taskStatus", 1);
                _port.SetFeedback("taskUpdate", 1);
            }
            _completionPending = true;
            LastStepType = TaskType switch { 6 => 1, 7 => 2, _ => 0 };
            if (LastStepType != 0 && _port != null)
            {
                _port.SetFeedback("stepType", LastStepType);
                _port.SetFeedback("stepUpdate", 1);
            }
        }

        /// <summary>WCS 已读任务更新（反馈区 taskUpdate=2，或写区的旧做法）时清掉我们写的 1；至少隔一拍</summary>
        private void AckTaskUpdateIfRead()
        {
            bool read = _completionPending && (_port.Feedback("taskUpdate") == 2 || _port.Command("taskUpdate") == 2);
            if (read && _ackSeen)
            {
                _port.SetFeedback("taskUpdate", 0);
                _port.SetCommand("taskUpdate", 0);
                _completionPending = false;
                _lastCommand = ReadCommand();
                read = false;
            }
            _ackSeen = read;
        }

        /// <summary>扫描结束时的反馈快照（老代码 WriteFeedback 那些字段）</summary>
        private void Capture()
        {
            _snapshot = new Fields
            {
                ["lifeCount"] = (long)LifeCount,
                ["lifterCode"] = (long)LifterCode,
                ["model"] = (long)Model,
                ["warnType"] = (long)WarnType,
                ["warnCode"] = (long)WarnCode,
                ["cargo"] = (long)Cargo,
                ["vehicle"] = (long)Vehicle,
                ["taskCode"] = (long)TaskCode,
                ["layerCount"] = (long)LayerCount,
                ["currentLayer"] = (long)CurrentLayer,
                ["platformPos"] = (long)Math.Clamp(PlatformPos, 0, 65535),
                ["chainRun"] = (long)ChainRun,
                ["ready"] = (long)Ready,
                ["sysStatus"] = (long)SysStatus
            };
        }

        public void Fill(Fields feedback)
        {
            foreach (var pair in _snapshot)
            {
                feedback[pair.Key] = pair.Value;
            }
        }

        // ===== 界面 / 回放用 =====

        /// <summary>手动置层：直接跳到该层的平台高度（视为放弃当前换层任务）</summary>
        public void ForceLayer(int layer)
        {
            CurrentLayer = Math.Clamp(layer, 1, LayerCount);
            TargetLayer = CurrentLayer;
            PlatformPos = (CurrentLayer - 1) * 3000;
            ChainRun = 3;
            Busy = false;
            AwaitingStep = 0;
        }

        // ===== 输送线呼叫（老代码 HoistTransferLink 调的那几个）=====

        private void BeginLocal(uint taskCode, int taskType)
        {
            Held = true;
            TaskCode = taskCode;
            TaskType = taskType;
        }

        private void MoveLocal(int layer)
        {
            if (layer < 1 || layer > LayerCount || layer == CurrentLayer)
            {
                return;
            }
            TargetLayer = layer;
            Busy = true;
            _localMove = true;
            Raised?.Invoke("depart", CurrentLayer);
        }

        /// <summary>输送线呼叫的搬运结束：反馈区写完成任务号与状态（不置 taskUpdate），释放占用</summary>
        private void EndLocal()
        {
            if (_port != null)
            {
                _port.SetFeedback("updateCode", TaskCode);
                _port.SetFeedback("taskType", TaskType);
                _port.SetFeedback("taskStatus", 1);
            }
            Held = false;
            TransferText = "—";
            // yzc 老代码在扫描之后才写完成，下一次整块刷新要隔一个扫描周期：完成帧和"无货 + 就绪"那一帧分开（基线如此）
            _scanMs = 0;
        }

        private void AbortLocal()
        {
            Held = false;
            if (_localMove)
            {
                _localMove = false;
                Busy = false;
                TargetLayer = CurrentLayer;
                ChainRun = 3;
            }
            _dockLeftMs = 0;
            TransferText = "—";
        }

        // ===== 交互层 =====

        // yzc 字段表页手改：和提升机表格里能改的一致（当前层走 ForceLayer，取值 1..层数）
        private static readonly string[] Editable = { "model", "warnType", "cargo", "vehicle", "currentLayer", "warnCode" };

        public System.Collections.Generic.IReadOnlyCollection<string> EditableFields => Editable;

        public bool TrySetField(string field, long value, out string error)
        {
            error = null;
            switch (field)
            {
                case "model": Model = (int)value; break;
                case "warnType": WarnType = (int)value; break;
                case "cargo": Cargo = (int)value; break;
                case "vehicle": Vehicle = (int)value; break;
                case "warnCode": WarnCode = (int)value; break;
                case "currentLayer":
                    if (value < 1 || value > LayerCount)
                    {
                        error = $"层号要填 1-{LayerCount}";
                        return false;
                    }
                    ForceLayer((int)value);
                    break;
                default: error = $"{field} 不能手改"; return false;
            }
            return true;
        }

        public object Get(string name) => name switch
        {
            "layer" => CurrentLayer,
            "busy" => Moving,                    // yzc 只算平台在升降：WCS 换层任务等车进出时 Busy 也为真，拿它判车进轿厢会误报
            "ready" => Ready == 1,
            "hasCar" => Vehicle == 2,
            "hasCargo" => Cargo == 2,
            "cargo" => Cargo == 2 ? _cargo ?? new Cargo { Placeholder = true } : null,
            "fault" => WarnType != 0 || Paused == 1 || Model != 1,
            "held" => Held,
            _ => null
        };

        public void Invoke(string operation, params object[] args)
        {
            switch (operation)
            {
                case "call":
                    {
                        // yzc 输送线呼叫：没占用就先占用（反馈区显示搬运号、非就绪），再升降到层；已在本层要经对接应答
                        int layer = Convert.ToInt32(args[0]);
                        if (!Held)
                        {
                            BeginLocal(++_localSequence, 6);
                        }
                        if (layer != CurrentLayer)
                        {
                            MoveLocal(layer);
                            _dockLeftMs = 0;
                            TransferText = $"输送线呼叫：前往 {layer} 层";
                        }
                        else
                        {
                            _dockLeftMs = DockMs;
                            TransferText = $"输送线呼叫：{layer} 层对接中";
                        }
                        break;
                    }
                case "release":
                    if (Held)
                    {
                        AbortLocal();
                    }
                    break;
                case "setHasCar":
                    Vehicle = Convert.ToBoolean(args[0]) ? 2 : 1;
                    break;
                case "set":
                    switch ((string)args[0])
                    {
                        case "hasCar": Vehicle = Expr.Truthy(args[1]) ? 2 : 1; break;
                        case "hasCargo": Cargo = Expr.Truthy(args[1]) ? 2 : 1; break;
                        default: throw new ArgumentException($"提升机不能 set {args[0]}");
                    }
                    break;
                default:
                    throw new ArgumentException($"提升机没有操作 {operation}");
            }
        }

        public bool Done(string operation) => operation != "call" || (!Moving && _dockLeftMs <= 0);

        // ===== 交接 =====

        public int TransferMs => 0;

        public Cargo PeekCargo() => Cargo == 2 ? _cargo ?? new Cargo() : null;

        public bool CanGive(DeviceKind to) => Cargo == 2;

        public bool CanTake(DeviceKind from) => Cargo == 1;

        public void BeginTransfer(bool asSource, Cargo cargo) =>
            TransferText = asSource ? "送出中" : "接货中";   // 老代码交接时提升机不改链条状态（基线如此）

        public void PauseTransfer(bool asSource, bool paused, Cargo cargo)
        {
        }

        public void CancelTransfer(bool asSource) => TransferText = "—";

        public Cargo GiveCargo(DeviceKind to)
        {
            var cargo = PeekCargo();
            Cargo = 1;
            _cargo = null;
            if (Held)
            {
                EndLocal();                      // L8 送出完成：写完成、释放
            }
            return cargo;
        }

        public void TakeCargo(Cargo cargo, DeviceKind from, bool afterTransfer)
        {
            Cargo = 2;
            _cargo = cargo;
            if (Held)
            {
                TaskType = 7;                    // L7 接收到位：之后这次搬运按"输送出"报
                TransferText = "已接货";
            }
        }
    }
}
