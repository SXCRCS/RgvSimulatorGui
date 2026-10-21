using Kean.Tools.RgvSimulatorGui.Behaviors;
using System;

namespace Kean.Tools.RgvSimulatorGui.Interactions
{
    /// <summary>
    /// 货物（设计文档第 7.1 节）：交接时整体从一台设备移到另一台。
    /// 输送线的指令号、运行方向跟着货走（老模拟器的做法），所以也放在这里。
    /// </summary>
    internal sealed class Cargo
    {
        public string PalletId { get; init; }

        /// <summary>最终目标设备号；0 = 未指定</summary>
        public int Destination { get; init; }

        public ushort Instruction { get; init; }

        /// <summary>输送线运行方向：1 正转 2 反转</summary>
        public byte Action { get; init; } = 1;

        /// <summary>车顶起来、但不知道是哪托货（不在输送线口顶的）：只表示车上有货</summary>
        public bool Placeholder { get; init; }

        public override string ToString() => $"货（指令号 {Instruction}，目标 {(Destination > 0 ? Destination : "未指定")}）";
    }

    /// <summary>
    /// 能参与 transfer 的设备（车、提升机、输送线）。由交互层在仿真时钟里、设备锁内调用。
    /// </summary>
    internal interface ICargoHolder
    {
        /// <summary>当前的货（看一眼，不拿走）；没有返回 null</summary>
        Cargo PeekCargo();

        /// <summary>现在能不能把货交给 to 这类设备</summary>
        bool CanGive(DeviceKind to);

        /// <summary>现在能不能从 from 这类设备接货（预约由交互层管，这里只看设备自身）</summary>
        bool CanTake(DeviceKind from);

        /// <summary>交接时长不为 0 时：双方进入交接（输送线报运行等）</summary>
        void BeginTransfer(bool asSource, Cargo cargo);

        /// <summary>交接暂停 / 恢复（任一方故障时）</summary>
        void PauseTransfer(bool asSource, bool paused, Cargo cargo);

        /// <summary>交接中止（规则实例超时 / 被终止）</summary>
        void CancelTransfer(bool asSource);

        /// <summary>交出货</summary>
        Cargo GiveCargo(DeviceKind to);

        /// <summary>接货；afterTransfer = 经过了交接阶段（货已经送到位）</summary>
        void TakeCargo(Cargo cargo, DeviceKind from, bool afterTransfer);

        /// <summary>规则没写 durationMs 时这台设备的交接时长（输送线 = 运行一节的时间）；0 = 不定</summary>
        int TransferMs { get; }
    }

    /// <summary>call 步骤要等操作完成的设备实现它（提升机 call 等到层、对接应答）</summary>
    internal interface IOperationStatus
    {
        bool Done(string operation);
    }

    /// <summary>
    /// 交互层看到的一台设备：行为类 + 它的锁。Mutate 在锁里改、不刷反馈；Commit 在锁里刷反馈。
    /// 一个规则步骤改完再统一 Commit，保证同一台设备一次步骤的变化落在同一帧里。
    /// </summary>
    internal interface IDeviceHandle
    {
        int Device { get; }

        DeviceKind Kind { get; }

        IDeviceBehavior Behavior { get; }

        void Mutate(Action<IDeviceBehavior> change);

        T Read<T>(Func<IDeviceBehavior, T> read);

        void Commit();

        /// <summary>报文追踪文件名（{项目}-{协议}-{设备号}），规则步骤记进这台设备的追踪文件</summary>
        string TraceFile => Device.ToString();
    }
}
