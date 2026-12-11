using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    // Normal desktop can bind a future independently isolated app-host only. Shared attempts
    // are deliberately confined to the explicit --native-a3-dev-preview startup window.
    private static bool InstallApprovedA3DevRuntime(IA3AuthorizedRuntime authority,string trustedInstallRoot) =>
        authority.Scope==A3SocketScope.IndependentlyIsolated &&
        InstallSoulLinkNativeDevRoute(authority.ApprovedAccountId,
            new SoulLinkA3ComposedBackend(new PinnedA3CandidateRuntime(authority,trustedInstallRoot)));
}