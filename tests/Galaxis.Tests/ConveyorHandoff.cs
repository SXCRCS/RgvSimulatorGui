using System;
using System.Collections.Generic;
using System.Linq;
using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Interactions;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Kean.Tools.RgvSimulatorGui.World;

/// <summary>Headless conveyor run+handoff checks (no OPC). Verifies goods move across segments at least twice.</summary>
internal static class ConveyorHandoff
{
    public static void Run()
    {
        ProtocolCatalog.Current ??= ProtocolCatalog.Load();
        var logs = new List<string>();
        void Log(string m) => logs.Add(m);

        for (int round = 1; round <= 2; round++)
        {
            var routes = ConveyorRoutes.Parse(new System.Text.Json.Nodes.JsonArray { "(12032,12006)", "(12015,12014)" }, new List<string>());
            var rules = RuleSet.Load(new[] { Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "config", "rules", "standard.json")) }, new List<string>());
            var world = new SimWorld(null, Array.Empty<Dock>(), rules, Log) { Routes = routes };

            var a = new PlcConveyor { DeviceId = 12032, Next = 12006, RunMs = 200, Table = ProtocolCatalog.Current.PlcConveyor };
            var b = new PlcConveyor { DeviceId = 12006, RunMs = 200, Table = ProtocolCatalog.Current.PlcConveyor };
            var line = new ConveyorLine(new[] { a, b }, SimClock.Shared, world, Log);
            line.Start();

            // Inject cargo on station 12032 bound for 12006, then command run.
            line.Update(a, () =>
            {
                a.HasCargo = true;
                a.Destination = 12006;
                a.Instruction = (ushort)round;
                a.Action = 1;
            });
            string reject = null;
            line.Update(a, () => reject = a.Start(1, round, 12006));
            if (reject != null) throw new Exception($"round {round}: start rejected: {reject}");

            bool arrived = false;
            for (int i = 0; i < 200; i++)
            {
                line.Advance(TimeSpan.FromMilliseconds(50));
                world.Engine.Advance(TimeSpan.FromMilliseconds(50));
                bool aEmpty = false, bFull = false, bDone = false;
                line.Update(a, () => aEmpty = !a.HasCargo && a.State != 1);
                line.Update(b, () => { bFull = b.HasCargo; bDone = b.State == 2 || (b.HasCargo && b.Destination == 12006 && b.State == 0 && !b.WaitingDownstream) || (b.HasCargo && b.State == 2); });
                // Success: cargo left 12032 and is on 12006 (running, waiting, or finished).
                if (aEmpty && bFull) { arrived = true; break; }
            }
            if (!arrived)
            {
                string sa = null, sb = null;
                line.Update(a, () => sa = $"a state={a.State} cargo={a.HasCargo} note={a.Note} dest={a.Destination}");
                line.Update(b, () => sb = $"b state={b.State} cargo={b.HasCargo} note={b.Note} dest={b.Destination}");
                throw new Exception($"round {round}: cargo did not move 12032→12006. {sa}; {sb}; logs={string.Join(" | ", logs.TakeLast(8))}");
            }

            // Ack completion on B if needed so a second round can reuse devices cleanly.
            line.Update(b, () =>
            {
                if (b.State == 2) b.Ack();
                else if (b.HasCargo && b.Destination == b.DeviceId) { /* finished at dest via Finish */ }
                else
                {
                    // Force finish at destination for the next round reset.
                    b.HasCargo = false;
                    b.State = 0;
                    b.Instruction = 0;
                    b.Destination = 0;
                }
            });
            line.Dispose();
            Console.WriteLine($"ConveyorHandoff round {round}: 12032 → 12006 OK");
        }
        WaitDownstream();
        TakeAway();
    }

    /// <summary>路径终点：WCS 应答后货停 5 秒自动清掉；没应答不清；没配的站台不清</summary>
    private static void TakeAway()
    {
        foreach (int ms in new[] { 5000, 0 })
        {
            var end = new PlcConveyor { DeviceId = 12013, RunMs = 200, TakeAwayMs = ms, HasCargo = true, Table = ProtocolCatalog.Current.PlcConveyor };
            void Go(double seconds)
            {
                for (int i = 0; i < seconds * 20; i++) end.Tick(TimeSpan.FromMilliseconds(50));
            }
            end.Start(6, 9, 12013);
            Go(20);
            if (end.State != 2 || !end.HasCargo) throw new Exception("没应答时应保持完成状态，货不清");
            end.Ack();
            Go(4.5);
            if (!end.HasCargo) throw new Exception("应答后不到 5 秒，货不该清");
            Go(1);
            if (end.HasCargo != (ms == 0)) throw new Exception($"takeAwayMs = {ms}：5 秒后有货 = {end.HasCargo}");
            if (ms > 0 && !end.AllowDrop) throw new Exception("清掉后应允许放下一托货");
        }
        Console.WriteLine("ConveyorHandoff: 路径终点 5 秒自动清货 OK");
    }

    /// <summary>下一节一直有货：等多久都不放弃，空出来就交过去；等的时候本节货被清掉，等待结束，后来放上的货不会被提前交走</summary>
    private static void WaitDownstream()
    {
        foreach (bool cleared in new[] { false, true })
        {
            var routes = ConveyorRoutes.Parse(new System.Text.Json.Nodes.JsonArray { "(12032,12006)" }, new List<string>());
            var rules = RuleSet.Load(new[] { Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "config", "rules", "standard.json")) }, new List<string>());
            var world = new SimWorld(null, Array.Empty<Dock>(), rules, _ => { }) { Routes = routes };
            var a = new PlcConveyor { DeviceId = 12032, RunMs = 200, HasCargo = true, Table = ProtocolCatalog.Current.PlcConveyor };
            var b = new PlcConveyor { DeviceId = 12006, RunMs = 200, HasCargo = true, Table = ProtocolCatalog.Current.PlcConveyor };
            using var line = new ConveyorLine(new[] { a, b }, SimClock.Shared, world, _ => { });
            line.Start();
            void Go(TimeSpan step, int times)
            {
                for (int i = 0; i < times; i++)
                {
                    line.Advance(step);
                    world.Engine.Advance(step);
                }
            }
            line.Update(a, () => a.Start(6, 7, 12006));
            Go(TimeSpan.FromMilliseconds(50), 20);
            Go(TimeSpan.FromMinutes(10), 18);        // 等 3 小时
            if (!a.HasCargo || a.Instruction != 7) throw new Exception("下一节有货时，货应停在本节等");
            if (cleared)
            {
                line.Update(a, a.ClearFeedback);
                Go(TimeSpan.FromMilliseconds(50), 5);
                line.Update(a, () => a.HasCargo = true);   // 新放上一托，还没下指令
            }
            line.Update(b, b.ClearFeedback);
            Go(TimeSpan.FromMilliseconds(50), 20);
            if (cleared && (!a.HasCargo || b.HasCargo)) throw new Exception("没下指令的货被旧的等待交走了");
            if (!cleared && (a.HasCargo || !b.HasCargo || b.Instruction != 7)) throw new Exception("等了 3 小时后下一节空出来，货没有交过去");
            if (cleared) continue;
            var done = b.BuildFrame();               // 终点自动报完成：头 1、状态 2、带任务号
            if (done[0] != 1 || done[1] != 2 || ((done[2] << 8) | done[3]) != 7) throw new Exception("终点完成帧不对：" + string.Join(",", done));
            line.Update(b, () => b.Ack());
            var idle = b.BuildFrame();               // WCS 应答后：头仍是 1，状态和任务号清零，有货保持
            if (idle[0] != 1 || idle[1] != 0 || idle[2] != 0 || idle[3] != 0 || (idle[4] & 1) != 1) throw new Exception("应答后的帧不对：" + string.Join(",", idle));
        }
        var scanner = new PlcConveyor { ReadTag = "DB2.876,b,30", Table = ProtocolCatalog.Current.PlcConveyor };
        if (scanner.BuildFrame()[0] != 0) throw new Exception("扫码器的头不能常 1，RCS 会当成扫到新码");
        // 反馈字节 4 的开关位跟字段表走：缺省表允许取货在 .1；GALAXIS 的 .1 是顶升高低位，允许取货在 .2
        foreach (var (name, full) in new[] { ("plc-conveyor-10b", 0b0011), ("galaxis-conveyor-10b", 0b0101) })
        {
            var table = ProtocolCatalog.Current.Find(name) ?? throw new Exception($"没有字段表 {name}");
            var belt = new PlcConveyor { Table = table, HasCargo = true };
            if (belt.BuildFrame()[4] != full) throw new Exception($"{name} 有货时开关位应为 {full}，实际 {belt.BuildFrame()[4]}");
            belt.HasCargo = false;
            if (belt.BuildFrame()[4] != 0b1000) throw new Exception($"{name} 无货时开关位应只有允许放货，实际 {belt.BuildFrame()[4]}");
        }
        Console.WriteLine("ConveyorHandoff: 开关位按字段表 OK");
        Console.WriteLine("ConveyorHandoff: 终点报完成（头 1、状态 2、带任务号）OK");
        Console.WriteLine("ConveyorHandoff: 下一节占着一直等、货清掉就不等 OK");
    }
}
