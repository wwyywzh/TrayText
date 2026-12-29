using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TrayText.Services;

public enum KeepAwakeMode
{
    Off = 0,
    Indefinite = 1,
    Timed = 2
}

public sealed record KeepAwakeState(
    KeepAwakeMode Mode,
    bool KeepScreenOn,
    DateTimeOffset? ExpiresAtUtc,
    TimeSpan? Duration = null)
{
    public bool IsActive => Mode != KeepAwakeMode.Off;

    public TimeSpan? GetRemaining(DateTimeOffset? nowUtc = null)
    {
        if (Mode != KeepAwakeMode.Timed || ExpiresAtUtc is null)
        {
            return null;
        }

        var diff = ExpiresAtUtc.Value - (nowUtc ?? DateTimeOffset.UtcNow);
        return diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
    }
}

/// <summary>
/// Windows 原生防休眠 / 保持屏幕常亮服务（类似 PowerToys Awake）：
/// - 采用独立的按需后台线程专门调用 kernel32.dll!SetThreadExecutionState，彻底隔离 WPF MediaPlayer / Shell 对话框等 UI 线程 COM 组件，避免主线程电源状态被静默冲掉；
/// - 关闭状态时零后台线程、零 CPU 占用；开启期间按单调时钟计时并定期重申状态，不修改系统电源计划；
/// - 定时到期、手动关闭或程序退出时，由同一专用线程清除 ES_CONTINUOUS 后退出，不留任何后遗症。
/// </summary>
public sealed class KeepAwakeService : IDisposable
{
    [Flags]
    public enum ExecutionState : uint
    {
        None = 0,
        SystemRequired = 0x00000001,
        DisplayRequired = 0x00000002,
        Continuous = 0x80000000
    }

    public static readonly TimeSpan MaxTimedDuration = TimeSpan.FromDays(365);

    private readonly Func<ExecutionState, ExecutionState> _setExecutionState;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<TimeSpan> _monotonicNow;
    private readonly TimeSpan _reassertInterval;
    private readonly object _sync = new();
    private readonly ManualResetEventSlim _signal = new(false);

    private KeepAwakeState _state = new(KeepAwakeMode.Off, KeepScreenOn: true, ExpiresAtUtc: null, Duration: null);
    private TimeSpan? _expiresAtMonotonic;
    private long _lastNotifiedMinuteBucket = -1;
    private Thread? _workerThread;
    private int _workerGeneration;
    private ManualResetEventSlim? _pendingAck;
    private bool _lastApplySucceeded = true;
    private bool _disposed;

    public event EventHandler<KeepAwakeState>? StateChanged;

    public KeepAwakeState CurrentState
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    public KeepAwakeService(
        Func<ExecutionState, ExecutionState>? setExecutionState = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<TimeSpan>? monotonicNow = null,
        TimeSpan? reassertInterval = null)
    {
        _setExecutionState = setExecutionState ?? NativeSetThreadExecutionState;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _monotonicNow = monotonicNow ?? (() => TimeSpan.FromMilliseconds(Environment.TickCount64));
        _reassertInterval = reassertInterval is { TotalMilliseconds: >= 10 }
            ? reassertInterval.Value
            : TimeSpan.FromSeconds(30);
    }

    public static ExecutionState ComputeExecutionFlags(KeepAwakeState state)
    {
        if (!state.IsActive)
        {
            return ExecutionState.Continuous;
        }

        var flags = ExecutionState.Continuous | ExecutionState.SystemRequired;
        if (state.KeepScreenOn)
        {
            flags |= ExecutionState.DisplayRequired;
        }

        return flags;
    }

    public void TurnOff()
    {
        UpdateState(prev =>
        {
            if (prev.Mode == KeepAwakeMode.Off)
            {
                return (prev, null, false);
            }

            return (new KeepAwakeState(KeepAwakeMode.Off, prev.KeepScreenOn, null, null), null, true);
        });
    }

    public void SetIndefinite(bool? keepScreenOn = null)
    {
        UpdateState(prev =>
        {
            var screenOn = keepScreenOn ?? prev.KeepScreenOn;
            var next = new KeepAwakeState(KeepAwakeMode.Indefinite, screenOn, null, null);
            return (next, null, next != prev);
        });
    }

    public void SetTimed(TimeSpan duration, bool? keepScreenOn = null)
    {
        if (duration <= TimeSpan.Zero)
        {
            TurnOff();
            return;
        }

        var clamped = duration > MaxTimedDuration ? MaxTimedDuration : duration;
        UpdateState(prev =>
        {
            var screenOn = keepScreenOn ?? prev.KeepScreenOn;
            var utcNow = _utcNow();
            var monoNow = _monotonicNow();
            var maxAllowed = DateTimeOffset.MaxValue - utcNow;
            var safeDuration = clamped > maxAllowed ? maxAllowed : clamped;
            var expiresUtc = utcNow + safeDuration;
            var expiresMono = monoNow + safeDuration;
            var next = new KeepAwakeState(KeepAwakeMode.Timed, screenOn, expiresUtc, safeDuration);
            return (next, expiresMono, true);
        });
    }

    public void SetKeepScreenOn(bool keepScreenOn)
    {
        UpdateState(prev =>
        {
            if (prev.KeepScreenOn == keepScreenOn)
            {
                return (prev, _expiresAtMonotonic, false);
            }

            var next = prev with { KeepScreenOn = keepScreenOn };
            return (next, _expiresAtMonotonic, true);
        });
    }

    /// <summary>
    /// 立即检查定时模式是否已到期并刷新剩余分钟数（右键展开托盘菜单或测试时可主动调用）。
    /// </summary>
    public void CheckExpiration()
    {
        KeepAwakeState? notifyState = null;
        Thread? threadToJoin = null;

        lock (_sync)
        {
            if (_disposed || _state.Mode != KeepAwakeMode.Timed || _expiresAtMonotonic is null)
            {
                return;
            }

            var remaining = _expiresAtMonotonic.Value - _monotonicNow();
            if (remaining <= TimeSpan.Zero)
            {
                _state = new KeepAwakeState(KeepAwakeMode.Off, _state.KeepScreenOn, null, null);
                _expiresAtMonotonic = null;
                _lastNotifiedMinuteBucket = -1;
                _workerGeneration++;
                threadToJoin = _workerThread;
                _signal.Set();
                notifyState = _state;
            }
            else
            {
                var bucket = ComputeMinuteBucket(remaining);
                if (bucket != _lastNotifiedMinuteBucket)
                {
                    _lastNotifiedMinuteBucket = bucket;
                    notifyState = _state;
                }
            }
        }

        if (threadToJoin is not null && Thread.CurrentThread != threadToJoin)
        {
            threadToJoin.Join(TimeSpan.FromSeconds(2));
        }

        if (notifyState is not null)
        {
            RaiseStateChangedSafe(notifyState);
        }
    }

    private void UpdateState(Func<KeepAwakeState, (KeepAwakeState Next, TimeSpan? ExpiresMono, bool Changed)> computeNext)
    {
        ManualResetEventSlim? ackToWait = null;
        Thread? threadToJoin = null;
        KeepAwakeState? stateToNotify = null;
        bool wasActive;
        bool isNowActive;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            var prev = _state;
            wasActive = prev.IsActive;
            var (next, expiresMono, changed) = computeNext(prev);
            if (!changed)
            {
                return;
            }

            _state = next;
            _expiresAtMonotonic = expiresMono;
            _lastNotifiedMinuteBucket = next.Mode == KeepAwakeMode.Timed && expiresMono is not null
                ? ComputeMinuteBucket(expiresMono.Value - _monotonicNow())
                : -1;
            isNowActive = next.IsActive;

            if (isNowActive)
            {
                _workerGeneration++;
                ackToWait = new ManualResetEventSlim(false);
                _pendingAck = ackToWait;
                EnsureWorkerStartedLocked();
                _signal.Set();
            }
            else if (wasActive)
            {
                _workerGeneration++;
                threadToJoin = _workerThread;
                _signal.Set();
            }

            stateToNotify = next;
        }

        if (ackToWait is not null)
        {
            ackToWait.Wait(TimeSpan.FromSeconds(2));
            ackToWait.Dispose();

            // 若 Windows 拒绝了 SetThreadExecutionState（返回 0），回滚为 Off，避免托盘亮假灯
            lock (_sync)
            {
                if (!_lastApplySucceeded && _state.IsActive)
                {
                    _state = new KeepAwakeState(KeepAwakeMode.Off, _state.KeepScreenOn, null, null);
                    _expiresAtMonotonic = null;
                    _lastNotifiedMinuteBucket = -1;
                    _workerGeneration++;
                    threadToJoin = _workerThread;
                    _signal.Set();
                    stateToNotify = _state;
                }
            }
        }

        if (threadToJoin is not null && Thread.CurrentThread != threadToJoin)
        {
            threadToJoin.Join(TimeSpan.FromSeconds(2));
        }

        if (stateToNotify is not null)
        {
            RaiseStateChangedSafe(stateToNotify);
        }
    }

    private void EnsureWorkerStartedLocked()
    {
        if (_workerThread is { IsAlive: true })
        {
            return;
        }

        var thread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "TrayText.KeepAwake"
        };
        _workerThread = thread;
        thread.Start();
    }

    private void WorkerLoop()
    {
        var appliedActive = false;
        try
        {
            while (true)
            {
                KeepAwakeState snapshot;
                TimeSpan? expiresMono;
                ManualResetEventSlim? ack;
                int gen;

                lock (_sync)
                {
                    if (_disposed || !_state.IsActive)
                    {
                        _pendingAck?.Set();
                        _pendingAck = null;
                        break;
                    }

                    snapshot = _state;
                    expiresMono = _expiresAtMonotonic;
                    ack = _pendingAck;
                    _pendingAck = null;
                    gen = _workerGeneration;
                    _signal.Reset();
                }

                // 在专用线程上设置/重申电源保持标志
                var flags = ComputeExecutionFlags(snapshot);
                var ok = TryInvokeSetExecutionState(flags);
                if (ok)
                {
                    appliedActive = true;
                }

                lock (_sync)
                {
                    _lastApplySucceeded = ok;
                    ack?.Set();
                }

                if (!ok)
                {
                    break;
                }

                // 计算下一次唤醒等待时长（定时模式精确对齐到期时刻，防止短定时延迟）
                var waitDuration = _reassertInterval;
                if (snapshot.Mode == KeepAwakeMode.Timed && expiresMono is not null)
                {
                    var remaining = expiresMono.Value - _monotonicNow();
                    if (remaining <= TimeSpan.Zero)
                    {
                        HandleWorkerTimedExpiration(gen);
                        break;
                    }

                    if (remaining < waitDuration)
                    {
                        waitDuration = remaining;
                    }
                }

                var waitMs = (int)Math.Clamp(Math.Ceiling(waitDuration.TotalMilliseconds), 10, int.MaxValue);
                try
                {
                    _signal.Wait(waitMs);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                // 等待结束（未被外部主动打断）时检查定时到期或分钟倒计时变化
                if (snapshot.Mode == KeepAwakeMode.Timed && expiresMono is not null)
                {
                    var remAfterWait = expiresMono.Value - _monotonicNow();
                    if (remAfterWait <= TimeSpan.Zero)
                    {
                        if (HandleWorkerTimedExpiration(gen))
                        {
                            break;
                        }
                    }
                    else
                    {
                        KeepAwakeState? tickNotify = null;
                        lock (_sync)
                        {
                            if (!_disposed && _workerGeneration == gen && _state.Mode == KeepAwakeMode.Timed)
                            {
                                var bucket = ComputeMinuteBucket(remAfterWait);
                                if (bucket != _lastNotifiedMinuteBucket)
                                {
                                    _lastNotifiedMinuteBucket = bucket;
                                    tickNotify = _state;
                                }
                            }
                        }

                        if (tickNotify is not null)
                        {
                            RaiseStateChangedSafe(tickNotify);
                        }
                    }
                }
            }
        }
        finally
        {
            if (appliedActive)
            {
                _ = TryInvokeSetExecutionState(ExecutionState.Continuous);
            }

            lock (_sync)
            {
                _pendingAck?.Set();
                _pendingAck = null;
                if (ReferenceEquals(_workerThread, Thread.CurrentThread))
                {
                    _workerThread = null;
                }
            }
        }
    }

    private bool HandleWorkerTimedExpiration(int expectedGeneration)
    {
        KeepAwakeState? expiredState = null;
        lock (_sync)
        {
            if (_disposed || _workerGeneration != expectedGeneration || _state.Mode != KeepAwakeMode.Timed)
            {
                return false;
            }

            _state = new KeepAwakeState(KeepAwakeMode.Off, _state.KeepScreenOn, null, null);
            _expiresAtMonotonic = null;
            _lastNotifiedMinuteBucket = -1;
            _workerGeneration++;
            expiredState = _state;
        }

        if (expiredState is not null)
        {
            RaiseStateChangedSafe(expiredState);
        }

        return true;
    }

    private bool TryInvokeSetExecutionState(ExecutionState flags)
    {
        try
        {
            var prev = _setExecutionState(flags);
            return prev != ExecutionState.None;
        }
        catch
        {
            return false;
        }
    }

    private void RaiseStateChangedSafe(KeepAwakeState state)
    {
        var handlers = StateChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (var d in handlers.GetInvocationList())
        {
            try
            {
                ((EventHandler<KeepAwakeState>)d).Invoke(this, state);
            }
            catch
            {
                // 隔离单个订阅者异常，确保电源管理线程与其他订阅者不受影响
            }
        }
    }

    private static long ComputeMinuteBucket(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) return 0;
        if (remaining < TimeSpan.FromMinutes(1)) return 0;
        return (long)Math.Ceiling(remaining.TotalMinutes);
    }

    private static ExecutionState NativeSetThreadExecutionState(ExecutionState esFlags)
    {
        return OperatingSystem.IsWindows()
            ? SetThreadExecutionState(esFlags)
            : ExecutionState.Continuous;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState esFlags);

    public void Dispose()
    {
        Thread? threadToJoin;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _state = _state with { Mode = KeepAwakeMode.Off, ExpiresAtUtc = null, Duration = null };
            _expiresAtMonotonic = null;
            _workerGeneration++;
            threadToJoin = _workerThread;
            _signal.Set();
        }

        var joined = true;
        if (threadToJoin is not null && Thread.CurrentThread != threadToJoin)
        {
            joined = threadToJoin.Join(TimeSpan.FromSeconds(2));
        }

        if (joined)
        {
            try { _signal.Dispose(); } catch { }
        }
    }
}
