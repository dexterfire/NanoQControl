#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <windowsx.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <d3dcompiler.h>
#include <dwmapi.h>
#include <shellapi.h>
#include <stdio.h>
#include <math.h>
#include <string.h>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "d3dcompiler.lib")
#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "shell32.lib")

#ifndef WDA_EXCLUDEFROMCAPTURE
#define WDA_EXCLUDEFROMCAPTURE 0x00000011
#endif

#define SHM_NAME L"Local\\NanoQControl_SharedV1"

struct alignas(16) ControlState {
    DWORD magic;
    volatile LONG version;
    volatile LONG shutdown;   // UI sets to 1 to ask the engine to exit
    float toneOut;      // target output white level (in, .., 1.0) - compresses grey levels
    float contrast;     // 1.0 = neutral
    float gamma;        // 1.0 = neutral
    float sharpAmount;  // 0 = off
    float sharpRadius;
    float sharpThreshold;
    int   sharpMode;    // 0 = USM, 1 = CAS
    int   pad;
    // Status published by the engine back to the UI
    volatile LONG status;     // 0 = idle, 1 = active on projector, 2 = waiting for projector, 3 = error
    volatile LONG frames;     // frames processed since start
    // ---- v2: split-tone levels (shadows / midtones / highlights) ----
    float shadowLift;   // -0.5..0.5, pushes shadows up (positive) or down
    float midGain;      //  0.5..1.5, multiplies midtones
    float highlightCut; // -0.5..0.5, pulls highlights down (positive)
    float shadowPivot;  // 0.05..0.5, where shadows end
    float highlightPivot; // 0.5..0.95, where highlights start
    // ---- v2: projector-defect corrections ----
    float vignette;     // 0..1, boosts brightness toward corners (compensates lens vignetting)
    float ca;           // -0.02..0.02, lateral chromatic aberration shift at edges (0 = off)
    float keystoneX;    // -0.5..0.5, horizontal keystone pre-warp
    float keystoneY;    // -0.5..0.5, vertical keystone pre-warp
    float denoise;      // 0..1, soft noise/ringing suppression
    float colorTemp;    // -0.3..0.3, warm (+) / cool (-) correction
    float saturation;   // 0..2, colour saturation around luma (cheap LCD projectors look washed out)
    float sharpBoost;   // 0..2, extra uniform-sharpening for soft corners (radial)
    float zoom;         // 0.8..1.2, digital zoom / overscan trim for keystone (1 = off)
};

#define CTRL_MAGIC 0x4E514331u  // "NQC1"

// Engine -> UI status values
#define STATUS_IDLE      0   // overlay hidden (neutral settings)
#define STATUS_ACTIVE    1   // tone curve applied on the projector
#define STATUS_WAITING   2   // projector not connected yet
#define STATUS_ERROR     3   // could not initialise the overlay

static const char* g_hlsl = R"(
Texture2D tex : register(t0);
SamplerState samp : register(s0);

cbuffer Params : register(b0) {
    float2 texelSize;
    float  toneOut;
    float  contrast;
    float  gamma;
    float  sharpAmount;
    float  sharpRadius;
    float  sharpThreshold;
    int    sharpMode;
    float  pad0;
    float  shadowLift;
    float  midGain;
    float  highlightCut;
    float  shadowPivot;
    float  highlightPivot;
    float  vignette;
    float  ca;
    float  keystoneX;
    float  keystoneY;
    float  denoise;
    float  colorTemp;
    float  saturation;
    float  sharpBoost;
    float  zoom;
    float  pad1;
};

struct VSOut {
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};

VSOut VSMain(uint id : SV_VertexID) {
    VSOut o;
    o.uv = float2((id << 1) & 2, id & 2);
    o.pos = float4(o.uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}

float luma(float3 c) {
    return dot(c, float3(0.299, 0.587, 0.114));
}

float3 ApplyTone(float3 c, float white, float con, float gam) {
    // 1. White ceiling compression: map [0..1] -> [0..white]
    //    The projector clips highlights at ~144-176, so bringing the white
    //    ceiling down keeps folds distinguishable instead of clipping.
    c = c * white;
    // 2. Contrast around mid-grey
    if (con != 1.0) c = (c - 0.5) * con + 0.5;
    // 3. Gamma (pow) - gamma > 1 brightens midtones, < 1 darkens
    c = saturate(c);
    if (gam != 1.0) c = pow(c, float3(1.0 / gam, 1.0 / gam, 1.0 / gam));
    return c;
}

// Split-tone: independent control of shadows / midtones / highlights.
//  * shadowLift   > 0 raises deep tones (reveals shadow detail the projector crushes)
//  * midGain      multiplies the midtone band (1 = neutral)
//  * highlightCut > 0 pulls the top end down (stops clipping)
// Weights are smooth luma bands so the three regions blend without seams.
float3 ApplySplitTone(float3 c, float shadowLift, float midGain, float highlightCut,
                      float shadowPivot, float highlightPivot) {
    float y = saturate(luma(c));
    float wS = 1.0 - smoothstep(0.0, max(shadowPivot, 0.001), y);          // shadows
    float wH = smoothstep(min(highlightPivot, 0.999), 1.0, y);            // highlights
    float wM = saturate(1.0 - wS - wH);                                    // midtones

    // shadows: add a small tone offset in the shadow band
    float3 outColor = c + float3(shadowLift, shadowLift, shadowLift) * wS;
    // midtones: multiplicative gain
    outColor = lerp(outColor, outColor * float3(midGain, midGain, midGain), wM);
    // highlights: pull down proportionally in the highlight band
    outColor -= outColor * float3(highlightCut, highlightCut, highlightCut) * wH;
    return saturate(outColor);
}

// Corner brightness lift: compensation for lens vignetting (the projector's
// image falls off toward the corners). radius^2 falloff, normalised so centre=1.
float3 ApplyVignette(float3 c, float2 uv, float vignette) {
    float2 p = uv * 2.0 - 1.0;
    float r2 = dot(p, p) * 0.5;                 // 0 centre .. 1 corner
    float gain = 1.0 + vignette * r2;
    return c * gain;
}

// Lateral chromatic aberration compensation: red and blue channels are
// scaled outward/inward relative to green (cheap projectors fringe edges).
float3 SampleCA(float2 uv, float ca) {
    if (abs(ca) < 1e-5) return tex.Sample(samp, uv).rgb;
    float2 d = uv - 0.5;
    float2 uvR = 0.5 + d * (1.0 + ca);
    float2 uvB = 0.5 + d * (1.0 - ca);
    float3 r = tex.Sample(samp, uvR).rgb;
    float3 g = tex.Sample(samp, uv).rgb;
    float3 b = tex.Sample(samp, uvB).rgb;
    return float3(r.r, g.g, b.b);
}

// Geometry: digital keystone + zoom. Positive keystoneX narrows the top,
// negative narrows the bottom; keystoneY does it left/right. Zoom crops in
// to hide the black wedges introduced by keystone.
float2 WarpUV(float2 uv, float kx, float ky, float zoom) {
    float2 p = uv * 2.0 - 1.0;                  // -1..1
    // keystone: scale x by y (top narrower for positive kx)
    if (abs(kx) > 1e-5) {
        float sx = 1.0 - kx * p.y * 0.5;
        p.x /= max(sx, 0.25);
    }
    if (abs(ky) > 1e-5) {
        float sy = 1.0 - ky * p.x * 0.5;
        p.y /= max(sy, 0.25);
    }
    if (zoom > 1e-4) p /= zoom;
    return p * 0.5 + 0.5;
}

// Radial soft-corner sharpening: projects the boost mask to a stronger value
// toward the edges (where cheap optics lose focus).
float EdgeBoost(float2 uv, float boost) {
    float2 p = uv * 2.0 - 1.0;
    float r = saturate(length(p) * 0.7);
    return 1.0 + boost * r;
}

float3 ApplyDenoise(float2 uv, float3 c, float strength) {
    if (strength < 1e-4) return c;
    // 3x3 box average around the pixel, blend with the original by strength.
    float2 t = texelSize;
    float3 blur = (tex.Sample(samp, uv + float2(-t.x, -t.y)).rgb +
                   tex.Sample(samp, uv + float2(   0, -t.y)).rgb +
                   tex.Sample(samp, uv + float2( t.x, -t.y)).rgb +
                   tex.Sample(samp, uv + float2(-t.x,    0)).rgb +
                   c +
                   tex.Sample(samp, uv + float2( t.x,    0)).rgb +
                   tex.Sample(samp, uv + float2(-t.x,  t.y)).rgb +
                   tex.Sample(samp, uv + float2(   0,  t.y)).rgb +
                   tex.Sample(samp, uv + float2( t.x,  t.y)).rgb) / 9.0;
    return lerp(c, blur, saturate(strength));
}

float3 ApplySaturation(float3 c, float sat) {
    float y = luma(c);
    return saturate(lerp(float3(y, y, y), c, sat));
}

float3 ApplyColorTemp(float3 c, float temp) {
    // positive temp = warmer (more red, less blue)
    float r = c.r * (1.0 + temp);
    float b = c.b * (1.0 - temp);
    return float3(r, c.g, b);
}

float3 SharpenUSM(float2 uv, float3 orig, float2 ts, float amount, float radius, float threshold) {
    float2 d = ts * radius;
    float3 c  = orig;
    float3 n  = tex.Sample(samp, uv + float2( 0, -d.y)).rgb;
    float3 s  = tex.Sample(samp, uv + float2( 0,  d.y)).rgb;
    float3 e  = tex.Sample(samp, uv + float2( d.x,  0)).rgb;
    float3 w  = tex.Sample(samp, uv + float2(-d.x,  0)).rgb;
    float3 ne = tex.Sample(samp, uv + float2( d.x, -d.y)).rgb;
    float3 nw = tex.Sample(samp, uv + float2(-d.x, -d.y)).rgb;
    float3 se = tex.Sample(samp, uv + float2( d.x,  d.y)).rgb;
    float3 sw = tex.Sample(samp, uv + float2(-d.x,  d.y)).rgb;

    float3 blur = (c * 4.0 + (n + s + e + w) * 2.0 + (ne + nw + se + sw)) / 16.0;

    if (radius > 1.25) {
        float2 d2 = ts * (radius * 1.8);
        float3 b2 = (tex.Sample(samp, uv + float2( 0, -d2.y)).rgb +
                     tex.Sample(samp, uv + float2( 0,  d2.y)).rgb +
                     tex.Sample(samp, uv + float2( d2.x,  0)).rgb +
                     tex.Sample(samp, uv + float2(-d2.x,  0)).rgb) * 0.25;
        blur = lerp(blur, b2, 0.35);
    }

    float yOrig = luma(c);
    float yBlur = luma(blur);
    float diff  = yOrig - yBlur;

    float ad = abs(diff);
    float weight = smoothstep(threshold, threshold * 3.0 + 0.002, ad);
    float clampedDiff = clamp(diff * amount * weight, -0.35, 0.35);
    return c + clampedDiff;
}

float3 SharpenCAS(float2 uv, float3 orig, float2 ts, float amount, float radius, float threshold) {
    float2 d = ts * min(radius, 1.15);
    float3 a = tex.Sample(samp, uv + float2(-d.x, -d.y)).rgb;
    float3 b = tex.Sample(samp, uv + float2(   0, -d.y)).rgb;
    float3 c = tex.Sample(samp, uv + float2( d.x, -d.y)).rgb;
    float3 d1= tex.Sample(samp, uv + float2(-d.x,    0)).rgb;
    float3 e = orig;
    float3 f = tex.Sample(samp, uv + float2( d.x,    0)).rgb;
    float3 g = tex.Sample(samp, uv + float2(-d.x,  d.y)).rgb;
    float3 h = tex.Sample(samp, uv + float2(   0,  d.y)).rgb;
    float3 i1= tex.Sample(samp, uv + float2( d.x,  d.y)).rgb;

    float3 mnRGB = min(min(min(d1, e), min(f, b)), h);
    float3 mnRGB2 = min(mnRGB, min(min(a, c), min(g, i1)));
    mnRGB += mnRGB2;

    float3 mxRGB = max(max(max(d1, e), max(f, b)), h);
    float3 mxRGB2 = max(mxRGB, max(max(a, c), max(g, i1)));
    mxRGB += mxRGB2;

    float3 rcpMRGB = rcp(max(mxRGB, float3(1e-5, 1e-5, 1e-5)));
    float3 ampRGB = saturate(min(mnRGB, 2.0 - mxRGB) * rcpMRGB);
    ampRGB = sqrt(ampRGB);

    float peak = -1.0 / lerp(8.0, 3.0, saturate(amount * 0.55));
    float3 wRGB = ampRGB * peak;
    float3 rcpWeight = rcp(1.0 + 4.0 * wRGB);

    float3 cas = saturate((b * wRGB + d1 * wRGB + f * wRGB + h * wRGB + e) * rcpWeight);
    float yCas = luma(cas);
    float yE   = luma(e);
    float delta = yCas - yE;
    float gate = smoothstep(threshold * 0.5, threshold * 2.0 + 0.002, abs(delta));
    float boost = min(amount, 2.5);
    return e + clamp(delta * max(1.0, boost * 0.85) * gate, -0.25, 0.25);
}

float4 PSMain(VSOut i) : SV_Target {
    // 0. Geometry: keystone pre-warp + zoom (maps output uv back to source uv).
    float2 uv = WarpUV(i.uv, keystoneX, keystoneY, zoom);

    // 1. Sample source, optionally with lateral chromatic-aberration correction.
    float3 orig = SampleCA(uv, ca);
    if (denoise > 0.001) orig = ApplyDenoise(uv, orig, denoise);

    // 2. Sharpen on the ORIGINAL (pre-tone) luma; spatial op must run before
    //    any point-wise tone curve so the curve doesn't mask edges.
    float3 sharp = orig;
    if (sharpAmount > 0.001) {
        // Radial boost: soft corners get a stronger amount than the centre.
        float amt = sharpAmount * EdgeBoost(i.uv, sharpBoost);
        sharp = (sharpMode == 1)
            ? SharpenCAS(uv, orig, texelSize, amt, sharpRadius, sharpThreshold)
            : SharpenUSM(uv, orig, texelSize, amt, sharpRadius, sharpThreshold);
    }

    // 3. Tone curve: white ceiling + contrast + gamma.
    float3 outColor = ApplyTone(sharp, toneOut, contrast, gamma);

    // 4. Split-tone levels (shadows / midtones / highlights).
    if (abs(shadowLift) > 1e-4 || abs(midGain - 1.0) > 1e-4 || abs(highlightCut) > 1e-4)
        outColor = ApplySplitTone(outColor, shadowLift, midGain, highlightCut, shadowPivot, highlightPivot);

    // 5. Corner brightness compensation (vignette).
    if (vignette > 1e-4) outColor = ApplyVignette(outColor, i.uv, vignette);

    // 6. Colour: saturation then temperature.
    if (abs(saturation - 1.0) > 1e-4) outColor = ApplySaturation(outColor, saturation);
    if (abs(colorTemp) > 1e-4) outColor = ApplyColorTemp(outColor, colorTemp);

    return float4(saturate(outColor), 1.0);
}
)";

struct alignas(16) ShaderCB {
    float texelX;
    float texelY;
    float toneOut;
    float contrast;
    float gamma;
    float sharpAmount;
    float sharpRadius;
    float sharpThreshold;
    int   sharpMode;
    float pad0;
    float shadowLift;
    float midGain;
    float highlightCut;
    float shadowPivot;
    float highlightPivot;
    float vignette;
    float ca;
    float keystoneX;
    float keystoneY;
    float denoise;
    float colorTemp;
    float saturation;
    float sharpBoost;
    float zoom;
    float pad1;
};

static wchar_t g_logPath[MAX_PATH] = L"";
static HWND g_hwnd = NULL;
static HANDLE g_mapFile = NULL;
static ControlState* g_shared = NULL;
static bool g_hasShared = false;
static RECT g_targetRect = { 0 };
static wchar_t g_targetDev[32] = L"";
static bool g_running = true;
static bool g_needReinit = false;
static bool g_overlayVisible = false;
static bool g_winHidden = false;
static RECT g_winRect = { 0 };

static ID3D11Device* g_dev = NULL;
static ID3D11DeviceContext* g_ctx = NULL;
static IDXGISwapChain1* g_sc = NULL;
static ID3D11RenderTargetView* g_rtv = NULL;
static IDXGIOutputDuplication* g_dup = NULL;
static ID3D11VertexShader* g_vs = NULL;
static ID3D11PixelShader* g_ps = NULL;
static ID3D11SamplerState* g_samp = NULL;
static ID3D11Buffer* g_cb = NULL;
static ID3D11Texture2D* g_capTex = NULL;
static ID3D11ShaderResourceView* g_capSrv = NULL;
static int g_capW = 0, g_capH = 0;
static int g_scW = 0, g_scH = 0;
static DWORD g_lastCheck = 0;
static bool g_drewOnce = false;

static void Log(const char* fmt, ...) {
    if (!g_logPath[0]) return;
    FILE* f = _wfopen(g_logPath, L"a");
    if (!f) return;
    SYSTEMTIME st;
    GetLocalTime(&st);
    fprintf(f, "%02d:%02d:%02d.%03d ", st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
    va_list ap;
    va_start(ap, fmt);
    vfprintf(f, fmt, ap);
    va_end(ap);
    fprintf(f, "\n");
    fclose(f);
}

static void SafeRelease(IUnknown** pp) {
    if (pp && *pp) { (*pp)->Release(); *pp = NULL; }
}

static void ReleaseDup() {
    SafeRelease((IUnknown**)&g_dup);
    SafeRelease((IUnknown**)&g_capSrv);
    SafeRelease((IUnknown**)&g_capTex);
    g_capW = g_capH = 0;
}

static void ReleaseD3D() {
    ReleaseDup();
    SafeRelease((IUnknown**)&g_rtv);
    SafeRelease((IUnknown**)&g_sc);
    SafeRelease((IUnknown**)&g_cb);
    SafeRelease((IUnknown**)&g_samp);
    SafeRelease((IUnknown**)&g_ps);
    SafeRelease((IUnknown**)&g_vs);
    SafeRelease((IUnknown**)&g_ctx);
    SafeRelease((IUnknown**)&g_dev);
    g_scW = g_scH = 0;
}

static bool FindMiracastMonitor(wchar_t outDev[32], RECT* outRect) {
    DISPLAY_DEVICEW dd = {};
    dd.cb = sizeof(dd);
    for (DWORD i = 0; EnumDisplayDevicesW(NULL, i, &dd, 0); i++) {
        if ((dd.StateFlags & DISPLAY_DEVICE_ACTIVE) &&
            wcsstr(dd.DeviceString, L"Miracast") != NULL) {
            DEVMODEW dm = {};
            dm.dmSize = sizeof(dm);
            if (EnumDisplaySettingsW(dd.DeviceName, ENUM_CURRENT_SETTINGS, &dm)) {
                wcsncpy(outDev, dd.DeviceName, 31);
                outDev[31] = 0;
                outRect->left = dm.dmPosition.x;
                outRect->top = dm.dmPosition.y;
                outRect->right = dm.dmPosition.x + (LONG)dm.dmPelsWidth;
                outRect->bottom = dm.dmPosition.y + (LONG)dm.dmPelsHeight;
                return true;
            }
        }
        ZeroMemory(&dd, sizeof(dd));
        dd.cb = sizeof(dd);
    }
    return false;
}

static bool CreateShadersAndResources() {
    ID3DBlob* vsb = NULL; ID3DBlob* psb = NULL; ID3DBlob* err = NULL;
    HRESULT hr = D3DCompile(g_hlsl, strlen(g_hlsl), "nq", NULL, NULL, "VSMain", "vs_4_0", 0, 0, &vsb, &err);
    if (FAILED(hr)) {
        Log("VS compile failed: %s", err ? (char*)err->GetBufferPointer() : "?");
        SafeRelease((IUnknown**)&err);
        return false;
    }
    hr = D3DCompile(g_hlsl, strlen(g_hlsl), "nq", NULL, NULL, "PSMain", "ps_4_0", 0, 0, &psb, &err);
    if (FAILED(hr)) {
        Log("PS compile failed: %s", err ? (char*)err->GetBufferPointer() : "?");
        SafeRelease((IUnknown**)&vsb);
        SafeRelease((IUnknown**)&err);
        return false;
    }
    hr = g_dev->CreateVertexShader(vsb->GetBufferPointer(), vsb->GetBufferSize(), NULL, &g_vs);
    SafeRelease((IUnknown**)&vsb);
    if (FAILED(hr)) { SafeRelease((IUnknown**)&psb); return false; }

    hr = g_dev->CreatePixelShader(psb->GetBufferPointer(), psb->GetBufferSize(), NULL, &g_ps);
    SafeRelease((IUnknown**)&psb);
    if (FAILED(hr)) return false;

    D3D11_SAMPLER_DESC sd = {};
    sd.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    sd.MaxLOD = D3D11_FLOAT32_MAX;
    hr = g_dev->CreateSamplerState(&sd, &g_samp);
    if (FAILED(hr)) return false;

    D3D11_BUFFER_DESC bd = {};
    bd.ByteWidth = sizeof(ShaderCB);
    bd.Usage = D3D11_USAGE_DYNAMIC;
    bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    hr = g_dev->CreateBuffer(&bd, NULL, &g_cb);
    if (FAILED(hr)) return false;
    return true;
}

static bool EnsureCapTex(int w, int h, DXGI_FORMAT fmt) {
    if (g_capTex && g_capW == w && g_capH == h) return true;
    SafeRelease((IUnknown**)&g_capSrv);
    SafeRelease((IUnknown**)&g_capTex);
    D3D11_TEXTURE2D_DESC td = {};
    td.Width = w;
    td.Height = h;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = fmt;
    td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    if (FAILED(g_dev->CreateTexture2D(&td, NULL, &g_capTex))) return false;
    if (FAILED(g_dev->CreateShaderResourceView(g_capTex, NULL, &g_capSrv))) return false;
    g_capW = w; g_capH = h;
    return true;
}

static void HideOverlay() {
    if (g_hwnd && !g_winHidden) { ShowWindow(g_hwnd, SW_HIDE); g_winHidden = true; }
    g_overlayVisible = false;
}

static void ShowOverlay(RECT r) {
    if (!g_hwnd) return;
    int w = r.right - r.left, h = r.bottom - r.top;
    if (w <= 0 || h <= 0) { HideOverlay(); return; }
    if (g_winHidden || !EqualRect(&g_winRect, &r)) {
        SetWindowPos(g_hwnd, HWND_TOPMOST, r.left, r.top, w, h, SWP_NOACTIVATE);
        g_winRect = r;
    }
    if (g_winHidden) { ShowWindow(g_hwnd, SW_SHOWNOACTIVATE); g_winHidden = false; }
    g_overlayVisible = true;
}

static int g_consecutiveFails = 0;

static bool InitD3DAndDuplication() {
    ReleaseD3D();
    // The overlay must stay hidden while (re)initialising: if the desktop
    // duplication path is unavailable we must not leave an unfed black window
    // covering the projector.
    ShowWindow(g_hwnd, SW_HIDE);
    g_winHidden = true;
    g_overlayVisible = false;

    if (!FindMiracastMonitor(g_targetDev, &g_targetRect)) {
        Log("Miracast monitor not found.");
        return false;
    }
    int w = g_targetRect.right - g_targetRect.left;
    int h = g_targetRect.bottom - g_targetRect.top;
    if (w <= 0 || h <= 0) return false;

    SetWindowPos(g_hwnd, HWND_TOPMOST, g_targetRect.left, g_targetRect.top, w, h, SWP_NOACTIVATE);
    SetWindowDisplayAffinity(g_hwnd, WDA_EXCLUDEFROMCAPTURE);
    DWORD aff = 0;
    BOOL affOk = GetWindowDisplayAffinity(g_hwnd, &aff);
    if (!affOk || aff != WDA_EXCLUDEFROMCAPTURE) {
        Log("WDA_EXCLUDEFROMCAPTURE unavailable (affOk=%d aff=0x%X) -> failing safe, overlay stays hidden", affOk, aff);
        SetWindowPos(g_hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        return false;
    }

    IDXGIFactory1* fac = NULL;
    if (FAILED(CreateDXGIFactory1(__uuidof(IDXGIFactory1), (void**)&fac))) {
        Log("CreateDXGIFactory1 failed");
        return false;
    }

    IDXGIAdapter1* foundAdapter = NULL;
    IDXGIOutput* foundOutput = NULL;
    for (UINT ai = 0; ; ai++) {
        IDXGIAdapter1* ad = NULL;
        if (fac->EnumAdapters1(ai, &ad) == DXGI_ERROR_NOT_FOUND) break;
        for (UINT oi = 0; ; oi++) {
            IDXGIOutput* out = NULL;
            if (ad->EnumOutputs(oi, &out) == DXGI_ERROR_NOT_FOUND) break;
            DXGI_OUTPUT_DESC od;
            out->GetDesc(&od);
            if (_wcsicmp(od.DeviceName, g_targetDev) == 0) {
                foundAdapter = ad;
                foundOutput = out;
                DXGI_ADAPTER_DESC1 adDesc;
                ad->GetDesc1(&adDesc);
                Log("Matched output %ls on adapter %ls", od.DeviceName, adDesc.Description);
                break;
            }
            out->Release();
        }
        if (foundOutput) break;
        ad->Release();
    }
    fac->Release();

    if (!foundAdapter || !foundOutput) {
        Log("Could not find DXGI output matching %ls", g_targetDev);
        if (foundOutput) foundOutput->Release();
        if (foundAdapter) foundAdapter->Release();
        return false;
    }

    D3D_FEATURE_LEVEL flOut;
    HRESULT hr = D3D11CreateDevice(foundAdapter, D3D_DRIVER_TYPE_UNKNOWN, NULL,
        D3D11_CREATE_DEVICE_BGRA_SUPPORT, NULL, 0, D3D11_SDK_VERSION, &g_dev, &flOut, &g_ctx);
    if (FAILED(hr)) {
        Log("D3D11CreateDevice failed: 0x%08X", hr);
        foundOutput->Release();
        foundAdapter->Release();
        return false;
    }

    IDXGIDevice* dxgiDev = NULL;
    g_dev->QueryInterface(__uuidof(IDXGIDevice), (void**)&dxgiDev);
    IDXGIAdapter* ad2 = NULL;
    dxgiDev->GetAdapter(&ad2);
    IDXGIFactory2* fac2 = NULL;
    ad2->GetParent(__uuidof(IDXGIFactory2), (void**)&fac2);

    DXGI_SWAP_CHAIN_DESC1 scd = {};
    scd.Width = w;
    scd.Height = h;
    scd.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    scd.SampleDesc.Count = 1;
    scd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    scd.BufferCount = 2;
    scd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    scd.Scaling = DXGI_SCALING_STRETCH;

    hr = fac2->CreateSwapChainForHwnd(g_dev, g_hwnd, &scd, NULL, NULL, &g_sc);
    fac2->MakeWindowAssociation(g_hwnd, DXGI_MWA_NO_ALT_ENTER);
    fac2->Release();
    ad2->Release();
    dxgiDev->Release();
    if (FAILED(hr)) {
        Log("CreateSwapChainForHwnd failed: 0x%08X", hr);
        foundOutput->Release();
        foundAdapter->Release();
        return false;
    }
    g_scW = w; g_scH = h;

    ID3D11Texture2D* back = NULL;
    g_sc->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&back);
    hr = g_dev->CreateRenderTargetView(back, NULL, &g_rtv);
    back->Release();
    if (FAILED(hr)) {
        Log("CreateRenderTargetView failed: 0x%08X", hr);
        foundOutput->Release();
        foundAdapter->Release();
        return false;
    }

    if (!CreateShadersAndResources()) {
        foundOutput->Release();
        foundAdapter->Release();
        return false;
    }

    IDXGIOutput1* out1 = NULL;
    hr = foundOutput->QueryInterface(__uuidof(IDXGIOutput1), (void**)&out1);
    foundOutput->Release();
    foundAdapter->Release();
    if (FAILED(hr)) {
        Log("QI IDXGIOutput1 failed: 0x%08X", hr);
        return false;
    }

    hr = out1->DuplicateOutput(g_dev, &g_dup);
    out1->Release();
    if (FAILED(hr)) {
        Log("DuplicateOutput failed: 0x%08X (retry later)", hr);
        return false;
    }

    g_winRect = g_targetRect;
    g_drewOnce = false;
    Log("Init OK: %dx%d on %ls", w, h, g_targetDev);
    return true;
}

// Read the control state published by the UI process.
static bool ReadControl(ControlState* out) {
    if (!g_hasShared) return false;
    __try {
        if (g_shared->magic != CTRL_MAGIC) return false;
        InterlockedExchangeAdd(&g_shared->version, 0);
        out->toneOut = g_shared->toneOut;
        out->contrast = g_shared->contrast;
        out->gamma = g_shared->gamma;
        out->sharpAmount = g_shared->sharpAmount;
        out->sharpRadius = g_shared->sharpRadius;
        out->sharpThreshold = g_shared->sharpThreshold;
        out->sharpMode = g_shared->sharpMode;
        out->shutdown = g_shared->shutdown;
        // v2: split-tone + projector-defect corrections
        out->shadowLift = g_shared->shadowLift;
        out->midGain = g_shared->midGain;
        out->highlightCut = g_shared->highlightCut;
        out->shadowPivot = g_shared->shadowPivot;
        out->highlightPivot = g_shared->highlightPivot;
        out->vignette = g_shared->vignette;
        out->ca = g_shared->ca;
        out->keystoneX = g_shared->keystoneX;
        out->keystoneY = g_shared->keystoneY;
        out->denoise = g_shared->denoise;
        out->colorTemp = g_shared->colorTemp;
        out->saturation = g_shared->saturation;
        out->sharpBoost = g_shared->sharpBoost;
        out->zoom = g_shared->zoom;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

static void PublishStatus(LONG status, LONG addFrame) {
    if (!g_hasShared) return;
    __try {
        InterlockedExchange(&g_shared->status, status);
        if (addFrame) InterlockedIncrement(&g_shared->frames);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
}

#ifndef DWMWA_CLOAKED
#define DWMWA_CLOAKED 14
#endif

// True when some visible, non-cloaked window sits above our overlay and
// overlaps the projector area (e.g. a fullscreen player that re-registers
// itself as topmost). Uses the same rules as NanoQDimmer's Covered().
static bool IsCovered(RECT bounds) {
    HWND window = g_hwnd;
    for (int i = 0; i < 128; ++i) {
        window = GetWindow(window, GW_HWNDPREV);
        if (!window || window == g_hwnd) break;
        if (!IsWindowVisible(window) || IsIconic(window)) continue;
        RECT r;
        if (!GetWindowRect(window, &r)) continue;
        RECT ov;
        ov.left = bounds.left > r.left ? bounds.left : r.left;
        ov.top = bounds.top > r.top ? bounds.top : r.top;
        ov.right = bounds.right < r.right ? bounds.right : r.right;
        ov.bottom = bounds.bottom < r.bottom ? bounds.bottom : r.bottom;
        if (ov.right - ov.left < 10 || ov.bottom - ov.top < 10) continue;
        DWORD cloaked = 0;
        if (SUCCEEDED(DwmGetWindowAttribute(window, DWMWA_CLOAKED, &cloaked, sizeof(cloaked))) && cloaked) continue;
        return true;
    }
    return false;
}

static void RenderOneFrame() {
    if (!g_dup || !g_sc || !g_rtv) return;

    ControlState st = {};
    bool haveCtrl = ReadControl(&st);
    if (!haveCtrl) {
        // No UI configured yet: do nothing until the control app publishes settings.
        return;
    }

    // Tone curve is active whenever anything differs from neutral.
    bool neutral = (fabsf(st.toneOut - 1.0f) < 0.001f) &&
                   (fabsf(st.contrast - 1.0f) < 0.001f) &&
                   (fabsf(st.gamma - 1.0f) < 0.001f) &&
                   (st.sharpAmount < 0.001f) &&
                   (fabsf(st.shadowLift) < 0.0005f) &&
                   (fabsf(st.midGain - 1.0f) < 0.0005f) &&
                   (fabsf(st.highlightCut) < 0.0005f) &&
                   (st.vignette < 0.0005f) &&
                   (fabsf(st.ca) < 0.00005f) &&
                   (fabsf(st.keystoneX) < 0.0005f) &&
                   (fabsf(st.keystoneY) < 0.0005f) &&
                   (st.denoise < 0.0005f) &&
                   (fabsf(st.colorTemp) < 0.0005f) &&
                   (fabsf(st.saturation - 1.0f) < 0.0005f) &&
                   (st.sharpBoost < 0.0005f) &&
                   (fabsf(st.zoom - 1.0f) < 0.0005f);

    if (neutral) {
        HideOverlay();
        PublishStatus(0, 0);
        return;
    }

    // Re-check the target monitor (the Miracast display may appear later, move,
    // or get a new DISPLAYn index after reconnect).
    DWORD now = GetTickCount();
    if (now - g_lastCheck >= 2000) {
        g_lastCheck = now;
        wchar_t curDev[32] = L"";
        RECT curRect = {};
        if (!FindMiracastMonitor(curDev, &curRect)) {
            Log("Miracast monitor disappeared");
            PublishStatus(STATUS_WAITING, 0);
            g_needReinit = true;
            return;
        }
        if (_wcsicmp(curDev, g_targetDev) != 0 ||
            curRect.left != g_targetRect.left || curRect.top != g_targetRect.top ||
            curRect.right != g_targetRect.right || curRect.bottom != g_targetRect.bottom) {
            Log("Miracast monitor changed (%ls) -> reinit", curDev);
            g_needReinit = true;
            return;
        }
    }

    // Re-show overlay if it was hidden, and re-assert topmost if some other
    // window (fullscreen player, etc.) slipped above it.
    if (!g_overlayVisible) ShowOverlay(g_targetRect);
    if (!g_overlayVisible) {
        PublishStatus(STATUS_WAITING, 0);
        return;
    }
    static DWORD lastZCheck = 0;
    DWORD zNow = GetTickCount();
    if (zNow - lastZCheck >= 500) {
        lastZCheck = zNow;
        if (IsCovered(g_targetRect)) {
            SetWindowPos(g_hwnd, HWND_TOPMOST, g_winRect.left, g_winRect.top,
                g_winRect.right - g_winRect.left, g_winRect.bottom - g_winRect.top,
                SWP_NOACTIVATE | SWP_NOSIZE | SWP_NOMOVE);
        }
    }

    DXGI_OUTDUPL_FRAME_INFO fi = {};
    IDXGIResource* res = NULL;
    // Before the first frame has been drawn, wait longer so we get real pixels
    // instead of presenting an empty back-buffer.
    HRESULT hr = g_dup->AcquireNextFrame(g_drewOnce ? 50 : 250, &fi, &res);
    if (hr == DXGI_ERROR_WAIT_TIMEOUT) {
        // Present a frame so the tone curve stays applied; the desktop hasn't
        // changed, so the back-buffer holds the last filtered frame.
        if (g_drewOnce) {
            g_sc->Present(1, 0);
            PublishStatus(STATUS_ACTIVE, 0);
        }
        return;
    }
    if (hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL || FAILED(hr)) {
        Log("AcquireNextFrame error 0x%08X -> reinit", hr);
        PublishStatus(STATUS_ERROR, 0);
        g_needReinit = true;
        return;
    }

    // Frames with no visual change: nothing to re-filter, keep the existing output.
    // Exception: if the settings signature changed, repaint even a static desktop.
    static float sigPrev[24] = {0};
    float sig[24] = {
        st.toneOut, st.contrast, st.gamma, st.sharpAmount, st.sharpRadius,
        st.sharpThreshold, (float)st.sharpMode, 0,
        st.shadowLift, st.midGain, st.highlightCut, st.shadowPivot, st.highlightPivot,
        st.vignette, st.ca, st.keystoneX, st.keystoneY, st.denoise, st.colorTemp,
        st.saturation, st.sharpBoost, st.zoom, 0, 0
    };
    bool sigChanged = false;
    for (int k = 0; k < 22; ++k) if (fabsf(sig[k] - sigPrev[k]) > 1e-6f) { sigChanged = true; break; }
    if (sigChanged) memcpy(sigPrev, sig, sizeof(sig));

    if (fi.LastPresentTime.QuadPart == 0 && fi.TotalMetadataBufferSize == 0 && !sigChanged) {
        res->Release();
        g_dup->ReleaseFrame();
        if (g_drewOnce) {
            g_sc->Present(1, 0);
            PublishStatus(STATUS_ACTIVE, 0);
        }
        return;
    }

    ID3D11Texture2D* frame = NULL;
    hr = res->QueryInterface(__uuidof(ID3D11Texture2D), (void**)&frame);
    res->Release();
    if (SUCCEEDED(hr) && frame) {
        D3D11_TEXTURE2D_DESC td;
        frame->GetDesc(&td);
        if (EnsureCapTex((int)td.Width, (int)td.Height, td.Format)) {
            g_ctx->CopyResource(g_capTex, frame);

            D3D11_MAPPED_SUBRESOURCE ms;
            if (SUCCEEDED(g_ctx->Map(g_cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &ms))) {
                ShaderCB* cb = (ShaderCB*)ms.pData;
                cb->texelX = 1.0f / (float)td.Width;
                cb->texelY = 1.0f / (float)td.Height;
                cb->toneOut = st.toneOut;
                cb->contrast = st.contrast;
                cb->gamma = st.gamma;
                cb->sharpAmount = st.sharpAmount;
                cb->sharpRadius = st.sharpRadius;
                cb->sharpThreshold = st.sharpThreshold;
                cb->sharpMode = st.sharpMode;
                cb->pad0 = 0.0f;
                cb->shadowLift = st.shadowLift;
                cb->midGain = st.midGain;
                cb->highlightCut = st.highlightCut;
                cb->shadowPivot = st.shadowPivot;
                cb->highlightPivot = st.highlightPivot;
                cb->vignette = st.vignette;
                cb->ca = st.ca;
                cb->keystoneX = st.keystoneX;
                cb->keystoneY = st.keystoneY;
                cb->denoise = st.denoise;
                cb->colorTemp = st.colorTemp;
                cb->saturation = st.saturation;
                cb->sharpBoost = st.sharpBoost;
                cb->zoom = st.zoom;
                cb->pad1 = 0.0f;
                g_ctx->Unmap(g_cb, 0);
            }

            D3D11_VIEWPORT vp = { 0, 0, (float)g_scW, (float)g_scH, 0.0f, 1.0f };
            g_ctx->RSSetViewports(1, &vp);
            g_ctx->OMSetRenderTargets(1, &g_rtv, NULL);
            g_ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            g_ctx->VSSetShader(g_vs, NULL, 0);
            g_ctx->PSSetShader(g_ps, NULL, 0);
            g_ctx->PSSetConstantBuffers(0, 1, &g_cb);
            g_ctx->PSSetShaderResources(0, 1, &g_capSrv);
            g_ctx->PSSetSamplers(0, 1, &g_samp);
            g_ctx->Draw(3, 0);

            ID3D11ShaderResourceView* nullSrv = NULL;
            g_ctx->PSSetShaderResources(0, 1, &nullSrv);
        }
        frame->Release();
    }
    g_dup->ReleaseFrame();

    hr = g_sc->Present(1, 0);
    if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET) {
        Log("Present device lost 0x%08X -> reinit", hr);
        g_needReinit = true;
        PublishStatus(STATUS_ERROR, 0);
        return;
    }
    g_drewOnce = true;
    PublishStatus(STATUS_ACTIVE, 1);
}

static LRESULT CALLBACK WndProc(HWND h, UINT msg, WPARAM wp, LPARAM lp) {
    switch (msg) {
    case WM_DISPLAYCHANGE:
        Log("WM_DISPLAYCHANGE -> reinit");
        g_needReinit = true;
        return 0;
    case WM_CLOSE:
        g_running = false;
        PostQuitMessage(0);
        return 0;
    case WM_DESTROY:
        g_running = false;
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(h, msg, wp, lp);
}

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, LPWSTR, int) {
    HANDLE mtx = CreateMutexW(NULL, TRUE, L"Local\\NanoQControlEngine_v1");
    if (GetLastError() == ERROR_ALREADY_EXISTS) {
        if (mtx) CloseHandle(mtx);
        return 0;
    }

    // Optional: engine is normally launched by NanoQControl UI and receives the
    // shared-memory name through the parent. We also support a self-contained
    // launch with no UI by opening the shared mapping directly.
    wcscpy(g_logPath, L"");
    wchar_t exePath[MAX_PATH] = L"";
    GetModuleFileNameW(NULL, exePath, MAX_PATH);
    wchar_t* slash = wcsrchr(exePath, L'\\');
    if (slash) {
        *(slash + 1) = 0;
        wcscat(exePath, L"NanoQControl.log");
        wcscpy(g_logPath, exePath);
    }

    // The shared mapping is owned by the NanoQControl UI process, but the engine
    // can also be started first: open an existing mapping if available, and
    // if there is none, create a zeroed one so the UI can attach later.
    g_mapFile = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, SHM_NAME);
    if (!g_mapFile) {
        g_mapFile = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE,
            0, sizeof(ControlState), SHM_NAME);
    }
    if (g_mapFile) {
        g_shared = (ControlState*)MapViewOfFile(g_mapFile, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(ControlState));
        if (g_shared) g_hasShared = true;
    }
    if (!g_hasShared) {
        Log("Engine started without shared state; it will idle until NanoQControl UI attaches.");
    }

    WNDCLASSEXW wc = {};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = WndProc;
    wc.hInstance = hInst;
    wc.lpszClassName = L"NanoQControlOverlayClass";
    wc.hCursor = LoadCursor(NULL, IDC_ARROW);
    RegisterClassExW(&wc);

    DWORD ex = WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
    g_hwnd = CreateWindowExW(ex, wc.lpszClassName, L"NanoQControlOverlay",
        WS_POPUP, 0, 0, 1, 1, NULL, NULL, hInst, NULL);
    if (!g_hwnd) return 1;
    SetLayeredWindowAttributes(g_hwnd, 0, 255, LWA_ALPHA);
    // Start hidden; RenderOneFrame shows it only while tone curve is non-neutral.
    g_winHidden = true;
    g_winRect.left = g_winRect.top = g_winRect.right = g_winRect.bottom = 0;

    g_needReinit = true;
    DWORD lastRetry = 0;
    MSG msg;

    while (g_running) {
        while (PeekMessageW(&msg, NULL, 0, 0, PM_REMOVE)) {
            if (msg.message == WM_QUIT) { g_running = false; break; }
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        if (!g_running) break;

        // Let the UI ask the engine to quit.
        {
            ControlState q;
            if (ReadControl(&q) && q.shutdown != 0) { g_running = false; break; }
        }

        if (g_needReinit || !g_dup) {
            DWORD now = GetTickCount();
            if (now - lastRetry >= 2000 || g_needReinit) {
                lastRetry = now;
                g_needReinit = false;
                if (!InitD3DAndDuplication()) {
                    PublishStatus(STATUS_WAITING, 0);
                    Sleep(800);
                    continue;
                }
            } else {
                Sleep(100);
                continue;
            }
        }

        RenderOneFrame();
    }

    ReleaseD3D();
    if (g_shared) UnmapViewOfFile(g_shared);
    if (g_mapFile) CloseHandle(g_mapFile);
    DestroyWindow(g_hwnd);
    if (mtx) CloseHandle(mtx);
    return 0;
}
