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
    private bool _micMuted;
    private bool _micReady;
    private bool _speakerReady;
    private float _micLevel;
    private float _speakerLevel;
    private long _writtenFrames;
    private DateTime _lastFlushUtc = DateTime.UtcNow;
    private DateTime _sessionStartedLocal;
    private bool _disposed;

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
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TrayText",
            "recordings-tmp");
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
                _lastFlushUtc = DateTime.UtcNow;

                StartSpeakerCaptureLocked();
                StartMicCaptureLocked();

                if (!_speakerReady && !_micReady)
                {
                    CleanupCaptureLocked();
                    TryDeleteFile(_activeWavPath);
                    _activeWavPath = null;
                    errorMessage = L.IsEnglish
                        ? "No available microphone or audio output device was found."
                        : "未检测到可用的麦克风或系统音频输出设备。";
                    return false;
                }

                _state = RecordingState.Recording;
                _monitorTimer = new System.Threading.Timer(OnMonitorTick, null, 200, 200);
            }
            catch (Exception ex)
            {
                CleanupCaptureLocked();
                TryDeleteFile(_activeWavPath);
                _activeWavPath = null;
                _state = RecordingState.Idle;
                errorMessage = ex.Message;
                return false;
            }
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
        lock (_sync)
        {
            if (_state != RecordingState.Paused) return;
            _joiner.Clear();
            _micResampler?.Reset();
            _speakerResampler?.Reset();

            // 恢复续录前补 120ms 极短静音过渡，避免两段衔接处出现爆音
            WriteSilenceBridgeLocked(120);

            if (!_speakerReady)
            {
                StartSpeakerCaptureLocked();
            }

            if (!_micReady)
            {
                StartMicCaptureLocked();
            }

            _state = RecordingState.Recording;
        }

        RaiseStatusSnapshot();
    }

    public void TogglePause()
    {
        if (State == RecordingState.Recording) Pause();
        else if (State == RecordingState.Paused) Resume();
    }

    /// <summary>
    /// 停止录音，刷出尾帧并关闭临时 WAV，然后在后台编码为单个 .m4a 文件（失败时安全保留 .wav）。
    /// </summary>
    public async Task<AudioAttachment?> StopAsync()
    {
        string? wavPath;
        TimeSpan duration;
        DateTime startedAt;

        lock (_sync)
        {
            if (_state == RecordingState.Idle)
            {
                return null;
            }

            _state = RecordingState.Idle;
            _monitorTimer?.Dispose();
            _monitorTimer = null;

            StopCapturesLocked();

            foreach (var (mic, spk) in _joiner.DrainRemaining())
            {
                WriteStereoFrameLocked(mic, spk);
            }

            _joiner.Clear();
            FlushWriterLocked(force: true);
            _wavWriter?.Dispose();
            _wavWriter = null;

            wavPath = _activeWavPath;
            _activeWavPath = null;
            duration = TimeSpan.FromSeconds((double)_writtenFrames / TargetSampleRate);
            startedAt = _sessionStartedLocal;
            _micLevel = 0;
            _speakerLevel = 0;
            _micReady = false;
            _speakerReady = false;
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
        string? wavPath;
        lock (_sync)
        {
            _state = RecordingState.Idle;
            _monitorTimer?.Dispose();
            _monitorTimer = null;
            CleanupCaptureLocked();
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

            var destDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            if (mode == AudioExportMode.SplitStereoM4a &&
                sourcePath.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(sourcePath, destinationPath, overwrite: true);
                return;
            }

            EnsureMediaFoundation();
            using var reader = CreateAudioReader(sourcePath)
                ?? throw new InvalidOperationException("Unable to open audio file for export.");

            if (mode == AudioExportMode.LosslessWav)
            {
                var sampleProvider = reader.ToSampleProvider();
                var wave16 = sampleProvider.ToWaveProvider16();
                WaveFileWriter.CreateWaveFile(destinationPath, wave16);
                return;
            }

            if (mode == AudioExportMode.SplitStereoM4a)
            {
                MediaFoundationEncoder.EncodeToAac(reader, destinationPath, 64_000);
                return;
            }

            // BalancedMonoM4a：将双声道（左=我，右=对方）均衡混合为单声道，耳机两耳均衡可听
            var sp = reader.ToSampleProvider();
            IWaveProvider monoProvider = sp.WaveFormat.Channels >= 2
                ? new StereoToMonoSampleProvider(sp) { LeftVolume = 0.7f, RightVolume = 0.7f }.ToWaveProvider16()
                : sp.ToWaveProvider16();

            MediaFoundationEncoder.EncodeToAac(monoProvider, destinationPath, 48_000);
        });
    }

    /// <summary>
    /// 为语音转写准备音频切片：文件小于服务端单次上限时直接单次上传；超长录音自动切分为多个有序片段。
    /// </summary>
    public static Task<List<AudioChunkSlice>> PrepareTranscriptionSlicesAsync(
        AudioAttachment audio,
        SttProvider provider,
        CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(audio.FilePath))
            {
                throw new FileNotFoundException("Audio file not found.", audio.FilePath);
            }

            var maxBytes = AudioTranscriptionClient.GetRecommendedMaxSliceBytes(provider);
            var info = new FileInfo(audio.FilePath);

            // 常规长度直接单文件上传（零重编码、最快、且 Deepgram 可直接利用双声道）
            if (info.Length <= maxBytes)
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
                        Offset: TimeSpan.Zero)
                ];
            }

            // 超长会议自动按 ~10 分钟切片并编码为 M4A（每片约 3.5~4.5 MB，远低于 25MB/Base64 上限）
            EnsureMediaFoundation();
            using var reader = CreateAudioReader(audio.FilePath)
                ?? throw new InvalidOperationException("Unable to decode audio file for chunking.");

            var slices = new List<AudioChunkSlice>();
            var segmentSeconds = provider == SttProvider.OpenRouter ? 420 : 600; // OpenRouter 7分钟/段，其余 10分钟/段
            var sampleProvider = reader.ToSampleProvider();
            var channels = provider == SttProvider.Deepgram ? Math.Min(2, sampleProvider.WaveFormat.Channels) : 1;
            var source = channels == 1 && sampleProvider.WaveFormat.Channels >= 2
                ? new StereoToMonoSampleProvider(sampleProvider) { LeftVolume = 0.7f, RightVolume = 0.7f }
                : sampleProvider;

            var wave16 = source.ToWaveProvider16();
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
                    var finalSlicePath = TryCompressToSingleM4a(sliceWavPath);
                    var sliceBytes = File.ReadAllBytes(finalSlicePath);
                    var isM4a = finalSlicePath.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase);

                    slices.Add(new AudioChunkSlice(
                        Bytes: sliceBytes,
                        FileName: $"part-{chunkIndex:D2}.{(isM4a ? "m4a" : "wav")}",
                        Format: isM4a ? "m4a" : "wav",
                        MimeType: isM4a ? "audio/mp4" : "audio/wav",
                        Channels: wf.Channels,
                        Offset: sliceStartOffset));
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

    private void StartSpeakerCaptureLocked()
    {
        DisposeSpeakerCaptureLocked();
        try
        {
            var device = FindBestRenderDevice();
            if (device is null)
            {
                _speakerReady = false;
                return;
            }

            _speakerDevice = device;
            _currentSpeakerDeviceId = device.ID;
            _speakerDeviceName = device.FriendlyName;
            _speakerCapture = new WasapiLoopbackCapture(device);
            _speakerResampler = new ChannelResampler(_speakerCapture.WaveFormat, TargetSampleRate, ChunkSamples);
            _speakerCapture.DataAvailable += OnSpeakerDataAvailable;
            _speakerCapture.RecordingStopped += OnSpeakerRecordingStopped;
            _speakerCapture.StartRecording();
            _speakerReady = true;
        }
        catch (Exception ex)
        {
            DisposeSpeakerCaptureLocked();
            _speakerReady = false;
            WarningOccurred?.Invoke(this, $"Speaker capture unavailable: {ex.Message}");
        }
    }

    private void StartMicCaptureLocked()
    {
        DisposeMicCaptureLocked();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            MMDevice? device = null;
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

            if (device is null)
            {
                _micReady = false;
                return;
            }

            _micDevice = device;
            _micDeviceName = device.FriendlyName;
            _micCapture = new WasapiCapture(device);
            _micResampler = new ChannelResampler(_micCapture.WaveFormat, TargetSampleRate, ChunkSamples);
            _micCapture.DataAvailable += OnMicDataAvailable;
            _micCapture.RecordingStopped += OnMicRecordingStopped;
            _micCapture.StartRecording();
            _micReady = true;
        }
        catch (Exception ex)
        {
            DisposeMicCaptureLocked();
            _micReady = false;
            WarningOccurred?.Invoke(this, $"Microphone capture unavailable: {ex.Message}");
        }
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;

        lock (_sync)
        {
            if (_state != RecordingState.Recording || _micResampler is null) return;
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
            if (_state != RecordingState.Recording || _speakerResampler is null) return;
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
        RecordingStatusSnapshot? snapshot = null;

        lock (_sync)
        {
            if (_state == RecordingState.Idle || _disposed) return;

            _monitorTicks++;

            // 电平平滑衰减（当 WASAPI Loopback 在静音期停止回调时，电平条平滑归零）
            _micLevel *= 0.72f;
            _speakerLevel *= 0.72f;
            if (_micLevel < 0.005f) _micLevel = 0f;
            if (_speakerLevel < 0.005f) _speakerLevel = 0f;

            // 每 2 秒（10 × 200ms）检查一次活跃播放设备切换与断线自愈（借鉴 fastrepl/anarlog EndpointFollower）
            if (_state == RecordingState.Recording && _monitorTicks % 10 == 0)
            {
                if (!_micReady)
                {
                    StartMicCaptureLocked();
                }

                CheckActiveSpeakerSwitchLocked();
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
    }

    private void CheckActiveSpeakerSwitchLocked()
    {
        try
        {
            using var candidate = FindBestRenderDevice();
            if (candidate is null) return;

            if (!_speakerReady)
            {
                StartSpeakerCaptureLocked();
                return;
            }

            if (string.Equals(candidate.ID, _currentSpeakerDeviceId, StringComparison.OrdinalIgnoreCase))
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
                StartSpeakerCaptureLocked();
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 借鉴 fastrepl/anarlog 的 render_device_in_use：
    /// 优先选择当前有外部活跃音频会话（如 Teams / Zoom / 浏览器会议）的播放设备；
    /// 若默认播放设备本身正在发声，则直接用默认设备。
    /// </summary>
    private static MMDevice? FindBestRenderDevice()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            MMDevice? defaultDevice = null;
            try
            {
                defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            }
            catch
            {
            }

            if (defaultDevice is not null && HasForeignActiveAudioSession(defaultDevice))
            {
                return defaultDevice;
            }

            var selfPid = (uint)Environment.ProcessId;
            var activeDevices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var dev in activeDevices)
            {
                if (defaultDevice is not null && string.Equals(dev.ID, defaultDevice.ID, StringComparison.OrdinalIgnoreCase))
                {
                    dev.Dispose();
                    continue;
                }

                if (HasForeignActiveAudioSession(dev, selfPid))
                {
                    defaultDevice?.Dispose();
                    return dev;
                }

                dev.Dispose();
            }

            return defaultDevice;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasForeignActiveAudioSession(MMDevice device, uint? selfPidOverride = null)
    {
        try
        {
            var selfPid = selfPidOverride ?? (uint)Environment.ProcessId;
            var sessions = device.AudioSessionManager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                if (session.State == AudioSessionState.AudioSessionStateActive)
                {
                    var pid = session.GetProcessID;
                    if (pid != 0 && pid != selfPid)
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
        }

        return false;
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

    private void StopCapturesLocked()
    {
        DisposeMicCaptureLocked();
        DisposeSpeakerCaptureLocked();
    }

    private void CleanupCaptureLocked()
    {
        StopCapturesLocked();
        try
        {
            _wavWriter?.Dispose();
        }
        catch
        {
        }
        _wavWriter = null;
    }

    private void DisposeMicCaptureLocked()
    {
        if (_micCapture is not null)
        {
            _micCapture.DataAvailable -= OnMicDataAvailable;
            _micCapture.RecordingStopped -= OnMicRecordingStopped;
            try { _micCapture.StopRecording(); } catch { }
            try { _micCapture.Dispose(); } catch { }
            _micCapture = null;
        }

        try { _micDevice?.Dispose(); } catch { }
        _micDevice = null;
        _micResampler = null;
    }

    private void DisposeSpeakerCaptureLocked()
    {
        if (_speakerCapture is not null)
        {
            _speakerCapture.DataAvailable -= OnSpeakerDataAvailable;
            _speakerCapture.RecordingStopped -= OnSpeakerRecordingStopped;
            try { _speakerCapture.StopRecording(); } catch { }
            try { _speakerCapture.Dispose(); } catch { }
            _speakerCapture = null;
        }

        try { _speakerDevice?.Dispose(); } catch { }
        _speakerDevice = null;
        _speakerResampler = null;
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
