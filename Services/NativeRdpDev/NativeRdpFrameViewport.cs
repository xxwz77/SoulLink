using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SoulLink.Services;

internal interface INativeSessionOwnerView
{
    NativeTabLogoffCommand.Owner? ReadSessionOwner();
}

internal readonly record struct NativeRdpFit(int ScaleMode,bool LockAspect)
{
    internal const int Complete=0,Stretch=1,Original=2,Cover=4;
}

internal sealed class NativeRdpAspectFrame : Decorator
{
    internal double Aspect {get;set;}=1;
    internal int Mode {get;set;}=NativeRdpFit.Stretch;

    protected override Size ArrangeOverride(Size bounds)
    {
        Child?.Arrange(ContentRect(bounds,Aspect,Mode));
        return bounds;
    }

    internal static Rect ContentRect(Size bounds,double aspect,int mode)
    {
        if(mode is not (NativeRdpFit.Complete or NativeRdpFit.Cover))return new(bounds);
        double width=mode==NativeRdpFit.Cover?Math.Max(bounds.Width,bounds.Height*aspect):Math.Min(bounds.Width,bounds.Height*aspect);
        double height=width/aspect;
        return new((bounds.Width-width)/2, mode == NativeRdpFit.Cover ? (bounds.Height-height)/2 : 0, width, height);
    }
}

internal sealed record NativeRdpViewportBinding(Func<NativeRdpFit> Preferences,Action<int,int> ReportRaster)
{
    internal static NativeRdpViewportBinding? FromVisual(DependencyObject visual)
    {
        for(DependencyObject? node=visual;node!=null;node=VisualTreeHelper.GetParent(node))
            if(node is FrameworkElement { Tag:NativeRdpViewportBinding binding })return binding;
        return null;
    }
}

// Local WPF presentation only. Neither these settings nor resize/DPI ever ask for
// a new remote resolution, another frame, a new session, or a socket.
internal sealed class NativeRdpFrameViewport : ScrollViewer, INativeSessionOwnerView
{
    internal System.Func<NativeTabLogoffCommand.Owner?>? ReadNativeLogoff {get;set;}
    NativeTabLogoffCommand.Owner? INativeSessionOwnerView.ReadSessionOwner() => ReadNativeLogoff?.Invoke();
    internal bool IsReadOnlyGfx {get;}
    internal bool IsCpuGfx {get;init;}
    internal uint CodecMask {get;set;}
    internal System.Action? CommitInitialFrame {get;set;}
    internal NativeRemoteMaskFrame RemoteMaskFrame { get; } = new();
    private readonly Image _image;
    private readonly NativeRdpAspectFrame _aspectFrame;
    private NativeRdpFit? _fit;
    private Size _exact = new(double.PositiveInfinity,double.PositiveInfinity);
    private DpiScale _dpi;
    internal NativeRdpFrameViewport(Image image,bool readOnlyGfx=false)
    {
        IsReadOnlyGfx=readOnlyGfx;
        _image=image;
        _aspectFrame=new(){Child=image,ClipToBounds=true};
        HorizontalContentAlignment=HorizontalAlignment.Stretch;
        VerticalContentAlignment=VerticalAlignment.Stretch;
        HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility=ScrollBarVisibility.Disabled;
        if(readOnlyGfx)
        {
            var label=new TextBlock
            {
                Text="GFX 画面 · 只读，键鼠不可接管", Padding=new Thickness(8,4,8,4),
                Background=SystemColors.InfoBrush,Foreground=SystemColors.InfoTextBrush,
                HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top,
                Margin=new Thickness(6),IsHitTestVisible=false,
            };
            var overlay=new Grid();
            overlay.Children.Add(_aspectFrame);
            overlay.Children.Add(label);
            Content=overlay;
        }
        else Content=_aspectFrame;
    }

    internal static Size ExactDevicePixels(int pixelWidth,int pixelHeight,DpiScale dpi) =>
        pixelWidth>0 && pixelHeight>0 && double.IsFinite(dpi.DpiScaleX) && dpi.DpiScaleX>0 &&
        double.IsFinite(dpi.DpiScaleY) && dpi.DpiScaleY>0
            ? new Size(pixelWidth/dpi.DpiScaleX,pixelHeight/dpi.DpiScaleY)
            :new Size(double.PositiveInfinity,double.PositiveInfinity);

    internal bool Apply(NativeRdpFit fit,int pixelWidth,int pixelHeight)
    {
        var dpi=VisualTreeHelper.GetDpi(this);
        var exact=fit.ScaleMode==NativeRdpFit.Original?ExactDevicePixels(pixelWidth,pixelHeight,dpi)
            :new Size(double.PositiveInfinity,double.PositiveInfinity);
        if(_fit==fit && _exact==exact && _dpi.DpiScaleX==dpi.DpiScaleX && _dpi.DpiScaleY==dpi.DpiScaleY)return false;
        _fit=fit;_exact=exact;_dpi=dpi;
        bool original=fit.ScaleMode==NativeRdpFit.Original;
        bool cover=fit.ScaleMode==NativeRdpFit.Cover;
        _aspectFrame.Aspect=(double)pixelWidth/pixelHeight;
        _aspectFrame.Mode=cover ? NativeRdpFit.Cover :
            !original && (fit.LockAspect || fit.ScaleMode is not (1 or 3)) ? NativeRdpFit.Complete : NativeRdpFit.Stretch;
        _aspectFrame.InvalidateArrange();
        HorizontalScrollBarVisibility=original?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility=original?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled;
        HorizontalContentAlignment=original?HorizontalAlignment.Center:HorizontalAlignment.Stretch;
        VerticalContentAlignment=original?VerticalAlignment.Top:VerticalAlignment.Stretch;
        _image.HorizontalAlignment=original?HorizontalAlignment.Center:HorizontalAlignment.Stretch;
        _image.VerticalAlignment=original?VerticalAlignment.Top:VerticalAlignment.Stretch;
        _image.Width=double.IsFinite(exact.Width)?exact.Width:double.NaN;
        _image.Height=double.IsFinite(exact.Height)?exact.Height:double.NaN;
        _image.Stretch=original || cover || !fit.LockAspect && (fit.ScaleMode is 1 or 3) ? Stretch.Fill : Stretch.Uniform;
        // Keep physical pixels aligned only for the 1:1 view. Fit/fill retain the
        // normal sampler and do not pay for an extra rescale or surface.
        UseLayoutRounding=original;
        _image.SnapsToDevicePixels=original;
        RenderOptions.SetBitmapScalingMode(_image,
            original?BitmapScalingMode.NearestNeighbor:BitmapScalingMode.Unspecified);
        return true;
    }

    internal (Stretch Stretch,ScrollBarVisibility Scroll,Size PixelSize,double RasterAspect) Inspect() =>
        (_image.Stretch,HorizontalScrollBarVisibility,_exact,_aspectFrame.Aspect);

    internal bool IsFullyClipped { get; private set; }

    // Inspect the viewport, never the Image: pausing presentation hides the Image
    // itself. An unarranged tile must still be allowed to acquire its first frame.
    internal void RefreshViewportClip()
    {
        IsFullyClipped = IsVisible && IsLoaded && IsArrangeValid && ActualWidth > 0 && ActualHeight > 0 &&
            NativeRdpPictureGeometry.VisibleBounds(this, this, new Rect(RenderSize)).IsEmpty;
    }

    internal Rect VisibleContentBounds(FrameworkElement relativeTo)=>_image.Source==null?Rect.Empty:
        NativeRdpPictureGeometry.VisibleBounds(_image,relativeTo,VisualTreeHelper.GetContentBounds(_image));
}
