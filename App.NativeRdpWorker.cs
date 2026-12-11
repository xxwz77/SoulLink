using System;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink;

public partial class App
{
    private const string NativeRdpWorkerSwitch = "--dev-rdp-worker";

    private async Task RunNativeRdpWorkerStartupAsync(string[] arguments)
    {
#if NATIVE_RDP_CONNECTION_WORKER
        int code = 2;
        try
        {
            code = await NativeRdpWorkerProcess.RunChildAsync(arguments, async (context, lifetime) =>
            {
                ApplicationLog.Configure(context.HostDirectory);
                ApplicationLog.ConfigureProcess("rdp-worker");
                try { await NativeRdpWorkerEndpoint.RunAsync(context, lifetime); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception error)
                {
                    ApplicationLog.WriteCritical("rdp-native-startup",
                        $"phase=worker-endpoint failure={error.GetType().Name} hresult=0x{error.HResult:X8}",
                        context.Attempt.ToString("N"));
                    throw;
                }
                finally { ApplicationLog.Flush(); }
            });
        }
        catch (Exception) { }
        Shutdown(code);
#else
        Shutdown(2);
        await Task.CompletedTask;
#endif
    }
}
