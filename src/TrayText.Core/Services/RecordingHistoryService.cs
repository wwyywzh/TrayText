using System.Text.Encodings.Web;
using System.Text.Json;
using TrayText.Core.Models;

namespace TrayText.Core.Services;

/// <summary>
/// 会议录音持久化历史服务：
/// - 独立于普通文字历史，不受最多 20 条上限限制；
/// - 音频文件永久保存在 ConfigDirectory\recordings\ 下，直到用户主动删除；
/// - 元数据、会议名称及转写/纪要内容使用 Windows DPAPI 加密持久化至 recordings.dat。
/// </summary>
public sealed class RecordingHistoryService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly object _sync = new();
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private List<RecordingEntry> _entries = [];
    private long _revision;
    private long _persistedRevision;
    private volatile bool _disposed;

    public string ConfigDirectory { get; }
    public string RecordingsDirectory => Path.Combine(ConfigDirectory, "recordings");
    public string IndexFilePath => Path.Combine(ConfigDirectory, "recordings.dat");

    public RecordingHistoryService(string? configDirectory = null)
    {
        ConfigDirectory = string.IsNullOrWhiteSpace(configDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TrayText")
            : configDirectory;
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public string ResolveAudioPath(RecordingEntry entry)
    {
        if (entry is null || !IsSafeAudioFileName(entry.AudioFileName))
        {
            return string.Empty;
        }

        return Path.Combine(RecordingsDirectory, entry.AudioFileName);
    }

    public bool AudioFileExists(RecordingEntry entry)
    {
        var path = ResolveAudioPath(entry);
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
    }

    public static bool IsSafeAudioFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var trimmed = fileName.Trim();
        if (trimmed is "." or "..") return false;
        if (trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (Path.IsPathRooted(trimmed)) return false;
        return string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal);
    }

    public IReadOnlyList<RecordingEntry> Load()
    {
        var loaded = LoadFromDisk();
        lock (_sync)
        {
            _entries = loaded;
            _revision++;
            _persistedRevision = _revision;
            return _entries.Select(e => e.Clone()).ToList();
        }
    }

    public IReadOnlyList<RecordingEntry> GetAll()
    {
        lock (_sync)
        {
            return _entries.Select(e => e.Clone()).ToList();
        }
    }

    public RecordingEntry? GetById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_sync)
        {
            var found = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            return found?.Clone();
        }
    }

    public IReadOnlyList<RecordingEntry> Search(string? query)
    {
        var q = (query ?? string.Empty).Trim();
        lock (_sync)
        {
            if (q.Length == 0)
            {
                return _entries.Select(e => e.Clone()).ToList();
            }

            return _entries
                .Where(e =>
                    e.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.AudioFileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.TranscriptText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.SummaryText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    e.SummaryActionName.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Clone())
                .ToList();
        }
    }

    /// <summary>
    /// 将刚录好的临时音频文件安全移入持久化的 recordings 目录，并创建录音历史记录。
    /// </summary>
    public async Task<(HistoryOperationResult Result, RecordingEntry? Entry)> SaveRecordedFileAsync(
        string sourceAudioPath,
        string defaultTitle,
        TimeSpan duration,
        int channels,
        bool isDualRoleStereo)
    {
        if (_disposed)
        {
            return (new HistoryOperationResult(false, "RecordingHistoryService has been disposed."), null);
        }

        if (string.IsNullOrWhiteSpace(sourceAudioPath) || !File.Exists(sourceAudioPath))
        {
            return (new HistoryOperationResult(false, "Recorded audio file not found."), null);
        }

        var id = Guid.NewGuid().ToString("N");
        var ext = Path.GetExtension(sourceAudioPath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".m4a";
        var nowUtc = DateTimeOffset.UtcNow;
        var fileName = $"recording-{nowUtc.ToLocalTime():yyyyMMdd-HHmmss}-{id[..6]}{ext.ToLowerInvariant()}";
        var destPath = Path.Combine(RecordingsDirectory, fileName);

        long byteLength;
        try
        {
            Directory.CreateDirectory(RecordingsDirectory);
            await Task.Run(() =>
            {
                try
                {
                    File.Move(sourceAudioPath, destPath, overwrite: true);
                }
                catch
                {
                    File.Copy(sourceAudioPath, destPath, overwrite: true);
                    TryDeleteFile(sourceAudioPath);
                }
            }).ConfigureAwait(false);
            byteLength = new FileInfo(destPath).Length;
        }
        catch (Exception ex)
        {
            return (new HistoryOperationResult(false, ex.Message), null);
        }

        var entry = new RecordingEntry
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(defaultTitle) ? fileName : defaultTitle.Trim(),
            CreatedAtUtc = nowUtc,
            AudioFileName = fileName,
            DurationSeconds = Math.Max(0, duration.TotalSeconds),
            ByteLength = byteLength,
            Channels = Math.Max(1, channels),
            IsDualRoleStereo = isDualRoleStereo && channels == 2
        };

        var addRes = await AddAsync(entry).ConfigureAwait(false);
        return (addRes, addRes.Success ? entry.Clone() : null);
    }

    public async Task<HistoryOperationResult> AddAsync(RecordingEntry entry)
    {
        if (entry is null || _disposed)
        {
            return new HistoryOperationResult(false);
        }

        var clean = entry.Clone();
        if (string.IsNullOrWhiteSpace(clean.Id))
        {
            clean.Id = Guid.NewGuid().ToString("N");
        }

        if (clean.CreatedAtUtc == default)
        {
            clean.CreatedAtUtc = DateTimeOffset.UtcNow;
        }

        if (string.IsNullOrWhiteSpace(clean.Title))
        {
            clean.Title = clean.AudioFileName;
        }

        lock (_sync)
        {
            _entries.Insert(0, clean);
            _revision++;
        }

        return await PersistLatestSnapshotAsync().ConfigureAwait(false);
    }

    public async Task<HistoryOperationResult> RenameAsync(string id, string newTitle)
    {
        if (string.IsNullOrWhiteSpace(id) || _disposed)
        {
            return new HistoryOperationResult(false);
        }

        var trimmed = (newTitle ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return new HistoryOperationResult(false, "Title cannot be empty.");
        }

        lock (_sync)
        {
            var target = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            if (target is null)
            {
                return new HistoryOperationResult(false, "Recording entry not found.");
            }

            if (string.Equals(target.Title, trimmed, StringComparison.Ordinal))
            {
                return new HistoryOperationResult(true);
            }

            target.Title = trimmed;
            _revision++;
        }

        return await PersistLatestSnapshotAsync().ConfigureAwait(false);
    }

    public async Task<HistoryOperationResult> UpdateContentAsync(
        string id,
        string? transcriptText = null,
        string? summaryText = null,
        string? summaryActionName = null,
        string? model = null)
    {
        if (string.IsNullOrWhiteSpace(id) || _disposed)
        {
            return new HistoryOperationResult(false);
        }

        lock (_sync)
        {
            var target = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            if (target is null)
            {
                return new HistoryOperationResult(false);
            }

            if (transcriptText is not null)
            {
                target.TranscriptText = transcriptText;
            }

            if (summaryText is not null)
            {
                target.SummaryText = summaryText;
            }

            if (summaryActionName is not null)
            {
                target.SummaryActionName = summaryActionName;
            }

            if (!string.IsNullOrWhiteSpace(model))
            {
                target.Model = model;
            }

            _revision++;
        }

        return await PersistLatestSnapshotAsync().ConfigureAwait(false);
    }

    public async Task<HistoryOperationResult> RemoveAsync(string id, bool deleteAudioFile = true)
    {
        if (string.IsNullOrWhiteSpace(id) || _disposed)
        {
            return new HistoryOperationResult(false);
        }

        string? audioPathToDelete = null;
        lock (_sync)
        {
            var idx = _entries.FindIndex(e => string.Equals(e.Id, id, StringComparison.Ordinal));
            if (idx < 0)
            {
                return new HistoryOperationResult(false);
            }

            if (deleteAudioFile)
            {
                audioPathToDelete = ResolveAudioPath(_entries[idx]);
            }

            _entries.RemoveAt(idx);
            _revision++;
        }

        var res = await PersistLatestSnapshotAsync().ConfigureAwait(false);
        if (res.Success && deleteAudioFile && !string.IsNullOrWhiteSpace(audioPathToDelete))
        {
            await Task.Run(() => TryDeleteFile(audioPathToDelete)).ConfigureAwait(false);
        }

        return res;
    }

    public async Task<HistoryOperationResult> ClearAsync(bool deleteAudioFiles = true)
    {
        if (_disposed)
        {
            return new HistoryOperationResult(false, "RecordingHistoryService has been disposed.");
        }

        List<string> pathsToDelete = [];
        lock (_sync)
        {
            if (deleteAudioFiles)
            {
                foreach (var e in _entries)
                {
                    var p = ResolveAudioPath(e);
                    if (!string.IsNullOrWhiteSpace(p)) pathsToDelete.Add(p);
                }
            }

            _entries.Clear();
            _revision++;
        }

        var res = await PersistLatestSnapshotAsync().ConfigureAwait(false);
        if (res.Success && deleteAudioFiles && pathsToDelete.Count > 0)
        {
            await Task.Run(() =>
            {
                foreach (var p in pathsToDelete)
                {
                    TryDeleteFile(p);
                }
            }).ConfigureAwait(false);
        }

        return res;
    }

    private async Task<HistoryOperationResult> PersistLatestSnapshotAsync()
    {
        return await Task.Run(async () =>
        {
            if (!await TryEnterIoGateAsync().ConfigureAwait(false))
            {
                return new HistoryOperationResult(false, "RecordingHistoryService has been disposed.");
            }

            try
            {
                while (true)
                {
                    List<RecordingEntry> snapshot;
                    long targetRev;
                    lock (_sync)
                    {
                        if (_revision == _persistedRevision)
                        {
                            return new HistoryOperationResult(true);
                        }

                        targetRev = _revision;
                        snapshot = _entries.Select(e => e.Clone()).ToList();
                    }

                    var writeRes = WriteIndexToDisk(snapshot);
                    if (!writeRes.Success)
                    {
                        return writeRes;
                    }

                    lock (_sync)
                    {
                        _persistedRevision = targetRev;
                        if (_revision == _persistedRevision)
                        {
                            return new HistoryOperationResult(true);
                        }
                    }
                }
            }
            finally
            {
                TryReleaseIoGate();
            }
        }).ConfigureAwait(false);
    }

    private HistoryOperationResult WriteIndexToDisk(List<RecordingEntry> snapshot)
    {
        if (snapshot.Count == 0)
        {
            try
            {
                if (File.Exists(IndexFilePath))
                {
                    File.Delete(IndexFilePath);
                }

                return new HistoryOperationResult(true);
            }
            catch (Exception ex)
            {
                return new HistoryOperationResult(false, ex.Message);
            }
        }

        var tempPath = IndexFilePath + ".tmp";
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            var encrypted = CredentialProtector.Protect(json);
            if (!encrypted.StartsWith("dpapi:", StringComparison.Ordinal))
            {
                return new HistoryOperationResult(false, "DPAPI protection failed for recordings index.");
            }

            File.WriteAllText(tempPath, encrypted);
            File.Move(tempPath, IndexFilePath, overwrite: true);
            return new HistoryOperationResult(true);
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempPath);
            return new HistoryOperationResult(false, ex.Message);
        }
    }

    private List<RecordingEntry> LoadFromDisk()
    {
        try
        {
            if (!File.Exists(IndexFilePath))
            {
                return [];
            }

            var raw = File.ReadAllText(IndexFilePath).Trim();
            if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith("dpapi:", StringComparison.Ordinal))
            {
                return [];
            }

            var decrypted = CredentialProtector.Unprotect(raw);
            if (string.IsNullOrWhiteSpace(decrypted))
            {
                return [];
            }

            var list = JsonSerializer.Deserialize<List<RecordingEntry>>(decrypted, JsonOptions) ?? [];
            return list
                .Where(e => e is not null && IsSafeAudioFileName(e.AudioFileName))
                .Select(e =>
                {
                    if (string.IsNullOrWhiteSpace(e.Id)) e.Id = Guid.NewGuid().ToString("N");
                    if (string.IsNullOrWhiteSpace(e.Title)) e.Title = e.AudioFileName;
                    return e;
                })
                .OrderByDescending(e => e.CreatedAtUtc)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private async Task<bool> TryEnterIoGateAsync()
    {
        if (_disposed) return false;
        try
        {
            await _ioGate.WaitAsync().ConfigureAwait(false);
            if (_disposed)
            {
                TryReleaseIoGate();
                return false;
            }

            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void TryReleaseIoGate()
    {
        try
        {
            _ioGate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var entered = false;
        try
        {
            entered = _ioGate.Wait(TimeSpan.FromSeconds(2));
        }
        catch (ObjectDisposedException)
        {
        }

        if (entered)
        {
            try
            {
                _ioGate.Release();
                _ioGate.Dispose();
            }
            catch
            {
            }
        }
    }
}
