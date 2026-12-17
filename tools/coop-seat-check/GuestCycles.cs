using System.IO;
using System.Reflection;

namespace SoulLink.Plugins.GameAutomation;

// Use the same account and seat across two different rides. Only the host-facing
// receipt interfaces are fakes. The module runs its own observation/requeue code.
public sealed partial class GameAutomation
{
    public class ReceiptProxy : DispatchProxy
    {
        internal Func<MethodInfo, object?[], object?> Handle = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handle(method!, args!);
    }

    private static async Task VerifyGuestCycles(object settings)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = settings.GetType().Assembly.GetType("SoulLink.Plugins.CoopDogfood.CoopRideRules", true)!;
        var rules = Activator.CreateInstance(type, flags, null, [null, settings, null], null)!;
        var guests = type.GetField("guests", flags)!.GetValue(rules)!;
        var guestType = guests.GetType().GenericTypeArguments[1];
        var seat = Guid.NewGuid();
        foreach (int index in new[] { 4, 2 })
        {
            var ride = Guid.NewGuid();
            var run = Activator.CreateInstance(guestType, true)!;
            void Set(string name, object value) => guestType.GetField(name, flags)!.SetValue(run, value);
            Set("Watch", true);
            Set("State", "ready");
            var pending = (System.Collections.Concurrent.ConcurrentQueue<string>)guestType.GetField("Pending", flags)!.GetValue(run)!;
            Check((bool)guests.GetType().GetMethod("TryAdd")!.Invoke(guests, [(ride, seat), run])!);
            List<string> events = [];
            var state = "Waiting";
            bool current = true;
            async Task Invoke(string name)
            {
                var method = type.GetMethod(name, flags)!;
                var proxy = (ReceiptProxy)DispatchProxy.Create(method.GetParameters()[0].ParameterType, typeof(ReceiptProxy));
                proxy.Handle = (call, args) =>
                {
                    switch (call.Name)
                    {
                        case "get_SeatId": return seat;
                        case "get_RideId": return ride;
                        case "get_IsCurrent": return current;
                        case "get_HostInterrupted": case "get_IsMain": case "get_IsHost": return false;
                        case "get_LocalNow": return new DateTime(2026, 12, 17, 21, 0, 0);
                        case "get_Settings": return Activator.CreateInstance(call.ReturnType, flags, null,
                            [true, new TimeOnly(18, 0), true, new TimeOnly(23, 0), 0, false, false, false], null);
                        case "ReportAsync":
                            if (args[0] is "guest-not-found" or "guest-entry-denied" or "guest-entered") Check(args[1] == null);
                            else Check((int)args[1]! == index);
                            events.Add((string)args[0]!);
                            return Task.FromResult(false);
                        case "ReconcileAsync":
                            var status = call.ReturnType.GenericTypeArguments[0];
                            return typeof(Task).GetMethod("FromResult")!.MakeGenericMethod(status)
                                .Invoke(null, [Enum.Parse(status, state)]);
                        case "JoinAsync":
                            Check(((Func<bool>)args[0]!)());
                            events.Add("join");
                            return Task.FromResult(index == 2);
                        case "RememberRequeue": events.Add("remember"); return null;
                        case "Close": events.Add("close"); current = false; return null;
                        default: throw new InvalidDataException(call.Name);
                    }
                };
                await ((Task)method.Invoke(rules, [proxy, CancellationToken.None])!).WaitAsync(TimeSpan.FromSeconds(3));
            }
            pending.Enqueue("guest-not-found");
            pending.Enqueue("guest-entry-denied");
            await Invoke("ObserveSeatAsync");
            await Invoke("ObserveSeatAsync");
            Check(events.SequenceEqual(new[] { "guest-not-found", "guest-entry-denied" }));
            events.Clear();
            pending.Enqueue("guest-entered");
            Set("State", $"positioned:{index}");
            await Invoke("ObserveSeatAsync");
            Set("Sample", 1);
            await Invoke("ObserveSeatAsync");
            await Invoke("ObserveSeatAsync");
            Set("State", $"left:{index}");
            await Invoke("ObserveSeatAsync");
            Check(events.SequenceEqual(new[] { "guest-entered", "guest-watch-0", "guest-holding", "guest-watch-1",
                "guest-holding", "guest-holding", "guest-returned" }));
            events.Clear();
            ((TaskCompletionSource)guestType.GetField("End", flags)!.GetValue(run)!).TrySetResult();
            await Invoke("CompleteReleasedSeatAsync");
            Check(events.Count == 0 && (bool)guests.GetType().GetProperty("IsEmpty")!.GetValue(guests)!);
            state = "Ready";
            await Invoke("CompleteReleasedSeatAsync");
            if (index == 4)
            {
                Check(events.SequenceEqual(new[] { "join" }) && current);
                state = "Joined";
                await Invoke("CompleteReleasedSeatAsync");
            }
            Check(!current && events.SequenceEqual(new[] { "join", "remember", "close" }));
        }
        Console.WriteLine("Two guest cycles passed, including pending release, delayed join confirmation and seat reuse.");
    }
}
