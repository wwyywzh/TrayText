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
    bool IsTemporaryRecording)
{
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
/// 用于超长录音分段转写的切片信息。
/// </summary>
public sealed record AudioChunkSlice(
    byte[] Bytes,
    string FileName,
    string Format,
    string MimeType,
    int Channels,
    TimeSpan Offset);
