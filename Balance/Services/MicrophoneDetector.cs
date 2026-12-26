using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Balance.Audio;
using Microsoft.Win32;

namespace Balance.Services;

/// <summary>
/// Detects which apps are actively using the microphone right now (strong real signal for voice/video calls).
/// Uses Windows Core Audio capture sessions (eCapture) plus CapabilityAccessManager active entries.
/// Never opens or records the microphone.
/// </summary>
internal sealed class MicrophoneDetector : IDisposable
{
    private IMMDeviceEnumerator? _enumerator;
    private long _lastPollMs;
    private HashSet<uint> _activePids = new();
    private HashSet<string> _activeProcessKeys = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<uint> ActivePids => _activePids;
    public IReadOnlySet<string> ActiveProcessKeys => _activeProcessKeys;

    public void Initialize()
    {
        try
        {
            _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        }
        catch
        {
            _enumerator = null;
        }
    }

    public void RefreshIfNeeded(long nowMs)
    {
        if (nowMs - _lastPollMs < 400)
            return;
        _lastPollMs = nowMs;

        var pids = new HashSet<uint>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Live WASAPI capture endpoint sessions (eCapture)
        PollCaptureRole(ERole.eCommunications, pids, keys);
        PollCaptureRole(ERole.eConsole, pids, keys);

        // 2. Windows microphone privacy/usage registry (catches UWP/MSIX & child-process apps)
        PollCapabilityAccessStore(keys);

        _activePids = pids;
        _activeProcessKeys = keys;
    }

    public bool IsProcessUsingMic(uint pid, string processKey)
        => _activePids.Contains(pid) || _activeProcessKeys.Contains(processKey);

    public bool IsProcessKeyUsingMic(string processKey)
        => _activeProcessKeys.Contains(processKey);

    private void PollCaptureRole(ERole role, HashSet<uint> pids, HashSet<string> keys)
    {
        if (_enumerator is null)
            return;

        IMMDevice? device = null;
        IAudioSessionManager2? mgr = null;
        IAudioSessionEnumerator? sessionEnum = null;

        try
        {
            if (_enumerator.GetDefaultAudioEndpoint(EDataFlow.eCapture, role, out device) != WasapiConstants.S_OK || device is null)
                return;

            if (device.Activate(WasapiGuids.IID_IAudioSessionManager2, WasapiConstants.CLSCTX_ALL, IntPtr.Zero, out var obj) != WasapiConstants.S_OK ||
                obj is not IAudioSessionManager2 manager)
                return;
            mgr = manager;

            if (mgr.GetSessionEnumerator(out sessionEnum) != WasapiConstants.S_OK || sessionEnum is null)
                return;

            if (sessionEnum.GetCount(out int count) != WasapiConstants.S_OK)
                return;

            for (int i = 0; i < count; i++)
            {
                if (sessionEnum.GetSession(i, out var ctrl) != WasapiConstants.S_OK || ctrl is null)
                    continue;

                try
                {
                    if (ctrl is IAudioSessionControl2 c2 &&
                        c2.IsSystemSoundsSession() != WasapiConstants.S_OK &&
                        c2.GetState(out var state) == WasapiConstants.S_OK &&
                        state == AudioSessionState.Active &&
                        c2.GetProcessId(out uint pid) == WasapiConstants.S_OK &&
                        pid != 0)
                    {
                        pids.Add(pid);
                        try
                        {
                            using var proc = Process.GetProcessById((int)pid);
                            keys.Add(AppClassifier.NormalizeKey(proc.ProcessName));
                        }
                        catch { }
                    }
                }
                finally
                {
                    ReleaseCom(ctrl);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(sessionEnum);
            ReleaseCom(mgr);
            ReleaseCom(device);
        }
    }

    private static void PollCapabilityAccessStore(HashSet<string> keys)
    {
        const string root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        CheckSubkeys(Registry.CurrentUser, root, isNonPackaged: false, keys);
        CheckSubkeys(Registry.CurrentUser, root + @"\NonPackaged", isNonPackaged: true, keys);
    }

    private static void CheckSubkeys(RegistryKey hive, string path, bool isNonPackaged, HashSet<string> keys)
    {
        try
        {
            using var baseKey = hive.OpenSubKey(path);
            if (baseKey is null)
                return;

            foreach (var name in baseKey.GetSubKeyNames())
            {
                if (string.Equals(name, "NonPackaged", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    using var sub = baseKey.OpenSubKey(name);
                    if (sub?.GetValue("LastUsedTimeStop") is long stopVal && stopVal == 0)
                    {
                        if (isNonPackaged)
                        {
                            // Keys look like: C:#Program Files#...#app.exe
                            var fileName = Path.GetFileNameWithoutExtension(name.Replace('#', Path.DirectorySeparatorChar));
                            if (!string.IsNullOrWhiteSpace(fileName))
                                keys.Add(AppClassifier.NormalizeKey(fileName));
                        }
                        else
                        {
                            // Packaged app family name prefix before '_'
                            int idx = name.IndexOf('_');
                            var shortName = idx > 0 ? name[..idx] : name;
                            if (!string.IsNullOrWhiteSpace(shortName))
                                keys.Add(AppClassifier.NormalizeKey(shortName));
                        }
                    }
                }
                catch { }
            }
        }
        catch { }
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
        ReleaseCom(_enumerator);
        _enumerator = null;
    }
}
