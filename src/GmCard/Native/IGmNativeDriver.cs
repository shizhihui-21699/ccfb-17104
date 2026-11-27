using System.Runtime.InteropServices;

namespace GmCard.Native;

/// <summary>
/// 对密码卡原生驱动的最小抽象。生产实现 <see cref="PInvokeGmNativeDriver"/> 走 P/Invoke；
/// 压测/单测可注入内存模拟实现，从而在没有硬件的机器上确定性复现句柄复用竞态。
/// 所有方法都使用原始 <see cref="IntPtr"/>，引用计数由上层 SafeHandle 负责，
/// 不要在本接口的实现里自行缓存托管包装对象。
/// </summary>
public interface IGmNativeDriver
{
    int OpenDevice(string? deviceLabel, out IntPtr deviceHandle);

    int CloseDevice(IntPtr deviceHandle);

    int OpenSession(IntPtr deviceHandle, string operatorId, out IntPtr sessionHandle);

    int CloseSession(IntPtr sessionHandle);

    /// <summary>
    /// 同步签名。data/dataLength 指向的内存在调用返回前必须保持固定。
    /// </summary>
    int Sign(IntPtr sessionHandle, byte[] data, int dataLength, byte[] signatureBuffer, ref int signatureLength);

    /// <summary>
    /// 异步签名：提交后立即返回，完成时驱动在原生工作线程上调用 callback。
    /// <paramref name="userData"/> 原样透传给回调。
    /// </summary>
    int SignAsync(IntPtr sessionHandle, byte[] data, int dataLength,
        NativeSignCallback callback, IntPtr userData);

    /// <summary>
    /// 尝试取消一个已提交的异步操作；驱动不支持取消时返回错误码，封装层会继续等待回调。
    /// </summary>
    int TryCancel(IntPtr userData);
}
