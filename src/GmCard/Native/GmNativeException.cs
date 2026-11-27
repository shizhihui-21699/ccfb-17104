namespace GmCard.Native;

/// <summary>
/// 原生驱动返回非成功状态时抛出。保留原始错误码，便于对接厂商排障手册。
/// </summary>
public sealed class GmNativeException : Exception
{
    public GmNativeException(string operation, int status)
        : base($"国密卡原生调用 {operation} 失败，返回码 0x{status:X8}")
    {
        Operation = operation;
        Status = status;
    }

    /// <summary>触发异常的原生接口名，如 Sign / CloseSession。</summary>
    public string Operation { get; }

    /// <summary>驱动返回的原始错误码。</summary>
    public int Status { get; }

    /// <summary>原生返回码守卫：非 SDR_OK 即抛出并保留原始错误码。</summary>
    public static void Check(string operation, int status)
    {
        if (status != GmStatus.SDR_OK)
        {
            throw new GmNativeException(operation, status);
        }
    }
}
