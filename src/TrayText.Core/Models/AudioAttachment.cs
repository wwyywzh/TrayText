namespace TrayText.Core.Models;

/// <summary>
/// 附加到主窗口待转写或导出的会议音频信息（单文件）。
/// </summary>
public sealed record AudioAttachment(
    string FilePath,
    string DisplayName,
    TimeSpan Duration,
    long ByteLength,
    int Channels,
    bool IsTemporaryRecording,
    string? RecordingId = null,
    bool IsDualRoleStereo = false)
{
    /// <summary>
    /// True 表示 TrayText 自身录制的 2 声道物理分轨会议音频（左=我 / 右=对方）。
    /// </summary>
    public bool EffectiveDualRoleStereo => (IsDualRoleStereo || IsTemporaryRecording) && Channels == 2;

    public string Format => Path.GetExtension(FilePath).TrimStart('.').ToLowerInvariant() switch
    {
        "m4a" or "aac" => "m4a",
        "mp3" => "mp3",
        "ogg" => "ogg",
        "webm" => "webm",
        "flac" => "flac",
        _ => "wav"
    };

    public string MimeType => Format switch
    {
        "m4a" => "audio/mp4",
        "mp3" => "audio/mpeg",
        "ogg" => "audio/ogg",
        "webm" => "audio/webm",
        "flac" => "audio/flac",
        _ => "audio/wav"
    };
}

/// <summary>
/// 音频切片对应的声道角色（用于区分本地麦克风「我」与远端系统播放「对方」）。
/// </summary>
public enum AudioChannelRole
{
    Mixed = 0,
    LocalMic = 1,
    RemoteSpeaker = 2
}

/// <summary>
/// 用于超长录音分段转写或本地双声道分轨转写的切片信息。
/// </summary>
public sealed record AudioChunkSlice(
    byte[] Bytes,
    string FileName,
    string Format,
    string MimeType,
    int Channels,
    TimeSpan Offset,
    AudioChannelRole ChannelRole = AudioChannelRole.Mixed,
    bool? UseMultiChannel = null,
    TimeSpan? Duration = null);
