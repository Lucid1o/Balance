using System.Runtime.InteropServices;

namespace Balance.Audio;

/// <summary>
/// Measures live RMS loudness AND keeps a tiny 0.975 s circular 16 kHz mono float buffer in RAM
/// for on-device YAMNet classification (Speech / Music / Effects).
/// Nothing is recorded, written to disk, or uploaded.
/// </summary>
internal sealed class ProcessLoopbackCapture : IDisposable
{
    public const int ModelSampleRate = 16000;
    public const int ModelWindowSamples = 15600;

    private readonly uint _targetProcessId;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _ringLock = new();
    private readonly float[] _ringBuffer = new float[ModelWindowSamples];
    private int _ringWritePos;
    private int _ringCount;
    private double _resamplePhase;

    private Thread? _thread;
    private float _latestRms;
    private volatile bool _isActive;
    private volatile bool _failed;
    private int _disposed;

    public uint ProcessId => _targetProcessId;
    public bool IsActive => _isActive;
    public bool Failed => _failed;

    /// <summary>
    /// Latest measured raw RMS amplitude (0.0 to 1.0).
    /// </summary>
    public float LatestRms => Volatile.Read(ref _latestRms);

    public ProcessLoopbackCapture(uint targetProcessId)
    {
        _targetProcessId = targetProcessId;
    }

    public static bool IsSupportedOnCurrentOs()
        => Environment.OSVersion.Version.Build >= 20348;

    /// <summary>
    /// Copies the latest 15,600 mono 16 kHz samples into <paramref name="destination"/>,
    /// optionally scaled by <paramref name="volumeCorrectionGain"/> to undo session volume ducking.
    /// Returns false if not enough audio has been collected yet.
    /// </summary>
    public bool TryCopyLatestWindow(float[] destination, float volumeCorrectionGain)
    {
        if (destination.Length != ModelWindowSamples)
            return false;

        lock (_ringLock)
        {
            if (_ringCount < ModelWindowSamples / 2)
                return false;

            // If still warming up, left-pad with zeros so YAMNet gets valid alignment.
            int pad = ModelWindowSamples - _ringCount;
            if (pad > 0)
                Array.Clear(destination, 0, pad);

            int readStart = (_ringWritePos - _ringCount + ModelWindowSamples) % ModelWindowSamples;
            float gain = Math.Clamp(volumeCorrectionGain, 0.25f, 20f);

            for (int i = 0; i < _ringCount; i++)
            {
                float sample = _ringBuffer[(readStart + i) % ModelWindowSamples] * gain;
                destination[pad + i] = Math.Clamp(sample, -1f, 1f);
            }

            return true;
        }
    }

    /// <summary>
    /// Copies the most recent <paramref name="sampleCount"/> mono 16 kHz samples (about 100 ms when count is 1600).
    /// </summary>
    public bool TryCopyRecent(float[] destination, int sampleCount, float volumeCorrectionGain)
    {
        if (sampleCount <= 0 || destination.Length < sampleCount)
            return false;

        lock (_ringLock)
        {
            if (_ringCount < sampleCount / 4)
                return false;

            int n = Math.Min(sampleCount, _ringCount);
            int pad = sampleCount - n;
            if (pad > 0)
                Array.Clear(destination, 0, pad);

            int readStart = (_ringWritePos - n + ModelWindowSamples) % ModelWindowSamples;
            float gain = Math.Clamp(volumeCorrectionGain, 0.25f, 20f);
            for (int i = 0; i < n; i++)
            {
                float sample = _ringBuffer[(readStart + i) % ModelWindowSamples] * gain;
                destination[pad + i] = Math.Clamp(sample, -8f, 8f);
            }

            return true;
        }
    }

    public void Start()
    {
        if (_disposed != 0 || _thread is not null)
            return;

        if (!IsSupportedOnCurrentOs())
        {
            _failed = true;
            return;
        }

        _thread = new Thread(CaptureLoop)
        {
            IsBackground = true,
            Name = $"Balance-Loopback-{_targetProcessId}"
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    private void CaptureLoop()
    {
        int coInit = WasapiNative.CoInitializeEx(IntPtr.Zero, WasapiConstants.COINIT_MULTITHREADED);
        bool shouldUninit = coInit == WasapiConstants.S_OK || coInit == WasapiConstants.S_FALSE;

        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;

        try
        {
            audioClient = ActivateProcessLoopbackClient(_targetProcessId, _cts.Token);
            if (audioClient is null)
            {
                _failed = true;
                return;
            }

            if (!InitializeAudioClient(audioClient, out var format))
            {
                _failed = true;
                return;
            }

            var riidCapture = WasapiGuids.IID_IAudioCaptureClient;
            int hr = audioClient.GetService(riidCapture, out var captureObj);
            if (hr != WasapiConstants.S_OK || captureObj is not IAudioCaptureClient cc)
            {
                _failed = true;
                return;
            }
            captureClient = cc;

            hr = audioClient.Start();
            if (hr != WasapiConstants.S_OK)
            {
                _failed = true;
                return;
            }

            _isActive = true;
            bool isFloat = format.wFormatTag == WasapiConstants.WAVE_FORMAT_IEEE_FLOAT && format.wBitsPerSample == 32;
            int channels = Math.Max(1, (int)format.nChannels);
            uint sampleRate = Math.Max(8000u, format.nSamplesPerSec);
            double stepRatio = (double)sampleRate / ModelSampleRate;

            var token = _cts.Token;
            float smoothedRms = 0f;
            long lastPacketTicks = Environment.TickCount64;

            while (!token.IsCancellationRequested)
            {
                bool gotAnyPacket = false;
                double sumSquares = 0.0;
                long sampleCount = 0;

                while (!token.IsCancellationRequested)
                {
                    hr = captureClient.GetNextPacketSize(out uint packetFrames);
                    if (hr != WasapiConstants.S_OK)
                    {
                        _failed = true;
                        return;
                    }

                    if (packetFrames == 0)
                        break;

                    hr = captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _);
                    if (hr != WasapiConstants.S_OK)
                    {
                        _failed = true;
                        return;
                    }

                    gotAnyPacket = true;
                    try
                    {
                        if (numFrames > 0 && (flags & WasapiConstants.AUDCLNT_BUFFERFLAGS_SILENT) == 0 && dataPtr != IntPtr.Zero)
                        {
                            ProcessSamples(dataPtr, (int)numFrames, channels, isFloat, stepRatio, ref sumSquares, ref sampleCount);
                        }
                        else if (numFrames > 0)
                        {
                            sampleCount += (long)numFrames * channels;
                            PushSilentFrames((int)numFrames, stepRatio);
                        }
                    }
                    finally
                    {
                        captureClient.ReleaseBuffer(numFrames);
                    }
                }

                if (gotAnyPacket && sampleCount > 0)
                {
                    lastPacketTicks = Environment.TickCount64;
                    float packetRms = (float)Math.Sqrt(sumSquares / sampleCount);
                    float alpha = packetRms > smoothedRms ? 0.65f : 0.30f;
                    smoothedRms += (packetRms - smoothedRms) * alpha;
                    Volatile.Write(ref _latestRms, smoothedRms);
                }
                else if (Environment.TickCount64 - lastPacketTicks > 80)
                {
                    smoothedRms *= 0.6f;
                    if (smoothedRms < 0.0002f)
                        smoothedRms = 0f;
                    Volatile.Write(ref _latestRms, smoothedRms);
                }

                token.WaitHandle.WaitOne(15);
            }
        }
        catch
        {
            _failed = true;
        }
        finally
        {
            _isActive = false;
            Volatile.Write(ref _latestRms, 0f);

            try { audioClient?.Stop(); } catch { }
            ReleaseCom(captureClient);
            ReleaseCom(audioClient);

            if (shouldUninit)
                WasapiNative.CoUninitialize();
        }
    }

    private unsafe void ProcessSamples(
        IntPtr dataPtr,
        int frames,
        int channels,
        bool isFloat,
        double stepRatio,
        ref double sumSquares,
        ref long sampleCount)
    {
        int totalSamples = frames * channels;
        float invChannels = 1f / channels;

        // 1. RMS energy over all samples.
        if (isFloat)
        {
            float* ptr = (float*)dataPtr;
            for (int i = 0; i < totalSamples; i++)
            {
                float s = ptr[i];
                sumSquares += (double)s * s;
            }
        }
        else
        {
            short* ptr = (short*)dataPtr;
            const double invShort = 1.0 / 32768.0;
            for (int i = 0; i < totalSamples; i++)
            {
                double s = ptr[i] * invShort;
                sumSquares += s * s;
            }
        }
        sampleCount += totalSamples;

        // 2. Downmix + resample into 16 kHz mono ring buffer in RAM for YAMNet.
        lock (_ringLock)
        {
            double pos = _resamplePhase;
            while (pos < frames)
            {
                int i0 = (int)pos;
                int i1 = Math.Min(i0 + 1, frames - 1);
                float frac = (float)(pos - i0);

                float m0 = ReadMonoFrame(dataPtr, i0, channels, invChannels, isFloat);
                float m1 = ReadMonoFrame(dataPtr, i1, channels, invChannels, isFloat);
                float val = m0 + (m1 - m0) * frac;

                _ringBuffer[_ringWritePos] = val;
                _ringWritePos = (_ringWritePos + 1) % ModelWindowSamples;
                if (_ringCount < ModelWindowSamples)
                    _ringCount++;

                pos += stepRatio;
            }
            _resamplePhase = pos - frames;
        }
    }

    private void PushSilentFrames(int frames, double stepRatio)
    {
        lock (_ringLock)
        {
            double pos = _resamplePhase;
            while (pos < frames)
            {
                _ringBuffer[_ringWritePos] = 0f;
                _ringWritePos = (_ringWritePos + 1) % ModelWindowSamples;
                if (_ringCount < ModelWindowSamples)
                    _ringCount++;
                pos += stepRatio;
            }
            _resamplePhase = pos - frames;
        }
    }

    private static unsafe float ReadMonoFrame(IntPtr dataPtr, int frame, int channels, float invChannels, bool isFloat)
    {
        int offset = frame * channels;
        float sum = 0f;
        if (isFloat)
        {
            float* ptr = (float*)dataPtr;
            for (int c = 0; c < channels; c++)
                sum += ptr[offset + c];
        }
        else
        {
            short* ptr = (short*)dataPtr;
            const float invShort = 1f / 32768f;
            for (int c = 0; c < channels; c++)
                sum += ptr[offset + c] * invShort;
        }
        return sum * invChannels;
    }

    private static IAudioClient? ActivateProcessLoopbackClient(uint pid, CancellationToken ct)
    {
        var activationParams = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = WasapiConstants.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
            ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
            {
                TargetProcessId = pid,
                ProcessLoopbackMode = WasapiConstants.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
            }
        };

        int paramsSize = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
        IntPtr paramsPtr = Marshal.AllocCoTaskMem(paramsSize);
        try
        {
            Marshal.StructureToPtr(activationParams, paramsPtr, false);

            var propVariant = new PropVariantBlob
            {
                vt = WasapiConstants.VT_BLOB,
                cbSize = (uint)paramsSize,
                pBlobData = paramsPtr
            };

            using var handler = new CompletionHandler();
            int hr = WasapiNative.ActivateAudioInterfaceAsync(
                WasapiConstants.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                WasapiGuids.IID_IAudioClient,
                ref propVariant,
                handler,
                out var asyncOp);

            if (hr != WasapiConstants.S_OK || asyncOp is null)
                return null;

            int waitIndex = WaitHandle.WaitAny(new[] { handler.CompletedEvent, ct.WaitHandle }, TimeSpan.FromSeconds(2));
            if (waitIndex != 0)
            {
                ReleaseCom(asyncOp);
                return null;
            }

            hr = asyncOp.GetActivateResult(out int activateHr, out var activated);
            ReleaseCom(asyncOp);

            if (hr != WasapiConstants.S_OK || activateHr != WasapiConstants.S_OK || activated is not IAudioClient client)
            {
                ReleaseCom(activated);
                return null;
            }

            return client;
        }
        finally
        {
            Marshal.FreeCoTaskMem(paramsPtr);
        }
    }

    private static bool InitializeAudioClient(IAudioClient client, out WAVEFORMATEX selectedFormat)
    {
        WAVEFORMATEX[] candidates =
        {
            MakeFormat(WasapiConstants.WAVE_FORMAT_IEEE_FLOAT, 48000, 2, 32),
            MakeFormat(WasapiConstants.WAVE_FORMAT_PCM, 48000, 2, 16),
            MakeFormat(WasapiConstants.WAVE_FORMAT_PCM, 44100, 2, 16)
        };

        const long bufferDuration100ns = 200_0000;
        uint flags = WasapiConstants.AUDCLNT_STREAMFLAGS_LOOPBACK;

        foreach (var candidate in candidates)
        {
            var fmt = candidate;
            int hr = client.Initialize(
                WasapiConstants.AUDCLNT_SHAREMODE_SHARED,
                flags,
                bufferDuration100ns,
                0,
                ref fmt,
                IntPtr.Zero);

            if (hr == WasapiConstants.S_OK)
            {
                selectedFormat = fmt;
                return true;
            }
        }

        uint convertFlags = WasapiConstants.AUDCLNT_STREAMFLAGS_LOOPBACK |
                            WasapiConstants.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                            WasapiConstants.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        foreach (var candidate in candidates)
        {
            var fmt = candidate;
            int hr = client.Initialize(
                WasapiConstants.AUDCLNT_SHAREMODE_SHARED,
                convertFlags,
                bufferDuration100ns,
                0,
                ref fmt,
                IntPtr.Zero);

            if (hr == WasapiConstants.S_OK)
            {
                selectedFormat = fmt;
                return true;
            }
        }

        selectedFormat = default;
        return false;
    }

    private static WAVEFORMATEX MakeFormat(ushort tag, uint sampleRate, ushort channels, ushort bitsPerSample)
    {
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        return new WAVEFORMATEX
        {
            wFormatTag = tag,
            nChannels = channels,
            nSamplesPerSec = sampleRate,
            wBitsPerSample = bitsPerSample,
            nBlockAlign = blockAlign,
            nAvgBytesPerSec = sampleRate * blockAlign,
            cbSize = 0
        };
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _cts.Cancel(); } catch { }
        try { _thread?.Join(400); } catch { }
        _cts.Dispose();
    }

    [ComVisible(true)]
    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject, IDisposable
    {
        private readonly object _lock = new();
        private bool _disposed;

        public ManualResetEvent CompletedEvent { get; } = new(false);

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            lock (_lock)
            {
                if (!_disposed)
                    CompletedEvent.Set();
            }
            return WasapiConstants.S_OK;
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                CompletedEvent.Dispose();
            }
        }
    }
}

/// <summary>
/// 100 ms K-weighted loudness (BS.1770 shelf + high-pass at 16 kHz) and a small speech VAD.
/// </summary>
internal sealed class LoudnessVad
{
    public const int FrameSamples = 1600; // 100 ms at 16 kHz

    private readonly Biquad _shelf;
    private readonly Biquad _highPass;

    public LoudnessVad()
    {
        _shelf = DesignHighShelf(16000, 1681.974450955533, 3.999843853973347, 0.7071752369554196);
        _highPass = DesignHighPass(16000, 38.13547087602444, 0.5003270373238773);
    }

    public (float LoudnessDb, float SpeechProbability) Measure(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0)
            return (-100f, 0f);

        double sumSq = 0;
        int zc = 0;
        float prev = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float y = _highPass.Process(_shelf.Process(samples[i]));
            sumSq += (double)y * y;
            if (i > 0 && (y >= 0f) != (prev >= 0f) && Math.Abs(y - prev) > 0.0001f)
                zc++;
            prev = y;
        }

        double mean = sumSq / samples.Length;
        float lufs = mean < 1e-12 ? -100f : (float)(-0.691 + 10.0 * Math.Log10(mean));
        float rms = (float)Math.Sqrt(mean);
        float speech = SpeechFromFrame(rms, zc / (float)samples.Length);
        return (lufs, speech);
    }

    private static float SpeechFromFrame(float rms, float zcr)
    {
        if (rms < 0.008f)
            return 0f;

        float energy = Math.Clamp((20f * MathF.Log10(rms) + 48f) / 30f, 0f, 1f);
        float zcrFit = zcr switch
        {
            < 0.015f => 0.2f,
            > 0.32f => 0.25f,
            _ => 0.9f
        };
        return Math.Clamp(energy * zcrFit, 0f, 1f);
    }

    private static Biquad DesignHighShelf(double fs, double f0, double dbGain, double q)
    {
        double a = Math.Pow(10.0, dbGain / 40.0);
        double w0 = 2.0 * Math.PI * f0 / fs;
        double cos = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);
        double sqrtA = Math.Sqrt(a);
        double b0 = a * ((a + 1) + (a - 1) * cos + 2 * sqrtA * alpha);
        double b1 = -2 * a * ((a - 1) + (a + 1) * cos);
        double b2 = a * ((a + 1) + (a - 1) * cos - 2 * sqrtA * alpha);
        double a0 = (a + 1) - (a - 1) * cos + 2 * sqrtA * alpha;
        double a1 = 2 * ((a - 1) - (a + 1) * cos);
        double a2 = (a + 1) - (a - 1) * cos - 2 * sqrtA * alpha;
        return new Biquad(b0, b1, b2, a0, a1, a2);
    }

    private static Biquad DesignHighPass(double fs, double f0, double q)
    {
        double w0 = 2.0 * Math.PI * f0 / fs;
        double cos = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);
        double b0 = (1 + cos) / 2;
        double b1 = -(1 + cos);
        double b2 = (1 + cos) / 2;
        double a0 = 1 + alpha;
        double a1 = -2 * cos;
        double a2 = 1 - alpha;
        return new Biquad(b0, b1, b2, a0, a1, a2);
    }

    private sealed class Biquad
    {
        private readonly float _b0, _b1, _b2, _a1, _a2;
        private float _z1, _z2;

        public Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            _b0 = (float)(b0 / a0);
            _b1 = (float)(b1 / a0);
            _b2 = (float)(b2 / a0);
            _a1 = (float)(a1 / a0);
            _a2 = (float)(a2 / a0);
        }

        public float Process(float x)
        {
            float y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return y;
        }
    }
}
