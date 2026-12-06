using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal sealed partial class RdpNativeDiagnostics(string session)
{
    private const int MaxEvents = 64;
    private const string DisplayDriverFailure = "0x00000011";
    private readonly HashSet<string> _events = new(StringComparer.Ordinal);
    private string? _exitDetail;
    internal bool RemoteDisplayDriverFailed { get; private set; }
    private int _omitted;

    internal void Accept(string? line)
    {
        if (line is not { Length: > 0 and <= 4096 }) return;
        var exit = ExitPattern().Match(line);
        if (exit.Success)
        {
            string phase = exit.Groups[1].Value == "connect" ? "建立连接" : "会话运行";
            RemoteDisplayDriverFailed |= exit.Groups[4].Value.Equals(DisplayDriverFailure, StringComparison.OrdinalIgnoreCase);
            _exitDetail = $"阶段 {phase} · FreeRDP last_error {exit.Groups[3].Value} · RDP error_info {exit.Groups[4].Value}";
            ApplicationLog.Write("RDP", $"FreeRDP 原生退出 · 退出码 {exit.Groups[2].Value} · {_exitDetail}", session);
            return;
        }

        string? entry = FormatWarning(line);
        if (entry == null) return;
        if (_events.Count >= MaxEvents || !_events.Add(entry))
        {
            if (_omitted < int.MaxValue) ++_omitted;
            return;
        }
        ApplicationLog.Write("RDP", $"FreeRDP 原生 {entry}", session);
    }

    internal string DescribeExit(int code)
    {
        string reason = RemoteDisplayDriverFailed ? "Windows 远程会话显示驱动故障" : code switch
        {
            0 => "正常结束",
            1 => "断开连接",
            2 => "会话注销",
            3 => "会话空闲超时",
            5 => "连接被替换",
            11 => "用户断开连接",
            131 or 141 => "RDP 连接失败",
            132 => "身份验证失败",
            133 => "安全协商失败",
            143 => "TLS 连接失败",
            145 => "连接已取消",
            147 => "RDP 传输失败",
            _ => "客户端已结束"
        };
        string detail = _exitDetail is { } exitDetail ? $" · {exitDetail}"
            : code != 0 ? " · 未收到原生退出明细" : "";
        string omitted = _omitted > 0 ? $" · 合计省略重复或超量的原生事件 {_omitted} 条" : "";
        return $"{reason} · 退出码 {code}{detail}{omitted}";
    }

    internal static string? FormatWarning(string line)
    {
        var entry = WarningPattern().Match(line);
        if (!entry.Success) return null;
        // The prefix comes from WinPR. The free-form body can contain credentials or
        // remote data. Only known diagnostic identifiers and phrases leave the pipe.
        var body = line.AsSpan(entry.Length);
        var error = ErrorIdentifier().Match(line, entry.Length);
        string detail = error.Success ? $" · {error.Value}" : "";
        if (body.Contains("Failed to initialize H264 encoder", StringComparison.Ordinal))
            detail += " · H.264 编码器初始化失败";
        if (body.Contains("av_hwdevice_ctx_create(d3d11va) failed", StringComparison.OrdinalIgnoreCase))
            detail += " · D3D11VA 设备初始化失败";
        if (body.Contains("avcodec_receive_frame failed", StringComparison.Ordinal))
            detail += " · 解码器未能输出画面";
        if (body.Contains("Failed to initialize digest md4", StringComparison.Ordinal))
            detail += " · MD4 初始化失败";
        return $"{entry.Groups[1].Value} · {entry.Groups[2].Value} · {entry.Groups[3].Value}{detail}";
    }

    [GeneratedRegex(@"^SOULLINK_RDP_EXIT phase=(connect|session) exit=(\d{1,3}) last=(0x[0-9A-Fa-f]{8}) info=(0x[0-9A-Fa-f]{8})$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ExitPattern();

    [GeneratedRegex(@"^\[SL_RDP\]\[(WARN|ERROR|FATAL)\]\[((?:com\.freerdp|com\.winpr)(?:\.[A-Za-z0-9_-]+)*)\]\[([A-Za-z_][A-Za-z0-9_]{0,100})\]\s*",
        RegexOptions.CultureInvariant)]
    private static partial Regex WarningPattern();

    [GeneratedRegex(@"\b(?:FREERDP_ERROR|ERRCONNECT|ERRINFO)_[A-Z][A-Z0-9_]{1,79}\b", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorIdentifier();
}
