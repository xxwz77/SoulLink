using System;

// App 垫片：store 在后台线程写 App.AppendErrorLog；验证工程里打到控制台。
namespace SoulLink
{
    internal static class App
    {
        internal static void AppendErrorLog(string source, Exception? ex)
            => Console.WriteLine("[app-diag] " + source + ": " + (ex?.Message ?? ""));
    }
}

namespace SoulLink.Services
{
    internal static class AccountStateCenter
    {
        internal sealed record State(int SessionId);
        internal static State? Get(string accountId) => null;
    }

    internal static class BgiNativeTasks
    {
        internal readonly record struct FileRevision(long Length, long CreatedTicks, long WrittenTicks);
        internal sealed record Archive(FileRevision Revision, string RunsJson);
        internal static System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<BgiCharacterEvent>>
            QueryCharacterFilesAsync(string account, System.Collections.Generic.IReadOnlyList<string> files)
            => System.Threading.Tasks.Task.FromResult<System.Collections.Generic.IReadOnlyList<BgiCharacterEvent>>(
                Array.Empty<BgiCharacterEvent>());
    }

    internal static class LogBus
    {
        internal static void Ok(string title, string detail) => Console.WriteLine(title + ": " + detail);
    }
}
