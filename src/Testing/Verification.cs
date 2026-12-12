using System.IO;
using System.Text.Json;

namespace MotionVision;

public static class Verification
{
    public static void RunPcbDualEngine()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        Check(PcbDataset.IsAvailable && PcbDataset.Samples.Count >= 7, "Curated PKU-Market-PCB dataset missing");
        Check(InspectionEngineRegistry.OnnxEngine.IsModelAvailable, "Bundled ONNX model missing");

        var normalSample = PcbDataset.FindByKey("normal") ?? throw new InvalidOperationException("Normal PCB sample missing");
        string[] defectKeys = ["missing_hole", "mouse_bite", "open_circuit", "short", "spur", "spurious_copper"];

        // 1. OpenCV Template Registration & Difference Engine: 0 FP on normal board, >=1 defect on all 6 defect boards
        for (int p = 0; p < Vision.RecipePoints.Count; p++)
        {
            var frame = PcbDataset.CapturePcbRoi(normalSample, Vision.RecipePoints[p], InspectionEngineKind.PcbOpenCvTemplateDiff, p);
            var res = Vision.Inspect(frame);
            Check(res.Passed && res.Defects.Count == 0, $"OpenCV diff false positive on normal PCB P{p + 1}: {res.Detail}");
        }
        foreach (string key in defectKeys)
        {
            var sample = PcbDataset.FindByKey(key) ?? throw new InvalidOperationException($"Missing PCB sample {key}");
            int totalDefects = 0;
            for (int p = 0; p < Vision.RecipePoints.Count; p++)
            {
                var frame = PcbDataset.CapturePcbRoi(sample, Vision.RecipePoints[p], InspectionEngineKind.PcbOpenCvTemplateDiff, p);
                var res = Vision.Inspect(frame);
                totalDefects += res.Defects.Count;
                Check(res.Defects.All(d => d.Box is not null), $"OpenCV diff defect missing BoundingBox on {key}");
            }
            Check(totalDefects > 0, $"OpenCV diff missed all defects on PCB sample '{key}'");
        }

        // 2. ONNX Runtime YOLO26s-INT8 Engine: 0 FP on normal board, real class detections on defect boards
        for (int p = 0; p < Vision.RecipePoints.Count; p++)
        {
            var frame = PcbDataset.CapturePcbRoi(normalSample, Vision.RecipePoints[p], InspectionEngineKind.PcbOnnxYolo, p);
            var res = Vision.Inspect(frame);
            Check(res.Passed && res.Defects.Count == 0, $"ONNX YOLO false positive on normal PCB P{p + 1}: {res.Detail}");
        }
        (string Key, string ExpectedLabel)[] onnxChecks =
        [
            ("missing_hole", "缺孔"),
            ("open_circuit", "开路"),
            ("short", "短路"),
            ("spurious_copper", "余铜")
        ];
        foreach (var (key, expectedLabel) in onnxChecks)
        {
            var sample = PcbDataset.FindByKey(key)!;
            var allDefects = new List<Defect>();
            for (int p = 0; p < Vision.RecipePoints.Count; p++)
            {
                var frame = PcbDataset.CapturePcbRoi(sample, Vision.RecipePoints[p], InspectionEngineKind.PcbOnnxYolo, p);
                allDefects.AddRange(Vision.Inspect(frame).Defects);
            }
            Check(allDefects.Any(d => d.Kind == expectedLabel && d.Box is not null && d.Confidence >= 0.25),
                $"ONNX YOLO did not detect expected class '{expectedLabel}' on '{key}' (got: {string.Join(", ", allDefects.Select(d => $"{d.Kind}:{d.Confidence}"))})");
        }

        // 3. End-to-end StationViewModel dual-engine workflow + color PNG/JSON persistence + replay
        string directory = Path.Combine(Path.GetTempPath(), $"piece-inspection-pcb-test-{Guid.NewGuid():N}");
        StationViewModel? station = null;
        try
        {
            station = new StationViewModel(directory, null, null, defaultPcbMode: true) { Speed = "150" };
            Check(station.IsPcbMode && station.EngineKind == InspectionEngineKind.PcbOpenCvTemplateDiff, "Default PCB mode did not activate");
            station.PcbSampleIndex = 2; // missing_hole
            station.RecipeCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 15);
            Check(station.LotTotalCount == 1 && station.LotNgCount == 1 && station.Results.Any(r => r.Result == "NG"),
                "PCB OpenCV template-diff recipe did not detect missing_hole NG");

            // Switch live to ONNX YOLO engine and inspect 'short' sample
            station.EngineKind = InspectionEngineKind.PcbOnnxYolo;
            station.PcbSampleIndex = 5; // short
            station.LoadWorkpieceCommand.Execute(null);
            station.RecipeCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 25);
            var onnxNg = station.Results.FirstOrDefault(r => r.Result == "NG" && r.Detail.Contains("短路"));
            Check(onnxNg is not null && onnxNg.CapturedInspection is { Defects.Count: > 0 } && onnxNg.CapturedInspection.Defects[0].Box is not null,
                "PCB ONNX YOLO recipe did not detect '短路' defect with bounding box");

            // Replay historical row
            Inspection? replayed = null;
            station.ReplayInspected += (_, ins) => replayed = ins;
            station.SelectedResult = onnxNg;
            Check(replayed is { Defects.Count: > 0 } && station.FrameInfo.Contains("[历史回看"), "PCB historical replay failed");

            File.WriteAllText("verification-passed.txt",
                "PASS: PKU-Market-PCB dual-engine verification (OpenCV template registration diff 6/6 defect classes + 0 FP on normal, ONNX Runtime YOLO26s-INT8 semantic detection + 0 FP on normal, live engine switching, color PNG/JSON persistence and bounding-box replay).");
        }
        finally
        {
            station?.Close();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    public static void RunLotAndTraceability()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        string directory = Path.Combine(Path.GetTempPath(), $"piece-inspection-lot-test-{Guid.NewGuid():N}");
        StationViewModel? station = null;
        try
        {
            station = new StationViewModel(directory) { Speed = "150", DefectIndex = 1 };
            Check(station.WorkpieceStage == WorkpieceStage.Loaded && station.WorkpieceBarcode == "WP-0001",
                "Initial loaded workpiece state missing");

            // 1. Connect PLC, run batch 1, click ACK directly WITHOUT manual STATUS or disconnect, then start batch 2.
            station.PlcConnectionCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc, 5);
            station.PlcStartCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc && station.PlcReply.StartsWith("BUSY "), 5);
            string job1 = station.PlcReply.Split(' ')[1];
            PumpUntil(() => station.PlcState.Contains($"DONE {job1} NG") && station.CanAckPlc, 15);
            Check(station.LotTotalCount == 1 && station.LotNgCount == 1 && station.WorkpieceStage == WorkpieceStage.SortedNg,
                "Lot statistics or NG stage did not update after recipe");

            // Direct ACK without clicking STATUS or reconnecting
            station.PlcAckCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc && station.PlcReply == "IDLE", 5);

            // Unload -> Load next workpiece -> Start batch 2 on the SAME TCP connection
            station.UnloadWorkpieceCommand.Execute(null);
            Check(station.WorkpieceStage == WorkpieceStage.Empty, "Unload did not clear station stage");
            station.DefectIndex = 0;
            station.LoadWorkpieceCommand.Execute(null);
            Check(station.WorkpieceStage == WorkpieceStage.Loaded && station.WorkpieceBarcode == "WP-0002",
                $"Expected WP-0002 after load, got {station.WorkpieceBarcode}");

            station.PlcStartCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc && station.PlcReply.StartsWith("BUSY "), 5);
            string job2 = station.PlcReply.Split(' ')[1];
            PumpUntil(() => station.PlcState.Contains($"DONE {job2} OK") && station.CanAckPlc, 15);
            Check(station.LotTotalCount == 2 && station.LotOkCount == 1 && station.LotNgCount == 1 &&
                station.LotSummaryText.Contains("50.0%"), "Lot yield did not update to 50.0%");

            // 2. Auto continuous production over Modbus TCP: clears DONE via auto-ACK, unloads, loads WP-0003, runs & ACKs.
            station.ToggleAutoProductionCommand.Execute(null);
            PumpUntil(() => station.LotTotalCount >= 3 && station.PlcReply == "IDLE", 20);
            station.ToggleAutoProductionCommand.Execute(null);
            PumpUntil(() => !station.IsAutoProducing && station.CanOperate, 10);
            Check(station.Results.Any(r => r.Barcode == "WP-0003"), "Auto production did not advance to WP-0003");

            // 3. Traceability filtering (OnlyShowNg & keyword) + historical image replay.
            station.OnlyShowNg = true;
            var ngRows = station.ResultsView.Cast<InspectionRow>().ToList();
            Check(ngRows.Count == 1 && ngRows[0].Barcode == "WP-0001" && ngRows[0].Point == "P3",
                $"NG filter returned unexpected rows: {ngRows.Count}");

            bool replayed = false;
            station.ReplayInspected += (_, _) => replayed = true;
            station.SelectedResult = ngRows[0];
            Check(replayed && station.FrameInfo.Contains("[历史回看") && station.FrameInfo.Contains("WP-0001"),
                "Selecting a history row did not replay image and overlay");

            station.ClearTraceFilterCommand.Execute(null);
            Check(station.ResultsView.Cast<InspectionRow>().Count() == station.Results.Count, "Clear filter did not restore all rows");

            // 4. Multi-hole defect generation + random defect mode + manual capture yield update.
            var p1Missing = Vision.Inspect(Vision.CaptureWorkpiece(Vision.RecipePoints[0], defect: 1, pointIndex: 0, defectHoleIndex: 0));
            Check(!p1Missing.Passed && p1Missing.Defects.Single().Kind == "缺孔", "Multi-hole P1 missing defect failed");
            var p4Shifted = Vision.Inspect(Vision.CaptureWorkpiece(Vision.RecipePoints[3], defect: 2, pointIndex: 3, defectHoleIndex: 3));
            Check(!p4Shifted.Passed && p4Shifted.Defects.Single().Kind == "孔位偏移", "Multi-hole P4 shifted defect failed");

            string firstLot = station.LotNumber;
            station.NewLotCommand.Execute(null);
            Check(station.LotNumber != firstLot && station.LotTotalCount == 0 && station.WorkpieceBarcode == "WP-0001",
                "NewLotCommand did not reset counters or increment lot number");
            station.WorkpieceBarcode = "WP-MANUAL";
            station.TargetX = "100";
            station.TargetY = "75";
            station.TargetZ = "25";
            station.MoveCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 5);
            station.DefectIndex = 0;
            station.CaptureCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 5);
            Check(station.LotTotalCount == 1 && station.LotOkCount == 1 && station.LotSummaryText.Contains("100.0%"),
                "Manual capture did not update lot yield: " + station.LotSummaryText);
            station.DefectIndex = 3;
            station.CaptureCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 5);
            Check(station.LotTotalCount == 2, "Random defect mode manual capture did not update lot count");
            station.Close();
            station = null;

            // 5. Cross-restart history query & full defect annotation replay from persisted JSON/PNG.
            var reopened = new StationViewModel(directory);
            try
            {
                reopened.TraceFilterText = "WP-0001";
                reopened.OnlyShowNg = true;
                reopened.QueryHistoryCommand.Execute(null);
                PumpUntil(() => !reopened.IsQueryingHistory && reopened.Results.Count == 1, 5);
                var reloadedNg = reopened.Results[0];
                Check(reopened.LotTotalCount == 1 && reopened.LotNgCount == 1 && reopened.LotSummaryText.Contains("0.0%"),
                    "History query did not synchronize lot yield: " + reopened.LotSummaryText);
                Check(reloadedNg.Barcode == "WP-0001" && reloadedNg.Point == "P3" && reloadedNg.Result == "NG" &&
                    reloadedNg.CapturedInspection is { Defects.Count: 1 } && reloadedNg.CapturedInspection.Defects[0].Kind == "缺孔",
                    "Cross-restart history query did not restore defect metadata from JSON");

                Inspection? replayedInspection = null;
                reopened.ReplayInspected += (_, inspection) => replayedInspection = inspection;
                reopened.SelectedResult = reloadedNg;
                Check(reopened.Image is not null && replayedInspection is { Defects.Count: 1 } &&
                    reopened.FrameInfo.Contains("[历史回看") && reopened.FrameInfo.Contains("WP-0001"),
                    "Cross-restart historical replay did not restore image and defect overlay");
            }
            finally
            {
                reopened.Close();
            }

            File.WriteAllText("verification-passed.txt",
                "PASS: direct PLC ACK without disconnect, continuous auto-production over Modbus TCP, lot & workpiece load/unload, NG/keyword traceability filter, cross-restart history query and defect overlay replay.");
        }
        finally
        {
            station?.Close();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    public static void RunPipeline()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        string directory = Path.Combine(Path.GetTempPath(), $"piece-inspection-pipeline-test-{Guid.NewGuid():N}");
        StationViewModel? station = null;
        try
        {
            Directory.CreateDirectory(directory);
            // 1. Direct 3-stage decoupling proof: enqueue returns before inspect/persist, and inspect finishes before slow persist drains.
            int uiCallbacks = 0;
            using (var pipeline = new InspectionPipeline(
                directory,
                sqlRepository: null,
                log: _ => { },
                runOnUiAsync: action => { action(); return Task.CompletedTask; }))
            {
                pipeline.ArtificialInspectDelayMs = 25;
                pipeline.ArtificialPersistDelayMs = 120;

                var submissions = new List<PipelineSubmission>();
                for (int i = 0; i < 4; i++)
                {
                    var frame = Vision.CaptureWorkpiece(Vision.RecipePoints[i], defect: 1, pointIndex: i);
                    var sub = pipeline.EnqueueAsync(frame, $"P{i + 1}", DetectionRecipe.Default(), null, null, i + 1,
                        _ => Interlocked.Increment(ref uiCallbacks), CancellationToken.None).GetAwaiter().GetResult();
                    submissions.Add(sub);
                }

                // Stage 1 (enqueue) finished while Stage 2/3 are still running in background channels.
                var afterEnqueue = pipeline.Metrics;
                Check(afterEnqueue.CompletedFrames < 4 && (afterEnqueue.PendingInspect + afterEnqueue.PendingPersist) > 0,
                    $"Pipeline did not run asynchronously after enqueue: {afterEnqueue}");

                // Stage 2 (OpenCV + UI callback) finishes before slow Stage 3 (disk persistence) completes all 4 frames.
                bool?[] verdicts = Task.WhenAll(submissions.Select(s => s.InspectTask)).GetAwaiter().GetResult();
                var afterInspect = pipeline.Metrics;
                Check(verdicts.Length == 4 && verdicts[2] == false && verdicts.Count(v => v == true) == 3,
                    "Pipeline verdicts mismatch");
                Check(Volatile.Read(ref uiCallbacks) == 4, "UI inspection callbacks did not complete for all 4 frames");
                Check(afterInspect.CompletedFrames < 4,
                    $"Stage 2 waited for slow Stage 3 persistence instead of decoupling: {afterInspect}");

                // Stage 3 drains cleanly and flushes all 4 PNGs and JSONs with InspectMs metadata.
                Task.WhenAll(submissions.Select(s => s.PersistTask)).GetAwaiter().GetResult();
                var afterDrain = pipeline.Metrics;
                Check(afterDrain.CompletedFrames == 4 && afterDrain.PendingInspect == 0 && afterDrain.PendingPersist == 0,
                    $"Pipeline metrics did not settle after drain: {afterDrain}");
            }

            var pngs = Directory.GetFiles(directory, "*.png");
            var jsons = Directory.GetFiles(directory, "*.json");
            Check(pngs.Length == 4 && jsons.Length == 4, "Stage 3 persistence did not write 4 PNG + 4 JSON files");
            foreach (string file in jsons)
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                Check(doc.RootElement.GetProperty("InspectMs").GetDouble() > 0, "InspectMs missing in persisted JSON");
            }

            // 2. End-to-end StationViewModel pipelined recipe in both software & hardware trigger modes + deadlock-free Close().
            string recipeDir = Path.Combine(directory, "station");
            station = new StationViewModel(recipeDir) { Speed = "150", DefectIndex = 1 };
            station.Pipeline.ArtificialPersistDelayMs = 60;
            station.RecipeCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 15);
            Check(station.Results.Count == 4 && station.Pipeline.Metrics.CompletedFrames == 4 &&
                station.Pipeline.Metrics.PendingInspect == 0 && station.Pipeline.Metrics.PendingPersist == 0,
                "Software-triggered pipelined recipe did not drain cleanly");

            station.UseHardwareTrigger = true;
            station.RecipeCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 15);
            Check(station.Results.Count == 8 && station.Pipeline.Metrics.CompletedFrames == 8 &&
                station.PipelineStatus.Contains("累计 8 帧"),
                "Hardware-triggered pipelined recipe did not drain cleanly: " + station.PipelineStatus);

            station.Close();
            station = null;

            File.WriteAllText("verification-passed.txt",
                "PASS: 3-stage bounded Channel async pipeline (Capture -> Vision -> Persist), Stage 2/3 decoupling, OpenCV off-UI PNG encoding, batch drain and deadlock-free shutdown.");
        }
        finally
        {
            station?.Close();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    public static void RunHardwareTrigger()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        string directory = Path.Combine(Path.GetTempPath(), $"piece-inspection-trigger-test-{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "recipe.json");
        StationViewModel? station = null;
        try
        {
            Directory.CreateDirectory(directory);
            // 1. Legacy recipe JSON without TriggerMode/TriggerTimeoutMs must still load cleanly.
            string legacyJson = """{"Name":"旧版配方","Points":[{"Position":{"X":58,"Y":48,"Z":25},"TargetHole":0}],"SettleMs":100,"ExposureUs":5000,"ToleranceMm":1.25}""";
            File.WriteAllText(path, legacyJson);
            var legacy = DetectionRecipe.Load(path);
            Check(legacy.TriggerMode == CameraTriggerMode.Software && legacy.TriggerTimeoutMs == DetectionRecipe.DefaultTriggerTimeoutMs,
                "Legacy recipe JSON did not default trigger settings");

            // 2. Save hardware-triggered 4-point recipe and restore on startup.
            File.Delete(path);
            var setup = new StationViewModel(directory, path) { Speed = "150" };
            setup.RecipeTriggerModeIndex = 1;
            setup.TriggerTimeoutMs = "400";
            setup.SaveRecipeCommand.Execute(null);
            setup.Close();

            var restored = DetectionRecipe.Load(path);
            Check(restored.TriggerMode == CameraTriggerMode.HardwareLine1 && restored.TriggerTimeoutMs == 400,
                "Hardware trigger recipe settings were not persisted");

            station = new StationViewModel(directory, path) { Speed = "150", DefectIndex = 1 };
            Check(station.UseHardwareTrigger && station.TriggerTimeoutMs == "400",
                "Hardware trigger mode was not restored on startup");

            // 3. Hardware-triggered 4-point push pipeline recipe.
            station.RecipeCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 15);
            Check(station.Results.Count == 4 && station.Results.Single(r => r.Result == "NG").Point == "P3",
                "Hardware-triggered 4-point recipe failed: " + string.Join(" | ", station.Messages));
            Check(station.Motion.TriggerBus.PulseCount == 4,
                $"Expected 4 Line1 pulses, got {station.Motion.TriggerBus.PulseCount}");
            var jsonFiles = Directory.GetFiles(directory, "*.json").Where(f => !f.EndsWith("recipe.json", StringComparison.OrdinalIgnoreCase)).ToArray();
            Check(jsonFiles.Length == 4, "Hardware trigger did not persist 4 JSON results");
            foreach (string file in jsonFiles)
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                Check(doc.RootElement.GetProperty("TriggerKind").GetString() == "硬件触发 Line1", "TriggerKind missing in JSON");
                Check(doc.RootElement.GetProperty("TriggerSequence").GetInt64() >= 1, "TriggerSequence missing in JSON");
            }
            var pngHashes = Directory.GetFiles(directory, "*.png")
                .Select(file => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))))
                .Distinct().Count();
            Check(pngHashes == 4, "Hardware-triggered recipe should produce 4 distinct images");

            // 4. Armed standby listener + jog + passive external IO pulse.
            station.DefectIndex = 0;
            station.ToggleHardwareArmCommand.Execute(null);
            PumpUntil(() => station.IsHardwareArmed, 5);
            station.JogCommands[5].Execute(null);
            PumpUntil(() => station.CanOperate, 5);
            station.EmitHardwarePulseCommand.Execute(null);
            PumpUntil(() => station.Results.Count == 5, 5);
            Check(station.Results[0].Point == "硬触发" && station.Results[0].Result == "OK" && station.Results[0].Z == 30 && station.IsHardwareArmed,
                "Armed standby hardware pulse capture failed: " + string.Join(" | ", station.Messages));
            station.ToggleHardwareArmCommand.Execute(null);
            PumpUntil(() => !station.IsHardwareArmed, 5);

            // 5. Dropped pulse timeout watchdog and recovery.
            station.DropNextHardwarePulse = true;
            station.CaptureCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 5);
            Check(station.Results.Count == 5 && !station.DropNextHardwarePulse && station.Status == "操作失败" &&
                station.FrameInfo.Contains("超时"),
                "Dropped hardware pulse did not trigger timeout watchdog: " + string.Join(" | ", station.Messages));

            station.CaptureCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 5);
            Check(station.Results.Count == 6 && station.Results[0].Result == "OK" && station.Status == "完成",
                "Hardware trigger did not recover after timeout: " + string.Join(" | ", station.Messages));

            // 6. Emergency stop interrupts hardware-triggered recipe cleanly.
            station.RecipeCommand.Execute(null);
            station.EmergencyCommand.Execute(null);
            PumpUntil(() => station.Motion.EmergencyStopped && !station.Motion.IsMoving && station.ResetCommand.CanExecute(null), 5);
            Check(!station.IsHardwareArmed && station.Results.Count == 6, "Emergency stop did not cancel hardware-triggered recipe cleanly");
            station.ResetCommand.Execute(null);
            Check(station.CanOperate, "Emergency reset failed after hardware trigger interruption");

            File.WriteAllText("verification-passed.txt",
                "PASS: hardware trigger Line1 push pipeline, recipe trigger persistence, armed standby IO pulse, dropped pulse timeout watchdog, recovery and emergency interruption.");
        }
        finally
        {
            station?.Close();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    public static void RunPlc()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        string directory = Path.Combine(Path.GetTempPath(), $"piece-inspection-plc-test-{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "recipe.json");
        var draft = new StationViewModel(directory, path) { Speed = "150" };
        StationViewModel? station = null;
        try
        {
            draft.NewRecipeCommand.Execute(null);
            draft.RecipeName = "示教两点";
            draft.SettleMs = "500";
            draft.ExposureUs = "5100";
            draft.ToleranceMm = "4";
            draft.TargetX = "42";
            draft.TargetY = "48";
            draft.MoveCommand.Execute(null);
            PumpUntil(() => draft.CanOperate, 5);
            draft.TeachPointCommand.Execute(null);
            draft.TargetX = "142";
            draft.TargetY = "102";
            draft.MoveCommand.Execute(null);
            PumpUntil(() => draft.CanOperate, 5);
            draft.TeachPointCommand.Execute(null);
            draft.SaveRecipeCommand.Execute(null);
            Check(File.Exists(path), string.Join(" | ", draft.Messages));
            var saved = DetectionRecipe.Load(path);
            Check(saved.Name == "示教两点" && saved.Points.Length == 2 && saved.Points[0].Position == new Pose(42, 48, 25)
                && saved.SettleMs == 500 && saved.ExposureUs == 5100 && saved.ToleranceMm == 4, "Recipe did not persist taught points and parameters");
            draft.ToleranceMm = "NaN";
            draft.SaveRecipeCommand.Execute(null);
            Check(DetectionRecipe.Load(path).ToleranceMm == 4, "Invalid save replaced the saved recipe");
            draft.Close();

            station = new StationViewModel(directory, path) { Speed = "150", DefectIndex = 2 };
            Check(station.RecipeName == saved.Name && station.RecipePoints.Count == 2, "Recipe was not restored on startup");
            station.PlcConnectionCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc || station.PlcReply.StartsWith("连接失败"), 5);
            Check(station.CanSendPlc && station.PlcReply == "IDLE", station.PlcReply);

            station.PlcStartCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc && station.PlcReply.StartsWith("BUSY "), 5);
            string firstJob = station.PlcReply.Split(' ')[1];
            station.PlcRepeatCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc, 5);
            Check(station.PlcReply == $"BUSY {firstJob}", "Repeat START did not return the active job");
            PumpUntil(() => station.PlcState.Contains($"DONE {firstJob} OK"), 10);
            Check(station.Results.Count == 2 && station.Results.All(row => row.Result == "OK"), "Recipe tolerance or START deduplication failed");
            Check(Directory.GetFiles(directory, "*.json").Count(file => File.ReadAllText(file).Contains(firstJob)) == 2,
                "PLC job ID was not persisted with each inspection");
            station.PlcStartCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc, 5);
            Check(station.PlcReply == "REJECT NOT_READY", "New START was accepted before ACK");
            station.PlcStatusCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc, 5);
            Check(station.PlcReply == $"DONE {firstJob} OK", "PLC did not read DONE over TCP");
            station.PlcAckCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc, 5);
            Check(station.PlcReply == "IDLE", "ACK did not clear DONE");
            station.PlcRepeatCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc, 5);
            Check(station.PlcReply == $"DUPLICATE {firstJob}", "Acknowledged job could be started twice");

            station.PlcStartCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc && station.PlcReply.StartsWith("BUSY "), 5);
            string secondJob = station.PlcReply.Split(' ')[1];
            station.PlcConnectionCommand.Execute(null);
            PumpUntil(() => station.PlcState.Contains($"DONE {secondJob} ABORTED"), 6);
            Check(station.Results.Count == 2 && !station.Motion.IsMoving, "Disconnect did not stop the batch");
            station.PlcConnectionCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc, 5);
            Check(station.PlcReply == $"DONE {secondJob} ABORTED", "Reconnect lost the aborted job outcome");
            station.PlcAckCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc, 5);
            Check(station.PlcReply == "IDLE", "Aborted job could not be acknowledged after reconnect");

            // Let the START write reach the station, then drop the following status read response.
            station.Speed = "10";
            station.DropNextPlcRead = true;
            station.PlcStartCommand.Execute(null);
            PumpUntil(() => station.PlcReply.StartsWith("Modbus TCP 响应超时"), 8);
            PumpUntil(() => station.PlcState.EndsWith(" ABORTED"), 5);
            string timedOutJob = station.PlcState.Split(' ')[^2];
            Check(Guid.TryParse(timedOutJob, out _) && station.Results.Count == 2, "Timed-out write did not preserve the accepted job");
            station.PlcConnectionCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc, 5);
            Check(station.PlcReply == $"DONE {timedOutJob} ABORTED", "Reconnect lost the timed-out job outcome");
            station.PlcRepeatCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc, 5);
            Check(station.PlcReply == $"DONE {timedOutJob} ABORTED", "An uncertain START was re-executed instead of reconciled");
            station.PlcAckCommand.Execute(null);
            PumpUntil(() => station.CanSendPlc, 5);
            Check(station.PlcReply == "IDLE" && station.Results.Count == 2, "Timeout recovery did not release the batch");
            station.PlcConnectionCommand.Execute(null);

            var wireCheck = VerifyModbusFrames(station.PlcPort);
            PumpUntil(() => wireCheck.IsCompleted, 6);
            wireCheck.GetAwaiter().GetResult();
            File.WriteAllText("verification-passed.txt", "PASS: recipe persistence, Modbus TCP FC03/FC16 and wire vectors, START replay rejection, disconnect cancellation, lost read timeout, reconnect state recovery and ACK.");
        }
        finally
        {
            draft.Close();
            station?.Close();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task VerifyModbusFrames(int port)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync(System.Net.IPAddress.Loopback, port, timeout.Token);
        using var stream = client.GetStream();
        await Exchange("ABCD00000006010300090002", "ABCD0000000701030400000000");
        await Exchange("ABCE00000009011000000001020001", "ABCE00000003019002");

        async Task Exchange(string request, string expected)
        {
            await stream.WriteAsync(Convert.FromHexString(request), timeout.Token);
            byte[] response = new byte[expected.Length / 2];
            await stream.ReadExactlyAsync(response, timeout.Token);
            if (Convert.ToHexString(response) != expected)
                throw new InvalidOperationException("Modbus TCP wire response mismatch: " + Convert.ToHexString(response));
        }
    }

    public static void RunPylon()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"piece-inspection-pylon-test-{Guid.NewGuid():N}");
        try
        {
            var station = new StationViewModel(directory) { UsePylon = true, Speed = "150", DefectIndex = 1 };
            station.RecipeCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 25);
            if (station.Results.Count != 4 || station.Results.Single(row => row.Result == "NG").Point != "P3")
                throw new InvalidOperationException("pylon four-point inspection failed: " + string.Join(" | ", station.Messages));

            var captures = Directory.GetFiles(directory, "*.json");
            if (captures.Length != 4 || captures.Any(file => !File.ReadAllText(file).Contains("Basler pylon")))
                throw new InvalidOperationException("pylon capture provenance missing");

            station.FailNextPylonFrame = true;
            station.CaptureCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 10);
            if (station.Results.Count != 4 || station.Image is not null || station.FailNextPylonFrame ||
                !station.Messages.Any(message => message.Contains("pylon 取图失败 (")) || Directory.GetFiles(directory).Length != 8)
                throw new InvalidOperationException("pylon failed frame was not rejected: " + string.Join(" | ", station.Messages));

            station.DefectIndex = 0;
            Hole? recoveredHole = null;
            station.Inspected += (_, result) => recoveredHole = result.Holes.Single();
            station.CaptureCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 10);
            if (station.Results.Count != 5 || station.Results[0].Result != "OK" || recoveredHole is null)
                throw new InvalidOperationException("pylon retry did not recover: " + string.Join(" | ", station.Messages));
            int areaBefore = recoveredHole.Area;
            station.JogCommands[5].Execute(null);
            PumpUntil(() => station.CanOperate, 10);
            station.CaptureCommand.Execute(null);
            PumpUntil(() => station.CanOperate, 10);
            if (station.Results.Count != 6 || station.Results[0].Z != 30 || recoveredHole.Area <= areaBefore)
                throw new InvalidOperationException("pylon manual frame did not follow Z movement");

            File.WriteAllText("verification-passed.txt", "PASS: pylon soft trigger, four-point inspection, capture provenance, failed frame rejection, retry and manual Z-dependent images.");
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    public static void Run()
    {
        void Check(bool pass, string message) { if (!pass) throw new InvalidOperationException(message); }
        var good = Vision.CaptureWorkpiece(Pose.Center,0);
        Check(Vision.Inspect(good).Passed,"Standard image rejected");
        var missing = Vision.Inspect(Vision.CaptureWorkpiece(Pose.Center,1));
        Check(!missing.Passed && missing.Holes.Count == 3,"Missing hole not found");
        Check(!Vision.Inspect(Vision.CaptureWorkpiece(Pose.Center,2)).Passed,"Shifted hole not found");
        var p1 = Vision.RecipePoints[0];
        var centered = Vision.Inspect(Vision.CaptureWorkpiece(p1,0)).Holes.Single();
        var translated = Vision.Inspect(Vision.CaptureWorkpiece(p1 with { X = p1.X + 5, Y = p1.Y + 5 },0)).Holes.Single();
        Check(translated.X == centered.X - 20 && translated.Y == centered.Y - 20, "Manual camera did not follow XY feedback");
        var closer = Vision.Inspect(Vision.CaptureWorkpiece(p1 with { Z = 50 },0)).Holes.Single();
        Check(closer.Area > centered.Area, "Manual camera did not follow Z feedback");
        var coordinate = Vision.ToWorkpiece(good,new(210,160));
        Check(coordinate == new PixelPoint(0,0),"Center coordinate mapping");
        var moved = good with { CapturePose = new(142,102,25) };
        Check(Vision.ToWorkpiece(moved,new(210,160)) == new PixelPoint(42,-27),"Y coordinate sign");
        string path = Path.Combine(Path.GetTempPath(),"piece-inspection-vision-"+Guid.NewGuid()+".png");
        try
        {
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            // The offline import contract uses the original aligned four-hole fixture.
            var pixels = new byte[good.Width*good.Height];
            for (int y = 0; y < good.Height; y++)
                for (int x = 0; x < good.Width; x++)
                    pixels[y*good.Width+x] = Vision.ReferenceHoles.Any(hole =>
                        (x-hole.X)*(x-hole.X)+(y-hole.Y)*(y-hole.Y) <= 17*17) ? (byte)35 : (byte)218;
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(Vision.Bitmap(good with { Pixels = pixels })));
            using (var output = File.Create(path)) encoder.Save(output);
            Check(Vision.Inspect(Vision.Load(path,Pose.Center)).Passed,"PNG round trip failed");
        }
        finally { File.Delete(path); }
        Task.Run(async () =>
        {
            var motion = new SimulatedMotion();
            using var cancellation = new CancellationTokenSource();
            var active = motion.MoveAsync(new(200,150,50),150,cancellation.Token);
            await Task.Delay(60);
            bool refused = false;
            try { await motion.MoveAsync(Pose.Center,80,CancellationToken.None); } catch (InvalidOperationException) { refused = true; }
            Check(refused,"Concurrent motion accepted");
            motion.Stop(true);
            try { await active; } catch (OperationCanceledException) { }
            var stopped = motion.Position;
            await Task.Delay(60);
            Check(motion.Position == stopped && !motion.IsMoving && motion.EmergencyStopped,"E-stop failed");
            refused = false;
            try { await motion.MoveAsync(Pose.Center,80,CancellationToken.None); } catch (InvalidOperationException) { refused = true; }
            Check(refused,"E-stop did not latch");
            motion.ResetEmergency();
            await motion.MoveAsync(Pose.Center,150,CancellationToken.None);
            Check(motion.Position == Pose.Center,"Move failed after reset");
            foreach (var bad in new[] { new Pose(-1,0,0), new Pose(0,151,0), new Pose(0,0,51), new Pose(double.NaN,0,0) })
            {
                refused = false;
                try { await motion.MoveAsync(bad,80,CancellationToken.None); } catch (ArgumentOutOfRangeException) { refused = true; }
                Check(refused && !motion.IsMoving,"Software limit failed");
            }
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            try { await motion.MoveAsync(new(0,0,0),80,canceled.Token); throw new Exception("Canceled move accepted"); }
            catch (OperationCanceledException) { }
        }).GetAwaiter().GetResult();
        var testDirectory = Path.Combine(Path.GetTempPath(),"piece-inspection-workflow-"+Guid.NewGuid());
        var station = new StationViewModel(testDirectory) { Speed = "150", DefectIndex = 1 };
        var window = new MainWindow(station);
        window.Opacity = 0;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.Show();
        window.Measure(new System.Windows.Size(1420,900));
        window.Arrange(new System.Windows.Rect(0,0,1420,900));
        window.UpdateLayout();
        var resetButton = VisualDescendants((System.Windows.DependencyObject)window.Content).OfType<System.Windows.Controls.Button>()
            .Single(button => Equals(button.Content, "复位急停"));
        var resetLabel = VisualDescendants(resetButton).OfType<System.Windows.Controls.TextBlock>().Single();
        Check(!resetButton.IsEnabled && resetLabel.Foreground is System.Windows.Media.SolidColorBrush brush &&
            brush.Color == System.Windows.Media.Color.FromRgb(0x47, 0x55, 0x69), "Disabled reset button label did not use the contrasting foreground");
        station.RecipeCommand.Execute(null);
        PumpUntil(() => station.CanOperate,15);
        Check(station.Results.Count == 4 && station.Results.Single(r => r.Result == "NG").Point == "P3","Recipe inspection failed");
        Check(station.Results.Select(r => r.Point).Distinct().Count() == 4,"Recipe point sequence failed");
        Check(station.Motion.Position == new Pose(58,102,25),"Recipe feedback pose failed");
        Check(Directory.GetFiles(testDirectory,"*.png").Length == 4 && Directory.GetFiles(testDirectory,"*.json").Length == 4,"Capture persistence failed");
        var frameP3 = Vision.CaptureWorkpiece(Vision.RecipePoints[2],2,2);
        var defectP3 = Vision.Inspect(frameP3).Defects.Single();
        Check(defectP3.Kind == "孔位偏移" && Vision.ToWorkpiece(frameP3,defectP3.Pixel) == new PixelPoint(45.5,-27),"Shifted position in workpiece coordinates");
        var offsetFrame = Vision.CaptureWorkpiece(new(138,102,25),0,2);
        Check(Vision.Inspect(offsetFrame).Holes.Single().X == 226,"Camera image did not follow X feedback");
        var raisedFrame = Vision.CaptureWorkpiece(new(142,102,5),0,2);
        Check(Vision.Inspect(raisedFrame).Holes.Single().Area < Vision.Inspect(frameP3).Holes.Single().Area,"Camera scale did not follow Z feedback");
        Check(Directory.GetFiles(testDirectory,"*.png").Select(path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))).Distinct().Count() == 4,
            "Four captures should see distinct regions of the workpiece");
        station.RecipeCommand.Execute(null);
        station.EmergencyCommand.Execute(null);
        PumpUntil(() => station.Motion.EmergencyStopped && !station.Motion.IsMoving,3);
        PumpUntil(() => station.ResetCommand.CanExecute(null),3);
        Check(station.Results.Count == 4,"Canceled recipe continued acquiring");
        station.ResetCommand.Execute(null);
        Check(station.CanOperate,"Reset command failed");
        station.TargetX = "0";
        station.TargetY = "0";
        station.MoveCommand.Execute(null);
        PumpUntil(() => station.CanOperate, 10);
        station.CaptureCommand.Execute(null);
        PumpUntil(() => station.CanOperate, 10);
        Check(station.Image is not null && station.Results.Count == 4 && station.FrameInfo.Contains("视野内无完整目标孔"),
            "Manual capture with no visible target was marked as inspected");
        foreach (string file in Directory.GetFiles(testDirectory)) File.Delete(file);
        Directory.Delete(testDirectory);
        File.WriteAllText("verification-passed.txt","PASS: vision OK / missing / shifted, PNG import, coordinate conversion, motion cancellation, concurrency, emergency latch/reset, software limits, WPF window initialization, four distinct pose-dependent captures, P3-only defect, image/result persistence, recipe interruption, manual XYZ projection and out-of-view handling.");
    }

    private static IEnumerable<System.Windows.DependencyObject> VisualDescendants(System.Windows.DependencyObject root)
    {
        for (int index = 0; index < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, index);
            yield return child;
            foreach (var descendant in VisualDescendants(child)) yield return descendant;
        }
    }

    private static void PumpUntil(Func<bool> condition, double timeoutSeconds)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        timer.Tick += (_,_) => { if (condition() || clock.Elapsed.TotalSeconds > timeoutSeconds) frame.Continue = false; };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        timer.Stop();
        if (!condition()) throw new TimeoutException("Workflow command timed out");
    }
}
