using System.Runtime.InteropServices;
using System.Security;

namespace GmCard;

/// <summary>
/// 一次在途原生调用的“引用计数租约”。获取即 DangerousAddRef，Dispose 即 DangerousRelease，
/// 用 using 保证任何异常路径、异步取消路径下计数都能归还。
///
/// 这是整个修复的热路径核心：Acquire/Release 内部各是一条 Interlocked 原子操作，
/// 没有内核等待、没有 lock，行情高峰下每次签名只增加纳秒级固定开销。
/// </summary>
public readonly struct SafeHandleLease : IDisposable
{
    private readonly SafeHandle _handle;
    private readonly bool _success;

    private SafeHandleLease(SafeHandle handle, bool success)
    {
        _handle = handle;
        _success = success;
    }

    /// <summary>
    /// 为在途原生调用获取租约。句柄已关闭/已释放时抛 <see cref="ObjectDisposedException"/>，
    /// 拒绝把一个可能已被驱动复用的句柄值继续传给原生层。
    /// </summary>
    [SecurityCritical]
    internal static SafeHandleLease Acquire(SafeHandle handle)
    {
        bool success = false;
        try
        {
            handle.DangerousAddRef(ref success);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(handle.GetType().Name, "会话已关闭，拒绝在释放后的句柄上发起原生调用");
        }
        catch (InvalidOperationException)
        {
            // 句柄被标记为无效（SetHandleAsInvalid）后 AddRef 的表现
            throw new ObjectDisposedException(handle.GetType().Name, "会话句柄已失效，拒绝发起原生调用");
        }

        if (!success)
        {
            throw new ObjectDisposedException(handle.GetType().Name, "DangerousAddRef 拒绝：会话句柄已关闭");
        }

        GmCardDiagnostics.RecordLeaseAcquired();
        return new SafeHandleLease(handle, true);
    }

    /// <summary>当前租约保护下的原始句柄值。仅可在 using 作用域内传给原生调用。</summary>
    internal IntPtr DangerousHandle => _handle.DangerousGetHandle();

    [SecurityCritical]
    public void Dispose()
    {
        if (_success)
        {
            _handle.DangerousRelease();
        }
    }
}
