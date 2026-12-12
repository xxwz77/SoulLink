using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class MainWindow
{
    private async Task VerifyFrozenNativeCanvasForFixtureAsync()
    {
        if(!App.IsMainUiQaFixture || _qaConsole==null)throw new InvalidOperationException();
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(24));
        var ct=limit.Token;
        var a2=App.Config.Accounts.Single(a=>a.Id=="fixture-a2");
        var a3=App.Config.Accounts.Single(a=>a.Id=="fixture-a3");
        var root=(DockPanel)Content;
        var provider=new RenderOnlyFixtureProvider(realCanvas:true);
        var c=new ConsolePage(null,true,provider);
        root.Children.Remove(_qaConsole);root.Children.Add(c);_qaConsole=c;

        async Task<RenderOnlyFixtureProvider.MockAttempt> Open(SoulLink.Models.Account a,string name)
        {
            c.SelectQaAccount(a);
            c.ClickQaOpenForFixture();
            await UntilAsync(()=>provider.Attempts.ContainsKey(name),ct);
            var attempt=provider.Attempts[name];
            attempt.Accept(true);
            await UntilAsync(()=>c.ReadVerifiedNativeTabStatus(a.Id)?.State==NativeTabState.Connected &&
                NativeFixtureImage(attempt.Viewport)?.Source is BitmapSource,ct);
            return attempt;
        }

        var a2view=await Open(a2,"A2");
        var a3view=await Open(a3,"A3");
        var a2stream=a2view.FreezeNative??throw new InvalidOperationException();
        var a3stream=a3view.FreezeNative??throw new InvalidOperationException();
        var a2image=NativeFixtureImage(a2view.Viewport)??throw new InvalidOperationException("Missing A2 image.");
        var a3image=NativeFixtureImage(a3view.Viewport)??throw new InvalidOperationException("Missing A3 image.");
        static byte Color(Image image)
        {
            var source=(BitmapSource?)image.Source??throw new InvalidOperationException("No displayed bitmap.");
            var pixel=new byte[4];
            source.CopyPixels(new Int32Rect(0,0,1,1),pixel,4,0);
            return pixel[0];
        }

        c.FocusQaNativeTabForFixture("A2");
        await UntilAsync(()=>c.ReadFreezeFixture().PaintedFrames==1,ct);
        var original=a2image.Source;
        if(Color(a2image)!=11 || Color(a3image)!=21 || ReferenceEquals(original,a3image.Source))
            throw new InvalidOperationException("Isolated test accounts did not get distinct source rasters.");
        var held=a2stream.HoldNextVisible();
        await held.Started.Task.WaitAsync(ct);
        c.ClickNativeModeForFixture(DevGraphicsMode.Hidden);
        c.AssertFreezeLabelForFixture(NativeTabFreezeState.Settling,"正在暂停");
        if(a2image.IsHitTestVisible)throw new InvalidOperationException("Freeze boundary left input available.");
        held.Release.TrySetResult();
        await UntilAsync(()=>c.ReadFreezeFixture().Freeze==NativeTabFreezeState.Retained,ct);
        c.AssertFreezeLabelForFixture(NativeTabFreezeState.Retained,"本地已冻结");
        long paints=c.ReadFreezeFixture().PaintedFrames;
        int hidden=a2stream.HiddenPolls;
        a2stream.PublishNewSurface(2,12);
        await UntilAsync(()=>a2stream.HiddenPolls>=hidden+4,ct);
        if(Color(a2image)!=11 || !ReferenceEquals(a2image.Source,original) ||
            c.ReadFreezeFixture().PaintedFrames!=paints || a2stream.PublishedFrames!=1)
            throw new InvalidOperationException("Frozen local viewport copied or changed its front without wake.");
        Hide();Show();
        await UntilAsync(()=>a2image.IsVisible,ct);
        if(!ReferenceEquals(a2image.Source,original) || c.ReadFreezeFixture().PaintedFrames!=paints)
            throw new InvalidOperationException("Minimize/show rebuilt the frozen frame.");
        c.ClickNativeModeForFixture(DevGraphicsMode.Normal);
        await UntilAsync(()=>c.ReadFreezeFixture().PaintedFrames==paints+1,ct);
        if(Color(a2image)!=12 || provider.BindCount!=2)
            throw new InvalidOperationException("Normal did not reuse the same owned stream's latest static surface.");
        Console.WriteLine("PASS actual WPF native viewport retains exact last front, consumes background traffic without paint/copy, same-owner static wake.");

        // One old, already-issued local copy may finish while the transition is
        // labeled Settling; none may publish after it is truly Frozen.
        held=a2stream.HoldNextVisible();
        await held.Started.Task.WaitAsync(ct);
        a2stream.PublishNewSurface(3,13);
        c.ClickNativeModeForFixture(DevGraphicsMode.Hidden);
        c.AssertFreezeLabelForFixture(NativeTabFreezeState.Settling,"正在暂停");
        held.Release.TrySetResult();
        await UntilAsync(()=>c.ReadFreezeFixture().Freeze==NativeTabFreezeState.Retained,ct);
        if(Color(a2image)!=13 || c.ReadFreezeFixture().PaintedFrames!=paints+2)
            throw new InvalidOperationException("Exactly one prior issued copy was not settled before freezing.");
        c.ClickNativeModeForFixture(DevGraphicsMode.Normal);
        held=a2stream.HoldNextVisible();
        await held.Started.Task.WaitAsync(ct);
        c.ClickNativeModeForFixture(DevGraphicsMode.Hidden);
        c.ClickNativeModeForFixture(DevGraphicsMode.Normal);
        held.Release.TrySetResult();
        c.AssertFreezeLabelForFixture(NativeTabFreezeState.None,"正常");

        held=a2stream.HoldNextVisible();
        await held.Started.Task.WaitAsync(ct);
        c.ClickNativeModeForFixture(DevGraphicsMode.Hidden);
        c.AssertFreezeLabelForFixture(NativeTabFreezeState.Settling,"正在暂停");
        var ally=a3image.Source;
        c.FocusQaNativeTabForFixture("A3");
        c.AssertFreezeLabelForFixture(NativeTabFreezeState.None,"正常");
        int hiddenAfterSwitch = a2stream.HiddenPolls;
        a2stream.PublishNewSurface(4,14);
        held.Release.TrySetResult();
        await UntilAsync(() => a2stream.HiddenPolls > hiddenAfterSwitch, ct);
        if(!ReferenceEquals(a3image.Source,ally) || Color(a3image)!=21)
            throw new InvalidOperationException("Switched account inherited another canvas.");
        c.FocusQaNativeTabForFixture("A2");
        await UntilAsync(() => c.ReadFreezeFixture().Freeze == NativeTabFreezeState.Retained, ct);
        c.AssertFreezeLabelForFixture(NativeTabFreezeState.Retained, "本地已冻结");
        long retainedPaints = c.ReadFreezeFixture().PaintedFrames;
        byte retainedPixel = Color(a2image);
        // The last in-flight copy may complete during the visibility transition.
        if (!((retainedPaints == paints + 2 && retainedPixel == 13) || (retainedPaints == paints + 3 && retainedPixel == 14)))
            throw new InvalidOperationException($"Tab switch lost the retained surface: paints {retainedPaints}, pixel {retainedPixel}.");
        c.ClickNativeModeForFixture(DevGraphicsMode.Normal);
        a2stream.PublishNewSurface(5,15);
        await UntilAsync(()=>c.ReadFreezeFixture().PaintedFrames==retainedPaints+1,ct);
        c.AssertFreezeLabelForFixture(NativeTabFreezeState.None,"正常");
        if (Color(a2image) != 15 || provider.BindCount != 2)
            throw new InvalidOperationException("Returning to Normal did not restore the newest frame of the same connected tab.");
        Console.WriteLine("PASS Normal cancels pending freeze; switching tabs preserves the exact tab's retained frame without painting the other account.");

        held=a2stream.HoldNextVisible();
        await held.Started.Task.WaitAsync(ct);
        c.ClickNativeModeForFixture(DevGraphicsMode.Hidden);
        await UntilAsync(()=>c.ReadFreezeFixture().Freeze==NativeTabFreezeState.TimedOut,ct);
        c.AssertFreezeLabelForFixture(NativeTabFreezeState.TimedOut,"暂停未完成");
        held.Release.TrySetResult();
        c.ClickNativeModeForFixture(DevGraphicsMode.Hidden);
        await UntilAsync(()=>c.ReadFreezeFixture().Freeze==NativeTabFreezeState.Retained,ct);
        a2stream.End();
        await UntilAsync(()=>a2image.Source==null && !c.NativeModeToolbarVisibleForFixture(),ct);
        if(Color(a3image)!=21 || a3stream.Disposed)
            throw new InvalidOperationException("Disconnect cleared another account or kept a stale freeze badge.");
        await c.CloseQaViewAsync();

        var emptyProvider=new RenderOnlyFixtureProvider(mockPainted:false);
        var empty=new ConsolePage(null,true,emptyProvider);
        root.Children.Remove(c);root.Children.Add(empty);_qaConsole=empty;
        empty.SelectQaAccount(a2);empty.ClickQaOpenForFixture();
        await UntilAsync(()=>emptyProvider.Attempts.ContainsKey("A2"),ct);
        emptyProvider.Attempts["A2"].Accept(true);
        await UntilAsync(()=>empty.ReadVerifiedNativeTabStatus(a2.Id)?.State==NativeTabState.Connected &&
            empty.NativeModeToolbarVisibleForFixture(),ct);
        empty.ClickNativeModeForFixture(DevGraphicsMode.Hidden);
        empty.AssertFreezeLabelForFixture(NativeTabFreezeState.WaitingForFirst,"等待首帧");
        await UntilAsync(()=>empty.RenderOnlyStatusForFixture().Contains("等待首帧",StringComparison.Ordinal),ct);
        await empty.CloseQaViewAsync();
        Console.WriteLine("PASS bounded settling, empty freeze waits for first render, terminal clears pixels and status; no false connected or pause state.");
    }

    private sealed class FrozenFixtureNative(EnduranceAttempt attempt,int width,int height) : IDevEnduranceSession
    {
        private sealed record Surface(long Sequence,byte Mark);
        private Surface _latest=new(1,attempt.Slot==EnduranceSlot.A2?(byte)11:(byte)21);
        private Hold? _holdNext;
        private int _end,_hiddenPolls,_disposed,_publishedFrames=1;
        private long _published=1;
        public EnduranceAttempt Attempt=>attempt;
        internal int HiddenPolls=>Volatile.Read(ref _hiddenPolls);
        internal int PublishedFrames=>Volatile.Read(ref _publishedFrames);
        internal bool Disposed=>Volatile.Read(ref _disposed)!=0;
        internal sealed class Hold
        {
            internal TaskCompletionSource Started {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource Release {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal Hold HoldNextVisible()
        {
            var hold=new Hold();
            if(Interlocked.CompareExchange(ref _holdNext,hold,null)!=null)throw new InvalidOperationException("Another fixture hold was armed.");
            return hold;
        }
        internal void PublishNewSurface(long revision,byte pixel)=>Volatile.Write(ref _latest,new(revision,pixel));
        internal void End()=>Interlocked.Exchange(ref _end,1);
        internal EnduranceFrame InitialFrame()=>Create(_latest);
        private EnduranceFrame Create(Surface frame)
        {
            var bits=new byte[checked(width*height*4)];
            bits[0]=frame.Mark;bits[3]=255;
            return new(attempt,frame.Sequence,width,height,bits);
        }
        public ValueTask<EndurancePoll> ReadNextAsync(CancellationToken ct)=>ReadNextAsync(new(true,0),ct);
        public async ValueTask<EndurancePoll> ReadNextAsync(EndurancePresentation plan,CancellationToken ct)
        {
            if(Volatile.Read(ref _end)!=0)return new(attempt,EndurancePollKind.Ended,Stop:7);
            if(plan.Visible)
            {
                if(Interlocked.Exchange(ref _holdNext,null) is {} hold)
                {hold.Started.TrySetResult();await hold.Release.Task.WaitAsync(ct);}
                var newest=Volatile.Read(ref _latest);
                // Same bounded one-current-frame contract as native: no paging
                // through history and never republishes a previous sequence.
                if(newest.Sequence>Math.Max(_published,plan.LastPainted))
                {
                    _published=newest.Sequence;
                    Interlocked.Increment(ref _publishedFrames);
                    return new(attempt,EndurancePollKind.NewFrame,Create(newest),true,1);
                }
            }
            else Interlocked.Increment(ref _hiddenPolls);
            await Task.Delay(20,ct);
            return new(attempt,EndurancePollKind.Waiting,null,true,0);
        }
        public ValueTask DisposeAsync(){Interlocked.Exchange(ref _disposed,1);return ValueTask.CompletedTask;}
    }
}

public partial class ConsolePage
{
    internal NativeTabPresentationStatus ReadFreezeFixture()
    {
        if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
        return CurrentNativePresentationView()?.ReadPresentation()??default;
    }

    internal void AssertFreezeLabelForFixture(NativeTabFreezeState expected,string caption)
    {
        if(!App.IsMainUiQaFixture)throw new InvalidOperationException();
        RefreshNativePresentationToolbar();
        var state=CurrentNativePresentationView()?.ReadPresentation();
        if(state==null || state.Value.Freeze!=expected ||
            !NativeViewModeLabel.Text.Contains(caption,StringComparison.Ordinal) || state.Value.RemotePauseSupported)
            throw new InvalidOperationException($"Incorrect source-bound freeze state or toolbar label. Expected {expected} / {caption}; " +
                $"found {state?.Freeze} / {NativeViewModeLabel.Text}, remote pause {state?.RemotePauseSupported}.");
        if(expected is not NativeTabFreezeState.None &&
            !NativeViewModeLabel.Text.Contains("连接保持",StringComparison.Ordinal))
            throw new InvalidOperationException("Freeze label lost the verified connection meaning.");
    }
}
