using System.Runtime.InteropServices;
using GmCard.Native;

namespace GmCard;

/// <summary>
/// 营业员密码卡会话的托管包装。
///
/// 设计约束（对应事故根因）：
/// - 本类不持有任何裸 IntPtr 字段，句柄值只存在于 <see cref="GmSessionSafeHandle"/> 中；
/// - 本类不实现终结器。即使本对象在原生调用期间被 GC 判定不可达，SafeHandle 仍因
///   在途租约（refCount≥2）保持存活，ReleaseHandle 不可能提前执行；
/// - 同步调用：using 租约包住整个原生调用，GC.KeepAlive 仅作纵深防御；
/// - 异步调用：提交前 AddRef，租约随 GCHandle 上下文跨越提交/回调两个线程，
///   在原生回调（或取消清理）中 Release，覆盖整个在途窗口；
/// - 热路径无 lock：互斥由 SafeHandle 引用计数 + 内部等待机制实现。
/// </summary>
public sealed class GmCardSession : IDisposable
{
    /// <summary>SM2 签名值上限给 512 字节，足够容纳 DER 编码及厂商私有封装。</summary>
    private const int MaxSignatureLength = 512;

    private readonly IGmNativeDriver _driver;
    private readonly GmDeviceSafeHandle _deviceHandle;
    private readonly string _operatorId;
    private readonly GmSessionSafeHandle _sessionHandle;
    private int _disposed;

    private GmCardSession(IGmNativeDriver driver, GmDeviceSafeHandle deviceHandle,
        string operatorId, GmSessionSafeHandle sessionHandle)
    {
        _driver = driver;
        _deviceHandle = deviceHandle;
        _operatorId = operatorId;
        _sessionHandle = sessionHandle;
    }

    /// <summary>会话归属的营业员标识，仅用于审计/防御性校验，不参与原生调用。</summary>
    public string OperatorId => _operatorId;

    internal static GmCardSession Open(IGmNativeDriver driver, GmDeviceSafeHandle deviceHandle, string operatorId)
    {
        var safe = new GmSessionSafeHandle(driver);
        // 先拿到 SafeHandle 再 SetHandle：OpenSession 抛异常时 safe 仍处于零句柄状态，
        // ReleaseHandle 不会被触发，不会误关任何句柄。
        GmNativeException.Check(nameof(IGmNativeDriver.OpenSession),
            driver.OpenSession(deviceHandle.DangerousGetHandle(), operatorId, out IntPtr raw));
        safe.SetRawHandle(raw);
        GmCardDiagnostics.RecordSessionOpened();
        return new GmCardSession(driver, deviceHandle, operatorId, safe);
    }

    /// <summary>
    /// 同步签名。
    ///
    /// JIT 保活说明（Release 模式复现难点）：
    /// JIT 可以把普通局部变量的引用存活期压缩到最后一次使用处，唯独 SafeHandle 的
    /// DangerousAddRef/DangerousRelease 是带 GCReport 的运行时辅助调用，JIT 不会
    /// 跨过它们优化掉句柄引用。因此保活不依赖源码里局部变量摆在哪里。
    /// </summary>
    public byte[] Sign(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        ThrowIfDisposed();

        var signature = new byte[MaxSignatureLength];
        int signatureLength = signature.Length;

        // 计数 2→3：从此刻起，即使本 GmCardSession 对象不可达，终结器也不能关闭会话。
        using (SafeHandleLease.Acquire(_sessionHandle))
        using (GmCardDiagnostics.EnterCall())
        {
            // 数组在 P/Invoke 期间由封送器自动固定；原生调用同步返回，无需手工 GCHandle。
            int status = _driver.Sign(
                _sessionHandle.DangerousGetHandle(),
                data, data.Length, signature, ref signatureLength);

            // 纵深防御：显式声明句柄必须存活到原生调用返回之后。
            // 正常情况下租约的 Release（using 末尾）已覆盖该语义，这一行不删，
            // 防止日后有人把租约重构没了。
            GC.KeepAlive(_sessionHandle);

            GmNativeException.Check(nameof(IGmNativeDriver.Sign), status);
        }
        // 计数 3→2。若此时 Dispose 已先把计数降到 1，这里的 Release 直接触发真正关闭。

        if (signatureLength <= 0 || signatureLength > signature.Length)
        {
            throw new GmNativeException(nameof(IGmNativeDriver.Sign), GmStatus.SDR_ARGERR);
        }

        var result = new byte[signatureLength];
        Array.Copy(signature, result, signatureLength);
        return result;
    }

    /// <summary>
    /// 异步签名：原生驱动在自己的工作线程完成后回调。
    ///
    /// 跨回调保活链条：
    /// 1. 提交前 Acquire 租约（2→3），并把状态对象用 GCHandle（Normal 强引用）钉住；
    /// 2. 委托由状态对象持有、状态对象由 GCHandle 持有、GCHandle 地址透传 userData，
    ///    整条链在回调前都是 GC 根，委托不会被回收（回收委托会导致回调时 CLR 崩溃）；
    /// 3. 回调内立即拷贝签名 → 释放 GCHandle → 释放租约（3→2），顺序不可颠倒；
    /// 4. 取消只是请求驱动中止，租约仍要等到原生回调到达才释放——驱动不支持取消时，
    ///    绝不能提前 Release，否则又回到“关闭早于在途调用”的老问题。
    /// </summary>
    public Task<byte[]> SignAsync(byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ThrowIfDisposed();

        var state = new AsyncState(this, data);
        state.RegisterCancellation(cancellationToken);

        int status;
        try
        {
            status = _driver.SignAsync(
                _sessionHandle.DangerousGetHandle(),
                data, data.Length,
                state.Callback,
                state.UserData);
        }
        catch
        {
            // 提交阶段就抛异常（如 EntryPointNotFound）：回调永远不会来，自行回收全部资源。
            state.ReleaseNativeResources();
            throw;
        }

        if (status != GmStatus.SDR_OK)
        {
            state.ReleaseNativeResources();
            GmNativeException.Check(nameof(IGmNativeDriver.SignAsync), status);
        }

        return state.Task;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0 || _sessionHandle.IsClosed)
        {
            throw new ObjectDisposedException($"GmCardSession[{_operatorId}]");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // SafeHandle.Dispose 语义：若仍有在途租约，内部等待（无锁事件）直到最后一次
        // DangerousRelease 才执行 ReleaseHandle。等待只发生在关闭线程，签名线程不阻塞。
        _sessionHandle.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 异步签名状态机。强引用链：GCHandle → AsyncState → 委托/租约/缓冲区。
    /// </summary>
    private sealed class AsyncState
    {
        private readonly GmCardSession _session;
        private readonly TaskCompletionSource<byte[]> _tcs;
        private readonly GCHandle _selfHandle;
        private readonly SafeHandleLease _lease;
        private readonly NativeSignCallback _callback;
        private CancellationTokenRegistration _cancellationRegistration;
        private int _completed;
        private int _resourcesReleased;

        internal AsyncState(GmCardSession session, byte[] data)
        {
            _session = session;
            Data = data;
            _tcs = new TaskCompletionSource<byte[]>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            // 顺序：先拿租约，再钉自身。钉住之后原生侧才可能通过 userData 回调进来。
            _lease = SafeHandleLease.Acquire(session._sessionHandle);
            _callback = OnNativeCallback; // 委托被本对象字段持有，随 GCHandle 一起保活
            _selfHandle = GCHandle.Alloc(this);
        }

        internal byte[] Data { get; }

        internal IntPtr UserData => GCHandle.ToIntPtr(_selfHandle);

        internal NativeSignCallback Callback => _callback;

        internal Task<byte[]> Task => _tcs.Task;

        internal void RegisterCancellation(CancellationToken token)
        {
            if (token.CanBeCanceled)
            {
                _cancellationRegistration = token.Register(static s =>
                {
                    var self = (AsyncState)s!;
                    int cancelStatus = self._session._driver.TryCancel(self.UserData);
                    if (cancelStatus != GmStatus.SDR_OK && cancelStatus != GmStatus.SDR_CANCEL)
                    {
                        // 驱动不支持取消：什么也不做，继续等原生回调。不能释放租约。
                        GmCardDiagnostics.Trace($"TryCancel 返回 0x{cancelStatus:X8}，等待原生回调");
                    }
                }, this);
            }
        }

        // 原生回调线程入口。必须静态/实例均可，但绝不能被 GC：由 _selfHandle 根保证。
        private void OnNativeCallback(int status, IntPtr signature, int signatureLength, IntPtr userData)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
            {
                // 驱动重复回调防御：第一次回调已释放资源，后续直接丢弃。
                return;
            }

            try
            {
                if (status == GmStatus.SDR_OK && signatureLength > 0)
                {
                    // 指针在本回调返回后失效，必须当场拷贝到托管数组。
                    var result = new byte[signatureLength];
                    Marshal.Copy(signature, result, 0, signatureLength);
                    _tcs.TrySetResult(result);
                }
                else
                {
                    _tcs.TrySetException(new GmNativeException(
                        nameof(IGmNativeDriver.SignAsync),
                        status == GmStatus.SDR_OK ? GmStatus.SDR_ARGERR : status));
                }
            }
            finally
            {
                ReleaseNativeResources();
            }
        }

        internal void ReleaseNativeResources()
        {
            // 幂等：提交失败路径与回调路径都可能走到。
            if (Interlocked.Exchange(ref _resourcesReleased, 1) != 0)
            {
                return;
            }

            _cancellationRegistration.Dispose();
            if (_selfHandle.IsAllocated)
            {
                _selfHandle.Free();
            }
            _lease.Dispose(); // 最后释放租约：此前原生侧的一切访问都在计数保护下
        }
    }
}
