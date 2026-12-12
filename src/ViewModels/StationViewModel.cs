using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace MotionVision;

public enum WorkpieceStage
{
    Empty = 0,
    Loaded = 1,
    Inspecting = 2,
    SortedOk = 3,
    SortedNg = 4
}

public record InspectionRow(
    string Time,
    string Point,
    string Result,
    string Detail,
    double X,
    double Y,
    double Z,
    string LotNumber = "",
    string Barcode = "",
    string RecipeName = "",
    string TriggerKind = "",
    string? ImagePath = null,
    string? JsonPath = null,
    GrayFrame? CapturedFrame = null,
    Inspection? CapturedInspection = null);

public class StationViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<GrayFrame, Inspection>? Inspected;
    public event Action<GrayFrame, Inspection>? ReplayInspected;
    public event Action? InspectionSequenceStarted;
    public event Action? ClearImageOverlay;
    public event Action? WorkpieceLoading;
    public event Action<bool?>? WorkpieceUnloading;
    public event Action? LotReset;
    public event Action<bool, PcbSample?>? WorkpieceVisualChanged;
    public SimulatedMotion Motion { get; } = new();
    public ObservableCollection<InspectionRow> Results { get; } = [];
    public ICollectionView ResultsView { get; }
    public ObservableCollection<string> Messages { get; } = [];
    public string TargetX { get; set; } = "100";
    public string TargetY { get; set; } = "75";
    public string TargetZ { get; set; } = "25";
    public string Speed { get; set; } = "80";
    public string JogStep { get; set; } = "5";
    private int lotSequence = 1;
    private int workpieceSequence = 1;
    private string lotNumber = $"LOT-{DateTime.Now:yyyyMMdd}-01";
    private string workpieceBarcode = "WP-0001";
    private string lastAutoBarcode = "WP-0001";
    private WorkpieceStage workpieceStage = WorkpieceStage.Loaded;
    private int lotTotalCount;
    private int lotOkCount;
    private int lotNgCount;
    private CancellationTokenSource? autoProductionCts;
    private string traceFilterText = "";
    private bool onlyShowNg;
    private bool isQueryingHistory;
    private InspectionRow? selectedResult;

    public string LotNumber
    {
        get => lotNumber;
        set { lotNumber = value; Notify(); Notify(nameof(LotSummaryText)); }
    }
    public string WorkpieceBarcode
    {
        get => workpieceBarcode;
        set { workpieceBarcode = value; Notify(); Notify(nameof(WorkpieceStageText)); }
    }
    public WorkpieceStage WorkpieceStage
    {
        get => workpieceStage;
        private set
        {
            if (workpieceStage == value) return;
            workpieceStage = value;
            Notify();
            Notify(nameof(WorkpieceStageText));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public string WorkpieceStageText => WorkpieceStage switch
    {
        WorkpieceStage.Empty => "工位：空载（请上料）",
        WorkpieceStage.Loaded => $"工位：已上料 · {ActiveBarcodeDisplay}",
        WorkpieceStage.Inspecting => $"工位：检测中 · {ActiveBarcodeDisplay}",
        WorkpieceStage.SortedOk => $"工位：OK 待下料 · {ActiveBarcodeDisplay}",
        WorkpieceStage.SortedNg => $"工位：NG 待下料 · {ActiveBarcodeDisplay}",
        _ => "工位：就绪"
    };
    private string ActiveBarcodeDisplay => string.IsNullOrWhiteSpace(WorkpieceBarcode) ? "未赋码" : WorkpieceBarcode.Trim();
    public int LotTotalCount => lotTotalCount;
    public int LotOkCount => lotOkCount;
    public int LotNgCount => lotNgCount;
    public string LotSummaryText => lotTotalCount == 0
        ? $"{LotNumber} · 0件 · 良率 —"
        : $"{LotNumber} · {lotTotalCount}件 · OK {lotOkCount} / NG {lotNgCount} · 良率 {(double)lotOkCount * 100 / lotTotalCount:F1}%";
    public bool IsAutoProducing => autoProductionCts is not null;
    public string AutoProductionButton => IsAutoProducing ? "停止自动生产" : "自动连续生产";
    public string TraceFilterText
    {
        get => traceFilterText;
        set { traceFilterText = value; Notify(); ResultsView.Refresh(); }
    }
    public bool OnlyShowNg
    {
        get => onlyShowNg;
        set { onlyShowNg = value; Notify(); ResultsView.Refresh(); }
    }
    public InspectionRow? SelectedResult
    {
        get => selectedResult;
        set
        {
            selectedResult = value;
            Notify();
            if (value is not null && !busy) ReplaySelectedResult(value);
        }
    }
    public string SqlStorageStatus => sqlRepository is null ? "保存位置：本地文件" : "保存位置：SQL Server 和本地文件";
    public string HistoryQueryButtonText => sqlRepository is null ? "加载历史" : "查库刷新";
    public bool IsQueryingHistory
    {
        get => isQueryingHistory;
        private set
        {
            if (isQueryingHistory == value) return;
            isQueryingHistory = value;
            Notify();
            CommandManager.InvalidateRequerySuggested();
        }
    }
    private int defectIndex;
    private int randomWorkpieceDefect;
    private int randomWorkpieceHole = 2;
    private InspectionEngineKind engineKind;
    private int pcbSampleIndex;
    private PcbSample? activePcbSample;
    private static readonly string[] PcbSampleOptionLabels =
    [
        "随机 PCB 产线（正常 + 6 类缺陷）",
        "正常 PCB（无缺陷模板）",
        "PCB · 缺孔（Missing Hole）",
        "PCB · 鼠咬（Mouse Bite）",
        "PCB · 开路（Open Circuit）",
        "PCB · 短路（Short）",
        "PCB · 毛刺（Spur）",
        "PCB · 余铜（Spurious Copper）"
    ];

    public IReadOnlyList<string> PcbSampleOptions => PcbSampleOptionLabels;
    public InspectionEngineKind EngineKind
    {
        get => engineKind;
        set
        {
            if (engineKind == value) return;
            engineKind = value;
            if (IsPcbMode && activePcbSample is null)
                activePcbSample = ResolveSelectedPcbSample();
            Notify();
            Notify(nameof(EngineModeIndex));
            Notify(nameof(IsPcbMode));
            Notify(nameof(IsFourHoleMode));
            Notify(nameof(EngineStatusText));
            Notify(nameof(VisionTitle));
            WorkpieceVisualChanged?.Invoke(IsPcbMode, activePcbSample);
            ClearImageOverlay?.Invoke();
            ShowFrame(BuildPreviewScene(Motion.Position));
            Status = $"已切换检测引擎 · {InspectionEngineRegistry.DisplayName(engineKind)}";
            Log(Status);
        }
    }
    public int EngineModeIndex
    {
        get => engineKind switch
        {
            InspectionEngineKind.PcbOpenCvTemplateDiff => 0,
            InspectionEngineKind.PcbOnnxYolo => 1,
            _ => 2
        };
        set
        {
            EngineKind = value switch
            {
                0 => InspectionEngineKind.PcbOpenCvTemplateDiff,
                1 => InspectionEngineKind.PcbOnnxYolo,
                _ => InspectionEngineKind.FourHoleOpenCv
            };
        }
    }
    public bool IsPcbMode => engineKind != InspectionEngineKind.FourHoleOpenCv;
    public bool IsFourHoleMode => engineKind == InspectionEngineKind.FourHoleOpenCv;
    public string EngineStatusText => $"引擎：{InspectionEngineRegistry.DisplayName(engineKind)}";
    public string OnnxModelName => InspectionEngineRegistry.OnnxEngine.ModelDisplayName;
    public int PcbSampleIndex
    {
        get => pcbSampleIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, PcbSampleOptionLabels.Length - 1);
            if (pcbSampleIndex == clamped) return;
            pcbSampleIndex = clamped;
            activePcbSample = ResolveSelectedPcbSample();
            Notify();
            if (IsPcbMode)
            {
                WorkpieceVisualChanged?.Invoke(true, activePcbSample);
                ClearImageOverlay?.Invoke();
                ShowFrame(BuildPreviewScene(Motion.Position));
            }
        }
    }
    public int DefectIndex
    {
        get => defectIndex;
        set
        {
            if (defectIndex == value) return;
            defectIndex = value;
            if (value == 3) RollWorkpieceDefect();
            Notify();
        }
    }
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
    public string PlcNextStepHint => plcSimulator is null
        ? "点「连接模拟 PLC」建立 Modbus TCP 长连接"
        : plc.PendingDoneJob.HasValue
            ? "本批已完成：点「ACK 确认」释放工位即可 START 下一批（无需断线）"
            : plc.State.StartsWith("BUSY ", StringComparison.Ordinal)
                ? "批次执行中，等待完成..."
                : "工位空闲：可点「START 新批次」或开启「自动连续生产」";
    public string PlcReply { get => plcReply; private set { plcReply = value; Notify(); } }
    public string PlcConnectionButton => plcSimulator is null ? "连接模拟 PLC" : "模拟断线";
    public bool CanSendPlc => plcSimulator is not null && !plcExchangeInProgress;
    public bool CanAckPlc => CanSendPlc && (pendingPlcAck.HasValue || plc.PendingDoneJob.HasValue);
    public string Status { get => status; private set { status = value; Notify(); } }
    public BitmapSource? Image { get => image; private set { image = value; Notify(); } }
    public string FrameInfo { get => frameInfo; private set { frameInfo = value; Notify(); } }
    public string VisionTitle => engineKind switch
    {
        InspectionEngineKind.PcbOpenCvTemplateDiff => "PCB AOI / OpenCV 差分",
        InspectionEngineKind.PcbOnnxYolo => "PCB AOI / ONNX YOLO",
        _ => $"视觉检测 / {Vision.BackendName}"
    };
    public bool CanOperate => !busy && !Motion.EmergencyStopped;
    public string Coordinates => $"X  {Motion.Position.X,7:F2}     Y  {Motion.Position.Y,7:F2}     Z  {Motion.Position.Z,6:F2}  mm";
    public ICommand LoadOnnxModelCommand { get; }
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
    public ICommand NewLotCommand { get; }
    public ICommand LoadWorkpieceCommand { get; }
    public ICommand UnloadWorkpieceCommand { get; }
    public ICommand ToggleAutoProductionCommand { get; }
    public ICommand QueryHistoryCommand { get; }
    public ICommand ClearTraceFilterCommand { get; }
    public ICommand OpenCaptureDirectoryCommand { get; }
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
        : this(captureDirectory, recipePath, sqlConnectionString: null, defaultPcbMode: false)
    {
    }

    internal StationViewModel(string? captureDirectory, string? recipePath, string? sqlConnectionString, bool defaultPcbMode = false)
    {
        engineKind = defaultPcbMode && PcbDataset.IsAvailable
            ? InspectionEngineKind.PcbOpenCvTemplateDiff
            : InspectionEngineKind.FourHoleOpenCv;
        pcbSampleIndex = 0;
        activePcbSample = ResolveSelectedPcbSample();
        if (!string.IsNullOrWhiteSpace(sqlConnectionString)) sqlRepository = new SqlInspectionRepository(sqlConnectionString);
        this.captureDirectory = captureDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"piece-inspection","MotionVision","captures");
        this.recipePath = recipePath ?? Path.Combine(captureDirectory ?? Path.GetDirectoryName(this.captureDirectory)!, "recipe.json");
        ResultsView = CollectionViewSource.GetDefaultView(Results);
        ResultsView.Filter = FilterResultRow;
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
            Notify(nameof(PlcNextStepHint));
            Notify(nameof(CanAckPlc));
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
        PlcAckCommand = new ActionCommand(async () => await AckPlcAsync(), () => CanAckPlc);
        NewLotCommand = new ActionCommand(StartNewLot, () => CanOperate && !IsAutoProducing);
        LoadWorkpieceCommand = new ActionCommand(() => LoadNextWorkpiece(autoIncrement: true), () => CanOperate && !IsAutoProducing);
        UnloadWorkpieceCommand = new ActionCommand(UnloadCurrentWorkpiece, () => CanOperate && !IsAutoProducing && WorkpieceStage != WorkpieceStage.Empty);
        ToggleAutoProductionCommand = new ActionCommand(async () => await ToggleAutoProductionAsync(), () => IsAutoProducing || CanOperate);
        QueryHistoryCommand = new ActionCommand(async () => await QueryHistoryAsync(), () => !IsQueryingHistory && !busy);
        ClearTraceFilterCommand = new ActionCommand(() => { TraceFilterText = ""; OnlyShowNg = false; });
        OpenCaptureDirectoryCommand = new ActionCommand(OpenCaptureDirectory);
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
        LoadOnnxModelCommand = new ActionCommand(LoadCustomOnnxModel, () => CanOperate);
        StopCommand = new ActionCommand(() => Stop(false));
        EmergencyCommand = new ActionCommand(() => Stop(true));
        ResetCommand = new ActionCommand(() => { Motion.ResetEmergency(); Status = "急停已复位"; RefreshCommandState(); }, () => !busy && Motion.EmergencyStopped);
        ExportCommand = new ActionCommand(Export, () => !busy && Results.Count > 0);
        JogCommands = Enumerable.Range(0,6).Select(index => (ICommand)new ActionCommand(() => Run(token => Jog(index,token)), () => CanOperate)).ToArray();
        Motion.PositionChanged += _ => Notify(nameof(Coordinates));
        ShowFrame(BuildPreviewScene(Motion.Position));
        if (sqlRepository is not null) _ = LoadHistoryAsync(keyword: null, onlyNg: false, replaceExisting: false, limit: 100);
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
        Notify(nameof(CanAckPlc));
        Notify(nameof(PlcNextStepHint));
        Notify(nameof(CanSelectPlcProtocol));
        Notify(nameof(CanSimulatePlcTimeout));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task<string?> AckPlcAsync()
    {
        if (!CanAckPlc) return null;
        if (!pendingPlcAck.HasValue)
        {
            var statusReply = await ExchangePlc("STATUS");
            if (statusReply is null || !pendingPlcAck.HasValue) return statusReply;
        }
        return await ExchangePlc($"ACK {pendingPlcAck:D}");
    }

    private void StartNewLot()
    {
        lotSequence++;
        lotTotalCount = 0;
        lotOkCount = 0;
        lotNgCount = 0;
        workpieceSequence = 0;
        LotNumber = $"LOT-{DateTime.Now:yyyyMMdd}-{lotSequence:D2}";
        Notify(nameof(LotTotalCount));
        Notify(nameof(LotOkCount));
        Notify(nameof(LotNgCount));
        Notify(nameof(LotSummaryText));
        LotReset?.Invoke();
        LoadNextWorkpiece(autoIncrement: true);
        Log($"已开启新生产批次 · {LotNumber}");
    }

    private void LoadNextWorkpiece(bool autoIncrement)
    {
        if (autoIncrement)
        {
            bool shouldAdvance = string.IsNullOrWhiteSpace(WorkpieceBarcode) ||
                                 string.Equals(WorkpieceBarcode.Trim(), lastAutoBarcode, StringComparison.OrdinalIgnoreCase) ||
                                 WorkpieceStage is WorkpieceStage.SortedOk or WorkpieceStage.SortedNg or WorkpieceStage.Empty;
            if (shouldAdvance)
            {
                workpieceSequence++;
                lastAutoBarcode = $"WP-{workpieceSequence:D4}";
                WorkpieceBarcode = lastAutoBarcode;
            }
        }
        else if (string.IsNullOrWhiteSpace(WorkpieceBarcode))
        {
            workpieceSequence = Math.Max(1, workpieceSequence);
            lastAutoBarcode = $"WP-{workpieceSequence:D4}";
            WorkpieceBarcode = lastAutoBarcode;
        }
        InspectionSequenceStarted?.Invoke();
        ClearImageOverlay?.Invoke();
        if (IsPcbMode)
        {
            activePcbSample = ResolveSelectedPcbSample();
            WorkpieceVisualChanged?.Invoke(true, activePcbSample);
        }
        else if (DefectIndex == 3)
        {
            RollWorkpieceDefect();
        }
        WorkpieceStage = WorkpieceStage.Loaded;
        WorkpieceLoading?.Invoke();
        ShowFrame(BuildPreviewScene(Motion.Position));
        Status = $"已上料 · {ActiveBarcodeDisplay}";
        Log(IsPcbMode && activePcbSample is not null
            ? $"上料完成 · {LotNumber} · {ActiveBarcodeDisplay} · {activePcbSample.DisplayName}"
            : $"上料完成 · {LotNumber} · {ActiveBarcodeDisplay}");
    }

    private PcbSample? ResolveSelectedPcbSample()
    {
        if (!PcbDataset.IsAvailable) return null;
        if (pcbSampleIndex == 0)
        {
            // Random production line mix: ~35% normal board, ~65% one of the 6 defect categories
            if (Random.Shared.NextDouble() < 0.35 || PcbDataset.Samples.Count == 1)
                return PcbDataset.Samples[0];
            return PcbDataset.Samples[Random.Shared.Next(1, PcbDataset.Samples.Count)];
        }
        int idx = Math.Clamp(pcbSampleIndex - 1, 0, PcbDataset.Samples.Count - 1);
        return PcbDataset.Samples[idx];
    }

    private GrayFrame BuildPreviewScene(Pose pose)
    {
        if (IsPcbMode)
        {
            var sample = activePcbSample ?? ResolveSelectedPcbSample();
            if (sample is not null)
                return PcbDataset.CapturePcbRoi(sample, pose, engineKind);
        }
        return Vision.CaptureWorkpiece(pose, 0);
    }

    private void LoadCustomOnnxModel()
    {
        var dialog = new OpenFileDialog { Filter = "ONNX 模型|*.onnx", Title = "选择 PCB 缺陷检测 ONNX 模型" };
        if (dialog.ShowDialog() != true || !CanOperate) return;
        try
        {
            InspectionEngineRegistry.OnnxEngine.LoadModel(dialog.FileName);
            Notify(nameof(OnnxModelName));
            Notify(nameof(EngineStatusText));
            Notify(nameof(VisionTitle));
            EngineKind = InspectionEngineKind.PcbOnnxYolo;
            Log($"已加载自定义 ONNX 模型 · {dialog.FileName}");
        }
        catch (Exception error)
        {
            Status = "ONNX 模型加载失败";
            Log("ONNX 模型加载失败 · " + error.Message);
        }
    }

    private void RollWorkpieceDefect()
    {
        double roll = Random.Shared.NextDouble();
        randomWorkpieceDefect = roll < 0.50 ? 0 : roll < 0.75 ? 1 : 2;
        randomWorkpieceHole = Random.Shared.Next(0, Vision.RecipePoints.Count);
    }

    private (int Defect, int DefectHole) ResolveCurrentDefect() =>
        DefectIndex == 3 ? (randomWorkpieceDefect, randomWorkpieceHole) : (DefectIndex, 2);

    private void UnloadCurrentWorkpiece()
    {
        bool? sortPassed = WorkpieceStage switch
        {
            WorkpieceStage.SortedOk => true,
            WorkpieceStage.SortedNg => false,
            _ => null
        };
        string bin = sortPassed switch
        {
            true => "OK 料盒",
            false => "NG 料盒",
            null => "人工退料"
        };
        string code = ActiveBarcodeDisplay;
        ClearImageOverlay?.Invoke();
        WorkpieceStage = WorkpieceStage.Empty;
        WorkpieceUnloading?.Invoke(sortPassed);
        Status = $"已下料 · {code} → {bin}";
        Log($"分选下料 · {LotNumber} · {code} → {bin}");
    }

    private void RecordWorkpieceVerdict(bool passed)
    {
        lotTotalCount++;
        if (passed) lotOkCount++;
        else lotNgCount++;
        WorkpieceStage = passed ? WorkpieceStage.SortedOk : WorkpieceStage.SortedNg;
        Notify(nameof(LotTotalCount));
        Notify(nameof(LotOkCount));
        Notify(nameof(LotNgCount));
        Notify(nameof(LotSummaryText));
    }

    private async Task ToggleAutoProductionAsync()
    {
        if (IsAutoProducing)
        {
            StopAutoProduction();
            Status = "自动连续生产已停止";
            return;
        }
        if (!CanOperate) return;

        var cts = new CancellationTokenSource();
        autoProductionCts = cts;
        RefreshCommandState();
        Log($"开始自动连续生产 · 批次 {LotNumber}");
        try
        {
            while (!cts.IsCancellationRequested && !Motion.EmergencyStopped)
            {
                if (WorkpieceStage != WorkpieceStage.Loaded)
                {
                    LoadNextWorkpiece(autoIncrement: true);
                    await Task.Delay(380, cts.Token);
                }

                if (plcSimulator is not null)
                {
                    if (plc.PendingDoneJob.HasValue || pendingPlcAck.HasValue)
                    {
                        var cleared = await AckPlcAsync();
                        if (cleared != "IDLE")
                        {
                            Log($"自动生产暂停：无法确认上一批次（{cleared ?? "通信失败"}）");
                            break;
                        }
                    }

                    var id = Guid.NewGuid();
                    var reply = await ExchangePlc($"START {id:D}");
                    if (reply is null || (!reply.StartsWith("BUSY ") && !reply.StartsWith("DONE ")))
                    {
                        Log($"自动生产暂停：PLC 拒绝启动（{reply ?? "通信超时"}）");
                        break;
                    }
                    lastPlcStart = id;
                    CommandManager.InvalidateRequerySuggested();

                    while (!cts.IsCancellationRequested && plcSimulator is not null && plc.PendingDoneJob != id)
                        await Task.Delay(50, cts.Token);
                    if (cts.IsCancellationRequested || plcSimulator is null) break;

                    var outcome = plc.PendingOutcome;
                    var ackReply = await AckPlcAsync();
                    if (ackReply != "IDLE")
                    {
                        Log($"自动生产暂停：PLC ACK 异常（{ackReply ?? "通信失败"}）");
                        break;
                    }
                    if (outcome is not ("OK" or "NG"))
                    {
                        Log($"自动生产暂停：批次结果异常（{outcome}）");
                        break;
                    }
                }
                else
                {
                    string runStatus = await RunOperation(async token => { await Recipe(token); });
                    if (runStatus != "COMPLETE") break;
                }

                if (cts.IsCancellationRequested) break;
                UnloadCurrentWorkpiece();
                Status = $"自动换料中 · {LotSummaryText}";
                await Task.Delay(520, cts.Token);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(autoProductionCts, cts))
            {
                autoProductionCts = null;
                cts.Dispose();
                RefreshCommandState();
                Log($"自动连续生产结束 · {LotSummaryText}");
            }
        }
    }

    private void StopAutoProduction()
    {
        if (autoProductionCts is null) return;
        autoProductionCts.Cancel();
        RefreshCommandState();
    }

    public void Close()
    {
        if (closed) return;
        closed = true;
        StopAutoProduction();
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
        StopAutoProduction();
        if (emergency) DisarmStandbyHardware();
        Motion.Stop(emergency);
        operation?.Cancel();
        if (WorkpieceStage == WorkpieceStage.Inspecting) WorkpieceStage = WorkpieceStage.Loaded;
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
        Notify(nameof(IsAutoProducing));
        Notify(nameof(AutoProductionButton));
        Notify(nameof(WorkpieceStageText));
        Notify(nameof(CanAckPlc));
        Notify(nameof(PlcNextStepHint));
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
        if (WorkpieceStage != WorkpieceStage.Loaded)
            LoadNextWorkpiece(autoIncrement: true);
        var recipe = activeRecipe;
        WorkpieceStage = WorkpieceStage.Inspecting;
        try
        {
            bool? passed = await RunInspection("Recipe", recipe.Name, jobId, token,
                run => InspectRecipe(recipe, token, jobId, run));
            bool finalPassed = passed ?? throw new InvalidOperationException("视野内无完整目标孔，请检查日志中的点位并调整配方。");
            RecordWorkpieceVerdict(finalPassed);
            return finalPassed;
        }
        catch
        {
            if (WorkpieceStage == WorkpieceStage.Inspecting) WorkpieceStage = WorkpieceStage.Loaded;
            throw;
        }
    }

    private async Task<bool?> RunInspection(string mode, string? recipeName, Guid? plcJobId,
        CancellationToken token, Func<InspectionRun?, Task<bool?>> inspect)
    {
        if (sqlRepository is null) return await inspect(null);

        string barcode = WorkpieceBarcode.Trim();
        if (barcode.Length is < 1 or > 100)
            throw new InvalidOperationException("请输入 1–100 个字符的工件条码，再启动检测。");

        string? lot = string.IsNullOrWhiteSpace(LotNumber) ? null : LotNumber.Trim();
        var run = new InspectionRun(Guid.NewGuid(), barcode, lot);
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
        bool? passed = await RunInspection("Manual", null, null, token, async run =>
        {
            InspectionSequenceStarted?.Invoke();
            if (DefectIndex == 3 && WorkpieceStage is WorkpieceStage.SortedOk or WorkpieceStage.SortedNg)
                RollWorkpieceDefect();
            var (defect, defectHole) = ResolveCurrentDefect();
            if (!UseHardwareTrigger)
            {
                var scene = Vision.CaptureWorkpiece(Motion.Position, defect, defectHoleIndex: defectHole);
                return await Inspect(await Acquire(scene, UsePylon, token), "手动", token, run: run);
            }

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
                pulse => BuildWorkpieceScene(pulse.LatchedPose, defect, defectHole, pulse.TargetHole, recipe: null, pylon),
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
        if (passed.HasValue) RecordWorkpieceVerdict(passed.Value);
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
                pulse =>
                {
                    var (defect, defectHole) = ResolveCurrentDefect();
                    return BuildWorkpieceScene(pulse.LatchedPose, defect, defectHole, pulse.TargetHole, recipe: null, pylon);
                },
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
                    bool? passed = await RunInspection("Manual", null, null, stopping,
                        run => Inspect(delivery.Frame, "硬触发", stopping, run: run));
                    if (passed.HasValue) RecordWorkpieceVerdict(passed.Value);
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

    private GrayFrame BuildWorkpieceScene(Pose pose, int defect, int defectHole, int? targetHole, DetectionRecipe? recipe, bool pylon)
    {
        if (IsPcbMode)
        {
            var sample = activePcbSample ?? ResolveSelectedPcbSample();
            if (sample is not null)
            {
                double exposureUs = recipe?.ExposureUs ?? DetectionRecipe.DefaultExposureUs;
                double toleranceMm = recipe?.ToleranceMm ?? DetectionRecipe.DefaultToleranceMm;
                return PcbDataset.CapturePcbRoi(sample, pose, engineKind, targetHole, exposureUs, toleranceMm);
            }
        }
        var scene = Vision.CaptureWorkpiece(pose, defect, targetHole, defectHole);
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
        var (defect, defectHole) = ResolveCurrentDefect();
        bool pylon = UsePylon;
        InspectionSequenceStarted?.Invoke();
        return UseHardwareTrigger
            ? await RunHardwareRecipeAsync(recipe, speed, defect, defectHole, pylon, token, jobId, run)
            : await RunSoftwareRecipeAsync(recipe, speed, defect, defectHole, pylon, token, jobId, run);
    }

    private async Task<bool?> RunSoftwareRecipeAsync(
        DetectionRecipe recipe, double speed, int defect, int defectHole, bool pylon,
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

                var scene = BuildWorkpieceScene(Motion.Position, defect, defectHole, point.TargetHole, recipe, pylon);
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
                    frame, $"P{i + 1}", recipe, jobId, run, i + 1, ApplyInspectedOutcome, pipelineCts.Token,
                    LotNumber.Trim(), ActiveBarcodeDisplay, UpdatePersistedRow);
                submissions.Add(submission);
                WatchSubmission(submission);
            }
        }
        catch (OperationCanceledException) when (pipelineCts.IsCancellationRequested && !token.IsCancellationRequested) { }
        catch (Exception error) when (!token.IsCancellationRequested) { FailPipeline(error); }

        return await CompleteBatchSubmissionsAsync(submissions, () => unjudged, () => firstError, token);
    }

    private async Task<bool?> RunHardwareRecipeAsync(
        DetectionRecipe recipe, double speed, int defect, int defectHole, bool pylon,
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
            pulse => BuildWorkpieceScene(pulse.LatchedPose, defect, defectHole, pulse.TargetHole, recipe, pylon),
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
                        frame, $"P{index + 1}", recipe, jobId, run, index + 1, ApplyInspectedOutcome, pipelineCts.Token,
                        LotNumber.Trim(), ActiveBarcodeDisplay, UpdatePersistedRow);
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
        var submission = await pipeline.EnqueueAsync(
            frame, point, recipe, jobId, run, pointIndex, ApplyInspectedOutcome, token,
            LotNumber.Trim(), ActiveBarcodeDisplay, UpdatePersistedRow);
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
        if (Results.Count > 500) Results.RemoveAt(Results.Count - 1);
        Inspected?.Invoke(outcome.Frame, outcome.Result!);
        Log($"{outcome.Row.Barcode} {outcome.PointName} {outcome.Row.Result}  {outcome.Result!.Detail} ({outcome.InspectMs:F1}ms)");
    }

    private void UpdatePersistedRow(InspectionRow original, string? imagePath, string? jsonPath)
    {
        int index = Results.IndexOf(original);
        if (index < 0) return;
        Results[index] = original with { ImagePath = imagePath, JsonPath = jsonPath };
    }

    private bool FilterResultRow(object item)
    {
        if (item is not InspectionRow row) return false;
        if (OnlyShowNg && !string.Equals(row.Result, "NG", StringComparison.OrdinalIgnoreCase))
            return false;
        string filter = TraceFilterText.Trim();
        if (filter.Length == 0) return true;
        return row.LotNumber.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || row.Barcode.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || row.Point.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || row.RecipeName.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || row.Detail.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private void ReplaySelectedResult(InspectionRow row)
    {
        try
        {
            if (row.CapturedFrame is not null && row.CapturedInspection is not null)
            {
                ShowFrame(row.CapturedFrame);
                FrameInfo = $"[历史回看 · {row.LotNumber} / {row.Barcode} / {row.Point}] " + FrameInfo;
                ReplayInspected?.Invoke(row.CapturedFrame, row.CapturedInspection);
                return;
            }
            if (!string.IsNullOrWhiteSpace(row.ImagePath) && File.Exists(row.ImagePath))
            {
                var frame = Vision.Load(row.ImagePath, new Pose(row.X, row.Y, row.Z)) with
                {
                    TriggerKind = string.IsNullOrWhiteSpace(row.TriggerKind) ? "历史记录" : row.TriggerKind
                };
                ShowFrame(frame);
                FrameInfo = $"[历史回看 · {row.LotNumber} / {row.Barcode} / {row.Point}] " + FrameInfo;
                if (row.CapturedInspection is not null)
                    ReplayInspected?.Invoke(frame, row.CapturedInspection);
                else
                    ClearImageOverlay?.Invoke();
                return;
            }
            Log($"历史回看不可用：{row.Barcode} {row.Point} 未找到原图文件");
        }
        catch (Exception error)
        {
            Log("历史回看失败 · " + error.Message);
        }
    }

    private void OpenCaptureDirectory()
    {
        try
        {
            Directory.CreateDirectory(captureDirectory);
            Process.Start(new ProcessStartInfo(captureDirectory) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            Log("打开存图目录失败 · " + error.Message);
        }
    }

    private Task QueryHistoryAsync() =>
        LoadHistoryAsync(TraceFilterText, OnlyShowNg, replaceExisting: true, limit: 200);

    private async Task LoadHistoryAsync(string? keyword, bool onlyNg, bool replaceExisting, int limit)
    {
        if (IsQueryingHistory || closed) return;
        IsQueryingHistory = true;
        string sourceName = sqlRepository is not null ? "SQL Server" : "本地历史文件";
        try
        {
            IReadOnlyList<InspectionRow> history = sqlRepository is not null
                ? await sqlRepository.QueryPointsAsync(keyword, onlyNg, limit)
                : await Task.Run(() => HistoryRecordParser.LoadLocalHistory(captureDirectory, keyword, onlyNg, limit));
            if (closed) return;
            await RunOnUiAsync(() =>
            {
                if (replaceExisting) Results.Clear();
                foreach (var row in history) Results.Add(row);
                ResultsView.Refresh();
                SyncLotStatsFromRows(Results);
                Status = $"已从{sourceName}加载 {history.Count} 条记录";
                Log($"已从 {sourceName} 查询到 {history.Count} 条检测记录");
            });
        }
        catch (Exception error)
        {
            _ = RunOnUiAsync(() =>
            {
                Status = $"{sourceName}查询失败";
                Log($"从 {sourceName} 读取历史记录失败 · {error.Message}");
            });
        }
        finally
        {
            if (!closed) await RunOnUiAsync(() => IsQueryingHistory = false);
        }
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
        bool showScale = frame.ExpectedHoles is not null || frame.Engine != InspectionEngineKind.FourHoleOpenCv;
        double displayScale = frame.Scale * (frame.Width / 420.0);
        string scale = !showScale ? "" : $" · {displayScale:F2} px/mm";
        string trigger = frame.TriggerSequence is long seq
            ? $" · {frame.TriggerKind} #{seq}{(frame.TriggerLatencyMs is double ms ? $" ({ms:F1}ms)" : "")}"
            : $" · {frame.TriggerKind}";
        FrameInfo = $"{frame.Source} · {frame.Width} × {frame.Height}{scale}{trigger} · {frame.CapturedAt:HH:mm:ss.fff}";
    }

    private void SyncLotStatsFromRows(IEnumerable<InspectionRow> rows)
    {
        var judged = rows.Where(r => r.Result is "OK" or "NG").ToList();
        string currentLot = LotNumber.Trim();
        var scoped = judged.Where(r => string.Equals(r.LotNumber, currentLot, StringComparison.OrdinalIgnoreCase)).ToList();
        if (scoped.Count == 0) scoped = judged;

        var workpieces = scoped
            .GroupBy(r => string.IsNullOrWhiteSpace(r.Barcode) ? r.Time : $"{r.LotNumber}|{r.Barcode}", StringComparer.OrdinalIgnoreCase)
            .ToList();

        lotTotalCount = workpieces.Count;
        lotNgCount = workpieces.Count(group => group.Any(r => r.Result == "NG"));
        lotOkCount = lotTotalCount - lotNgCount;
        Notify(nameof(LotTotalCount));
        Notify(nameof(LotOkCount));
        Notify(nameof(LotNgCount));
        Notify(nameof(LotSummaryText));
    }

    private void LoadImage()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "图像|*.png;*.bmp;*.jpg;*.jpeg;*.tif;*.tiff",
            Title = IsPcbMode ? "导入 PCB 检测图像" : "导入标准四孔板图像"
        };
        if (dialog.ShowDialog() == true)
            Run(async token =>
            {
                bool? passed = await RunInspection("Import", null, null, token, async run =>
                {
                    var pose = Motion.Position;
                    var frame = await Task.Run(() => Vision.Load(dialog.FileName, pose), token);
                    if (IsPcbMode)
                    {
                        var importEngine = engineKind == InspectionEngineKind.PcbOpenCvTemplateDiff && InspectionEngineRegistry.OnnxEngine.IsModelAvailable
                            ? InspectionEngineKind.PcbOnnxYolo
                            : engineKind;
                        frame = frame with { Engine = importEngine };
                    }
                    return await Inspect(frame, "导入", token, run: run);
                });
                if (passed.HasValue) RecordWorkpieceVerdict(passed.Value);
            });
    }

    private void Export()
    {
        var dialog = new SaveFileDialog { Filter = "CSV|*.csv", FileName = "inspection-results.csv" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            string Escape(string s) => "\""+s.Replace("\"","\"\"")+"\"";
            var rows = Results.Select(r => string.Join(",", new[]
            {
                r.Time, r.LotNumber, r.Barcode, r.RecipeName, r.TriggerKind, r.Point, r.Result, r.Detail,
                r.X.ToString("F3", CultureInfo.InvariantCulture),
                r.Y.ToString("F3", CultureInfo.InvariantCulture),
                r.Z.ToString("F3", CultureInfo.InvariantCulture),
                r.ImagePath ?? ""
            }.Select(Escape)));
            File.WriteAllLines(dialog.FileName,
                new[] { "Time,LotNumber,Barcode,Recipe,Trigger,Point,Result,Detail,X_mm,Y_mm,Z_mm,ImagePath" }.Concat(rows),
                new System.Text.UTF8Encoding(true));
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
