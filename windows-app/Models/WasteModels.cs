using System.Text.Json.Serialization;

namespace LiveCamHost.Models;

public enum WasteClass
{
    Dry = 0,
    Wet = 1,
    Metal = 2
}

public enum DecisionMode
{
    AutoRl = 0,
    ShadowRl = 1,
    SensorOnly = 2
}

public static class WasteClassExtensions
{
    public static string ToLabel(this WasteClass c) => c switch
    {
        WasteClass.Dry => "DRY",
        WasteClass.Wet => "WET",
        WasteClass.Metal => "METAL",
        _ => "DRY"
    };

    public static WasteClass ParseOrDefault(string? raw, WasteClass fallback = WasteClass.Dry)
    {
        string clean = (raw ?? string.Empty).Trim().ToUpperInvariant();
        return clean switch
        {
            "DRY" => WasteClass.Dry,
            "WET" => WasteClass.Wet,
            "METAL" or "EWASTE" or "E-WASTE" => WasteClass.Metal,
            _ => fallback
        };
    }
}

public sealed record ItemDetectionSummary(
    bool Detected,
    string StatusText,
    string DetailText);

public static class WasteDetectionHelper
{
    public static ItemDetectionSummary Evaluate(SensorTelemetryDto? sensors, VisionPredictionDto? vision)
    {
        SensorTelemetryDto s = sensors ?? new SensorTelemetryDto();
        var sources = new List<string>(4);
        if (s.MetalProxPresent || s.MetalSeen) sources.Add("Metal Prox");
        if (s.RainIsWet || s.RainDigitalWet) sources.Add("Rain Sensor");
        if (s.IrObjectPresent) sources.Add("IR Sensor");

        if (vision is not null)
        {
            bool localizedSmallItem = vision.HasRoi && vision.PeakLocalOccupancy >= 0.42 && vision.VisualChangeRatio >= 0.012;
            bool broadVisualChange = vision.VisualChangeRatio >= 0.12 && !vision.BaselineMismatchWarning;
            if (localizedSmallItem || broadVisualChange)
            {
                string region = string.IsNullOrWhiteSpace(vision.FocalRegion) ? "Frame" : vision.FocalRegion;
                double strength = vision.HasRoi
                    ? Math.Max(vision.VisualChangeRatio, vision.PeakLocalOccupancy)
                    : vision.VisualChangeRatio;
                sources.Add(vision.HasRoi
                    ? $"Camera ({region} • {strength:P0})"
                    : $"Camera ({vision.VisualChangeRatio:P0})");
            }
        }

        if (!string.Equals(s.WasteState, "IDLE", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(s.WasteState))
        {
            string why = sources.Count > 0 ? string.Join(" + ", sources) : s.WasteState;
            return new ItemDetectionSummary(true, "ITEM DETECTED", $"{s.WasteState} • {why}");
        }

        if (sources.Count > 0)
        {
            return new ItemDetectionSummary(true, "ITEM DETECTED", string.Join(" + ", sources));
        }

        if (vision is not null && vision.BaselineMismatchWarning)
        {
            return new ItemDetectionSummary(false, "NO ITEM DETECTED", "Baseline shifted — click 'Set Empty Baseline' when cup is empty");
        }

        return new ItemDetectionSummary(false, "NO ITEM DETECTED", "Bin empty — place item on plate");
    }
}

public sealed class SensorTelemetryDto
{
    [JsonPropertyName("ir")] public bool IrObjectPresent { get; set; }
    [JsonPropertyName("prox")] public bool MetalProxPresent { get; set; }
    [JsonPropertyName("rainAo")] public int RainAnalog { get; set; } = 4095;
    [JsonPropertyName("rainBase")] public int RainBaseline { get; set; } = 4095;
    [JsonPropertyName("rainDelta")] public int RainDropDelta { get; set; } = 200;
    [JsonPropertyName("rainDo")] public bool RainDigitalWet { get; set; }
    [JsonPropertyName("rainWet")] public bool RainIsWet { get; set; }
    [JsonPropertyName("lid")] public int LidAngle { get; set; } = 112;
    [JsonPropertyName("pos")] public long TurntablePos { get; set; }
    [JsonPropertyName("binDry")] public long BinDryPos { get; set; }
    [JsonPropertyName("binWet")] public long BinWetPos { get; set; } = 679;
    [JsonPropertyName("binMetal")] public long BinMetalPos { get; set; } = 1359;
    [JsonPropertyName("binOverlap")] public bool BinOverlap { get; set; }
    [JsonPropertyName("activeBin")] public string ActiveBin { get; set; } = "DRY";
    [JsonPropertyName("led")] public int ActiveLedIndex { get; set; } = -1;
    [JsonPropertyName("state")] public string WasteState { get; set; } = "IDLE";
    [JsonPropertyName("monitor")] public bool MonitorEnabled { get; set; }
    [JsonPropertyName("stations")] public int StationsConnected { get; set; }
    [JsonPropertyName("trigger")] public string Trigger { get; set; } = string.Empty;
    [JsonPropertyName("metalSeen")] public bool MetalSeen { get; set; }
    [JsonPropertyName("wetCount")] public int WetCount { get; set; }
    [JsonPropertyName("requestId")] public string RequestId { get; set; } = string.Empty;

    public static long WrappedBinDistance(long a, long b, long stepsPerRev = 2038)
    {
        long d = Math.Abs((a - b) % stepsPerRev);
        if (d > stepsPerRev / 2) d = stepsPerRev - d;
        return d;
    }

    public string? GetBinCollisionSummary(long minSeparation = 150)
    {
        bool dw = WrappedBinDistance(BinDryPos, BinWetPos) < minSeparation;
        bool dm = WrappedBinDistance(BinDryPos, BinMetalPos) < minSeparation;
        bool wm = WrappedBinDistance(BinWetPos, BinMetalPos) < minSeparation;
        if (dm) return $"DRY ({BinDryPos}) and METAL ({BinMetalPos}) point to the SAME dustbin!";
        if (dw) return $"DRY ({BinDryPos}) and WET ({BinWetPos}) point to the SAME dustbin!";
        if (wm) return $"WET ({BinWetPos}) and METAL ({BinMetalPos}) point to the SAME dustbin!";
        if (BinOverlap) return "Two dustbins overlap on the turntable — reset or recalibrate bin positions.";
        return null;
    }

    [JsonIgnore]
    public double WetDropRatio
    {
        get
        {
            int drop = Math.Max(0, RainBaseline - RainAnalog);
            int thresh = Math.Max(120, RainDropDelta);
            double analogRatio = Math.Clamp(drop / (thresh * 2.0), 0.0, 1.0);
            return RainDigitalWet ? Math.Max(analogRatio, 0.85) : analogRatio;
        }
    }
}

public sealed class SortResultDto
{
    [JsonPropertyName("requestId")] public string RequestId { get; set; } = string.Empty;
    [JsonPropertyName("executedClass")] public string ExecutedClass { get; set; } = "DRY";
    [JsonPropertyName("cleared")] public bool Cleared { get; set; } = true;
    [JsonPropertyName("postIr")] public bool PostIrPresent { get; set; }
    [JsonPropertyName("postRainWet")] public bool PostRainWet { get; set; }
    [JsonPropertyName("elapsedMs")] public int ElapsedMs { get; set; }
}

public sealed class VisionPredictionDto
{
    [JsonPropertyName("dryProb")] public double DryProb { get; set; }
    [JsonPropertyName("ewasteMetalProb")] public double EwasteMetalProb { get; set; }
    [JsonPropertyName("wetProb")] public double WetProb { get; set; }
    [JsonPropertyName("inferenceMs")] public int InferenceMs { get; set; }
    [JsonPropertyName("visualChangeRatio")] public double VisualChangeRatio { get; set; }
    [JsonPropertyName("wetSpecular")] public double WetSpecular { get; set; }
    [JsonPropertyName("metallicSheen")] public double MetallicSheen { get; set; }
    [JsonPropertyName("organicColor")] public double OrganicColor { get; set; }
    [JsonPropertyName("brightnessShift")] public double BrightnessShift { get; set; }
    [JsonPropertyName("hasRoi")] public bool HasRoi { get; set; }
    [JsonPropertyName("roiX")] public double RoiX { get; set; }
    [JsonPropertyName("roiY")] public double RoiY { get; set; }
    [JsonPropertyName("roiWidth")] public double RoiWidth { get; set; }
    [JsonPropertyName("roiHeight")] public double RoiHeight { get; set; }
    [JsonPropertyName("peakLocalOccupancy")] public double PeakLocalOccupancy { get; set; }
    [JsonPropertyName("focalRegion")] public string FocalRegion { get; set; } = "Full Frame";
    [JsonPropertyName("baselineMismatchWarning")] public bool BaselineMismatchWarning { get; set; }
    [JsonPropertyName("modelLoaded")] public bool ModelLoaded { get; set; }
    [JsonPropertyName("hasBaseline")] public bool HasBaseline { get; set; }
    [JsonPropertyName("note")] public string Note { get; set; } = string.Empty;
}

public sealed class RlDecisionDto
{
    [JsonPropertyName("action")] public string Action { get; set; } = "DRY";
    [JsonPropertyName("probs")] public double[] PolicyProbs { get; set; } = [0.34, 0.33, 0.33];
    [JsonPropertyName("qValues")] public double[] QValues { get; set; } = [0.0, 0.0, 0.0];
    [JsonPropertyName("confidence")] public double Confidence { get; set; }
    [JsonPropertyName("explorationUsed")] public bool ExplorationUsed { get; set; }
    [JsonPropertyName("reason")] public string Reason { get; set; } = string.Empty;
    [JsonPropertyName("features")] public double[] FeatureVector { get; set; } = new double[14];
}

public sealed class SortEpisodeRecord
{
    [JsonPropertyName("episodeId")] public string EpisodeId { get; set; } = string.Empty;
    [JsonPropertyName("originNodeId")] public string? OriginNodeId { get; set; }
    [JsonPropertyName("requestId")] public string RequestId { get; set; } = string.Empty;
    [JsonPropertyName("timestampUtc")] public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    [JsonPropertyName("triggerSource")] public string TriggerSource { get; set; } = "SENSOR";
    [JsonPropertyName("sensors")] public SensorTelemetryDto Sensors { get; set; } = new();
    [JsonPropertyName("vision")] public VisionPredictionDto Vision { get; set; } = new();
    [JsonPropertyName("featureVector")] public double[] FeatureVector { get; set; } = new double[14];
    [JsonPropertyName("policyProbs")] public double[] PolicyProbs { get; set; } = [0.34, 0.33, 0.33];
    [JsonPropertyName("predictedClass")] public string PredictedClass { get; set; } = "DRY";
    [JsonPropertyName("executedClass")] public string ExecutedClass { get; set; } = "DRY";
    [JsonPropertyName("decisionReason")] public string DecisionReason { get; set; } = string.Empty;
    [JsonPropertyName("autoReward")] public double AutoReward { get; set; }
    [JsonPropertyName("humanFeedback")] public string? HumanFeedback { get; set; }
    [JsonPropertyName("trueClass")] public string? TrueClass { get; set; }
    [JsonPropertyName("netReward")] public double NetReward { get; set; }
    [JsonPropertyName("outcomeCompleted")] public bool OutcomeCompleted { get; set; }
    [JsonPropertyName("cleared")] public bool Cleared { get; set; } = true;
    [JsonPropertyName("snapshotThumbB64")] public string? SnapshotThumbB64 { get; set; }
    [JsonPropertyName("policyVersion")] public int PolicyVersion { get; set; }
}

public sealed class RlMetricsSnapshotDto
{
    [JsonPropertyName("policyVersion")] public int PolicyVersion { get; set; }
    [JsonPropertyName("totalEpisodes")] public int TotalEpisodes { get; set; }
    [JsonPropertyName("verifiedEpisodes")] public int VerifiedEpisodes { get; set; }
    [JsonPropertyName("correctEpisodes")] public int CorrectEpisodes { get; set; }
    [JsonPropertyName("accuracyPercent")] public double AccuracyPercent { get; set; }
    [JsonPropertyName("cumulativeReward")] public double CumulativeReward { get; set; }
    [JsonPropertyName("movingAvgReward")] public double MovingAvgReward { get; set; }
    [JsonPropertyName("epsilon")] public double Epsilon { get; set; }
    [JsonPropertyName("learningRate")] public double LearningRate { get; set; }
    [JsonPropertyName("mode")] public string Mode { get; set; } = "AutoRl";
    [JsonPropertyName("hasBaselineImage")] public bool HasBaselineImage { get; set; }
    [JsonPropertyName("classCounts")] public int[] ClassCounts { get; set; } = [0, 0, 0];
    [JsonPropertyName("recentRewards")] public List<double> RecentRewards { get; set; } = [];
    [JsonPropertyName("featureNames")] public string[] FeatureNames { get; set; } = [];
    [JsonPropertyName("dryWeights")] public double[] DryWeights { get; set; } = [];
    [JsonPropertyName("wetWeights")] public double[] WetWeights { get; set; } = [];
    [JsonPropertyName("metalWeights")] public double[] MetalWeights { get; set; } = [];
}

public sealed record SerialMonitorEntry(DateTime Timestamp, string Channel, string Message)
{
    public string FormattedLine => $"[{Timestamp:HH:mm:ss.fff}] [{Channel,-8}] {Message}";

    public bool MatchesFilter(string? filterText)
    {
        if (string.IsNullOrWhiteSpace(filterText)) return true;
        string needle = filterText.Trim();
        return Channel.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
               Message.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }
}

public enum SerialCommandKind
{
    None = 0,
    Help,
    Status,
    Clear,
    SortNow,
    RainBaseline,
    ToggleMonitor,
    SetMonitor,
    Jog,
    SaveBin,
    GotoBin,
    SetLid,
    ResetBins,
    RawWasteJson,
    RawAscii
}

public sealed record SerialCommandAction(SerialCommandKind Kind, int IntArg = 0, bool BoolArg = false, string TextArg = "");

public static class SerialMonitorCommandParser
{
    public static SerialCommandAction Parse(string? rawInput)
    {
        string trimmed = (rawInput ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed)) return new SerialCommandAction(SerialCommandKind.None);

        if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
        {
            return new SerialCommandAction(SerialCommandKind.RawWasteJson, TextArg: trimmed);
        }

        if (trimmed.StartsWith("raw ", StringComparison.OrdinalIgnoreCase))
        {
            string rest = trimmed[4..].Trim();
            return rest.Length > 0
                ? new SerialCommandAction(SerialCommandKind.RawAscii, TextArg: rest)
                : new SerialCommandAction(SerialCommandKind.None);
        }

        string lower = trimmed.ToLowerInvariant();
        if (lower.StartsWith("jog ", StringComparison.Ordinal) &&
            int.TryParse(lower[4..].Trim(), out int jogSteps) && jogSteps != 0)
        {
            return new SerialCommandAction(SerialCommandKind.Jog, IntArg: jogSteps);
        }

        return lower switch
        {
            "h" or "help" or "?" => new SerialCommandAction(SerialCommandKind.Help),
            "p" or "status" or "stat" => new SerialCommandAction(SerialCommandKind.Status),
            "cls" or "clear" => new SerialCommandAction(SerialCommandKind.Clear),
            "s" or "sort" => new SerialCommandAction(SerialCommandKind.SortNow),
            "b" or "base" or "rainbase" or "rain_base" => new SerialCommandAction(SerialCommandKind.RainBaseline),
            "m" or "mon" or "monitor" => new SerialCommandAction(SerialCommandKind.ToggleMonitor),
            "mon on" or "monitor on" => new SerialCommandAction(SerialCommandKind.SetMonitor, BoolArg: true),
            "mon off" or "monitor off" => new SerialCommandAction(SerialCommandKind.SetMonitor, BoolArg: false),
            "a" => new SerialCommandAction(SerialCommandKind.Jog, IntArg: -10),
            "d" => new SerialCommandAction(SerialCommandKind.Jog, IntArg: 10),
            "z" => new SerialCommandAction(SerialCommandKind.Jog, IntArg: -1),
            "c" => new SerialCommandAction(SerialCommandKind.Jog, IntArg: 1),
            "1" or "save dry" => new SerialCommandAction(SerialCommandKind.SaveBin, IntArg: 0),
            "2" or "save wet" => new SerialCommandAction(SerialCommandKind.SaveBin, IntArg: 1),
            "3" or "save metal" => new SerialCommandAction(SerialCommandKind.SaveBin, IntArg: 2),
            "q" or "dry" or "go dry" => new SerialCommandAction(SerialCommandKind.GotoBin, IntArg: 0),
            "w" or "wet" or "go wet" => new SerialCommandAction(SerialCommandKind.GotoBin, IntArg: 1),
            "e" or "metal" or "go metal" => new SerialCommandAction(SerialCommandKind.GotoBin, IntArg: 2),
            "o" or "open" => new SerialCommandAction(SerialCommandKind.SetLid, BoolArg: true),
            "l" or "close" => new SerialCommandAction(SerialCommandKind.SetLid, BoolArg: false),
            "r" or "reset" or "reset bins" => new SerialCommandAction(SerialCommandKind.ResetBins),
            _ => new SerialCommandAction(SerialCommandKind.RawAscii, TextArg: trimmed)
        };
    }
}

public sealed class GitSyncConfig
{
    [JsonPropertyName("repoUrl")] public string RepoUrl { get; set; } = string.Empty;
    [JsonPropertyName("branch")] public string Branch { get; set; } = "main";
    [JsonPropertyName("nodeId")] public string NodeId { get; set; } = string.Empty;
    [JsonPropertyName("autoSyncOnStartup")] public bool AutoSyncOnStartup { get; set; } = true;
}

public sealed record RlMergeResult(
    int TotalPulled,
    int NewEpisodesApplied,
    int FeedbackUpdatesApplied,
    int DuplicatesSkipped,
    int ContributorFilesLoaded);

public sealed record GitSyncResult(
    bool Ok,
    bool Pulled,
    bool Pushed,
    int TotalRemoteEpisodes,
    int NewEpisodesMerged,
    int FeedbackUpdatesMerged,
    int ContributorCount,
    string StatusMessage);
