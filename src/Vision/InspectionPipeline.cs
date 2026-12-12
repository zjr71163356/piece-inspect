using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Media.Imaging;

namespace MotionVision;

public sealed record PipelineMetrics(
    int PendingInspect,
    int PendingPersist,
    long CompletedFrames,
    double LastInspectMs,
    double LastPersistMs,
    long FaultedFrames);

internal sealed record InspectedOutcome(
    GrayFrame Frame,
    BitmapSource FrozenBitmap,
    string PointName,
    Inspection? Result,
    InspectionRow Row,
    double InspectMs,
    bool Unjudged);

internal sealed record PipelineSubmission(Task<bool?> InspectTask, Task PersistTask);

internal sealed class InspectionPipeline : IDisposable
{
    public const int InspectCapacity = 16;
    public const int PersistCapacity = 32;

    private readonly string captureDirectory;
    private readonly SqlInspectionRepository? sqlRepository;
    private readonly Action<string> log;
    private readonly Func<Action, Task> runOnUiAsync;
    private readonly Action<PipelineMetrics>? metricsChanged;

    private readonly Channel<InspectWorkItem> inspectChannel = Channel.CreateBounded<InspectWorkItem>(
        new BoundedChannelOptions(InspectCapacity) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly Channel<PersistWorkItem> persistChannel = Channel.CreateBounded<PersistWorkItem>(
        new BoundedChannelOptions(PersistCapacity) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });

    private readonly CancellationTokenSource shutdown = new();
    private readonly Task inspectWorker;
    private readonly Task persistWorker;

    private int pendingInspect;
    private int pendingPersist;
    private long completedFrames;
    private long faultedFrames;
    private double lastInspectMs;
    private double lastPersistMs;
    private bool disposed;

    public int ArtificialInspectDelayMs { get; set; }
    public int ArtificialPersistDelayMs { get; set; }
    public PipelineMetrics Metrics => new(
        Volatile.Read(ref pendingInspect),
        Volatile.Read(ref pendingPersist),
        Volatile.Read(ref completedFrames),
        Volatile.Read(ref lastInspectMs),
        Volatile.Read(ref lastPersistMs),
        Volatile.Read(ref faultedFrames));

    public InspectionPipeline(
        string captureDirectory,
        SqlInspectionRepository? sqlRepository,
        Action<string> log,
        Func<Action, Task> runOnUiAsync,
        Action<PipelineMetrics>? metricsChanged = null)
    {
        this.captureDirectory = captureDirectory;
        this.sqlRepository = sqlRepository;
        this.log = log;
        this.runOnUiAsync = runOnUiAsync;
        this.metricsChanged = metricsChanged;

        inspectWorker = Task.Run(() => RunInspectWorkerAsync(shutdown.Token));
        persistWorker = Task.Run(RunPersistWorkerAsync);
    }

    public async Task<PipelineSubmission> EnqueueAsync(
        GrayFrame frame,
        string pointName,
        DetectionRecipe? recipe,
        Guid? jobId,
        InspectionRun? run,
        int pointIndex,
        Action<InspectedOutcome> onInspected,
        CancellationToken token,
        string lotNumber = "",
        string barcode = "",
        Action<InspectionRow, string?, string?>? onPersisted = null)
    {
        if (disposed) throw new ObjectDisposedException(nameof(InspectionPipeline));
        token.ThrowIfCancellationRequested();

        var inspectTcs = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var persistTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new InspectWorkItem(frame, pointName, recipe, jobId, run, pointIndex, lotNumber, barcode,
            onInspected, onPersisted, inspectTcs, persistTcs, token);

        Interlocked.Increment(ref pendingInspect);
        PublishMetrics();
        try
        {
            await inspectChannel.Writer.WriteAsync(item, token);
        }
        catch
        {
            Interlocked.Decrement(ref pendingInspect);
            PublishMetrics();
            throw;
        }
        return new PipelineSubmission(inspectTcs.Task, persistTcs.Task);
    }

    private async Task RunInspectWorkerAsync(CancellationToken stopping)
    {
        try
        {
            await foreach (var item in inspectChannel.Reader.ReadAllAsync(stopping))
            {
                Interlocked.Decrement(ref pendingInspect);
                PublishMetrics();
                if (item.Token.IsCancellationRequested)
                {
                    item.InspectCompleted.TrySetCanceled(item.Token);
                    item.PersistCompleted.TrySetCanceled(item.Token);
                    continue;
                }

                try
                {
                    var watch = Stopwatch.StartNew();
                    if (ArtificialInspectDelayMs > 0)
                        await Task.Delay(ArtificialInspectDelayMs, item.Token);

                    bool unjudged = item.Frame.ExpectedHoles is { Length: 0 };
                    Inspection? result = unjudged ? null : Vision.Inspect(item.Frame);
                    item.Token.ThrowIfCancellationRequested();

                    var bitmap = Vision.Bitmap(item.Frame);
                    watch.Stop();
                    double inspectMs = watch.Elapsed.TotalMilliseconds;
                    Volatile.Write(ref lastInspectMs, inspectMs);

                    const string unjudgedDetail = "视野内无完整目标孔";
                    string verdict = result is null ? "Unjudged" : result.Passed ? "OK" : "NG";
                    var row = new InspectionRow(
                        item.Frame.CapturedAt.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                        item.PointName,
                        verdict,
                        result?.Detail ?? unjudgedDetail,
                        item.Frame.CapturePose.X,
                        item.Frame.CapturePose.Y,
                        item.Frame.CapturePose.Z,
                        LotNumber: item.LotNumber,
                        Barcode: item.Barcode,
                        RecipeName: item.Recipe?.Name ?? item.PointName,
                        TriggerKind: item.Frame.TriggerKind,
                        CapturedFrame: item.Frame,
                        CapturedInspection: result);

                    var outcome = new InspectedOutcome(item.Frame, bitmap, item.PointName, result, row, inspectMs, unjudged);
                    await runOnUiAsync(() => item.OnInspected(outcome));

                    item.InspectCompleted.TrySetResult(result?.Passed);

                    if (unjudged && item.Run is null)
                    {
                        Interlocked.Increment(ref completedFrames);
                        item.PersistCompleted.TrySetResult();
                        PublishMetrics();
                        continue;
                    }

                    var persistItem = new PersistWorkItem(
                        item.Frame, item.PointName, result, row, item.Recipe, item.JobId,
                        item.Run, item.PointIndex, item.LotNumber, item.Barcode, inspectMs, item.OnPersisted, item.PersistCompleted);
                    Interlocked.Increment(ref pendingPersist);
                    PublishMetrics();
                    await persistChannel.Writer.WriteAsync(persistItem, stopping);
                }
                catch (OperationCanceledException canceled) when (item.Token.IsCancellationRequested || stopping.IsCancellationRequested)
                {
                    item.InspectCompleted.TrySetCanceled(canceled.CancellationToken);
                    item.PersistCompleted.TrySetCanceled(canceled.CancellationToken);
                }
                catch (Exception error)
                {
                    Interlocked.Increment(ref faultedFrames);
                    PublishMetrics();
                    item.InspectCompleted.TrySetException(error);
                    item.PersistCompleted.TrySetException(error);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            persistChannel.Writer.TryComplete();
        }
    }

    private async Task RunPersistWorkerAsync()
    {
        await foreach (var item in persistChannel.Reader.ReadAllAsync())
        {
            var watch = Stopwatch.StartNew();
            try
            {
                if (ArtificialPersistDelayMs > 0)
                    await Task.Delay(ArtificialPersistDelayMs);

                Guid resultId = Guid.NewGuid();
                string? imagePath = null;
                string id = $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{resultId:N}";
                try
                {
                    Directory.CreateDirectory(captureDirectory);
                    string path = Path.GetFullPath(Path.Combine(captureDirectory, id + ".png"));
                    byte[] pngBytes = Vision.EncodePng(item.Frame);
                    await File.WriteAllBytesAsync(path, pngBytes);
                    imagePath = path;
                }
                catch (Exception error)
                {
                    _ = runOnUiAsync(() => log("保存本地图像失败 · " + error.Message));
                }

                bool hasWorkpieceMapping = item.Frame.ExpectedHoles is not null || item.Frame.Engine != InspectionEngineKind.FourHoleOpenCv;
                var workpieceDefects = !hasWorkpieceMapping ? null : item.Result?.Defects
                    .Select(defect => new
                    {
                        defect.Kind,
                        defect.Pixel,
                        defect.Box,
                        defect.Confidence,
                        WorkpieceMm = Vision.ToWorkpiece(item.Frame, defect.Pixel)
                    })
                    .ToArray();

                string json = JsonSerializer.Serialize(new
                {
                    Row = item.Row,
                    item.Frame.CapturePose,
                    item.Frame.Source,
                    item.Frame.CapturedAt,
                    Result = item.Result,
                    VisionBackend = Vision.BackendName,
                    InspectionEngine = InspectionEngineRegistry.DisplayName(item.Frame.Engine),
                    SampleLabel = item.Frame.SampleLabel,
                    Recipe = item.Recipe?.Name,
                    JobId = item.JobId,
                    item.Frame.ExposureUs,
                    item.Frame.PositionToleranceMm,
                    PixelsPerMillimeter = !hasWorkpieceMapping ? (double?)null : item.Frame.Scale,
                    WorkpieceDefects = workpieceDefects,
                    RunId = item.Run?.RunId,
                    LotNumber = string.IsNullOrWhiteSpace(item.LotNumber) ? null : item.LotNumber,
                    WorkpieceBarcode = string.IsNullOrWhiteSpace(item.Barcode) ? item.Run?.SerialNumber : item.Barcode,
                    PointIndex = item.PointIndex,
                    ResultId = resultId,
                    ImagePath = imagePath,
                    item.Frame.TriggerKind,
                    item.Frame.TriggerSequence,
                    item.Frame.TriggerLatencyMs,
                    InspectMs = Math.Round(item.InspectMs, 2)
                });

                string? jsonPath = null;
                try
                {
                    Directory.CreateDirectory(captureDirectory);
                    jsonPath = Path.GetFullPath(Path.Combine(captureDirectory, id + ".json"));
                    await File.WriteAllTextAsync(jsonPath, json);
                }
                catch (Exception error)
                {
                    _ = runOnUiAsync(() => log("保存本地结果失败 · " + error.Message));
                }

                if (item.Run is not null)
                {
                    try
                    {
                        await sqlRepository!.SavePointAsync(item.Run, resultId, item.PointIndex, item.Frame, item.Row, imagePath, json);
                    }
                    catch (Exception error)
                    {
                        throw new InvalidOperationException(
                            $"SQL Server 点位保存失败 · {item.Run.RunId:D} · {item.PointName} · {error.Message}", error);
                    }
                }

                if (item.OnPersisted is not null)
                {
                    var capturedImagePath = imagePath;
                    var capturedJsonPath = jsonPath;
                    _ = runOnUiAsync(() => item.OnPersisted(item.Row, capturedImagePath, capturedJsonPath));
                }

                watch.Stop();
                Volatile.Write(ref lastPersistMs, watch.Elapsed.TotalMilliseconds);
                Interlocked.Increment(ref completedFrames);
                item.PersistCompleted.TrySetResult();
            }
            catch (Exception error)
            {
                Interlocked.Increment(ref faultedFrames);
                item.PersistCompleted.TrySetException(error);
            }
            finally
            {
                Interlocked.Decrement(ref pendingPersist);
                PublishMetrics();
            }
        }
    }

    private void PublishMetrics()
    {
        if (metricsChanged is null) return;
        var snapshot = Metrics;
        _ = runOnUiAsync(() => metricsChanged(snapshot));
    }

    public async Task DrainAsync(TimeSpan timeout)
    {
        inspectChannel.Writer.TryComplete();
        try
        {
            await Task.WhenAll(inspectWorker, persistWorker).WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            shutdown.Cancel();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        inspectChannel.Writer.TryComplete();
        shutdown.Cancel();
        try
        {
            // Persist worker has no blocking UI-thread dependency, so flushing queued writes cannot deadlock WPF.
            persistWorker.Wait(TimeSpan.FromSeconds(2));
        }
        catch { }
        shutdown.Dispose();
    }

    private sealed record InspectWorkItem(
        GrayFrame Frame,
        string PointName,
        DetectionRecipe? Recipe,
        Guid? JobId,
        InspectionRun? Run,
        int PointIndex,
        string LotNumber,
        string Barcode,
        Action<InspectedOutcome> OnInspected,
        Action<InspectionRow, string?, string?>? OnPersisted,
        TaskCompletionSource<bool?> InspectCompleted,
        TaskCompletionSource PersistCompleted,
        CancellationToken Token);

    private sealed record PersistWorkItem(
        GrayFrame Frame,
        string PointName,
        Inspection? Result,
        InspectionRow Row,
        DetectionRecipe? Recipe,
        Guid? JobId,
        InspectionRun? Run,
        int PointIndex,
        string LotNumber,
        string Barcode,
        double InspectMs,
        Action<InspectionRow, string?, string?>? OnPersisted,
        TaskCompletionSource PersistCompleted);
}
