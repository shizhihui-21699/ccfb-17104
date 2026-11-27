using System.Runtime.InteropServices;

namespace GmCard.Native;

/// <summary>
/// 异步签名完成回调（由原生驱动在其工作线程上回调）。
/// 调用约定按 Windows 厂商 SDF 驱动惯例取 StdCall；ARM/x64 平台 StdCall 与 Cdecl 等价。
/// </summary>
/// <param name="status">原生返回码，SDR_OK 表示成功。</param>
/// <param name="signature">签名值缓冲区指针，回调返回后驱动不再保证有效，必须在回调内立即拷贝。</param>
/// <param name="signatureLength">签名值实际长度。</param>
/// <param name="userData">发起异步调用时透传的上下文指针。</param>
[UnmanagedFunctionPointer(CallingConvention.StdCall)]
public delegate void NativeSignCallback(int status, IntPtr signature, int signatureLength, IntPtr userData);
