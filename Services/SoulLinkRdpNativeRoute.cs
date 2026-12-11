using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// This is the in-process DEV-only A3 entrance. Neither public plugin nor automation API can
// select it. The enrolment is an exact account ID, not the account caption or an environment flag.
[Flags]
internal enum SoulLinkNativeCapability
{
    None = 0,
    SavedDevCredential = 1, NoPrompt = 2, BoundA3Peer = 4, WindowsLoginEvidence = 8, WpfFirstFrame = 16, BoundA2Peer = 32,
    Required = SavedDevCredential | NoPrompt | BoundA3Peer | WindowsLoginEvidence | WpfFirstFrame,
    RequiredA2 = SavedDevCredential | NoPrompt | BoundA2Peer | WindowsLoginEvidence | WpfFirstFrame
}
internal enum SoulLinkNativeStage
{
    Unavailable, OutOfScope, Stale, AlreadyAttempted, CredentialUnavailable, CredentialRejected,
    Negotiating, Activated, LoggedOn, Ready, Cancelled
}

internal sealed record SoulLinkNativeTarget(string AccountId, string Profile, string Login, string Host,
    int Port, bool LocalDelivery)
{
    public string? Domain { get; init; }
    public string? CertificateFingerprint { get; init; }

    public override string ToString() => nameof(SoulLinkNativeTarget);
}

internal sealed record SoulLinkNativeHostLease(Guid Attempt, SoulLinkNativeTarget Target, object PresentationHost,
    Func<bool> IsCurrent)
{
    internal A3DevTrace? Trace { get; init; }
    public override string ToString() => nameof(SoulLinkNativeHostLease);
}

internal interface ITrustedSoulLinkNativeSession : IAsyncDisposable
{
    // Disposing only retires this exact transport/presenter. No OS logoff or account changes.
}
internal sealed record SoulLinkNativeOpen(SoulLinkNativeStage Stage,
    ITrustedSoulLinkNativeSession? Session = null, Guid Attempt = default,
    bool WindowsLoginConfirmed = false, bool FirstFramePresented = false);

internal interface ITrustedSoulLinkNativeBackend
{
    // This is a local, credential-free and connection-free check of the registered
    // first-party adapter. It must verify its own ABI / A3 target capabilities, not trust a caption.
    SoulLinkNativeCapability CapabilitiesFor(SoulLinkNativeTarget target);
    Task<SoulLinkNativeOpen> ConnectAsync(SoulLinkNativeHostLease host,
        ExistingRdpCredentialContext credentials, CancellationToken cancellationToken);
}

// The existing production getter lives in the host adapter solely. The native adapter gets a
// once-only continuation in this same process, never an alternate source, dialog or readable DTO.
internal sealed class ExistingRdpCredentialContext(Func<string> existing, Func<bool> current, A3DevTrace? trace = null)
{
    private int _used, _closed, _state;
    internal bool Consumed => Volatile.Read(ref _state) == 1;
    internal bool Missing => Volatile.Read(ref _state) == -1;

    internal async Task<T> ConsumeAsync<T>(Func<ReadOnlyMemory<char>, CancellationToken, Task<T>> consume,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _closed) != 0 || !current() || Interlocked.Exchange(ref _used, 1) != 0)
            throw new OperationCanceledException();
        trace?.Mark(A3DevMarker.SavedCredentialCheckEntered);
        string saved = existing();
        if (string.IsNullOrEmpty(saved) || saved.Contains('\r') || saved.Contains('\n') || saved.Contains('\0'))
        {
            trace?.Mark(A3DevMarker.SavedCredentialUnavailable);
            Volatile.Write(ref _state, -1);
            throw new OperationCanceledException();
        }
        if (Volatile.Read(ref _closed) != 0 || !current()) throw new OperationCanceledException();
        ct.ThrowIfCancellationRequested();
        char[] buffer = saved.ToCharArray();
        saved = "";
        try
        {
            if (Volatile.Read(ref _closed) != 0 || !current()) throw new OperationCanceledException();
            trace?.Mark(A3DevMarker.SavedCredentialAvailable);
            Volatile.Write(ref _state, 1);
            return await consume(buffer, ct);
        }
        finally { Array.Clear(buffer); }
    }

    internal void Close() => Volatile.Write(ref _closed, 1);
    public override string ToString() => nameof(ExistingRdpCredentialContext);
}

internal sealed class SoulLinkRdpNativeRoute
{
    private readonly string approvedAccountId;
    private readonly ITrustedSoulLinkNativeBackend backend;
    private readonly bool _a2Preview;
    private int _attempted;

    internal SoulLinkRdpNativeRoute(string approvedAccountId,ITrustedSoulLinkNativeBackend backend)
        : this(approvedAccountId,backend,false) {}
    private SoulLinkRdpNativeRoute(string approvedAccountId,ITrustedSoulLinkNativeBackend backend,bool a2Preview)
    {
        this.approvedAccountId=approvedAccountId;this.backend=backend;_a2Preview=a2Preview;
    }
    internal static SoulLinkRdpNativeRoute ForFirstPartyA2Preview(string approvedAccountId,ITrustedSoulLinkNativeBackend backend) =>
        new(approvedAccountId,backend,true);
    private bool MatchAccountKind(string? value) =>
        _a2Preview ? string.Equals(value,"A2",StringComparison.OrdinalIgnoreCase) : IsA3Profile(value);
    internal static bool IsA3Profile(string? name) => string.Equals(name, "A3", StringComparison.OrdinalIgnoreCase);
    private static bool Loopback(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

    internal SoulLinkNativeStage Check(SoulLinkNativeTarget selected)
    {
        if (selected.AccountId.Length == 0 || selected.AccountId != approvedAccountId || !selected.LocalDelivery ||
            !MatchAccountKind(selected.Profile) || !MatchAccountKind(selected.Login) || selected.Port is <= 0 or > 65535 ||
            !Loopback(selected.Host))
            return SoulLinkNativeStage.OutOfScope;
        if (Volatile.Read(ref _attempted) != 0) return SoulLinkNativeStage.AlreadyAttempted;
        return HasCapability(selected) ? SoulLinkNativeStage.Ready : SoulLinkNativeStage.Unavailable;
    }

    private bool HasCapability(SoulLinkNativeTarget selected)
    {
        var required=_a2Preview?SoulLinkNativeCapability.RequiredA2:SoulLinkNativeCapability.Required;
        try { return (backend.CapabilitiesFor(selected) & required)==required; }
        catch (Exception) { return false; }
    }

    // Only an explicit current owner gesture is allowed to supply isCurrent, the existing getter, and a
    // host for one attempt. Missing capability never calls the getter or starts a fallback transport.
    internal async Task<SoulLinkNativeOpen> OpenAsync(SoulLinkNativeTarget selected, object presentationHost,
        Func<bool> isCurrent, Func<string> existing, CancellationToken ct, A3DevTrace? trace = null)
    {
        if (ct.IsCancellationRequested) return new(SoulLinkNativeStage.Cancelled);
        if (!SafeCurrent(isCurrent)) return new(SoulLinkNativeStage.Stale);
        var gate = Check(selected);
        if (gate != SoulLinkNativeStage.Ready) return new(gate);
        if (!SafeCurrent(isCurrent)) return new(SoulLinkNativeStage.Stale);
        if (Interlocked.CompareExchange(ref _attempted, 1, 0) != 0) return new(SoulLinkNativeStage.AlreadyAttempted);
        Guid attempt = Guid.NewGuid();
        bool CallerStillAuthorizes() => !ct.IsCancellationRequested && SafeCurrent(isCurrent);
        bool Current() => CallerStillAuthorizes() && HasCapability(selected);
        var approved = new SoulLinkNativeHostLease(attempt, selected, presentationHost, Current) { Trace = trace };
        var credentials = new ExistingRdpCredentialContext(existing, Current, trace);
        SoulLinkNativeOpen? outcome = null;
        try
        {
            if (!Current()) return new(SoulLinkNativeStage.Stale);
            outcome = await backend.ConnectAsync(approved, credentials, ct);
            // An adapter intentionally retiring an incomplete owned transport must not erase its
            // already captured, exact-attempt terminal evidence. The UI scope and cancellation
            // are independent of the native lease, which must still be alive only for Ready.
            if (!CallerStillAuthorizes())
                return new(ct.IsCancellationRequested ? SoulLinkNativeStage.Cancelled : SoulLinkNativeStage.Stale);
            if (credentials.Missing) return new(SoulLinkNativeStage.CredentialUnavailable);
            if (outcome.Attempt != attempt) return new(SoulLinkNativeStage.Unavailable);
            if (outcome.Stage == SoulLinkNativeStage.Ready && !Current())
                return new(ct.IsCancellationRequested ? SoulLinkNativeStage.Cancelled : SoulLinkNativeStage.Stale);
            if (outcome.Stage == SoulLinkNativeStage.Ready && credentials.Consumed && outcome.Session != null &&
                outcome.WindowsLoginConfirmed && outcome.FirstFramePresented)
            {
                var result = outcome;
                outcome = null; // exactly this transport becomes the UI's responsibility
                return result;
            }
            var stage=outcome.Stage switch
            {
                SoulLinkNativeStage.CredentialRejected when credentials.Consumed => SoulLinkNativeStage.CredentialRejected,
                SoulLinkNativeStage.Activated when credentials.Consumed => SoulLinkNativeStage.Activated,
                SoulLinkNativeStage.LoggedOn when outcome.WindowsLoginConfirmed && credentials.Consumed
                    => SoulLinkNativeStage.LoggedOn,
                SoulLinkNativeStage.Ready when outcome.WindowsLoginConfirmed && !outcome.FirstFramePresented &&
                    credentials.Consumed => SoulLinkNativeStage.LoggedOn,
                _ => SoulLinkNativeStage.Unavailable
            };
            // The separate A2 preview represents official named login and paint as two facts.
            // Match the legacy A3 result shape; its existing Ready path above stays untouched.
            return new(stage,Attempt:_a2Preview ? attempt : default,
                WindowsLoginConfirmed:_a2Preview && stage==SoulLinkNativeStage.LoggedOn);
        }
        catch (OperationCanceledException)
        {
            return new(credentials.Missing ? SoulLinkNativeStage.CredentialUnavailable
                : ct.IsCancellationRequested ? SoulLinkNativeStage.Cancelled : SoulLinkNativeStage.Stale);
        }
        catch (Exception) { return new(SoulLinkNativeStage.Unavailable); } // never log or display exception text
        finally
        {
            credentials.Close();
            if (outcome?.Session is { } session)
                await RetireAsync(session);
        }
    }

    internal static async Task RetireAsync(ITrustedSoulLinkNativeSession session)
    {
        try { await session.DisposeAsync(); }
        catch (Exception) { } // never emit adapter diagnostics containing identity or secret material
    }
    private static bool SafeCurrent(Func<bool> check)
    {
        try { return check(); }
        catch (Exception) { return false; }
    }
}


// Fixed marker names only. Never accepts free-form text, identities, endpoints, credentials,
// certificate bytes, display contents, tokens or native exception messages.
internal enum A3DevMarker
{
    OwnerConfirmed, ScopeCurrent, ReservationRejected, NativeBundleRejected, OsBindingNotReady, OsBindingReady,
    SavedCredentialCheckEntered, SavedCredentialUnavailable, SavedCredentialAvailable, SocketRequested,
    SocketTimedOut, SocketDeclined, SocketConnected, NativeStartEntered, NativeInvalidArguments, NativeRejected,
    TlsAcceptedByActivation, RdpActivated, FrameReadEntered, NamedLoginSeen, PlainNoticeOnly, NamedLoginRejected,
    FrameDeadline, FramePacketBudget, FrameUnsupported, FrameReadEnded, FrameProfileRejected, FrameAlreadyConsumed,
    FrameReadInvalid, FrameReadFaulted, CompleteFrameReceived, WpfSubmitted,
    PaintNotVerified, FirstFramePainted, RevokedOrCancelled,
    FrameServerError, FrameFramingFailure, FrameServerDisconnect,
    WindowsLogonDeferred, WindowsLogonFailed, WindowsLogonContinuing, WindowsLogonUserAction,
    FrameProfileNotProven, FrameUnexpectedStaticChannel, FrameActiveShareInvalid,
    FrameSurfaceDimensionsRejected, FrameSurfaceAllocationRejected, FrameUnexpectedWindowing
}

internal readonly record struct A3UnsupportedDiagnostic(uint Path,uint Classification,uint ProtocolKind,uint HeaderFlags,uint Mode);
internal readonly record struct A3BitmapRejectDiagnostic(uint Reason,uint DeclaredRectangleCount,uint Bpp,uint Flags,uint ScanCategory=0);

internal sealed class A3DevTrace
{
    private readonly object _lock=new();
    private readonly System.Collections.Generic.List<A3DevMarker> _markers=[];
    private uint? _nativeWord, _firstReadStop, _loginNotice;
    private A3UnsupportedDiagnostic? _unsupported;
    private A3BitmapRejectDiagnostic? _bitmap;

    internal void Mark(A3DevMarker value)
    {
        lock(_lock)
            if(_markers.Count<48 && !_markers.Contains(value)) _markers.Add(value);
    }
    internal void NativeWord(uint word) {lock(_lock) _nativeWord=word;}
    internal void FirstReadResult(uint stop,uint notice,A3UnsupportedDiagnostic? unsupported,A3BitmapRejectDiagnostic? bitmap)
    {
        lock(_lock){ _firstReadStop=stop; _loginNotice=notice; _unsupported=unsupported; _bitmap=bitmap; }
    }

    internal string Render(SoulLinkNativeStage outcome)
    {
        lock(_lock)
        {
            string[] steps=new string[_markers.Count];
            for(int i=0;i<steps.Length;i++) steps[i]=_markers[i].ToString();
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                schema=4, result=outcome.ToString(), steps, nativeStatusWord=_nativeWord,
                firstReadStop=_firstReadStop, loginNotice=_loginNotice,
                unsupported=_unsupported is {} info ? new{path=info.Path,classification=info.Classification,
                    protocolKind=info.ProtocolKind,headerFlags=info.HeaderFlags,mode=info.Mode} : null,
                bitmap=_bitmap is {} detail ? new{reason=detail.Reason,declaredRectangleCount=detail.DeclaredRectangleCount,
                    bpp=detail.Bpp,flags=detail.Flags,scanCategory=detail.ScanCategory} : null,
                tls=_markers.Contains(A3DevMarker.TlsAcceptedByActivation)?"verified-via-activation":"not-reported-separately-by-native-abi"
            });
        }
    }

    internal string? SaveLocal(SoulLinkNativeStage outcome) => SaveLocal(outcome,"SoulLink-A3-");
    internal string? SaveLocalA2(SoulLinkNativeStage outcome) => SaveLocal(outcome,"SoulLink-A2-");
    private string? SaveLocal(SoulLinkNativeStage outcome,string fixedPrefix)
    {
        try
        {
            string file=fixedPrefix+Guid.NewGuid().ToString("N")+".json";
            string target=System.IO.Path.Combine(System.IO.Path.GetTempPath(),file);
            using var written=new System.IO.FileStream(target,System.IO.FileMode.CreateNew,
                System.IO.FileAccess.Write,System.IO.FileShare.None);
            var utf8=System.Text.Encoding.UTF8.GetBytes(Render(outcome));
            written.Write(utf8);
            return file;
        }
        catch(Exception e) when(e is System.IO.IOException or UnauthorizedAccessException or ArgumentException){return null;}
    }

    internal string Summary()
    {
        lock(_lock)
        {
            if(_markers.Contains(A3DevMarker.FirstFramePainted)) return "已绘制首帧";
            if(_markers.Contains(A3DevMarker.WindowsLogonFailed)) return "服务端报告 Windows 登录失败";
            if(_markers.Contains(A3DevMarker.WindowsLogonUserAction)) return "服务端报告需要交互，本次试验未弹窗或继续";
            if(_markers.Contains(A3DevMarker.WindowsLogonDeferred)) return "服务端暂缓 Windows 登录，本次未确认登录";
            if(_markers.Contains(A3DevMarker.FrameServerError)) return "RDP 服务端报告错误";
            if(_markers.Contains(A3DevMarker.FrameServerDisconnect)) return "RDP 服务端断开连接";
            if(_markers.Contains(A3DevMarker.FrameFramingFailure)) return "RDP 首帧读取遇到协议帧错误";
            if(_markers.Contains(A3DevMarker.FrameUnsupported))
            {
                if(_unsupported is not {} detail) return "首帧读取遇到不支持的 RDP 更新";
                string path=detail.Path is 1 or 2 ? "快速通道" : "慢速通道";
                string when=detail.Path is 1 or 3 ? "激活前已缓存" : "激活后";
                if(_bitmap is {} bitmap)
                {
                    if(bitmap.Reason is >0x100 and <=0x1ff)
                    {
                        string category=bitmap.ScanCategory==0 ? "" : $"，扫描行类别 {bitmap.ScanCategory}";
                        return $"首帧中的 RDP 压缩位图头被拒（{when} / {path}，字段检查 0x{(bitmap.Reason&0xff):X2}{category}）";
                    }
                    return $"首帧中的 RDP 位图被拒（{when} / {path}，位图原因 {bitmap.Reason}）";
                }
                return $"首帧读取遇到不支持的 RDP 更新（{when} / {path}，分类 {detail.Classification}）";
            }
            if(_markers.Contains(A3DevMarker.FrameProfileNotProven)) return "未能证实已协商的图形能力符合本次试验范围";
            if(_markers.Contains(A3DevMarker.FrameUnexpectedStaticChannel)) return "检测到试验不支持的已协商通道";
            if(_markers.Contains(A3DevMarker.FrameActiveShareInvalid)) return "RDP 桌面数据流未通过核验";
            if(_markers.Contains(A3DevMarker.FrameSurfaceDimensionsRejected)) return "桌面尺寸超出试验支持范围";
            if(_markers.Contains(A3DevMarker.FrameSurfaceAllocationRejected)) return "试验未能建立首帧渲染缓冲区";
            if(_markers.Contains(A3DevMarker.FrameUnexpectedWindowing)) return "本次实际协商出不受支持的远程窗口模式";
            if(_markers.Contains(A3DevMarker.FrameProfileRejected)) return "原生端拒绝了本次首帧读取，未提供细分原因";
            if(_markers.Contains(A3DevMarker.WindowsLogonContinuing)) return "服务端报告 Windows 登录处理中，未确认具名登录";
            if(_markers.Contains(A3DevMarker.NamedLoginSeen))
                return _markers.Contains(A3DevMarker.FrameDeadline)?"具名登录已确认，首帧超时":"具名登录已确认，未验证首帧";
            if(_markers.Contains(A3DevMarker.NamedLoginRejected)) return "Windows 具名登录未通过";
            if(_markers.Contains(A3DevMarker.RdpActivated)) return "RDP 已激活，未确认具名 Windows 登录";
            if(_markers.Contains(A3DevMarker.NativeStartEntered)) return "TCP 已接通，原生 TLS/激活未通过（当前 ABI 不区分）";
            if(_markers.Contains(A3DevMarker.SocketTimedOut)) return "普通 TCP 连接超时";
            if(_markers.Contains(A3DevMarker.SocketRequested)) return "普通 TCP 未接通";
            if(_markers.Contains(A3DevMarker.SavedCredentialUnavailable)) return "原 DEV 保存凭据不可用";
            if(_markers.Contains(A3DevMarker.OsBindingNotReady)) return "系统证书绑定未通过预检，未打开 TCP";
            if(_markers.Contains(A3DevMarker.NativeBundleRejected)) return "原生组件的本地验证未通过";
            return "授权、环境或运行时在进入连接前未就绪";
        }
    }
}
