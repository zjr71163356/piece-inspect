using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace MotionVision;

public record Pose(double X, double Y, double Z)
{
    public static Pose Center => new(100, 75, 25);
    public bool InRange => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z)
        && X >= 0 && X <= 200 && Y >= 0 && Y <= 150 && Z >= 0 && Z <= 50;
}

public interface IMotionController
{
    Pose Position { get; }
    bool IsMoving { get; }
    bool EmergencyStopped { get; }
    ITriggerBus TriggerBus { get; }
    event Action<TriggerPulse>? HardwareTriggerPulsed;
    Task MoveAsync(Pose target, double speed, CancellationToken cancellationToken);
    Task<TriggerPulse> MoveAndPulseAsync(Pose target, double speed, int settleMs, int pointIndex, int? targetHole, CancellationToken cancellationToken);
    TriggerPulse EmitTriggerPulse(string origin = "Motion.Line1", int? pointIndex = null, int? targetHole = null);
    void Stop(bool emergency = false);
    void ResetEmergency();
}

public class SimulatedMotion : INotifyPropertyChanged, IMotionController
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<Pose>? PositionChanged;
    public event Action<TriggerPulse>? HardwareTriggerPulsed;
    private CancellationTokenSource? moveCancellation;
    public ITriggerBus TriggerBus { get; }
    public Pose Position { get; private set; } = Pose.Center;
    public bool IsMoving { get; private set; }
    public bool EmergencyStopped { get; private set; }

    public SimulatedMotion(ITriggerBus? triggerBus = null)
    {
        TriggerBus = triggerBus ?? new VirtualTriggerBus();
    }

    public async Task MoveAsync(Pose target, double speed, CancellationToken cancellationToken)
    {
        if (!target.InRange) throw new ArgumentOutOfRangeException(nameof(target), "目标超过软件行程限位。");
        if (!double.IsFinite(speed) || speed < 1 || speed > 150) throw new ArgumentOutOfRangeException(nameof(speed));
        if (EmergencyStopped) throw new InvalidOperationException("请先复位模拟急停。");
        if (IsMoving) throw new InvalidOperationException("已有运动正在执行。");
        cancellationToken.ThrowIfCancellationRequested();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        moveCancellation = linked;
        IsMoving = true;
        Notify(nameof(IsMoving));
        var start = Position;
        double distance = Math.Sqrt(Math.Pow(target.X-start.X, 2) + Math.Pow(target.Y-start.Y, 2) + Math.Pow(target.Z-start.Z, 2));
        // Cubic interpolation has peak velocity 1.5 times its average velocity.
        double duration = Math.Max(0.12, distance * 1.5 / speed);
        var clock = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                double t = Math.Min(1, clock.Elapsed.TotalSeconds / duration);
                double progress = t*t*(3-2*t);
                Position = new(start.X+(target.X-start.X)*progress, start.Y+(target.Y-start.Y)*progress, start.Z+(target.Z-start.Z)*progress);
                Notify(nameof(Position));
                PositionChanged?.Invoke(Position);
                if (t >= 1) break;
                await Task.Delay(20, linked.Token);
            }
        }
        finally
        {
            moveCancellation = null;
            IsMoving = false;
            Notify(nameof(IsMoving));
        }
    }

    public async Task<TriggerPulse> MoveAndPulseAsync(Pose target, double speed, int settleMs, int pointIndex, int? targetHole, CancellationToken cancellationToken)
    {
        if (settleMs < 0) throw new ArgumentOutOfRangeException(nameof(settleMs));
        await MoveAsync(target, speed, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (settleMs > 0) await Task.Delay(settleMs, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return EmitTriggerPulse("Motion.Line1", pointIndex, targetHole);
    }

    public TriggerPulse EmitTriggerPulse(string origin = "Motion.Line1", int? pointIndex = null, int? targetHole = null)
    {
        if (EmergencyStopped) throw new InvalidOperationException("请先复位模拟急停。");
        var pulse = TriggerBus.Emit(Position, origin, pointIndex, targetHole);
        HardwareTriggerPulsed?.Invoke(pulse);
        return pulse;
    }

    public void Stop(bool emergency = false)
    {
        if (emergency) { EmergencyStopped = true; Notify(nameof(EmergencyStopped)); }
        moveCancellation?.Cancel();
    }

    public void ResetEmergency()
    {
        if (IsMoving) throw new InvalidOperationException("等待运动停止后再复位。");
        EmergencyStopped = false;
        Notify(nameof(EmergencyStopped));
    }

    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
