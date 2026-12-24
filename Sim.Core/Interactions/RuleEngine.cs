using Kean.Tools.RgvSimulatorGui.Behaviors;
using Kean.Tools.RgvSimulatorGui.Trace;
using Kean.Tools.RgvSimulatorGui.World;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Tools.RgvSimulatorGui.Interactions
{
    /// <summary>界面用：一个正在跑的规则实例</summary>
    internal sealed record RuleInstanceInfo(int Id, string Rule, int Device, string Step, string Waiting);

    /// <summary>
    /// 规则引擎（设计文档第 7.2–7.4 节）。
    /// <para>设备发事件只是排队；事件分派、步骤推进都在仿真时钟线程里做（Pump），不会并发改设备状态。
    /// 发事件的设备宿主在 Tick 之后、刷反馈之前调 Pump，所以一次事件引起的变化和设备自己的变化落在同一帧里。</para>
    /// <para>一个步骤改完设备只 Mutate（不刷帧），Pump 结束时统一 Commit，同一台设备一次推进的变化合成一帧。</para>
    /// <para>执行规则：同一设备上同名规则只跑一个实例（重复触发忽略并记日志）；wait / call / transfer 超时告警并终止实例（timeoutS 写 0 = 一直等），已完成的步骤不回滚；
    /// wait 带 while 的，while 不再成立就终止；交接等待中、进行中源上的货没了也终止；
    /// 交接任一方故障时暂停，恢复后继续，超时照算。每个实例的触发、每一步、告警都写报文追踪（ev=rule）。</para>
    /// </summary>
    internal sealed class RuleEngine
    {
        private readonly SimWorld _world;
        private readonly Action<string> _log;
        private readonly object _lock = new();
        private readonly ConcurrentQueue<(int Device, string Name, object Arg)> _events = new();
        private readonly ConcurrentQueue<int> _gone = new();
        private readonly ConcurrentQueue<TaskCompletionSource<string>> _clears = new();
        private readonly List<Instance> _running = new();
        private readonly Dictionary<int, Instance> _reserved = new();      // 被预约的设备 → 预约它的实例
        private readonly Dictionary<int, int> _carries = new();            // 乘客 → 载体
        private readonly HashSet<IDeviceHandle> _touched = new();
        private readonly List<string> _alarms = new();
        private bool _pumping;
        private int _sequence;

        public RuleEngine(SimWorld world, RuleSet rules, Action<string> log)
        {
            _world = world;
            Rules = rules;
            _log = log ?? (_ => { });
        }

        public RuleSet Rules { get; }

        /// <summary>最近的告警（界面标红用）</summary>
        public IReadOnlyList<string> RecentAlarms
        {
            get
            {
                lock (_alarms)
                {
                    return _alarms.ToList();
                }
            }
        }

        public IReadOnlyList<RuleInstanceInfo> Instances
        {
            get
            {
                lock (_lock)
                {
                    return _running.Select(i => new RuleInstanceInfo(i.Id, i.Rule.Name, i.Self.Id, i.CurrentStep?.Text ?? "", i.Waiting)).ToList();
                }
            }
        }

        /// <summary>测试用：队列里还没分派的事件数</summary>
        public int PendingEventCount => _events.Count;

        /// <summary>测试用：当前仍在跑的规则实例数</summary>
        public int RunningInstanceCount
        {
            get
            {
                lock (_lock)
                {
                    return _running.Count;
                }
            }
        }

        /// <summary>测试用：当前预约设备数</summary>
        public int ReservationCount
        {
            get
            {
                lock (_lock)
                {
                    return _reserved.Count;
                }
            }
        }

        /// <summary>
        /// 测试用：清掉空闲时仍残留的规则实例/事件/预约。
        /// 只在 WMS 任务已经结束、设备队列清空后调用；用于清除上一单可能留下的 atEnd 等实例，
        /// 避免下一单车放货时旧的交接实例直接抢跑。清完后调用方仍应 reset 相关输送线。
        /// <para>这里只排队，由时钟线程在下一次 Pump 里清：终止实例要改设备状态，别的线程拿着引擎锁去拿设备锁会和时钟线程互相等。</para>
        /// </summary>
        public Task<string> ClearPendingAsync()
        {
            var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _clears.Enqueue(done);
            return done.Task;
        }

        private string ClearPending()
        {
            var before = _running.ToList();
            var events = _events.Count;
            var reservations = _reserved.Count;
            var detail = string.Join(" | ", before.Select(i =>
                $"{i.Id}:{i.Rule.Name}@{i.Self.Id}:{i.CurrentStep?.Text}:{i.Waiting}"));
            _events.Clear();
            foreach (var instance in before)
            {
                Finish(instance, "清空");
            }
            var message = $"ClearPending events={events} instances={before.Count} reservations={reservations} [{detail}]";
            _log(message);
            return message;
        }

        /// <summary>设备发事件（任意线程）：排队，下一次 Pump 分派</summary>
        public void Enqueue(int device, string name, object arg)
        {
            if (Rules.Rules.Count > 0)
            {
                _events.Enqueue((device, name, arg));
            }
        }

        /// <summary>设备停了（任意线程）：下一次 Pump 终止和它有关的实例</summary>
        public void DeviceGone(int device) => _gone.Enqueue(device);

        /// <summary>时钟推进：给正在等的实例加时间，再 Pump</summary>
        public void Advance(TimeSpan elapsed)
        {
            lock (_lock)
            {
                foreach (var instance in _running)
                {
                    instance.PendingMs += elapsed.TotalMilliseconds;
                }
            }
            Pump();
        }

        /// <summary>分派事件、推进能推进的实例（时钟线程；可以在某台设备的锁里调）</summary>
        public void Pump()
        {
            lock (_lock)
            {
                if (_pumping)
                {
                    return;
                }
                _pumping = true;
                try
                {
                    while (_gone.TryDequeue(out int gone))
                    {
                        Forget(gone);
                    }
                    while (_clears.TryDequeue(out var clear))
                    {
                        clear.SetResult(ClearPending());
                    }
                    for (int round = 0; round < 50; round++)
                    {
                        bool progressed = false;
                        while (_events.TryDequeue(out var e))
                        {
                            Dispatch(e.Device, e.Name, e.Arg);
                            progressed = true;
                        }
                        foreach (var instance in _running.ToList())
                        {
                            progressed |= Run(instance);
                        }
                        SyncCarries();
                        if (!progressed && _events.IsEmpty)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    _pumping = false;
                    foreach (var handle in _touched.ToList())
                    {
                        handle.Commit();
                    }
                    _touched.Clear();
                }
            }
        }

        // ===== 事件分派 =====

        private void Dispatch(int device, string name, object arg)
        {
            var handle = _world.Find(device);
            if (handle == null)
            {
                return;
            }
            var self = new DeviceRef(device, handle.Kind);
            foreach (var rule in Rules.Rules.Where(r => r.OnKind == self.KindName && r.OnEvent == name))
            {
                var instance = new Instance(this, rule, self) { Id = ++_sequence };
                // yzc 事件参数：车的 arrive/leave/lift/lower 带码值，按车的实际层换成货位；提升机的 arrive/depart 带层
                if (handle.Kind == DeviceKind.Hoist)
                {
                    instance.Vars["layer"] = Norm(arg);
                }
                else
                {
                    instance.Vars["cell"] = arg == null ? null : (object)_world.ToCell(arg, SelfTier(instance)) ?? Norm(arg);
                }
                foreach (var (varName, expr) in rule.With)
                {
                    instance.Vars[varName] = TryEval(expr, instance);
                }
                if (rule.When != null && !Expr.Truthy(TryEval(rule.When, instance)))
                {
                    continue;
                }
                // yzc 同一设备上同名规则只跑一个实例：重复触发忽略
                if (_running.Any(r => r.Rule.Name == rule.Name && r.Self.Id == device))
                {
                    _log($"[规则] {rule.Name}（{self}）还在跑，这次 {name} 触发忽略");
                    Trace(instance, "ignore", $"重复触发 {name}，忽略");
                    continue;
                }
                _running.Add(instance);
                Trace(instance, "start", $"{name}{(arg != null ? " " + Describe(instance.Vars.GetValueOrDefault("cell") ?? arg) : "")}");
                Run(instance);
            }
        }

        private object TryEval(Expr expr, Instance instance)
        {
            try
            {
                return expr.Eval(instance);
            }
            catch (Exception ex)
            {
                Alarm(instance, $"求值出错：{expr.Text}：{ex.Message}");
                return null;
            }
        }

        // ===== 步骤推进 =====

        private enum Outcome { Next, Block, Else, Stop }

        /// <summary>推进一个实例直到阻塞或结束；返回是否有进展</summary>
        private bool Run(Instance instance)
        {
            double add = instance.PendingMs;
            instance.PendingMs = 0;
            instance.StepMs += add;
            if (instance.TransferPhase == 1 && !instance.TransferPaused)
            {
                instance.TransferElapsed += add;
            }
            bool progressed = false;
            for (int guard = 0; guard < 200; guard++)
            {
                var step = instance.CurrentStep;
                if (step == null)
                {
                    Finish(instance, null);
                    return true;
                }
                Outcome outcome;
                try
                {
                    outcome = Execute(instance, step);
                }
                catch (Exception ex)
                {
                    Alarm(instance, $"{step.Text} 出错：{ex.Message}");
                    Finish(instance, "出错终止");
                    return true;
                }
                switch (outcome)
                {
                    case Outcome.Block:
                        // yzc wait / call / transfer 超时：告警并终止实例，已完成的步骤不回滚
                        if (step.TimeoutS > 0 && instance.StepMs > step.TimeoutS * 1000.0)
                        {
                            Alarm(instance, $"{step.Text} 超时（{step.TimeoutS} s）{(instance.Waiting != null ? "：" + instance.Waiting : "")}");
                            Finish(instance, "超时终止");
                            return true;
                        }
                        return progressed;
                    case Outcome.Stop:
                        Finish(instance, "终止");
                        return true;
                    case Outcome.Else:
                        instance.Advance(step.Else);
                        break;
                    default:
                        instance.Advance(null);
                        break;
                }
                progressed = true;
            }
            return progressed;
        }

        private Outcome Execute(Instance instance, Step step)
        {
            switch (step.Type)
            {
                case StepType.Set:
                    {
                        var target = step.SetTarget.Target.Eval(instance) as DeviceRef;
                        var value = step.SetValue.Eval(instance);
                        if (target == null || _world.Find(target.Id) is not { } handle)
                        {
                            Alarm(instance, $"{step.Text}：设备不存在或没在跑");
                            return Outcome.Next;
                        }
                        string name = step.SetTarget.Name;
                        if (name == "reserved")
                        {
                            Reserve(instance, handle, Expr.Truthy(value));
                        }
                        else
                        {
                            Mutate(handle, b => b.Invoke("set", name, value));
                        }
                        Trace(instance, "set", $"{target}.{name} = {Describe(value)}");
                        return Outcome.Next;
                    }

                case StepType.Check:
                    if (Expr.Truthy(step.Condition.Eval(instance)))
                    {
                        return Outcome.Next;
                    }
                    if (step.Else != null)
                    {
                        Trace(instance, "check", $"不成立：{step.Condition.Text}");
                        return Outcome.Else;
                    }
                    Alarm(instance, $"条件不成立：{step.Condition.Text}");
                    return Outcome.Next;

                case StepType.Wait:
                    if (step.While != null && !Expr.Truthy(step.While.Eval(instance)))
                    {
                        Trace(instance, "wait", $"不再等：{step.While.Text} 不成立");
                        return Outcome.Stop;
                    }
                    if (Expr.Truthy(step.Condition.Eval(instance)))
                    {
                        Trace(instance, "wait", $"成立：{step.Condition.Text}");
                        return Outcome.Next;
                    }
                    instance.Waiting = step.Condition.Text;
                    return Outcome.Block;

                case StepType.Call:
                    return ExecuteCall(instance, step);

                case StepType.Transfer:
                    return ExecuteTransfer(instance, step);

                case StepType.Carry:
                case StepType.Uncarry:
                    {
                        var carrier = step.Carrier.Eval(instance) as DeviceRef;
                        var rider = step.Rider.Eval(instance) as DeviceRef;
                        if (carrier == null || rider == null)
                        {
                            Alarm(instance, $"{step.Text}：载体或乘客不存在");
                            return Outcome.Next;
                        }
                        if (step.Type == StepType.Carry)
                        {
                            _carries[rider.Id] = carrier.Id;
                            Trace(instance, "carry", $"{rider} 随 {carrier} 升降（上报位置不变）");
                        }
                        else
                        {
                            _carries.Remove(rider.Id);
                            Trace(instance, "uncarry", $"{rider} 离开 {carrier}");
                        }
                        SyncCarries();
                        return Outcome.Next;
                    }

                case StepType.Alarm:
                    Alarm(instance, step.Message);
                    return Outcome.Next;
            }
            return Outcome.Next;
        }

        private Outcome ExecuteCall(Instance instance, Step step)
        {
            var call = step.Call;
            if (instance.CallTarget == null)
            {
                if (call.Target.Eval(instance) is not DeviceRef target || _world.Find(target.Id) is not { } handle)
                {
                    Alarm(instance, $"{step.Text}：设备不存在或没在跑");
                    return Outcome.Stop;
                }
                var args = call.Args.Select(a => a.Eval(instance)).ToArray();
                Mutate(handle, b => b.Invoke(call.Name, args));
                instance.Called.Add(target.Id);
                instance.CallTarget = handle;
                Trace(instance, "call", $"{target}.{call.Name}({string.Join(", ", args.Select(Describe))})");
            }
            var device = instance.CallTarget;
            bool done = device.Read(b => b is not IOperationStatus status || status.Done(call.Name));
            if (!done)
            {
                instance.Waiting = $"等 {device.Kind.ToString().ToLowerInvariant()} {device.Device} 完成 {call.Name}";
                return Outcome.Block;
            }
            instance.CallTarget = null;
            Trace(instance, "call", $"{call.Name} 完成");
            return Outcome.Next;
        }

        /// <summary>
        /// 内置交接：等源有货、目标空闲且未被别的交接预约 → 预约目标 → 双方进入交接 → 经过时长 → 货物从源移到目标 → 解除预约。
        /// 条件不满足：没写 wait 走 else，写了 wait 就等目标；等的时候、交接途中源上的货没了（被人清掉）就终止。
        /// </summary>
        private Outcome ExecuteTransfer(Instance instance, Step step)
        {
            if (instance.TransferPhase == 0)
            {
                var src = step.From.Eval(instance) as DeviceRef;
                var dst = step.To.Eval(instance) as DeviceRef;
                var srcHandle = src == null ? null : _world.Find(src.Id);
                var dstHandle = dst == null ? null : _world.Find(dst.Id);
                if (srcHandle?.Behavior is not ICargoHolder || dstHandle?.Behavior is not ICargoHolder)
                {
                    if (step.Wait)
                    {
                        instance.Waiting = "交接的设备不存在或没在跑";
                        return Outcome.Block;
                    }
                    Trace(instance, "transfer", "交接的设备不存在或没在跑");
                    return step.Else != null ? Outcome.Else : Outcome.Next;
                }
                string why =
                    !srcHandle.Read(b => ((ICargoHolder)b).CanGive(dst.Kind)) ? $"{src} 没有可交的货" :
                    !dstHandle.Read(b => ((ICargoHolder)b).CanTake(src.Kind)) ? $"{dst} 不能接货" :
                    _reserved.TryGetValue(dst.Id, out var owner) && owner != instance ? $"{dst} 已被「{owner.Rule.Name}」预约" :
                    null;
                if (why != null)
                {
                    // 源上的货没了就不等了，免得后来放上的货被这次旧的等待提前交走
                    if (step.Wait && !HasCargo(srcHandle))
                    {
                        Trace(instance, "transfer", $"{src} 的货没了，不再等");
                        return Outcome.Stop;
                    }
                    if (step.Wait)
                    {
                        instance.Waiting = why;
                        return Outcome.Block;
                    }
                    Trace(instance, "transfer", $"条件不满足：{why}");
                    return step.Else != null ? Outcome.Else : Outcome.Next;
                }
                instance.TransferSource = srcHandle;
                instance.TransferTarget = dstHandle;
                Reserve(instance, dstHandle, true);
                var cargo = srcHandle.Read(b => ((ICargoHolder)b).PeekCargo());
                instance.TransferCargo = cargo;
                // yzc 交接时长：规则写了 durationMs 用它；否则有车参与为 0，其余取设备自己的（输送线 = 走一格的时间）
                int duration = step.DurationMs ?? (src.Kind == DeviceKind.Car || dst.Kind == DeviceKind.Car ? 0
                    : new[] { srcHandle.Read(b => ((ICargoHolder)b).TransferMs), dstHandle.Read(b => ((ICargoHolder)b).TransferMs) }.FirstOrDefault(ms => ms > 0));
                instance.TransferDuration = duration;
                if (duration <= 0)
                {
                    return CompleteTransfer(instance, afterTransfer: false);
                }
                Mutate(srcHandle, b => ((ICargoHolder)b).BeginTransfer(true, cargo));
                Mutate(dstHandle, b => ((ICargoHolder)b).BeginTransfer(false, cargo));
                instance.TransferPhase = 1;
                instance.TransferElapsed = 0;
                instance.TransferPaused = false;
                Trace(instance, "transfer", $"{src} → {dst} 开始交接（{duration} ms）{Describe(cargo)}");
                instance.Waiting = $"交接中 {src} → {dst}";
                return Outcome.Block;
            }

            // 交接途中源上的货被清掉：中止，不能给目标凭空送去一托
            if (!HasCargo(instance.TransferSource))
            {
                Alarm(instance, $"交接途中 {instance.TransferSource.Device} 的货没了，交接中止");
                return Outcome.Stop;
            }

            // yzc 交接中任一方故障：双方停住，恢复后从断点继续（超时照算）
            bool paused = IsFault(instance.TransferSource) || IsFault(instance.TransferTarget);
            if (paused != instance.TransferPaused)
            {
                instance.TransferPaused = paused;
                var cargoNow = instance.TransferCargo;
                Mutate(instance.TransferSource, b => ((ICargoHolder)b).PauseTransfer(true, paused, cargoNow));
                Mutate(instance.TransferTarget, b => ((ICargoHolder)b).PauseTransfer(false, paused, cargoNow));
                Trace(instance, "transfer", paused ? "一方故障，交接暂停" : "故障恢复，交接继续");
            }
            if (paused || instance.TransferElapsed < instance.TransferDuration)
            {
                instance.Waiting = paused ? "交接暂停（故障）" : $"交接中 {instance.TransferSource.Device} → {instance.TransferTarget.Device}";
                return Outcome.Block;
            }
            return CompleteTransfer(instance, afterTransfer: true);
        }

        private Outcome CompleteTransfer(Instance instance, bool afterTransfer)
        {
            var src = instance.TransferSource;
            var dst = instance.TransferTarget;
            Cargo cargo = null;
            Mutate(src, b => cargo = ((ICargoHolder)b).GiveCargo(dst.Kind));
            Mutate(dst, b => ((ICargoHolder)b).TakeCargo(cargo, src.Kind, afterTransfer));
            Reserve(instance, dst, false);
            Trace(instance, "transfer", $"{src.Kind.ToString().ToLowerInvariant()} {src.Device} → {dst.Kind.ToString().ToLowerInvariant()} {dst.Device} 交接完成 {Describe(cargo)}");
            instance.ClearTransfer();
            return Outcome.Next;
        }

        private static bool HasCargo(IDeviceHandle handle) => handle.Read(b => ((ICargoHolder)b).PeekCargo()) != null;

        private bool IsFault(IDeviceHandle handle) => Expr.Truthy(handle.Read(b => b.Get("fault")));

        /// <summary>预约 / 取消预约（输送线有 reserved 位，其余设备只在引擎里记）</summary>
        private void Reserve(Instance instance, IDeviceHandle handle, bool on)
        {
            if (on)
            {
                _reserved[handle.Device] = instance;
            }
            else if (_reserved.TryGetValue(handle.Device, out var owner) && owner == instance)
            {
                _reserved.Remove(handle.Device);
            }
            else
            {
                return;
            }
            if (handle.Kind == DeviceKind.Conveyor)
            {
                Mutate(handle, b => b.Invoke("set", "reserved", on));
            }
        }

        /// <summary>搭载：乘客的实际层跟着载体变（上报位置不变由乘客自己处理）</summary>
        private void SyncCarries()
        {
            foreach (var (rider, carrier) in _carries.ToList())
            {
                var riderHandle = _world.Find(rider);
                var carrierHandle = _world.Find(carrier);
                if (riderHandle == null || carrierHandle == null)
                {
                    _carries.Remove(rider);
                    continue;
                }
                var layer = carrierHandle.Read(b => b.Get("layer"));
                if (layer != null && !Expr.Same(Norm(layer), Norm(riderHandle.Read(b => b.Get("layer")))))
                {
                    Mutate(riderHandle, b => b.Invoke("carry", layer));
                    MessageTrace.Write(riderHandle.TraceFile, rider, "rule", w =>
                    {
                        w.WriteString("rule", "搭载");
                        w.WriteString("step", "carry");
                        w.WriteString("msg", $"随 {carrier} 到 {layer} 层");
                    });
                }
            }
        }

        /// <summary>实例结束（正常或终止）：中止进行中的交接、解除它的预约、释放它 call 过的设备</summary>
        private void Finish(Instance instance, string reason)
        {
            if (!_running.Remove(instance))
            {
                return;
            }
            if (instance.TransferPhase == 1)
            {
                Mutate(instance.TransferSource, b => ((ICargoHolder)b).CancelTransfer(true));
                Mutate(instance.TransferTarget, b => ((ICargoHolder)b).CancelTransfer(false));
                instance.ClearTransfer();
            }
            foreach (var device in _reserved.Where(p => p.Value == instance).Select(p => p.Key).ToList())
            {
                if (_world.Find(device) is { } handle)
                {
                    Reserve(instance, handle, false);
                }
                _reserved.Remove(device);
            }
            // yzc 正常结束时提升机已在卸货完成时自己释放，这里是兜底（超时、终止时必需）
            foreach (int device in instance.Called)
            {
                if (_world.Find(device) is { } handle)
                {
                    Mutate(handle, b =>
                    {
                        try { b.Invoke("release"); } catch (ArgumentException) { }
                    });
                }
            }
            Trace(instance, "end", reason ?? "完成");
        }

        /// <summary>设备停了：终止和它有关的实例，去掉搭载、预约</summary>
        private void Forget(int device)
        {
            foreach (var instance in _running.Where(i => i.Self.Id == device || i.Vars.Values.Any(v => v is DeviceRef d && d.Id == device)
                         || i.TransferSource?.Device == device || i.TransferTarget?.Device == device).ToList())
            {
                Alarm(instance, $"设备 {device} 已停止，实例终止");
                if (instance.TransferSource?.Device == device || instance.TransferTarget?.Device == device)
                {
                    instance.ClearTransfer();   // 停掉的设备不再碰
                }
                Finish(instance, "设备停止");
            }
            foreach (var rider in _carries.Where(p => p.Key == device || p.Value == device).Select(p => p.Key).ToList())
            {
                _carries.Remove(rider);
            }
            _reserved.Remove(device);
        }

        private void Mutate(IDeviceHandle handle, Action<IDeviceBehavior> change)
        {
            if (handle == null)
            {
                return;
            }
            handle.Mutate(change);
            _touched.Add(handle);
        }

        private void Alarm(Instance instance, string message)
        {
            string line = $"[规则] 告警：{instance.Rule.Name}（{instance.Self}）{message}";
            _log(line);
            lock (_alarms)
            {
                _alarms.Add($"{DateTime.Now:HH:mm:ss} {line}");
                if (_alarms.Count > 50)
                {
                    _alarms.RemoveAt(0);
                }
            }
            Trace(instance, "alarm", message);
        }

        private void Trace(Instance instance, string step, string message) =>
            MessageTrace.Write(_world.Find(instance.Self.Id)?.TraceFile ?? instance.Self.Id.ToString(), instance.Self.Id, "rule", w =>
            {
                w.WriteString("rule", instance.Rule.Name);
                w.WriteNumber("inst", instance.Id);
                w.WriteString("step", step);
                w.WriteString("msg", message);
            });

        private static string Describe(object value) => value switch
        {
            null => "null",
            Cell cell => cell.Name,
            _ => value.ToString()
        };

        private int SelfTier(Instance instance) => Expr.ToNumber(Norm(_world.Find(instance.Self.Id)?.Read(b => b.Get("layer")))) is double t ? (int)t : 0;

        /// <summary>行为类 Get 出来的值统一成表达式的类型：整数 → long</summary>
        internal static object Norm(object value) => value switch
        {
            int i => (long)i,
            ushort u => (long)u,
            short s => (long)s,
            byte b => (long)b,
            uint u => (long)u,
            _ => value
        };

        // ===== 实例 =====

        private sealed class Frame(List<Step> steps)
        {
            public List<Step> Steps { get; } = steps;
            public int Index { get; set; }
        }

        private sealed class Instance : IExprContext
        {
            private readonly RuleEngine _engine;
            private readonly List<Frame> _frames = new();

            public Instance(RuleEngine engine, Rule rule, DeviceRef self)
            {
                _engine = engine;
                Rule = rule;
                Self = self;
                _frames.Add(new Frame(rule.Steps));
            }

            public int Id;
            public Rule Rule { get; }
            public DeviceRef Self { get; }
            public Dictionary<string, object> Vars { get; } = new();
            public HashSet<int> Called { get; } = new();
            public double PendingMs, StepMs;
            public string Waiting;
            public IDeviceHandle CallTarget;
            public int TransferPhase;
            public IDeviceHandle TransferSource, TransferTarget;
            public Cargo TransferCargo;
            public int TransferDuration;
            public double TransferElapsed;
            public bool TransferPaused;

            public Step CurrentStep
            {
                get
                {
                    while (_frames.Count > 0 && _frames[^1].Index >= _frames[^1].Steps.Count)
                    {
                        _frames.RemoveAt(_frames.Count - 1);
                    }
                    return _frames.Count == 0 ? null : _frames[^1].Steps[_frames[^1].Index];
                }
            }

            /// <summary>当前步骤做完：走下一步；elseSteps 不为空时先执行它</summary>
            public void Advance(List<Step> elseSteps)
            {
                _frames[^1].Index++;
                if (elseSteps is { Count: > 0 })
                {
                    _frames.Add(new Frame(elseSteps));
                }
                StepMs = 0;
                Waiting = null;
            }

            public void ClearTransfer()
            {
                TransferPhase = 0;
                TransferSource = TransferTarget = null;
                TransferCargo = null;
                TransferPaused = false;
                TransferElapsed = 0;
            }

            public object Root(string name) => name switch
            {
                "self" => Self,
                "cargo" => Member(Self, "cargo"),
                _ => Vars.TryGetValue(name, out var value) ? value : null
            };

            public object Member(object target, string name)
            {
                var world = _engine._world;
                switch (target)
                {
                    case DeviceRef device:
                        switch (name)
                        {
                            case "kind": return device.KindName;
                            case "id": return (long)device.Id;
                            case "layer": return world.LayerOf(device);
                        }
                        return Norm(world.Find(device.Id)?.Read(b => b.Get(name)));
                    case DockValue dock:
                        return name switch
                        {
                            "hoist" => world.Ref(dock.Hoist),
                            "tier" or "layer" => (long)dock.Tier,
                            "side" => dock.Side,
                            "conveyor" => world.Ref(dock.Conveyor),
                            _ => null
                        };
                    case Cell cell:
                        return name switch
                        {
                            "name" => cell.Name,
                            "tier" or "layer" => (long)cell.Tier,
                            "bay" => (long)cell.Bay,
                            "row" => (long)cell.Row,
                            "code" => (long)cell.Code,
                            "device" => cell.Device is int id ? world.Ref(id) : null,
                            _ => null
                        };
                    case Cargo cargo:
                        return name switch
                        {
                            "palletId" => cargo.PalletId,
                            "destination" => cargo.Destination > 0 ? (long)cargo.Destination : null,
                            "instruction" => (long)cargo.Instruction,
                            _ => null
                        };
                }
                return null;
            }

            public object Call(string function, object[] args) => function switch
            {
                "deviceAt" => _engine._world.DeviceAt(args[0], _engine.SelfTier(this)),
                "dock" => _engine._world.DockOf(args[0]),
                "dockAt" => _engine._world.DockAt(args[0], args[1], args[2]),
                "next" => _engine._world.Next(args[0]),
                "layerOf" => _engine._world.LayerOf(args[0]),
                "toward" => _engine._world.Toward(args[0], args[1]),
                _ => throw new InvalidOperationException($"函数 {function} 不存在")
            };
        }
    }
}
