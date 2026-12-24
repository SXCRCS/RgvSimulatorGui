using Kean.Tools.RgvSimulatorGui.Protocol;
using System.Collections.Generic;

namespace Kean.Tools.RgvSimulatorGui.World
{
    /// <summary>
    /// 按字段表看 / 改一台在跑的设备（界面「字段表」页用），都在设备锁里做。
    /// 宿主基类已经实现，新增设备种类不用另写
    /// </summary>
    internal interface IFieldAccess
    {
        int Device { get; }

        /// <summary>行为类的名字（PlcConveyor……；握手型设备是行为配置名）</summary>
        string Behavior { get; }

        ProtocolTable Table { get; }

        /// <summary>可手改的反馈字段</summary>
        IReadOnlyCollection<string> EditableFields { get; }

        /// <summary>能不能读回 WCS 最近写的命令</summary>
        bool EchoesCommand { get; }

        /// <summary>当前反馈和最近一条命令（没有为 null）</summary>
        (Fields Feedback, Fields Command) ReadFields();

        /// <summary>改一个反馈字段，马上刷出去；返回错误原因，null = 成功</summary>
        string SetField(string field, long value);
    }
}
