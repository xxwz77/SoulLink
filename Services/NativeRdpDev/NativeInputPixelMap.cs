using System;

namespace SoulLink.Services;

internal static class NativeInputPixelMap
{
    internal static bool TryMap(double x,double y,double viewWidth,double viewHeight,int width,int height,
        bool fill,out (ushort X,ushort Y) pixel)
    {
        pixel=default;
        if(width is <200 or >1920 || height is <200 or >1080 ||
            !double.IsFinite(x)||!double.IsFinite(y)||!double.IsFinite(viewWidth)||!double.IsFinite(viewHeight)||
            viewWidth<=0||viewHeight<=0)return false;
        double sx=viewWidth/width,sy=viewHeight/height;
        if(!fill)sx=sy=Math.Min(sx,sy);
        double ox=(viewWidth-width*sx)/2,oy=(viewHeight-height*sy)/2;
        double rx=(x-ox)/sx,ry=(y-oy)/sy;
        if(!(rx>=0 && rx<width && ry>=0 && ry<height))return false;
        pixel=((ushort)rx,(ushort)ry);return true;
    }
}