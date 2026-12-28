#define COBJMACROS
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include "karina-video.h"
#include "util/log.h"

struct timing {
    Uint64 since, ns;
    unsigned frames;
};

static unsigned
average_us(struct timing *t, Uint64 started) {
    Uint64 now = SDL_GetTicksNS();
    if (!t->since) t->since = started;
    t->ns += now - started;
    ++t->frames;
    if (now - t->since < SDL_NS_PER_SECOND) return 0;
    unsigned us = (unsigned) (t->ns / t->frames / 1000);
    *t = (struct timing) {.since = now};
    return us ? us : 1;
}

// Timings measure CPU wall time in the codec and presentation calls.
// They exclude network wait and do not claim to measure GPU completion.
void
karina_decoded(Uint64 started, bool hardware, const char *decoder) {
    static struct timing decode;
    unsigned us = average_us(&decode, started);
    if (us) LOGI("KARINA_DECODE %s %s %u", hardware ? "D3D11VA" : "CPU", decoder, us);
}

void
karina_presented(Uint64 started) {
    static struct timing display;
    static Uint64 previous;
    Uint64 now = SDL_GetTicksNS();
    if (!previous) {
        LOGI("KARINA_FIRST_FRAME");
    } else if (now - previous > 250000000ULL) {
        // A static screen can also produce a long interval between frames.
        LOGI("KARINA_FRAME_GAP %u", (unsigned) ((now - previous) / 1000000));
    }
    previous = now;
    unsigned us = average_us(&display, started);
    if (us) LOGI("KARINA_PRESENT %u", us);
}

// The desktop publishes six int32 controls and a bypass flag in a per-session
// mapping. There is no CPU readback or additional video queue.
static struct {
    bool attempted, failed;
    const volatile LONG *controls;
    ID3D11DeviceContext *deferred;
    ID3D11VertexShader *vs;
    ID3D11PixelShader *ps;
    ID3D11Buffer *params;
    ID3D11Texture2D *copy;
    ID3D11ShaderResourceView *view;
    D3D11_TEXTURE2D_DESC desc;
} fx;

#define RELEASE(type, obj) do { if (obj) { type##_Release(obj); (obj) = NULL; } } while (0)

void
karina_video_destroy(void) {
    RELEASE(ID3D11DeviceContext, fx.deferred);
    RELEASE(ID3D11VertexShader, fx.vs);
    RELEASE(ID3D11PixelShader, fx.ps);
    RELEASE(ID3D11Buffer, fx.params);
    RELEASE(ID3D11ShaderResourceView, fx.view);
    RELEASE(ID3D11Texture2D, fx.copy);
    if (fx.controls) UnmapViewOfFile((const void *) fx.controls);
    memset(&fx, 0, sizeof(fx));
}

static const char shader[] =
    "cbuffer Settings {float4 adjust; float2 tones; float2 pad; int4 bounds;};"
    "Texture2D<float4> image;"
    "float4 vertex(uint id:SV_VertexID):SV_Position {"
    " return float4(id==1 ? 3 : -1, id==2 ? -3 : 1, 0, 1); }"
    "float3 atPixel(int2 xy) {return image.Load(int3(clamp(xy,bounds.xy,bounds.zw),0)).rgb;}"
    "float4 pixel(float4 pos:SV_Position):SV_Target {"
    " int2 p=int2(pos.xy); float3 c=atPixel(p);"
    " if(adjust.w>0) {"
    " float3 blur=(atPixel(p+int2(1,0))+atPixel(p-int2(1,0))"
    " +atPixel(p+int2(0,1))+atPixel(p-int2(0,1)))*0.25;"
    " c+=clamp((c-blur)*adjust.w,-0.15,0.15); }"
    " float y=dot(c,float3(0.2126,0.7152,0.0722));"
    " c=lerp(y.xxx,c,adjust.z);"
    " c=(c-0.5)*adjust.y+0.5+adjust.x;"
    " c*=float3(1+tones.y,1,1-tones.y);"
    " return float4(pow(saturate(c),tones.x),1); }";

static bool
init_pipeline(ID3D11Device *device) {
    HMODULE lib = LoadLibraryExW(L"d3dcompiler_47.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!lib) return false;
    __typeof__(&D3DCompile) compile = (__typeof__(&D3DCompile)) GetProcAddress(lib, "D3DCompile");
    ID3DBlob *vs = NULL, *ps = NULL, *errors = NULL;
    D3D11_BUFFER_DESC desc = {.ByteWidth = 48, .BindFlags = D3D11_BIND_CONSTANT_BUFFER};
    bool ok = compile
        && SUCCEEDED(compile(shader, sizeof(shader)-1, NULL, NULL, NULL, "vertex", "vs_4_0", 0, 0, &vs, NULL))
        && SUCCEEDED(compile(shader, sizeof(shader)-1, NULL, NULL, NULL, "pixel", "ps_4_0", 0, 0, &ps, &errors))
        && SUCCEEDED(ID3D11Device_CreateVertexShader(device, ID3D10Blob_GetBufferPointer(vs),
                            ID3D10Blob_GetBufferSize(vs), NULL, &fx.vs))
        && SUCCEEDED(ID3D11Device_CreatePixelShader(device, ID3D10Blob_GetBufferPointer(ps),
                            ID3D10Blob_GetBufferSize(ps), NULL, &fx.ps))
        && SUCCEEDED(ID3D11Device_CreateBuffer(device, &desc, NULL, &fx.params))
        && SUCCEEDED(ID3D11Device_CreateDeferredContext(device, 0, &fx.deferred));
    if (errors) LOGW("%s", (char *)ID3D10Blob_GetBufferPointer(errors));
    RELEASE(ID3D10Blob, errors);
    RELEASE(ID3D10Blob, vs);
    RELEASE(ID3D10Blob, ps);
    FreeLibrary(lib);
    return ok;
}

static bool
draw_filter(ID3D11Device *device, ID3D11DeviceContext *immediate,
            ID3D11RenderTargetView *rt, SDL_FRect area, const LONG *v) {
    ID3D11Resource *src = NULL;
    ID3D11RenderTargetView_GetResource(rt, &src);
    if (!src) return false;
    D3D11_TEXTURE2D_DESC d;
    // The SDL window backbuffer is a non-multisampled 2D texture.
    ID3D11Texture2D_GetDesc((ID3D11Texture2D *) src, &d);
    if (!fx.copy || d.Width != fx.desc.Width || d.Height != fx.desc.Height || d.Format != fx.desc.Format) {
        RELEASE(ID3D11ShaderResourceView, fx.view);
        RELEASE(ID3D11Texture2D, fx.copy);
        fx.desc = d;
        d.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        d.MiscFlags = 0;
        if (d.SampleDesc.Count != 1 ||
            FAILED(ID3D11Device_CreateTexture2D(device, &d, NULL, &fx.copy)) ||
            FAILED(ID3D11Device_CreateShaderResourceView(device, (ID3D11Resource *) fx.copy, NULL, &fx.view))) {
            ID3D11Resource_Release(src);
            return false;
        }
    }
    int x = SDL_max(0, (int) area.x), y = SDL_max(0, (int) area.y);
    int end_x = SDL_min((int)d.Width, (int)(area.x+area.w));
    int end_y = SDL_min((int)d.Height, (int)(area.y+area.h));
    if (end_x <= x || end_y <= y) { ID3D11Resource_Release(src); return true; }
    struct { float adjust[8]; int bounds[4]; } params = {
        {v[0]/100.f, v[1]/100.f, v[2]/100.f, v[3]/100.f,
         100.f / SDL_clamp(v[4],50,250), v[5]/400.f, 0, 0},
        {x, y, end_x-1, end_y-1}
    };
    D3D11_VIEWPORT viewport = {x, y, end_x-x, end_y-y, 0, 1};
    ID3D11DeviceContext *ctx = fx.deferred;
    ID3D11DeviceContext_CopyResource(ctx, (ID3D11Resource *) fx.copy, src);
    ID3D11Resource_Release(src);
    ID3D11DeviceContext_UpdateSubresource(ctx, (ID3D11Resource *)fx.params, 0, NULL, &params, 0, 0);
    ID3D11DeviceContext_OMSetRenderTargets(ctx, 1, &rt, NULL);
    ID3D11DeviceContext_RSSetViewports(ctx, 1, &viewport);
    ID3D11DeviceContext_IASetPrimitiveTopology(ctx, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    ID3D11DeviceContext_VSSetShader(ctx, fx.vs, NULL, 0);
    ID3D11DeviceContext_PSSetShader(ctx, fx.ps, NULL, 0);
    ID3D11DeviceContext_PSSetConstantBuffers(ctx, 0, 1, &fx.params);
    ID3D11DeviceContext_PSSetShaderResources(ctx, 0, 1, &fx.view);
    ID3D11DeviceContext_Draw(ctx, 3, 0);
    ID3D11CommandList *list = NULL;
    if (FAILED(ID3D11DeviceContext_FinishCommandList(ctx, FALSE, &list))) return false;
    // Restore SDL's renderer state. Never retain a swapchain reference on resize.
    ID3D11DeviceContext_ExecuteCommandList(immediate, list, TRUE);
    ID3D11CommandList_Release(list);
    return true;
}

void
karina_filter(SDL_Renderer *renderer, SDL_FRect area) {
    if (!fx.attempted) {
        fx.attempted = true;
        const char *name = SDL_getenv("KARINA_PICTURE");
        if (!name) return;
        HANDLE map = OpenFileMappingA(FILE_MAP_READ, FALSE, name);
        if (map) {
            fx.controls = MapViewOfFile(map, FILE_MAP_READ, 0, 0, 28);
            CloseHandle(map);
        }
        if (!fx.controls) LOGW("KARINA_FILTER_UNAVAILABLE");
    }
    if (!fx.controls || fx.failed || fx.controls[6]) return;
    LONG v[6];
    for (int i=0; i<6; ++i) v[i]=fx.controls[i];
    if (!v[0] && v[1]==100 && v[2]==100 && !v[3] && v[4]==100 && !v[5]) return;
    ID3D11Device *device = SDL_GetPointerProperty(SDL_GetRendererProperties(renderer),
                                    SDL_PROP_RENDERER_D3D11_DEVICE_POINTER, NULL);
    bool ok = false;
    if (device && SDL_FlushRenderer(renderer) && (fx.deferred || init_pipeline(device))) {
        ID3D11DeviceContext *ctx = NULL;
        ID3D11Device_GetImmediateContext(device, &ctx);
        ID3D11RenderTargetView *rt = NULL;
        ID3D11DeviceContext_OMGetRenderTargets(ctx, 1, &rt, NULL);
        if (rt) ok = draw_filter(device, ctx, rt, area, v);
        RELEASE(ID3D11RenderTargetView, rt);
        ID3D11DeviceContext_Release(ctx);
    }
    if (!ok) {
        fx.failed = true;
        LOGW("KARINA_FILTER_UNAVAILABLE");
    }
}
