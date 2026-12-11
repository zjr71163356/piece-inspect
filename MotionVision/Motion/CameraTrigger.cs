namespace MotionVision;

public enum CameraTriggerMode
{
    Software = 0,
    HardwareLine1 = 1
}

public enum TriggerActivation
{
    RisingEdge = 0,
    FallingEdge = 1
}

public sealed record TriggerPulse(
    long Sequence,
    Pose LatchedPose,
    DateTime Timestamp,
    string Origin,
    int? PointIndex = null,
    int? TargetHole = null);

public interface ITriggerBus
{
    event Action<TriggerPulse>? Pulsed;
    long PulseCount { get; }
    TriggerPulse Emit(Pose latchedPose, string origin, int? pointIndex = null, int? targetHole = null);
}

public sealed class VirtualTriggerBus : ITriggerBus
{
    private long sequence;
    public event Action<TriggerPulse>? Pulsed;
    public long PulseCount => Volatile.Read(ref sequence);

    public TriggerPulse Emit(Pose latchedPose, string origin, int? pointIndex = null, int? targetHole = null)
    {
        long next = Interlocked.Increment(ref sequence);
        var pulse = new TriggerPulse(next, latchedPose, DateTime.Now, origin, pointIndex, targetHole);
        Pulsed?.Invoke(pulse);
        return pulse;
    }
}
