using System.Runtime.InteropServices;
using System.Security;
using GmCard.Native;

namespace GmCard;

/// <summary>
/// 密码卡会话句柄的唯一合法持有者。
///
/// 修复要点：
/// 1. 句柄值不再以裸 IntPtr 暴露给业务对象，GC 现在能通过 SafeHandle 的引用计数
///    感知“原生调用仍在进行”这一事实；
/// 2. 每次原生调用前 DangerousAddRef（计数 2→3），调用结束 DangerousRelease（3→2）。
///    即使包装对象此刻已不可达，refCount ≥ 2 时关键终结器也不会运行 ReleaseHandle；
/// 3. Dispose 先把计数 2→1，最后一个在途调用 Release 到 0 时才真正 SDF_CloseSession。
///    因此“关闭”和“在途原生调用”天然互斥，且等待发生在 Dispose 线程，热路径无锁；
/// 4. SafeHandle 内部保证 ReleaseHandle 全局只执行一次，杜绝重复关闭后句柄值被驱动复用。
/// </summary>
[SecurityCritical]
public sealed class GmSessionSafeHandle : SafeHandle
{
    private readonly IGmNativeDriver _driver;

    [SecuritySafeCritical]
    internal GmSessionSafeHandle(IGmNativeDriver driver)
        : base(IntPtr.Zero, ownsHandle: true)
    {
        _driver = driver;
    }

    public override bool IsInvalid
    {
        [SecurityCritical]
        get => handle == IntPtr.Zero || handle == new IntPtr(-1);
    }

    /// <summary>
    /// OpenSession 成功后回填原始句柄。封装为 internal 而非直接调用受保护的 SetHandle，
    /// 保证外部程序集无法篡改已持有的句柄值。
    /// </summary>
    [SecuritySafeCritical]
    internal void SetRawHandle(IntPtr raw) => SetHandle(raw);

    [SecurityCritical]
    protected override bool ReleaseHandle()
    {
        // 关键终结器约束：不分配托管内存、不获取可能阻塞的锁、不触碰其它终结对象。
        int status = _driver.CloseSession(handle);
        if (status != GmStatus.SDR_OK)
        {
            GmCardDiagnostics.RecordCloseFailure();
            GmCardDiagnostics.Trace($"SDF_CloseSession 返回 0x{status:X8}，handle=0x{handle.ToInt64():X}");
            // 返回 false 时 SafeHandle 会通过 releaseHandleFailed MDA 上报；
            // 句柄已在驱动侧失效的情况下不重试，避免误关被复用的新会话。
            return false;
        }

        GmCardDiagnostics.RecordSessionClosed();
        return true;
    }
}
