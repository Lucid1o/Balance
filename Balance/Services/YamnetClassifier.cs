using System.IO;
using System.Runtime.InteropServices;
using Balance.Models;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Balance.Services;

public readonly record struct SoundClassification(
    SoundKind Kind,
    float SpeechScore,
    float MusicScore,
    float EffectsScore,
    string TopClass);

public readonly record struct RollingSoundVerdict(
    SoundKind Kind,
    float SpeechAvg,
    float MusicAvg,
    float EffectsAvg,
    float SpeechMax,
    int SpeechWindows,
    int EffectsWindows,
    int TotalWindows,
    bool SpeechDetectedThisWindow,
    bool EffectsDetectedThisWindow);

/// <summary>
/// Shared 10-second rolling sound evaluator (prevents soundtrack breaks from turning a video into "Music",
/// keeps speech videos active across short pauses, and separates action/game effects from pure music).
/// </summary>
public static class RollingSoundEvaluator
{
    public const int WindowMs = 10_000;
    public const int SpeechHoldMs = 5_000;

    public static RollingSoundVerdict Evaluate(
        Queue<(long TsMs, float Speech, float Music, float Effects, bool Quiet)> history,
        long nowMs,
        float speech,
        float music,
        float effects,
        bool isQuiet)
    {
        history.Enqueue((nowMs, speech, music, effects, isQuiet));
        while (history.Count > 0 && nowMs - history.Peek().TsMs > WindowMs)
            history.Dequeue();

        bool speechThisWindow = !isQuiet && (speech >= 0.22f || (speech >= 0.11f && speech >= music * 0.40f));
        bool effectsThisWindow = !isQuiet && effects >= 0.18f;

        float sumS = 0f, sumM = 0f, sumE = 0f;
        float maxS = 0f, maxE = 0f;
        int speechWindows = 0, effectsWindows = 0, activeCount = 0;

        foreach (var entry in history)
        {
            if (entry.Quiet)
                continue;
            activeCount++;
            sumS += entry.Speech;
            sumM += entry.Music;
            sumE += entry.Effects;
            if (entry.Speech > maxS) maxS = entry.Speech;
            if (entry.Effects > maxE) maxE = entry.Effects;
            if (entry.Speech >= 0.22f || (entry.Speech >= 0.11f && entry.Speech >= entry.Music * 0.40f))
                speechWindows++;
            if (entry.Effects >= 0.18f)
                effectsWindows++;
        }

        if (activeCount == 0)
            return new RollingSoundVerdict(SoundKind.Quiet, 0f, 0f, 0f, 0f, 0, 0, 0, false, false);

        float avgS = sumS / activeCount;
        float avgM = sumM / activeCount;
        float avgE = sumE / activeCount;

        // Classify over the full last 10 seconds:
        // 1. Speech: sustained speech OR strong speech presence despite a background soundtrack.
        //    (Pure music tracks consistently show near-zero speech scores ~0.00-0.05.)
        bool isSpeechOver10s =
            (avgS >= 0.20f) ||
            (maxS >= 0.40f && speechWindows >= 1) ||
            (speechWindows >= 2 && maxS >= 0.24f) ||
            (activeCount >= 3 && (float)speechWindows / activeCount >= 0.25f);

        // 2. Effects/action: real explosions/impacts/game cues even when low-freq rumble tricks music score.
        //    (Pure music tracks typically stay well below 0.10 effects score.)
        bool isEffectsOver10s =
            (effectsWindows >= 2 && maxE >= 0.22f) ||
            (maxE >= 0.45f) ||
            (avgE >= 0.16f && avgE >= avgM * 0.35f);

        SoundKind kind;
        if (isSpeechOver10s)
            kind = SoundKind.Speech;
        else if (isEffectsOver10s)
            kind = SoundKind.Effects;
        else if (avgM >= 0.22f)
            kind = SoundKind.Music;
        else
            kind = SoundKind.Unknown;

        return new RollingSoundVerdict(
            kind, avgS, avgM, avgE, maxS, speechWindows, effectsWindows, activeCount,
            speechThisWindow, effectsThisWindow);
    }
}

/// <summary>
/// On-device YAMNet ONNX audio classifier (Google AudioSet 521 classes, Apache-2.0).
/// Takes a 15,600-sample mono 16 kHz float32 waveform (0.975 s) in RAM only.
/// Zero audio is saved, recorded, or uploaded.
/// </summary>
public sealed class YamnetClassifier : IDisposable
{
    public const int SampleRate = 16000;
    public const int RequiredSamples = 15600;

    private InferenceSession? _session;
    private string _inputName = "waveform";
    private string _outputName = "scores";
    private string[] _classNames = Array.Empty<string>();
    private readonly HashSet<int> _speechIndices = new();
    private readonly HashSet<int> _musicIndices = new();
    private readonly HashSet<int> _silenceIndices = new();
    private readonly object _inferLock = new();
    private bool _initAttempted;
    private bool _disposed;

    public bool IsReady => _session is not null;

    private static int _resolverRegistered;

    private static void EnsureLocalOnnxRuntimeLoaded()
    {
        if (Interlocked.Exchange(ref _resolverRegistered, 1) != 0)
            return;

        try
        {
            string localDll = Path.Combine(AppContext.BaseDirectory, "onnxruntime.dll");
            if (File.Exists(localDll))
                NativeLibrary.Load(localDll);

            NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, (name, assembly, searchPath) =>
            {
                if (name.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase))
                {
                    string candidate = Path.Combine(AppContext.BaseDirectory,
                        name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name : name + ".dll");
                    if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out IntPtr handle))
                        return handle;
                }
                return IntPtr.Zero;
            });
        }
        catch
        {
            // Fall through to default loader.
        }
    }

    public void EnsureInitialized()
    {
        lock (_inferLock)
        {
            if (_initAttempted || _disposed)
                return;
            _initAttempted = true;

            try
            {
                var baseDir = AppContext.BaseDirectory;
                var modelPath = Path.Combine(baseDir, "Assets", "yamnet_wave15600.onnx");
                var csvPath = Path.Combine(baseDir, "Assets", "yamnet_class_map.csv");

                if (!File.Exists(modelPath) || !File.Exists(csvPath))
                    return;

                EnsureLocalOnnxRuntimeLoaded();

                _classNames = LoadClassMap(csvPath, _speechIndices, _musicIndices, _silenceIndices);

                var options = new SessionOptions
                {
                    IntraOpNumThreads = 2,
                    InterOpNumThreads = 1,
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
                };
                _session = new InferenceSession(modelPath, options);

                if (_session.InputMetadata.Count > 0)
                    _inputName = _session.InputMetadata.Keys.FirstOrDefault(k => k.Contains("wave", StringComparison.OrdinalIgnoreCase))
                                 ?? _session.InputMetadata.Keys.First();
                if (_session.OutputMetadata.Count > 0)
                    _outputName = _session.OutputMetadata.Keys.FirstOrDefault(k => k.Contains("score", StringComparison.OrdinalIgnoreCase))
                                  ?? _session.OutputMetadata.FirstOrDefault(kv => kv.Value.Dimensions.LastOrDefault() == 521).Key
                                  ?? _session.OutputMetadata.Keys.First();
            }
            catch
            {
                _session = null;
            }
        }
    }

    public SoundClassification Classify(float[] mono16kSamples)
    {
        if (_disposed || _session is null || mono16kSamples.Length != RequiredSamples)
            return new SoundClassification(SoundKind.Unknown, 0f, 0f, 0f, string.Empty);

        // Quick RMS check before running ONNX so silent apps consume zero inference CPU.
        double sumSq = 0;
        for (int i = 0; i < mono16kSamples.Length; i++)
        {
            float s = mono16kSamples[i];
            sumSq += s * s;
        }
        float rms = (float)Math.Sqrt(sumSq / mono16kSamples.Length);
        if (rms < 0.0025f)
            return new SoundClassification(SoundKind.Quiet, 0f, 0f, 0f, "Silence");

        lock (_inferLock)
        {
            if (_disposed || _session is null)
                return new SoundClassification(SoundKind.Unknown, 0f, 0f, 0f, string.Empty);

            try
            {
                var inputMeta = _session.InputMetadata[_inputName];
                var dims = inputMeta.Dimensions.Length == 2
                    ? new[] { 1, RequiredSamples }
                    : new[] { RequiredSamples };

                var tensor = new DenseTensor<float>(mono16kSamples, dims);
                var inputs = new[] { NamedOnnxValue.CreateFromTensor(_inputName, tensor) };

                using var results = _session.Run(inputs);
                var output = results.FirstOrDefault(r => r.Name == _outputName) ?? results.First();
                var scores = output.AsEnumerable<float>().ToArray();

                if (scores.Length == 0)
                    return new SoundClassification(SoundKind.Unknown, 0f, 0f, 0f, string.Empty);

                float speechScore = 0f;
                float musicScore = 0f;
                float effectsScore = 0f;
                int topIndex = 0;
                float topScore = -1f;

                int count = Math.Min(scores.Length, _classNames.Length);
                for (int i = 0; i < count; i++)
                {
                    float s = scores[i];
                    if (s > topScore && !_silenceIndices.Contains(i))
                    {
                        topScore = s;
                        topIndex = i;
                    }

                    if (_silenceIndices.Contains(i))
                        continue;

                    if (_speechIndices.Contains(i))
                    {
                        if (s > speechScore) speechScore = s;
                    }
                    else if (_musicIndices.Contains(i))
                    {
                        if (s > musicScore) musicScore = s;
                    }
                    else
                    {
                        if (s > effectsScore) effectsScore = s;
                    }
                }

                SoundKind kind;
                if (speechScore >= 0.28f && speechScore >= musicScore * 0.72f)
                    kind = SoundKind.Speech;
                else if (musicScore >= 0.30f && musicScore >= effectsScore * 0.90f)
                    kind = SoundKind.Music;
                else if (effectsScore >= 0.20f)
                    kind = SoundKind.Effects;
                else if (speechScore > musicScore && speechScore >= 0.16f)
                    kind = SoundKind.Speech;
                else if (musicScore >= 0.18f)
                    kind = SoundKind.Music;
                else
                    kind = SoundKind.Unknown;

                string topName = topIndex >= 0 && topIndex < _classNames.Length ? _classNames[topIndex] : string.Empty;
                return new SoundClassification(kind, speechScore, musicScore, effectsScore, topName);
            }
            catch
            {
                return new SoundClassification(SoundKind.Unknown, 0f, 0f, 0f, string.Empty);
            }
        }
    }

    private static string[] LoadClassMap(
        string csvPath,
        HashSet<int> speechIndices,
        HashSet<int> musicIndices,
        HashSet<int> silenceIndices)
    {
        var names = new List<string>(521);
        var lines = File.ReadAllLines(csvPath);

        for (int lineIdx = 1; lineIdx < lines.Length; lineIdx++)
        {
            var line = lines[lineIdx];
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var parts = ParseCsvLine(line);
            if (parts.Count < 3 || !int.TryParse(parts[0], out int idx))
                continue;

            while (names.Count <= idx)
                names.Add(string.Empty);

            string displayName = parts[2].Trim();
            names[idx] = displayName;
            string lower = displayName.ToLowerInvariant();

            if (lower is "silence" or "white noise" or "pink noise" or "static" or "hum" or "noise")
            {
                silenceIndices.Add(idx);
            }
            else if (idx is 0 or 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or 12 or 31 ||
                     lower.Contains("speech") || lower.Contains("conversation") ||
                     lower.Contains("narration") || lower.Contains("monologue") ||
                     lower.Contains("whispering") || lower.Contains("talk") ||
                     lower.Contains("vocal") && lower.Contains("speak"))
            {
                speechIndices.Add(idx);
            }
            else if ((idx >= 132 && idx <= 282) ||
                     idx is 24 or 25 or 26 or 27 or 28 or 29 or 30 or 32 ||
                     lower.Contains("music") || lower.Contains("singing") ||
                     lower.Contains("song") || lower.Contains("guitar") ||
                     lower.Contains("piano") || lower.Contains("drum") ||
                     lower.Contains("bass") || lower.Contains("synth") ||
                     lower.Contains("orchestra") || lower.Contains("violin") ||
                     lower.Contains("choir") || lower.Contains("melody") ||
                     lower.Contains("soundtrack"))
            {
                musicIndices.Add(idx);
            }
        }

        return names.ToArray();
    }

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>(3);
        bool inQuotes = false;
        var current = new System.Text.StringBuilder();

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == ',' && !inQuotes)
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        result.Add(current.ToString());
        return result;
    }

    public void Dispose()
    {
        lock (_inferLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _session?.Dispose();
        }
    }
}
