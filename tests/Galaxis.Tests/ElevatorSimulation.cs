using System;
using System.Collections.Generic;
using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;

/// <summary>StandCodeSXC 标准提升机协议模拟检查（不连 OPC）：取车 → 应答 → 进车 → 送车 → 应答 → 出车 → 复位。</summary>
internal static class ElevatorSimulation
{
    public static void Run()
    {
        ProtocolCatalog.Current ??= ProtocolCatalog.Load();
        var table = ProtocolCatalog.Current.PlcElevator ?? throw new Exception("plc-elevator-16b 字段表没有加载");
        var targets = new Dictionary<int, int> { [12031] = 1, [22031] = 2 };
        var elevator = new PlcElevator(15001, table, "test", targets, 100, 1);

        var feedback = Frame(elevator, table);
        Check(feedback.Int("flag") == 1 && feedback.Int("state") == 0 && feedback.Int("layer") == 1, "提升机初始空闲在 1 层");
        Check(feedback.Int("cabinOccupied") == 0 && feedback.Int("atLayer") == 1 && feedback.Int("allowEnter") == 1, "提升机初始开关位");

        Command(table, elevator, type: 2, number: 11, destination: 22031, entryDone: 0);
        Check(elevator.State == 1, "取车后进入运行");
        elevator.Tick(TimeSpan.FromMilliseconds(1000));
        feedback = Frame(elevator, table);
        Check(feedback.Int("state") == 2 && feedback.Int("layer") == 2 && feedback.Int("atLayer") == 1
              && feedback.Int("allowEnter") == 1 && feedback.Int("allowExit") == 0, "取车到 2 层完成、允许进车");

        elevator.OnByteWrite(0, 2);
        Check(elevator.State == 0, "收到应答 2 回空闲");

        elevator.Invoke("set", "hasCar", true);
        feedback = Frame(elevator, table);
        Check(feedback.Int("cabinOccupied") == 1, "车进轿厢后 .0 = 1");

        elevator.OnByteWrite(8, 5);
        Command(table, elevator, type: 3, number: 12, destination: 12031, entryDone: 5);
        Check(elevator.State == 1, "送车后进入运行");
        elevator.Tick(TimeSpan.FromMilliseconds(1000));
        feedback = Frame(elevator, table);
        Check(feedback.Int("state") == 2 && feedback.Int("layer") == 1 && feedback.Int("atLayer") == 1
              && feedback.Int("cabinOccupied") == 1 && feedback.Int("allowExit") == 1, "送车到 1 层完成、允许出车");

        elevator.OnByteWrite(0, 2);
        elevator.Invoke("set", "hasCar", false);
        elevator.OnByteWrite(9, 6);
        feedback = Frame(elevator, table);
        Check(elevator.State == 0 && feedback.Int("cabinOccupied") == 0 && feedback.Int("allowExit") == 0, "出车完成 6 解锁、轿厢空");
        Check(elevator.ReadByte(8) == 0 && elevator.ReadByte(9) == 0, "收到 6 后自清字节 8、9");

        elevator.Invoke("set", "hasCar", true);
        Check(elevator.State == 0, "手动置故障前状态仍为空闲");
        Check(elevator.TrySetField("state", 150, out _), "可手改故障状态 150");
        elevator.OnByteWrite(0, 0);
        elevator.OnByteWrite(0, 4);
        Check(elevator.State == 0, "复位（头先 0 后 4）清除故障");

        using var host = new OpcByteHost<PlcElevator>(15001, table, elevator, "S7 connection_2",
            "DB2.226,b,16", "DB1.226,b,16", SimClock.Shared, null);
        Check(host.Endpoints.Count == 18 && host.ReadNodeId == "S7 connection_2.DB2.226,b,16"
              && host.Endpoints[1].ReadNodeId == "S7 connection_2.DB1.234,b,2", "提升机两个读节点和 18 个端点");
        Check(host.WriteEndpoints.Count == 16
              && host.WriteEndpoints[0].WriteNodeId == "S7 connection_2.DB1.226,b,1"
              && host.WriteEndpoints[15].WriteNodeId == "S7 connection_2.DB1.241,b,1", "提升机 16 个 DB1 单字节写节点");

        Console.WriteLine("提升机 16 字节协议模拟检查通过（取车 / 送车 / 应答 / 进车 / 出车 / 复位）");
    }

    private static Fields Frame(PlcElevator elevator, ProtocolTable table)
    {
        var fields = new Fields();
        elevator.Fill(fields);
        return table.Feedback.Decode(table.Feedback.Encode(fields));
    }

    private static void Command(ProtocolTable table, PlcElevator elevator, byte type, int number, uint destination, byte entryDone)
    {
        var frame = table.Command.Encode(new Fields
        {
            ["header"] = 1L,
            ["type"] = (long)type,
            ["number"] = (long)number,
            ["destination"] = (long)destination,
            ["entryDone"] = (long)entryDone
        });
        // RCS 的 S7LiftChannel 先写字节 1~7，再单独写头字节 1；入车完成 5 另行先写。
        if (entryDone != 0)
        {
            elevator.OnByteWrite(8, frame[8]);
        }
        for (int i = 1; i <= 7; i++)
        {
            elevator.OnByteWrite(i, frame[i]);
        }
        elevator.OnByteWrite(0, frame[0]);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception("提升机模拟检查未通过：" + message);
        }
    }
}
