using System.Net.Http;
using SoulLink.Services;

namespace SoulLink.Plugins;

// Shared by the delivery modules. Only pass fixed module/operation/result codes.
// Never accept a destination, configuration, message, response body or exception text.
internal sealed class DeliveryLog(string module)
{
    private readonly Dictionary<(string Operation, string Result), (long At, int Repeated)> recent = [];

    internal void Write(string operation, string result, Exception? error = null,
        int? session = null, int? sent = null, int? failed = null, Action<string>? warning = null)
    {
        int repeated = 0;
        if (operation is "subscription" or "queue" or "flow" or "receiver")
        {
            // Subscription bursts and unavailable channels must not fill the application log.
            lock (recent)
            {
                var key = (operation, result);
                long now = Environment.TickCount64;
                if (recent.TryGetValue(key, out var prior))
                {
                    if (now - prior.At < 30_000)
                    {
                        recent[key] = (prior.At, prior.Repeated + 1);
                        return;
                    }
                    repeated = prior.Repeated;
                }
                recent[key] = (now, 0);
            }
        }
        string detail = $"module={module} operation={operation} result={result}" +
            (sent.HasValue ? $" sent={sent} failed={failed ?? 0}" : "") +
            (error == null ? "" : $" error={error.GetType().Name}") +
            (error is HttpRequestException { StatusCode: { } code } ? $" http={(int)code}" : "") +
            (repeated > 0 ? $" suppressed={repeated}" : "");
        // LogBus already forwards UI warnings to ApplicationLog.
        if (warning != null) warning(detail);
        else ApplicationLog.Write("app", detail, session is > 0 ? $"session-{session}" : null);
    }

    internal async Task<T> RunAsync<T>(string operation, Func<Task<T>> run,
        Func<T, bool>? succeeded = null, int? session = null)
    {
        Write(operation, "started", session: session);
        try
        {
            T result = await run().ConfigureAwait(false);
            Write(operation, succeeded?.Invoke(result) == false ? "failed" : "completed", session: session);
            return result;
        }
        catch (Exception error)
        {
            Write(operation, error is OperationCanceledException ? "cancelled" : "failed", error, session);
            throw;
        }
    }
}
