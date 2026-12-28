using System.Buffers.Binary;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using TrayText.Core.Models;
using TrayText.Core.Services;

namespace TrayText.Services;

public enum RecordingState
{
    Idle,
    Recording,
    Paused
}

public enum AudioExportMode
{
    BalancedMonoM4a,
    SplitStereoM4a,
    LosslessWav
}

public readonly record struct RecordingStatusSnapshot(
    RecordingState State,
    TimeSpan Elapsed,
    float MicLevel,
    float SpeakerLevel,
    bool MicMuted,
    string? SpeakerDeviceName,
    string? MicDeviceName);

/// <summary>
/// Windows WASAPI 双向会议录音服务（借鉴 fastrepl/anarlog 架构）：
/// - 路 1（左声道）：麦克风采集（WasapiCapture）
/// - 路 2（右声道）：系统声卡回环（WasapiLoopbackCapture）+ 自动追踪正在发声的播放设备（2 次防抖热切换）
/// - 使用 AudioStreamJoiner 对齐双轨并在静音期自动补零，防止时间轴漂移
/// - 暂停/继续全程追加写入同一个临时双声道 WAV；停止后通过 Windows Media Foundation 编码为单个 .m4a 文件（失败自动回退保留 .wav）
/// - 支持导出为双耳均衡单文件 .m4a / 双声道分轨 .m4a / 无损 .wav，以及超长音频自动切片转写
/// </summary>
public sealed class MeetingAudioRecorder : IDisposable
{
    public const int TargetSampleRate = 16_000;
    public const int TargetChannels = 2;
    private const int ChunkSamples = 1_600; // 100ms @ 16kHz
    private const int EndpointSwitchConfirmations = 2;

    private static readonly HashSet<string> SupportedAudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".m4a", ".mp3", ".wav", ".ogg", ".webm", ".flac", ".aac"
    };

    private static readonly object MediaFoundationLock = new();
    private static bool _mediaFoundationInitialized;

    private readonly object _sync = new();
    private readonly AudioStreamJoiner _joiner = new();

    private WasapiCapture? _micCapture;
    private WasapiLoopbackCapture? _speakerCapture;
    private MMDevice? _micDevice;
    private MMDevice? _speakerDevice;
    private ChannelResampler? _micResampler;
    private ChannelResampler? _speakerResampler;
    private WaveFileWriter? _wavWriter;
    private System.Threading.Timer? _monitorTimer;

    private string? _activeWavPath;
    private string? _currentSpeakerDeviceId;
    private string? _pendingSpeakerDeviceId;
    private int _pendingSpeakerConfirmCount;
    private string? _speakerDeviceName;
    private string? _micDeviceName;

    private RecordingState _state = RecordingState.Idle;
    private long _sessionGeneration;
    private int _monitorRunning;
    private bool _micMuted;
    private bool _micReady;
    private bool _speakerReady;
    private float _micLevel;
    private float _speakerLevel;
    private long _writtenFrames;
    private DateTime _lastFlushUtc = DateTime.UtcNow;
    private DateTime _sessionStartedLocal;
    private bool _disposed;

    private readonly record struct DetachedCapture(WasapiCapture? Capture, MMDevice? Device, bool IsSpeaker);

    public RecordingState State
    {
        get { lock (_sync) return _state; }
    }

    public bool IsActive
    {
        get { lock (_sync) return _state is RecordingState.Recording or RecordingState.Paused; }
    }

    public bool MicMuted
    {
        get { lock (_sync) return _micMuted; }
        set { lock (_sync) _micMuted = value; }
    }

    public event EventHandler<RecordingStatusSnapshot>? StatusUpdated;
    public event EventHandler<string>? WarningOccurred;

    public static bool IsSupportedAudioFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && SupportedAudioExtensions.Contains(ext);
    }

    public static string GetTempRecordingsDirectory()
    {
        return Path.Combine(AppDataDirectory.Current, "recordings-tmp");
    }

    public static void CleanupOldTempRecordings()
    {
        try
        {
            var dir = GetTempRecordingsDirectory();
            if (!Directory.Exists(dir)) return;

            var cutoff = DateTime.UtcNow.AddDays(-2);
            foreach (var file in Directory.GetFiles(dir))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    public bool TryStart(out string? errorMessage)
    {
        errorMessage = null;
        if (!OperatingSystem.IsWindows())
        {
            errorMessage = "Audio recording is only supported on Windows.";
            return false;
        }

        long generation;
        lock (_sync)
        {
            if (_disposed)
            {
                errorMessage = "Recorder has been disposed.";
                return false;
            }

            if (_state != RecordingState.Idle)
            {
                return true;
            }

            try
            {
                var tempDir = GetTempRecordingsDirectory();
                Directory.CreateDirectory(tempDir);
                _sessionStartedLocal = DateTime.Now;
                _activeWavPath = Path.Combine(tempDir, $"meeting-{_sessionStartedLocal:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..36] + ".wav");
                _wavWriter = new WaveFileWriter(_activeWavPath, new WaveFormat(TargetSampleRate, 16, TargetChannels));
                _joiner.Clear();
                _writtenFrames = 0;
                _micLevel = 0;
                _speakerLevel = 0;
                _micReady = false;
                _speakerReady = false;
                _pendingSpeakerDeviceId = null;
                _pendingSpeakerConfirmCount = 0;
                _monitorTicks = 0;
                _lastFlushUtc = DateTime.UtcNow;
                _state = RecordingState.Recording;
                generation = ++_sessionGeneration;
            }
            catch (Exception ex)
            {
                try { _wavWriter?.Dispose(); } catch { }
                _wavWriter = null;
                TryDeleteFile(_activeWavPath);
                _activeWavPath = null;
                _state = RecordingState.Idle;
                errorMessage = ex.Message;
                return false;
            }
        }

        // 在锁外完成 COM 设备枚举与 WASAPI 采集启动，避免持锁期间发生线程 Join 死锁或锁反转
        StartSpeakerCapture(generation, preselectedDevice: null);
        StartMicCapture(generation);

        bool anyReady;
        DetachedCapture detachedMic = default;
        DetachedCapture detachedSpeaker = default;
        string? failedWavPath = null;

        lock (_sync)
        {
            if (_disposed || _sessionGeneration != generation)
            {
                return false;
            }

            anyReady = _speakerReady || _micReady;
            if (anyReady)
            {
                _monitorTimer = new System.Threading.Timer(OnMonitorTick, null, 200, 200);
            }
            else
            {
                _state = RecordingState.Idle;
                _sessionGeneration++;
                detachedMic = DetachMicCaptureLocked();
                detachedSpeaker = DetachSpeakerCaptureLocked();
                try { _wavWriter?.Dispose(); } catch { }
                _wavWriter = null;
                failedWavPath = _activeWavPath;
                _activeWavPath = null;
            }
        }

        if (!anyReady)
        {
            DisposeDetachedCapture(detachedMic);
            DisposeDetachedCapture(detachedSpeaker);
            TryDeleteFile(failedWavPath);
            errorMessage = L.IsEnglish
                ? "No available microphone or audio output device was found."
                : "未检测到可用的麦克风或系统音频输出设备。";
            return false;
        }

        RaiseStatusSnapshot();
        return true;
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (_state != RecordingState.Recording) return;
            _state = RecordingState.Paused;
            _micLevel = 0;
            _speakerLevel = 0;
            _joiner.Clear();
            _micResampler?.Reset();
            _speakerResampler?.Reset();
            FlushWriterLocked(force: true);
        }

        RaiseStatusSnapshot();
    }

    public void Resume()
    {
        long generation;
        bool needSpeaker;
        bool needMic;

        lock (_sync)
        {
            if (_state != RecordingState.Paused) return;
            _joiner.Clear();
            _micResampler?.Reset();
            _speakerResampler?.Reset();

            // 恢复续录前补 120ms 极短静音过渡，避免两段衔接处出现爆音
            WriteSilenceBridgeLocked(120);

            _state = RecordingState.Recording;
            generation = _sessionGeneration;
            needSpeaker = !_speakerReady;
            needMic = !_micReady;
        }

        if (needSpeaker)
        {
            StartSpeakerCapture(generation, preselectedDevice: null);
        }

        if (needMic)
        {
            StartMicCapture(generation);
        }

        RaiseStatusSnapshot();
    }

    public void TogglePause()
    {
        if (State == RecordingState.Recording) Pause();
        else if (State == RecordingState.Paused) Resume();
    }

    /// <summary>
    /// 停止录音：先在锁内摘除定时器与采集对象句柄，在锁外安全 Stop/Dispose（杜绝与采集回调线程死锁），
    /// 随后刷出尾帧并关闭临时 WAV，最后在后台编码为单个 .m4a 文件（失败时安全保留 .wav）。
    /// </summary>
    public async Task<AudioAttachment?> StopAsync()
    {
        System.Threading.Timer? timerToDispose;
        DetachedCapture detachedMic;
        DetachedCapture detachedSpeaker;

        lock (_sync)
        {
            if (_state == RecordingState.Idle)
            {
                return null;
            }

            _state = RecordingState.Idle;
            _sessionGeneration++;
            timerToDispose = _monitorTimer;
            _monitorTimer = null;
            detachedMic = DetachMicCaptureLocked();
            detachedSpeaker = DetachSpeakerCaptureLocked();
            _micLevel = 0;
            _speakerLevel = 0;
        }

        // 严格在锁外停止并释放采集器（NAudio Dispose 内部会 Join 采集线程）
        await Task.Run(() =>
        {
            try { timerToDispose?.Dispose(); } catch { }
            DisposeDetachedCapture(detachedMic);
            DisposeDetachedCapture(detachedSpeaker);
        });

        string? wavPath;
        TimeSpan duration;
        DateTime startedAt;

        lock (_sync)
        {
            foreach (var (mic, spk) in _joiner.DrainRemaining())
            {
                WriteStereoFrameLocked(mic, spk);
            }

            _joiner.Clear();
            FlushWriterLocked(force: true);
            try { _wavWriter?.Dispose(); } catch { }
            _wavWriter = null;

            wavPath = _activeWavPath;
            _activeWavPath = null;
            duration = TimeSpan.FromSeconds((double)_writtenFrames / TargetSampleRate);
            startedAt = _sessionStartedLocal;
        }

        RaiseStatusSnapshot();

        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
        {
            return null;
        }

        var rawInfo = new FileInfo(wavPath);
        if (rawInfo.Length <= 64 || duration.TotalMilliseconds < 250)
        {
            TryDeleteFile(wavPath);
            return null;
        }

        var finalPath = await Task.Run(() => TryCompressToSingleM4a(wavPath));
        var finalInfo = new FileInfo(finalPath);
        var displayName = L.IsEnglish
            ? $"Meeting {startedAt:HH:mm}"
            : $"会议录音 {startedAt:HH:mm}";

        return new AudioAttachment(
            FilePath: finalPath,
            DisplayName: displayName,
            Duration: duration,
            ByteLength: finalInfo.Length,
            Channels: TargetChannels,
            IsTemporaryRecording: true);
    }

    /// <summary>
    /// 放弃并清理当前录音（例如应用退出时）。
    /// </summary>
    public void CancelAndDiscard()
    {
        System.Threading.Timer? timerToDispose;
        DetachedCapture detachedMic;
        DetachedCapture detachedSpeaker;

        lock (_sync)
        {
            _state = RecordingState.Idle;
            _sessionGeneration++;
            timerToDispose = _monitorTimer;
            _monitorTimer = null;
            detachedMic = DetachMicCaptureLocked();
            detachedSpeaker = DetachSpeakerCaptureLocked();
            _micLevel = 0;
            _speakerLevel = 0;
        }

        try { timerToDispose?.Dispose(); } catch { }
        DisposeDetachedCapture(detachedMic);
        DisposeDetachedCapture(detachedSpeaker);

        string? wavPath;
        lock (_sync)
        {
            try { _wavWriter?.Dispose(); } catch { }
            _wavWriter = null;
            wavPath = _activeWavPath;
            _activeWavPath = null;
            _joiner.Clear();
        }

        TryDeleteFile(wavPath);
        RaiseStatusSnapshot();
    }

    public RecordingStatusSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return new RecordingStatusSnapshot(
                _state,
                TimeSpan.FromSeconds((double)_writtenFrames / TargetSampleRate),
                _state == RecordingState.Recording ? _micLevel : 0f,
                _state == RecordingState.Recording ? _speakerLevel : 0f,
                _micMuted,
                _speakerDeviceName,
                _micDeviceName);
        }
    }

    /// <summary>
    /// 加载用户手动上传或拖入的本地音频文件。
    /// </summary>
    public static Task<AudioAttachment?> LoadExternalAudioFileAsync(string filePath)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || !IsSupportedAudioFile(filePath))
            {
                return null;
            }

            var info = new FileInfo(filePath);
            if (info.Length <= 0)
            {
                return null;
            }

            var duration = TimeSpan.Zero;
            var channels = 1;
            try
            {
                EnsureMediaFoundation();
                using var reader = CreateAudioReader(filePath);
                if (reader is not null)
                {
                    duration = reader.TotalTime;
                    channels = reader.WaveFormat.Channels;
                }
            }
            catch
            {
            }

            return new AudioAttachment(
                FilePath: filePath,
                DisplayName: Path.GetFileName(filePath),
                Duration: duration,
                ByteLength: info.Length,
                Channels: channels,
                IsTemporaryRecording: false);
        });
    }

    /// <summary>
    /// 将录好的音频导出到用户指定位置：
    /// - BalancedMonoM4a：双耳均衡单声道 M4A（最适合耳机/音箱回听）
    /// - SplitStereoM4a：保留左=我 / 右=对方立体声 M4A
    /// - LosslessWav：无损 PCM WAV
    /// </summary>
    public static Task ExportAudioAsync(string sourcePath, string destinationPath, AudioExportMode mode)
    {
        return Task.Run(() =>
        {
            if (!File.Exists(sourcePath))
            {
                throw new FileNotFoundException("Source audio file not found.", sourcePath);
            }

            var fullSource = Path.GetFullPath(sourcePath);
            var fullDest = Path.GetFullPath(destinationPath);
            var samePath = string.Equals(fullSource, fullDest, StringComparison.OrdinalIgnoreCase);

            var destDir = Path.GetDirectoryName(fullDest);
            if (!string.IsNullOrWhiteSpace(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            if (mode == AudioExportMode.SplitStereoM4a &&
                fullSource.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase))
            {
                if (!samePath)
                {
                    File.Copy(fullSource, fullDest, overwrite: true);
                }
                return;
            }

            var writeTarget = samePath
                ? Path.Combine(destDir ?? Path.GetTempPath(), $".export-{Guid.NewGuid():N}{Path.GetExtension(fullDest)}")
                : fullDest;

            try
            {
                EnsureMediaFoundation();
                using (var reader = CreateAudioReader(fullSource)
                    ?? throw new InvalidOperationException("Unable to open audio file for export."))
                {
                    if (mode == AudioExportMode.LosslessWav)
                    {
                        var sampleProvider = reader.ToSampleProvider();
                        var wave16 = sampleProvider.ToWaveProvider16();
                        WaveFileWriter.CreateWaveFile(writeTarget, wave16);
                    }
                    else if (mode == AudioExportMode.SplitStereoM4a)
                    {
                        MediaFoundationEncoder.EncodeToAac(reader, writeTarget, 64_000);
                    }
                    else
                    {
                        // BalancedMonoM4a：将多声道均衡混合为单声道，耳机两耳均衡可听（兼容 2ch 与 5.1/7.1）
                        var sp = reader.ToSampleProvider();
                        IWaveProvider monoProvider = CreateMonoSampleProvider(sp).ToWaveProvider16();
                        MediaFoundationEncoder.EncodeToAac(monoProvider, writeTarget, 48_000);
                    }
                }

                if (samePath)
                {
                    File.Move(writeTarget, fullDest, overwrite: true);
                }
            }
            catch
            {
                if (samePath)
                {
                    TryDeleteFile(writeTarget);
                }

                throw;
            }
        });
    }

    /// <summary>
    /// 为语音转写准备音频切片：
    /// - 当 splitStereoChannels=true 且音频严格为双声道（2ch）时，在本地将立体声拆分为左（我）/右（对方）两路 16kHz 单声道切片，并自动跳过静默声道；
    /// - 否则常规大小直接单文件上传，超长录音自动重采样至 16kHz 并切分为多个有序片段。
    /// </summary>
    public static Task<List<AudioChunkSlice>> PrepareTranscriptionSlicesAsync(
        AudioAttachment audio,
        SttProvider provider,
        CancellationToken cancellationToken,
        bool splitStereoChannels = false,
        bool preferWav = false)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(audio.FilePath))
            {
                throw new FileNotFoundException("Audio file not found.", audio.FilePath);
            }

            // 仅 TrayText 自身录制的 2 声道会议音频代表物理分轨（左=我 / 右=对方）；外部普通立体声/环绕声不开启 Deepgram multichannel
            var isDualRoleMeetingAudio = audio.EffectiveDualRoleStereo;

            if (splitStereoChannels && audio.Channels == 2)
            {
                var splitSlices = provider == SttProvider.HexLocal
                    ? PrepareHexLocalSegmentedStereoSlices(audio.FilePath, cancellationToken)
                    : PrepareSplitStereoSlices(audio.FilePath, provider, cancellationToken, preferWav);
                if (splitSlices is { Count: > 0 })
                {
                    return splitSlices;
                }
            }

            // 本地 Hex CLI 不输出逐句时间戳：对于较长的单轨/混音会议录音（> 45 秒），按自然停顿切成带时间戳的短 WAV 片段
            if (provider == SttProvider.HexLocal && audio.Duration > TimeSpan.FromSeconds(45))
            {
                var monoSlices = PrepareHexLocalSegmentedMonoSlices(audio.FilePath, cancellationToken);
                if (monoSlices is { Count: > 0 })
                {
                    return monoSlices;
                }
            }

            var maxBytes = AudioTranscriptionClient.GetRecommendedMaxSliceBytes(provider);
            var info = new FileInfo(audio.FilePath);

            // 常规长度直接单文件上传（零重编码、最快、且 Deepgram 可直接利用双声道）；
            // 若上游仅接受 WAV（如 Magpie WorkBuddy）且源文件非 WAV，则走下方解码并转 WAV 切片分支
            var canUploadOriginal = !preferWav || string.Equals(audio.Format, "wav", StringComparison.OrdinalIgnoreCase);
            if (canUploadOriginal && info.Length <= maxBytes)
            {
                var bytes = File.ReadAllBytes(audio.FilePath);
                return
                [
                    new AudioChunkSlice(
                        Bytes: bytes,
                        FileName: Path.GetFileName(audio.FilePath),
                        Format: audio.Format,
                        MimeType: audio.MimeType,
                        Channels: audio.Channels,
                        Offset: TimeSpan.Zero,
                        ChannelRole: AudioChannelRole.Mixed,
                        UseMultiChannel: isDualRoleMeetingAudio)
                ];
            }

            // 超长会议自动重采样到 16kHz 并分段编码为 M4A（即便 AAC 编码回退 WAV，每片也严格低于服务端上限）
            EnsureMediaFoundation();
            using var reader = CreateAudioReader(audio.FilePath)
                ?? throw new InvalidOperationException("Unable to decode audio file for chunking.");

            var slices = new List<AudioChunkSlice>();
            var segmentSeconds = provider == SttProvider.OpenRouter ? 300 : 480; // OpenRouter 5分钟/段，其余 8分钟/段
            var sampleProvider = reader.ToSampleProvider();
            var keepStereoForDeepgram = provider == SttProvider.Deepgram && isDualRoleMeetingAudio && sampleProvider.WaveFormat.Channels == 2;
            ISampleProvider channelAdjusted = keepStereoForDeepgram
                ? sampleProvider
                : CreateMonoSampleProvider(sampleProvider);
            ISampleProvider resampled = channelAdjusted.WaveFormat.SampleRate != TargetSampleRate
                ? new WdlResamplingSampleProvider(channelAdjusted, TargetSampleRate)
                : channelAdjusted;

            var wave16 = resampled.ToWaveProvider16();
            var wf = wave16.WaveFormat;
            var bytesPerSecond = wf.AverageBytesPerSecond;
            var targetChunkBytes = (long)bytesPerSecond * segmentSeconds;
            var buffer = new byte[Math.Max(4096, wf.BlockAlign * 2048)];
            var tempDir = GetTempRecordingsDirectory();
            Directory.CreateDirectory(tempDir);

            long totalReadBytes = 0;
            var chunkIndex = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sliceWavPath = Path.Combine(tempDir, $"slice-{Guid.NewGuid():N}.wav");
                var sliceM4aPath = Path.ChangeExtension(sliceWavPath, ".m4a");
                var sliceStartOffset = TimeSpan.FromSeconds((double)totalReadBytes / bytesPerSecond);
                long sliceBytesRead = 0;

                try
                {
                    using (var writer = new WaveFileWriter(sliceWavPath, wf))
                    {
                        while (sliceBytesRead < targetChunkBytes)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var toRead = (int)Math.Min(buffer.Length, targetChunkBytes - sliceBytesRead);
                            toRead -= toRead % wf.BlockAlign;
                            if (toRead <= 0) break;

                            var read = wave16.Read(buffer, 0, toRead);
                            if (read <= 0) break;

                            writer.Write(buffer, 0, read);
                            sliceBytesRead += read;
                            totalReadBytes += read;
                        }
                    }

                    if (sliceBytesRead == 0)
                    {
                        break;
                    }

                    chunkIndex++;
                    var finalSlicePath = preferWav ? sliceWavPath : TryCompressToSingleM4a(sliceWavPath);
                    var sliceBytes = File.ReadAllBytes(finalSlicePath);
                    var isM4a = finalSlicePath.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase);

                    slices.Add(new AudioChunkSlice(
                        Bytes: sliceBytes,
                        FileName: $"part-{chunkIndex:D2}.{(isM4a ? "m4a" : "wav")}",
                        Format: isM4a ? "m4a" : "wav",
                        MimeType: isM4a ? "audio/mp4" : "audio/wav",
                        Channels: wf.Channels,
                        Offset: sliceStartOffset,
                        ChannelRole: AudioChannelRole.Mixed,
                        UseMultiChannel: keepStereoForDeepgram));
                }
                finally
                {
                    TryDeleteFile(sliceWavPath);
                    TryDeleteFile(sliceM4aPath);
                }

                if (sliceBytesRead < targetChunkBytes)
                {
                    break;
                }
            }

            return slices;
        }, cancellationToken);
    }

    private static ISampleProvider CreateMonoSampleProvider(ISampleProvider source)
    {
        var ch = source.WaveFormat.Channels;
        if (ch <= 1) return source;
        if (ch == 2) return new StereoToMonoSampleProvider(source) { LeftVolume = 0.7f, RightVolume = 0.7f };
        return new MultiChannelToMonoSampleProvider(source);
    }

    private sealed class MultiChannelToMonoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _channels;
        private float[] _sourceBuffer = [];

        public MultiChannelToMonoSampleProvider(ISampleProvider source)
        {
            _source = source;
            _channels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            var needed = count * _channels;
            if (_sourceBuffer.Length < needed)
            {
                _sourceBuffer = new float[needed];
            }

            var read = _source.Read(_sourceBuffer, 0, needed);
            var frames = read / _channels;
            var scale = 1.0f / MathF.Sqrt(_channels);
            for (var f = 0; f < frames; f++)
            {
                var baseIdx = f * _channels;
                var sum = 0f;
                for (var c = 0; c < _channels; c++)
                {
                    sum += _sourceBuffer[baseIdx + c];
                }

                buffer[offset + f] = Math.Clamp(sum * scale, -1f, 1f);
            }

            return frames;
        }
    }

    private static List<AudioChunkSlice>? PrepareSplitStereoSlices(
        string filePath,
        SttProvider provider,
        CancellationToken cancellationToken,
        bool preferWav = false)
    {
        EnsureMediaFoundation();
        using var reader = CreateAudioReader(filePath)
            ?? throw new InvalidOperationException("Unable to decode audio file for channel splitting.");

        var sourceChannels = reader.WaveFormat.Channels;
        if (sourceChannels != 2)
        {
            return null;
        }

        var sp = reader.ToSampleProvider();
        ISampleProvider resampled = sp.WaveFormat.SampleRate != TargetSampleRate
            ? new WdlResamplingSampleProvider(sp, TargetSampleRate)
            : sp;

        var channels = resampled.WaveFormat.Channels;
        var monoFormat = new WaveFormat(TargetSampleRate, 16, 1);
        var segmentSeconds = provider == SttProvider.OpenRouter ? 300 : 480;
        var targetFramesPerSlice = (long)TargetSampleRate * segmentSeconds;

        const int blockFrames = 2048;
        var floatBuf = new float[blockFrames * channels];
        var leftPcm = new byte[blockFrames * 2];
        var rightPcm = new byte[blockFrames * 2];

        var tempDir = GetTempRecordingsDirectory();
        Directory.CreateDirectory(tempDir);

        var slices = new List<AudioChunkSlice>();
        long totalFramesRead = 0;
        var chunkIndex = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var leftWavPath = Path.Combine(tempDir, $"split-l-{Guid.NewGuid():N}.wav");
            var leftM4aPath = Path.ChangeExtension(leftWavPath, ".m4a");
            var rightWavPath = Path.Combine(tempDir, $"split-r-{Guid.NewGuid():N}.wav");
            var rightM4aPath = Path.ChangeExtension(rightWavPath, ".m4a");

            var sliceStartOffset = TimeSpan.FromSeconds((double)totalFramesRead / TargetSampleRate);
            long framesInSlice = 0;
            float leftPeak = 0f;
            float rightPeak = 0f;
            long leftActiveFrames = 0;
            long rightActiveFrames = 0;

            try
            {
                using (var leftWriter = new WaveFileWriter(leftWavPath, monoFormat))
                using (var rightWriter = new WaveFileWriter(rightWavPath, monoFormat))
                {
                    while (framesInSlice < targetFramesPerSlice)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var wantFrames = (int)Math.Min(blockFrames, targetFramesPerSlice - framesInSlice);
                        var wantSamples = wantFrames * channels;
                        var readSamples = resampled.Read(floatBuf, 0, wantSamples);
                        var readFrames = readSamples / channels;
                        if (readFrames <= 0)
                        {
                            break;
                        }

                        for (var f = 0; f < readFrames; f++)
                        {
                            var baseIdx = f * channels;
                            var l = Math.Clamp(floatBuf[baseIdx], -1f, 1f);
                            var r = Math.Clamp(floatBuf[baseIdx + 1], -1f, 1f);

                            var absL = MathF.Abs(l);
                            if (absL > leftPeak) leftPeak = absL;
                            if (absL > 0.002f) leftActiveFrames++;

                            var absR = MathF.Abs(r);
                            if (absR > rightPeak) rightPeak = absR;
                            if (absR > 0.002f) rightActiveFrames++;

                            var sL = (short)Math.Clamp((int)MathF.Round(l * short.MaxValue), short.MinValue, short.MaxValue);
                            var sR = (short)Math.Clamp((int)MathF.Round(r * short.MaxValue), short.MinValue, short.MaxValue);
                            leftPcm[f * 2] = (byte)(sL & 0xFF);
                            leftPcm[f * 2 + 1] = (byte)((sL >> 8) & 0xFF);
                            rightPcm[f * 2] = (byte)(sR & 0xFF);
                            rightPcm[f * 2 + 1] = (byte)((sR >> 8) & 0xFF);
                        }

                        var byteCount = readFrames * 2;
                        leftWriter.Write(leftPcm, 0, byteCount);
                        rightWriter.Write(rightPcm, 0, byteCount);
                        framesInSlice += readFrames;
                        totalFramesRead += readFrames;
                    }
                }

                if (framesInSlice == 0)
                {
                    break;
                }

                chunkIndex++;
                var leftSilent = IsTrackSilent(leftPeak, leftActiveFrames, TargetSampleRate);
                var rightSilent = IsTrackSilent(rightPeak, rightActiveFrames, TargetSampleRate);

                if (!leftSilent)
                {
                    var finalLeft = preferWav ? leftWavPath : TryCompressToSingleM4a(leftWavPath);
                    var isM4a = finalLeft.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase);
                    slices.Add(new AudioChunkSlice(
                        Bytes: File.ReadAllBytes(finalLeft),
                        FileName: $"me-part-{chunkIndex:D2}.{(isM4a ? "m4a" : "wav")}",
                        Format: isM4a ? "m4a" : "wav",
                        MimeType: isM4a ? "audio/mp4" : "audio/wav",
                        Channels: 1,
                        Offset: sliceStartOffset,
                        ChannelRole: AudioChannelRole.LocalMic));
                }

                if (!rightSilent)
                {
                    var finalRight = preferWav ? rightWavPath : TryCompressToSingleM4a(rightWavPath);
                    var isM4a = finalRight.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase);
                    slices.Add(new AudioChunkSlice(
                        Bytes: File.ReadAllBytes(finalRight),
                        FileName: $"remote-part-{chunkIndex:D2}.{(isM4a ? "m4a" : "wav")}",
                        Format: isM4a ? "m4a" : "wav",
                        MimeType: isM4a ? "audio/mp4" : "audio/wav",
                        Channels: 1,
                        Offset: sliceStartOffset,
                        ChannelRole: AudioChannelRole.RemoteSpeaker));
                }
            }
            finally
            {
                TryDeleteFile(leftWavPath);
                TryDeleteFile(leftM4aPath);
                TryDeleteFile(rightWavPath);
                TryDeleteFile(rightM4aPath);
            }

            if (framesInSlice < targetFramesPerSlice)
            {
                break;
            }
        }

        return slices.Count > 0 ? slices : null;
    }

    internal static bool IsTrackSilent(float peak, long activeFrames, int sampleRate)
    {
        // 峰值低于 -50dBFS（约 0.003）或整段有效音频不足 120ms，即视为静音轨并跳过上传
        var minActiveFrames = Math.Max(1, (long)(sampleRate * 0.12));
        return peak < 0.003f || activeFrames < minActiveFrames;
    }

    private static List<AudioChunkSlice>? PrepareHexLocalSegmentedStereoSlices(
        string filePath,
        CancellationToken cancellationToken)
    {
        EnsureMediaFoundation();
        using var reader = CreateAudioReader(filePath)
            ?? throw new InvalidOperationException("Unable to decode audio file for local channel splitting.");

        if (reader.WaveFormat.Channels != 2)
        {
            return null;
        }

        var sp = reader.ToSampleProvider();
        ISampleProvider resampled = sp.WaveFormat.SampleRate != TargetSampleRate
            ? new WdlResamplingSampleProvider(sp, TargetSampleRate)
            : sp;

        const int windowSeconds = 300;
        var windowMaxFrames = TargetSampleRate * windowSeconds;
        const int blockFrames = 4096;
        var interleavedBuf = new float[blockFrames * 2];
        var leftWindow = new float[windowMaxFrames];
        var rightWindow = new float[windowMaxFrames];

        var slices = new List<AudioChunkSlice>();
        long totalFramesRead = 0;
        var sliceSerial = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var windowStartFrame = totalFramesRead;
            var framesInWindow = 0;

            while (framesInWindow < windowMaxFrames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var wantFrames = Math.Min(blockFrames, windowMaxFrames - framesInWindow);
                var readSamples = resampled.Read(interleavedBuf, 0, wantFrames * 2);
                var readFrames = readSamples / 2;
                if (readFrames <= 0)
                {
                    break;
                }

                for (var f = 0; f < readFrames; f++)
                {
                    leftWindow[framesInWindow + f] = Math.Clamp(interleavedBuf[f * 2], -1f, 1f);
                    rightWindow[framesInWindow + f] = Math.Clamp(interleavedBuf[f * 2 + 1], -1f, 1f);
                }

                framesInWindow += readFrames;
                totalFramesRead += readFrames;
            }

            if (framesInWindow == 0)
            {
                break;
            }

            var leftSpan = leftWindow.AsSpan(0, framesInWindow);
            var rightSpan = rightWindow.AsSpan(0, framesInWindow);

            foreach (var seg in SpeechSegmentDetector.DetectSegments(leftSpan, TargetSampleRate, maxSegmentSeconds: 25.0))
            {
                cancellationToken.ThrowIfCancellationRequested();
                sliceSerial++;
                var wavBytes = BuildMono16WavBytes(leftSpan.Slice(seg.StartFrame, seg.FrameCount), TargetSampleRate);
                var offset = TimeSpan.FromSeconds((double)(windowStartFrame + seg.StartFrame) / TargetSampleRate);
                var duration = TimeSpan.FromSeconds((double)seg.FrameCount / TargetSampleRate);
                slices.Add(new AudioChunkSlice(
                    Bytes: wavBytes,
                    FileName: $"me-seg-{sliceSerial:D3}.wav",
                    Format: "wav",
                    MimeType: "audio/wav",
                    Channels: 1,
                    Offset: offset,
                    ChannelRole: AudioChannelRole.LocalMic,
                    Duration: duration));
            }

            foreach (var seg in SpeechSegmentDetector.DetectSegments(rightSpan, TargetSampleRate, maxSegmentSeconds: 25.0))
            {
                cancellationToken.ThrowIfCancellationRequested();
                sliceSerial++;
                var wavBytes = BuildMono16WavBytes(rightSpan.Slice(seg.StartFrame, seg.FrameCount), TargetSampleRate);
                var offset = TimeSpan.FromSeconds((double)(windowStartFrame + seg.StartFrame) / TargetSampleRate);
                var duration = TimeSpan.FromSeconds((double)seg.FrameCount / TargetSampleRate);
                slices.Add(new AudioChunkSlice(
                    Bytes: wavBytes,
                    FileName: $"remote-seg-{sliceSerial:D3}.wav",
                    Format: "wav",
                    MimeType: "audio/wav",
                    Channels: 1,
                    Offset: offset,
                    ChannelRole: AudioChannelRole.RemoteSpeaker,
                    Duration: duration));
            }

            if (framesInWindow < windowMaxFrames)
            {
                break;
            }
        }

        if (slices.Count == 0)
        {
            return null;
        }

        slices.Sort((a, b) =>
        {
            var cmp = a.Offset.CompareTo(b.Offset);
            if (cmp != 0) return cmp;
            return a.ChannelRole.CompareTo(b.ChannelRole);
        });
        return slices;
    }

    private static List<AudioChunkSlice>? PrepareHexLocalSegmentedMonoSlices(
        string filePath,
        CancellationToken cancellationToken)
    {
        EnsureMediaFoundation();
        using var reader = CreateAudioReader(filePath)
            ?? throw new InvalidOperationException("Unable to decode audio file for local segmentation.");

        var mono = CreateMonoSampleProvider(reader.ToSampleProvider());
        ISampleProvider resampled = mono.WaveFormat.SampleRate != TargetSampleRate
            ? new WdlResamplingSampleProvider(mono, TargetSampleRate)
            : mono;

        const int windowSeconds = 300;
        var windowMaxFrames = TargetSampleRate * windowSeconds;
        var monoWindow = new float[windowMaxFrames];

        var slices = new List<AudioChunkSlice>();
        long totalFramesRead = 0;
        var sliceSerial = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var windowStartFrame = totalFramesRead;
            var framesInWindow = 0;

            while (framesInWindow < windowMaxFrames)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var wantFrames = Math.Min(4096, windowMaxFrames - framesInWindow);
                var readFrames = resampled.Read(monoWindow, framesInWindow, wantFrames);
                if (readFrames <= 0)
                {
                    break;
                }

                framesInWindow += readFrames;
                totalFramesRead += readFrames;
            }

            if (framesInWindow == 0)
            {
                break;
            }

            var span = monoWindow.AsSpan(0, framesInWindow);
            foreach (var seg in SpeechSegmentDetector.DetectSegments(span, TargetSampleRate, maxSegmentSeconds: 30.0))
            {
                cancellationToken.ThrowIfCancellationRequested();
                sliceSerial++;
                var wavBytes = BuildMono16WavBytes(span.Slice(seg.StartFrame, seg.FrameCount), TargetSampleRate);
                var offset = TimeSpan.FromSeconds((double)(windowStartFrame + seg.StartFrame) / TargetSampleRate);
                var duration = TimeSpan.FromSeconds((double)seg.FrameCount / TargetSampleRate);
                slices.Add(new AudioChunkSlice(
                    Bytes: wavBytes,
                    FileName: $"seg-{sliceSerial:D3}.wav",
                    Format: "wav",
                    MimeType: "audio/wav",
                    Channels: 1,
                    Offset: offset,
                    ChannelRole: AudioChannelRole.Mixed,
                    Duration: duration));
            }

            if (framesInWindow < windowMaxFrames)
            {
                break;
            }
        }

        return slices.Count > 0 ? slices : null;
    }

    internal static byte[] BuildMono16WavBytes(ReadOnlySpan<float> monoSamples, int sampleRate)
    {
        var dataSize = monoSamples.Length * 2;
        var wav = new byte[44 + dataSize];
        var span = wav.AsSpan();

        // RIFF header
        span[0] = (byte)'R';
        span[1] = (byte)'I';
        span[2] = (byte)'F';
        span[3] = (byte)'F';
        BinaryPrimitives.WriteInt32LittleEndian(span[4..8], 36 + dataSize);
        span[8] = (byte)'W';
        span[9] = (byte)'A';
        span[10] = (byte)'V';
        span[11] = (byte)'E';

        // fmt chunk
        span[12] = (byte)'f';
        span[13] = (byte)'m';
        span[14] = (byte)'t';
        span[15] = (byte)' ';
        BinaryPrimitives.WriteInt32LittleEndian(span[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..22], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(span[22..24], 1); // Mono
        BinaryPrimitives.WriteInt32LittleEndian(span[24..28], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..32], sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..34], 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..36], 16);

        // data chunk
        span[36] = (byte)'d';
        span[37] = (byte)'a';
        span[38] = (byte)'t';
        span[39] = (byte)'a';
        BinaryPrimitives.WriteInt32LittleEndian(span[40..44], dataSize);

        for (var i = 0; i < monoSamples.Length; i++)
        {
            var clamped = Math.Clamp(monoSamples[i], -1f, 1f);
            var pcm = (short)Math.Clamp((int)MathF.Round(clamped * short.MaxValue), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(44 + i * 2, 2), pcm);
        }

        return wav;
    }

    private void StartSpeakerCapture(long expectedGeneration, MMDevice? preselectedDevice)
    {
        MMDevice? device = preselectedDevice;
        WasapiLoopbackCapture? capture = null;
        string? warning = null;

        try
        {
            device ??= FindBestRenderDevice();
            if (device is null)
            {
                lock (_sync)
                {
                    if (_sessionGeneration == expectedGeneration)
                    {
                        _speakerReady = false;
                    }
                }
                return;
            }

            capture = new WasapiLoopbackCapture(device);
            var resampler = new ChannelResampler(capture.WaveFormat, TargetSampleRate, ChunkSamples);
            capture.DataAvailable += OnSpeakerDataAvailable;
            capture.RecordingStopped += OnSpeakerRecordingStopped;

            bool shouldStart;
            lock (_sync)
            {
                shouldStart = !_disposed && _sessionGeneration == expectedGeneration && _state != RecordingState.Idle;
            }

            if (!shouldStart)
            {
                DisposeDetachedCapture(new DetachedCapture(capture, device, IsSpeaker: true));
                return;
            }

            // 先在锁外启动新采集器（回调已有 ReferenceEquals 守卫不会写入脏数据），再进锁发布，彻底消除 StopAsync 与 StartRecording 的竞态
            capture.StartRecording();

            DetachedCapture oldCapture;
            bool installed;
            lock (_sync)
            {
                if (_disposed || _sessionGeneration != expectedGeneration || _state == RecordingState.Idle)
                {
                    installed = false;
                    oldCapture = default;
                }
                else
                {
                    oldCapture = DetachSpeakerCaptureLocked();
                    _speakerDevice = device;
                    _currentSpeakerDeviceId = device.ID;
                    _speakerDeviceName = device.FriendlyName;
                    _speakerCapture = capture;
                    _speakerResampler = resampler;
                    _speakerReady = true;
                    installed = true;
                }
            }

            if (!installed)
            {
                DisposeDetachedCapture(new DetachedCapture(capture, device, IsSpeaker: true));
                return;
            }

            DisposeDetachedCapture(oldCapture);
        }
        catch (Exception ex)
        {
            DetachedCapture rollback = default;
            lock (_sync)
            {
                if (ReferenceEquals(_speakerCapture, capture))
                {
                    rollback = DetachSpeakerCaptureLocked();
                }
                else if (_sessionGeneration == expectedGeneration && _speakerCapture is null)
                {
                    _speakerReady = false;
                }
            }

            if (rollback.Capture is not null || rollback.Device is not null)
            {
                DisposeDetachedCapture(rollback);
            }
            else
            {
                DisposeDetachedCapture(new DetachedCapture(capture, device, IsSpeaker: true));
            }

            warning = $"Speaker capture unavailable: {ex.Message}";
        }

        if (!string.IsNullOrWhiteSpace(warning))
        {
            WarningOccurred?.Invoke(this, warning);
        }
    }

    private void StartMicCapture(long expectedGeneration)
    {
        MMDevice? device = null;
        WasapiCapture? capture = null;
        string? warning = null;

        try
        {
            using (var enumerator = new MMDeviceEnumerator())
            {
                try
                {
                    device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                }
                catch
                {
                }

                if (device is null)
                {
                    try
                    {
                        device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
                    }
                    catch
                    {
                    }
                }
            }

            if (device is null)
            {
                lock (_sync)
                {
                    if (_sessionGeneration == expectedGeneration && _micCapture is null)
                    {
                        _micReady = false;
                    }
                }
                return;
            }

            capture = new WasapiCapture(device);
            var resampler = new ChannelResampler(capture.WaveFormat, TargetSampleRate, ChunkSamples);
            capture.DataAvailable += OnMicDataAvailable;
            capture.RecordingStopped += OnMicRecordingStopped;

            bool shouldStart;
            lock (_sync)
            {
                shouldStart = !_disposed && _sessionGeneration == expectedGeneration && _state != RecordingState.Idle;
            }

            if (!shouldStart)
            {
                DisposeDetachedCapture(new DetachedCapture(capture, device, IsSpeaker: false));
                return;
            }

            capture.StartRecording();

            DetachedCapture oldCapture;
            bool installed;
            lock (_sync)
            {
                if (_disposed || _sessionGeneration != expectedGeneration || _state == RecordingState.Idle)
                {
                    installed = false;
                    oldCapture = default;
                }
                else
                {
                    oldCapture = DetachMicCaptureLocked();
                    _micDevice = device;
                    _micDeviceName = device.FriendlyName;
                    _micCapture = capture;
                    _micResampler = resampler;
                    _micReady = true;
                    installed = true;
                }
            }

            if (!installed)
            {
                DisposeDetachedCapture(new DetachedCapture(capture, device, IsSpeaker: false));
                return;
            }

            DisposeDetachedCapture(oldCapture);
        }
        catch (Exception ex)
        {
            DetachedCapture rollback = default;
            lock (_sync)
            {
                if (ReferenceEquals(_micCapture, capture))
                {
                    rollback = DetachMicCaptureLocked();
                }
                else if (_sessionGeneration == expectedGeneration && _micCapture is null)
                {
                    _micReady = false;
                }
            }

            if (rollback.Capture is not null || rollback.Device is not null)
            {
                DisposeDetachedCapture(rollback);
            }
            else
            {
                DisposeDetachedCapture(new DetachedCapture(capture, device, IsSpeaker: false));
            }

            warning = $"Microphone capture unavailable: {ex.Message}";
        }

        if (!string.IsNullOrWhiteSpace(warning))
        {
            WarningOccurred?.Invoke(this, warning);
        }
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;

        lock (_sync)
        {
            if (_state != RecordingState.Recording || !ReferenceEquals(sender, _micCapture) || _micResampler is null) return;
            var chunks = _micResampler.FeedBytes(e.Buffer, e.BytesRecorded, muted: _micMuted);
            foreach (var chunk in chunks)
            {
                _micLevel = _micMuted ? 0f : AudioStreamJoiner.ComputePeakLevel(chunk);
                _joiner.PushMic(chunk);
            }

            DrainAlignedPairsLocked();
        }
    }

    private void OnSpeakerDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;

        lock (_sync)
        {
            if (_state != RecordingState.Recording || !ReferenceEquals(sender, _speakerCapture) || _speakerResampler is null) return;
            var chunks = _speakerResampler.FeedBytes(e.Buffer, e.BytesRecorded, muted: false);
            foreach (var chunk in chunks)
            {
                _speakerLevel = AudioStreamJoiner.ComputePeakLevel(chunk);
                _joiner.PushSpeaker(chunk);
            }

            DrainAlignedPairsLocked();
        }
    }

    private void OnMicRecordingStopped(object? sender, StoppedEventArgs e)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(sender, _micCapture)) return;
            _micReady = false;
            _micLevel = 0;
        }
    }

    private void OnSpeakerRecordingStopped(object? sender, StoppedEventArgs e)
    {
        lock (_sync)
        {
            if (!ReferenceEquals(sender, _speakerCapture)) return;
            _speakerReady = false;
            _speakerLevel = 0;
        }
    }

    private void DrainAlignedPairsLocked()
    {
        while (_joiner.TryPopPair(_micReady, _speakerReady, out var mic, out var spk))
        {
            WriteStereoFrameLocked(mic, spk);
        }

        FlushWriterLocked(force: false);
    }

    private void WriteStereoFrameLocked(float[] mic, float[] speaker)
    {
        if (_wavWriter is null) return;
        var interleaved = AudioStreamJoiner.InterleaveStereo16(mic, speaker);
        _wavWriter.Write(interleaved, 0, interleaved.Length);
        _writtenFrames += Math.Max(mic.Length, speaker.Length);
    }

    private void WriteSilenceBridgeLocked(int milliseconds)
    {
        if (_wavWriter is null || milliseconds <= 0) return;
        var frames = TargetSampleRate * milliseconds / 1000;
        var silence = new byte[frames * TargetChannels * 2];
        _wavWriter.Write(silence, 0, silence.Length);
        _writtenFrames += frames;
    }

    private void FlushWriterLocked(bool force)
    {
        if (_wavWriter is null) return;
        var now = DateTime.UtcNow;
        if (force || (now - _lastFlushUtc).TotalMilliseconds >= 1000)
        {
            _wavWriter.Flush();
            _lastFlushUtc = now;
        }
    }

    private int _monitorTicks;

    private void OnMonitorTick(object? state)
    {
        // 防重入：避免蓝牙耳机切换等 COM 慢调用导致线程池回调堆积
        if (Interlocked.Exchange(ref _monitorRunning, 1) != 0)
        {
            return;
        }

        try
        {
            RecordingStatusSnapshot? snapshot = null;
            bool shouldCheckDevices = false;
            bool needMicRetry = false;
            bool needSpeakerRetry = false;
            string? currentSpeakerId = null;
            long generation = 0;

            lock (_sync)
            {
                if (_state == RecordingState.Idle || _disposed) return;

                _monitorTicks++;

                // 电平平滑衰减（当 WASAPI Loopback 在静音期停止回调时，电平条平滑归零）
                _micLevel *= 0.72f;
                _speakerLevel *= 0.72f;
                if (_micLevel < 0.005f) _micLevel = 0f;
                if (_speakerLevel < 0.005f) _speakerLevel = 0f;

                if (_state == RecordingState.Recording && _monitorTicks % 10 == 0)
                {
                    shouldCheckDevices = true;
                    needMicRetry = !_micReady;
                    needSpeakerRetry = !_speakerReady;
                    currentSpeakerId = _currentSpeakerDeviceId;
                    generation = _sessionGeneration;
                }

                snapshot = new RecordingStatusSnapshot(
                    _state,
                    TimeSpan.FromSeconds((double)_writtenFrames / TargetSampleRate),
                    _state == RecordingState.Recording ? _micLevel : 0f,
                    _state == RecordingState.Recording ? _speakerLevel : 0f,
                    _micMuted,
                    _speakerDeviceName,
                    _micDeviceName);
            }

            if (snapshot.HasValue)
            {
                StatusUpdated?.Invoke(this, snapshot.Value);
            }

            // 每 2 秒（10 × 200ms）在锁外做 COM 活跃设备枚举与热切换，绝不阻塞音频帧写入
            if (shouldCheckDevices)
            {
                if (needMicRetry)
                {
                    StartMicCapture(generation);
                }

                CheckActiveSpeakerSwitch(generation, needSpeakerRetry, currentSpeakerId);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _monitorRunning, 0);
        }
    }

    private void CheckActiveSpeakerSwitch(long expectedGeneration, bool needSpeakerRetry, string? currentSpeakerId)
    {
        MMDevice? candidate = null;
        try
        {
            candidate = FindBestRenderDevice();
            if (candidate is null) return;

            if (needSpeakerRetry)
            {
                var dev = candidate;
                candidate = null;
                StartSpeakerCapture(expectedGeneration, dev);
                return;
            }

            bool shouldSwitch = false;
            lock (_sync)
            {
                if (_disposed || _sessionGeneration != expectedGeneration || _state != RecordingState.Recording)
                {
                    return;
                }

                if (string.Equals(candidate.ID, currentSpeakerId, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingSpeakerDeviceId = null;
                    _pendingSpeakerConfirmCount = 0;
                    return;
                }

                if (string.Equals(_pendingSpeakerDeviceId, candidate.ID, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingSpeakerConfirmCount++;
                }
                else
                {
                    _pendingSpeakerDeviceId = candidate.ID;
                    _pendingSpeakerConfirmCount = 1;
                }

                if (_pendingSpeakerConfirmCount >= EndpointSwitchConfirmations)
                {
                    _pendingSpeakerDeviceId = null;
                    _pendingSpeakerConfirmCount = 0;
                    shouldSwitch = true;
                }
            }

            if (shouldSwitch)
            {
                var dev = candidate;
                candidate = null;
                StartSpeakerCapture(expectedGeneration, dev);
            }
        }
        catch
        {
        }
        finally
        {
            try { candidate?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 借鉴 fastrepl/anarlog 的 render_device_in_use：
    /// 优先选择当前有外部活跃音频会话（如 Teams / Zoom / 浏览器会议）的播放设备；
    /// 若默认播放设备本身正在发声，则直接用默认设备。
    /// 严格释放所有非返回的 MMDevice COM 对象，避免长期会议轮询泄漏句柄。
    /// </summary>
    private static MMDevice? FindBestRenderDevice()
    {
        MMDevice? defaultDevice = null;
        MMDevice? chosen = null;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            try
            {
                defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            }
            catch
            {
            }

            if (defaultDevice is not null && HasForeignActiveAudioSession(defaultDevice))
            {
                var result = defaultDevice;
                defaultDevice = null;
                return result;
            }

            var selfPid = (uint)Environment.ProcessId;
            var activeDevices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var dev in activeDevices)
            {
                if (chosen is not null)
                {
                    try { dev.Dispose(); } catch { }
                    continue;
                }

                if (defaultDevice is not null && string.Equals(dev.ID, defaultDevice.ID, StringComparison.OrdinalIgnoreCase))
                {
                    try { dev.Dispose(); } catch { }
                    continue;
                }

                if (HasForeignActiveAudioSession(dev, selfPid))
                {
                    chosen = dev;
                }
                else
                {
                    try { dev.Dispose(); } catch { }
                }
            }

            if (chosen is not null)
            {
                try { defaultDevice?.Dispose(); } catch { }
                defaultDevice = null;
                var result = chosen;
                chosen = null;
                return result;
            }

            var fallback = defaultDevice;
            defaultDevice = null;
            return fallback;
        }
        catch
        {
            try { chosen?.Dispose(); } catch { }
            try { defaultDevice?.Dispose(); } catch { }
            return null;
        }
    }

    private static bool HasForeignActiveAudioSession(MMDevice device, uint? selfPidOverride = null)
    {
        var found = false;
        try
        {
            var selfPid = selfPidOverride ?? (uint)Environment.ProcessId;
            var sessions = device.AudioSessionManager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                using var session = sessions[i];
                if (!found && session.State == AudioSessionState.AudioSessionStateActive)
                {
                    var pid = session.GetProcessID;
                    if (pid != 0 && pid != selfPid)
                    {
                        found = true;
                    }
                }
            }
        }
        catch
        {
        }

        return found;
    }

    private static string TryCompressToSingleM4a(string wavPath)
    {
        var m4aPath = Path.ChangeExtension(wavPath, ".m4a");
        try
        {
            EnsureMediaFoundation();
            using (var reader = new WaveFileReader(wavPath))
            {
                MediaFoundationEncoder.EncodeToAac(reader, m4aPath, 64_000);
            }

            if (File.Exists(m4aPath) && new FileInfo(m4aPath).Length > 128)
            {
                TryDeleteFile(wavPath);
                return m4aPath;
            }
        }
        catch
        {
            TryDeleteFile(m4aPath);
        }

        // 若系统缺少 Media Foundation AAC 编码器（如部分精简版 Windows），保留原 WAV 不丢失录音
        return wavPath;
    }

    private static WaveStream? CreateAudioReader(string path)
    {
        if (path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            return new WaveFileReader(path);
        }

        return new MediaFoundationReader(path);
    }

    private static void EnsureMediaFoundation()
    {
        lock (MediaFoundationLock)
        {
            if (_mediaFoundationInitialized) return;
            MediaFoundationApi.Startup();
            _mediaFoundationInitialized = true;
        }
    }

    private void RaiseStatusSnapshot()
    {
        StatusUpdated?.Invoke(this, GetSnapshot());
    }

    private DetachedCapture DetachMicCaptureLocked()
    {
        var cap = _micCapture;
        var dev = _micDevice;
        _micCapture = null;
        _micDevice = null;
        _micResampler = null;
        _micReady = false;
        return new DetachedCapture(cap, dev, IsSpeaker: false);
    }

    private DetachedCapture DetachSpeakerCaptureLocked()
    {
        var cap = _speakerCapture;
        var dev = _speakerDevice;
        _speakerCapture = null;
        _speakerDevice = null;
        _speakerResampler = null;
        _speakerReady = false;
        return new DetachedCapture(cap, dev, IsSpeaker: true);
    }

    private void DisposeDetachedCapture(DetachedCapture detached)
    {
        if (detached.Capture is not null)
        {
            if (detached.IsSpeaker)
            {
                detached.Capture.DataAvailable -= OnSpeakerDataAvailable;
                detached.Capture.RecordingStopped -= OnSpeakerRecordingStopped;
            }
            else
            {
                detached.Capture.DataAvailable -= OnMicDataAvailable;
                detached.Capture.RecordingStopped -= OnMicRecordingStopped;
            }

            try { detached.Capture.StopRecording(); } catch { }
            try { detached.Capture.Dispose(); } catch { }
        }

        try { detached.Device?.Dispose(); } catch { }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }

        CancelAndDiscard();
    }

    /// <summary>
    /// 轻量有状态线性重采样器：将任意 WASAPI 设备格式（32-bit float / 16-bit / 24-bit / 32-bit PCM，任意声道数与采样率）
    /// 转换为统一 16kHz 单声道定长 float 块，无 COM 线程套间依赖。
    /// </summary>
    private sealed class ChannelResampler
    {
        private readonly WaveFormat _format;
        private readonly double _step;
        private readonly int _chunkSize;
        private readonly float[] _outBuffer;
        private int _outPos;
        private double _phase;
        private float _prevSample;
        private bool _hasPrev;

        public ChannelResampler(WaveFormat format, int targetSampleRate, int chunkSize)
        {
            _format = format;
            _step = (double)format.SampleRate / targetSampleRate;
            _chunkSize = chunkSize;
            _outBuffer = new float[chunkSize];
        }

        public void Reset()
        {
            _outPos = 0;
            _phase = 0;
            _prevSample = 0;
            _hasPrev = false;
        }

        public List<float[]> FeedBytes(byte[] buffer, int bytesRecorded, bool muted)
        {
            var results = new List<float[]>();
            var channels = Math.Max(1, _format.Channels);
            var bytesPerSample = Math.Max(1, _format.BitsPerSample / 8);
            var frameBytes = channels * bytesPerSample;
            if (frameBytes <= 0 || bytesRecorded < frameBytes) return results;

            var frameCount = bytesRecorded / frameBytes;
            var mono = new float[frameCount];
            var isFloat = _format.Encoding == WaveFormatEncoding.IeeeFloat ||
                          (_format is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));

            if (!muted)
            {
                for (var f = 0; f < frameCount; f++)
                {
                    var sum = 0f;
                    var frameOffset = f * frameBytes;
                    for (var c = 0; c < channels; c++)
                    {
                        var offset = frameOffset + c * bytesPerSample;
                        sum += ReadSample(buffer, offset, bytesPerSample, isFloat);
                    }

                    mono[f] = sum / channels;
                }
            }

            if (frameCount == 0) return results;

            if (Math.Abs(_step - 1.0) < 0.0001)
            {
                for (var i = 0; i < frameCount; i++)
                {
                    EmitSample(mono[i], results);
                }

                return results;
            }

            if (!_hasPrev)
            {
                _prevSample = mono[0];
                _hasPrev = true;
            }

            var pos = _phase;
            while (pos < frameCount)
            {
                var idx = (int)Math.Floor(pos);
                var frac = (float)(pos - idx);
                var s0 = idx <= 0 ? _prevSample : mono[idx - 1];
                var s1 = mono[idx];
                EmitSample(s0 + (s1 - s0) * frac, results);
                pos += _step;
            }

            _phase = pos - frameCount;
            _prevSample = mono[frameCount - 1];
            return results;
        }

        private void EmitSample(float sample, List<float[]> results)
        {
            _outBuffer[_outPos++] = sample;
            if (_outPos >= _chunkSize)
            {
                var copy = new float[_chunkSize];
                Array.Copy(_outBuffer, copy, _chunkSize);
                results.Add(copy);
                _outPos = 0;
            }
        }

        private static float ReadSample(byte[] buf, int offset, int bytesPerSample, bool isFloat)
        {
            if (isFloat && bytesPerSample == 4)
            {
                return BitConverter.ToSingle(buf, offset);
            }

            return bytesPerSample switch
            {
                2 => BitConverter.ToInt16(buf, offset) / 32768f,
                3 => (((sbyte)buf[offset + 2] << 16) | (buf[offset + 1] << 8) | buf[offset]) / 8388608f,
                4 => BitConverter.ToInt32(buf, offset) / 2147483648f,
                _ => 0f
            };
        }
    }
}
