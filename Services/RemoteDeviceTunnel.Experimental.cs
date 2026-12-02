using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class RemoteDeviceTunnel
{
    private static async Task PublishExperimentalStateAsync(ClientWebSocket control, CancellationToken ct)
    {
        var changes = Channel.CreateUnbounded<bool>(new UnboundedChannelOptions { SingleReader = true });
        bool? last = null;
        void Changed()
        {
            lock (changes)
            {
                bool enabled = ExperimentalModule.Enabled;
                if (enabled == last) return;
                last = enabled;
                changes.Writer.TryWrite(enabled);
            }
        }
        DesktopPlugins.Changed += Changed;
        try
        {
            Changed();
            await foreach (bool enabled in changes.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var message = enabled ? "experimental:on"u8.ToArray() : "experimental:off"u8.ToArray();
                await control.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (WebSocketException) { control.Abort(); }
        finally
        {
            DesktopPlugins.Changed -= Changed;
            changes.Writer.TryComplete();
        }
    }
}
