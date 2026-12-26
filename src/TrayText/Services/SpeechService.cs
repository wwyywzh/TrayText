using System.Runtime.InteropServices;

namespace TrayText.Services;

/// <summary>
/// 零依赖 Windows 原生 TTS 朗读服务（基于系统内置 COM SAPI.SpVoice），支持中英文自动择音与随时停止。
/// </summary>
public sealed class SpeechService : IDisposable
{
    private const int SvsFlagsAsync = 1;
    private const int SvsFPurgeBeforeSpeak = 2;
    private const int SvsFIsNotXml = 8;

    private readonly object _sync = new();
    private object? _voice;
    private System.Windows.Threading.DispatcherTimer? _pollTimer;
    private bool _isSpeaking;
    private bool _disposed;

    public bool IsSpeaking
    {
        get
        {
            lock (_sync) return _isSpeaking;
        }
    }

    public event EventHandler<bool>? SpeakingChanged;

    public bool TrySpeak(string text, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (!OperatingSystem.IsWindows())
        {
            errorMessage = "TTS is only supported on Windows.";
            return false;
        }

        try
        {
            dynamic? voice = EnsureVoice();
            if (voice is null)
            {
                errorMessage = L.IsEnglish
                    ? "Windows Speech Engine (SAPI) is unavailable on this machine."
                    : "当前系统未启用 Windows 语音朗读引擎（SAPI）。";
                return false;
            }

            SelectBestVoice(voice, text);
            StopPolling();

            voice.Speak(text.Trim(), SvsFlagsAsync | SvsFPurgeBeforeSpeak | SvsFIsNotXml);
            SetSpeakingState(true);
            StartCompletionWatcher(voice);
            return true;
        }
        catch (Exception ex)
        {
            SetSpeakingState(false);
            errorMessage = ex.Message;
            return false;
        }
    }

    public void Stop()
    {
        StopPolling();
        try
        {
            dynamic? voice;
            lock (_sync) voice = _voice;
            if (voice is not null)
            {
                voice.Speak(string.Empty, SvsFlagsAsync | SvsFPurgeBeforeSpeak);
            }
        }
        catch
        {
        }
        finally
        {
            SetSpeakingState(false);
        }
    }

    private dynamic? EnsureVoice()
    {
        lock (_sync)
        {
            if (_disposed) return null;
            if (_voice is not null) return _voice;

            var voiceType = Type.GetTypeFromProgID("SAPI.SpVoice");
            if (voiceType is null) return null;

            _voice = Activator.CreateInstance(voiceType);
            return _voice;
        }
    }

    private static void SelectBestVoice(dynamic voice, string text)
    {
        try
        {
            var preferChinese = ContainsChinese(text);
            var voices = voice.GetVoices();
            int count = voices.Count;
            object? matched = null;

            for (var i = 0; i < count; i++)
            {
                dynamic token = voices.Item(i);
                string desc = (string?)token.GetDescription() ?? string.Empty;
                if (preferChinese)
                {
                    if (desc.Contains("Chinese", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Huihui", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Xiaoxiao", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Yaoyao", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Kangkang", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("zh-", StringComparison.OrdinalIgnoreCase))
                    {
                        matched = token;
                        break;
                    }
                }
                else
                {
                    if (desc.Contains("English", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Zira", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("David", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Aria", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Mark", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("en-", StringComparison.OrdinalIgnoreCase))
                    {
                        matched = token;
                        break;
                    }
                }
            }

            if (matched is not null)
            {
                voice.Voice = matched;
            }
        }
        catch
        {
            // Keep system default voice if voice enumeration fails
        }
    }

    private void StartCompletionWatcher(dynamic voice)
    {
        StopPolling();
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        var tickCount = 0;
        var timer = new System.Windows.Threading.DispatcherTimer(
            TimeSpan.FromMilliseconds(200),
            System.Windows.Threading.DispatcherPriority.Background,
            (_, _) =>
            {
                tickCount++;
                // 等待至少一个周期让异步朗读进入 RunningState == 2
                if (tickCount < 2)
                {
                    return;
                }

                int runningState;
                try
                {
                    object? current;
                    lock (_sync)
                    {
                        if (_disposed || !ReferenceEquals(_voice, voice))
                        {
                            StopPolling();
                            return;
                        }

                        current = _voice;
                    }

                    if (current is null)
                    {
                        StopPolling();
                        return;
                    }

                    // SpeechRunState: 1 = SRSEDone, 2 = SRSEIsSpeaking
                    runningState = (int)((dynamic)current).Status.RunningState;
                }
                catch
                {
                    StopPolling();
                    SetSpeakingState(false);
                    return;
                }

                if (runningState != 2)
                {
                    StopPolling();
                    SetSpeakingState(false);
                }
            },
            dispatcher);

        lock (_sync)
        {
            _pollTimer = timer;
        }

        timer.Start();
    }

    private void StopPolling()
    {
        System.Windows.Threading.DispatcherTimer? timer;
        lock (_sync)
        {
            timer = _pollTimer;
            _pollTimer = null;
        }

        if (timer is null)
        {
            return;
        }

        try
        {
            if (timer.Dispatcher.CheckAccess())
            {
                timer.Stop();
            }
            else
            {
                timer.Dispatcher.BeginInvoke(timer.Stop);
            }
        }
        catch
        {
        }
    }

    private void SetSpeakingState(bool speaking)
    {
        bool changed;
        lock (_sync)
        {
            changed = _isSpeaking != speaking;
            _isSpeaking = speaking;
        }

        if (changed)
        {
            SpeakingChanged?.Invoke(this, speaking);
        }
    }

    private static bool ContainsChinese(string text)
    {
        var cjk = 0;
        foreach (var ch in text)
        {
            if (ch >= '\u4E00' && ch <= '\u9FFF')
            {
                cjk++;
                if (cjk >= 2) return true;
            }
        }

        return cjk > 0 && text.Trim().Length <= 6;
    }

    public void Dispose()
    {
        StopPolling();
        object? voiceToRelease;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _isSpeaking = false;
            voiceToRelease = _voice;
            _voice = null;
        }

        if (voiceToRelease is not null && OperatingSystem.IsWindows())
        {
            try
            {
                dynamic v = voiceToRelease;
                v.Speak(string.Empty, SvsFlagsAsync | SvsFPurgeBeforeSpeak);
            }
            catch
            {
            }

            try
            {
                if (Marshal.IsComObject(voiceToRelease))
                {
                    Marshal.FinalReleaseComObject(voiceToRelease);
                }
            }
            catch
            {
            }
        }
    }
}
