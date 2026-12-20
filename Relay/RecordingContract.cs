using System;

namespace SoulLink.Relay;

/// <summary>一个已核验的代理连接上的录像状态。停止请求必须同时匹配所有者和本次录制编号。</summary>
public sealed record RecordingSnapshot
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public string Directory { get; init; } = "";
    public Guid RecordingId { get; init; }
    public string Owner { get; init; } = "";
    public string Name { get; init; } = "";
    public string State { get; init; } = "idle";
    public DateTime StartedUtc { get; init; }
    public int BufferedSeconds { get; init; }
    public bool BufferEnabled { get; init; }
    public int KeepSeconds { get; init; }
    public bool Active => State is "recording" or "stopping" or "finalizing";
}
