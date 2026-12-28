using System.IO;
using System.Windows;
using System.Windows.Media;

namespace TrayText.Services;

public enum AudioPlaybackState
{
    Stopped,
    Playing,
    Paused
}

internal interface IAudioPlaybackEngine : IDisposable
{
    event EventHandler? PlaybackEnded;
    event EventHandler<string>? PlaybackFailed;
    TimeSpan Position { get; }
    TimeSpan Duration { get; }
    void Open(string filePath);
    void Play();
    void Pause();
    void Close();
    void Seek(TimeSpan position);
}

/// <summary>
/// 基于 WPF MediaPlayer 的轻量音频回放后端，延迟创建播放器并支持常见 Windows 音频格式。
/// </summary>
internal sealed class MediaPlayerAudioEngine : IAudioPlaybackEngine
{
    private MediaPlayer? _player;
    private bool _opened;
    private bool _playWhenOpened;
    private TimeSpan? _pendingSeek;

    public event EventHandler? PlaybackEnded;
    public event EventHandler<string>? PlaybackFailed;

    public TimeSpan Position
    {
        get
        {
            if (_player is not null && _opened)
            {
                return _player.Position;
            }

            return _pendingSeek ?? TimeSpan.Zero;
        }
    }

    public TimeSpan Duration
    {
        get
        {
            if (_player is null) return TimeSpan.Zero;
            try
            {
                return _player.NaturalDuration.HasTimeSpan
                    ? _player.NaturalDuration.TimeSpan
                    : TimeSpan.Zero;
            }
            catch
            {
                return TimeSpan.Zero;
            }
        }
    }

    public void Open(string filePath)
    {
        var player = EnsurePlayer();
        ClosePlayer(player);
        _opened = false;
        _playWhenOpened = false;
        _pendingSeek = null;
        player.Open(new Uri(Path.GetFullPath(filePath), UriKind.Absolute));
    }

    public void Seek(TimeSpan position)
    {
        if (position < TimeSpan.Zero)
        {
            position = TimeSpan.Zero;
        }

        var duration = Duration;
        if (duration > TimeSpan.Zero && position > duration)
        {
            position = duration;
        }

        if (_player is not null && _opened)
        {
            try
            {
                _player.Position = position;
                _pendingSeek = null;
                return;
            }
            catch
            {
            }
        }

        _pendingSeek = position;
    }

    public void Play()
    {
        if (_player is null) return;
        if (_opened)
        {
            _player.Play();
        }
        else
        {
            // MediaPlayer.Open 为异步解码：若媒体尚未就绪，等 MediaOpened 后再开始播放
            _playWhenOpened = true;
        }
    }

    public void Pause()
    {
        _playWhenOpened = false;
        if (_player is not null && _opened)
        {
            _player.Pause();
        }
    }

    public void Close()
    {
        _opened = false;
        _playWhenOpened = false;
        _pendingSeek = null;
        if (_player is not null)
        {
            ClosePlayer(_player);
        }
    }

    public void Dispose()
    {
        if (_player is null) return;
        var player = _player;
        _player = null;
        _opened = false;
        _playWhenOpened = false;
        _pendingSeek = null;
        player.MediaOpened -= OnMediaOpened;
        player.MediaEnded -= OnMediaEnded;
        player.MediaFailed -= OnMediaFailed;
        ClosePlayer(player);
        try
        {
            player.Close();
        }
        catch
        {
        }
    }

    private MediaPlayer EnsurePlayer()
    {
        if (_player is not null) return _player;
        var player = new MediaPlayer();
        player.MediaOpened += OnMediaOpened;
        player.MediaEnded += OnMediaEnded;
        player.MediaFailed += OnMediaFailed;
        _player = player;
        return player;
    }

    private static void ClosePlayer(MediaPlayer player)
    {
        try
        {
            player.Stop();
        }
        catch
        {
        }

        try
        {
            player.Close();
        }
        catch
        {
        }
    }

    private void OnMediaOpened(object? sender, EventArgs e)
    {
        _opened = true;
        if (_pendingSeek.HasValue)
        {
            var pendingSeek = _pendingSeek.Value;
            _pendingSeek = null;
            var duration = Duration;
            if (duration > TimeSpan.Zero && pendingSeek > duration)
            {
                pendingSeek = duration;
            }

            try
            {
                _player!.Position = pendingSeek;
            }
            catch
            {
            }
        }

        if (!_playWhenOpened) return;
        _playWhenOpened = false;
        try
        {
            _player?.Play();
        }
        catch (Exception ex)
        {
            PlaybackFailed?.Invoke(this, ex.Message);
        }
    }

    private void OnMediaEnded(object? sender, EventArgs e)
    {
        _opened = false;
        _playWhenOpened = false;
        _pendingSeek = null;
        PlaybackEnded?.Invoke(this, EventArgs.Empty);
    }

    private void OnMediaFailed(object? sender, ExceptionEventArgs e)
    {
        _opened = false;
        _playWhenOpened = false;
        _pendingSeek = null;
        PlaybackFailed?.Invoke(
            this,
            e.ErrorException?.Message ?? "Audio playback failed.");
    }
}

/// <summary>
/// 附加音频的回放状态机：支持开始 / 暂停 / 停止，并保证切换或清空附件前释放音频文件句柄。
/// </summary>
public sealed class AudioPlaybackService : IDisposable
{
    private readonly IAudioPlaybackEngine _engine;
    private string? _sourcePath;
    private bool _sourceOpened;
    private bool _disposed;
    private AudioPlaybackState _state = AudioPlaybackState.Stopped;
    private TimeSpan? _pendingSeek;

    public AudioPlaybackState State => _state;
    public string? SourcePath => _sourcePath;
    public bool HasSource => !string.IsNullOrWhiteSpace(_sourcePath);
    public TimeSpan Position => _state == AudioPlaybackState.Stopped
        ? (_pendingSeek ?? TimeSpan.Zero)
        : _engine.Position;
    public TimeSpan Duration => _engine.Duration;

    public event EventHandler? StateChanged;
    public event EventHandler<string>? PlaybackFailed;

    public AudioPlaybackService()
        : this(new MediaPlayerAudioEngine())
    {
    }

    internal AudioPlaybackService(IAudioPlaybackEngine engine)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _engine.PlaybackEnded += OnEnginePlaybackEnded;
        _engine.PlaybackFailed += OnEnginePlaybackFailed;
    }

    public void SetSource(string? filePath)
    {
        if (_disposed) return;
        CloseEngineSource(notifyStopped: false);
        _sourcePath = string.IsNullOrWhiteSpace(filePath) ? null : filePath;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Play()
    {
        if (_disposed || string.IsNullOrWhiteSpace(_sourcePath)) return;

        if (!File.Exists(_sourcePath))
        {
            CloseEngineSource(notifyStopped: false);
            PlaybackFailed?.Invoke(this, L.Get("Main.AudioPlaybackMissing"));
            return;
        }

        if (_state == AudioPlaybackState.Playing)
        {
            return;
        }

        try
        {
            if (_state == AudioPlaybackState.Paused && _sourceOpened)
            {
                _engine.Play();
                SetState(AudioPlaybackState.Playing);
                return;
            }

            var pendingSeek = _pendingSeek;
            _pendingSeek = null;
            _engine.Open(_sourcePath);
            _sourceOpened = true;
            if (pendingSeek.HasValue && pendingSeek.Value > TimeSpan.Zero)
            {
                _engine.Seek(pendingSeek.Value);
            }

            _engine.Play();
            SetState(AudioPlaybackState.Playing);
        }
        catch (Exception ex)
        {
            _pendingSeek = null;
            _sourceOpened = false;
            try
            {
                _engine.Close();
            }
            catch
            {
            }

            SetState(AudioPlaybackState.Stopped);
            PlaybackFailed?.Invoke(
                this,
                string.IsNullOrWhiteSpace(ex.Message) ? L.Get("Main.AudioPlaybackFailedUnknown") : ex.Message);
        }
    }

    public void Pause()
    {
        if (_disposed || _state != AudioPlaybackState.Playing)
        {
            return;
        }

        try
        {
            _engine.Pause();
            SetState(AudioPlaybackState.Paused);
        }
        catch (Exception ex)
        {
            _sourceOpened = false;
            _pendingSeek = null;
            try
            {
                _engine.Close();
            }
            catch
            {
            }

            SetState(AudioPlaybackState.Stopped);
            PlaybackFailed?.Invoke(
                this,
                string.IsNullOrWhiteSpace(ex.Message) ? L.Get("Main.AudioPlaybackFailedUnknown") : ex.Message);
        }
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed || string.IsNullOrWhiteSpace(_sourcePath))
        {
            return;
        }

        if (position < TimeSpan.Zero)
        {
            position = TimeSpan.Zero;
        }

        var duration = Duration;
        if (duration > TimeSpan.Zero && position > duration)
        {
            position = duration;
        }

        if (_state == AudioPlaybackState.Stopped || !_sourceOpened)
        {
            _pendingSeek = position;
        }
        else
        {
            _pendingSeek = null;
            try
            {
                _engine.Seek(position);
            }
            catch
            {
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Stop()
    {
        if (_disposed) return;
        CloseEngineSource(notifyStopped: true);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine.PlaybackEnded -= OnEnginePlaybackEnded;
        _engine.PlaybackFailed -= OnEnginePlaybackFailed;
        try
        {
            _engine.Close();
        }
        catch
        {
        }

        _sourceOpened = false;
        _pendingSeek = null;
        _engine.Dispose();
        _sourcePath = null;
        _state = AudioPlaybackState.Stopped;
    }

    private void CloseEngineSource(bool notifyStopped)
    {
        var hadPendingSeek = _pendingSeek.HasValue;
        _pendingSeek = null;
        if (_sourceOpened)
        {
            _sourceOpened = false;
            try
            {
                _engine.Close();
            }
            catch
            {
            }
        }

        if (notifyStopped)
        {
            var wasStopped = _state == AudioPlaybackState.Stopped;
            SetState(AudioPlaybackState.Stopped);
            if (wasStopped && hadPendingSeek)
            {
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        else
        {
            _state = AudioPlaybackState.Stopped;
        }
    }

    private void SetState(AudioPlaybackState next)
    {
        if (_state == next) return;
        _state = next;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnEnginePlaybackEnded(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _sourceOpened = false;
        _pendingSeek = null;
        try
        {
            _engine.Close();
        }
        catch
        {
        }

        SetState(AudioPlaybackState.Stopped);
    }

    private void OnEnginePlaybackFailed(object? sender, string message)
    {
        if (_disposed) return;
        _sourceOpened = false;
        _pendingSeek = null;
        try
        {
            _engine.Close();
        }
        catch
        {
        }

        SetState(AudioPlaybackState.Stopped);
        PlaybackFailed?.Invoke(this, string.IsNullOrWhiteSpace(message) ? L.Get("Main.AudioPlaybackFailedUnknown") : message);
    }
}
