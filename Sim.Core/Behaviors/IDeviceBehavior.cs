using Kean.Tools.RgvSimulatorGui.Protocol;
using System;

namespace Kean.Tools.RgvSimulatorGui.Behaviors
{
    internal enum DeviceKind { Car, Hoist, Conveyor, Passive }

    /// <summary>
    /// 设备行为（设计文档第 3 节）：协议层把命令解成字段交进来，行为类改自己的状态，再按字段填反馈，由协议层编码。
    /// 三个入口都由设备宿主在同一把锁里调用，行为类内部不用再加锁。
    /// </summary>
    internal interface IDeviceBehavior
    {
        /// <summary>收到写入（已按字段表解码）。改了命令字段（如受理后清 update）宿主会写回命令区</summary>
        void OnWrite(Fields command);

        /// <summary>全局时钟每 50 ms 一次，elapsed 为真实间隔</summary>
        void Tick(TimeSpan elapsed);

        /// <summary>填反馈字段（只填自己管的，没填的字段保持原值）</summary>
        void Fill(Fields feedback);

        DeviceKind Kind { get; }

        /// <summary>交互层用：标准状态（第 7.1 节），不认识的名字返回 null</summary>
        object Get(string name);

        /// <summary>交互层 / 界面用：操作</summary>
        void Invoke(string operation, params object[] args);

        /// <summary>事件名 + 参数（arrive / leave 带码值或货位，lift / lower，warn 带说明）</summary>
        event Action<string, object> Raised;
    }
}
