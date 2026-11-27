using GmCard.Native;

namespace GmCard.Stress;

/// <summary>
/// 事故旧封装的等价复刻：裸 IntPtr + 终结器关闭，没有任何引用计数。
/// 仅用于在压测中确定性复现“在途调用期间被 GC 终结 → 句柄复用 → 跨营业员签名”。
/// 生产代码中不应存在此类。
/// </summary>
public sealed class LegacyBuggySession : IDisposable
{
    private readonly IGmNativeDriver _driver;
    private readonly string _operatorId;
    private IntPtr _handle;
    private int _disposed;

    public LegacyBuggySession(IGmNativeDriver driver, IntPtr deviceHandle, string operatorId)
    {
        _driver = driver;
        _operatorId = operatorId;
        GmNativeException.Check(nameof(IGmNativeDriver.OpenSession),
            driver.OpenSession(deviceHandle, operatorId, out _handle));
    }

    public string OperatorId => _operatorId;

    public IntPtr DangerousHandle => _handle;

    /// <summary>
    /// 典型旧写法：局部变量 p 在原生调用返回前对 JIT 而言已“最后使用完毕”，
    /// Release 优化下 this 也可能同时不可达，终结器可在 Sign 阻塞期间运行。
    /// </summary>
    public byte[] Sign(byte[] data)
    {
        return SignOnHandle(_driver, _handle, data);
    }

    /// <summary>
    /// 纯静态入口：调用方只持有裸句柄，不持有本包装对象。
    /// 模拟优化 JIT 下业务侧最后一个强引用消失、原生调用仍在阻塞的窗口。
    /// </summary>
    public static byte[] SignOnHandle(IGmNativeDriver driver, IntPtr handle, byte[] data)
    {
        var p = handle;
        var sig = new byte[512];
        int len = sig.Length;
        int status = driver.Sign(p, data, data.Length, sig, ref len);
        GmNativeException.Check(nameof(IGmNativeDriver.Sign), status);
        Array.Resize(ref sig, len);
        return sig;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        if (_handle != IntPtr.Zero)
        {
            _driver.CloseSession(_handle);
            _handle = IntPtr.Zero;
        }
        GC.SuppressFinalize(this);
    }

    ~LegacyBuggySession()
    {
        // 事故核心：终结器不关心原生调用是否在途，直接关闭。
        if (_handle != IntPtr.Zero)
        {
            try { _driver.CloseSession(_handle); }
            catch { /* 终结器里吞异常 */ }
        }
    }
}
