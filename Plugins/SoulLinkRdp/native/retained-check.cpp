// Isolated D3D11 regression. Uses no window, login, capture or production session.
#define NOMINMAX
#define SOULLINK_PRESENT_FIXTURE
#include "avc444_gpu.hpp"
#include <cstdio>
#include <cstdlib>
#include <random>
#include <vector>

using namespace soullink;
static void check(HRESULT hr) {
    if(hr!=S_OK){std::fprintf(stderr,"HRESULT %08lx\n",hr);std::exit(1);}
}

int main(int argc,char**) {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    check(D3D11CreateDevice(nullptr,argc>1?D3D_DRIVER_TYPE_HARDWARE:D3D_DRIVER_TYPE_WARP,
          nullptr,0,nullptr,0,D3D11_SDK_VERSION,&device,nullptr,&context));
    constexpr UINT w=157,h=93,codedW=160,codedH=96;
    Avc444GpuSurface surface,reference;
    check(surface.Init(device.Get(),w,h));
    check(reference.Init(device.Get(),w,h));
    reference.referencePath=true;
    PackedFramePresenter presenter;
    presenter.UseOffscreenDevice(device.Get());
    D3D11_TEXTURE2D_DESC d{};
    d.Width=w;d.Height=h;d.MipLevels=d.ArraySize=d.SampleDesc.Count=1;
    d.Format=DXGI_FORMAT_R32_UINT;d.Usage=D3D11_USAGE_STAGING;d.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Texture2D> staging;
    check(device->CreateTexture2D(&d,nullptr,&staging));
    auto pixels=[&](ID3D11ShaderResourceView* view) {
        ComPtr<ID3D11Resource> source;
        view->GetResource(&source);
        context->CopyResource(staging.Get(),source.Get());
        D3D11_MAPPED_SUBRESOURCE read{};
        check(context->Map(staging.Get(),0,D3D11_MAP_READ,0,&read));
        std::vector<uint32_t> data(w*h);
        for(UINT y=0;y<h;++y)
            std::memcpy(data.data()+y*w,static_cast<uint8_t*>(read.pData)+y*read.RowPitch,w*4);
        context->Unmap(staging.Get(),0);
        return data;
    };
    check(surface.RetainPresented(presenter));
    auto last=pixels(surface.Result());
    if(last!=pixels(presenter.LastPresented()))return 2;
#ifdef SOULLINK_GFX_COPY_CHECK
    // Snapshot once, overwrite the source, then reuse it at two destinations.
    // Compare with normal mixed uploads, including the next AVC updates below.
    {
        RECT source{1,2,33,18};
        std::vector<uint32_t> tile(32*16);
        for(UINT i=0;i<tile.size();++i)tile[i]=0xff003000u+i;
        auto bytes=reinterpret_cast<const uint8_t*>(tile.data());
        for(auto s:{&surface,&reference})check(s->Mixed(source,bytes,32*4,0));
        ComPtr<ID3D11Texture2D> snapshot;
        if(surface.Snapshot({0,0,w+1,h},&snapshot)!=E_INVALIDARG)return 9;
        check(surface.Snapshot(source,&snapshot));
        for(auto s:{&surface,&reference})check(s->Mixed(source,nullptr,0,0xffccccccu));
        if(surface.Blit(snapshot.Get(),{0,0,32,17})!=E_INVALIDARG)return 10;
        for(auto dest:{RECT{3,3,35,19},RECT{w-32,h-16,w,h}}){
            check(surface.Blit(snapshot.Get(),dest));
            check(reference.Mixed(dest,bytes,32*4,0));
        }
        if(pixels(surface.Result())!=pixels(reference.Result()) ||
           pixels(presenter.LastPresented())!=last || surface.sameDeviceCopies!=3)return 11;
        check(surface.RetainPresented(presenter));
        last=pixels(surface.Result());
        if(pixels(presenter.LastPresented())!=last)return 12;
    }
#endif
    std::mt19937 random(106);
    d.Format=DXGI_FORMAT_NV12;d.Usage=D3D11_USAGE_DEFAULT;d.CPUAccessFlags=0;
    d.Width=192;d.Height=112;d.ArraySize=2;
    ComPtr<ID3D11Texture2D> video;
    check(device->CreateTexture2D(&d,nullptr,&video));
    std::vector<uint8_t> nv12(d.Width*d.Height*3/2);
    for(UINT i=0;i<512;++i){
        const LONG x=random()%w,y=random()%h;
        RECT box{x,y,x+1+LONG(random()%(w-x)),y+1+LONG(random()%(h-y))};
        if(i%13==0)box={1,1,2,2};
        if(i%17==0)box={0,0,w,h};
        if(i%7==0)box={32,16,62,48};
        if(i%19==0)box={w-1,h-1,w,h};
        if(i%5<3){
            RECT boxes[]{box,{52,32,72,58},{102,76,108,84}};
            std::span<const RECT> regions(boxes,i%3+1);
            for(UINT aux=0;aux<=(i%5?1u:0u);++aux){
                const UINT slice=(i+aux)%2;
                for(auto& byte:nv12)byte=uint8_t(random());
                context->UpdateSubresource(video.Get(),slice,nullptr,nv12.data(),d.Width,0);
                for(auto s:{&reference,&surface})
                    check(s->Apply(video.Get(),slice,codedW,codedH,i%5,aux!=0,regions));
                if(pixels(reference.Result())!=pixels(surface.Result())){
                    std::fprintf(stderr,"Mismatch at update %u aux %u\n",i,aux);
                    return 6;
                }
            }
        }else{
            const UINT stride=(box.right-box.left)*4;
            std::vector<uint8_t> tile(stride*(box.bottom-box.top),uint8_t(i));
            const UINT solid=random()|0xff000000;
            for(auto s:{&reference,&surface})
                check(s->Mixed(box,i%5==3?tile.data():nullptr,stride,solid));
            if(pixels(reference.Result())!=pixels(surface.Result()))return 7;
        }
        // Skip commits like hidden, coalesced and busy frames. Repaint must
        // keep the previous image even while the live surface is changing.
        if(pixels(presenter.LastPresented())!=last)return 3;
        if(i%7<3 && i!=511)continue;
        check(surface.RetainPresented(presenter));
        last=pixels(surface.Result());
        if(pixels(presenter.LastPresented())!=last)return 4;
        check(surface.RetainPresented(presenter));
        if(pixels(presenter.LastPresented())!=last)return 5;
    }
    if(surface.dispatches>=reference.dispatches || surface.copiedPixels>=reference.copiedPixels)return 8;
    std::printf("PASS %s 512 updates, dispatches %u -> %u, NV12 pixels %llu -> %llu\n",
                argc>1?"hardware":"WARP",reference.dispatches,surface.dispatches,
                reference.copiedPixels,surface.copiedPixels);
}
