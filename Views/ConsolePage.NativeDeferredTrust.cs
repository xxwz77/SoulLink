using System;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Plugins;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private NativeDeferredEnrollment? _normalDevRdpEnrollment;
    private Guid _nativeTrustOwner;

    private ISoulLinkRdpModule? _nativeRdpModule;
    private bool _canUseNativeRdpHost;
    private bool _supportsConfiguredRdpTargets;

    private void RefreshSoulLinkRdpModule()
    {
        if (App.IsMainUiQaFixture || App.IsNativeStartupQaFixture || _closedForNativeStartup) return;
        _canUseNativeRdpHost = SoulLinkRdpModule.CanUseHost();
        var module = _canUseNativeRdpHost ? SoulLinkRdpModule.Active : null;
        string? package = module?.PackageDirectory;
        if (package == null && _canUseNativeRdpHost && BoundDevA3.IsInstalledAcceptanceHost)
        {
            string legacy = Path.Combine(AppIdentity.ExeDir, A3PinnedNativeBundle.DeferredPackageDirectory);
            if (Directory.Exists(legacy)) package = legacy;
        }
        if (ReferenceEquals(module, _nativeRdpModule) && package == _normalDevRdpEnrollment?.PackageRoot) return;
        bool showingNative = HasNativeTab(_viewing);
        CloseAllNativeTabs();
        if (showingNative)
        {
            _viewing = null;
            ViewPage.Visibility = System.Windows.Visibility.Collapsed;
            ViewOps.Visibility = System.Windows.Visibility.Collapsed;
            ConfigPage.Visibility = System.Windows.Visibility.Visible;
            RenderTabs();
        }
        _nativeRdpModule = module;
        _supportsConfiguredRdpTargets = false;
        _normalDevRdpEnrollment = null;
        _verifiedNativePresentation = null;
        _nativeTrustOwner = Guid.Empty;
        NotifyNativeStartupViewportChanged();
        if (package == null) return;
        try
        {
            using var user=WindowsIdentity.GetCurrent();
            if(user.User?.Value is not {} sid)return;
            Guid owner=NativeEnrollmentStore.OwnerBinding(sid,ConfigStore.ConfigPath);
            _nativeTrustOwner=owner;
            var store=new NativeEnrollmentStore(ConfigStore.ConfigDir);
            _supportsConfiguredRdpTargets = module != null && SoulLinkRdpModule.SupportsConfiguredTargets(package);
            _normalDevRdpEnrollment=new(package,store,exact=>ReadNativeEnrollmentSelection(exact,owner));
            _verifiedNativePresentation = new ReviewedNativeTabPresentation(_normalDevRdpEnrollment,ReadNativeGraphicsPreference);
            ResumeNativeStartupWithAvailablePresentation();
        }
        catch(Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ApplicationLog.Write("rdp-native-startup", $"stage=module-enrollment error={error.GetType().Name}");
        }
    }

    private string NativeRdpUnavailableReason() => !_canUseNativeRdpHost
        ? "请在本机以管理员身份运行标准 64 位 SoulLink 桌面程序。"
        : "请在「模块仓库 → SoulLink 拓展」安装并启用 SoulLink RDP。";

    private (string? Device,RdpGraphicsCodecMode Codec) ReadNativeGraphicsPreference(SoulLinkNativeTarget target)=>Ui(()=>
    {
        var matches=_rows.Where(row=>row.Account.Id==target.AccountId &&
            ManualDevTarget(row.Account) is {} raw && ExactNativeTabTarget(raw)?.Target==target).Take(2).ToArray();
        if(matches is not [var row])return default;
        return (row.Account.RdpNativeGraphicsAdapter,row.Account.RdpNativeGraphicsCodec);
    });

    private NativeEnrollmentSelection? ReadNativeEnrollmentSelection(SoulLinkNativeTarget exact,Guid owner)
    {
        NativeEnrollmentSelection? OnUi()
        {
            if(Dispatcher.HasShutdownStarted || !ModuleCurrent() || ManualAgentMode.Enabled || ExactNativeTabTarget(exact) is not {} selection ||
                selection.Target!=exact)return null;
            var matches=_rows.Where(r=>r.Account.Id==exact.AccountId).Take(2).ToArray();
            if(matches.Length!=1)return null;
            // Distinct profile IDs can still refer to the same Windows SAM login.
            // Do not authorize two rows competing for the same native role.
            if(_rows.Where(r=>r.Account.RdpBackend==RdpClientBackend.SoulLink &&
                    ManualDevTarget(r.Account) is {} entry && ExactNativeTabTarget(entry) is {} other &&
                    SameWindowsLogin(other.Target,exact))
                .Take(2).Count()!=1)return null;
            var row=matches[0];var account=row.Account;
            if(!SameRow() || ConfiguredRaster(account) is not {} requested)return null;
            string protectedMarker=account.PasswordCipher;
            Guid credential=NativeEnrollmentStore.CredentialRevision(account.Id,protectedMarker);
            if(credential==Guid.Empty)return null;
            return new NativeEnrollmentSelection(exact,owner,credential,requested,OwnedCredential)
            {
                DisplayName = account.DisplayName
            };

            bool SameRow()=>_rows.Contains(row) && ReferenceEquals(row.Account,account) &&
                AccountScope.Accounts().Any(a=>ReferenceEquals(a,account)) &&
                account.RdpBackend==RdpClientBackend.SoulLink && row.Console is not ({IsConnected:true} or {IsRdpConnecting:true}) &&
                ManualDevTarget(account) is {} saved && ExactNativeTabTarget(saved)?.Target==exact;
            bool ModuleCurrent()=>_nativeRdpModule != null
                ? ReferenceEquals(_nativeRdpModule, SoulLinkRdpModule.Active)
                : BoundDevA3.IsInstalledAcceptanceHost;
            bool CurrentMarker()=>ModuleCurrent() && !ManualAgentMode.Enabled && SameRow() && account.PasswordCipher==protectedMarker &&
                ConfiguredRaster(account)==requested;
            string OwnedCredential()=>Ui(CurrentMarker)?ConfigStore.GetPassword(account):"";
        }
        return Ui(OnUi);
    }

    private static bool SameWindowsLogin(SoulLinkNativeTarget left, SoulLinkNativeTarget right) =>
        left.LocalDelivery == right.LocalDelivery &&
        string.Equals(left.Login, right.Login, StringComparison.OrdinalIgnoreCase) &&
        (left.LocalDelivery || (left.Port == right.Port &&
            string.Equals(left.Host, right.Host, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(left.Domain, right.Domain, StringComparison.OrdinalIgnoreCase)));

    private T Ui<T>(Func<T> check)=>Dispatcher.CheckAccess()?check():
        Dispatcher.Invoke(check,DispatcherPriority.Send,CancellationToken.None,TimeSpan.FromMilliseconds(650));

    internal bool HasSavedNativeStartupTrust(Account account)
    {
        if(account.RdpBackend!=RdpClientBackend.SoulLink ||
            ManualDevTarget(account) is not {} raw || ExactNativeTabTarget(raw) is not {} allowed)return false;
        return ReadSavedStartupApproval(allowed.Target)!=null;
    }

    internal Task RestoreNativeStartupTrustAsync(Account account) =>
        account.RdpBackend==RdpClientBackend.SoulLink && ManualDevTarget(account) is {} raw &&
        ExactNativeTabTarget(raw) is {} allowed ? RestoreExistingStartupApprovalAsync(allowed.Target) : Task.CompletedTask;

    internal bool NativeStartupNeedsOptIn(Account account)=>
        !ManualAgentMode.Enabled && account.RdpBackend==RdpClientBackend.SoulLink &&
        ManualDevTarget(account) is {} raw && ExactNativeTabTarget(raw) is {} allowed &&
        _normalDevRdpEnrollment?.NeedsExplicitStartupOptIn(allowed.Target)==true;

    internal async Task<NativeAuthorizationResult> SetNativeStartupIntentFromUserAsync(Account account,bool selected)
    {
        var auth=_normalDevRdpEnrollment;
        if(auth==null || _nativeTrustOwner==Guid.Empty || account.RdpBackend!=RdpClientBackend.SoulLink)
            return NativeAuthorizationResult.Unavailable;
        if(!selected)return await auth.DisarmAsync(account.Id,_nativeTrustOwner)?
            NativeAuthorizationResult.Ready:NativeAuthorizationResult.Unavailable;
        if(ManualDevTarget(account) is not {} raw || ExactNativeTabTarget(raw) is not {} allowed)
            return NativeAuthorizationResult.Unavailable;
        return await auth.ArmFromNativeCheckboxAsync(allowed.Target,()=>Ui(()=>
            !_closedForNativeStartup && !ManualAgentMode.Enabled && OpensAutomatically(account.Id) &&
            AccountScope.Accounts().Any(a=>ReferenceEquals(a,account)) &&
            account.RdpBackend==RdpClientBackend.SoulLink &&
            ManualDevTarget(account) is {} current && ExactNativeTabTarget(current)?.Target==allowed.Target));
    }

    private Task<bool> StopNativeBackgroundAsync(string id) =>
        _normalDevRdpEnrollment?.DisarmAsync(id,_nativeTrustOwner,stopManual:true)??Task.FromResult(false);

    private readonly NativeStartupOnce _nativeStartup=new();
    private bool _closedForNativeStartup;

}
