namespace GmCard;

/// <summary>
/// 封装层诊断计数与可选跟踪回调。全部无锁（Interlocked），热路径可直接调用。
/// </summary>
public static class GmCardDiagnostics
{
    private static long _sessionsOpened;
    private static long _sessionsClosed;
    private static long _inFlightCalls;
    private static long _nativeCloseFailures;
    private static long _leasesAcquired;
    private static Action<string>? _traceSink;

    public static long SessionsOpened => Interlocked.Read(ref _sessionsOpened);
    public static long SessionsClosed => Interlocked.Read(ref _sessionsClosed);
    public static long InFlightCalls => Interlocked.Read(ref _inFlightCalls);
    public static long NativeCloseFailures => Interlocked.Read(ref _nativeCloseFailures);
    public static long LeasesAcquired => Interlocked.Read(ref _leasesAcquired);

    /// <summary>
    /// 安装跟踪回调（如接到日志框架）。回调必须线程安全且绝不抛异常，
    /// 它可能在原生回调线程/终结器线程上执行。
    /// </summary>
    public static void SetTraceSink(Action<string>? sink) => Volatile.Write(ref _traceSink, sink);

    internal static void Trace(string message)
    {
        var sink = Volatile.Read(ref _traceSink);
        if (sink is not null)
        {
            try { sink(message); }
            catch { /* 诊断路径不能反噬业务线程 */ }
        }
    }

    internal static void RecordSessionOpened() => Interlocked.Increment(ref _sessionsOpened);
    internal static void RecordSessionClosed() => Interlocked.Increment(ref _sessionsClosed);
    internal static void RecordCloseFailure() => Interlocked.Increment(ref _nativeCloseFailures);
    internal static void RecordLeaseAcquired() => Interlocked.Increment(ref _leasesAcquired);
    internal static IDisposable EnterCall() => new CallScope();

    private sealed class CallScope : IDisposable
    {
        public CallScope() => Interlocked.Increment(ref _inFlightCalls);
        public void Dispose() => Interlocked.Decrement(ref _inFlightCalls);
    }
}
