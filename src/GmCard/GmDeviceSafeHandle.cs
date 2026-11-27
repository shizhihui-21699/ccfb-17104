using System.Runtime.InteropServices;
using System.Security;
using GmCard.Native;

namespace GmCard;

/// <summary>
/// 密码卡设备句柄（SDF_OpenDevice 返回值）。设备通常一个进程只开一个，
/// 生命周期跟随 <see cref="GmCardDevice"/>，同样禁止裸 IntPtr 持有。
/// </summary>
[SecurityCritical]
public sealed class GmDeviceSafeHandle : SafeHandle
{
    private readonly IGmNativeDriver _driver;

    [SecuritySafeCritical]
    internal GmDeviceSafeHandle(IGmNativeDriver driver)
        : base(IntPtr.Zero, ownsHandle: true)
    {
        _driver = driver;
    }

    public override bool IsInvalid
    {
        [SecurityCritical]
        get => handle == IntPtr.Zero || handle == new IntPtr(-1);
    }

    [SecuritySafeCritical]
    internal void SetRawHandle(IntPtr raw) => SetHandle(raw);

    [SecurityCritical]
    protected override bool ReleaseHandle()
    {
        // ReleaseHandle 由关键终结器触发，约束：不分配、不等待锁、不访问其它终结对象。
        // _driver 是普通托管对象，生产实现为无终结器的静态 P/Invoke 包装类，安全。
        int status = _driver.CloseDevice(handle);
        if (status != GmStatus.SDR_OK)
        {
            GmCardDiagnostics.RecordCloseFailure();
            GmCardDiagnostics.Trace($"SDF_CloseDevice 返回 0x{status:X8}，handle=0x{handle.ToInt64():X}");
            return false;
        }
        return true;
    }
}
