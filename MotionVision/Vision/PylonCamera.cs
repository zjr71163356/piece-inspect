using System.IO;
using System.Threading.Channels;
using System.Windows.Media.Imaging;
using Basler.Pylon;

namespace MotionVision;

internal static class PylonCamera
{
    public static ICameraSession OpenSession(
        CameraSessionOptions options,
        ITriggerBus? triggerBus = null,
        Func<TriggerPulse, GrayFrame>? sceneFactory = null,
        Func<bool>? consumeFailFlag = null,
        Func<Pose>? physicalPoseProvider = null)
    {
        try
        {
            return new PylonCameraSession(options, triggerBus, sceneFactory, consumeFailFlag, physicalPoseProvider);
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            throw new InvalidOperationException("无法加载 Basler pylon 运行时。请安装与 SDK 匹配的 Windows x64 版本并启用 Camera Emulation Support。", error);
        }
    }

    public static async Task<GrayFrame> CaptureAsync(GrayFrame scene, bool failFrame, CancellationToken token)
    {
        try
        {
            return await Task.Run(async () =>
            {
                using var session = OpenSession(new CameraSessionOptions(
                    CameraTriggerMode.Software,
                    ExposureUs: scene.ExposureUs ?? DetectionRecipe.DefaultExposureUs));
                await session.TriggerSoftwareAsync(scene, failFrame, token);
                var delivery = await session.Deliveries.ReadAsync(token);
                if (delivery.Error is not null) throw delivery.Error;
                return delivery.Frame ?? throw new IOException("pylon 未返回有效图像。");
            }, token);
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            throw new InvalidOperationException("无法加载 Basler pylon 运行时。请安装与 SDK 匹配的 Windows x64 版本并启用 Camera Emulation Support。", error);
        }
    }
}

internal sealed class PylonCameraSession : ICameraSession
{
    private readonly Camera camera;
    private readonly IStreamGrabber grabber;
    private readonly string serialNumber;
    private readonly bool isEmulator;
    private readonly CameraSessionOptions options;
    private readonly ITriggerBus? triggerBus;
    private readonly Func<TriggerPulse, GrayFrame>? sceneFactory;
    private readonly Func<bool>? consumeFailFlag;
    private readonly Func<Pose>? physicalPoseProvider;
    private readonly Channel<FrameDelivery> deliveries = Channel.CreateBounded<FrameDelivery>(
        new BoundedChannelOptions(16) { SingleReader = false, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly Channel<TriggerPulse>? pulseQueue;
    private readonly SemaphoreSlim emulatorGate = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private PendingShot? pendingShot;
    private long physicalSequence;
    private bool disposed;

    public CameraTriggerMode TriggerMode => options.TriggerMode;
    public bool IsArmed => !disposed && camera.IsOpen;
    public ChannelReader<FrameDelivery> Deliveries => deliveries.Reader;

    public PylonCameraSession(
        CameraSessionOptions options,
        ITriggerBus? triggerBus,
        Func<TriggerPulse, GrayFrame>? sceneFactory,
        Func<bool>? consumeFailFlag,
        Func<Pose>? physicalPoseProvider)
    {
        this.options = options;
        this.triggerBus = triggerBus;
        this.sceneFactory = sceneFactory;
        this.consumeFailFlag = consumeFailFlag;
        this.physicalPoseProvider = physicalPoseProvider;

        var devices = CameraFinder.Enumerate();
        var device = devices.FirstOrDefault(info => info[CameraInfoKey.DeviceType] == "BaslerCamEmu")
            ?? devices.FirstOrDefault()
            ?? throw new InvalidOperationException("未找到 pylon 相机。若使用虚拟相机，请启用 Camera Emulation Support 并在启动前设置 PYLON_CAMEMU=1。");

        isEmulator = device[CameraInfoKey.DeviceType] == "BaslerCamEmu";
        serialNumber = device[CameraInfoKey.SerialNumber] ?? "unknown";
        camera = new Camera(device);
        try
        {
            camera.Open();
            ConfigureBaseParameters();
            grabber = camera.StreamGrabber ?? throw new InvalidOperationException("pylon 相机没有可用的采集流。");
            grabber.ImageGrabbed += OnImageGrabbed;

            if (!isEmulator && TriggerMode == CameraTriggerMode.HardwareLine1)
            {
                // Physical camera path: arm Line1 hardware edge trigger and stay continuously grabbing via callback.
                grabber.Start(GrabStrategy.OneByOne, GrabLoop.ProvidedByStreamGrabber);
            }
            else if (isEmulator && TriggerMode == CameraTriggerMode.HardwareLine1)
            {
                // BaslerCamEmu has no physical electrical pins on Line1; bridge virtual Line1 pulses into the callback pipeline.
                if (triggerBus is null || sceneFactory is null)
                    throw new ArgumentNullException(nameof(triggerBus), "虚拟相机硬件触发桥接需要提供触发总线与场景工厂。");
                pulseQueue = Channel.CreateBounded<TriggerPulse>(
                    new BoundedChannelOptions(16) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
                triggerBus.Pulsed += OnVirtualPulse;
                _ = ProcessVirtualPulsesAsync(shutdown.Token);
            }
        }
        catch
        {
            camera.Dispose();
            throw;
        }
    }

    private void ConfigureBaseParameters()
    {
        var parameters = camera.Parameters;
        parameters[PLCamera.PixelFormat].SetValue(PLCamera.PixelFormat.Mono8);
        if (parameters[PLCamera.ExposureTime].IsWritable)
            parameters[PLCamera.ExposureTime].SetValue(options.ExposureUs);
        parameters[PLCamera.AcquisitionMode].SetValue(PLCamera.AcquisitionMode.Continuous);
        parameters[PLCamera.TriggerSelector].SetValue(PLCamera.TriggerSelector.FrameStart);
        parameters[PLCamera.TriggerMode].SetValue(PLCamera.TriggerMode.On);

        if (!isEmulator && TriggerMode == CameraTriggerMode.HardwareLine1)
        {
            parameters[PLCamera.TriggerSource].SetValue(PLCamera.TriggerSource.Line1);
            parameters[PLCamera.TriggerActivation].SetValue(
                options.Activation == TriggerActivation.RisingEdge
                    ? PLCamera.TriggerActivation.RisingEdge
                    : PLCamera.TriggerActivation.FallingEdge);
        }
        else
        {
            if (isEmulator)
            {
                parameters[PLCamera.TestImageSelector].SetValue(PLCamera.TestImageSelector.Off);
                parameters[PLCamera.ImageFileMode].SetValue(PLCamera.ImageFileMode.On);
            }
            parameters[PLCamera.TriggerSource].SetValue(PLCamera.TriggerSource.Software);
        }
    }

    public async Task TriggerSoftwareAsync(GrayFrame scene, bool failFrame, CancellationToken token)
    {
        if (disposed) throw new ObjectDisposedException(nameof(PylonCameraSession));
        if (TriggerMode != CameraTriggerMode.Software)
            throw new InvalidOperationException("当前 pylon 会话处于硬件触发模式，不能执行软件触发。");
        await ExecuteShotAsync(scene, failFrame, pulse: null, token);
    }

    private void OnVirtualPulse(TriggerPulse pulse)
    {
        if (disposed || pulseQueue is null) return;
        pulseQueue.Writer.TryWrite(pulse);
    }

    private async Task ProcessVirtualPulsesAsync(CancellationToken stopping)
    {
        try
        {
            await foreach (var pulse in pulseQueue!.Reader.ReadAllAsync(stopping))
            {
                try
                {
                    bool failFrame = consumeFailFlag?.Invoke() == true;
                    var scene = sceneFactory!(pulse);
                    await ExecuteShotAsync(scene, failFrame, pulse, stopping);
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

    private async Task ExecuteShotAsync(GrayFrame scene, bool failFrame, TriggerPulse? pulse, CancellationToken token)
    {
        var shot = new PendingShot(scene, pulse, DateTime.Now);
        await emulatorGate.WaitAsync(token);
        string? temporaryImage = null;
        try
        {
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                if (isEmulator)
                {
                    // BaslerCamEmu locks ImageFilename while grabbing; stop briefly to swap the simulated scene image.
                    if (grabber.IsGrabbing) grabber.Stop();
                    temporaryImage = Path.Combine(Path.GetTempPath(), $"motionvision-pylon-{Guid.NewGuid():N}.png");
                    using (var output = File.Create(temporaryImage))
                    {
                        var encoder = new PngBitmapEncoder();
                        encoder.Frames.Add(BitmapFrame.Create(Vision.Bitmap(scene)));
                        encoder.Save(output);
                    }

                    var parameters = camera.Parameters;
                    parameters[PLCamera.OffsetX].SetValue(0);
                    parameters[PLCamera.OffsetY].SetValue(0);
                    parameters[PLCamera.Width].SetValue(scene.Width);
                    parameters[PLCamera.Height].SetValue(scene.Height);
                    if (scene.ExposureUs is double exposureUs && parameters[PLCamera.ExposureTime].IsWritable)
                        parameters[PLCamera.ExposureTime].SetValue(exposureUs);
                    parameters[PLCamera.ImageFilename].SetValue(temporaryImage);
                }

                Volatile.Write(ref pendingShot, shot);
                if (!grabber.IsGrabbing)
                    grabber.Start(GrabStrategy.OneByOne, GrabLoop.ProvidedByStreamGrabber);

                if (isEmulator && failFrame)
                {
                    camera.Parameters[PLCamera.ForceFailedBufferCount].SetValue(1);
                    camera.Parameters[PLCamera.ForceFailedBuffer].Execute();
                }

                if (camera.CanWaitForFrameTriggerReady)
                    camera.WaitForFrameTriggerReady(options.TimeoutMs, TimeoutHandling.ThrowException);
                token.ThrowIfCancellationRequested();
                camera.ExecuteSoftwareTrigger();
            }, token);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(options.TimeoutMs);
            try
            {
                var delivery = await shot.Completion.Task.WaitAsync(timeout.Token);
                await deliveries.Writer.WriteAsync(delivery, token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("pylon 相机未在规定时间内返回图像。");
            }
            finally
            {
                Interlocked.CompareExchange(ref pendingShot, null, shot);
                if (isEmulator && grabber.IsGrabbing) grabber.Stop();
            }
        }
        finally
        {
            if (temporaryImage is not null && File.Exists(temporaryImage))
                File.Delete(temporaryImage);
            emulatorGate.Release();
        }
    }

    private void OnImageGrabbed(object? sender, ImageGrabbedEventArgs e)
    {
        var shot = Interlocked.Exchange(ref pendingShot, null);
        try
        {
            var result = e.GrabResult;
            var capturedAt = DateTime.Now;
            if (!result.GrabSucceeded)
            {
                var error = new IOException($"pylon 取图失败 ({result.ErrorCode}): {result.ErrorDescription}");
                PublishCallbackResult(shot, new FrameDelivery(null, error, shot?.Pulse));
                return;
            }

            using var converter = new PixelDataConverter { OutputPixelFormat = PixelType.Mono8 };
            var pixels = new byte[result.Width * result.Height];
            converter.Convert(pixels, result);

            if (shot is not null)
            {
                if (result.Width != shot.Scene.Width || result.Height != shot.Scene.Height)
                {
                    PublishCallbackResult(shot, new FrameDelivery(
                        null,
                        new InvalidDataException($"pylon 返回了意外尺寸 {result.Width} × {result.Height}。"),
                        shot.Pulse));
                    return;
                }

                string triggerKind = shot.Pulse is null ? "软触发" : "硬件触发 Line1";
                double? latencyMs = shot.Pulse is null ? null : Math.Max(0, (capturedAt - shot.Pulse.Timestamp).TotalMilliseconds);
                var frame = shot.Scene with
                {
                    Pixels = pixels,
                    Source = $"Basler pylon 虚拟相机 / {serialNumber}",
                    CapturedAt = capturedAt,
                    TriggerKind = triggerKind,
                    TriggerSequence = shot.Pulse?.Sequence,
                    TriggerLatencyMs = latencyMs
                };
                PublishCallbackResult(shot, new FrameDelivery(frame, null, shot.Pulse));
            }
            else
            {
                // Unsolicited physical hardware-triggered frame from Line1.
                long sequence = Interlocked.Increment(ref physicalSequence);
                var pose = physicalPoseProvider?.Invoke() ?? Pose.Center;
                var frame = new GrayFrame(
                    result.Width,
                    result.Height,
                    pixels,
                    pose,
                    $"Basler pylon 相机 / {serialNumber}",
                    capturedAt,
                    ExposureUs: options.ExposureUs,
                    TriggerKind: "硬件触发 Line1",
                    TriggerSequence: sequence);
                deliveries.Writer.TryWrite(new FrameDelivery(frame, null, null));
            }
        }
        catch (Exception error)
        {
            PublishCallbackResult(shot, new FrameDelivery(null, error, shot?.Pulse));
        }
    }

    private void PublishCallbackResult(PendingShot? shot, FrameDelivery delivery)
    {
        if (shot is not null) shot.Completion.TrySetResult(delivery);
        else deliveries.Writer.TryWrite(delivery);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (triggerBus is not null) triggerBus.Pulsed -= OnVirtualPulse;
        pulseQueue?.Writer.TryComplete();
        deliveries.Writer.TryComplete();
        shutdown.Cancel();
        try
        {
            grabber.ImageGrabbed -= OnImageGrabbed;
            if (grabber.IsGrabbing) grabber.Stop();
        }
        catch { }
        camera.Dispose();
        emulatorGate.Dispose();
        shutdown.Dispose();
    }

    private sealed record PendingShot(GrayFrame Scene, TriggerPulse? Pulse, DateTime StartedAt)
    {
        public TaskCompletionSource<FrameDelivery> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
