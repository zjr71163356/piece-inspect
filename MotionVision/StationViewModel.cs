using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace MotionVision;

public sealed class ActionCommand(Action execute, Func<bool>? allowed = null) : ICommand
{
    public bool CanExecute(object? parameter) => allowed?.Invoke() ?? true;
    public void Execute(object? parameter) => execute();
    public event EventHandler? CanExecuteChanged { add => CommandManager.RequerySuggested += value; remove => CommandManager.RequerySuggested -= value; }
}

public record InspectionRow(string Time, string Point, string Result, string Detail, double X, double Y, double Z);

public class StationViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<GrayFrame, Inspection>? Inspected;
    public event Action? InspectionSequenceStarted;
    public event Action? ClearImageOverlay;
    public SimulatedMotion Motion { get; } = new();
    public ObservableCollection<InspectionRow> Results { get; } = [];
    public ObservableCollection<string> Messages { get; } = [];
    public string TargetX { get; set; } = "100";
    public string TargetY { get; set; } = "75";
    public string TargetZ { get; set; } = "25";
    public string Speed { get; set; } = "80";
    public string JogStep { get; set; } = "5";
    public string WorkpieceBarcode { get; set; } = "";
    public string SqlStorageStatus => sqlRepository is null ? "保存位置：本地文件" : "保存位置：SQL Server 和本地文件";
    public int DefectIndex { get; set; }
    private bool usePylon;
    private bool failNextPylonFrame;
    private bool useHardwareTrigger;
    private bool dropNextHardwarePulse;
    private ICameraSession? standbyCamera;
    private CancellationTokenSource? standbyCancellation;
    public bool UsePylon
    {
        get => usePylon;
        set
        {
            if (usePylon == value) return;
            DisarmStandbyHardware();
            usePylon = value;
            if (!value) FailNextPylonFrame = false;
            Notify();
            Notify(nameof(CanConfigurePylon));
        }
    }
    public bool FailNextPylonFrame
    {
        get => failNextPylonFrame;
        set { failNextPylonFrame = value; Notify(); }
    }
    public bool UseHardwareTrigger
    {
        get => useHardwareTrigger;
        set
        {
            if (useHardwareTrigger == value) return;
            if (!value)
            {
                DisarmStandbyHardware();
                DropNextHardwarePulse = false;
            }
            useHardwareTrigger = value;
            Notify();
            Notify(nameof(CanConfigureHardwareTrigger));
            Notify(nameof(CanToggleHardwareArm));
            Notify(nameof(CanEmitHardwarePulse));
            Notify(nameof(HardwareArmButton));
            Notify(nameof(TriggerStatusText));
            Notify(nameof(ActiveRecipeName));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public bool DropNextHardwarePulse
    {
        get => dropNextHardwarePulse;
        set { dropNextHardwarePulse = value; Notify(); }
    }
    public bool CanConfigurePylon => UsePylon && CanOperate;
    public bool IsHardwareArmed => standbyCamera is not null;
    public bool CanConfigureHardwareTrigger => UseHardwareTrigger && CanOperate;
    public bool CanToggleHardwareArm => UseHardwareTrigger && (IsHardwareArmed || CanOperate);
    public bool CanEmitHardwarePulse => UseHardwareTrigger && !Motion.EmergencyStopped && (IsHardwareArmed || CanOperate);
    public string HardwareArmButton => IsHardwareArmed ? "停止硬触发监听" : "硬件触发待命";
    public string TriggerStatusText => !UseHardwareTrigger
        ? "触发模式：软触发"
        : IsHardwareArmed ? "触发模式：硬触发 Line1 · 已布防监听" : "触发模式：硬触发 Line1 · 待机";
    private bool busy;
    private string status = "模拟控制器就绪";
    private BitmapSource? image;
    private string frameInfo = "";
    private CancellationTokenSource? operation;
    private readonly string captureDirectory;
    private readonly string recipePath;
    private readonly SqlInspectionRepository? sqlRepository;
    private readonly SynchronizationContext? uiContext = SynchronizationContext.Current;
    private readonly InspectionPipeline pipeline;
    internal InspectionPipeline Pipeline => pipeline;
    private string pipelineStatus = "流水线：待检 0 | 待存 0 · 就绪";
    public string PipelineStatus { get => pipelineStatus; private set { pipelineStatus = value; Notify(); } }
    private DetectionRecipe activeRecipe = DetectionRecipe.Default();
    public ObservableCollection<RecipePoint> RecipePoints { get; } = [];
    public int SelectedRecipePointIndex { get; set; } = -1;
    private bool HasSelectedRecipePoint => SelectedRecipePointIndex >= 0 && SelectedRecipePointIndex < RecipePoints.Count;
    public string RecipeName { get; set; } = "";
    public string SettleMs { get; set; } = "";
    public string ExposureUs { get; set; } = "";
    public string ToleranceMm { get; set; } = "";
    public int RecipeTriggerModeIndex { get; set; }
    public string TriggerTimeoutMs { get; set; } = "";
    public string ActiveRecipeName => $"当前运行：{activeRecipe.Name}（{activeRecipe.Points.Length} 点 · {(UseHardwareTrigger ? "硬触发" : "软触发")}）";
    private readonly PlcLink plc;
    private PlcSimulator? plcSimulator;
    private bool plcExchangeInProgress;
    private Guid? lastPlcStart;
    private Guid? pendingPlcAck;
    private bool closed;
    private string plcReply = "尚未连接";
    private bool useLegacyPlc;
    public bool UseLegacyPlc
    {
        get => useLegacyPlc;
        set
        {
            if (!CanSelectPlcProtocol) return;
            useLegacyPlc = value;
            Notify();
        }
    }
    public bool CanSelectPlcProtocol => plc.Port == 0 && !plcExchangeInProgress;
    public bool CanSimulatePlcTimeout => CanSendPlc && !UseLegacyPlc;
    public bool DropNextPlcRead
    {
        get => plc.DropNextRegisterReply;
        set { plc.DropNextRegisterReply = value; Notify(); }
    }
    private string PlcProtocol => UseLegacyPlc ? "文本 TCP" : "Modbus TCP";
    internal int PlcPort => plc.Port;
    public string PlcState => plc.Port == 0 ? "PLC 模拟器未启动" : $"{PlcProtocol} 127.0.0.1:{plc.Port} · {plc.State}";
    public string PlcSummary => plc.Port == 0 ? "等待连接" : $"{plc.Summary} · {PlcProtocol} {plc.Port}";
    public string PlcReply { get => plcReply; private set { plcReply = value; Notify(); } }
    public string PlcConnectionButton => plcSimulator is null ? "连接模拟 PLC" : "模拟断线";
    public bool CanSendPlc => plcSimulator is not null && !plcExchangeInProgress;
    public string Status { get => status; private set { status = value; Notify(); } }
    public BitmapSource? Image { get => image; private set { image = value; Notify(); } }
    public string FrameInfo { get => frameInfo; private set { frameInfo = value; Notify(); } }
    public string VisionTitle => $"视觉检测 / {Vision.BackendName}";
    public bool CanOperate => !busy && !Motion.EmergencyStopped;
    public string Coordinates => $"X  {Motion.Position.X,7:F2}     Y  {Motion.Position.Y,7:F2}     Z  {Motion.Position.Z,6:F2}  mm";
    public ICommand MoveCommand { get; }
    public ICommand HomeCommand { get; }
    public ICommand RecipeCommand { get; }
    public ICommand NewRecipeCommand { get; }
    public ICommand TeachPointCommand { get; }
    public ICommand ReplacePointCommand { get; }
    public ICommand RemovePointCommand { get; }
    public ICommand SaveRecipeCommand { get; }
    public ICommand OpenRecipeCommand { get; }
    public ICommand ExportRecipeCommand { get; }
    public ICommand PlcConnectionCommand { get; }
    public ICommand PlcStartCommand { get; }
    public ICommand PlcRepeatCommand { get; }
    public ICommand PlcStatusCommand { get; }
    public ICommand PlcAckCommand { get; }
    public ICommand CaptureCommand { get; }
    public ICommand ToggleHardwareArmCommand { get; }
    public ICommand EmitHardwarePulseCommand { get; }
    public ICommand LoadCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand EmergencyCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand ExportCommand { get; }
    public ICommand[] JogCommands { get; }

    public StationViewModel(string? captureDirectory = null, string? recipePath = null)
        : this(captureDirectory, recipePath, sqlConnectionString: null)
    {
    }

    internal StationViewModel(string? captureDirectory, string? recipePath, string? sqlConnectionString)
    {
        if (!string.IsNullOrWhiteSpace(sqlConnectionString)) sqlRepository = new SqlInspectionRepository(sqlConnectionString);
        this.captureDirectory = captureDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CAX","MotionVision","captures");
        this.recipePath = recipePath ?? Path.Combine(captureDirectory ?? Path.GetDirectoryName(this.captureDirectory)!, "recipe.json");
        pipeline = new InspectionPipeline(
            this.captureDirectory,
            sqlRepository,
            Log,
            RunOnUiAsync,
            metrics => PipelineStatus = $"流水线：待检 {metrics.PendingInspect} | 待存 {metrics.PendingPersist} · 算法 {metrics.LastInspectMs:F1}ms · 存盘 {metrics.LastPersistMs:F1}ms · 累计 {metrics.CompletedFrames} 帧");
        try { activeRecipe = DetectionRecipe.Load(this.recipePath); }
        catch (Exception error) { Log("配方加载失败，已使用默认配方 · " + error.Message); }
        useHardwareTrigger = activeRecipe.TriggerMode == CameraTriggerMode.HardwareLine1;
        EditRecipe(activeRecipe);
        plc = new PlcLink(() => CanOperate, RunPlcJob, () => Stop(false), message =>
        {
            Log(message);
            Notify(nameof(PlcState));
            Notify(nameof(PlcSummary));
            Notify(nameof(DropNextPlcRead));
            CommandManager.InvalidateRequerySuggested();
        });
        PlcConnectionCommand = new ActionCommand(async () => await TogglePlcConnection(), () => !plcExchangeInProgress);
        PlcStartCommand = new ActionCommand(async () =>
        {
            var id = Guid.NewGuid();
            var reply = await ExchangePlc($"START {id:D}");
            if (reply is null || reply.StartsWith("BUSY ") || reply.StartsWith("DONE ")) lastPlcStart = id;
            CommandManager.InvalidateRequerySuggested();
        }, () => CanSendPlc);
        PlcRepeatCommand = new ActionCommand(async () => await ExchangePlc($"START {lastPlcStart:D}"), () => CanSendPlc && lastPlcStart.HasValue);
        PlcStatusCommand = new ActionCommand(async () => await ExchangePlc("STATUS"), () => CanSendPlc);
        PlcAckCommand = new ActionCommand(async () => await ExchangePlc($"ACK {pendingPlcAck:D}"), () => CanSendPlc && pendingPlcAck.HasValue);
        MoveCommand = new ActionCommand(() => Run(async token => await Motion.MoveAsync(ParseTarget(), Parse(Speed,1,150),token)), () => CanOperate);
        HomeCommand = new ActionCommand(() => Run(async token =>
        {
            Status = "模拟回零";
            await Motion.MoveAsync(Motion.Position with { Z = 0 }, Parse(Speed,1,150), token);
            await Motion.MoveAsync(new(0,0,0), Parse(Speed,1,150), token);
        }), () => CanOperate);
        RecipeCommand = new ActionCommand(() => Run(async token => { await Recipe(token); }), () => CanOperate);
        NewRecipeCommand = new ActionCommand(() => EditRecipe(DetectionRecipe.Default() with { Name = "新配方", Points = [] }), () => CanOperate);
        TeachPointCommand = new ActionCommand(() => RecipePoints.Add(new RecipePoint(Motion.Position)), () => CanOperate && RecipePoints.Count < 50);
        ReplacePointCommand = new ActionCommand(() =>
        {
            if (HasSelectedRecipePoint) RecipePoints[SelectedRecipePointIndex] = new(Motion.Position);
        }, () => CanOperate && HasSelectedRecipePoint);
        RemovePointCommand = new ActionCommand(() =>
        {
            if (HasSelectedRecipePoint) RecipePoints.RemoveAt(SelectedRecipePointIndex);
        }, () => CanOperate && HasSelectedRecipePoint);
        SaveRecipeCommand = new ActionCommand(SaveRecipe, () => CanOperate);
        OpenRecipeCommand = new ActionCommand(OpenRecipe, () => CanOperate);
        ExportRecipeCommand = new ActionCommand(ExportRecipe, () => CanOperate);
        CaptureCommand = new ActionCommand(() => Run(CaptureManualAsync), () => CanOperate);
        ToggleHardwareArmCommand = new ActionCommand(async () => await ToggleHardwareArmAsync(), () => CanToggleHardwareArm);
        EmitHardwarePulseCommand = new ActionCommand(EmitHardwarePulse, () => CanEmitHardwarePulse);
        LoadCommand = new ActionCommand(LoadImage, () => CanOperate);
        StopCommand = new ActionCommand(() => Stop(false));
        EmergencyCommand = new ActionCommand(() => Stop(true));
        ResetCommand = new ActionCommand(() => { Motion.ResetEmergency(); Status = "急停已复位"; RefreshCommandState(); }, () => !busy && Motion.EmergencyStopped);
        ExportCommand = new ActionCommand(Export, () => !busy && Results.Count > 0);
        JogCommands = Enumerable.Range(0,6).Select(index => (ICommand)new ActionCommand(() => Run(token => Jog(index,token)), () => CanOperate)).ToArray();
        Motion.PositionChanged += _ => Notify(nameof(Coordinates));
        ShowFrame(Vision.CaptureWorkpiece(Motion.Position, 0));
    }

    private async void Run(Func<CancellationToken,Task> action) => await RunOperation(action);

    private async Task<string> RunPlcJob(Guid id)
    {
        bool passed = false;
        string result = await RunOperation(async token => { passed = await Recipe(token, id); });
        return result == "COMPLETE" ? (passed ? "OK" : "NG") : result;
    }

    private async Task TogglePlcConnection()
    {
        if (plcSimulator is not null)
        {
            DisconnectPlc("已断开 · 可重新连接查询批次");
            return;
        }

        plcExchangeInProgress = true;
        RefreshPlcControls();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var simulator = new PlcSimulator(UseLegacyPlc);
        try
        {
            plc.Listen(UseLegacyPlc);
            Notify(nameof(PlcState));
            Notify(nameof(PlcSummary));
            await simulator.ConnectAsync(plc.Port, timeout.Token);
            ObservePlcReply(await simulator.ExchangeAsync("STATUS", timeout.Token));
            if (closed) simulator.Dispose();
            else plcSimulator = simulator;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            simulator.Dispose();
            PlcReply = $"{PlcProtocol} 连接或读取状态超时";
        }
        catch (Exception error)
        {
            simulator.Dispose();
            PlcReply = "连接失败 · " + error.Message;
        }
        finally
        {
            plcExchangeInProgress = false;
            RefreshPlcControls();
        }
    }

    private async Task<string?> ExchangePlc(string request)
    {
        if (!CanSendPlc) return null;
        plcExchangeInProgress = true;
        RefreshPlcControls();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { return ObservePlcReply(await plcSimulator!.ExchangeAsync(request, timeout.Token)); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            DisconnectPlc($"{PlcProtocol} 响应超时 · 已断开，请重连查询批次状态");
            return null;
        }
        catch (Exception error)
        {
            DisconnectPlc("通讯失败 · " + error.Message);
            return null;
        }
        finally
        {
            plcExchangeInProgress = false;
            RefreshPlcControls();
        }
    }

    private string ObservePlcReply(string reply)
    {
        var parts = reply.Split(' ');
        if (parts is ["DONE", var job, _] && Guid.TryParse(job, out Guid id)) pendingPlcAck = id;
        else if (reply == "IDLE") pendingPlcAck = null;
        return PlcReply = reply;
    }

    private void DisconnectPlc(string message)
    {
        plcSimulator?.Dispose();
        plcSimulator = null;
        pendingPlcAck = null;
        DropNextPlcRead = false;
        PlcReply = message;
        RefreshPlcControls();
    }

    private void RefreshPlcControls()
    {
        Notify(nameof(PlcConnectionButton));
        Notify(nameof(CanSendPlc));
        Notify(nameof(CanSelectPlcProtocol));
        Notify(nameof(CanSimulatePlcTimeout));
        CommandManager.InvalidateRequerySuggested();
    }

    public void Close()
    {
        if (closed) return;
        closed = true;
        DisarmStandbyHardware();
        Stop(false);
        DisconnectPlc("已关闭");
        plc.Dispose();
        pipeline.Dispose();
    }

    private async Task<string> RunOperation(Func<CancellationToken,Task> action)
    {
        if (!CanOperate) return "FAULT";
        busy = true;
        operation = new();
        RefreshCommandState();
        Status = "执行中";
        try { await action(operation.Token); Status = "完成"; return "COMPLETE"; }
        catch (OperationCanceledException) { Status = Motion.EmergencyStopped ? "模拟急停已锁定" : "已停止"; return "ABORTED"; }
        catch (Exception error) { Status = "操作失败"; Log(error.Message); return "FAULT"; }
        finally
        {
            operation.Dispose(); operation = null; busy = false;
            RefreshCommandState();
        }
    }

    public void Stop(bool emergency)
    {
        if (emergency) DisarmStandbyHardware();
        Motion.Stop(emergency);
        operation?.Cancel();
        Status = emergency ? "模拟急停已锁定" : "已停止";
        RefreshCommandState();
    }

    private void RefreshCommandState()
    {
        Notify(nameof(CanOperate));
        Notify(nameof(CanConfigurePylon));
        Notify(nameof(CanConfigureHardwareTrigger));
        Notify(nameof(CanToggleHardwareArm));
        Notify(nameof(CanEmitHardwarePulse));
        Notify(nameof(IsHardwareArmed));
        Notify(nameof(HardwareArmButton));
        Notify(nameof(TriggerStatusText));
        CommandManager.InvalidateRequerySuggested();
    }

    private Task Jog(int index, CancellationToken token)
    {
        double step = Parse(JogStep,0.1,50) * (index%2 == 0 ? -1 : 1);
        Pose p = Motion.Position;
        p = (index/2) switch { 0 => p with { X = p.X+step }, 1 => p with { Y = p.Y+step }, _ => p with { Z = p.Z+step } };
        return Motion.MoveAsync(p,Parse(Speed,1,150),token);
    }

    private async Task<bool> Recipe(CancellationToken token, Guid? jobId = null)
    {
        var recipe = activeRecipe;
        bool? passed = await RunInspection("Recipe", recipe.Name, jobId, token,
            run => InspectRecipe(recipe, token, jobId, run));
        return passed ?? throw new InvalidOperationException("视野内无完整目标孔，请检查日志中的点位并调整配方。");
    }

    private async Task<bool?> RunInspection(string mode, string? recipeName, Guid? plcJobId,
        CancellationToken token, Func<InspectionRun?, Task<bool?>> inspect)
    {
        if (sqlRepository is null) return await inspect(null);

        string barcode = WorkpieceBarcode.Trim();
        if (barcode.Length is < 1 or > 100)
            throw new InvalidOperationException("请输入 1–100 个字符的工件条码，再启动检测。");

        var run = new InspectionRun(Guid.NewGuid(), barcode);
        try { await sqlRepository.StartRunAsync(run, mode, recipeName, plcJobId); }
        catch (Exception error)
        {
            throw new InvalidOperationException($"SQL Server 无法创建检测批次 · {run.RunId:D} · {error.Message}", error);
        }

        bool? passed = null;
        string status = "Faulted";
        bool inspectionFailed = false;
        try
        {
            token.ThrowIfCancellationRequested();
            bool? result = await inspect(run);
            token.ThrowIfCancellationRequested();
            passed = result;
            status = result.HasValue ? "Completed" : "Unjudged";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            inspectionFailed = true;
            status = Motion.EmergencyStopped ? "Emergency" : "Aborted";
            throw;
        }
        catch
        {
            inspectionFailed = true;
            throw;
        }
        finally
        {
            try { await sqlRepository.FinishRunAsync(run, status, passed); }
            catch (Exception error)
            {
                string message = $"SQL Server 无法更新检测批次 · {run.RunId:D} · {error.Message}";
                if (!inspectionFailed) throw new InvalidOperationException(message, error);
                Log(message);
            }
        }
        return passed;
    }

    private async Task CaptureManualAsync(CancellationToken token)
    {
        DisarmStandbyHardware();
        await RunInspection("Manual", null, null, token, async run =>
        {
            InspectionSequenceStarted?.Invoke();
            if (!UseHardwareTrigger)
            {
                var scene = Vision.CaptureWorkpiece(Motion.Position, DefectIndex);
                return await Inspect(await Acquire(scene, UsePylon, token), "手动", token, run: run);
            }

            int defect = DefectIndex;
            bool pylon = UsePylon;
            int timeoutMs = activeRecipe.TriggerTimeoutMs;
            var options = new CameraSessionOptions(
                CameraTriggerMode.HardwareLine1,
                TriggerActivation.RisingEdge,
                activeRecipe.ExposureUs,
                timeoutMs);
            bool failFrame = ConsumeFailNextPylonFrame(pylon);
            bool dropPulse = ConsumeDropNextHardwarePulse();

            Image = null;
            ClearImageOverlay?.Invoke();
            FrameInfo = pylon
                ? "Basler pylon · 硬件触发 Line1 等待外部脉冲"
                : "模拟相机 · 硬件触发 Line1 等待外部脉冲";

            using var session = await OpenCameraSessionAsync(
                options,
                pylon,
                pulse => BuildWorkpieceScene(pulse.LatchedPose, defect, pulse.TargetHole, recipe: null, pylon),
                () =>
                {
                    if (!failFrame) return false;
                    failFrame = false;
                    return true;
                },
                token);

            if (!dropPulse)
            {
                var pulse = Motion.EmitTriggerPulse("Manual.Line1");
                Log($"硬件触发 Line1 #{pulse.Sequence} · {pulse.Origin}");
            }
            else
            {
                Log("硬件触发 Line1：已模拟丢脉冲，等待超时看门狗");
            }

            var frame = await ReadTriggeredFrameAsync(session, timeoutMs, "手动", token);
            return await Inspect(frame, "硬触发", token, run: run);
        });
    }

    private async Task ToggleHardwareArmAsync()
    {
        if (IsHardwareArmed)
        {
            DisarmStandbyHardware();
            Status = "硬触发监听已停止";
            Log("已停止硬件触发 Line1 待命监听");
            return;
        }
        if (!UseHardwareTrigger || !CanOperate) return;

        bool pylon = UsePylon;
        var options = new CameraSessionOptions(
            CameraTriggerMode.HardwareLine1,
            TriggerActivation.RisingEdge,
            activeRecipe.ExposureUs,
            activeRecipe.TriggerTimeoutMs);
        var cts = new CancellationTokenSource();
        try
        {
            var session = await OpenCameraSessionAsync(
                options,
                pylon,
                pulse => BuildWorkpieceScene(pulse.LatchedPose, DefectIndex, pulse.TargetHole, recipe: null, pylon),
                () => ConsumeFailNextPylonFrame(pylon),
                cts.Token);
            if (closed || !UseHardwareTrigger)
            {
                session.Dispose();
                cts.Dispose();
                return;
            }
            standbyCamera = session;
            standbyCancellation = cts;
            Status = "硬件触发 Line1 已布防 · 等待外部脉冲";
            Log("已开启硬件触发 Line1 待命监听（可移动工站后发送模拟 IO 脉冲）");
            RefreshCommandState();
            _ = RunStandbyConsumerAsync(session, cts.Token);
        }
        catch (Exception error)
        {
            cts.Dispose();
            Status = "硬触发监听启动失败";
            Log(error.Message);
        }
    }

    private void DisarmStandbyHardware()
    {
        if (standbyCamera is null && standbyCancellation is null) return;
        standbyCancellation?.Cancel();
        standbyCamera?.Dispose();
        standbyCancellation?.Dispose();
        standbyCamera = null;
        standbyCancellation = null;
        RefreshCommandState();
    }

    private async Task RunStandbyConsumerAsync(ICameraSession session, CancellationToken stopping)
    {
        try
        {
            await foreach (var delivery in session.Deliveries.ReadAllAsync(stopping))
            {
                if (delivery.Error is not null)
                {
                    Image = null;
                    ClearImageOverlay?.Invoke();
                    FrameInfo = "硬件触发 Line1 · 取图失败，详见运行日志";
                    Log(delivery.Error.Message);
                    continue;
                }
                if (delivery.Frame is null) continue;
                try
                {
                    InspectionSequenceStarted?.Invoke();
                    await RunInspection("Manual", null, null, stopping,
                        run => Inspect(delivery.Frame, "硬触发", stopping, run: run));
                    Status = $"硬触发 Line1 #{delivery.Frame.TriggerSequence} 已处理 · 继续监听";
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }
                catch (Exception error)
                {
                    Status = "硬触发处理失败";
                    Log(error.Message);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    private void EmitHardwarePulse()
    {
        if (!CanEmitHardwarePulse) return;
        if (IsHardwareArmed)
        {
            if (ConsumeDropNextHardwarePulse())
            {
                Status = "已模拟丢脉冲（未发出 Line1 信号）";
                Log("硬件触发 Line1：已模拟丢脉冲，本次未发出 IO 信号");
                return;
            }
            var pulse = Motion.EmitTriggerPulse("Manual.Line1");
            Log($"硬件触发 Line1 #{pulse.Sequence} · {pulse.Origin}");
            return;
        }
        if (CaptureCommand.CanExecute(null))
            CaptureCommand.Execute(null);
    }

    private bool ConsumeFailNextPylonFrame(bool pylon)
    {
        if (!pylon || !FailNextPylonFrame) return false;
        FailNextPylonFrame = false;
        return true;
    }

    private bool ConsumeDropNextHardwarePulse()
    {
        if (!DropNextHardwarePulse) return false;
        DropNextHardwarePulse = false;
        return true;
    }

    private static GrayFrame BuildWorkpieceScene(Pose pose, int defect, int? targetHole, DetectionRecipe? recipe, bool pylon)
    {
        var scene = Vision.CaptureWorkpiece(pose, defect, targetHole);
        if (recipe is null) return scene;
        scene = scene with { PositionToleranceMm = recipe.ToleranceMm, ExposureUs = recipe.ExposureUs };
        if (!pylon && recipe.ExposureUs != DetectionRecipe.DefaultExposureUs)
        {
            double gain = recipe.ExposureUs / DetectionRecipe.DefaultExposureUs;
            for (int pixel = 0; pixel < scene.Pixels.Length; pixel++)
                scene.Pixels[pixel] = (byte)Math.Min(255, scene.Pixels[pixel] * gain);
        }
        return scene;
    }

    private Task<ICameraSession> OpenCameraSessionAsync(
        CameraSessionOptions options,
        bool pylon,
        Func<TriggerPulse, GrayFrame>? sceneFactory,
        Func<bool>? consumeFailFlag,
        CancellationToken token)
    {
        if (!pylon)
            return Task.FromResult<ICameraSession>(new SimulatedCameraSession(options, Motion.TriggerBus, sceneFactory, consumeFailFlag));
        return Task.Run(() => PylonCamera.OpenSession(options, Motion.TriggerBus, sceneFactory, consumeFailFlag, () => Motion.Position), token);
    }

    private async Task<GrayFrame> ReadTriggeredFrameAsync(ICameraSession session, int timeoutMs, string pointName, CancellationToken token)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(token);
        watchdog.CancelAfter(timeoutMs);
        try
        {
            var delivery = await session.Deliveries.ReadAsync(watchdog.Token);
            if (delivery.Error is not null)
            {
                Image = null;
                ClearImageOverlay?.Invoke();
                FrameInfo = "硬件触发 Line1 · 取图失败，详见运行日志";
                throw delivery.Error;
            }
            return delivery.Frame ?? throw new IOException($"{pointName} 硬件触发未返回有效图像。");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Image = null;
            ClearImageOverlay?.Invoke();
            FrameInfo = $"硬件触发 Line1 · {pointName} 等待超时（{timeoutMs} ms）";
            throw new TimeoutException($"{pointName} 硬件触发 Line1 等待超时（{timeoutMs} ms），未收到脉冲或图像。");
        }
    }

    private async Task<bool?> InspectRecipe(DetectionRecipe recipe, CancellationToken token, Guid? jobId, InspectionRun? run)
    {
        DisarmStandbyHardware();
        double speed = Parse(Speed, 1, 150);
        int defect = DefectIndex;
        bool pylon = UsePylon;
        InspectionSequenceStarted?.Invoke();
        return UseHardwareTrigger
            ? await RunHardwareRecipeAsync(recipe, speed, defect, pylon, token, jobId, run)
            : await RunSoftwareRecipeAsync(recipe, speed, defect, pylon, token, jobId, run);
    }

    private async Task<bool?> RunSoftwareRecipeAsync(
        DetectionRecipe recipe, double speed, int defect, bool pylon,
        CancellationToken token, Guid? jobId, InspectionRun? run)
    {
        var options = new CameraSessionOptions(CameraTriggerMode.Software, ExposureUs: recipe.ExposureUs, TimeoutMs: recipe.TriggerTimeoutMs);
        using var session = pylon
            ? await OpenCameraSessionAsync(options, pylon: true, sceneFactory: null, consumeFailFlag: null, token)
            : null;
        using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var submissions = new List<PipelineSubmission>(recipe.Points.Length);
        Exception? firstError = null;
        bool unjudged = false;

        void FailPipeline(Exception error)
        {
            if (Interlocked.CompareExchange(ref firstError, error, null) is null)
            {
                pipelineCts.Cancel();
                if (!Motion.EmergencyStopped) Motion.Stop(false);
            }
        }

        void WatchSubmission(PipelineSubmission submission)
        {
            _ = submission.InspectTask.ContinueWith(task =>
            {
                if (task.IsFaulted && task.Exception is not null)
                    FailPipeline(task.Exception.GetBaseException());
                else if (task.IsCompletedSuccessfully && task.Result is null)
                {
                    unjudged = true;
                    pipelineCts.Cancel();
                }
            }, TaskScheduler.Default);
            _ = submission.PersistTask.ContinueWith(task =>
            {
                if (task.IsFaulted && task.Exception is not null)
                    FailPipeline(task.Exception.GetBaseException());
            }, TaskScheduler.Default);
        }

        try
        {
            for (int i = 0; i < recipe.Points.Length; i++)
            {
                pipelineCts.Token.ThrowIfCancellationRequested();
                Status = $"{recipe.Name} {i + 1}/{recipe.Points.Length} · 定位采图";
                var point = recipe.Points[i];
                await Motion.MoveAsync(point.Position, speed, pipelineCts.Token);
                pipelineCts.Token.ThrowIfCancellationRequested();
                if (recipe.SettleMs > 0)
                    await Task.Delay(recipe.SettleMs, pipelineCts.Token);
                pipelineCts.Token.ThrowIfCancellationRequested();

                var scene = BuildWorkpieceScene(Motion.Position, defect, point.TargetHole, recipe, pylon);
                GrayFrame frame;
                if (session is not null)
                {
                    bool failFrame = ConsumeFailNextPylonFrame(pylon: true);
                    Image = null;
                    FrameInfo = "Basler pylon 虚拟相机 · 等待取图";
                    ClearImageOverlay?.Invoke();
                    try
                    {
                        await session.TriggerSoftwareAsync(scene, failFrame, pipelineCts.Token);
                        var delivery = await session.Deliveries.ReadAsync(pipelineCts.Token);
                        if (delivery.Error is not null) throw delivery.Error;
                        frame = delivery.Frame ?? throw new IOException("pylon 未返回有效图像。");
                    }
                    catch
                    {
                        FrameInfo = pipelineCts.Token.IsCancellationRequested ? "Basler pylon 虚拟相机 · 取图已取消" : "Basler pylon 虚拟相机 · 取图失败，详见运行日志";
                        throw;
                    }
                }
                else
                {
                    frame = scene;
                }

                // Enqueue into the async vision -> persistence pipeline and immediately move to the next point.
                var submission = await pipeline.EnqueueAsync(
                    frame, $"P{i + 1}", recipe, jobId, run, i + 1, ApplyInspectedOutcome, pipelineCts.Token);
                submissions.Add(submission);
                WatchSubmission(submission);
            }
        }
        catch (OperationCanceledException) when (pipelineCts.IsCancellationRequested && !token.IsCancellationRequested) { }
        catch (Exception error) when (!token.IsCancellationRequested) { FailPipeline(error); }

        return await CompleteBatchSubmissionsAsync(submissions, () => unjudged, () => firstError, token);
    }

    private async Task<bool?> RunHardwareRecipeAsync(
        DetectionRecipe recipe, double speed, int defect, bool pylon,
        CancellationToken token, Guid? jobId, InspectionRun? run)
    {
        var options = new CameraSessionOptions(
            CameraTriggerMode.HardwareLine1,
            TriggerActivation.RisingEdge,
            recipe.ExposureUs,
            recipe.TriggerTimeoutMs);

        using var session = await OpenCameraSessionAsync(
            options,
            pylon,
            pulse => BuildWorkpieceScene(pulse.LatchedPose, defect, pulse.TargetHole, recipe, pylon),
            () => ConsumeFailNextPylonFrame(pylon),
            token);

        using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var expectedPoints = Channel.CreateUnbounded<(int Index, DateTime ExpectedAt)>();
        var submissions = new List<PipelineSubmission>(recipe.Points.Length);
        Exception? firstError = null;
        bool unjudged = false;

        void FailPipeline(Exception error)
        {
            if (Interlocked.CompareExchange(ref firstError, error, null) is null)
            {
                pipelineCts.Cancel();
                if (!Motion.EmergencyStopped) Motion.Stop(false);
            }
        }

        void WatchSubmission(PipelineSubmission submission)
        {
            _ = submission.InspectTask.ContinueWith(task =>
            {
                if (task.IsFaulted && task.Exception is not null)
                    FailPipeline(task.Exception.GetBaseException());
                else if (task.IsCompletedSuccessfully && task.Result is null)
                {
                    unjudged = true;
                    pipelineCts.Cancel();
                }
            }, TaskScheduler.Default);
            _ = submission.PersistTask.ContinueWith(task =>
            {
                if (task.IsFaulted && task.Exception is not null)
                    FailPipeline(task.Exception.GetBaseException());
            }, TaskScheduler.Default);
        }

        async Task RunMotionAsync()
        {
            try
            {
                for (int i = 0; i < recipe.Points.Length; i++)
                {
                    pipelineCts.Token.ThrowIfCancellationRequested();
                    Status = $"{recipe.Name} {i + 1}/{recipe.Points.Length} · 定位并输出硬触发";
                    var point = recipe.Points[i];
                    await Motion.MoveAsync(point.Position, speed, pipelineCts.Token);
                    pipelineCts.Token.ThrowIfCancellationRequested();
                    if (recipe.SettleMs > 0)
                        await Task.Delay(recipe.SettleMs, pipelineCts.Token);
                    pipelineCts.Token.ThrowIfCancellationRequested();

                    await expectedPoints.Writer.WriteAsync((i, DateTime.Now), pipelineCts.Token);
                    if (ConsumeDropNextHardwarePulse())
                    {
                        Log($"P{i + 1} 硬件触发 Line1：已模拟丢脉冲，等待超时看门狗");
                    }
                    else
                    {
                        var pulse = Motion.EmitTriggerPulse("Motion.Line1", i, point.TargetHole);
                        Log($"P{i + 1} 硬件触发 Line1 #{pulse.Sequence} · 运动已继续");
                    }
                }
            }
            catch (OperationCanceledException) when (pipelineCts.IsCancellationRequested) { }
            catch (Exception error) { FailPipeline(error); }
            finally { expectedPoints.Writer.TryComplete(); }
        }

        async Task RunReceiverAsync()
        {
            try
            {
                await foreach (var (index, expectedAt) in expectedPoints.Reader.ReadAllAsync(pipelineCts.Token))
                {
                    int remainingMs = Math.Max(50, recipe.TriggerTimeoutMs - (int)(DateTime.Now - expectedAt).TotalMilliseconds);
                    var frame = await ReadTriggeredFrameAsync(session, remainingMs, $"P{index + 1}", pipelineCts.Token);
                    var submission = await pipeline.EnqueueAsync(
                        frame, $"P{index + 1}", recipe, jobId, run, index + 1, ApplyInspectedOutcome, pipelineCts.Token);
                    submissions.Add(submission);
                    WatchSubmission(submission);
                }
            }
            catch (OperationCanceledException) when (pipelineCts.IsCancellationRequested) { }
            catch (Exception error) { FailPipeline(error); }
        }

        await Task.WhenAll(RunMotionAsync(), RunReceiverAsync());
        return await CompleteBatchSubmissionsAsync(submissions, () => unjudged, () => firstError, token);
    }

    private async Task<bool?> CompleteBatchSubmissionsAsync(
        List<PipelineSubmission> submissions,
        Func<bool> isUnjudged,
        Func<Exception?> getFirstError,
        CancellationToken token)
    {
        bool passed = true;
        bool unjudged = isUnjudged();
        Exception? firstError = getFirstError();

        foreach (var submission in submissions)
        {
            try
            {
                bool? verdict = await submission.InspectTask;
                if (verdict is null) unjudged = true;
                else passed &= verdict.Value;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || firstError is not null || isUnjudged()) { }
            catch (Exception error) { firstError ??= error; }

            try
            {
                await submission.PersistTask;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || firstError is not null || isUnjudged()) { }
            catch (Exception error) { firstError ??= error; }
        }

        token.ThrowIfCancellationRequested();
        firstError ??= getFirstError();
        if (firstError is not null) ExceptionDispatchInfo.Capture(firstError).Throw();
        return unjudged || isUnjudged() ? null : passed;
    }

    private void EditRecipe(DetectionRecipe recipe)
    {
        RecipeName = recipe.Name;
        SettleMs = recipe.SettleMs.ToString(CultureInfo.CurrentCulture);
        ExposureUs = recipe.ExposureUs.ToString(CultureInfo.CurrentCulture);
        ToleranceMm = recipe.ToleranceMm.ToString(CultureInfo.CurrentCulture);
        RecipeTriggerModeIndex = (int)recipe.TriggerMode;
        TriggerTimeoutMs = recipe.TriggerTimeoutMs.ToString(CultureInfo.CurrentCulture);
        RecipePoints.Clear();
        foreach (var point in recipe.Points) RecipePoints.Add(point);
        Notify(nameof(RecipeName));
        Notify(nameof(SettleMs));
        Notify(nameof(ExposureUs));
        Notify(nameof(ToleranceMm));
        Notify(nameof(RecipeTriggerModeIndex));
        Notify(nameof(TriggerTimeoutMs));
    }

    private void SaveRecipe()
    {
        try
        {
            if (!int.TryParse(SettleMs, out int delay)) throw new ArgumentException("到位等待需为整数毫秒。");
            if (!int.TryParse(TriggerTimeoutMs, out int triggerTimeout)) throw new ArgumentException("触发超时需为整数毫秒。");
            var triggerMode = RecipeTriggerModeIndex == 1 ? CameraTriggerMode.HardwareLine1 : CameraTriggerMode.Software;
            var recipe = new DetectionRecipe(RecipeName.Trim(), RecipePoints.ToArray(), delay,
                Parse(ExposureUs, 100, 50000), Parse(ToleranceMm, 0.1, 10), triggerMode, triggerTimeout);
            recipe.Save(recipePath);
            ActivateRecipe(recipe);
        }
        catch (Exception error) { Status = "配方保存失败"; Log(error.Message); }
    }

    private void OpenRecipe()
    {
        var dialog = new OpenFileDialog { Filter = "检测配方|*.json", Title = "导入检测配方" };
        if (dialog.ShowDialog() != true || !CanOperate) return;
        try
        {
            var recipe = DetectionRecipe.Load(dialog.FileName);
            recipe.Save(recipePath);
            ActivateRecipe(recipe);
        }
        catch (Exception error) { Status = "配方导入失败"; Log(error.Message); }
    }

    private void ExportRecipe()
    {
        var dialog = new SaveFileDialog { Filter = "检测配方|*.json", Title = "另存已启用配方", FileName = "inspection-recipe.json" };
        if (dialog.ShowDialog() != true) return;
        try { activeRecipe.Save(dialog.FileName); Log("配方副本已保存 · " + dialog.FileName); }
        catch (Exception error) { Status = "配方副本保存失败"; Log(error.Message); }
    }

    private void ActivateRecipe(DetectionRecipe recipe)
    {
        activeRecipe = recipe;
        UseHardwareTrigger = recipe.TriggerMode == CameraTriggerMode.HardwareLine1;
        EditRecipe(recipe);
        Notify(nameof(ActiveRecipeName));
        Status = $"配方已启用 · {recipe.Name}";
        Log(Status);
    }

    private async Task<GrayFrame> Acquire(GrayFrame scene, bool pylon, CancellationToken token)
    {
        if (!pylon) return scene;

        bool failFrame = FailNextPylonFrame;
        FailNextPylonFrame = false;
        Image = null;
        FrameInfo = "Basler pylon 虚拟相机 · 等待取图";
        ClearImageOverlay?.Invoke();
        try
        {
            return await PylonCamera.CaptureAsync(scene, failFrame, token);
        }
        catch
        {
            FrameInfo = token.IsCancellationRequested ? "Basler pylon 虚拟相机 · 取图已取消" : "Basler pylon 虚拟相机 · 取图失败，详见运行日志";
            throw;
        }
    }

    private async Task<bool?> Inspect(GrayFrame frame, string point, CancellationToken token,
        DetectionRecipe? recipe = null, Guid? jobId = null, InspectionRun? run = null, int pointIndex = 1)
    {
        var submission = await pipeline.EnqueueAsync(frame, point, recipe, jobId, run, pointIndex, ApplyInspectedOutcome, token);
        bool? passed = await submission.InspectTask;
        await submission.PersistTask;
        return passed;
    }

    private void ApplyInspectedOutcome(InspectedOutcome outcome)
    {
        ShowFrame(outcome.Frame, outcome.FrozenBitmap);
        if (outcome.Unjudged)
        {
            FrameInfo += " · 视野内无完整目标孔";
            ClearImageOverlay?.Invoke();
            Log($"{outcome.PointName} · 视野内无完整目标孔，未判定");
            return;
        }
        Results.Insert(0, outcome.Row);
        Inspected?.Invoke(outcome.Frame, outcome.Result!);
        Log($"{outcome.PointName} {outcome.Row.Result}  {outcome.Result!.Detail} ({outcome.InspectMs:F1}ms)");
    }

    private Task RunOnUiAsync(Action action)
    {
        if (closed) return Task.CompletedTask;
        if (uiContext is null || SynchronizationContext.Current == uiContext)
        {
            action();
            return Task.CompletedTask;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        uiContext.Post(_ =>
        {
            if (closed) { completion.TrySetResult(); return; }
            try { action(); completion.TrySetResult(); }
            catch (Exception error) { completion.TrySetException(error); }
        }, null);
        return completion.Task;
    }

    private void ShowFrame(GrayFrame frame, BitmapSource? prebuiltBitmap = null)
    {
        Image = prebuiltBitmap ?? Vision.Bitmap(frame);
        string scale = frame.ExpectedHoles is null ? "" : $" · {frame.Scale:F2} px/mm";
        string trigger = frame.TriggerSequence is long seq
            ? $" · {frame.TriggerKind} #{seq}{(frame.TriggerLatencyMs is double ms ? $" ({ms:F1}ms)" : "")}"
            : $" · {frame.TriggerKind}";
        FrameInfo = $"{frame.Source} · {frame.Width} × {frame.Height}{scale}{trigger} · {frame.CapturedAt:HH:mm:ss.fff}";
    }

    private void LoadImage()
    {
        var dialog = new OpenFileDialog { Filter = "图像|*.png;*.bmp;*.jpg;*.jpeg;*.tif;*.tiff", Title = "导入标准四孔板图像" };
        if (dialog.ShowDialog() == true)
            Run(async token => await RunInspection("Import", null, null, token, async run =>
            {
                var pose = Motion.Position;
                var frame = await Task.Run(() => Vision.Load(dialog.FileName, pose), token);
                return await Inspect(frame, "导入", token, run: run);
            }));
    }

    private void Export()
    {
        var dialog = new SaveFileDialog { Filter = "CSV|*.csv", FileName = "inspection-results.csv" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            string Escape(string s) => "\""+s.Replace("\"","\"\"")+"\"";
            var rows = Results.Select(r => string.Join(",",new[]{r.Time,r.Point,r.Result,r.Detail,r.X.ToString("F3",CultureInfo.InvariantCulture),r.Y.ToString("F3",CultureInfo.InvariantCulture),r.Z.ToString("F3",CultureInfo.InvariantCulture)}.Select(Escape)));
            File.WriteAllLines(dialog.FileName,new[]{"Time,Point,Result,Detail,X_mm,Y_mm,Z_mm"}.Concat(rows),new System.Text.UTF8Encoding(true));
            Log("已导出 " + dialog.FileName);
        }
        catch (Exception error) { Log("导出失败 · " + error.Message); }
    }

    private Pose ParseTarget() => new(Parse(TargetX,0,200),Parse(TargetY,0,150),Parse(TargetZ,0,50));
    private static double Parse(string text, double min, double max)
    {
        if (!double.TryParse(text,NumberStyles.Float,CultureInfo.CurrentCulture,out double value) || !double.IsFinite(value) || value < min || value > max)
            throw new ArgumentException($"请输入 {min} 至 {max} 范围内的数值。");
        return value;
    }
    private void Log(string text) { Messages.Insert(0,$"{DateTime.Now:HH:mm:ss}  {text}"); if (Messages.Count > 150) Messages.RemoveAt(Messages.Count-1); }
    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this,new(name));
}
