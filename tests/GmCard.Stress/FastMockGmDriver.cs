using System.Runtime.InteropServices;
using GmCard.Native;

namespace GmCard.Stress;

/// <summary>
/// 无锁轻量驱动，仅供吞吐基准使用：不做归属校验、不复用句柄，
/// 目标是让测出来的数字尽量接近“封装层自身开销”而不是模拟层开销。
/// 句柄用每线程递增的稠密整数，避免缓存行伪共享。
/// </summary>
public sealed class FastMockGmDriver : IGmNativeDriver
{
    private long _handleSeed;
    private readonly ThreadLocal<long> _threadHandle = new(() => 0);

    public int OpenDevice(string? deviceLabel, out IntPtr deviceHandle)
    {
        deviceHandle = new IntPtr(0xFADE);
        return GmStatus.SDR_OK;
    }

    public int CloseDevice(IntPtr deviceHandle) => GmStatus.SDR_OK;

    public int OpenSession(IntPtr deviceHandle, string operatorId, out IntPtr sessionHandle)
    {
        long v = Interlocked.Increment(ref _handleSeed);
        _threadHandle.Value = v;
        sessionHandle = new IntPtr(v);
        return GmStatus.SDR_OK;
    }

    public int CloseSession(IntPtr sessionHandle) => GmStatus.SDR_OK;

    public int Sign(IntPtr sessionHandle, byte[] data, int dataLength, byte[] signatureBuffer, ref int signatureLength)
    {
        // 模拟一次纯内存的签名运算，制造真实工作量但不进入任何锁
        int n = Math.Min(dataLength, signatureBuffer.Length);
        int acc = sessionHandle.GetHashCode();
        for (int i = 0; i < n; i++)
        {
            acc = acc * 31 + data[i];
            signatureBuffer[i] = (byte)acc;
        }
        signatureLength = n;
        return GmStatus.SDR_OK;
    }

    public int SignAsync(IntPtr sessionHandle, byte[] data, int dataLength,
        NativeSignCallback callback, IntPtr userData)
    {
        var buffer = new byte[Math.Min(dataLength, 256)];
        int len = buffer.Length;
        int status = Sign(sessionHandle, data, dataLength, buffer, ref len);
        IntPtr p = Marshal.AllocHGlobal(len);
        Marshal.Copy(buffer, 0, p, len);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            callback(status, p, len, userData);
            Marshal.FreeHGlobal(p);
        });
        return GmStatus.SDR_OK;
    }

    public int TryCancel(IntPtr userData) => GmStatus.SDR_STATEERR;
}
