using System.Runtime.InteropServices;
using System.Text;
using GmCard;
using GmCard.Native;

namespace GmCard.Stress;

/// <summary>
/// 内存模拟的国密卡驱动，精确复刻事故所需的原生侧语义：
///
/// 1. CloseSession 后句柄值进入空闲链表，下一次 OpenSession 立即复用同一数值
///    （真实驱动的句柄通常就是会话槽位索引，必然小整数循环复用）；
/// 2. 句柄按营业员标识记录归属，Sign 时校验“当前持有者”与“在途调用发起者”是否一致，
///    不一致即记录 Violation——这就是“甲的密钥签了乙的委托”的可观测形态；
/// 3. Sign 可阻塞在 Gate 上，测试可以在原生调用在途时强制 GC + 终结，确定性制造竞态；
/// 4. 全程线程安全，并统计在途调用数供断言。
/// </summary>
public sealed class MockGmDriver : IGmNativeDriver
{
    public sealed record Violation(IntPtr Handle, string ExpectedOperator, string ActualOperator, string Stage);

    private readonly object _gate = new();
    private readonly Stack<IntPtr> _freeHandles = new();
    private readonly Dictionary<IntPtr, string> _handleOwner = new();
    private readonly Dictionary<IntPtr, int> _inFlight = new();
    private readonly Dictionary<IntPtr, CancelState> _asyncCancels = new();
    private readonly List<Violation> _violations = new();
    private long _nextHandleValue = 0x1000;
    private long _deviceOpenRefs;

    /// <summary>打开后若为 true，发生归属违例直接抛异常（新封装测试用）；false 仅记录（旧封装复现用）。</summary>
    public bool ThrowOnViolation { get; set; } = true;

    /// <summary>同步 Sign 进入原生侧后、执行前等待的门闩，null 表示不阻塞。</summary>
    public ManualResetEventSlim? SignGate { get; set; }

    /// <summary>异步操作在回调前的模拟耗时。</summary>
    public TimeSpan AsyncDelay { get; set; } = TimeSpan.FromMilliseconds(2);

    public IReadOnlyList<Violation> Violations
    {
        get { lock (_gate) { return _violations.ToArray(); } }
    }

    public int InFlightTotal
    {
        get { lock (_gate) { return _inFlight.Values.Sum(); } }
    }

    public int OpenHandleCount
    {
        get { lock (_gate) { return _handleOwner.Count; } }
    }

    internal string DumpOpenHandles()
    {
        lock (_gate)
        {
            return string.Join(", ", _handleOwner.Select(kv => $"0x{kv.Key.ToInt64():X}={kv.Value}"));
        }
    }

    public int OpenDevice(string? deviceLabel, out IntPtr deviceHandle)
    {
        // 引用计数：测试中多个 GmCardDevice 可顺序/嵌套打开同一模拟设备
        Interlocked.Increment(ref _deviceOpenRefs);
        deviceHandle = new IntPtr(0xDEAD);
        return GmStatus.SDR_OK;
    }

    public int CloseDevice(IntPtr deviceHandle)
    {
        Interlocked.Decrement(ref _deviceOpenRefs);
        return GmStatus.SDR_OK;
    }

    public int OpenSession(IntPtr deviceHandle, string operatorId, out IntPtr sessionHandle)
    {
        lock (_gate)
        {
            if (_freeHandles.Count > 0)
            {
                sessionHandle = _freeHandles.Pop(); // 关键：立刻复用刚关闭的句柄值
            }
            else
            {
                sessionHandle = new IntPtr(Interlocked.Increment(ref _nextHandleValue));
            }
            _handleOwner[sessionHandle] = operatorId;
            return GmStatus.SDR_OK;
        }
    }

    public int CloseSession(IntPtr sessionHandle)
    {
        lock (_gate)
        {
            if (!_handleOwner.Remove(sessionHandle, out var owner))
            {
                return GmStatus.SDR_HANDLEERR;
            }
            _freeHandles.Push(sessionHandle);
            return GmStatus.SDR_OK;
        }
    }

    public int Sign(IntPtr sessionHandle, byte[] data, int dataLength, byte[] signatureBuffer, ref int signatureLength)
    {
        string caller;
        lock (_gate)
        {
            if (!_handleOwner.TryGetValue(sessionHandle, out var currentOwner))
            {
                return GmStatus.SDR_NOTOPEN; // 句柄已关闭——事故现场的典型返回路径
            }
            caller = currentOwner;
            _inFlight[sessionHandle] = _inFlight.GetValueOrDefault(sessionHandle) + 1;
        }

        try
        {
            SignGate?.Wait();

            // 模拟在途期间句柄被关闭并重新分配给别的营业员：
            // 此时持有者若已换人，本次签名用的就是错误的密钥上下文。
            lock (_gate)
            {
                if (!_handleOwner.TryGetValue(sessionHandle, out var holderNow) || holderNow != caller)
                {
                    RecordViolation(sessionHandle, caller,
                        _handleOwner.TryGetValue(sessionHandle, out var someone) ? someone : "<closed>", "Sign");
                    if (ThrowOnViolation)
                    {
                        return GmStatus.SDR_HANDLEERR;
                    }
                }

                int len = WriteMockSignature(sessionHandle, caller, data, dataLength, signatureBuffer);
                signatureLength = len;
                return GmStatus.SDR_OK;
            }
        }
        finally
        {
            lock (_gate)
            {
                int left = _inFlight.GetValueOrDefault(sessionHandle) - 1;
                if (left <= 0) { _inFlight.Remove(sessionHandle); }
                else { _inFlight[sessionHandle] = left; }
            }
        }
    }

    public int SignAsync(IntPtr sessionHandle, byte[] data, int dataLength,
        NativeSignCallback callback, IntPtr userData)
    {
        string caller;
        lock (_gate)
        {
            if (!_handleOwner.TryGetValue(sessionHandle, out var currentOwner))
            {
                return GmStatus.SDR_NOTOPEN;
            }
            caller = currentOwner;
            _inFlight[sessionHandle] = _inFlight.GetValueOrDefault(sessionHandle) + 1;
        }

        var cancel = new CancelState();
        lock (_gate)
        {
            _asyncCancels[userData] = cancel;
        }

        var captured = cancel;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            // 模拟卡内处理耗时。纯原子标志轮询，不持有任何等待句柄，
            // 从根上消除“登记清理与工作项并发”的对象生命周期竞态。
            int remainingMs = (int)Math.Max(1, AsyncDelay.TotalMilliseconds);
            while (remainingMs > 0 && !captured.IsCanceled)
            {
                int slice = Math.Min(remainingMs, 1);
                Thread.Sleep(slice);
                remainingMs -= slice;
            }
            FinishAsync(sessionHandle, caller, data, dataLength, callback, userData, captured);
        });

        return GmStatus.SDR_OK;
    }

    private void FinishAsync(IntPtr sessionHandle, string caller, byte[] data, int dataLength,
        NativeSignCallback callback, IntPtr userData, CancelState cancel)
    {
        int status;
        IntPtr sigPtr;
        int sigLen;
        var buffer = new byte[256];

        lock (_gate)
        {
            if (cancel.IsCanceled)
            {
                status = GmStatus.SDR_CANCEL;
                sigPtr = IntPtr.Zero;
                sigLen = 0;
            }
            else if (!_handleOwner.TryGetValue(sessionHandle, out var holderNow) || holderNow != caller)
            {
                RecordViolation(sessionHandle, caller,
                    _handleOwner.TryGetValue(sessionHandle, out var someone) ? someone : "<closed>", "SignAsync");
                status = ThrowOnViolation ? GmStatus.SDR_HANDLEERR : GmStatus.SDR_OK;
                sigPtr = IntPtr.Zero;
                sigLen = 0;
            }
            else
            {
                sigLen = WriteMockSignature(sessionHandle, caller, data, dataLength, buffer);
                sigPtr = Marshal.AllocHGlobal(sigLen);
                Marshal.Copy(buffer, 0, sigPtr, sigLen);
                status = GmStatus.SDR_OK;
            }
        }

        callback(status, sigPtr, sigLen, userData);
        if (sigPtr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(sigPtr);
        }
        ForgetAsyncRegistration(userData);
        lock (_gate)
        {
            int left = _inFlight.GetValueOrDefault(sessionHandle) - 1;
            if (left <= 0) { _inFlight.Remove(sessionHandle); }
            else { _inFlight[sessionHandle] = left; }
        }
    }

    public int TryCancel(IntPtr userData)
    {
        lock (_gate)
        {
            if (_asyncCancels.TryGetValue(userData, out var cancel))
            {
                cancel.Cancel();
                return GmStatus.SDR_OK;
            }
            return GmStatus.SDR_STATEERR;
        }
    }

    internal void ForgetAsyncRegistration(IntPtr userData)
    {
        lock (_gate)
        {
            // CancelState 只含一个 int 标志，无等待句柄，直接摘除即可
            _asyncCancels.Remove(userData);
        }
    }

    /// <summary>异步操作的取消状态：纯托管原子标志，无外部句柄生命周期问题。</summary>
    private sealed class CancelState
    {
        private int _canceled;

        public bool IsCanceled => Volatile.Read(ref _canceled) != 0;

        public void Cancel() => Interlocked.Exchange(ref _canceled, 1);
    }    private void RecordViolation(IntPtr handle, string expected, string actual, string stage)
    {
        _violations.Add(new Violation(handle, expected, actual, stage));
    }

    /// <summary>
    /// 伪造签名：把句柄值与营业员标识编进签名头，测试据此校验签名确实来自正确会话。
    /// </summary>
    private static int WriteMockSignature(IntPtr handle, string operatorId, byte[] data, int dataLength, byte[] buffer)
    {
        string header = $"SIG|h={handle.ToInt64():X}|op={operatorId}|len={dataLength}|";
        int headerLen = Encoding.UTF8.GetBytes(header, buffer);
        int copy = Math.Min(dataLength, buffer.Length - headerLen);
        Array.Copy(data, 0, buffer, headerLen, copy);
        return headerLen + copy;
    }

    public static string ReadOperator(byte[] signature)
    {
        var text = Encoding.UTF8.GetString(signature);
        const string marker = "op=";
        int start = text.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        int end = text.IndexOf('|', start);
        return text[start..end];
    }
}
