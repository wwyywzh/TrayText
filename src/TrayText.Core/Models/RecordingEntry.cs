namespace TrayText.Core.Models;

/// <summary>
/// 持久化保存的会议录音历史条目（不受普通文字历史 20 条上限限制）。
/// 音频文件保存在数据目录的 recordings 子目录（默认 TrayText.exe 同级 Data\recordings）下，随时可重命名、查看、重新转写与导出。
/// </summary>
public sealed class RecordingEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// 会议名称 / 录音标题（用户可随时自定义重命名）。
    /// </summary>
    public string Title { get; set; } = string.Empty;

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// 保存在 recordings 目录下的纯文件名（不含目录路径）。
    /// </summary>
    public string AudioFileName { get; set; } = string.Empty;

    public double DurationSeconds { get; set; }

    public long ByteLength { get; set; }

    public int Channels { get; set; } = 2;

    /// <summary>
    /// True 表示 TrayText 自身录制的物理双轨会议音频（左=我 / 右=对方）。
    /// </summary>
    public bool IsDualRoleStereo { get; set; } = true;

    /// <summary>
    /// 最近一次语音转写生成的文字稿（可选）。
    /// </summary>
    public string TranscriptText { get; set; } = string.Empty;

    /// <summary>
    /// 最近一次 AI 提炼结果，如会议纪要或翻译（可选）。
    /// </summary>
    public string SummaryText { get; set; } = string.Empty;

    public string SummaryActionName { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public RecordingEntry Clone() => new()
    {
        Id = Id,
        Title = Title,
        CreatedAtUtc = CreatedAtUtc,
        AudioFileName = AudioFileName,
        DurationSeconds = DurationSeconds,
        ByteLength = ByteLength,
        Channels = Channels,
        IsDualRoleStereo = IsDualRoleStereo,
        TranscriptText = TranscriptText,
        SummaryText = SummaryText,
        SummaryActionName = SummaryActionName,
        Model = Model
    };
}
