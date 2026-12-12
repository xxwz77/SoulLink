using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SoulLink.Services;

internal static class NativeRdpPictureGeometry
{
    internal static Rect VisibleBounds(FrameworkElement picture,FrameworkElement relativeTo,Rect content)
    {
        if(content.IsEmpty || content.Width<=0 || content.Height<=0 || !picture.IsVisible ||
            PresentationSource.FromVisual(picture) is not {} top || PresentationSource.FromVisual(relativeTo)!=top)
            return Rect.Empty;
        try
        {
            Rect bounds=picture.TransformToVisual(relativeTo).TransformBounds(content);
            for(DependencyObject? visual=picture;visual is Visual item;visual=VisualTreeHelper.GetParent(item))
            {
                if(item is FrameworkElement frame && (frame is ScrollContentPresenter || frame.ClipToBounds))
                    bounds.Intersect(item.TransformToVisual(relativeTo).TransformBounds(new Rect(frame.RenderSize)));
                if(VisualTreeHelper.GetClip(item) is {} clip && !bounds.IsEmpty)
                    bounds.Intersect(item.TransformToVisual(relativeTo).TransformBounds(clip.Bounds));
                if(bounds.IsEmpty || bounds.Width<=0 || bounds.Height<=0)return Rect.Empty;
            }
            return bounds;
        }
        catch(InvalidOperationException)
        {
            // Layout may be disconnected from its previous window while replacing a tab.
            return Rect.Empty;
        }
    }

    internal static Rect ProtectionOutline(Rect content,Size available,double thickness)
    {
        if(content.IsEmpty || thickness<=0)return Rect.Empty;
        var outline=content;
        outline.Inflate(thickness,thickness);
        outline.Intersect(new Rect(available));
        return outline;
    }

    internal static Int32Rect VisibleScreenPixels(FrameworkElement picture) =>
        ScreenPixels(picture, VisibleBounds(picture, picture, new Rect(picture.RenderSize)));

    internal static Int32Rect ScreenPixels(FrameworkElement picture, Rect visible)
    {
        if (visible.IsEmpty || visible.Width <= 0 || visible.Height <= 0) return Int32Rect.Empty;
        try
        {
            var topLeft = picture.PointToScreen(visible.TopLeft);
            var bottomRight = picture.PointToScreen(visible.BottomRight);
            int left = (int)Math.Ceiling(topLeft.X), top = (int)Math.Ceiling(topLeft.Y);
            int right = (int)Math.Floor(bottomRight.X), bottom = (int)Math.Floor(bottomRight.Y);
            return right > left && bottom > top ? new(left, top, right - left, bottom - top) : Int32Rect.Empty;
        }
        catch (InvalidOperationException) { return Int32Rect.Empty; }
    }
}
