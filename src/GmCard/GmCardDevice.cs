using GmCard.Native;

namespace GmCard;

/// <summary>
/// 密码卡设备（SDF_OpenDevice 级），进程内通常单例。
/// 负责打开/关闭设备句柄，并作为会话工厂；自身 Dispose 不影响已打开会话的安全关闭。
/// </summary>
public sealed class GmCardDevice : IDisposable
{
    private readonly IGmNativeDriver _driver;
    private GmDeviceSafeHandle? _deviceHandle;
    private int _disposed;

    public GmCardDevice(IGmNativeDriver driver)
    {
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
    }

    internal IGmNativeDriver Driver => _driver;

    public void Open(string? deviceLabel = null)
    {
        ThrowIfDisposed();
        if (_deviceHandle is not null)
        {
            throw new InvalidOperationException("设备已经打开，禁止重复 Open。");
        }

        var safe = new GmDeviceSafeHandle(_driver);
        GmNativeException.Check(nameof(IGmNativeDriver.OpenDevice),
            _driver.OpenDevice(deviceLabel, out IntPtr raw));
        safe.SetRawHandle(raw);
        _deviceHandle = safe;
    }

    /// <summary>
    /// 为指定营业员打开独立会话。会话之间绝不共享句柄，从机制上隔离密钥上下文。
    /// </summary>
    public GmCardSession OpenSession(string operatorId)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(operatorId))
        {
            throw new ArgumentException("营业员标识不能为空", nameof(operatorId));
        }
        if (_deviceHandle is null || _deviceHandle.IsInvalid)
        {
            throw new InvalidOperationException("设备尚未打开，请先调用 Open。");
        }

        return GmCardSession.Open(_driver, _deviceHandle, operatorId);
    }

    internal void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(GmCardDevice));
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        // 没有终结器：SafeHandle 自带关键终结器，托管包装提前被回收也不会漏关句柄。
        _deviceHandle?.Dispose();
        GC.SuppressFinalize(this);
    }
}
