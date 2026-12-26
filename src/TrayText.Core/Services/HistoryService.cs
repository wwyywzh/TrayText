using System.Text.Encodings.Web;
using System.Text.Json;
using TrayText.Core.Models;

namespace TrayText.Core.Services;

public readonly record struct HistoryOperationResult(bool Success, string? ErrorMessage = null);

/// <summary>
/// 管理最近 N 次操作历史（N 上限严格为 20）。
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

    private readonly object _sync = new();
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private List<HistoryEntry> _entries = [];
    private long _revision;
    private long _persistedRevision = -1;
    private bool _lastPersistedEnabled;
    private bool _desiredPersistEnabled;
    private volatile bool _disposed;

    public string ConfigDirectory { get; }
    public string HistoryFilePath => Path.Combine(ConfigDirectory, "history.dat");
    public string TempHistoryFilePath => HistoryFilePath + ".tmp";

    public HistoryService(string? configDirectory = null)
    {
        ConfigDirectory = string.IsNullOrWhiteSpace(configDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TrayText")
            : configDirectory;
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

    public IReadOnlyList<HistoryEntry> Load(int maxCount, bool persistHistory)
    {
        var limit = AppSettings.ClampHistoryMaxCount(maxCount);
        if (_disposed) return [];

        _ioGate.Wait();
        try
        {
            lock (_sync)
            {
                _entries = [];
                _revision++;

                if (!persistHistory || limit <= 0)
                {
                    // 若上次因文件锁定未能删除旧历史文件，启动时自动重试清理，防止旧记录复活
                    var cleanup = TryDeleteDiskFiles();
                    _persistedRevision = cleanup.Success ? _revision : -1;
                    _lastPersistedEnabled = false;
                    _desiredPersistEnabled = false;
                    return [];
                }

                _desiredPersistEnabled = true;

                if (!File.Exists(HistoryFilePath))
                {
                    TryDeleteSingleFile(TempHistoryFilePath, out _);
                    _persistedRevision = _revision;
                    _lastPersistedEnabled = true;
                    return [];
                }

                try
                {
                    var protectedBlob = File.ReadAllText(HistoryFilePath).Trim();
                    var plainJson = CredentialProtector.Unprotect(protectedBlob);
                    if (string.IsNullOrWhiteSpace(plainJson))
                    {
                        return [];
                    }

                    var loaded = JsonSerializer.Deserialize<List<HistoryEntry>>(plainJson, JsonOptions);
                    if (loaded is null || loaded.Count == 0)
                    {
                        return [];
                    }

                    _entries = loaded
                        .Where(e => !string.IsNullOrWhiteSpace(e.InputText) || !string.IsNullOrWhiteSpace(e.OutputText))
                        .OrderByDescending(e => e.TimestampUtc)
                        .Take(limit)
                        .ToList();

                    foreach (var item in _entries)
                    {
                        if (string.IsNullOrWhiteSpace(item.Id))
                        {
                            item.Id = Guid.NewGuid().ToString("N")[..10];
                        }
                    }

                    _persistedRevision = _revision;
                    _lastPersistedEnabled = true;
                    return _entries.Select(e => e.Clone()).ToList();
                }
                catch
                {
                    _entries = [];
                    return [];
                }
            }
        }
        finally
        {
            SafeReleaseIoGate();
        }
    }

    public Task<HistoryOperationResult> AddRecordAsync(HistoryEntry entry, int maxCount, bool persistHistory)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var limit = AppSettings.ClampHistoryMaxCount(maxCount);

        lock (_sync)
        {
            if (limit <= 0)
            {
                _entries.Clear();
                _revision++;
                _desiredPersistEnabled = false;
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
                    item.TimestampUtc = DateTimeOffset.UtcNow;
                }

                _entries.Insert(0, item);
                if (_entries.Count > limit)
                {
                    _entries.RemoveRange(limit, _entries.Count - limit);
                }

                _revision++;
                _desiredPersistEnabled = persistHistory;
            }
        }

        return PersistLatestAsync();
    }

    public Task<HistoryOperationResult> ApplyRetentionAsync(int maxCount, bool persistHistory)
    {
        var limit = AppSettings.ClampHistoryMaxCount(maxCount);
        var shouldPersist = persistHistory && limit > 0;
        bool canSkipIo;

        lock (_sync)
        {
            var mutated = false;
            if (limit <= 0)
            {
                if (_entries.Count > 0)
                {
                    _entries.Clear();
                    mutated = true;
                }
            }
            else if (_entries.Count > limit)
            {
                _entries.RemoveRange(limit, _entries.Count - limit);
                mutated = true;
            }

            if (mutated)
            {
                _revision++;
            }

            _desiredPersistEnabled = shouldPersist;
            canSkipIo = !mutated &&
                        _persistedRevision == _revision &&
                        _lastPersistedEnabled == shouldPersist &&
                        (shouldPersist
                            ? (_entries.Count == 0 ? !File.Exists(HistoryFilePath) : File.Exists(HistoryFilePath))
                            : !File.Exists(HistoryFilePath) && !File.Exists(TempHistoryFilePath));
        }

        if (canSkipIo)
        {
            return Task.FromResult(new HistoryOperationResult(true));
        }

        return PersistLatestAsync();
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
                        _desiredPersistEnabled = persistHistory;
                        _revision++;
                        _persistedRevision = _revision;
                        _lastPersistedEnabled = persistHistory;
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

    public IReadOnlyList<HistoryEntry> Search(string? query)
    {
        var keyword = query?.Trim() ?? string.Empty;
        lock (_sync)
        {
            if (string.IsNullOrEmpty(keyword))
            {
                return _entries.Select(e => e.Clone()).ToList();
            }

            return _entries
                .Where(e =>
                    e.ActionName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    e.InputText.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    e.OutputText.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    e.Model.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Clone())
                .ToList();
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
