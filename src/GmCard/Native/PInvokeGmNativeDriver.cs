using System.Runtime.InteropServices;
using System.Text;

namespace GmCard.Native;

/// <summary>
/// 生产环境驱动封装：直接 P/Invoke 厂商 SDF 动态库，全部使用原始 IntPtr。
/// 句柄生命周期完全交给 <see cref="GmSessionSafeHandle"/> 的引用计数，
/// 这里故意不使用 SafeHandle 形参的封送方式——因为异步回调跨越原生调用返回点，
/// 封送器自动 AddRef/Release 只覆盖单次调用，回调路径必须手工管理计数（见 GmCardSession）。
///
/// 部署时把 DllImport 的库名换成实际厂商库（Windows 一般为 xxxsdf.dll，
/// Linux/ARM 一般为 libxxxsdf.so），字符串编码以厂商手册为准（ANSI/UTF-8 二选一）。
/// </summary>
public sealed class PInvokeGmNativeDriver : IGmNativeDriver
{
    private const string NativeLib = "gm_sdf";

    /*
     * —— 另一种可选写法（仅同步接口可用）——
     * 让封送器自动保活，DangerousAddRef/DangerousRelease 由封送器成对生成：
     *
     *   [DllImport(NativeLib)]
     *   private static extern int SDF_Sign(GmSessionSafeHandle hSession,
     *       byte[] pucData, int uiDataLength,
     *       byte[] pucSignature, ref int puiSignatureLength);
     *
     * 本封装统一走原始 IntPtr + 手工计数，使同步/异步两条路径的保活规则完全一致，
     * 也避免“同步靠封送器、异步靠手工”两套心智模型日后被改坏。
     */

    [DllImport(NativeLib, CharSet = CharSet.Ansi, SetLastError = false)]
    private static extern int SDF_OpenDevice([MarshalAs(UnmanagedType.LPStr)] StringBuilder? deviceLabel,
        out IntPtr phDeviceHandle);

    [DllImport(NativeLib, SetLastError = false)]
    private static extern int SDF_CloseDevice(IntPtr hDeviceHandle);

    [DllImport(NativeLib, CharSet = CharSet.Ansi, SetLastError = false)]
    private static extern int SDF_OpenSession(IntPtr hDeviceHandle,
        [MarshalAs(UnmanagedType.LPStr)] StringBuilder operatorId,
        out IntPtr phSessionHandle);

    [DllImport(NativeLib, SetLastError = false)]
    private static extern int SDF_CloseSession(IntPtr hSessionHandle);

    [DllImport(NativeLib, SetLastError = false)]
    private static extern int SDF_Sign(IntPtr hSessionHandle, byte[] pucData, int uiDataLength,
        byte[] pucSignature, ref int puiSignatureLength);

    [DllImport(NativeLib, SetLastError = false)]
    private static extern int SDF_SignAsync(IntPtr hSessionHandle, byte[] pucData, int uiDataLength,
        NativeSignCallback pCallback, IntPtr pUserData);

    [DllImport(NativeLib, SetLastError = false)]
    private static extern int SDF_TryCancel(IntPtr pUserData);

    public int OpenDevice(string? deviceLabel, out IntPtr deviceHandle) =>
        SDF_OpenDevice(deviceLabel is null ? null : new StringBuilder(deviceLabel), out deviceHandle);

    public int CloseDevice(IntPtr deviceHandle) => SDF_CloseDevice(deviceHandle);

    public int OpenSession(IntPtr deviceHandle, string operatorId, out IntPtr sessionHandle) =>
        SDF_OpenSession(deviceHandle, new StringBuilder(operatorId), out sessionHandle);

    public int CloseSession(IntPtr sessionHandle) => SDF_CloseSession(sessionHandle);

    public int Sign(IntPtr sessionHandle, byte[] data, int dataLength,
        byte[] signatureBuffer, ref int signatureLength) =>
        SDF_Sign(sessionHandle, data, dataLength, signatureBuffer, ref signatureLength);

    public int SignAsync(IntPtr sessionHandle, byte[] data, int dataLength,
        NativeSignCallback callback, IntPtr userData) =>
        SDF_SignAsync(sessionHandle, data, dataLength, callback, userData);

    public int TryCancel(IntPtr userData) => SDF_TryCancel(userData);
}
