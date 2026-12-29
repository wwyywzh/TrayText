using System.Text.Encodings.Web;
using System.Text.Json;
using TrayText.Core.Models;

namespace TrayText.Core.Services;

public readonly record struct HistoryOperationResult(bool Success, string? ErrorMessage = null);

/// <summary>
/// 管理文字操作历史（不限条数，按最长保存天数自动清理；加星标的记录永久保留，不受天数限制）。
/// 支持本地 DPAPI 加密持久化（不以明文落盘）或仅本次会话内存留存。
/// 所有磁盘加密与文件 I/O 均通过串行门控在后台线程顺序执行，避免阻塞 UI 线程与并发写乱序。
/// </summary>
public sealed class HistoryService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly Func<DateTimeOffset> _utcNow;
    private readonly object _sync = new();
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private List<HistoryEntry> _entries = [];
    private long _revision;
    private long _persistedRevision = -1;
    private bool _lastPersistedEnabled;
    private bool _desiredPersistEnabled;
    private bool _loadBlockedByIoError;
    private volatile bool _disposed;

    public string? LastLoadWarning { get; private set; }
    public string ConfigDirectory { get; }
    public string HistoryFilePath => Path.Combine(ConfigDirectory, "history.dat");
    public string TempHistoryFilePath => HistoryFilePath + ".tmp";

    public HistoryService(string? configDirectory = null, Func<DateTimeOffset>? utcNow = null)
    {
        ConfigDirectory = string.IsNullOrWhiteSpace(configDirectory)
            ? AppDataDirectory.Current
            : configDirectory;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<HistoryEntry> GetAll()
    {
        lock (_sync)
        {
            return _entries.Select(e => e.Clone()).ToList();
        }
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

    public int StarredCount
    {
        get
        {
            lock (_sync)
            {
                var count = 0;
                foreach (var e in _entries)
                {
                    if (e.IsStarred) count++;
                }

                return count;
            }
        }
    }

    private bool ShouldKeepEntry(HistoryEntry entry, int retentionDays, DateTimeOffset cutoffUtc)
    {
        if (entry.IsStarred)
        {
            return true;
        }

        return retentionDays > 0 && entry.TimestampUtc >= cutoffUtc;
    }

    public IReadOnlyList<HistoryEntry> Load(int retentionDays, bool persistHistory)
    {
        var days = AppSettings.ClampHistoryRetentionDays(retentionDays);
        if (_disposed) return [];

        try
        {
            _ioGate.Wait();
        }
        catch (ObjectDisposedException)
        {
            return [];
        }

        if (_disposed)
        {
            SafeReleaseIoGate();
            return [];
        }

        try
        {
            LastLoadWarning = null;

            if (!persistHistory)
            {
                // 若上次因文件锁定未能删除旧历史文件，启动时自动重试清理，防止旧记录复活
                var cleanup = TryDeleteDiskFiles();
                lock (_sync)
                {
                    _entries = [];
                    _loadBlockedByIoError = false;
                    _revision++;
                    _persistedRevision = cleanup.Success ? _revision : -1;
                    _lastPersistedEnabled = false;
                    _desiredPersistEnabled = false;
                    return [];
                }
            }

            if (!File.Exists(HistoryFilePath))
            {
                TryDeleteSingleFile(TempHistoryFilePath, out _);
                lock (_sync)
                {
                    _entries = [];
                    _loadBlockedByIoError = false;
                    _revision++;
                    _persistedRevision = _revision;
                    _lastPersistedEnabled = false;
                    _desiredPersistEnabled = false;
                    return [];
                }
            }

            string rawFileText;
            try
            {
                rawFileText = ReadAllTextWithRetry(HistoryFilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 瞬时文件锁定或权限错误：绝不把磁盘历史视为空并覆盖清空，等待下次成功加载或用户主动清空
                LastLoadWarning = ex.Message;
                lock (_sync)
                {
                    _entries = [];
                    _loadBlockedByIoError = true;
                    _revision++;
                    _persistedRevision = -1;
                    _lastPersistedEnabled = false;
                    _desiredPersistEnabled = false;
                    return [];
                }
            }

            try
            {
                var protectedBlob = rawFileText.Trim();
                var plainJson = CredentialProtector.Unprotect(protectedBlob);
                if (string.IsNullOrWhiteSpace(plainJson))
                {
                    if (!string.IsNullOrWhiteSpace(protectedBlob))
                    {
                        var backup = TryBackupCorruptHistoryFile();
                        LastLoadWarning = string.IsNullOrWhiteSpace(backup)
                            ? "History file could not be decrypted."
                            : $"History file could not be decrypted (backup: {Path.GetFileName(backup)})";
                    }

                    lock (_sync)
                    {
                        _entries = [];
                        _loadBlockedByIoError = false;
                        _revision++;
                        _persistedRevision = -1;
                        _lastPersistedEnabled = false;
                        _desiredPersistEnabled = false;
                        return [];
                    }
                }

                var loaded = JsonSerializer.Deserialize<List<HistoryEntry?>>(plainJson, JsonOptions);
                if (loaded is null || loaded.Count == 0)
                {
                    lock (_sync)
                    {
                        _entries = [];
                        _loadBlockedByIoError = false;
                        _revision++;
                        _persistedRevision = -1;
                        _lastPersistedEnabled = false;
                        _desiredPersistEnabled = false;
                        return [];
                    }
                }

                var cutoffUtc = days > 0 ? _utcNow() - TimeSpan.FromDays(days) : DateTimeOffset.MaxValue;
                var validLoaded = loaded
                    .Where(e => e is not null &&
                                (!string.IsNullOrWhiteSpace(e.InputText) || !string.IsNullOrWhiteSpace(e.OutputText)))
                    .Select(e => e!)
                    .ToList();

                var retained = validLoaded
                    .Where(e => ShouldKeepEntry(e, days, cutoffUtc))
                    .OrderByDescending(e => e.TimestampUtc)
                    .ToList();

                foreach (var item in retained)
                {
                    if (string.IsNullOrWhiteSpace(item.Id))
                    {
                        item.Id = Guid.NewGuid().ToString("N")[..10];
                    }
                }

                var shouldPersist = retained.Count > 0;
                var needsDiskSync = retained.Count < loaded.Count;
                var syncSuccess = true;
                if (needsDiskSync)
                {
                    var sync = WriteOrDeleteFiles(retained, persistHistory: true);
                    syncSuccess = sync.Success;
                }

                lock (_sync)
                {
                    _entries = retained;
                    _loadBlockedByIoError = false;
                    _revision++;
                    _desiredPersistEnabled = shouldPersist;
                    _persistedRevision = syncSuccess ? _revision : -1;
                    _lastPersistedEnabled = syncSuccess ? shouldPersist : _lastPersistedEnabled;
                    return _entries.Select(e => e.Clone()).ToList();
                }
            }
            catch (Exception ex)
            {
                var backup = TryBackupCorruptHistoryFile();
                LastLoadWarning = string.IsNullOrWhiteSpace(backup)
                    ? ex.Message
                    : $"{ex.Message} (backup: {Path.GetFileName(backup)})";
                lock (_sync)
                {
                    _entries = [];
                    _loadBlockedByIoError = false;
                    _revision++;
                    _persistedRevision = -1;
                    _lastPersistedEnabled = false;
                    _desiredPersistEnabled = false;
                    return [];
                }
            }
        }
        finally
        {
            SafeReleaseIoGate();
        }
    }

    public Task<HistoryOperationResult> AddRecordAsync(HistoryEntry entry, int retentionDays, bool persistHistory)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var days = AppSettings.ClampHistoryRetentionDays(retentionDays);
        var nowUtc = _utcNow();
        var cutoffUtc = days > 0 ? nowUtc - TimeSpan.FromDays(days) : DateTimeOffset.MaxValue;

        lock (_sync)
        {
            if (_loadBlockedByIoError)
            {
                return Task.FromResult(new HistoryOperationResult(false, LastLoadWarning ?? "History file failed to load."));
            }

            if (days <= 0)
            {
                // 天数为 0 时停止记录新历史，并清理未星标记录，但保留已加星标的记录
                var removed = _entries.RemoveAll(e => !e.IsStarred);
                if (removed > 0)
                {
                    _revision++;
                }

                _desiredPersistEnabled = persistHistory && _entries.Count > 0;
            }
            else
            {
                var item = entry.Clone();
                if (string.IsNullOrWhiteSpace(item.Id))
                {
                    item.Id = Guid.NewGuid().ToString("N")[..10];
                }

                if (item.TimestampUtc == default)
                {
                    item.TimestampUtc = nowUtc;
                }

                InsertSortedDescending(_entries, item);
                _entries.RemoveAll(e => !ShouldKeepEntry(e, days, cutoffUtc));
                _revision++;
                _desiredPersistEnabled = persistHistory && _entries.Count > 0;
            }
        }

        return PersistLatestAsync();
    }

    private static void InsertSortedDescending(List<HistoryEntry> list, HistoryEntry item)
    {
        if (list.Count == 0 || item.TimestampUtc >= list[0].TimestampUtc)
        {
            list.Insert(0, item);
            return;
        }

        var idx = list.Count;
        for (var i = 1; i < list.Count; i++)
        {
            if (item.TimestampUtc >= list[i].TimestampUtc)
            {
                idx = i;
                break;
            }
        }

        list.Insert(idx, item);
    }

    public Task<HistoryOperationResult> ApplyRetentionAsync(int retentionDays, bool persistHistory)
    {
        var days = AppSettings.ClampHistoryRetentionDays(retentionDays);
        var cutoffUtc = days > 0 ? _utcNow() - TimeSpan.FromDays(days) : DateTimeOffset.MaxValue;
        bool canSkipIo;

        lock (_sync)
        {
            if (_loadBlockedByIoError)
            {
                return Task.FromResult(new HistoryOperationResult(false, LastLoadWarning ?? "History file failed to load."));
            }

            var removed = _entries.RemoveAll(e => !ShouldKeepEntry(e, days, cutoffUtc));
            var mutated = removed > 0;
            if (mutated)
            {
                _revision++;
            }

            var shouldPersist = persistHistory && _entries.Count > 0;
            _desiredPersistEnabled = shouldPersist;
            canSkipIo = !mutated &&
                        _persistedRevision == _revision &&
                        _lastPersistedEnabled == shouldPersist &&
                        (shouldPersist
                            ? File.Exists(HistoryFilePath)
                            : !File.Exists(HistoryFilePath) && !File.Exists(TempHistoryFilePath));
        }

        if (canSkipIo)
        {
            return Task.FromResult(new HistoryOperationResult(true));
        }

        return PersistLatestAsync();
    }

    public Task<HistoryOperationResult> SetStarredAsync(string id, bool isStarred, bool persistHistory) =>
        UpdateStarInternalAsync(id, explicitStarred: isStarred, persistHistory);

    public Task<HistoryOperationResult> ToggleStarAsync(string id, bool persistHistory) =>
        UpdateStarInternalAsync(id, explicitStarred: null, persistHistory);

    private async Task<HistoryOperationResult> UpdateStarInternalAsync(string id, bool? explicitStarred, bool persistHistory)
    {
        if (string.IsNullOrWhiteSpace(id) || _disposed)
        {
            return new HistoryOperationResult(false);
        }

        return await Task.Run(async () =>
        {
            if (!await TryEnterIoGateAsync().ConfigureAwait(false))
            {
                return new HistoryOperationResult(false, "HistoryService has been disposed.");
            }

            try
            {
                List<HistoryEntry> candidate;
                long baseRevision;
                bool targetStarred;
                lock (_sync)
                {
                    if (_loadBlockedByIoError)
                    {
                        return new HistoryOperationResult(false, LastLoadWarning ?? "History file failed to load.");
                    }

                    var targetIdx = _entries.FindIndex(e => string.Equals(e.Id, id, StringComparison.Ordinal));
                    if (targetIdx < 0)
                    {
                        return new HistoryOperationResult(false);
                    }

                    targetStarred = explicitStarred ?? !_entries[targetIdx].IsStarred;
                    if (_entries[targetIdx].IsStarred == targetStarred)
                    {
                        return new HistoryOperationResult(true);
                    }

                    baseRevision = _revision;
                    candidate = _entries.Select(e => e.Clone()).ToList();
                    candidate[targetIdx].IsStarred = targetStarred;
                }

                var sync = WriteOrDeleteFiles(candidate, persistHistory);
                if (!sync.Success)
                {
                    return sync;
                }

                List<HistoryEntry>? followUpSnapshot = null;
                long followUpRev = 0;
                bool followUpPersist = false;

                lock (_sync)
                {
                    var currentTarget = _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));
                    if (currentTarget is not null)
                    {
                        currentTarget.IsStarred = targetStarred;
                    }

                    if (_revision == baseRevision)
                    {
                        _desiredPersistEnabled = persistHistory && _entries.Count > 0;
                        _revision++;
                        _persistedRevision = _revision;
                        _lastPersistedEnabled = _desiredPersistEnabled;
                    }
                    else
                    {
                        _revision++;
                        followUpRev = _revision;
                        followUpPersist = _desiredPersistEnabled;
                        followUpSnapshot = _entries.Select(e => e.Clone()).ToList();
                    }
                }

                if (followUpSnapshot is not null)
                {
                    var followUpRes = WriteOrDeleteFiles(followUpSnapshot, followUpPersist);
                    if (followUpRes.Success)
                    {
                        lock (_sync)
                        {
                            if (_revision == followUpRev)
                            {
                                _persistedRevision = followUpRev;
                                _lastPersistedEnabled = followUpPersist;
                            }
                        }
                    }

                    return followUpRes;
                }

                return new HistoryOperationResult(true);
            }
            finally
            {
                SafeReleaseIoGate();
            }
        }).ConfigureAwait(false);
    }

    public async Task<HistoryOperationResult> RemoveAsync(string id, bool persistHistory)
    {
        if (string.IsNullOrWhiteSpace(id) || _disposed)
        {
            return new HistoryOperationResult(false);
        }

        return await Task.Run(async () =>
        {
            if (!await TryEnterIoGateAsync().ConfigureAwait(false))
            {
                return new HistoryOperationResult(false, "HistoryService has been disposed.");
            }

            try
            {
                List<HistoryEntry> candidate;
                long baseRevision;
                lock (_sync)
                {
                    var removedIdx = _entries.FindIndex(e => string.Equals(e.Id, id, StringComparison.Ordinal));
                    if (removedIdx < 0)
                    {
                        return new HistoryOperationResult(false);
                    }

                    baseRevision = _revision;
                    candidate = _entries
                        .Where((_, i) => i != removedIdx)
                        .Select(e => e.Clone())
                        .ToList();
                }

                var sync = WriteOrDeleteFiles(candidate, persistHistory);
                if (!sync.Success)
                {
                    return sync;
                }

                List<HistoryEntry>? followUpSnapshot = null;
                long followUpRev = 0;
                bool followUpPersist = false;

                lock (_sync)
                {
                    _entries.RemoveAll(e => string.Equals(e.Id, id, StringComparison.Ordinal));
                    if (_revision == baseRevision)
                    {
                        _desiredPersistEnabled = persistHistory && _entries.Count > 0;
                        _revision++;
                        _persistedRevision = _revision;
                        _lastPersistedEnabled = _desiredPersistEnabled;
                    }
                    else
                    {
                        // 写盘期间发生并发新增/修改：保留最新 _desiredPersistEnabled，并立即按当前最新状态补写一次
                        _revision++;
                        followUpRev = _revision;
                        followUpPersist = _desiredPersistEnabled;
                        followUpSnapshot = _entries.Select(e => e.Clone()).ToList();
                    }
                }

                if (followUpSnapshot is not null)
                {
                    var followUpRes = WriteOrDeleteFiles(followUpSnapshot, followUpPersist);
                    if (followUpRes.Success)
                    {
                        lock (_sync)
                        {
                            if (_revision == followUpRev)
                            {
                                _persistedRevision = followUpRev;
                                _lastPersistedEnabled = followUpPersist;
                            }
                        }
                    }

                    return followUpRes;
                }

                return new HistoryOperationResult(true);
            }
            finally
            {
                SafeReleaseIoGate();
            }
        }).ConfigureAwait(false);
    }

    public async Task<HistoryOperationResult> ClearAsync(bool deleteDiskFile = true)
    {
        if (_disposed)
        {
            return new HistoryOperationResult(false, "HistoryService has been disposed.");
        }

        return await Task.Run(async () =>
        {
            if (!await TryEnterIoGateAsync().ConfigureAwait(false))
            {
                return new HistoryOperationResult(false, "HistoryService has been disposed.");
            }

            try
            {
                if (deleteDiskFile)
                {
                    var del = TryDeleteDiskFiles();
                    if (!del.Success)
                    {
                        return del;
                    }
                }

                lock (_sync)
                {
                    _entries.Clear();
                    _loadBlockedByIoError = false;
                    LastLoadWarning = null;
                    _revision++;
                    _persistedRevision = _revision;
                    _lastPersistedEnabled = false;
                    _desiredPersistEnabled = false;
                }

                return new HistoryOperationResult(true);
            }
            finally
            {
                SafeReleaseIoGate();
            }
        }).ConfigureAwait(false);
    }

    public IReadOnlyList<HistoryEntry> Search(string? query, bool starredOnly = false)
    {
        var keyword = query?.Trim() ?? string.Empty;
        lock (_sync)
        {
            IEnumerable<HistoryEntry> seq = _entries;
            if (starredOnly)
            {
                seq = seq.Where(e => e.IsStarred);
            }

            if (!string.IsNullOrEmpty(keyword))
            {
                seq = seq.Where(e =>
                    e.ActionName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    e.InputText.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    e.OutputText.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    e.Model.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            }

            return seq.Select(e => e.Clone()).ToList();
        }
    }

    /// <summary>
    /// 在获取 _ioGate 后再从 _sync 读取当前最新快照落盘，避免过时快照覆盖或并发增删漏写。
    /// </summary>
    private Task<HistoryOperationResult> PersistLatestAsync()
    {
        if (_disposed)
        {
            return Task.FromResult(new HistoryOperationResult(false, "HistoryService has been disposed."));
        }

        return Task.Run(async () =>
        {
            if (!await TryEnterIoGateAsync().ConfigureAwait(false))
            {
                return new HistoryOperationResult(false, "HistoryService has been disposed.");
            }

            try
            {
                List<HistoryEntry> snapshot;
                long currentRevision;
                bool persistHistory;

                lock (_sync)
                {
                    if (_loadBlockedByIoError)
                    {
                        return new HistoryOperationResult(false, LastLoadWarning ?? "History file failed to load.");
                    }

                    currentRevision = _revision;
                    persistHistory = _desiredPersistEnabled;
                    if (_persistedRevision == currentRevision &&
                        _lastPersistedEnabled == persistHistory &&
                        (persistHistory
                            ? (_entries.Count == 0 ? !File.Exists(HistoryFilePath) : File.Exists(HistoryFilePath))
                            : !File.Exists(HistoryFilePath) && !File.Exists(TempHistoryFilePath)))
                    {
                        return new HistoryOperationResult(true);
                    }

                    snapshot = _entries.Select(e => e.Clone()).ToList();
                }

                var result = WriteOrDeleteFiles(snapshot, persistHistory);
                if (result.Success)
                {
                    lock (_sync)
                    {
                        if (_revision == currentRevision && _desiredPersistEnabled == persistHistory)
                        {
                            _persistedRevision = currentRevision;
                            _lastPersistedEnabled = persistHistory;
                        }
                    }
                }

                return result;
            }
            finally
            {
                SafeReleaseIoGate();
            }
        });
    }

    private async Task<bool> TryEnterIoGateAsync()
    {
        if (_disposed) return false;
        try
        {
            await _ioGate.WaitAsync().ConfigureAwait(false);
            if (_disposed)
            {
                SafeReleaseIoGate();
                return false;
            }

            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private void SafeReleaseIoGate()
    {
        try
        {
            _ioGate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static string ReadAllTextWithRetry(string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(60 * (attempt + 1));
            }
        }

        return File.ReadAllText(path);
    }

    private string? TryBackupCorruptHistoryFile()
    {
        try
        {
            if (!File.Exists(HistoryFilePath))
            {
                return null;
            }

            var info = new FileInfo(HistoryFilePath);
            if (info.Length == 0)
            {
                return null;
            }

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backupPath = Path.Combine(ConfigDirectory, $"history.dat.corrupt.{stamp}");
            File.Copy(HistoryFilePath, backupPath, overwrite: true);
            return backupPath;
        }
        catch
        {
            return null;
        }
    }

    private HistoryOperationResult WriteOrDeleteFiles(List<HistoryEntry> snapshot, bool persistHistory)
    {
        if (!persistHistory || snapshot.Count == 0)
        {
            return TryDeleteDiskFiles();
        }

        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            var protectedBlob = CredentialProtector.Protect(json);
            File.WriteAllText(TempHistoryFilePath, protectedBlob);
            File.Move(TempHistoryFilePath, HistoryFilePath, overwrite: true);
            return new HistoryOperationResult(true);
        }
        catch (Exception ex)
        {
            TryDeleteSingleFile(TempHistoryFilePath, out _);
            return new HistoryOperationResult(false, ex.Message);
        }
    }

    private HistoryOperationResult TryDeleteDiskFiles()
    {
        var okMain = TryDeleteSingleFile(HistoryFilePath, out var errMain);
        var okTemp = TryDeleteSingleFile(TempHistoryFilePath, out var errTemp);

        if (okMain && okTemp)
        {
            return new HistoryOperationResult(true);
        }

        var message = string.Join("; ", new[] { errMain, errTemp }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return new HistoryOperationResult(false, message);
    }

    private static bool TryDeleteSingleFile(string path, out string? error)
    {
        error = null;
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return !File.Exists(path);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_ioGate.Wait(2000))
            {
                _ioGate.Dispose();
            }
        }
        catch
        {
        }
    }
}
