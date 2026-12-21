using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace SoulLink.CoopSeat;

internal sealed partial class GameWindow
{
    // Called only while the worker holds the session's exclusive game-task lock.
    internal static async Task CloseForGuestRestartAsync(string path, Func<bool> exclusive,
        Func<Task> authorize, Action<string> diagnostic, CancellationToken ct)
    {
        using var self = Process.GetCurrentProcess();
        using var user = WindowsIdentity.GetCurrent();
        var sid = user.User ?? throw new WindowBindingFailure();
        int session = self.SessionId;
        int UniqueGame()
        {
            int pid = 0;
            foreach (string name in new[] { "YuanShen", "GenshinImpact" })
            {
                var games = Process.GetProcessesByName(name);
                try
                {
                    foreach (var game in games)
                    {
                        if (game.SessionId != session) continue;
                        if (pid != 0) throw new WindowBindingFailure();
                        pid = game.Id;
                    }
                }
                finally { foreach (var game in games) game.Dispose(); }
            }
            return pid;
        }

        int pid = UniqueGame();
        if (pid <= 0) throw new WindowBindingFailure();
        using var target = Process.GetProcessById(pid);
        // Keep this exact kernel object pinned throughout the authorization round trip.
        using var handle = OpenProcess(0x101000, false, (uint)pid);
        if (handle.IsInvalid) throw new WindowBindingFailure();
        bool Matches()
        {
            if (WaitForSingleObject(handle, 0) != 0x102 || target.SessionId != session ||
                !OpenProcessToken(handle, 8, out var token)) return false;
            using (token)
            using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
                if (owner.User == null || !owner.User.Equals(sid)) return false;
            var image = new StringBuilder(32768);
            uint size = (uint)image.Capacity;
            return QueryFullProcessImageNameW(handle, 0, image, ref size) &&
                string.Equals(image.ToString(), GameExecutable.Validate(path), StringComparison.OrdinalIgnoreCase) &&
                UniqueGame() == pid && exclusive() && !target.HasExited;
        }
        await ConfirmGuestRestartAsync(Matches, async () =>
        {
            await authorize();
            diagnostic("guest-restart");
        }, async token =>
        {
            token.ThrowIfCancellationRequested();
            target.Kill();
            await target.WaitForExitAsync(token);
        }, ct);
    }

    internal static async Task ConfirmGuestRestartAsync(Func<bool> matches, Func<Task> authorize,
        Func<CancellationToken, Task> close, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!matches()) throw new WindowBindingFailure();
        await authorize();
        ct.ThrowIfCancellationRequested();
        if (!matches()) throw new WindowBindingFailure();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await close(deadline.Token);
    }
}
