using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal sealed partial class RdpNativeDiagnostics(string session)
{
    private const int MaxEvents = 64;
    private const string DisplayDriverFailure = "0x00000011";
    private readonly HashSet<string> _events = new(StringComparer.Ordinal);
    private readonly HashSet<string> _receivedCodecIds = new(StringComparer.Ordinal);
    private string? _receivedGraphicsCodecs;
    private string? _exitDetail;
    private bool _remoteDisplayDriverFailed;
    private int _omitted;

    internal RdpGraphicsStatistics? GraphicsStatistics { get; init; }
    internal string? ReceivedGraphicsCodecs => Volatile.Read(ref _receivedGraphicsCodecs);
    internal bool RemoteDisplayDriverFailed => Volatile.Read(ref _remoteDisplayDriverFailed);

    internal void Accept(string? line)
    {
        if (line is not { Length: > 0 and <= 4096 }) return;
        if (line == "SOULLINK_RDP_GFX reset")
        {
            _receivedCodecIds.Clear();
            Volatile.Write(ref _receivedGraphicsCodecs, null);
            return;
        }

        var caps = GraphicsCapsPattern().Match(line);
        if (caps.Success)
        {
            string result = caps.Groups[3].Value == "1" ? "已接受" : "已拒绝";
            WriteEvent($"图形能力 {result} · 版本 {caps.Groups[1].Value} · 标志 {caps.Groups[2].Value}");
            return;
        }

        var codec = GraphicsCodecPattern().Match(line);
        if (codec.Success)
        {
            string codecId = codec.Groups[1].Value;
            string codecName = FormatGraphicsCodec(codecId);
            bool accepted = codec.Groups[2].Value == "1";
            if (accepted && _receivedCodecIds.Add(codecId))
            {
                string? previous = _receivedGraphicsCodecs;
                Volatile.Write(ref _receivedGraphicsCodecs, previous == null ? codecName : $"{previous} · {codecName}");
            }

            string result = accepted ? "已接受" : "已拒绝";
            WriteEvent($"图形编码 {result} · {codecName} · Codec ID {codecId}");
            return;
        }

        var meta = H264MetaPattern().Match(line);
        if (meta.Success)
        {
            string detail = meta.Groups[1].Value switch
            {
                "header" => "缺少区域数量字段",
                "count" => "区域数量超限",
                "rectangles" => "区域矩形字节不足",
                "quantizers" => "区域量化字节不足",
                "allocate_rectangles" => "区域矩形分配失败",
                "allocate_quantizers" => "区域量化分配失败",
                _ => "区域矩形无效"
            };
            WriteEvent($"H.264 元数据 {detail} · 区域数 {meta.Groups[2].Value} · 剩余字节 {meta.Groups[3].Value} · 所需字节 {meta.Groups[4].Value}");
            return;
        }

        var exit = ExitPattern().Match(line);
        if (exit.Success)
        {
            string phase = exit.Groups[1].Value == "connect" ? "建立连接" : "会话运行";
            string detail = $"阶段 {phase} · FreeRDP last_error {exit.Groups[3].Value} · RDP error_info {exit.Groups[4].Value}";
            Volatile.Write(ref _exitDetail, detail);
            if (exit.Groups[4].Value.Equals(DisplayDriverFailure, StringComparison.OrdinalIgnoreCase))
                Volatile.Write(ref _remoteDisplayDriverFailed, true);
            ApplicationLog.Write("RDP", $"FreeRDP 原生退出 · 退出码 {exit.Groups[2].Value} · {detail}", session);
            return;
        }

        string? entry = FormatWarning(line);
        if (entry != null) WriteEvent($"原生 {entry}");
    }

    private void WriteEvent(string entry)
    {
        if (_events.Count >= MaxEvents || !_events.Add(entry))
        {
            if (_omitted < int.MaxValue) Volatile.Write(ref _omitted, _omitted + 1);
            return;
        }
        ApplicationLog.Write("RDP", $"FreeRDP {entry}", session);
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
        string detail = Volatile.Read(ref _exitDetail) is { } exitDetail ? $" · {exitDetail}"
            : code != 0 ? " · 未收到原生退出明细" : "";
        int omittedCount = Volatile.Read(ref _omitted);
        string omitted = omittedCount > 0 ? $" · 合计省略重复或超量的原生事件 {omittedCount} 条" : "";
        return $"{reason} · 退出码 {code}{detail}{omitted}";
    }

    internal static string FormatGraphicsCodec(string codecId) => codecId switch
    {
        "0x0000" => "Uncompressed",
        "0x0003" => "RemoteFX",
        "0x0008" => "ClearCodec",
        "0x0009" => "RemoteFX Progressive",
        "0x000A" => "Planar",
        "0x000B" => "AVC420",
        "0x000C" => "Alpha",
        "0x000D" => "RemoteFX Progressive v2",
        "0x000E" => "AVC444",
        "0x000F" => "AVC444v2",
        _ => codecId
    };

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

    [GeneratedRegex(@"^SOULLINK_RDP_GFX caps=(0x[0-9A-F]{8}) flags=(0x[0-9A-F]{8}) accepted=([01])$",
        RegexOptions.CultureInvariant)]
    private static partial Regex GraphicsCapsPattern();

    [GeneratedRegex(@"^SOULLINK_RDP_GFX codec=(0x[0-9A-F]{4}) accepted=([01])$",
        RegexOptions.CultureInvariant)]
    private static partial Regex GraphicsCodecPattern();

    [GeneratedRegex(@"^SOULLINK_RDP_GFX_META error=(header|count|rectangles|quantizers|allocate_rectangles|allocate_quantizers|rectangle) regions=([0-9]{1,10}) remaining=([0-9]{1,20}) required=([0-9]{1,20})$",
        RegexOptions.CultureInvariant)]
    private static partial Regex H264MetaPattern();

    [GeneratedRegex(@"^SOULLINK_RDP_EXIT phase=(connect|session) exit=(\d{1,3}) last=(0x[0-9A-Fa-f]{8}) info=(0x[0-9A-Fa-f]{8})$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ExitPattern();

    [GeneratedRegex(@"^\[SL_RDP\]\[(WARN|ERROR|FATAL)\]\[((?:com\.freerdp|com\.winpr)(?:\.[A-Za-z0-9_-]+)*)\]\[([A-Za-z_][A-Za-z0-9_]{0,100})\]\s*",
        RegexOptions.CultureInvariant)]
    private static partial Regex WarningPattern();

    [GeneratedRegex(@"\b(?:FREERDP_ERROR|ERRCONNECT|ERRINFO)_[A-Z][A-Z0-9_]{1,79}\b", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorIdentifier();
}
