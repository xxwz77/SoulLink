using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal sealed partial class RdpNativeDiagnostics(string session)
{
    private const int MaxEvents = 64;
    private const int MaxAvc444Events = 24;
    private const string GpuGatePrefix = "SOULLINK_RDP_GPU_GATE ";
    private const string DisplayDriverFailure = "0x00000011";
    private readonly HashSet<string> _events = new(StringComparer.Ordinal);
    private readonly HashSet<string> _receivedCodecIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _adapterEvents = new(StringComparer.Ordinal);
    private readonly HashSet<string> _gpuGateEvents = new(StringComparer.Ordinal);
    private readonly HashSet<(string Codec, string Stage, string Segment, string Error, long Wake)> _avc444Events = [];
    private Task _diagnosticsEnded = Task.CompletedTask;
    private CancellationTokenSource? _stopDiagnostics;
    private string? _receivedGraphicsCodecs;
    private string? _exitDetail;
    private bool _remoteDisplayDriverFailed;
    private string? _hardwareAdapterFailure;
    private int _omitted;
    private int _avc444Omitted;
    private int _processId;
    private int _diagnosticsIncomplete;
    private WakeObservation? _lastWake;

    internal RdpGraphicsStatistics? GraphicsStatistics { get; init; }
    internal Func<int, WakeObservation?>? ReadWake { get; init; }
    internal string? ReceivedGraphicsCodecs => Volatile.Read(ref _receivedGraphicsCodecs);
    internal bool RemoteDisplayDriverFailed => Volatile.Read(ref _remoteDisplayDriverFailed);
    internal string? HardwareAdapterFailure => Volatile.Read(ref _hardwareAdapterFailure);

    internal sealed record WakeObservation(long Sequence, int Phase);

    internal void ObserveWake(WakeObservation wake) => Volatile.Write(ref _lastWake, wake);

    internal void StartReading(Process process)
    {
        _processId = process.Id;
        GraphicsStatistics?.AttachProcess(_processId);
        var cancellation = _stopDiagnostics = new CancellationTokenSource();
        _diagnosticsEnded = ReadDiagnosticsAsync(process.StandardError, cancellation.Token);
    }

    private async Task ReadDiagnosticsAsync(StreamReader stderr, CancellationToken cancellation)
    {
        try
        {
            while (await stderr.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
            {
                if (cancellation.IsCancellationRequested) return;
                Accept(line);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            NoteIncompleteDiagnostics("读取原生诊断流失败");
        }
    }

    internal void StopReading()
    {
        using var cancellation = Interlocked.Exchange(ref _stopDiagnostics, null);
        cancellation?.Cancel();
    }

    private void NoteIncompleteDiagnostics(string reason)
    {
        if (Interlocked.Exchange(ref _diagnosticsIncomplete, 1) == 0)
            ApplicationLog.Write("RDP", $"FreeRDP 原生进程 PID {_processId} · {reason} · 原生诊断流未确认完整", session);
    }

    internal async Task WaitForExitAsync(Process process, TimeSpan? diagnosticDrain = null)
    {
        // Process.WaitForExitAsync also waits on redirected streams. Wait on the process
        // event separately so an inherited stderr handle cannot block closing or recovery.
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Exited(object? sender, EventArgs args) => exited.TrySetResult();
        process.Exited += Exited;
        try
        {
            process.EnableRaisingEvents = true;
            if (!process.HasExited) await exited.Task.ConfigureAwait(false);
            try
            {
                await _diagnosticsEnded.WaitAsync(diagnosticDrain ?? TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                NoteIncompleteDiagnostics("退出后等待诊断流结束超时");
            }
        }
        finally
        {
            process.Exited -= Exited;
            StopReading();
        }
    }

    internal void Accept(string? line)
    {
        if (line is not { Length: > 0 and <= 4096 }) return;
        if (line.StartsWith(GpuGatePrefix, StringComparison.Ordinal) && GpuGatePattern().IsMatch(line))
        {
            if (_gpuGateEvents.Count < 32 && _gpuGateEvents.Add(line))
                ApplicationLog.Write("RDP", $"FreeRDP GPU 合成资格 · PID {_processId} · {line[GpuGatePrefix.Length..]}", session);
            return;
        }
        var presenter = PresenterPattern().Match(line);
        if (presenter.Success)
        {
            string state = presenter.Groups[1].Value;
            string result = state switch
            {
                "2" => "DXGI 已提交画面",
                "3" => $"DXGI 不可用，切回 SDL · HRESULT 0x{presenter.Groups[2].Value}",
                _ => "正在初始化 DXGI"
            };
            WriteEvent(result);
            return;
        }
        var adapter = AdapterPattern().Match(line);
        if (adapter.Success)
        {
            if (_adapterEvents.Count < 8 && _adapterEvents.Add(line)) RecordAdapter(adapter);
            return;
        }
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

        var avc444 = Avc444FailurePattern().Match(line);
        if (avc444.Success)
        {
            WriteAvc444Failure(avc444);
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
            ApplicationLog.Write("RDP", $"FreeRDP 原生退出 · 原生进程 PID {_processId} · 退出码 {exit.Groups[2].Value} · {detail}", session);
            return;
        }

        string? entry = FormatWarning(line);
        if (entry != null) WriteEvent($"原生 {entry} · 原生进程 PID {_processId}");
    }

    private void RecordAdapter(Match report)
    {
        var fields = report.Groups;
        string requestedKind = fields["requested"].Value;
        string actualKind = fields["actual"].Value;
        string requested = requestedKind switch
        {
            "integrated" => "CPU 硬解（核显）",
            "discrete" => "GPU 硬解（独显）",
            _ => "系统自动"
        };
        string actual = actualKind switch
        {
            "integrated" => "核显",
            "discrete" => "独显",
            "software" => "软件设备",
            _ => "未知"
        };
        string outcome = fields["outcome"].Value;
        if (fields["status"].Value == "failed")
        {
            string failure = outcome switch
            {
                "preferred_missing" => $"未找到{requested}所需的显卡",
                "preferred_unavailable" => $"{requested}无法初始化 H.264 解码设备",
                "default_failed" => "系统默认显卡无法初始化 D3D11VA",
                _ => ""
            };
            if (failure.Length == 0 || (requestedKind == "automatic") != (outcome == "default_failed")) return;
            if (outcome is "preferred_missing" or "preferred_unavailable")
                Volatile.Write(ref _hardwareAdapterFailure, failure);
            ApplicationLog.Write("RDP", $"FreeRDP D3D11VA 设备失败 · 原生进程 PID {_processId} · {failure}", session);
            return;
        }
        if (outcome == "automatic" ? requestedKind != "automatic" || actualKind == "software"
            : outcome != "preferred" || requestedKind == "automatic" || requestedKind != actualKind)
            return;
        string name = "名称未知";
        string hex = fields["name"].Value;
        if (hex != "-")
        {
            try
            {
                var description = new UTF8Encoding(false, true).GetString(Convert.FromHexString(hex));
                if (description.Length <= 127 && description.All(character =>
                    !char.IsControl(character) && char.GetUnicodeCategory(character) is not
                        (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)))
                {
                    string trimmed = description.Trim();
                    if (trimmed.Length > 0) name = trimmed;
                }
            }
            catch (DecoderFallbackException) { }
        }
        ApplicationLog.Write("RDP", $"FreeRDP D3D11VA 已解码 · 原生进程 PID {_processId} · 请求 {requested} · 实际 {actual} {name} · PCI {fields["vendor"].Value}:{fields["device"].Value}", session);
    }

    private void WriteAvc444Failure(Match report)
    {
        var fields = report.Groups;
        var liveWake = ReadWake?.Invoke(_processId);
        var wake = liveWake ?? Volatile.Read(ref _lastWake);
        string codec = fields["codec"].Value;
        string stage = fields["stage"].Value;
        string segment = fields["segment"].Value;
        string error = fields["code"].Value;
        if (_avc444Events.Count >= MaxAvc444Events ||
            !_avc444Events.Add((codec, stage + "/" + fields["detail"].Value, segment, error + "/" + fields["decoder"].Value, wake?.Sequence ?? 0)))
        {
            if (_avc444Omitted < int.MaxValue) Volatile.Write(ref _avc444Omitted, _avc444Omitted + 1);
            return;
        }

        string wakeDetail = wake is { } observation
            ? $" · {(liveWake == null ? "最近记录" : "采样时")}唤醒 #{observation.Sequence} 阶段 {observation.Phase}"
            : "";
        string stageName = stage switch
        {
            "stream_alloc" => "建立解析流",
            "header" => "读取分段头",
            "layout" => "校验分段模式",
            "metadata" => "读取区域元数据",
            "boundary" => "校验首段长度",
            "length" => "校验剩余长度",
            "surface" => "提交图形更新",
            _ => "解码像素"
        };
        string decoder = stage == "decoder" ? $" · 解码返回值 {fields["decoder"].Value}" : "";
        ApplicationLog.Write("RDP", $"FreeRDP {FormatGraphicsCodec(codec)} 故障 · 原生进程 PID {_processId}{wakeDetail} · " +
            $"阶段 {stageName}/{stage} · 细节 {fields["detail"].Value} · 分段 {segment} · LC {fields["lc"].Value} · " +
            $"图形命令字节 {fields["length"].Value} · 首段声明 {fields["first"].Value} · " +
            $"码流字节 {fields["stream1"].Value}/{fields["stream2"].Value} · 区域数 {fields["regions1"].Value}/{fields["regions2"].Value} · " +
            $"剩余字节 {fields["remaining"].Value} · 所需字节 {fields["required"].Value} · 错误 {error}{decoder}", session);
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
        int avc444Omitted = Volatile.Read(ref _avc444Omitted);
        string avc444 = avc444Omitted > 0 ? $" · 省略重复或超量的 AVC444 故障 {avc444Omitted} 条" : "";
        string incomplete = Volatile.Read(ref _diagnosticsIncomplete) != 0 ? " · 原生诊断流未确认完整" : "";
        return $"{reason} · 原生进程 PID {_processId} · 退出码 {code}{detail}{omitted}{avc444}{incomplete}";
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
        string component = entry.Groups[2].Value;
        string function = entry.Groups[3].Value;
        if (component == "com.freerdp.core.nego")
        {
            if (function == "nego_process_negotiation_failure")
                return $"{entry.Groups[1].Value} · {component} · {function}{FormatNegotiationFailure(body, terminal: false)}";
            if (function == "nego_connect" && body.StartsWith("Protocol Security Negotiation Failure", StringComparison.Ordinal))
                return $"{entry.Groups[1].Value} · {component} · {function}{FormatNegotiationFailure(body, terminal: true)}";
        }
        if (component == "com.winpr.utils.ssl")
        {
            string? providerFailure = body.TrimEnd() switch
            {
                "OpenSSL LEGACY provider failed to load, no md4/rc4 support available!" => "OpenSSL legacy 提供程序加载失败，MD4 和 RC4 不可用",
                "OpenSSL LEGACY provider failed to load, no md4 support available!" => "OpenSSL legacy 提供程序加载失败，MD4 不可用",
                "OpenSSL DEFAULT provider failed to load" => "OpenSSL default 提供程序加载失败",
                "OpenSSL FIPS provider failed to load" => "OpenSSL FIPS 提供程序加载失败",
                _ => null
            };
            if (providerFailure != null)
                return $"{entry.Groups[1].Value} · {component} · {function} · {providerFailure}";
        }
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
        return $"{entry.Groups[1].Value} · {component} · {function}{detail}";
    }

    private static string FormatNegotiationFailure(ReadOnlySpan<char> body, bool terminal)
    {
        string stage = terminal ? "RDP 安全协商终止" : "RDP 安全协商被拒绝";
        if (body.TrimEnd() is "RDP_NEG_FAILURE::length != 8")
            return $" · {stage} · 拒绝回执长度无效";
        var match = NegotiationFailurePattern().Match(body.TrimEnd().ToString());
        if (!match.Success)
            return $" · {stage} · 未记录拒绝代码";

        // The native server response is a 32-bit code. Translate only its known
        // values and exclude the rest of the raw log line, including the label.
        uint code = uint.Parse(match.Groups["code"].ValueSpan, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        string reason = code switch
        {
            1 => "服务端要求 TLS（SSL_REQUIRED_BY_SERVER）",
            2 => "服务端不支持 TLS（SSL_NOT_ALLOWED_BY_SERVER）",
            3 => "服务端缺少 TLS 证书（SSL_CERT_NOT_ON_SERVER）",
            4 => "安全协议标志不一致（INCONSISTENT_FLAGS）",
            5 => "服务端要求网络级别身份验证（HYBRID_REQUIRED_BY_SERVER）",
            6 => "服务端要求通过 TLS 验证用户（SSL_WITH_USER_AUTH_REQUIRED_BY_SERVER）",
            _ => "未知拒绝原因"
        };
        return $" · {stage} · {reason} · 拒绝代码 0x{code:X8}";
    }

    [GeneratedRegex(@"\ASOULLINK_RDP_GPU_GATE (?:prepare reason=[0-9A-F]{8} codec=[0-9A-F]{4} surface=[0-9]{1,5} lc=[0-9] alloc=[0-9]{1,5}x[0-9]{1,5} mapped=[0-9]{1,5}x[0-9]{1,5} target=[0-9]{1,5}x[0-9]{1,5} gdi=[0-9]{1,5}x[0-9]{1,5} origin=[0-9]{1,10},[0-9]{1,10} output=[01] window=[01] main=[0-9]{1,10}:(?:[0-9]{1,5},){3}[0-9]{1,5} aux=[0-9]{1,10}:(?:[0-9]{1,5},){3}[0-9]{1,5} full=[01] seed=[01] canStart=[01]|segment stage=(?:inactive|frame_dimensions|aux_without_seed|canvas_begin|canvas_failed|seed_failed|ingest_failed|ingest_ok|different_device) surface=[0-9]{1,5} frame=[0-9]{1,5}x[0-9]{1,5} texture=[0-9]{1,5}x[0-9]{1,5} format=[0-9]{1,5} mapped=[0-9]{1,5}x[0-9]{1,5} rects=[0-9]{1,10} auxiliary=[01]|decoded frame=[0-9]{1,5}x[0-9]{1,5} coded=[0-9]{1,5}x[0-9]{1,5} texture=[0-9]{1,5}x[0-9]{1,5} format=[0-9]{1,5} crop=(?:[0-9]{1,5},){3}[0-9]{1,5} rects=[0-9]{1,10})\z", RegexOptions.CultureInvariant)]
    private static partial Regex GpuGatePattern();

    [GeneratedRegex(@"\ASOULLINK_RDP_PRESENTER state=([234]) hr=([0-9A-F]{8})\z", RegexOptions.CultureInvariant)]
    private static partial Regex PresenterPattern();

    [GeneratedRegex(@"^SOULLINK_RDP_GFX caps=(0x[0-9A-F]{8}) flags=(0x[0-9A-F]{8}) accepted=([01])$",
        RegexOptions.CultureInvariant)]
    private static partial Regex GraphicsCapsPattern();

    [GeneratedRegex(@"^SOULLINK_RDP_GFX codec=(0x[0-9A-F]{4}) accepted=([01])$",
        RegexOptions.CultureInvariant)]
    private static partial Regex GraphicsCodecPattern();

    [GeneratedRegex(@"\ASOULLINK_RDP_D3D11_ADAPTER status=(?<status>confirmed|failed) requested=(?<requested>automatic|integrated|discrete) outcome=(?<outcome>automatic|preferred|preferred_missing|preferred_unavailable|default_failed) actual=(?<actual>unknown|integrated|discrete|software) vendor=(?<vendor>[0-9A-F]{8}) device=(?<device>[0-9A-F]{8}) name=(?<name>-|(?:[0-9A-F]{2}){1,383})\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex AdapterPattern();

    [GeneratedRegex(@"\ASOULLINK_RDP_AVC444 codec=(?<codec>0x000[EF]) stage=(?<stage>stream_alloc|header|layout|metadata|boundary|length|surface|decoder) detail=(?<detail>none|header|count|rectangles|quantizers|allocate_rectangles|allocate_quantizers|rectangle) segment=(?<segment>[012]) lc=(?<lc>unknown|[0123]) length=(?<length>[0-9]{1,10}) first=(?<first>[0-9]{1,10}) stream1=(?<stream1>[0-9]{1,10}) stream2=(?<stream2>[0-9]{1,10}) regions1=(?<regions1>[0-9]{1,10}) regions2=(?<regions2>[0-9]{1,10}) remaining=(?<remaining>[0-9]{1,20}) required=(?<required>[0-9]{1,20}) code=(?<code>0x[0-9A-F]{8}) decoder=(?<decoder>-?[0-9]{1,10})\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Avc444FailurePattern();

    [GeneratedRegex(@"^SOULLINK_RDP_GFX_META error=(header|count|rectangles|quantizers|allocate_rectangles|allocate_quantizers|rectangle) regions=([0-9]{1,10}) remaining=([0-9]{1,20}) required=([0-9]{1,20})$",
        RegexOptions.CultureInvariant)]
    private static partial Regex H264MetaPattern();

    [GeneratedRegex(@"^SOULLINK_RDP_EXIT phase=(connect|session) exit=(\d{1,3}) last=(0x[0-9A-Fa-f]{8}) info=(0x[0-9A-Fa-f]{8})$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ExitPattern();

    [GeneratedRegex(@"^\[SL_RDP\]\[(WARN|ERROR|FATAL)\]\[((?:com\.freerdp|com\.winpr)(?:\.[A-Za-z0-9_-]+)*)\]\[([A-Za-z_][A-Za-z0-9_]{0,100})\]\s*",
        RegexOptions.CultureInvariant)]
    private static partial Regex WarningPattern();

    [GeneratedRegex(@"\A(?:Error|Protocol Security Negotiation Failure): (?:SSL_REQUIRED_BY_SERVER|SSL_NOT_ALLOWED_BY_SERVER|SSL_CERT_NOT_ON_SERVER|INCONSISTENT_FLAGS|HYBRID_REQUIRED_BY_SERVER|SSL_WITH_USER_AUTH_REQUIRED_BY_SERVER|UNKNOWN) \[0x(?<code>[0-9a-fA-F]{8})\]\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex NegotiationFailurePattern();

    [GeneratedRegex(@"\b(?:FREERDP_ERROR|ERRCONNECT|ERRINFO)_[A-Z][A-Z0-9_]{1,79}\b", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorIdentifier();
}
