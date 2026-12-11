using System.IO;
using System.Threading.Channels;

namespace MotionVision;

public sealed record CameraSessionOptions(
    CameraTriggerMode TriggerMode,
    TriggerActivation Activation = TriggerActivation.RisingEdge,
    double ExposureUs = DetectionRecipe.DefaultExposureUs,
    int TimeoutMs = DetectionRecipe.DefaultTriggerTimeoutMs);

public sealed record FrameDelivery(GrayFrame? Frame, Exception? Error, TriggerPulse? Pulse);

public interface ICameraSession : IDisposable
{
    CameraTriggerMode TriggerMode { get; }
    bool IsArmed { get; }
    ChannelReader<FrameDelivery> Deliveries { get; }
    Task TriggerSoftwareAsync(GrayFrame scene, bool failFrame, CancellationToken token);
}

internal sealed class SimulatedCameraSession : ICameraSession
{
    private readonly Channel<FrameDelivery> deliveries = Channel.CreateBounded<FrameDelivery>(
        new BoundedChannelOptions(16) { SingleReader = false, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly Channel<TriggerPulse>? pulseQueue;
    private readonly ITriggerBus? triggerBus;
    private readonly Func<TriggerPulse, GrayFrame>? sceneFactory;
    private readonly Func<bool>? consumeFailFlag;
    private readonly CancellationTokenSource shutdown = new();
    private bool disposed;

    public CameraTriggerMode TriggerMode { get; }
    public bool IsArmed => !disposed;
    public ChannelReader<FrameDelivery> Deliveries => deliveries.Reader;

    public SimulatedCameraSession(
        CameraSessionOptions options,
        ITriggerBus? triggerBus = null,
        Func<TriggerPulse, GrayFrame>? sceneFactory = null,
        Func<bool>? consumeFailFlag = null)
    {
        TriggerMode = options.TriggerMode;
        if (TriggerMode == CameraTriggerMode.HardwareLine1)
        {
            this.triggerBus = triggerBus ?? throw new ArgumentNullException(nameof(triggerBus));
            this.sceneFactory = sceneFactory ?? throw new ArgumentNullException(nameof(sceneFactory));
            this.consumeFailFlag = consumeFailFlag;
            pulseQueue = Channel.CreateBounded<TriggerPulse>(
                new BoundedChannelOptions(16) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
            this.triggerBus.Pulsed += OnPulse;
            _ = ProcessPulsesAsync(shutdown.Token);
        }
    }

    public async Task TriggerSoftwareAsync(GrayFrame scene, bool failFrame, CancellationToken token)
    {
        if (disposed) throw new ObjectDisposedException(nameof(SimulatedCameraSession));
        if (TriggerMode != CameraTriggerMode.Software)
            throw new InvalidOperationException("当前相机处于硬件触发模式，不能执行软件触发。");
        token.ThrowIfCancellationRequested();
        var frame = scene with { TriggerKind = "软触发", TriggerSequence = null, TriggerLatencyMs = null };
        await deliveries.Writer.WriteAsync(new FrameDelivery(frame, null, null), token);
    }

    private void OnPulse(TriggerPulse pulse)
    {
        if (disposed || pulseQueue is null) return;
        pulseQueue.Writer.TryWrite(pulse);
    }

    private async Task ProcessPulsesAsync(CancellationToken stopping)
    {
        try
        {
            await foreach (var pulse in pulseQueue!.Reader.ReadAllAsync(stopping))
            {
                try
                {
                    if (consumeFailFlag?.Invoke() == true)
                    {
                        await deliveries.Writer.WriteAsync(
                            new FrameDelivery(null, new IOException($"硬件触发取图失败 (Line1 #{pulse.Sequence})"), pulse),
                            stopping);
                        continue;
                    }

                    var capturedAt = DateTime.Now;
                    double latencyMs = Math.Max(0, (capturedAt - pulse.Timestamp).TotalMilliseconds);
                    var frame = sceneFactory!(pulse) with
                    {
                        CapturedAt = capturedAt,
                        TriggerKind = "硬件触发 Line1",
                        TriggerSequence = pulse.Sequence,
                        TriggerLatencyMs = latencyMs
                    };
                    await deliveries.Writer.WriteAsync(new FrameDelivery(frame, null, pulse), stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    await deliveries.Writer.WriteAsync(new FrameDelivery(null, error, pulse), stopping);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (triggerBus is not null) triggerBus.Pulsed -= OnPulse;
        pulseQueue?.Writer.TryComplete();
        deliveries.Writer.TryComplete();
        shutdown.Cancel();
        shutdown.Dispose();
    }
}
