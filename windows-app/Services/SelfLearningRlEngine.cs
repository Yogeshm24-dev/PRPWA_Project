using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LiveCamHost.Models;

namespace LiveCamHost.Services;

/// <summary>
/// Multimodal Contextual Actor-Critic Reinforcement Learning Engine.
/// Fuses live ESP32 hardware sensors (IR, inductive prox, rain AO/DO) with Edge Impulse CNN
/// visual probabilities and empty-container visual diff cues, and continuously trains its policy
/// and value networks via automatic sensor rewards and operator feedback (+1 / -1 corrections).
/// </summary>
public sealed class SelfLearningRlEngine
{
    public const int FeatureCount = 14;
    public const int ClassCount = 3;

    public static readonly string[] FeatureNames =
    [
        "CNN P(Dry)",
        "CNN P(Metal/Ewaste)",
        "CNN P(Wet)",
        "Metal Prox Sensor",
        "Rain AO Wetness",
        "Rain DO Wet",
        "IR Object Sensor",
        "Visual Occupancy Diff",
        "Wet Specular Glare",
        "Metallic Edge Sheen",
        "Organic Colorfulness",
        "Brightness Shift",
        "CNN Confidence Margin",
        "Bias"
    ];

    private sealed class PersistedPolicyState
    {
        [JsonPropertyName("policyVersion")] public int PolicyVersion { get; set; } = 1;
        [JsonPropertyName("learningRate")] public double LearningRate { get; set; } = 0.14;
        [JsonPropertyName("epsilon")] public double Epsilon { get; set; } = 0.08;
        [JsonPropertyName("cumulativeReward")] public double CumulativeReward { get; set; }
        [JsonPropertyName("verifiedEpisodes")] public int VerifiedEpisodes { get; set; }
        [JsonPropertyName("correctEpisodes")] public int CorrectEpisodes { get; set; }
        [JsonPropertyName("classCounts")] public int[] ClassCounts { get; set; } = [0, 0, 0];
        [JsonPropertyName("actorWeights")] public double[][] ActorWeights { get; set; } = [];
        [JsonPropertyName("qWeights")] public double[][] QWeights { get; set; } = [];
        [JsonPropertyName("valueBaselineWeights")] public double[] ValueBaselineWeights { get; set; } = new double[FeatureCount];
        [JsonPropertyName("trainedEpisodeRevs")] public Dictionary<string, string>? TrainedEpisodeRevs { get; set; }
    }

    private readonly EdgeImpulseVisionService _vision;
    private readonly string _storageDir;
    private readonly string _policyPath;
    private readonly string _replayPath;
    private readonly string _ownShardPath;
    private readonly object _lock = new();
    private readonly Random _rng = new();
    private string _localNodeId;

    private double[][] _actorW = CreatePriorActorWeights();
    private double[][] _qW = CreatePriorActorWeights();
    private double[] _valueW = new double[FeatureCount];
    private readonly List<SortEpisodeRecord> _episodes = [];
    private readonly Dictionary<string, SortEpisodeRecord> _ownShardById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _trainedEpisodeRevs = new(StringComparer.Ordinal);

    private int _policyVersion = 1;
    private double _learningRate = 0.14;
    private double _epsilon = 0.08;
    private double _cumulativeReward;
    private int _verifiedEpisodes;
    private int _correctEpisodes;
    private int[] _classCounts = [0, 0, 0];

    public DecisionMode Mode { get; set; } = DecisionMode.AutoRl;
    public string LocalNodeId => _localNodeId;

    public event Action? StateChanged;
    public event Action<string>? LogMessage;

    public SelfLearningRlEngine(
        EdgeImpulseVisionService vision,
        string? storageDir = null,
        string? seedDir = null,
        string? localNodeId = null)
    {
        _vision = vision;
        _localNodeId = SanitizeNodeId(localNodeId);
        _storageDir = storageDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PRPWA",
            "rl-model");
        Directory.CreateDirectory(_storageDir);
        _policyPath = Path.Combine(_storageDir, "policy.json");
        _replayPath = Path.Combine(_storageDir, "replay.jsonl");
        _ownShardPath = Path.Combine(_storageDir, "local-shard.jsonl");
        TrySeedFromBundle(seedDir);
        LoadFromDisk();
    }

    public void SetLocalNodeId(string nodeId)
    {
        string clean = SanitizeNodeId(nodeId);
        lock (_lock)
        {
            _localNodeId = clean;
        }
    }

    public string StorageDirectory => _storageDir;

    public string PersistentBaselinePath => Path.Combine(_storageDir, "baseline.jpg");

    public bool CaptureBaselineFrame(byte[] jpegBytes)
    {
        if (!_vision.SetBaselineJpeg(jpegBytes)) return false;
        try
        {
            File.WriteAllBytes(PersistentBaselinePath, jpegBytes);
        }
        catch
        {
            // Keep in-memory baseline even if disk write fails.
        }
        StateChanged?.Invoke();
        LogMessage?.Invoke("[Vision] Captured new empty-container visual baseline.");
        return true;
    }

    public RlDecisionDto PreviewClassify(SensorTelemetryDto sensors, VisionPredictionDto vision)
    {
        double[] features = BuildFeatureVector(sensors, vision);
        lock (_lock)
        {
            return EvaluatePolicyLocked(sensors, vision, features, allowExplore: false, out _);
        }
    }

    public (RlDecisionDto Decision, VisionPredictionDto Vision, SortEpisodeRecord Episode) EvaluateAndStartEpisode(
        SensorTelemetryDto sensors,
        byte[]? jpegFrame,
        string triggerSource,
        string? requestId = null)
    {
        VisionPredictionDto vision = _vision.AnalyzeFrame(jpegFrame);
        double[] features = BuildFeatureVector(sensors, vision);

        lock (_lock)
        {
            RlDecisionDto decision = EvaluatePolicyLocked(sensors, vision, features, allowExplore: true, out int policyBest);
            int chosenIdx = (int)WasteClassExtensions.ParseOrDefault(decision.Action);

            string epId = $"ep-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{_localNodeId}-{_episodes.Count + 1}";
            var ep = new SortEpisodeRecord
            {
                EpisodeId = epId,
                OriginNodeId = _localNodeId,
                RequestId = requestId ?? epId,
                TimestampUtc = DateTimeOffset.UtcNow,
                TriggerSource = string.IsNullOrWhiteSpace(triggerSource) ? "AUTO" : triggerSource,
                Sensors = CloneSensors(sensors),
                Vision = vision,
                FeatureVector = decision.FeatureVector,
                PolicyProbs = decision.PolicyProbs,
                PredictedClass = ((WasteClass)policyBest).ToLabel(),
                ExecutedClass = decision.Action,
                DecisionReason = decision.Reason,
                SnapshotThumbB64 = EdgeImpulseVisionService.BuildBase64Thumbnail(jpegFrame),
                PolicyVersion = _policyVersion
            };

            _episodes.Insert(0, ep);
            if (_episodes.Count > 500)
            {
                _episodes.RemoveRange(500, _episodes.Count - 500);
            }
            _ownShardById[ep.EpisodeId] = ep;
            _trainedEpisodeRevs[ep.EpisodeId] = "OPEN";
            _classCounts[chosenIdx]++;

            StateChanged?.Invoke();
            return (decision, vision, ep);
        }
    }

    private RlDecisionDto EvaluatePolicyLocked(
        SensorTelemetryDto sensors,
        VisionPredictionDto vision,
        double[] features,
        bool allowExplore,
        out int policyBest)
    {
        double[] logits = new double[ClassCount];
        double[] qVals = new double[ClassCount];
        for (int c = 0; c < ClassCount; c++)
        {
            logits[c] = Dot(_actorW[c], features);
            qVals[c] = Dot(_qW[c], features);
        }

        double[] probs = Softmax(logits);
        policyBest = ArgMax(probs);
        int sensorRuleClass = ComputeSensorRuleClass(sensors);

        int chosenIdx = policyBest;
        bool explored = false;
        string reason;

        if (Mode == DecisionMode.SensorOnly)
        {
            chosenIdx = sensorRuleClass;
            reason = $"Sensor-Only mode -> {((WasteClass)chosenIdx).ToLabel()}";
        }
        else if (Mode == DecisionMode.ShadowRl)
        {
            chosenIdx = sensorRuleClass;
            reason = $"Shadow RL (Sensor primary: {((WasteClass)chosenIdx).ToLabel()} | AI predicted: {((WasteClass)policyBest).ToLabel()} {probs[policyBest]:P0})";
        }
        else
        {
            bool metalHardSignal = sensors.MetalProxPresent ||
                                   sensors.MetalSeen ||
                                   string.Equals(sensors.Trigger, "PROX", StringComparison.OrdinalIgnoreCase);
            bool strongWetSignal = sensors.RainIsWet ||
                                   sensors.RainDigitalWet ||
                                   sensors.WetCount >= 3 ||
                                   sensors.WetDropRatio >= 0.72 ||
                                   string.Equals(sensors.Trigger, "RAIN", StringComparison.OrdinalIgnoreCase);

            if (metalHardSignal)
            {
                chosenIdx = (int)WasteClass.Metal;
                double proxConf = Math.Max(0.92, probs[chosenIdx]);
                reason = $"Multimodal AI+Sensor Fusion: Inductive Metal Prox ({proxConf:P0})";
            }
            else if (strongWetSignal)
            {
                chosenIdx = (int)WasteClass.Wet;
                double wetConf = Math.Max(0.88, probs[chosenIdx]);
                reason = $"Multimodal AI+Sensor Fusion: Moisture Sensor ({wetConf:P0})";
            }
            else if (allowExplore && probs[policyBest] < 0.76 && _rng.NextDouble() < _epsilon)
            {
                int alt = _rng.Next(0, 2);
                if (vision.EwasteMetalProb > 0.35) alt = _rng.Next(0, ClassCount);
                chosenIdx = alt;
                explored = chosenIdx != policyBest;
                reason = explored
                    ? $"RL Exploration ({probs[chosenIdx]:P0}) — learning from feedback"
                    : $"RL Policy Decision ({probs[chosenIdx]:P0})";
            }
            else
            {
                chosenIdx = policyBest;
                string roiTag = vision.HasRoi ? $" • ROI[{vision.FocalRegion}]" : string.Empty;
                reason = $"RL Policy + Vision ({probs[chosenIdx]:P0}){roiTag} • CNN[{vision.DryProb:P0}/{vision.WetProb:P0}/{vision.EwasteMetalProb:P0}]";
            }
        }

        return new RlDecisionDto
        {
            Action = ((WasteClass)chosenIdx).ToLabel(),
            PolicyProbs = probs.Select(p => Math.Round(p, 4)).ToArray(),
            QValues = qVals.Select(q => Math.Round(q, 4)).ToArray(),
            Confidence = Math.Round(probs[chosenIdx], 4),
            ExplorationUsed = explored,
            Reason = reason,
            FeatureVector = features.Select(f => Math.Round(f, 4)).ToArray()
        };
    }

    public SortEpisodeRecord? CompleteAutoOutcome(SortResultDto result)
    {
        SortEpisodeRecord? target;
        lock (_lock)
        {
            target = _episodes.FirstOrDefault(e => e.RequestId == result.RequestId)
                     ?? _episodes.FirstOrDefault(e => !e.OutcomeCompleted);
            if (target is null) return null;

            target.OutcomeCompleted = true;
            target.Cleared = result.Cleared;
            target.ExecutedClass = WasteClassExtensions.ParseOrDefault(result.ExecutedClass).ToLabel();

            WasteClass executed = WasteClassExtensions.ParseOrDefault(target.ExecutedClass);
            int executedIdx = (int)executed;

            // Automatic intrinsic RL reward from post-drop hardware checks + sensor-vision agreement
            double reward = result.Cleared ? 0.45 : -0.45;
            if ((executed == WasteClass.Metal && (target.Sensors.MetalProxPresent || target.Sensors.MetalSeen)) ||
                (executed == WasteClass.Wet && (target.Sensors.RainIsWet || target.Sensors.RainDigitalWet || target.Sensors.WetCount >= 3)) ||
                (executed == WasteClass.Dry && !target.Sensors.MetalProxPresent && !target.Sensors.RainIsWet && target.Vision.DryProb >= 0.45))
            {
                reward += 0.25;
            }
            if (!result.Cleared)
            {
                reward -= 0.15;
            }

            target.AutoReward = Math.Round(reward, 3);
            if (target.HumanFeedback is null)
            {
                target.NetReward = target.AutoReward;
                _cumulativeReward += reward;
                ApplyPolicyGradientUpdateLocked(target.FeatureVector, executedIdx, reward, supervisedTargetIdx: null, weightScale: 0.45);
                DecayEpsilonLocked();
            }
            _trainedEpisodeRevs[target.EpisodeId] = ComputeEpisodeRevision(target);
            if (string.IsNullOrWhiteSpace(target.OriginNodeId))
            {
                target.OriginNodeId = _localNodeId;
            }
            _ownShardById[target.EpisodeId] = target;
            SaveStateLocked();
        }

        StateChanged?.Invoke();
        return target;
    }

    public SortEpisodeRecord? ApplyHumanFeedback(string episodeId, bool isCorrect, WasteClass? correctedClass = null)
    {
        SortEpisodeRecord? ep;
        lock (_lock)
        {
            ep = _episodes.FirstOrDefault(e => e.EpisodeId == episodeId) ?? _episodes.FirstOrDefault();
            if (ep is null) return null;

            WasteClass executed = WasteClassExtensions.ParseOrDefault(ep.ExecutedClass);
            WasteClass truth = isCorrect ? executed : (correctedClass ?? executed);
            bool previouslyVerified = ep.HumanFeedback is not null;

            if (!previouslyVerified)
            {
                _verifiedEpisodes++;
                if (isCorrect) _correctEpisodes++;
            }
            else
            {
                bool wasCorrect = ep.HumanFeedback == "CORRECT";
                if (wasCorrect && !isCorrect) _correctEpisodes = Math.Max(0, _correctEpisodes - 1);
                else if (!wasCorrect && isCorrect) _correctEpisodes++;
            }

            double deltaFromPrev = ep.HumanFeedback is null ? ep.AutoReward : ep.NetReward;
            _cumulativeReward -= deltaFromPrev;

            double humanReward = isCorrect ? 1.0 : -1.0;
            ep.HumanFeedback = isCorrect ? "CORRECT" : "CORRECTED";
            ep.TrueClass = truth.ToLabel();
            ep.NetReward = humanReward;
            _cumulativeReward += humanReward;

            // Direct reinforcement update (+ prioritized experience replay if corrected)
            if (isCorrect)
            {
                ApplyPolicyGradientUpdateLocked(ep.FeatureVector, (int)executed, +1.0, (int)executed, weightScale: 1.0);
                RunReplayEpochLocked(8);
            }
            else
            {
                ApplyPolicyGradientUpdateLocked(ep.FeatureVector, (int)executed, -1.0, (int)truth, weightScale: 1.35);
                RunReplayEpochLocked(16);
            }

            _policyVersion++;
            DecayEpsilonLocked();
            _trainedEpisodeRevs[ep.EpisodeId] = ComputeEpisodeRevision(ep);
            if (string.IsNullOrWhiteSpace(ep.OriginNodeId))
            {
                ep.OriginNodeId = _localNodeId;
            }
            _ownShardById[ep.EpisodeId] = ep;
            SaveStateLocked();
        }

        LogMessage?.Invoke(isCorrect
            ? $"[RL Train] +1.0 reward confirmed for '{ep.ExecutedClass}' -> Policy v{_policyVersion}"
            : $"[RL Train] Corrected '{ep.ExecutedClass}' -> '{ep.TrueClass}' (-1.0/+1.5 update, Replay x16) -> Policy v{_policyVersion}");
        StateChanged?.Invoke();
        return ep;
    }

    public int TriggerManualReplayTraining(int batchSteps = 25)
    {
        int updates;
        lock (_lock)
        {
            updates = RunReplayEpochLocked(batchSteps);
            if (updates > 0)
            {
                _policyVersion++;
                SaveStateLocked();
            }
        }
        LogMessage?.Invoke($"[RL Train] Completed {updates} prioritized replay gradient updates (Policy v{_policyVersion}).");
        StateChanged?.Invoke();
        return updates;
    }

    public void ResetPolicyToPriors()
    {
        lock (_lock)
        {
            _actorW = CreatePriorActorWeights();
            _qW = CreatePriorActorWeights();
            _valueW = new double[FeatureCount];
            _episodes.Clear();
            _ownShardById.Clear();
            _trainedEpisodeRevs.Clear();
            _policyVersion = 1;
            _learningRate = 0.14;
            _epsilon = 0.08;
            _cumulativeReward = 0;
            _verifiedEpisodes = 0;
            _correctEpisodes = 0;
            _classCounts = [0, 0, 0];
            try
            {
                if (File.Exists(_replayPath)) File.Delete(_replayPath);
                if (File.Exists(_policyPath)) File.Delete(_policyPath);
                if (File.Exists(_ownShardPath)) File.Delete(_ownShardPath);
            }
            catch { }
            SaveStateLocked();
        }
        LogMessage?.Invoke("[RL Model] Reset RL weights and replay history to clean multimodal priors.");
        StateChanged?.Invoke();
    }

    public RlMetricsSnapshotDto GetMetricsSnapshot()
    {
        lock (_lock)
        {
            double acc;
            if (_verifiedEpisodes > 0)
            {
                acc = (_correctEpisodes * 100.0) / _verifiedEpisodes;
            }
            else if (_episodes.Count > 0)
            {
                int positive = _episodes.Count(e => e.NetReward > 0);
                acc = (positive * 100.0) / _episodes.Count;
            }
            else
            {
                acc = 0.0;
            }

            var recentRewards = _episodes
                .Take(24)
                .Reverse()
                .Select(e => Math.Round(e.NetReward, 2))
                .ToList();

            double movingAvg = recentRewards.Count > 0 ? Math.Round(recentRewards.Average(), 3) : 0.0;

            return new RlMetricsSnapshotDto
            {
                PolicyVersion = _policyVersion,
                TotalEpisodes = _episodes.Count,
                VerifiedEpisodes = _verifiedEpisodes,
                CorrectEpisodes = _correctEpisodes,
                AccuracyPercent = Math.Round(acc, 1),
                CumulativeReward = Math.Round(_cumulativeReward, 2),
                MovingAvgReward = movingAvg,
                Epsilon = Math.Round(_epsilon, 3),
                LearningRate = Math.Round(_learningRate, 4),
                Mode = Mode.ToString(),
                HasBaselineImage = _vision.HasBaselineImage,
                ClassCounts = (int[])_classCounts.Clone(),
                RecentRewards = recentRewards,
                FeatureNames = FeatureNames,
                DryWeights = _actorW[0].Select(w => Math.Round(w, 3)).ToArray(),
                WetWeights = _actorW[1].Select(w => Math.Round(w, 3)).ToArray(),
                MetalWeights = _actorW[2].Select(w => Math.Round(w, 3)).ToArray()
            };
        }
    }

    public IReadOnlyList<SortEpisodeRecord> GetRecentEpisodes(int maxCount = 20)
    {
        lock (_lock)
        {
            return _episodes.Take(maxCount).ToList();
        }
    }

    public static double[] BuildFeatureVector(SensorTelemetryDto s, VisionPredictionDto v)
    {
        double pMax = Math.Max(v.DryProb, Math.Max(v.WetProb, v.EwasteMetalProb));
        double pSum = v.DryProb + v.WetProb + v.EwasteMetalProb;
        double pSecond = Math.Max(0.0, pSum - pMax - Math.Min(v.DryProb, Math.Min(v.WetProb, v.EwasteMetalProb)));
        double margin = Math.Clamp(pMax - pSecond, 0.0, 1.0);

        return
        [
            Math.Clamp(v.DryProb, 0.0, 1.0),
            Math.Clamp(v.EwasteMetalProb, 0.0, 1.0),
            Math.Clamp(v.WetProb, 0.0, 1.0),
            (s.MetalProxPresent || s.MetalSeen) ? 1.0 : 0.0,
            s.WetDropRatio,
            s.RainDigitalWet ? 1.0 : 0.0,
            s.IrObjectPresent ? 1.0 : 0.0,
            Math.Clamp(Math.Max(v.VisualChangeRatio, v.HasRoi ? v.PeakLocalOccupancy * 0.78 : 0.0), 0.0, 1.0),
            Math.Clamp(v.WetSpecular, 0.0, 1.0),
            Math.Clamp(v.MetallicSheen, 0.0, 1.0),
            Math.Clamp(v.OrganicColor, 0.0, 1.0),
            Math.Clamp(v.BrightnessShift, -1.0, 1.0),
            margin,
            1.0 // Bias
        ];
    }

    private static int ComputeSensorRuleClass(SensorTelemetryDto s)
    {
        if (s.MetalProxPresent || s.MetalSeen) return (int)WasteClass.Metal;
        if (s.RainIsWet || s.RainDigitalWet || s.WetCount >= 3 || s.WetDropRatio >= 0.50) return (int)WasteClass.Wet;
        return (int)WasteClass.Dry;
    }

    private int RunReplayEpochLocked(int steps)
    {
        if (_episodes.Count == 0) return 0;
        var candidates = _episodes
            .Where(e => e.HumanFeedback is not null || e.OutcomeCompleted)
            .ToList();
        if (candidates.Count == 0) return 0;

        int updated = 0;
        for (int i = 0; i < steps; i++)
        {
            // Bias replay sampling toward human-corrected episodes (prioritized replay)
            SortEpisodeRecord sample;
            var corrected = candidates.Where(e => e.HumanFeedback == "CORRECTED").ToList();
            if (corrected.Count > 0 && _rng.NextDouble() < 0.65)
            {
                sample = corrected[_rng.Next(corrected.Count)];
            }
            else
            {
                sample = candidates[_rng.Next(candidates.Count)];
            }

            int executedIdx = (int)WasteClassExtensions.ParseOrDefault(sample.ExecutedClass);
            int? truthIdx = !string.IsNullOrEmpty(sample.TrueClass)
                ? (int)WasteClassExtensions.ParseOrDefault(sample.TrueClass)
                : null;
            double reward = sample.HumanFeedback is not null ? sample.NetReward : sample.AutoReward;
            ApplyPolicyGradientUpdateLocked(sample.FeatureVector, executedIdx, reward, truthIdx, weightScale: 0.35);
            updated++;
        }
        return updated;
    }

    private void ApplyPolicyGradientUpdateLocked(
        double[] features,
        int actionIdx,
        double reward,
        int? supervisedTargetIdx,
        double weightScale)
    {
        if (features.Length != FeatureCount) return;

        double lr = _learningRate * weightScale;
        double baseline = Dot(_valueW, features);
        double advantage = reward - baseline;

        // 1) Update Baseline Value function V(s)
        for (int j = 0; j < FeatureCount; j++)
        {
            _valueW[j] = ClampWeight(_valueW[j] + 0.08 * advantage * features[j]);
        }

        // 2) Update Q-value head Q(s, a)
        double qPred = Dot(_qW[actionIdx], features);
        double tdErr = reward - qPred;
        for (int j = 0; j < FeatureCount; j++)
        {
            _qW[actionIdx][j] = ClampWeight(_qW[actionIdx][j] + lr * 0.6 * tdErr * features[j]);
        }

        // 3) Policy Gradient Actor update + optional supervised correction
        double[] logits = new double[ClassCount];
        for (int c = 0; c < ClassCount; c++) logits[c] = Dot(_actorW[c], features);
        double[] probs = Softmax(logits);

        for (int c = 0; c < ClassCount; c++)
        {
            double pgGrad = (c == actionIdx ? (1.0 - probs[c]) : -probs[c]) * advantage;
            double supGrad = 0.0;
            if (supervisedTargetIdx.HasValue)
            {
                int t = supervisedTargetIdx.Value;
                supGrad = (c == t ? (1.0 - probs[c]) : -probs[c]) * 1.25;
            }

            for (int j = 0; j < FeatureCount; j++)
            {
                double delta = lr * (pgGrad + supGrad) * features[j] - (0.0015 * _actorW[c][j]);
                _actorW[c][j] = ClampWeight(_actorW[c][j] + delta);
            }
        }
    }

    private void DecayEpsilonLocked()
    {
        _epsilon = Math.Max(0.02, _epsilon * 0.985);
        _learningRate = Math.Max(0.04, _learningRate * 0.996);
    }

    private void TrySeedFromBundle(string? seedDir)
    {
        if (string.IsNullOrWhiteSpace(seedDir) || !Directory.Exists(seedDir)) return;
        try
        {
            string seedPolicy = Path.Combine(seedDir, "seed-policy.json");
            if (!File.Exists(_policyPath) && File.Exists(seedPolicy))
            {
                File.Copy(seedPolicy, _policyPath, overwrite: false);
            }

            string episodesDir = Path.Combine(seedDir, "episodes");
            if (!File.Exists(_replayPath) && Directory.Exists(episodesDir))
            {
                var allSeeded = new List<SortEpisodeRecord>();
                foreach (string file in Directory.EnumerateFiles(episodesDir, "*.jsonl").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    ReadJsonlInto(file, allSeeded);
                }

                if (allSeeded.Count > 0)
                {
                    var sb = new StringBuilder();
                    foreach (SortEpisodeRecord ep in allSeeded
                        .GroupBy(e => e.EpisodeId, StringComparer.Ordinal)
                        .Select(g => g.First())
                        .OrderBy(e => e.TimestampUtc))
                    {
                        sb.AppendLine(JsonSerializer.Serialize(ep));
                    }
                    File.WriteAllText(_replayPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
            }
        }
        catch
        {
            // Continue cleanly with prior policy if seed copy fails.
        }
    }

    public IReadOnlyList<SortEpisodeRecord> ExportNodeShardEpisodes()
    {
        lock (_lock)
        {
            return _ownShardById.Values
                .Where(e => !string.IsNullOrWhiteSpace(e.EpisodeId) && e.OutcomeCompleted)
                .OrderBy(e => e.TimestampUtc)
                .ToList();
        }
    }

    public RlMergeResult MergeSharedEpisodes(IEnumerable<SortEpisodeRecord> incomingEpisodes, int contributorFilesLoaded = 1)
    {
        // Keep highest-priority revision per EpisodeId from incoming batch (verified/corrected wins over open/auto)
        var bestById = new Dictionary<string, SortEpisodeRecord>(StringComparer.Ordinal);
        int rawTotal = 0;
        foreach (SortEpisodeRecord ep in incomingEpisodes)
        {
            rawTotal++;
            if (string.IsNullOrWhiteSpace(ep.EpisodeId) || ep.FeatureVector.Length != FeatureCount) continue;
            if (!bestById.TryGetValue(ep.EpisodeId, out SortEpisodeRecord? cur) ||
                RevisionRank(ep) > RevisionRank(cur))
            {
                bestById[ep.EpisodeId] = ep;
            }
        }

        int newCount = 0;
        int feedbackCount = 0;
        int skipped = 0;

        lock (_lock)
        {
            foreach (SortEpisodeRecord ep in bestById.Values.OrderBy(e => e.TimestampUtc))
            {
                string incomingRev = ComputeEpisodeRevision(ep);
                _trainedEpisodeRevs.TryGetValue(ep.EpisodeId, out string? existingRev);

                if (existingRev is null)
                {
                    int executedIdx = (int)WasteClassExtensions.ParseOrDefault(ep.ExecutedClass);
                    if (ep.HumanFeedback is not null)
                    {
                        bool ok = ep.HumanFeedback == "CORRECT";
                        int truthIdx = (int)WasteClassExtensions.ParseOrDefault(ep.TrueClass ?? ep.ExecutedClass);
                        double rw = ok ? 1.0 : -1.0;
                        _verifiedEpisodes++;
                        if (ok) _correctEpisodes++;
                        _cumulativeReward += rw;
                        _classCounts[executedIdx]++;
                        ApplyPolicyGradientUpdateLocked(ep.FeatureVector, executedIdx, rw, truthIdx, ok ? 1.0 : 1.35);
                        DecayEpsilonLocked();
                    }
                    else if (ep.OutcomeCompleted)
                    {
                        _cumulativeReward += ep.AutoReward;
                        _classCounts[executedIdx]++;
                        ApplyPolicyGradientUpdateLocked(ep.FeatureVector, executedIdx, ep.AutoReward, null, 0.45);
                        DecayEpsilonLocked();
                    }
                    else
                    {
                        skipped++;
                        continue;
                    }

                    UpsertLocalEpisodeLocked(ep);
                    _trainedEpisodeRevs[ep.EpisodeId] = incomingRev;
                    newCount++;
                }
                else if (IsRevisionUpgrade(existingRev, ep))
                {
                    SortEpisodeRecord? local = _episodes.FirstOrDefault(x => x.EpisodeId == ep.EpisodeId);
                    int executedIdx = (int)WasteClassExtensions.ParseOrDefault(ep.ExecutedClass);

                    if (ep.HumanFeedback is not null)
                    {
                        bool ok = ep.HumanFeedback == "CORRECT";
                        int truthIdx = (int)WasteClassExtensions.ParseOrDefault(ep.TrueClass ?? ep.ExecutedClass);
                        bool wasVerified = existingRev.StartsWith("CORRECT", StringComparison.Ordinal);

                        if (!wasVerified)
                        {
                            _verifiedEpisodes++;
                            if (ok) _correctEpisodes++;
                            double prevAuto = local?.AutoReward ?? 0.0;
                            _cumulativeReward -= prevAuto;
                        }
                        else
                        {
                            bool prevOk = existingRev.StartsWith("CORRECT:", StringComparison.Ordinal);
                            if (prevOk && !ok) _correctEpisodes = Math.Max(0, _correctEpisodes - 1);
                            else if (!prevOk && ok) _correctEpisodes++;
                            _cumulativeReward -= (local?.NetReward ?? 0.0);
                        }

                        double humanRw = ok ? 1.0 : -1.0;
                        _cumulativeReward += humanRw;
                        ApplyPolicyGradientUpdateLocked(ep.FeatureVector, executedIdx, humanRw, truthIdx, ok ? 1.0 : 1.35);
                        DecayEpsilonLocked();
                    }
                    else if (ep.OutcomeCompleted && existingRev == "OPEN")
                    {
                        _cumulativeReward += ep.AutoReward;
                        ApplyPolicyGradientUpdateLocked(ep.FeatureVector, executedIdx, ep.AutoReward, null, 0.45);
                        DecayEpsilonLocked();
                    }

                    UpsertLocalEpisodeLocked(ep);
                    _trainedEpisodeRevs[ep.EpisodeId] = incomingRev;
                    feedbackCount++;
                }
                else
                {
                    skipped++;
                }
            }

            if (newCount > 0 || feedbackCount > 0)
            {
                _episodes.Sort((a, b) => b.TimestampUtc.CompareTo(a.TimestampUtc));
                if (_episodes.Count > 500) _episodes.RemoveRange(500, _episodes.Count - 500);
                int replaySteps = Math.Clamp((newCount + feedbackCount) * 2, 4, 24);
                RunReplayEpochLocked(replaySteps);
                _policyVersion++;
                SaveStateLocked();
            }
        }

        if (newCount > 0 || feedbackCount > 0)
        {
            LogMessage?.Invoke($"[RL Sync] Merged +{newCount} new episodes and {feedbackCount} feedback updates across {contributorFilesLoaded} contributor shard(s) -> Policy v{_policyVersion}");
            StateChanged?.Invoke();
        }

        return new RlMergeResult(rawTotal, newCount, feedbackCount, skipped, contributorFilesLoaded);
    }

    private void UpsertLocalEpisodeLocked(SortEpisodeRecord incoming)
    {
        int idx = _episodes.FindIndex(e => e.EpisodeId == incoming.EpisodeId);
        if (idx >= 0)
        {
            _episodes[idx] = incoming;
        }
        else
        {
            _episodes.Insert(0, incoming);
        }
    }

    private static string ComputeEpisodeRevision(SortEpisodeRecord ep)
    {
        if (!string.IsNullOrWhiteSpace(ep.HumanFeedback))
        {
            string truth = string.IsNullOrWhiteSpace(ep.TrueClass) ? ep.ExecutedClass : ep.TrueClass;
            return $"{ep.HumanFeedback}:{truth}";
        }
        return ep.OutcomeCompleted ? "AUTO" : "OPEN";
    }

    private static int RevisionRank(SortEpisodeRecord ep) => ep.HumanFeedback switch
    {
        "CORRECTED" => 3,
        "CORRECT" => 2,
        _ => ep.OutcomeCompleted ? 1 : 0
    };

    private static bool IsRevisionUpgrade(string existingRev, SortEpisodeRecord incoming)
    {
        string nextRev = ComputeEpisodeRevision(incoming);
        if (string.Equals(existingRev, nextRev, StringComparison.Ordinal)) return false;

        int curRank = existingRev.StartsWith("CORRECTED:", StringComparison.Ordinal) ? 3
            : existingRev.StartsWith("CORRECT:", StringComparison.Ordinal) ? 2
            : existingRev == "AUTO" ? 1 : 0;
        int nextRank = RevisionRank(incoming);
        return nextRank >= curRank && nextRank > 0;
    }

    public static string SanitizeNodeId(string? raw)
    {
        string clean = new string((raw ?? Environment.MachineName)
            .Trim()
            .ToLowerInvariant()
            .Select(c => (char.IsLetterOrDigit(c) || c == '-' || c == '_') ? c : '-')
            .ToArray())
            .Trim('-');
        if (clean.Length > 28) clean = clean[..28].Trim('-');
        return string.IsNullOrWhiteSpace(clean) ? "node-local" : clean;
    }

    private static void ReadJsonlInto(string path, List<SortEpisodeRecord> target)
    {
        if (!File.Exists(path)) return;
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                SortEpisodeRecord? ep = JsonSerializer.Deserialize<SortEpisodeRecord>(line);
                if (ep is not null) target.Add(ep);
            }
            catch { }
        }
    }

    private void LoadFromDisk()
    {
        try
        {
            bool hadRevMap = false;
            if (File.Exists(_policyPath))
            {
                string json = File.ReadAllText(_policyPath, Encoding.UTF8);
                PersistedPolicyState? state = JsonSerializer.Deserialize<PersistedPolicyState>(json);
                if (state is not null && state.ActorWeights.Length == ClassCount && state.ActorWeights[0].Length == FeatureCount)
                {
                    _policyVersion = state.PolicyVersion;
                    _learningRate = Math.Clamp(state.LearningRate, 0.02, 0.5);
                    _epsilon = Math.Clamp(state.Epsilon, 0.01, 0.4);
                    _cumulativeReward = state.CumulativeReward;
                    _verifiedEpisodes = state.VerifiedEpisodes;
                    _correctEpisodes = state.CorrectEpisodes;
                    if (state.ClassCounts.Length == ClassCount) _classCounts = state.ClassCounts;
                    _actorW = state.ActorWeights;
                    if (state.QWeights.Length == ClassCount) _qW = state.QWeights;
                    if (state.ValueBaselineWeights.Length == FeatureCount) _valueW = state.ValueBaselineWeights;
                    if (state.TrainedEpisodeRevs is { Count: > 0 })
                    {
                        hadRevMap = true;
                        foreach (var kv in state.TrainedEpisodeRevs)
                        {
                            _trainedEpisodeRevs[kv.Key] = kv.Value;
                        }
                    }
                }
            }

            if (File.Exists(_replayPath))
            {
                ReadJsonlInto(_replayPath, _episodes);
                _episodes.Reverse(); // newest first
                if (_episodes.Count > 500) _episodes.RemoveRange(500, _episodes.Count - 500);
            }

            if (File.Exists(_ownShardPath))
            {
                var ownList = new List<SortEpisodeRecord>();
                ReadJsonlInto(_ownShardPath, ownList);
                foreach (SortEpisodeRecord ep in ownList)
                {
                    if (!string.IsNullOrWhiteSpace(ep.EpisodeId))
                    {
                        _ownShardById[ep.EpisodeId] = ep;
                    }
                }
            }

            if (!hadRevMap && _episodes.Count > 0)
            {
                foreach (SortEpisodeRecord ep in _episodes)
                {
                    if (!string.IsNullOrWhiteSpace(ep.EpisodeId))
                    {
                        _trainedEpisodeRevs[ep.EpisodeId] = ComputeEpisodeRevision(ep);
                    }
                }
            }
        }
        catch
        {
            // Keep clean prior policy on corrupted local file.
        }
    }

    private void SaveStateLocked()
    {
        try
        {
            var persisted = new PersistedPolicyState
            {
                PolicyVersion = _policyVersion,
                LearningRate = _learningRate,
                Epsilon = _epsilon,
                CumulativeReward = _cumulativeReward,
                VerifiedEpisodes = _verifiedEpisodes,
                CorrectEpisodes = _correctEpisodes,
                ClassCounts = _classCounts,
                ActorWeights = _actorW,
                QWeights = _qW,
                ValueBaselineWeights = _valueW,
                TrainedEpisodeRevs = new Dictionary<string, string>(_trainedEpisodeRevs, StringComparer.Ordinal)
            };
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            File.WriteAllText(_policyPath, JsonSerializer.Serialize(persisted, new JsonSerializerOptions { WriteIndented = true }), utf8NoBom);

            var sb = new StringBuilder();
            foreach (SortEpisodeRecord ep in _episodes.AsEnumerable().Reverse().TakeLast(500))
            {
                sb.AppendLine(JsonSerializer.Serialize(ep));
            }
            File.WriteAllText(_replayPath, sb.ToString(), utf8NoBom);

            var ownSb = new StringBuilder();
            foreach (SortEpisodeRecord ep in _ownShardById.Values.OrderBy(e => e.TimestampUtc))
            {
                ownSb.AppendLine(JsonSerializer.Serialize(ep));
            }
            File.WriteAllText(_ownShardPath, ownSb.ToString(), utf8NoBom);
        }
        catch
        {
            // Non-fatal persistence failure.
        }
    }

    private static double[][] CreatePriorActorWeights()
    {
        // Features: [0:CNN_Dry, 1:CNN_Ewaste, 2:CNN_Wet, 3:Prox, 4:RainAO, 5:RainDO, 6:IR,
        //            7:OccDiff, 8:WetSpec, 9:MetalSheen, 10:OrganicCol, 11:BrightShift, 12:Margin, 13:Bias]
        return
        [
            [ 2.40, -1.10, -1.20, -3.50, -2.60, -2.10,  0.30,  0.35, -0.55, -0.45,  0.20,  0.10,  0.40,  0.25], // DRY
            [-1.10, -0.90,  2.45, -2.20,  3.60,  2.90,  0.25,  0.40,  0.90, -0.35,  0.35, -0.25,  0.35, -0.35], // WET
            [-1.10,  2.40, -1.15,  4.80, -0.90, -0.80,  0.20,  0.45,  0.25,  0.95, -0.40,  0.15,  0.35, -0.55]  // METAL
        ];
    }

    private static SensorTelemetryDto CloneSensors(SensorTelemetryDto s) => new()
    {
        IrObjectPresent = s.IrObjectPresent,
        MetalProxPresent = s.MetalProxPresent,
        RainAnalog = s.RainAnalog,
        RainBaseline = s.RainBaseline,
        RainDropDelta = s.RainDropDelta,
        RainDigitalWet = s.RainDigitalWet,
        RainIsWet = s.RainIsWet,
        LidAngle = s.LidAngle,
        TurntablePos = s.TurntablePos,
        BinDryPos = s.BinDryPos,
        BinWetPos = s.BinWetPos,
        BinMetalPos = s.BinMetalPos,
        BinOverlap = s.BinOverlap,
        ActiveBin = s.ActiveBin,
        ActiveLedIndex = s.ActiveLedIndex,
        WasteState = s.WasteState,
        MonitorEnabled = s.MonitorEnabled,
        StationsConnected = s.StationsConnected,
        Trigger = s.Trigger,
        MetalSeen = s.MetalSeen,
        WetCount = s.WetCount,
        RequestId = s.RequestId
    };

    private static double Dot(double[] w, double[] x)
    {
        double sum = 0;
        for (int i = 0; i < w.Length && i < x.Length; i++) sum += w[i] * x[i];
        return sum;
    }

    private static double[] Softmax(double[] logits)
    {
        double max = logits.Max();
        double[] exps = new double[logits.Length];
        double sum = 0;
        for (int i = 0; i < logits.Length; i++)
        {
            exps[i] = Math.Exp(Math.Clamp(logits[i] - max, -20.0, 20.0));
            sum += exps[i];
        }
        for (int i = 0; i < exps.Length; i++) exps[i] /= Math.Max(1e-9, sum);
        return exps;
    }

    private static int ArgMax(double[] arr)
    {
        int best = 0;
        for (int i = 1; i < arr.Length; i++)
        {
            if (arr[i] > arr[best]) best = i;
        }
        return best;
    }

    private static double ClampWeight(double w) => Math.Clamp(w, -8.0, 8.0);
}
