using System;
using System.Collections.Generic;
using System.Linq;
using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Transport;

/// <summary>代替 OPC 服务器：每次推帧时回调对应的输送线</summary>
internal sealed class RecordingPort(IEnumerable<PlcConveyor> devices, Action<PlcConveyor> pushed) : IOpcFramePort
{
    private readonly Dictionary<string, PlcConveyor> _devices = devices.ToDictionary(d => d.ReadNodeId);

    public bool PushRead(string readNodeId, byte[] frame)
    {
        pushed(_devices[readNodeId]);
        return true;
    }

    public void PushWrite(string writeNodeId, byte[] frame)
    {
    }

    public int SubscriberCount(string readNodeId) => 0;
}
