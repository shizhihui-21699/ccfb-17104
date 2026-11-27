namespace GmCard.Native;

/// <summary>
/// GM/T 0018 (SDF) 常见返回码。具体取值以密码卡厂商手册为准，
/// 这里只列出封装层需要显式判别的几个，其余错误码原样透传。
/// </summary>
public static class GmStatus
{
    public const int SDR_OK = 0x00000000;

    public const int SDR_BASE = 0x01000000;

    /// <summary>操作被取消。</summary>
    public const int SDR_CANCEL = SDR_BASE + 0x0000000E;

    /// <summary>参数错误。</summary>
    public const int SDR_ARGERR = SDR_BASE + 0x00000020;

    /// <summary>句柄错误。</summary>
    public const int SDR_HANDLEERR = SDR_BASE + 0x00000021;

    /// <summary>设备/会话未打开或已关闭。</summary>
    public const int SDR_NOTOPEN = SDR_BASE + 0x00000022;

    /// <summary>设备/会话状态不允许当前操作。</summary>
    public const int SDR_STATEERR = SDR_BASE + 0x00000023;
}
