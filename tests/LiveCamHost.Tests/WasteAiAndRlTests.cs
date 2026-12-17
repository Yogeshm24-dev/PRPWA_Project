using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LiveCamHost.Models;
using LiveCamHost.Services;

namespace LiveCamHost.Tests;

public sealed class WasteAiAndRlTests
{
    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public void EdgeImpulseNativeDllRunsOnEmptyContainerBaseline()
    {
        string baselinePath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "assets", "empty_container_baseline.jpg");
        Assert.True(File.Exists(baselinePath), $"Expected baseline image at {baselinePath}");

        var vision = new EdgeImpulseVisionService(baselinePath);
        Assert.True(vision.IsNativeModelAvailable, "Expected ei_garbage_model.dll to load in test runner");
        Assert.True(vision.HasBaselineImage);

        byte[] imgBytes = File.ReadAllBytes(baselinePath);
        VisionPredictionDto pred = vision.AnalyzeFrame(imgBytes);
        Assert.True(pred.ModelLoaded);
        double total = pred.DryProb + pred.EwasteMetalProb + pred.WetProb;
        Assert.InRange(total, 0.98, 1.02);
        Assert.True(pred.VisualChangeRatio < 0.05, "Identical image vs baseline should have near-zero diff");

        // Place a small (~3% area) item into the extreme top-left corner and confirm ROI localization
        using var inMs = new MemoryStream(imgBytes, false);
        BitmapDecoder dec = BitmapDecoder.Create(inMs, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        var fmt = new FormatConvertedBitmap(dec.Frames[0], PixelFormats.Rgb24, null, 0);
        int w = fmt.PixelWidth, h = fmt.PixelHeight;
        byte[] pixels = new byte[w * h * 3];
        fmt.CopyPixels(pixels, w * 3, 0);
        for (int y = h / 25; y < h / 5; y++)
        {
            for (int x = w / 25; x < w / 5; x++)
            {
                int idx = (y * w + x) * 3;
                pixels[idx] = 240;
                pixels[idx + 1] = 236;
                pixels[idx + 2] = 228;
            }
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Rgb24, null, pixels, w * 3);
        var enc = new JpegBitmapEncoder { QualityLevel = 88 };
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var outMs = new MemoryStream();
        enc.Save(outMs);
        VisionPredictionDto cornerPred = vision.AnalyzeFrame(outMs.ToArray());
        Assert.True(cornerPred.HasRoi, "Small top-left corner item must be localized as ROI");
        Assert.Equal("Top-Left Corner", cornerPred.FocalRegion);
        Assert.True(cornerPred.PeakLocalOccupancy >= 0.42);
        Assert.True(WasteDetectionHelper.Evaluate(null, cornerPred).Detected);
    }

    [Fact]
    public void RlEngineFusesSensorsAndLearnsFromCorrectionFeedbackAndPersists()
    {
        string rlDir = Path.Combine(Path.GetTempPath(), "PrpwaRlTest_" + Guid.NewGuid().ToString("N")[..8]);
        string baselinePath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "assets", "empty_container_baseline.jpg");
        byte[] imgBytes = File.ReadAllBytes(baselinePath);

        try
        {
            var vision = new EdgeImpulseVisionService(baselinePath);
            var rl = new SelfLearningRlEngine(vision, rlDir) { Mode = DecisionMode.AutoRl };

            // 1) Inductive metal sensor strongly predicts METAL
            var metalSensors = new SensorTelemetryDto { MetalProxPresent = true, IrObjectPresent = true, RainAnalog = 4000, RainBaseline = 4050 };
            (RlDecisionDto metalDec, _, SortEpisodeRecord metalEp) = rl.EvaluateAndStartEpisode(metalSensors, imgBytes, "PROX", "req-m1");
            Assert.Equal("METAL", metalDec.Action);
            rl.CompleteAutoOutcome(new SortResultDto { RequestId = "req-m1", ExecutedClass = "METAL", Cleared = true });

            // 2) Ambiguous rain sensor slightly below threshold starts as DRY; user corrects it to WET -> policy shifts toward WET
            var borderlineSensors = new SensorTelemetryDto { RainAnalog = 3700, RainBaseline = 3900, RainDropDelta = 200, IrObjectPresent = true };
            (RlDecisionDto beforeDec, _, SortEpisodeRecord epBefore) = rl.EvaluateAndStartEpisode(borderlineSensors, imgBytes, "IR", "req-b1");
            double wetProbBefore = beforeDec.PolicyProbs[1];

            rl.ApplyHumanFeedback(epBefore.EpisodeId, isCorrect: false, correctedClass: WasteClass.Wet);
            // Reinforce one more same-state sample to verify strong supervised policy adaptation
            (RlDecisionDto midDec, _, SortEpisodeRecord epMid) = rl.EvaluateAndStartEpisode(borderlineSensors, imgBytes, "IR", "req-b2");
            rl.ApplyHumanFeedback(epMid.EpisodeId, isCorrect: true);

            // Reload from disk into a fresh RL engine instance to verify persistence
            var rlReloaded = new SelfLearningRlEngine(vision, rlDir);
            (RlDecisionDto afterDec, _, _) = rlReloaded.EvaluateAndStartEpisode(borderlineSensors, imgBytes, "IR", "req-b3");
            Assert.True(afterDec.PolicyProbs[1] > wetProbBefore, $"Expected P(WET) to rise after RL correction: {wetProbBefore} -> {afterDec.PolicyProbs[1]}");

            RlMetricsSnapshotDto metrics = rlReloaded.GetMetricsSnapshot();
            Assert.True(metrics.PolicyVersion >= 3);
            Assert.True(metrics.VerifiedEpisodes >= 2);
        }
        finally
        {
            try { Directory.Delete(rlDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CsfpBuildsWasteTelemetryAndCommandFramesCleanly()
    {
        byte[] cmd = CsfpProtocol.BuildJsonFrame(CsfpProtocol.FtWasteCmd, """{"cmd":"sort_now"}""");
        byte[] sortReq = CsfpProtocol.BuildJsonFrame(CsfpProtocol.FtSortRequest, """{"ir":true,"prox":false,"requestId":"r1"}""");

        var proto = new CsfpProtocol();
        var types = new List<byte>();
        proto.FrameReceived += (t, _) => types.Add(t);
        proto.Feed(cmd);
        proto.Feed(sortReq);

        Assert.Equal([CsfpProtocol.FtWasteCmd, CsfpProtocol.FtSortRequest], types);
    }

    [Fact]
    public async Task WebServerExposesDashboardBaselineAndRlFeedbackEndpoints()
    {
        string tempWww = Path.Combine(Path.GetTempPath(), "PrpwaWwwTest_" + Guid.NewGuid().ToString("N")[..8]);
        string rlDir = Path.Combine(Path.GetTempPath(), "PrpwaRlWeb_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempWww);
        await File.WriteAllTextAsync(Path.Combine(tempWww, "index.html"), "<html>PRPWA</html>");

        string baselinePath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "assets", "empty_container_baseline.jpg");
        var vision = new EdgeImpulseVisionService(baselinePath);
        var rl = new SelfLearningRlEngine(vision, rlDir);
        var (_, _, ep) = rl.EvaluateAndStartEpisode(new SensorTelemetryDto { IrObjectPresent = true }, File.ReadAllBytes(baselinePath), "TEST", "r-web");

        int port = GetFreeTcpPort();
        await using var server = new LocalCamWebServer(tempWww);
        server.AttachWasteAi(vision, rl, (_, _) => Task.FromResult((true, "ok")));
        server.UpdateWasteTelemetry(new SensorTelemetryDto { IrObjectPresent = true, LidAngle = 112 }, null, null, null, serialConnected: true);
        await server.StartAsync(port);

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            using HttpResponseMessage dash = await client.GetAsync("/api/dashboard");
            Assert.Equal(HttpStatusCode.OK, dash.StatusCode);
            string dashStr = await dash.Content.ReadAsStringAsync();
            Assert.Contains("\"wifiSsid\":\"PRPWA_P\"", dashStr);
            Assert.Contains("\"serialConnected\":true", dashStr);

            using HttpResponseMessage baseImg = await client.GetAsync("/api/baseline.jpg");
            Assert.Equal(HttpStatusCode.OK, baseImg.StatusCode);
            Assert.Equal("image/jpeg", baseImg.Content.Headers.ContentType?.MediaType);

            using var fbReq = new StringContent(JsonSerializer.Serialize(new { episodeId = ep.EpisodeId, correct = true }), Encoding.UTF8, "application/json");
            using HttpResponseMessage fbResp = await client.PostAsync("/api/feedback", fbReq);
            Assert.Equal(HttpStatusCode.OK, fbResp.StatusCode);

            // PreviewClassify evaluates without creating extra episodes
            int countBefore = rl.GetRecentEpisodes(20).Count;
            RlDecisionDto preview = rl.PreviewClassify(new SensorTelemetryDto { MetalProxPresent = true }, ep.Vision);
            Assert.Equal("METAL", preview.Action);
            Assert.Equal(countBefore, rl.GetRecentEpisodes(20).Count);

            ItemDetectionSummary emptyDet = WasteDetectionHelper.Evaluate(new SensorTelemetryDto(), new VisionPredictionDto { VisualChangeRatio = 0.02 });
            Assert.False(emptyDet.Detected);
            ItemDetectionSummary irDet = WasteDetectionHelper.Evaluate(new SensorTelemetryDto { IrObjectPresent = true }, null);
            Assert.True(irDet.Detected);

            // Small localized corner item (< 5% area, high local peak) still triggers ITEM DETECTED
            ItemDetectionSummary cornerDet = WasteDetectionHelper.Evaluate(
                new SensorTelemetryDto(),
                new VisionPredictionDto { HasRoi = true, FocalRegion = "Top-Left Corner", VisualChangeRatio = 0.03, PeakLocalOccupancy = 0.85 });
            Assert.True(cornerDet.Detected);
            Assert.Contains("Top-Left Corner", cornerDet.DetailText);

            // PROX trigger string hard-locks METAL even if CNN leans DRY
            RlDecisionDto proxLock = rl.PreviewClassify(new SensorTelemetryDto { Trigger = "PROX", IrObjectPresent = false }, ep.Vision);
            Assert.Equal("METAL", proxLock.Action);

            // Bin collision warning catches DRY == METAL
            var collidingBins = new SensorTelemetryDto { BinDryPos = 1359, BinWetPos = 679, BinMetalPos = 1359 };
            Assert.NotNull(collidingBins.GetBinCollisionSummary());
            var separatedBins = new SensorTelemetryDto { BinDryPos = 0, BinWetPos = 679, BinMetalPos = 1359 };
            Assert.Null(separatedBins.GetBinCollisionSummary());
        }
        finally
        {
            await server.StopAsync();
            try { Directory.Delete(tempWww, recursive: true); } catch { }
            try { Directory.Delete(rlDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SerialMonitorCommandParserMapsArduinoAndJsonCommands()
    {
        Assert.Equal(SerialCommandKind.None, SerialMonitorCommandParser.Parse("   ").Kind);
        Assert.Equal(SerialCommandKind.Help, SerialMonitorCommandParser.Parse("h").Kind);
        Assert.Equal(SerialCommandKind.Status, SerialMonitorCommandParser.Parse("p").Kind);
        Assert.Equal(SerialCommandKind.Clear, SerialMonitorCommandParser.Parse("clear").Kind);
        Assert.Equal(SerialCommandKind.SortNow, SerialMonitorCommandParser.Parse("s").Kind);
        Assert.Equal(SerialCommandKind.RainBaseline, SerialMonitorCommandParser.Parse("b").Kind);
        Assert.Equal(SerialCommandKind.ToggleMonitor, SerialMonitorCommandParser.Parse("m").Kind);

        SerialCommandAction monOn = SerialMonitorCommandParser.Parse("mon on");
        Assert.Equal(SerialCommandKind.SetMonitor, monOn.Kind);
        Assert.True(monOn.BoolArg);

        SerialCommandAction monOff = SerialMonitorCommandParser.Parse("monitor off");
        Assert.Equal(SerialCommandKind.SetMonitor, monOff.Kind);
        Assert.False(monOff.BoolArg);

        SerialCommandAction jogCustom = SerialMonitorCommandParser.Parse("jog -25");
        Assert.Equal(SerialCommandKind.Jog, jogCustom.Kind);
        Assert.Equal(-25, jogCustom.IntArg);

        Assert.Equal((SerialCommandKind.Jog, -10), (SerialMonitorCommandParser.Parse("a").Kind, SerialMonitorCommandParser.Parse("a").IntArg));
        Assert.Equal((SerialCommandKind.Jog, 10), (SerialMonitorCommandParser.Parse("d").Kind, SerialMonitorCommandParser.Parse("d").IntArg));
        Assert.Equal((SerialCommandKind.SaveBin, 1), (SerialMonitorCommandParser.Parse("2").Kind, SerialMonitorCommandParser.Parse("2").IntArg));
        Assert.Equal((SerialCommandKind.GotoBin, 2), (SerialMonitorCommandParser.Parse("e").Kind, SerialMonitorCommandParser.Parse("e").IntArg));

        SerialCommandAction openLid = SerialMonitorCommandParser.Parse("o");
        Assert.Equal(SerialCommandKind.SetLid, openLid.Kind);
        Assert.True(openLid.BoolArg);

        SerialCommandAction closeLid = SerialMonitorCommandParser.Parse("l");
        Assert.Equal(SerialCommandKind.SetLid, closeLid.Kind);
        Assert.False(closeLid.BoolArg);

        SerialCommandAction jsonCmd = SerialMonitorCommandParser.Parse("{\"cmd\":\"status\"}");
        Assert.Equal(SerialCommandKind.RawWasteJson, jsonCmd.Kind);
        Assert.Equal("{\"cmd\":\"status\"}", jsonCmd.TextArg);

        SerialCommandAction rawCmd = SerialMonitorCommandParser.Parse("raw AT+INFO");
        Assert.Equal(SerialCommandKind.RawAscii, rawCmd.Kind);
        Assert.Equal("AT+INFO", rawCmd.TextArg);

        SerialCommandAction fallback = SerialMonitorCommandParser.Parse("custom_probe");
        Assert.Equal(SerialCommandKind.RawAscii, fallback.Kind);
        Assert.Equal("custom_probe", fallback.TextArg);
    }

    [Fact]
    public void SerialMonitorEntryFiltersByChannelOrMessage()
    {
        var entry = new SerialMonitorEntry(
            new DateTime(2026, 12, 14, 23, 30, 5, 123),
            "RAIN",
            "AO=4095 (Base=4095 Delta=0 DRY) DO=1");

        Assert.Contains("[23:30:05.123]", entry.FormattedLine);
        Assert.Contains("[RAIN", entry.FormattedLine);
        Assert.True(entry.MatchesFilter(null));
        Assert.True(entry.MatchesFilter("   "));
        Assert.True(entry.MatchesFilter("rain"));
        Assert.True(entry.MatchesFilter("ao=4095"));
        Assert.False(entry.MatchesFilter("PROX"));
    }

    [Fact]
    public void BundledSeedRlLoadsAllTrainedDataAndMergesIdempotently()
    {
        string baselinePath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "assets", "empty_container_baseline.jpg");
        string seedDir = Path.Combine(AppContext.BaseDirectory, "shared-rl");
        Assert.True(Directory.Exists(seedDir), $"Expected seeded shared-rl directory at {seedDir}");

        string freshRlDir = Path.Combine(Path.GetTempPath(), "PrpwaSeedTest_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var vision = new EdgeImpulseVisionService(baselinePath);
            var rl = new SelfLearningRlEngine(vision, freshRlDir, seedDir, "test-friend-pc");
            RlMetricsSnapshotDto snap = rl.GetMetricsSnapshot();

            Assert.True(snap.TotalEpisodes >= 100, $"Expected full seeded dataset, found {snap.TotalEpisodes}");
            Assert.True(snap.PolicyVersion >= 9);

            // Re-merging identical episodes from seed-yogesh.jsonl must skip duplicates and not alter version/reward
            var seedEps = new List<SortEpisodeRecord>();
            foreach (string line in File.ReadLines(Path.Combine(seedDir, "episodes", "seed-yogesh.jsonl"), Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                SortEpisodeRecord? ep = JsonSerializer.Deserialize<SortEpisodeRecord>(line);
                if (ep is not null) seedEps.Add(ep);
            }

            RlMergeResult firstMerge = rl.MergeSharedEpisodes(seedEps, 1);
            Assert.Equal(0, firstMerge.NewEpisodesApplied);
            Assert.Equal(seedEps.Count, firstMerge.DuplicatesSkipped);
            Assert.Equal(snap.PolicyVersion, rl.GetMetricsSnapshot().PolicyVersion);
        }
        finally
        {
            try { Directory.Delete(freshRlDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task GitRlSyncServiceRoundTripsBetweenTwoNodesWithoutConflicts()
    {
        string? gitExe = GitRlSyncService.FindGitExecutable();
        if (gitExe is null) return;

        string root = Path.Combine(Path.GetTempPath(), "PrpwaGitSyncTest_" + Guid.NewGuid().ToString("N")[..8]);
        string bareRepo = Path.Combine(root, "origin.git");
        string seedInit = Path.Combine(root, "seed-init");
        string rlDirA = Path.Combine(root, "rl-a");
        string rlDirB = Path.Combine(root, "rl-b");
        string syncDirA = Path.Combine(root, "sync-a");
        string syncDirB = Path.Combine(root, "sync-b");
        string baselinePath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "assets", "empty_container_baseline.jpg");
        byte[] imgBytes = File.ReadAllBytes(baselinePath);

        static void RunGit(string exe, string cwd, string args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, args)
            {
                WorkingDirectory = cwd,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit();
            if (p.ExitCode != 0)
            {
                throw new InvalidOperationException($"git {args} failed: {p.StandardError.ReadToEnd()}");
            }
        }

        try
        {
            Directory.CreateDirectory(bareRepo);
            Directory.CreateDirectory(seedInit);
            RunGit(gitExe, bareRepo, "init --bare -b main");

            // Create initial main commit containing shared-rl/episodes/.gitkeep
            Directory.CreateDirectory(Path.Combine(seedInit, "shared-rl", "episodes"));
            File.WriteAllText(Path.Combine(seedInit, "shared-rl", "episodes", ".gitkeep"), string.Empty);
            RunGit(gitExe, seedInit, "init -b main");
            RunGit(gitExe, seedInit, "add .");
            RunGit(gitExe, seedInit, "-c user.name=Init -c user.email=init@local commit -m init");
            RunGit(gitExe, seedInit, $"remote add origin \"{bareRepo}\"");
            RunGit(gitExe, seedInit, "push origin main");

            var visionA = new EdgeImpulseVisionService(baselinePath);
            var visionB = new EdgeImpulseVisionService(baselinePath);
            var rlA = new SelfLearningRlEngine(visionA, rlDirA, null, "node-alpha");
            var rlB = new SelfLearningRlEngine(visionB, rlDirB, null, "node-beta");

            var syncA = new GitRlSyncService(rlA, syncDirA, Path.Combine(rlDirA, "git-sync-config.json"));
            var syncB = new GitRlSyncService(rlB, syncDirB, Path.Combine(rlDirB, "git-sync-config.json"));
            syncA.UpdateConfig(bareRepo, "main", true, "node-alpha");
            syncB.UpdateConfig(bareRepo, "main", true, "node-beta");

            // Node A sorts a dry item + syncs (pushes node-alpha.jsonl)
            (_, _, SortEpisodeRecord epA) = rlA.EvaluateAndStartEpisode(
                new SensorTelemetryDto { IrObjectPresent = true, RainAnalog = 4050, RainBaseline = 4050 }, imgBytes, "IR", "req-a1");
            rlA.CompleteAutoOutcome(new SortResultDto { RequestId = "req-a1", ExecutedClass = epA.ExecutedClass, Cleared = true });
            GitSyncResult resA1 = await syncA.SyncNowAsync();
            Assert.True(resA1.Ok, resA1.StatusMessage);
            Assert.True(resA1.Pushed, resA1.StatusMessage);

            // Node B sorts a wet item + syncs (pulls alpha + pushes node-beta.jsonl, zero conflict)
            (_, _, SortEpisodeRecord epB) = rlB.EvaluateAndStartEpisode(
                new SensorTelemetryDto { IrObjectPresent = true, RainIsWet = true, RainDigitalWet = true, RainAnalog = 1800, RainBaseline = 4050 }, imgBytes, "RAIN", "req-b1");
            rlB.CompleteAutoOutcome(new SortResultDto { RequestId = "req-b1", ExecutedClass = "WET", Cleared = true });
            GitSyncResult resB1 = await syncB.SyncNowAsync();
            Assert.True(resB1.Ok, resB1.StatusMessage);
            Assert.True(resB1.Pulled);
            Assert.True(resB1.Pushed);
            Assert.Equal(1, resB1.NewEpisodesMerged);

            // Node A syncs again -> receives Beta's wet episode
            GitSyncResult resA2 = await syncA.SyncNowAsync();
            Assert.True(resA2.Ok, resA2.StatusMessage);
            Assert.Equal(1, resA2.NewEpisodesMerged);
            Assert.Equal(2, rlA.GetMetricsSnapshot().TotalEpisodes);
            Assert.Equal(2, rlB.GetMetricsSnapshot().TotalEpisodes);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
