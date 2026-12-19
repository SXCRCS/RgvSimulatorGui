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
            var routes = ConveyorRoutes.Parse(new System.Text.Json.Nodes.JsonArray { "(12032,12006)", "(12015,12020)" }, new List<string>());
            var rules = RuleSet.Load(new[] { Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "config", "rules", "standard.json")) }, new List<string>());
            var world = new SimWorld(null, Array.Empty<Dock>(), rules, Log) { Routes = routes };

            var a = new PlcConveyor { DeviceId = 12032, Next = 12006, RunMs = 200, Table = ProtocolCatalog.Current.PlcConveyor };
            var b = new PlcConveyor { DeviceId = 12006, RunMs = 200, Table = ProtocolCatalog.Current.PlcConveyor };
            var pushed = new List<string>();
            var line = new ConveyorLine(new[] { a, b }, d => pushed.Add($"{d.DeviceId}:{d.State}:{(d.HasCargo ? 1 : 0)}"), SimClock.Shared, world, Log);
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
    }
}
