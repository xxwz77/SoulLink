using System;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal static class CoopAgentPreflight
{
    // 7.6.0 and older desktops keep their own launch checks. Never treat a failed check
    // on a capable host as permission to fall back.
    private static readonly Func<string, int, Func<bool>, CancellationToken, Task<bool>>? Check =
        typeof(ModuleMessaging).GetMethod("EnsureSessionAgentAsync",
            [typeof(string), typeof(int), typeof(Func<bool>), typeof(CancellationToken)])?
            .CreateDelegate<Func<string, int, Func<bool>, CancellationToken, Task<bool>>>();

    internal static Task<bool> ReadyAsync(string accountId, int session, Func<bool> authorized, CancellationToken ct)
        => Check?.Invoke(accountId, session, authorized, ct) ?? Task.FromResult(!ct.IsCancellationRequested && authorized());
}
