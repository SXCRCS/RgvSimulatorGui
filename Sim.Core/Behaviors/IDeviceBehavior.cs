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

    /// <summary>
    /// 字段表页手改用：行为类声明哪些反馈字段（字段表里的名字）可以直接改，改的是行为类自己的状态，下一次刷反馈就带出去。
    /// 在设备锁里调（走宿主的 Update），界面不直接碰寄存器。
    /// </summary>
    internal interface IFieldEditable
    {
        /// <summary>可手改的反馈字段名</summary>
        System.Collections.Generic.IReadOnlyCollection<string> EditableFields { get; }

        /// <summary>改一个字段；值不合法返回 false 并给出原因</summary>
        bool TrySetField(string field, long value, out string error);
    }

    /// <summary>
    /// 命令按单字节 OPC 节点写入的设备（标准提升机 DB1.{基址+偏移},b,1）。
    /// 宿主把每次字节写按顺序交给行为类，行为类自己判断头字节 / 入车完成 / 出车完成。
    /// </summary>
    internal interface IByteWriteBehavior
    {
        void OnByteWrite(int offset, byte value);

        /// <summary>命令区某个字节现在的值（宿主给 WCS 回读用）</summary>
        byte ReadByte(int offset);
    }
}
