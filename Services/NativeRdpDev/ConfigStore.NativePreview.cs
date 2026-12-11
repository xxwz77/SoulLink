using System.Linq;
using System.Text.Json;
using SoulLink.Models;

namespace SoulLink.Services
{
    public static partial class ConfigStore
    {
        static partial void ReadQaWriteGuard(ref bool blocked) => blocked = App.IsMainUiQa;

        internal sealed class FirstPartyA3PreviewCredentials : IFirstPartyAppA3Credentials
        {
            public BoundDevA3.Selection? ReadBoundSelection() => BoundDevA3.ReadBoundSelection();
            public bool IsStillCurrent(BoundDevA3.Selection same) => BoundDevA3.Current(same);
            public string ConsumeExistingFor(BoundDevA3.Selection same) => BoundDevA3.ConsumeBoundExistingCredential(same);
        }

        internal sealed class FirstPartyA2PreviewCredentials : IFirstPartyAppA2Credentials
        {
            public BoundDevA2.Selection? ReadBoundSelection() => BoundDevA2.ReadBoundSelection();
            public bool IsStillCurrent(BoundDevA2.Selection same) => BoundDevA2.Current(same);
            public string ConsumeExistingFor(BoundDevA2.Selection same) => BoundDevA2.ConsumeBoundExistingCredential(same);
        }

        internal static bool VerifyBackendFormatForQaFixture()
        {
            if (!App.IsMainUiQaFixture) return false;
            var config = new AppConfig { Accounts = new()
            {
                new() { Id = "fixture-w", RdpBackend = RdpClientBackend.Windows },
                new() { Id = "fixture-f", RdpBackend = RdpClientBackend.FreeRdp },
                new() { Id = "fixture-s", RdpBackend = RdpClientBackend.SoulLink }
            } };
            var roundTrip = JsonSerializer.Deserialize<AppConfig>(Serialize(config), Opt);
            var legacy = JsonSerializer.Deserialize<AppConfig>("""{"Accounts":[{},{"RdpBackend":0},{"RdpBackend":"FreeRdp"}]}""", Opt);
            return roundTrip?.Accounts.Select(account => account.RdpBackend).SequenceEqual(new[]
                { RdpClientBackend.Windows, RdpClientBackend.FreeRdp, RdpClientBackend.SoulLink }) == true &&
                legacy?.Accounts.Select(account => account.RdpBackend).SequenceEqual(new[]
                { RdpClientBackend.Windows, RdpClientBackend.Windows, RdpClientBackend.FreeRdp }) == true;
        }

    }
}
