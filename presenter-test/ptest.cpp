// Out-of-game test of FwNative's re-warp presenter. Nothing here takes the foreground, shows a window or injects input:
// the window is never shown, the mouse is LI_BACKEND_SYNTHETIC + LiDebugPush.
//
// A "game" thread renders a position-coded scene on the immediate context in many small steps per frame, runs the
// single-warp render event, blits the result to the back buffer, draws a HUD rectangle, reads the back buffer back
// and presents. FwNative's presenter runs next to it.
//
// Usage (from this folder, absolute paths): ptest.exe <FwNative.dll> <folder with nvngx_latewarp.dll> [quick|full|dlss|dbg|pace|cost|nextmove|light]
// "cost" is a measurement, not a test (no PASS / FAIL): see costMode. "nextmove": movement mode 2 (FwSetNextMove) alone.
// Phases 0-6: the presenter with the old HUD method (no render event 2). 7: movement warp. 8: exact HUD (event 2). 9: fallbacks.
// 10: event 2 across stop/start, tuning 23, translation with late.enable = 0. 11: pacing (shown rate and spacing against
// the target at several game rates; also alone as "ptest ... pace"). 12: final-blit calibration ("calib"). 13: another
// layer's swap chain on its own device, as NVIDIA Smooth Motion ("layer"). 14: screen-effect overlay (FwOverlay, 0.6.6): screen-fixed
// effects drawn after the warp stay fixed on extra frames while the scene under them is re-warped ("overlay" runs it alone).
#define NOMINMAX
#include <windows.h>
#include <d3d11_1.h>
#include <dxgi1_5.h>
#include <d3dcompiler.h>
#include <DirectXMath.h>
#include <DirectXPackedVector.h>
#include <wrl/client.h>
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstdint>
#include <string>
#include <vector>
#include <nvsdk_ngx.h>
#include <nvsdk_ngx_helpers.h>
#include "../native/fwshared.h"

using Microsoft::WRL::ComPtr;
using namespace DirectX;

// ---------------------------------------------------------------- FwNative
typedef void(__stdcall* RenderEventFn)(int, void*);
static int g_dmgSay = 8;
static int (*FwSetup)(const wchar_t*, const wchar_t*);
static void* (*FwGetRenderEventFunc)();
static void (*FwGetStatus)(FwStatus*);
static int (*FwFrameSize)();
static void (*FwPresenterConfigure)(int, int, int);
static int (*FwPresenterGetStats)(FwPresenterStats*);
static int (*FwPresenterSetTuning)(int, float);
static void* (*FwPresenterDebugVtable)();
static int (*FwPresenterDebugCopyLast)(void*, FwPresenterDebugInfo*);
static int (*pLiStart)(int, const wchar_t*);
static void (*pLiDebugPush)(int32_t, int32_t);
static int (*pLiTotals)(int64_t*, int64_t*, int64_t*, uint64_t*);
static int64_t (*pLiNowQpc)();
static void (*pLiRotateView)(const float*, float, float, float*);
static void (*pLiGetLast)(LiResult*);
static void (*pLiTranslateView)(float*, const float*);
static int (*FwGetLastMove)(float*, float*);
static int (*FwPresenterDebugPresents)(uint64_t, int64_t*, uint8_t*, int, uint64_t*);   // optional (newer FwNative only)
static void (*FwSetNextMove)(int, float, float, float, float) = nullptr;   // optional (movement mode 2, "nextmove")
static int (*FwHasNextMove)() = nullptr;
template <class T> static bool bind(HMODULE m, const char* n, T& f) { f = (T)GetProcAddress(m, n); if (!f) printf("missing export %s\n", n); return f != nullptr; }

// ---------------------------------------------------------------- globals
static const float kFovY = 58.7f, kNear = 0.05f, kFar = 1000.0f, kDegPerCount = 0.05f;
static const uint32_t SW = 1280, SH = 720;                 // scene (HUD-less) size
static ComPtr<ID3D11Device> g_dev;
static ComPtr<ID3D11DeviceContext> g_ctx;
static ComPtr<IDXGISwapChain1> g_sc;
static HWND g_hwnd;
static RenderEventFn g_event;
static int64_t g_qf;
static int64_t qpc() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }

static std::atomic<bool> g_quit{false};
static std::atomic<uint32_t> g_frame{0};          // game frames presented
static std::atomic<int> g_frameMs{40};
static std::atomic<int> g_shutUs{0};             // paced mode: extra time between the render event and Present (the window for extra frames is shut)
static std::atomic<int> g_frameUs{0};             // > 0: paced game (pacing phase): a present every g_frameUs microseconds on an absolute schedule,
                                                  // no Sleep(2) and no back-buffer read-back, so the game's own rate is steady
static std::atomic<int> g_liMode{1};
static std::atomic<int> g_variant{0};             // 0: back buffer = scene size, plain blit. 1: 1600x900, flipped, linear->sRGB
static std::atomic<int> g_wantResize{0};          // 1 = resize to the current variant's size
static std::atomic<int> g_resizeOk{0}, g_resizeFail{0};
static std::atomic<int> g_checkExtras{1};
static std::atomic<int> g_debugView{0};
static std::atomic<int> g_hudMode{1};
static std::atomic<int> g_useMask{1};
static std::atomic<int> g_pushDx{0}, g_pushDy{0};
static std::atomic<int> g_dump{0};
// optional: a DLSS feature evaluated by the "game" on its thread, like EFT's DLSSImporter, while the presenter runs
static bool g_dlss = false;
static NVSDK_NGX_Parameter* g_dlssCap = nullptr;
static NVSDK_NGX_Handle* g_dlssHandle = nullptr;
static ComPtr<ID3D11Texture2D> g_dlssIn, g_dlssDepth, g_dlssMv, g_dlssOut;
static std::atomic<uint32_t> g_dlssEvals{0}, g_dlssFails{0};
static std::atomic<int> g_lockTimeoutTest{0};
// movement warp + exact HUD
static std::atomic<float> g_velX{0}, g_velY{0}, g_velZ{0}, g_moveMaxMs{60};
static std::atomic<int> g_moveOn{0}, g_filterOff{1};
static std::atomic<int> g_sendEvent2{0};          // 1 = the game issues render event 2 between its final blit and its HUD
static std::atomic<float> g_lastSgMs{0};
static std::atomic<int64_t> g_offX{0}, g_offY{0};  // mouse counts subtracted before the camera angles are built (sets a known yaw / pitch)
static std::atomic<int> g_lateOff{0};             // 1 = late.enable 0: the target view comes from the harness, translation still native
static std::atomic<int> g_slowPush{0};            // n > 0: one +X count every n ms
static float g_spd[256], g_spdSent[256];          // per game frame (f & 255): speed the single warp used, speed sent
static std::atomic<float> g_blitGain{1.0f};       // brightness of the final blit: 1 normal, 0 black (fade-in), 0.3 faded
static std::atomic<int> g_blitFlip{0};            // 1 = the 1:1 final blit flips vertically (plain colours), like Unity's D3D blit
static int (*FwPresenterDebugCalib)(int*, int) = nullptr;   // optional (newer FwNative only)
static int (*FwPresenterDebugPacing)(double*, int) = nullptr;   // optional (newer FwNative only)
// In-game pacing conditions (pacing phase, "game-like" pairs): the shut time varies frame to frame by up to +-g_shutJitterUs
// (uniform), and the game's frame time by up to +-g_wanderPct % (slow random walk, as the game's 74-106 fps in a raid).
static std::atomic<int> g_shutJitterUs{0}, g_wanderPct{0};
static float g_k46 = 0;                           // tuning 46 (cost probe, seconds) for the whole run: env FW_PTEST_K46, default 0 (as before)
// What the extra frames cost the harness game's render thread (paced mode): time spent blocked inside its own D3D calls
// (Draw / Flush calls over 0.2 ms: the presenter held the context), and how late its render event came against its plan.
// The render event's own lock wait does not show this: a render thread blocked inside D3D asks for the lock only later.
static std::atomic<int64_t> g_d3dBlockQ{0}, g_evLateQ{0}; static std::atomic<uint32_t> g_d3dBlockN{0}, g_evLateN{0}, g_evFrames{0};
static std::atomic<int> g_sceneDark{0};           // 1 = the game's HUD-less picture is the scene at 5 % brightness (a night scene); blit exact
static std::atomic<uint32_t> g_diagFrom{0};       // extra frames up to this index are not checked (made before a key switch took effect)
static std::atomic<int> g_diagNoMask{0};          // tuning 29 on: the masked pixel must be warped like the rest (no mask reached the warp)
static std::atomic<int> g_skipGamePresent{0};     // 1 = the game renders (render events continue) but its Present does not reach the hook
static std::atomic<int> g_probe{0};               // 1 = only classify the centre of each captured extra frame as bright / dark (tuning 27 check)
// "nextmove" mode: moveEnable 2 with a rising moveSerial; FwSetNextMove(serial, g_nmD, frame time) right after render event 1,
// except for every g_nmEvery-th serial (never sent: that frame's extra frames must show no translation)
static std::atomic<int> g_nmOn{0}, g_nmEvery{5};
static std::atomic<int32_t> g_nmSerial{0};
static const float g_nmD[3] = {0.30f, 0.0f, -0.20f};   // world metres per game frame (|d| 0.36 m: about 11 px at the 20 m surface)
static std::atomic<uint32_t> g_nmSgOk{0}, g_nmSgBad{0}; // mode 2 single warp: no translation
// Screen-effect overlay (phase 14). The "game" draws screen-fixed effects AFTER the warp, as the plugin does from 0.6.6: its
// final blit applies out = K + (W - K) * in, and FwOverlay hands K and W to the presenter after render event 1.
// Region A inverts the picture (K = 1, W = 0: position code readable exactly, 255 - value); region B halves it towards white
// (K = 0.5, W = 1: out = 0.5 in + 0.5, read like the 50 % HUD rectangle). Elsewhere identity.
static void (__stdcall* g_ovEvent)(int, void*) = nullptr;
static std::atomic<int> g_ovOn{0};                // 1 = the game draws the overlay and sends FwOverlay
static std::atomic<int> g_ovFlipStore{0};         // 1 = the textures sent are stored upside down (flipV = 1)
static std::atomic<int> g_ovSendFail{0};          // 1 = send the "effects drawn, no overlay" marker (flipV = -1) instead
static const int OAX0 = 780, OAY0 = 150, OAX1 = 1180, OAY1 = 300;   // region A (invert)
static const int OBX0 = 780, OBY0 = 320, OBX1 = 1180, OBY1 = 440;   // region B (0.5 in + 0.5)
static bool inOvA(int x, int y) { return x >= OAX0 && x < OAX1 && y >= OAY0 && y < OAY1; }
static bool inOvB(int x, int y) { return x >= OBX0 && x < OBX1 && y >= OBY0 && y < OBY1; }

struct Counters {
    std::atomic<uint32_t> stateLeaks{0}, stateChecks{0};
    std::atomic<uint32_t> canvasBad{0}, canvasChecks{0};
    std::atomic<uint32_t> gameBad{0}, gameChecks{0};            // game frame intact before its Present
    std::atomic<uint32_t> exChecked{0}, exHudBad{0}, exHudOk{0}, exDirOk{0}, exDirBad{0}, exMaskOk{0}, exMaskBad{0}, exMoved{0};
    std::atomic<uint32_t> exHudMissing{0}, exHudPresent{0};      // hudMode 0
    std::atomic<uint32_t> dbgMaskOk{0}, dbgMaskBad{0};
    std::atomic<uint32_t> singleOk{0}, singleBad{0};
    std::atomic<uint32_t> exNoMaskOk{0}, exNoMaskBad{0}, sgNoMaskOk{0}, sgNoMaskBad{0}, sgMaskOk{0}, sgMaskBad{0};
    std::atomic<uint32_t> presentFail{0};
    std::atomic<int> rightSign{0}, downSign{0};                  // sum of signs of the measured source offset
    std::atomic<int64_t> maxErrMilli{0};
    // movement
    std::atomic<uint32_t> mvExNearOk{0}, mvExNearBad{0}, mvExFarOk{0}, mvExFarBad{0}, mvSgNearOk{0}, mvSgNearBad{0}, mvSgFarOk{0}, mvSgFarBad{0}, mvConsBad{0}, mvCons{0};
    std::atomic<int64_t> mvNearMeasMilli{0}, mvNearExpMilli{0}, mvFarMeasMilli{0}, mvFarExpMilli{0}, mvN{0}, mvMaxErrMilli{0};
    std::atomic<int> mvSign{0};
    std::atomic<int64_t> mvMaxTrueMilli{0}, mvMaxTruePermille{0};
    // exact HUD
    std::atomic<uint32_t> xM1{0}, xM0{0}, xSatOk{0}, xSatBad{0}, xMidExact{0}, xMidOff{0}, xTransOk{0}, xTransBad{0}, xTransMoved{0}, xDbgOk{0}, xDbgBad{0};
    std::atomic<int> xMidMax{0}, xTransMaxErr{0};
    std::atomic<uint32_t> xEdge{0}, xEdgeOff{0}, mvSkipped{0};
    // calibration phase: extra frames whose centre is the re-warp AND differs from what the game frame showed there
    std::atomic<uint32_t> exVisible{0};
    // LiGetLast after extra frames ran = the game frame's own result
    std::atomic<uint32_t> lastCmp{0}, lastBad{0};
    // tuning 27 check: centre of captured extra frames bright (the old, lit picture) or dark (the current dark one)
    std::atomic<uint32_t> prBright{0}, prDark{0}, prOther{0};
    // screen-effect overlay (phase 14)
    std::atomic<uint32_t> ovAOk{0}, ovABad{0}, ovBOk{0}, ovBBad{0}, ovMoved{0}, ovFlagOk{0}, ovFlagBad{0}, ovOffOk{0}, ovOffBad{0}, ovOutOk{0}, ovOutBad{0};
    std::atomic<int> ovBMaxErr{0};
    // "nextmove": centre pixel of extra frames = the re-warp with exactly the translation native reports
    std::atomic<uint32_t> nmPixOk{0}, nmPixBad{0};
} C;
static void atomicMax(std::atomic<int64_t>& a, int64_t v) { int64_t o = a.load(); while (v > o && !a.compare_exchange_weak(o, v)) {} }
static std::atomic<int> g_say{8};   // lines of detail left for the current phase
static void atomicMaxI(std::atomic<int>& a, int v) { int o = a.load(); while (v > o && !a.compare_exchange_weak(o, v)) {} }

static void fail(const char* what) { printf("  !! %s\n", what); }

// ---------------------------------------------------------------- helpers
static ComPtr<ID3D11Texture2D> makeTex(uint32_t w, uint32_t h, DXGI_FORMAT fmt, UINT bind, const void* data = nullptr, uint32_t pitch = 0,
                                       D3D11_USAGE usage = D3D11_USAGE_DEFAULT, UINT cpu = 0);
static ComPtr<ID3D11Texture2D> makeTex(uint32_t w, uint32_t h, DXGI_FORMAT fmt, UINT bind, const void* data, uint32_t pitch, D3D11_USAGE usage, UINT cpu) {
    D3D11_TEXTURE2D_DESC td{}; td.Width = w; td.Height = h; td.MipLevels = 1; td.ArraySize = 1; td.SampleDesc.Count = 1;
    td.Format = fmt; td.BindFlags = bind; td.Usage = usage; td.CPUAccessFlags = cpu;
    D3D11_SUBRESOURCE_DATA sd{data, pitch, 0};
    ComPtr<ID3D11Texture2D> t;
    HRESULT hr = g_dev->CreateTexture2D(&td, data ? &sd : nullptr, &t);
    if (FAILED(hr)) printf("CreateTexture2D %ux%u fmt %d failed 0x%08lX\n", w, h, fmt, hr);
    return t;
}
struct Readback {
    ComPtr<ID3D11Texture2D> stage; uint32_t w = 0, h = 0; DXGI_FORMAT fmt = DXGI_FORMAT_UNKNOWN; std::vector<uint8_t> px; uint32_t bpp = 4;
    bool read(ID3D11Texture2D* src) {
        D3D11_TEXTURE2D_DESC d; src->GetDesc(&d);
        if (!stage || d.Width != w || d.Height != h || d.Format != fmt) {
            w = d.Width; h = d.Height; fmt = d.Format; bpp = fmt == DXGI_FORMAT_R16G16B16A16_FLOAT ? 8 : 4;
            stage = makeTex(w, h, fmt, 0, nullptr, 0, D3D11_USAGE_STAGING, D3D11_CPU_ACCESS_READ);
            px.resize(size_t(w) * h * bpp);
        }
        g_ctx->CopyResource(stage.Get(), src);
        D3D11_MAPPED_SUBRESOURCE m{};
        if (FAILED(g_ctx->Map(stage.Get(), 0, D3D11_MAP_READ, 0, &m))) return false;
        for (uint32_t y = 0; y < h; y++) memcpy(&px[size_t(y) * w * bpp], (const uint8_t*)m.pData + size_t(y) * m.RowPitch, size_t(w) * bpp);
        g_ctx->Unmap(stage.Get(), 0);
        return true;
    }
    const uint8_t* at(int x, int y) const { return &px[(size_t(y) * w + x) * bpp]; }
};
// scene encoding: R = x & 255, G = y & 255, B = (x >> 8) | ((y >> 8) << 4), all /255 (survives half -> unorm8 exactly)
static void decode(const uint8_t* p, int& x, int& y) { x = p[0] | ((p[2] & 15) << 8); y = p[1] | ((p[2] >> 4) << 8); }
static void hudColour(uint32_t frame, uint8_t c[4]) { c[0] = uint8_t(frame & 255); c[1] = uint8_t(((frame >> 8) & 63) | 0x40); c[2] = 200; c[3] = 255; }
// HUD rectangle and mask rectangle in scene pixels
static const int HX0 = 100, HY0 = 60, HX1 = 300, HY1 = 100;
static const int MX0 = 900, MY0 = 500, MX1 = 1100, MY1 = 680;
// second and third HUD rectangle: opaque with a saturated channel (blue = 255), and white at 50 % alpha
static const int SX0 = 360, SY0 = 60, SX1 = 500, SY1 = 100;
static const int TX0 = 540, TY0 = 60, TX1 = 700, TY1 = 100;
// a NEAR surface (3 m) in the scene; everything else is 20 m away
static const int NX0 = 150, NY0 = 300, NX1 = 450, NY1 = 600;
static const float kFarZ = 20.0f, kNearZ = 3.0f;
static float clipDepth(float z);

static void projMatrix(float* m, float aspect) {   // Unity GL.GetGPUProjectionMatrix layout, reversed Z, no Y flip; memory index = col * 4 + row
    memset(m, 0, 64);
    float f = 1.0f / tanf(XMConvertToRadians(kFovY) * 0.5f);
    float A = kNear / (kFar - kNear), B = kNear * kFar / (kFar - kNear);
    m[0] = f / aspect; m[5] = f; m[10] = A; m[14] = B; m[11] = -1;
}
static float clipDepth(float z) { float A = kNear / (kFar - kNear), B = kNear * kFar / (kFar - kNear); return (A * -z + B) / z; }
// Source pixel that should appear at output pixel (ox, oy) when the frame rendered with `ren` is warped to `tgt`.
static void expectedSource(const float* ren, const float* tgt, const float* proj, float depth, double ox, double oy, double& sx, double& sy) {
    XMMATRIX VPr = XMLoadFloat4x4((const XMFLOAT4X4*)ren) * XMLoadFloat4x4((const XMFLOAT4X4*)proj);
    XMMATRIX VPt = XMLoadFloat4x4((const XMFLOAT4X4*)tgt) * XMLoadFloat4x4((const XMFLOAT4X4*)proj);
    XMMATRIX M = XMMatrixInverse(nullptr, VPr) * VPt;   // rendered clip -> target clip (row vectors)
    // `depth` is the device depth of the SOURCE pixel (what the rendered frame's depth buffer holds). Each source pixel is
    // mapped forward like a true re-render would move it; solve for the source that lands on (ox, oy).
    sx = ox; sy = oy;
    for (int it = 0; it < 12; it++) {
        float nx = float((sx + 0.5) / SW * 2 - 1), ny = float((1 - (sy + 0.5) / SH) * 2 - 1);
        XMFLOAT4 o; XMStoreFloat4(&o, XMVector4Transform(XMVectorSet(nx, ny, depth, 1), M));
        double tx = (o.x / o.w * 0.5 + 0.5) * SW - 0.5, ty = (1 - (o.y / o.w * 0.5 + 0.5)) * SH - 0.5;
        sx += ox - tx; sy += oy - ty;
    }
}
struct MoveErr { double ex, ey, eTrue, shift; bool ok, usable; };
// A pixel of a translated warp against a TRUE re-render at p + d. Tolerance 2 px + 10 % of the shift: the runtime's
// parallax is measurably approximate without a rotation (about 6 % short of the true shift when the camera moves 0.2 m
// towards a surface 3 m away), and within 0.6 px with one. A wrong sign, a transposed matrix or a missing translation
// is off by the whole shift (30 to 100 px here).
static MoveErr movePoint(int qx, int qy, const float* ren, float yaw, float pitch, const float* d, const float* proj, float depth, int ox, int oy);
// Target view for the tests, built WITHOUT LiTranslateView: rotate (LiRotateView), then put the camera at p + d by
// editing the camera-to-world matrix and inverting it again.
static void buildTarget(const float* ren, float yaw, float pitch, const float* d, float* out) {
    pLiRotateView(ren, yaw, pitch, out);
    if (!d || (d[0] == 0 && d[1] == 0 && d[2] == 0)) return;
    XMFLOAT4X4 c2w; XMStoreFloat4x4(&c2w, XMMatrixInverse(nullptr, XMLoadFloat4x4((const XMFLOAT4X4*)out)));
    c2w._41 += d[0]; c2w._42 += d[1]; c2w._43 += d[2];
    XMStoreFloat4x4((XMFLOAT4X4*)out, XMMatrixInverse(nullptr, XMLoadFloat4x4(&c2w)));
}
static MoveErr movePoint(int qx, int qy, const float* ren, float yaw, float pitch, const float* d, const float* proj, float depth, int ox, int oy) {
    MoveErr m{};
    float tgt[16]; buildTarget(ren, yaw, pitch, d, tgt);
    expectedSource(ren, tgt, proj, depth, ox, oy, m.ex, m.ey);
    m.eTrue = std::max(fabs(qx - m.ex), fabs(qy - m.ey));
    m.shift = std::max(fabs(m.ex - ox), fabs(m.ey - oy));
    // usable: the source is well inside its own surface (a large late turn can move the sample point off the near
    // rectangle or into the hole next to it) and away from the screen edge, where the runtime fills in the un-warped picture
    bool inNear = m.ex >= NX0 + 16 && m.ex < NX1 - 16 && m.ey >= NY0 + 16 && m.ey < NY1 - 16;
    bool offNear = m.ex < NX0 - 16 || m.ex >= NX1 + 16 || m.ey < NY0 - 16 || m.ey >= NY1 + 16;
    bool nearSurface = fabs(depth - clipDepth(kNearZ)) < 1e-6;
    double wx = m.ex - 256.0 * floor(m.ex / 256.0), wy = m.ey - 256.0 * floor(m.ey / 256.0); bool nearWrap = wx < 6 || wx > 250 || wy < 6 || wy > 250;   // texture wrap lines, as in the centre check
    m.usable = (nearSurface ? inNear : offNear) && m.ex >= 32 && m.ex < SW - 32 && m.ey >= 32 && m.ey < SH - 32 && !nearWrap;
    if (!m.usable) { C.mvSkipped++; m.ok = true; return m; }
    atomicMax(C.mvMaxTrueMilli, int64_t(m.eTrue * 1000));
    if (m.shift > 10) atomicMax(C.mvMaxTruePermille, int64_t(m.eTrue / m.shift * 1000));
    m.ok = m.eTrue <= 2.0 + 0.10 * m.shift;
    return m;
}
// LiTranslateView against views built directly at p + d, random rotations, both handedness conventions. Returns the max abs error.
static double mathCheck() {
    double worst = 0; uint32_t seed = 12345;
    auto rnd = [&](float lo, float hi) { seed = seed * 1664525u + 1013904223u; return lo + (hi - lo) * ((seed >> 8) & 0xFFFF) / 65535.0f; };
    for (int i = 0; i < 2000; i++) {
        XMMATRIX R = XMMatrixRotationRollPitchYaw(rnd(-1.5f, 1.5f), rnd(-3.1f, 3.1f), rnd(-0.6f, 0.6f));
        float p[3] = {rnd(-300, 300), rnd(-50, 50), rnd(-300, 300)}, d[3] = {rnd(-0.5f, 0.5f), rnd(-0.5f, 0.5f), rnd(-0.5f, 0.5f)};
        XMMATRIX flip = (i & 1) ? XMMatrixScaling(1, 1, -1) : XMMatrixIdentity();   // Unity's worldToCameraMatrix: view space looks down -Z
        XMFLOAT4X4 v0, v1;
        XMStoreFloat4x4(&v0, XMMatrixInverse(nullptr, R * XMMatrixTranslation(p[0], p[1], p[2])) * flip);
        XMStoreFloat4x4(&v1, XMMatrixInverse(nullptr, R * XMMatrixTranslation(p[0] + d[0], p[1] + d[1], p[2] + d[2])) * flip);
        pLiTranslateView((float*)&v0, d);
        for (int k = 0; k < 16; k++) worst = std::max(worst, (double)fabs(((float*)&v0)[k] - ((float*)&v1)[k]));
    }
    return worst;
}

// ---------------------------------------------------------------- shaders of the "game"
static const char kGameHlsl[] = R"(
cbuffer C : register(b0) { float4 rect; float4 colour; int xform; int flip; int ovOn; int pad; };
Texture2D t0 : register(t0); Texture2D tK : register(t1); Texture2D tW : register(t2); SamplerState s0 : register(s0);
struct V { float4 p : SV_Position; float2 uv : TEXCOORD0; };
V vs(float2 q : POSITION) { V o; o.uv = q; o.p = float4(lerp(rect.x, rect.z, q.x), lerp(rect.y, rect.w, q.y), 0, 1); return o; }
float4 psSolid(V i) : SV_Target { return colour; }
float3 toSrgb(float3 c) { return lerp(c * 12.92, 1.055 * pow(max(c, 1e-8), 1 / 2.4) - 0.055, step(0.0031308, c)); }
float4 psBlit(V i) : SV_Target {
    float2 uv = flip ? float2(i.uv.x, 1 - i.uv.y) : i.uv;
    float3 c = saturate(t0.SampleLevel(s0, uv, 0).rgb);
    if (ovOn) { float3 k = tK.SampleLevel(s0, uv, 0).rgb, w = tW.SampleLevel(s0, uv, 0).rgb; c = saturate(k + (w - k) * c); }   // screen effects after the warp
    if (xform == 1) c = toSrgb(c);
    return float4(c * colour.a, 1);   // colour.a: brightness of the final frame (1; a fade below 1, black at 0)
}
)";
struct GameCB { float rect[4]; float colour[4]; int xform, flip, ovOn, pad; };

struct Game {
    ComPtr<ID3D11VertexShader> vs; ComPtr<ID3D11PixelShader> psSolid, psBlit; ComPtr<ID3D11InputLayout> il; ComPtr<ID3D11Buffer> vb, cb;
    ComPtr<ID3D11BlendState> blend, alphaBlend; ComPtr<ID3D11RasterizerState> rs, rsNoScissor; ComPtr<ID3D11DepthStencilState> dss; ComPtr<ID3D11SamplerState> samp, sampLin;
    ComPtr<ID3D11Texture2D> canvas, dummy, sceneStatic, sceneDark, color, depthStatic, depth, output, maskStatic, mask, garbageColor, garbageDepth, garbageMask, capture;
    ComPtr<ID3D11RenderTargetView> canvasRtv, bbRtv; ComPtr<ID3D11ShaderResourceView> dummySrv, outputSrv;
    ComPtr<ID3D11Texture2D> ovK, ovW, ovKf, ovWf; ComPtr<ID3D11ShaderResourceView> ovKSrv, ovWSrv;   // screen-effect overlay (phase 14); *f = stored upside down
    uint32_t bbW = SW, bbH = SH;
    Readback rbBB, rbOut, rbCanvas, rbCap;
    float depthValue = 0, depthNear = 0;

    bool init() {
        ComPtr<ID3DBlob> v, p1, p2, err;
        if (FAILED(D3DCompile(kGameHlsl, sizeof(kGameHlsl) - 1, "game", nullptr, nullptr, "vs", "vs_5_0", 0, 0, &v, &err)) ||
            FAILED(D3DCompile(kGameHlsl, sizeof(kGameHlsl) - 1, "game", nullptr, nullptr, "psSolid", "ps_5_0", 0, 0, &p1, &err)) ||
            FAILED(D3DCompile(kGameHlsl, sizeof(kGameHlsl) - 1, "game", nullptr, nullptr, "psBlit", "ps_5_0", 0, 0, &p2, &err))) {
            printf("game shader compile failed: %s\n", err ? (const char*)err->GetBufferPointer() : ""); return false;
        }
        g_dev->CreateVertexShader(v->GetBufferPointer(), v->GetBufferSize(), nullptr, &vs);
        g_dev->CreatePixelShader(p1->GetBufferPointer(), p1->GetBufferSize(), nullptr, &psSolid);
        g_dev->CreatePixelShader(p2->GetBufferPointer(), p2->GetBufferSize(), nullptr, &psBlit);
        D3D11_INPUT_ELEMENT_DESC ied{"POSITION", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 0, D3D11_INPUT_PER_VERTEX_DATA, 0};
        g_dev->CreateInputLayout(&ied, 1, v->GetBufferPointer(), v->GetBufferSize(), &il);
        float quad[8] = {0, 0, 1, 0, 0, 1, 1, 1};
        D3D11_BUFFER_DESC bd{}; bd.ByteWidth = sizeof(quad); bd.BindFlags = D3D11_BIND_VERTEX_BUFFER; D3D11_SUBRESOURCE_DATA sd{quad};
        g_dev->CreateBuffer(&bd, &sd, &vb);
        bd = {}; bd.ByteWidth = sizeof(GameCB); bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER; bd.Usage = D3D11_USAGE_DYNAMIC; bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        g_dev->CreateBuffer(&bd, nullptr, &cb);
        D3D11_BLEND_DESC bl{}; bl.RenderTarget[0].RenderTargetWriteMask = 0xF; g_dev->CreateBlendState(&bl, &blend);
        bl.RenderTarget[0].BlendEnable = TRUE; bl.RenderTarget[0].SrcBlend = D3D11_BLEND_SRC_ALPHA; bl.RenderTarget[0].DestBlend = D3D11_BLEND_INV_SRC_ALPHA;
        bl.RenderTarget[0].BlendOp = D3D11_BLEND_OP_ADD; bl.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ONE; bl.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
        bl.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP_ADD; g_dev->CreateBlendState(&bl, &alphaBlend);
        D3D11_RASTERIZER_DESC rd{}; rd.FillMode = D3D11_FILL_SOLID; rd.CullMode = D3D11_CULL_NONE; rd.ScissorEnable = TRUE; rd.DepthClipEnable = TRUE;
        g_dev->CreateRasterizerState(&rd, &rs); rd.ScissorEnable = FALSE; g_dev->CreateRasterizerState(&rd, &rsNoScissor);
        D3D11_DEPTH_STENCIL_DESC dd{}; dd.DepthEnable = FALSE; dd.StencilEnable = FALSE; g_dev->CreateDepthStencilState(&dd, &dss);
        D3D11_SAMPLER_DESC sm{}; sm.Filter = D3D11_FILTER_MIN_MAG_MIP_POINT; sm.AddressU = sm.AddressV = sm.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP; sm.MaxLOD = D3D11_FLOAT32_MAX;
        g_dev->CreateSamplerState(&sm, &samp); sm.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT; g_dev->CreateSamplerState(&sm, &sampLin);

        canvas = makeTex(256, 16, DXGI_FORMAT_R8G8B8A8_UNORM, D3D11_BIND_RENDER_TARGET);
        g_dev->CreateRenderTargetView(canvas.Get(), nullptr, &canvasRtv);
        uint32_t white = 0xFFFFFFFF;
        dummy = makeTex(1, 1, DXGI_FORMAT_R8G8B8A8_UNORM, D3D11_BIND_SHADER_RESOURCE, &white, 4);
        g_dev->CreateShaderResourceView(dummy.Get(), nullptr, &dummySrv);

        std::vector<uint16_t> sc(size_t(SW) * SH * 4);
        for (uint32_t y = 0; y < SH; y++) for (uint32_t x = 0; x < SW; x++) {
            uint16_t* h = &sc[(size_t(y) * SW + x) * 4];
            h[0] = PackedVector::XMConvertFloatToHalf((x & 255) / 255.0f); h[1] = PackedVector::XMConvertFloatToHalf((y & 255) / 255.0f);
            h[2] = PackedVector::XMConvertFloatToHalf(float((x >> 8) | ((y >> 8) << 4)) / 255.0f); h[3] = PackedVector::XMConvertFloatToHalf(1.0f);
        }
        sceneStatic = makeTex(SW, SH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE, sc.data(), SW * 8);
        {   std::vector<uint16_t> dk(sc.size());
            for (size_t i = 0; i < sc.size(); i++) dk[i] = (i & 3) == 3 ? sc[i] : PackedVector::XMConvertFloatToHalf(PackedVector::XMConvertHalfToFloat(sc[i]) * 0.05f);
            sceneDark = makeTex(SW, SH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE, dk.data(), SW * 8); }
        color = makeTex(SW, SH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET);
        for (auto& v16 : sc) v16 = PackedVector::XMConvertFloatToHalf(0.77f);
        garbageColor = makeTex(SW, SH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE, sc.data(), SW * 8);
        // surface 20 m in front of a Unity camera (view z = -20), reversed Z
        depthValue = clipDepth(kFarZ); depthNear = clipDepth(kNearZ);
        std::vector<float> dp(size_t(SW) * SH, depthValue);
        for (int y = NY0; y < NY1; y++) for (int x = NX0; x < NX1; x++) dp[size_t(y) * SW + x] = depthNear;   // depth variation for the movement warp
        depthStatic = makeTex(SW, SH, DXGI_FORMAT_R32_FLOAT, D3D11_BIND_SHADER_RESOURCE, dp.data(), SW * 4);
        depth = makeTex(SW, SH, DXGI_FORMAT_R32_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET);
        for (auto& f : dp) f = 0.5f;
        garbageDepth = makeTex(SW, SH, DXGI_FORMAT_R32_FLOAT, D3D11_BIND_SHADER_RESOURCE, dp.data(), SW * 4);
        output = makeTex(SW, SH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS);
        g_dev->CreateShaderResourceView(output.Get(), nullptr, &outputSrv);
        std::vector<uint8_t> mk(size_t(SW) * SH, 0);
        for (int y = MY0; y < MY1; y++) for (int x = MX0; x < MX1; x++) mk[size_t(y) * SW + x] = 255;
        maskStatic = makeTex(SW, SH, DXGI_FORMAT_R8_UNORM, D3D11_BIND_SHADER_RESOURCE, mk.data(), SW);
        mask = makeTex(SW, SH, DXGI_FORMAT_R8_UNORM, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET);
        std::fill(mk.begin(), mk.end(), uint8_t(255));
        garbageMask = makeTex(SW, SH, DXGI_FORMAT_R8_UNORM, D3D11_BIND_SHADER_RESOURCE, mk.data(), SW);
        {   // screen-effect overlay: K (effects on black) and W (effects on white), and the same stored upside down
            std::vector<uint16_t> k(size_t(SW) * SH * 4), w(k.size()), kf(k.size()), wf(k.size());
            uint16_t h0 = PackedVector::XMConvertFloatToHalf(0.0f), h1 = PackedVector::XMConvertFloatToHalf(1.0f), hh = PackedVector::XMConvertFloatToHalf(0.5f);
            for (uint32_t y = 0; y < SH; y++) for (uint32_t x = 0; x < SW; x++) {
                uint16_t kv = h0, wv = h1;
                if (inOvA(int(x), int(y))) { kv = h1; wv = h0; } else if (inOvB(int(x), int(y))) { kv = hh; wv = h1; }
                for (int c = 0; c < 4; c++) {
                    k[(size_t(y) * SW + x) * 4 + c] = c == 3 ? h1 : kv; w[(size_t(y) * SW + x) * 4 + c] = c == 3 ? h1 : wv;
                    kf[(size_t(SH - 1 - y) * SW + x) * 4 + c] = c == 3 ? h1 : kv; wf[(size_t(SH - 1 - y) * SW + x) * 4 + c] = c == 3 ? h1 : wv;
                }
            }
            ovK = makeTex(SW, SH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE, k.data(), SW * 8);
            ovW = makeTex(SW, SH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE, w.data(), SW * 8);
            ovKf = makeTex(SW, SH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE, kf.data(), SW * 8);
            ovWf = makeTex(SW, SH, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE, wf.data(), SW * 8);
            if (ovK) g_dev->CreateShaderResourceView(ovK.Get(), nullptr, &ovKSrv);
            if (ovW) g_dev->CreateShaderResourceView(ovW.Get(), nullptr, &ovWSrv);
        }
        return vs && psSolid && psBlit && il && canvas && sceneStatic && color && depth && output && mask && ovKSrv && ovWSrv && ovKf && ovWf;
    }
    bool makeBackbufferView() {
        ComPtr<ID3D11Texture2D> bb;
        if (FAILED(g_sc->GetBuffer(0, IID_PPV_ARGS(&bb)))) return false;
        D3D11_TEXTURE2D_DESC d; bb->GetDesc(&d); bbW = d.Width; bbH = d.Height;
        capture = makeTex(bbW, bbH, d.Format, D3D11_BIND_SHADER_RESOURCE);
        return SUCCEEDED(g_dev->CreateRenderTargetView(bb.Get(), nullptr, &bbRtv));
    }
    void setCB(float x0, float y0, float x1, float y1, float r, float g, float b, int xform = 0, int flip = 0, float alpha = 1, int ovOn = 0) {
        D3D11_MAPPED_SUBRESOURCE m{};
        if (SUCCEEDED(g_ctx->Map(cb.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &m))) {
            GameCB c{{x0, y0, x1, y1}, {r, g, b, alpha}, xform, flip, ovOn, 0};
            memcpy(m.pData, &c, sizeof(c)); g_ctx->Unmap(cb.Get(), 0);
        }
    }
    // The state the "game" expects to stay bound while it works through a frame.
    static constexpr float kBlendFactor[4] = {0.1f, 0.2f, 0.3f, 0.4f};
    void bindGameState() {
        UINT stride = 8, off = 0;
        g_ctx->IASetInputLayout(il.Get());
        g_ctx->IASetVertexBuffers(0, 1, vb.GetAddressOf(), &stride, &off);
        g_ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        g_ctx->VSSetShader(vs.Get(), nullptr, 0);
        g_ctx->PSSetShader(psSolid.Get(), nullptr, 0);
        g_ctx->VSSetConstantBuffers(0, 1, cb.GetAddressOf());
        g_ctx->PSSetConstantBuffers(0, 1, cb.GetAddressOf());
        g_ctx->PSSetShaderResources(3, 1, dummySrv.GetAddressOf());
        g_ctx->PSSetSamplers(2, 1, samp.GetAddressOf());
        ID3D11SamplerState* ns = nullptr; g_ctx->PSSetSamplers(0, 1, &ns);
        g_ctx->CSSetShader(nullptr, nullptr, 0);
        g_ctx->OMSetBlendState(blend.Get(), kBlendFactor, 0x0F0F0F0F);
        g_ctx->OMSetDepthStencilState(dss.Get(), 0x5A);
        g_ctx->RSSetState(rs.Get());
        D3D11_RECT sr{0, 0, 256, 16}; g_ctx->RSSetScissorRects(1, &sr);
        D3D11_VIEWPORT vp{0, 0, 256, 16, 0, 1}; g_ctx->RSSetViewports(1, &vp);
        g_ctx->OMSetRenderTargets(1, canvasRtv.GetAddressOf(), nullptr);
    }
    int lastBad = 0;
    bool gameStateIntact() {
        bool ok = true; lastBad = 0;
        #define CHK(n, e) if (!(e)) { ok = false; lastBad |= 1 << n; }
        ComPtr<ID3D11InputLayout> a; g_ctx->IAGetInputLayout(&a); CHK(0, a == il);
        ComPtr<ID3D11Buffer> b; UINT st = 0, of = 0; g_ctx->IAGetVertexBuffers(0, 1, &b, &st, &of); CHK(1, b == vb && st == 8);
        D3D11_PRIMITIVE_TOPOLOGY tp; g_ctx->IAGetPrimitiveTopology(&tp); CHK(2, tp == D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        ComPtr<ID3D11VertexShader> v; g_ctx->VSGetShader(&v, nullptr, nullptr); CHK(3, v == vs);
        ComPtr<ID3D11PixelShader> p; g_ctx->PSGetShader(&p, nullptr, nullptr); CHK(4, p == psSolid);
        ComPtr<ID3D11Buffer> c1, c2; g_ctx->VSGetConstantBuffers(0, 1, &c1); g_ctx->PSGetConstantBuffers(0, 1, &c2); CHK(5, c1 == cb && c2 == cb);
        ComPtr<ID3D11ShaderResourceView> s[4]; g_ctx->PSGetShaderResources(0, 4, s[0].GetAddressOf()); CHK(6, s[3] == dummySrv && !s[0] && !s[1] && !s[2]);
        ComPtr<ID3D11SamplerState> sm[3]; g_ctx->PSGetSamplers(0, 3, sm[0].GetAddressOf()); CHK(7, sm[2] == samp && !sm[0]);
        ComPtr<ID3D11BlendState> bs; float bf[4]; UINT smask; g_ctx->OMGetBlendState(&bs, bf, &smask);
        CHK(8, bs == blend && smask == 0x0F0F0F0F && memcmp(bf, kBlendFactor, 16) == 0);
        ComPtr<ID3D11DepthStencilState> ds; UINT ref; g_ctx->OMGetDepthStencilState(&ds, &ref); CHK(9, ds == dss && ref == 0x5A);
        ComPtr<ID3D11RasterizerState> r; g_ctx->RSGetState(&r); CHK(10, r == rs);
        UINT n = 1; D3D11_RECT sr{}; g_ctx->RSGetScissorRects(&n, &sr); CHK(11, n == 1 && sr.right == 256 && sr.bottom == 16);
        n = 1; D3D11_VIEWPORT vp{}; g_ctx->RSGetViewports(&n, &vp); CHK(12, n == 1 && vp.Width == 256 && vp.Height == 16);
        ComPtr<ID3D11RenderTargetView> rt; ComPtr<ID3D11DepthStencilView> dsv; g_ctx->OMGetRenderTargets(1, &rt, &dsv); CHK(13, rt == canvasRtv && !dsv);
        ComPtr<ID3D11ComputeShader> cs; g_ctx->CSGetShader(&cs, nullptr, nullptr); CHK(14, !cs);
        ComPtr<ID3D11UnorderedAccessView> u; g_ctx->CSGetUnorderedAccessViews(0, 1, &u); CHK(15, !u);
        return ok;
    }
};
static Game G;

struct FrameRecord { uint32_t frame; float ren[16]; float pitch; int variant; bool valid; bool mask; float vel[3]; bool filterOff; bool flip; float gain; float sgYaw, sgPitch; bool ov;
                     // "nextmove" mode (movement mode 2): presenter game-frame id of this record, the frame's serial, whether its
                     // FwSetNextMove was sent, the displacement and game time it carried
                     uint32_t pgf; bool nmMode; int32_t nmSerial; bool nmSent; float nmD[3]; float nmDt; };
static FrameRecord g_rec[256];   // by presenter gameFrames id & 255

static void dlssEvaluate() {
    if (!g_dlssCap) return;
    if (!g_dlssHandle) {
        g_dlssIn = makeTex(640, 360, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET, nullptr, 0, D3D11_USAGE_DEFAULT, 0);
        g_dlssDepth = makeTex(640, 360, DXGI_FORMAT_R32_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET, nullptr, 0, D3D11_USAGE_DEFAULT, 0);
        g_dlssMv = makeTex(640, 360, DXGI_FORMAT_R16G16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET, nullptr, 0, D3D11_USAGE_DEFAULT, 0);
        g_dlssOut = makeTex(1280, 720, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET | D3D11_BIND_UNORDERED_ACCESS, nullptr, 0, D3D11_USAGE_DEFAULT, 0);
        g_dlssCap->Set("Width", 640u); g_dlssCap->Set("Height", 360u); g_dlssCap->Set("OutWidth", 1280u); g_dlssCap->Set("OutHeight", 720u);
        g_dlssCap->Set("PerfQualityValue", 0); g_dlssCap->Set("DLSS.Feature.Create.Flags", 0x2b); g_dlssCap->Set("DLSS.Enable.Output.Subrects", 0);
        NVSDK_NGX_Result r = NVSDK_NGX_D3D11_CreateFeature(g_ctx.Get(), NVSDK_NGX_Feature_SuperSampling, g_dlssCap, &g_dlssHandle);
        printf("  DLSS CreateFeature 640x360 -> 1280x720 = 0x%08X\n", (unsigned)r);
        if (NVSDK_NGX_FAILED(r)) { g_dlssHandle = nullptr; g_dlssCap = nullptr; g_dlssFails++; return; }
    }
    NVSDK_NGX_D3D11_DLSS_Eval_Params p{};
    p.Feature.pInColor = g_dlssIn.Get(); p.Feature.pInOutput = g_dlssOut.Get(); p.pInDepth = g_dlssDepth.Get(); p.pInMotionVectors = g_dlssMv.Get();
    p.InRenderSubrectDimensions = {640, 360}; p.InMVScaleX = 1; p.InMVScaleY = 1;
    NVSDK_NGX_Result r = NGX_D3D11_EVALUATE_DLSS_EXT(g_ctx.Get(), g_dlssHandle, g_dlssCap, &p);
    g_dlssEvals++; if (NVSDK_NGX_FAILED(r)) { if (g_dlssFails++ < 3) printf("  DLSS evaluate failed 0x%08X\n", (unsigned)r); }
}

static void checkExtra(uint32_t& lastSeen) {
    FwPresenterDebugInfo info{};
    if (!FwPresenterDebugCopyLast(G.capture.Get(), &info) || info.extraIndex == lastSeen) return;
    lastSeen = info.extraIndex;
    if (info.extraIndex <= g_diagFrom.load()) return;   // made before the last key switch took effect
    if (g_probe.load()) {   // tuning 27 check: is the centre the old lit picture or the current dark one?
        if (!G.rbCap.read(G.capture.Get())) return;
        const uint8_t* p = G.rbCap.at(G.rbCap.w / 2, G.rbCap.h / 2); int m = std::max<int>(p[0], std::max<int>(p[1], p[2]));
        if (m >= 60) C.prBright++; else if (m <= 25) C.prDark++; else C.prOther++;
        return;
    }
    const FrameRecord& r = g_rec[info.gameFrame & 255];
    if (!r.valid) return;
    if (r.gain != 1.0f) return;     // black / faded final frame or dark scene (calibration phase): nothing here is meant to match
    uint32_t idNow = 0; { FwPresenterStats st{}; FwPresenterGetStats(&st); idNow = st.gameFrames; }
    if (idNow - info.gameFrame > 200) return;
    if (!G.rbCap.read(G.capture.Get())) return;
    C.exChecked++;
    const Readback& rb = G.rbCap;
    double sxs = double(rb.w) / SW, sys = double(rb.h) / SH;
    bool flip = r.variant == 1 || r.flip;
    auto px =[&](int x, int y) { int X = int((x + 0.5) * sxs), Y = int((y + 0.5) * sys); if (flip) Y = rb.h - 1 - Y; return rb.at(X, Y); };
    uint8_t hc[4]; hudColour(r.frame, hc);
    int dbg = g_debugView.load();
    if (info.hudMode != 0) { if (info.hudMethod == 1) C.xM1++; else C.xM0++; }
    if (dbg == 1 && info.hudMethod == 1) {   // exact method, coverage view: saturated opaque rectangle 1, 50 % rectangle 0.5, scene exactly 0
        bool ok = true;
        for (int y = SY0 + 4; y < SY1 - 4 && ok; y += 4) for (int x = SX0 + 4; x < SX1 - 4; x += 8) if (px(x, y)[0] < 254) { ok = false; break; }
        for (int y = TY0 + 4; y < TY1 - 4 && ok; y += 4) for (int x = TX0 + 4; x < TX1 - 4; x += 8) if (abs(int(px(x, y)[0]) - 128) > 3) { ok = false; break; }
        int black = 0, n = 0;
        for (int y = 150; y < 700; y += 37) for (int x = 20; x < 1260; x += 41) { n++; black += px(x, y)[0] == 0; }
        if (ok && black == n) C.xDbgOk++; else if (C.xDbgBad++ < 5) printf("  extra %u: exact coverage view wrong (rectangles ok %d, scene pixels at zero %d of %d)\n", info.extraIndex, ok, black, n);
        return;
    }
    if (dbg == 1) {   // HUD mask view: white inside the HUD rectangle, black in the scene
        bool ok = true;
        for (int y = HY0 + 4; y < HY1 - 4 && ok; y += 4) for (int x = HX0 + 4; x < HX1 - 4; x += 8) if (px(x, y)[0] < 250) { ok = false; break; }
        int black = 0, n = 0;
        for (int y = 150; y < 700; y += 37) for (int x = 20; x < 1260; x += 41) { n++; black += px(x, y)[0] < 5; }
        if (ok && black >= n * 97 / 100) C.dbgMaskOk++; else C.dbgMaskBad++;
        return;
    }
    if (g_dump.load() > 0) { g_dump--; const uint8_t* a = px(SW / 2, SH / 2); const uint8_t* b = px(HX0 + 9, HY0 + 9); const uint8_t* m = px(1000, 590);
        printf("  dump extra %u gf %u dx %d dy %d: centre %u,%u,%u hud %u,%u,%u (want %u,%u,%u) masked %u,%u,%u\n", info.extraIndex, info.gameFrame, info.dx, info.dy, a[0], a[1], a[2], b[0], b[1], b[2], hc[0], hc[1], hc[2], m[0], m[1], m[2]); }
    if (r.nmMode) {   // "nextmove" (movement mode 2): the centre (on the flat 20 m surface) is the re-warp with exactly the move native reports
        if (r.variant != 0 || r.pgf != info.gameFrame) return;
        float tg[16]; buildTarget(r.ren, info.yawDeg, info.pitchDeg, info.move, tg);
        float pj[16]; projMatrix(pj, float(SW) / SH);
        int cx = SW / 2, cy = SH / 2, sx, sy; decode(px(cx, cy), sx, sy);
        double ex, ey; expectedSource(r.ren, tg, pj, G.depthValue, cx, cy, ex, ey);
        if (fabs(sx - ex) <= 2 && fabs(sy - ey) <= 2) C.nmPixOk++;
        else if (C.nmPixBad++ < 5) printf("  extra %u (serial %d, next move %s): centre shows source (%d,%d), expected (%.1f,%.1f) for move %.4f,%.4f,%.4f (moveMs %.2f), late dx %d dy %d\n",
                                         info.extraIndex, r.nmSerial, r.nmSent ? "sent" : "withheld", sx, sy, ex, ey, info.move[0], info.move[1], info.move[2], info.moveMs, info.dx, info.dy);
        return;
    }
    // HUD pixels
    bool hudOk = true;
    for (int y = HY0 + 3; y < HY1 - 3 && hudOk; y += 2) for (int x = HX0 + 3; x < HX1 - 3; x += 3) {
        const uint8_t* p = px(x, y);
        if (p[0] != hc[0] || p[1] != hc[1] || p[2] != hc[2]) { hudOk = false; break; }
    }
    if (info.hudMode == 0) { if (hudOk) C.exHudPresent++; else C.exHudMissing++; }
    else if (info.hudMethod == 1) {
        // exact method. The opaque rectangle with a saturated channel must be the game's pixels exactly ...
        bool satOk = true;
        for (int y = SY0 + 3; y < SY1 - 3 && satOk; y += 2) for (int x = SX0 + 3; x < SX1 - 3; x += 3) {
            const uint8_t* p = px(x, y);
            if (p[0] != hc[0] || p[1] != hc[1] || p[2] != 255) { satOk = false; if (C.xSatBad < 5) printf("  extra %u: saturated opaque HUD pixel %u,%u,%u expected %u,%u,255\n", info.extraIndex, p[0], p[1], p[2], hc[0], hc[1]); break; }
        }
        if (satOk) C.xSatOk++; else C.xSatBad++;
        // ... the opaque MID-colour rectangle is only bounded from below by the minimum-alpha estimate: measured, not required
        int worst = 0;
        for (int y = HY0 + 3; y < HY1 - 3; y += 2) for (int x = HX0 + 3; x < HX1 - 3; x += 3) { const uint8_t* p = px(x, y); for (int c = 0; c < 3; c++) worst = std::max(worst, abs(int(p[c]) - int(hc[c]))); }
        if (worst == 0) C.xMidExact++; else C.xMidOff++;
        atomicMaxI(C.xMidMax, worst);
    }
    else if (hudOk) C.exHudOk++; else { if (C.exHudBad++ < 5) { const uint8_t* p = px(HX0 + 9, HY0 + 9); printf("  extra %u (game frame %u): HUD pixel %u,%u,%u expected %u,%u,%u\n", info.extraIndex, r.frame, p[0], p[1], p[2], hc[0], hc[1], hc[2]); } }
    if (info.overlay == (r.ov ? 1 : 0)) C.ovFlagOk++; else if (C.ovFlagBad++ < 5) printf("  extra %u: overlay composited %d, the game frame %s one\n", info.extraIndex, info.overlay, r.ov ? "had" : "did not have");
    if (r.variant != 0) return;     // position decoding needs the plain 1:1 blit
    if (dbg == 0) {   // screen-effect overlay regions (phase 14): fixed on screen, the RE-WARPED scene under them
        float dm[3] = {r.vel[0] * info.moveMs * 0.001f, r.vel[1] * info.moveMs * 0.001f, r.vel[2] * info.moveMs * 0.001f};
        if (!r.filterOff) memcpy(dm, info.move, 12);
        float tg[16]; buildTarget(r.ren, info.yawDeg, info.pitchDeg, dm, tg);
        float pj[16]; projMatrix(pj, float(SW) / SH);
        bool aOk = true, bOk = true, aAny = false, bAny = false, moved = false, offOk = true, offAny = false, outOk = true, outAny = false;
        // a source within 6 px of a multiple of 256 (either axis) is not read: blending across it gives a meaningless position
        // (the built-in warp blends neighbours and is not always within a pixel there; the low byte and the high bits disagree)
        auto nearWrap = [](double ex, double ey) { double fx = ex - 256.0 * floor(ex / 256.0), fy = ey - 256.0 * floor(ey / 256.0); return fx < 6 || fx > 250 || fy < 6 || fy > 250; };
        // A: inverted position code, exact
        static const int ptsA[4][2] = {{OAX0 + 60, OAY0 + 40}, {OAX0 + 200, OAY0 + 75}, {OAX1 - 60, OAY1 - 40}, {OAX0 + 330, OAY0 + 110}};
        for (auto& q : ptsA) {
            double ex, ey; expectedSource(r.ren, tg, pj, G.depthValue, q[0], q[1], ex, ey);
            if (ex < 32 || ex >= SW - 32 || ey < 32 || ey >= SH - 32 || nearWrap(ex, ey)) continue;
            const uint8_t* p = px(q[0], q[1]);
            uint8_t inv[3] = {uint8_t(255 - p[0]), uint8_t(255 - p[1]), uint8_t(255 - p[2])};
            int ix, iy; decode(inv, ix, iy); int nx, ny; decode(p, nx, ny);
            if (r.ov) {
                aAny = true;
                if (fabs(ix - ex) > 2 || fabs(iy - ey) > 2) { aOk = false; if (g_say-- > 0) printf("  extra %u: overlay region A pixel (%d,%d) read inverted shows source (%d,%d), expected the re-warp (%.1f,%.1f); read plain (%d,%d); late dx %d dy %d\n", info.extraIndex, q[0], q[1], ix, iy, ex, ey, nx, ny, info.dx, info.dy); }
                if (fabs(ex - q[0]) + fabs(ey - q[1]) > 6) moved = true;
            } else {   // overlay off: the same pixel is the plain re-warp, exactly as before 0.6.6
                offAny = true;
                if (fabs(nx - ex) > 2 || fabs(ny - ey) > 2) { offOk = false; if (g_say-- > 0) printf("  extra %u: overlay OFF, pixel (%d,%d) shows source (%d,%d), expected (%.1f,%.1f)\n", info.extraIndex, q[0], q[1], nx, ny, ex, ey); }
            }
        }
        // B: 0.5 in + 0.5 (low byte of the position, like the 50 %% HUD rectangle)
        if (r.ov) for (int x = OBX0 + 50; x <= OBX1 - 50; x += 75) {
            int y = (OBY0 + OBY1) / 2; const uint8_t* p = px(x, y);
            double ex, ey; expectedSource(r.ren, tg, pj, G.depthValue, x, y, ex, ey);
            double fxr = ex - 256.0 * floor(ex / 256.0), fyr = ey - 256.0 * floor(ey / 256.0);
            if (fxr < 3 || fxr > 253 || fyr < 3 || fyr > 253 || ex < 32 || ex >= SW - 32 || ey < 32 || ey >= SH - 32) continue;
            bAny = true;
            double er = fabs((2.0 * p[0] - 255.0) - fxr), eg = fabs((2.0 * p[1] - 255.0) - fyr);
            atomicMaxI(C.ovBMaxErr, int(std::max(er, eg) + 0.5));
            if (er > 4 || eg > 4) { bOk = false; if (g_say-- > 0) printf("  extra %u: overlay region B pixel (%d,%d) = %u,%u: scene part %d,%d, expected the re-warp %.1f,%.1f\n", info.extraIndex, x, y, p[0], p[1], 2 * p[0] - 255, 2 * p[1] - 255, fxr, fyr); }
        }
        // just outside both regions: the plain re-warp (the overlay must not spill)
        if (r.ov) { static const int ptsO[2][2] = {{OAX0 - 30, OAY0 + 60}, {OBX1 + 30, OBY0 + 40}};
            for (auto& q : ptsO) { double ex, ey; expectedSource(r.ren, tg, pj, G.depthValue, q[0], q[1], ex, ey);
                if (ex < 32 || ex >= SW - 32 || ey < 32 || ey >= SH - 32 || nearWrap(ex, ey)) continue;
                int nx, ny; decode(px(q[0], q[1]), nx, ny); outAny = true;
                if (fabs(nx - ex) > 2 || fabs(ny - ey) > 2) { outOk = false; if (g_say-- > 0) printf("  extra %u: pixel (%d,%d) next to the overlay shows source (%d,%d), expected (%.1f,%.1f)\n", info.extraIndex, q[0], q[1], nx, ny, ex, ey); } } }
        if (aAny) { if (aOk) C.ovAOk++; else C.ovABad++; }
        if (bAny) { if (bOk) C.ovBOk++; else C.ovBBad++; }
        if (aAny && moved) C.ovMoved++;
        if (offAny) { if (offOk) C.ovOffOk++; else C.ovOffBad++; }
        if (outAny) { if (outOk) C.ovOutOk++; else C.ovOutBad++; }
    }
    // direction and size of the shift at the screen centre
    float dmove[3] = {r.vel[0] * info.moveMs * 0.001f, r.vel[1] * info.moveMs * 0.001f, r.vel[2] * info.moveMs * 0.001f};   // what a true re-render would use
    if (!r.filterOff) memcpy(dmove, info.move, 12);   // low-pass on: only native knows the velocity it used
    float tgt[16]; buildTarget(r.ren, info.yawDeg, info.pitchDeg, dmove, tgt);
    float proj[16]; projMatrix(proj, float(SW) / SH);
    if (info.moveMs > 0) {
        if (r.filterOff) { C.mvCons++; for (int k = 0; k < 3; k++) if (fabs(info.move[k] - dmove[k]) > 1e-4 + 0.01 * fabs(dmove[k])) { if (C.mvConsBad++ < 5) printf("  extra %u: native moved %.4f,%.4f,%.4f, velocity x time says %.4f,%.4f,%.4f\n", info.extraIndex, info.move[0], info.move[1], info.move[2], dmove[0], dmove[1], dmove[2]); break; } }
        // parallax: two points on the near surface, one more on the far one (the far centre is checked below)
        static const int pts[3][3] = {{300, 450, 1}, {230, 400, 1}, {1000, 200, 0}};
        bool nearOk = true, farOk = true, nearUsed = false, farUsed = false; double nearMeas = 0, nearExp = 0;
        for (auto& q : pts) {
            int qx, qy; decode(px(q[0], q[1]), qx, qy);
            MoveErr me = movePoint(qx, qy, r.ren, info.yawDeg, info.pitchDeg, dmove, proj, q[2] ? G.depthNear : G.depthValue, q[0], q[1]); double ex = me.ex;
            if (!me.ok) { (q[2] ? nearOk : farOk) = false; if (g_say-- > 0) printf("  extra %u: %s pixel (%d,%d) shows source (%d,%d), a true re-render at p+d shows (%.1f,%.1f); move %.1f ms, late dx %d dy %d\n", info.extraIndex, q[2] ? "near" : "far", q[0], q[1], qx, qy, me.ex, me.ey, info.moveMs, info.dx, info.dy); }
            if (me.usable) (q[2] ? nearUsed : farUsed) = true;
            if (q[0] == 300) { nearMeas = qx - q[0]; nearExp = ex - q[0]; }
        }
        if (!nearOk) C.mvExNearBad++; else if (nearUsed) C.mvExNearOk++;
        if (!farOk) C.mvExFarBad++; else if (farUsed) C.mvExFarOk++;
        if (info.dx == 0 && info.dy == 0) {   // translation only: the shifts are pure parallax
            int fx, fy; decode(px(SW / 2, SH / 2), fx, fy); double fex, fey; expectedSource(r.ren, tgt, proj, G.depthValue, SW / 2, SH / 2, fex, fey);
            C.mvNearMeasMilli += int64_t(nearMeas * 1000); C.mvNearExpMilli += int64_t(nearExp * 1000);
            C.mvFarMeasMilli += int64_t((fx - int(SW / 2)) * 1000); C.mvFarExpMilli += int64_t((fex - SW / 2) * 1000); C.mvN++;
            if (fabs(nearExp) > 3) C.mvSign += (nearMeas > 0) == (nearExp > 0) ? 1 : -1;
        }
    }
    // the 50 % white rectangle: under it the RE-WARPED scene, not the game's frame (exact method only)
    if (info.hudMethod == 1 && dbg == 0) {
        bool ok = true, moved = false, any = false;
        for (int x = TX0 + 40; x <= TX1 - 40 && ok; x += 40) {
            int y = (TY0 + TY1) / 2; const uint8_t* p = px(x, y);
            double ex, ey; expectedSource(r.ren, tgt, proj, G.depthValue, x, y, ex, ey);
            double fxr = ex - 256.0 * floor(ex / 256.0), fyr = ey - 256.0 * floor(ey / 256.0);
            if (fxr < 3 || fxr > 253 || fyr < 3 || fyr > 253) continue;      // next to a wrap line of the position code
            double er = fabs((2.0 * p[0] - 255.0) - fxr), eg = fabs((2.0 * p[1] - 255.0) - fyr);
            if (ex < 32 || ex >= SW - 32 || ey < 32 || ey >= SH - 32) {      // source next to the screen edge: the runtime's edge fill, counted apart
                C.xEdge++; if (er > 4 || eg > 4) { C.xEdgeOff++; if (g_say-- > 0) printf("  extra %u: 50%% HUD pixel (%d,%d), source (%.1f,%.1f) within 32 px of the screen edge: scene part %d,%d, re-warp would be %.1f,%.1f, the un-warped pixel is %d,%d\n", info.extraIndex, x, y, ex, ey, 2 * p[0] - 255, 2 * p[1] - 255, fxr, fyr, x & 255, y & 255); }
                continue;
            }
            any = true;
            atomicMaxI(C.xTransMaxErr, int(std::max(er, eg) + 0.5));
            if (er > 4 || eg > 4) { ok = false; if (g_say-- > 0) { int bx, by; decode(px(x, TY1 + 12), bx, by); double bex, bey; expectedSource(r.ren, tgt, proj, G.depthValue, x, TY1 + 12, bex, bey);
                printf("  extra %u: 50%% HUD pixel (%d,%d) = %u,%u: scene part %d,%d, expected the re-warped scene %.1f,%.1f (source %.1f,%.1f); the plain scene pixel 12 rows below the rectangle shows source (%d,%d), expected (%.1f,%.1f); late dx %d dy %d\n",
                       info.extraIndex, x, y, p[0], p[1], 2 * p[0] - 255, 2 * p[1] - 255, fxr, fyr, ex, ey, bx, by, bex, bey, info.dx, info.dy); } }
            if (fabs(ex - x) + fabs(ey - y) > 6) moved = true;
        }
        if (any) { if (ok) C.xTransOk++; else C.xTransBad++; if (moved) C.xTransMoved++; }
    }
    int cx = SW / 2, cy = SH / 2, sx, sy; decode(px(cx, cy), sx, sy);
    double ex, ey; expectedSource(r.ren, tgt, proj, G.depthValue, cx, cy, ex, ey);
    double err = std::max(fabs(sx - ex), fabs(sy - ey));
    int64_t em = int64_t(err * 1000); int64_t old = C.maxErrMilli.load(); while (em > old && !C.maxErrMilli.compare_exchange_weak(old, em)) {}
    if (err <= 2.0 && (info.dx != 0 || info.dy != 0)) {   // re-aimed AND visibly different from the game frame's own view there
        float sgT[16]; float zero[3] = {0, 0, 0}; buildTarget(r.ren, r.sgYaw, r.sgPitch, info.moveMs > 0 ? dmove : zero, sgT);
        double gx, gy; expectedSource(r.ren, sgT, proj, G.depthValue, cx, cy, gx, gy);
        if (std::max(fabs(sx - gx), fabs(sy - gy)) > 2.0) C.exVisible++;
    }
    if (err <= 2.0) C.exDirOk++; else if (C.exDirBad++ < 5) printf("  extra %u: centre shows source (%d,%d), expected (%.1f,%.1f); late dx %d dy %d yaw %.2f pitch %.2f\n", info.extraIndex, sx, sy, ex, ey, info.dx, info.dy, info.yawDeg, info.pitchDeg);
    if (info.dx != 0 || info.dy != 0) C.exMoved++;
    if (abs(info.dx) > 20 && info.dy == 0 && fabs(r.pitch) < 1.0f) C.rightSign += ((sx - cx) > 0 ? 1 : -1) * (info.dx > 0 ? 1 : -1);
    if (abs(info.dy) > 20 && info.dx == 0) C.downSign += ((sy - cy) > 0 ? 1 : -1) * (info.dy > 0 ? 1 : -1);
    // masked pixel stays where it is
    int mx = (MX0 + MX1) / 2, my = (MY0 + MY1) / 2, qx, qy; decode(px(mx, my), qx, qy);
    if (r.mask && !g_diagNoMask.load()) {
        if (qx == mx && qy == my) C.exMaskOk++; else if (C.exMaskBad++ < 5) printf("  extra %u: masked pixel shows source (%d,%d), expected (%d,%d)\n", info.extraIndex, qx, qy, mx, my);
    } else if (info.dx != 0 || info.dy != 0) {   // null mask: that pixel must be warped like every other one
        double mxe, mye; expectedSource(r.ren, tgt, proj, G.depthValue, mx, my, mxe, mye);
        if (fabs(qx - mxe) <= 2 && fabs(qy - mye) <= 2 && (qx != mx || qy != my)) C.exNoMaskOk++;
        else if (C.exNoMaskBad++ < 5) printf("  extra %u (no mask): pixel (%d,%d) shows source (%d,%d), expected (%.1f,%.1f)\n", info.extraIndex, mx, my, qx, qy, mxe, mye);
    }
}

static DWORD WINAPI gameThread(void*) {
    FwFrame* frames = (FwFrame*)_aligned_malloc(sizeof(FwFrame) * 4, 16); int slot = 0;
    int64_t prevCx = 0, prevCy = 0; uint32_t lastExtraSeen = 0;
    G.makeBackbufferView();
    const int kSteps = 16;
    int64_t deadline = 0; double workQ = 0;    // paced mode: when the next Present is due; EMA of render event -> Present
    LiResult lastLr{}; uint32_t lastLrExtra = 0; bool lastLrValid = false;
    while (!g_quit) {
        int64_t frameStart = qpc(); int frameMs = g_frameMs.load();
        int frameUs = g_frameUs.load();
        static double wander = 0; static uint32_t rs = 12345;
        auto rnd = [&]() { rs = rs * 1664525u + 1013904223u; return (rs >> 8) / double(1u << 24); };   // 0..1
        { int wp = g_wanderPct.load(); if (wp > 0) { wander += (rnd() - 0.5) * 0.02; double lim = wp / 100.0; if (wander > lim) wander = lim; if (wander < -lim) wander = -lim; } else wander = 0; }
        if (frameUs > 0 && wander != 0) frameUs = int(frameUs * (1.0 + wander));
        int shutJit = g_shutJitterUs.load(), shutThis = g_shutUs.load();
        if (shutJit > 0) { shutThis += int((rnd() * 2 - 1) * shutJit); if (shutThis < 0) shutThis = 0; }
        int64_t periodQ = frameUs > 0 ? int64_t(frameUs) * g_qf / 1000000 : 0;
        if (frameUs > 0 && (deadline == 0 || deadline < frameStart || deadline > frameStart + 2 * periodQ)) deadline = frameStart + periodQ;
        if (frameUs <= 0) deadline = 0;
        int64_t stepsEnd = frameUs > 0 ? deadline - int64_t(workQ) : 0;   // the scene steps end so that the Present lands on the deadline
        uint32_t f = g_frame.load() + 1;
        // ---- input for this frame (what the game "consumed")
        int64_t cx = 0, cy = 0; pLiTotals(&cx, &cy, nullptr, nullptr);
        int64_t mark = pLiNowQpc();
        float yaw = float(cx - g_offX.load()) * kDegPerCount, pitch = float(cy - g_offY.load()) * kDegPerCount;
        static const float ident[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1};   // Unity worldToCameraMatrix of an unrotated camera (view space looks down -Z)
        float ren[16]; pLiRotateView(ident, yaw, pitch, ren);
        (void)prevCx; (void)prevCy; prevCx = cx; prevCy = cy;

        // ---- "scene": many small draws spread over the frame, on state that is set once
        G.bindGameState();
        float black[4] = {0, 0, 0, 1}; g_ctx->ClearRenderTargetView(G.canvasRtv.Get(), black);
        for (int s = 0; s < kSteps; s++) {
            float x0 = -1 + 2.0f * s / kSteps, x1 = -1 + 2.0f * (s + 1) / kSteps;
            G.setCB(x0, -1, x1, 1, ((f + s) & 255) / 255.0f, (s * 16 + 5) / 255.0f, 0.5f);
            { int64_t a = qpc(); g_ctx->Draw(4, 0); if (s == 3) g_ctx->Flush(); int64_t d = qpc() - a; if (d > g_qf / 5000) { g_d3dBlockQ += d; ++g_d3dBlockN; } }
            C.stateChecks++; if (!G.gameStateIntact()) { if (C.stateLeaks++ < 5) printf("  state leak at frame %u step %d (bits 0x%X)\n", f, s, G.lastBad); G.bindGameState(); }
            if (s == kSteps - 3 && g_checkExtras.load()) { checkExtra(lastExtraSeen); G.bindGameState(); }
            // DLSS on the game's thread, outside FwNative's lock, while the presenter may be inside its own evaluate
            if (g_dlss && (s == 2 || s == 7 || s == 11)) { dlssEvaluate(); G.bindGameState(); }
            int64_t until = frameUs > 0 ? frameStart + (stepsEnd - frameStart) * (s + 1) / kSteps : frameStart + int64_t(frameMs) * g_qf / 1000 * (s + 1) / kSteps;
            int64_t left = (until - qpc()) * 1000 / g_qf;
            if (frameUs > 0) { if (left > 1) Sleep(DWORD(left - 1)); while (qpc() < until) YieldProcessor(); }
            else if (left > 0) Sleep(DWORD(left));
        }
        int64_t tEvent = qpc();
        if (frameUs > 0) { int64_t late = tEvent - stepsEnd; ++g_evFrames; if (late > g_qf / 2000) { g_evLateQ += late; ++g_evLateN; } }
        C.stateChecks++; if (!G.gameStateIntact()) { if (C.stateLeaks++ < 5) printf("  state leak at frame %u (end)\n", f); }
        if ((f & 7) == 0) {
            C.canvasChecks++; bool ok = G.rbCanvas.read(G.canvas.Get());
            for (int s = 0; s < kSteps && ok; s++) { const uint8_t* p = G.rbCanvas.at(s * 16 + 8, 8); ok = p[0] == ((f + s) & 255) && p[1] == s * 16 + 5; }
            if (!ok) { if (C.canvasBad++ < 5) printf("  canvas corrupted at frame %u\n", f); }
        }

        // ---- resize request
        if (g_wantResize.exchange(0)) {
            G.bbRtv.Reset(); g_ctx->OMSetRenderTargets(0, nullptr, nullptr); g_ctx->Flush();
            uint32_t w = g_variant.load() == 1 ? 1600 : SW, h = g_variant.load() == 1 ? 900 : SH;
            HRESULT hr = g_sc->ResizeBuffers(0, w, h, DXGI_FORMAT_UNKNOWN, DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING);
            if (hr == S_OK) g_resizeOk++; else { g_resizeFail++; printf("  ResizeBuffers failed 0x%08lX\n", hr); }
            G.makeBackbufferView();
        }
        int variant = (G.bbW == SW) ? 0 : 1;

        // ---- the finished HUD-less frame, then the warp render event
        bool darkScene = g_sceneDark.load() != 0;
        g_ctx->CopyResource(G.color.Get(), darkScene ? G.sceneDark.Get() : G.sceneStatic.Get());
        g_ctx->CopyResource(G.depth.Get(), G.depthStatic.Get());
        g_ctx->CopyResource(G.mask.Get(), G.maskStatic.Get());
        FwFrame* fr = frames + slot; slot = (slot + 1) & 3;
        memset(fr, 0, sizeof(*fr));
        bool useMask = g_useMask.load() != 0;
        fr->color = G.color.Get(); fr->depth = G.depth.Get(); fr->output = G.output.Get(); fr->noWarpMask = useMask ? G.mask.Get() : nullptr;
        fr->width = SW; fr->height = SH; fr->depthWidth = SW; fr->depthHeight = SH; fr->depthInverted = 1; fr->warp = 1;
        float proj[16]; projMatrix(proj, float(SW) / SH);
        memcpy(fr->targetWorldToView, ren, 64); memcpy(fr->renderedWorldToView, ren, 64);
        memcpy(fr->targetViewToClip, proj, 64); memcpy(fr->renderedViewToClip, proj, 64);
        fr->late.enable = 1; fr->late.mode = g_liMode.load(); fr->late.sinceQpc = mark; fr->late.baseCumX = cx; fr->late.baseCumY = cy;
        fr->late.degPerCountX = kDegPerCount; fr->late.degPerCountY = kDegPerCount; fr->late.pitchDeg = pitch;
        fr->late.pitchMinDeg = -90; fr->late.pitchMaxDeg = 90; fr->late.maxDeltaDeg = 15; fr->late.maxAgeMs = 50;
        float vel[3] = {g_velX.load(), g_velY.load(), g_velZ.load()}; bool filterOff = g_filterOff.load() != 0;
        if (!g_moveOn.load()) vel[0] = vel[1] = vel[2] = 0;
        memcpy(fr->camVelocity, vel, 12); fr->moveEnable = g_moveOn.load(); fr->moveMaxMs = g_moveMaxMs.load();
        // "nextmove": movement mode 2. camVelocity is filled as the game would, but deliberately with TWICE d / dt: native must
        // not use it for the translation, so a use would show as a move past d.
        int nmOn = g_nmOn.load(); int32_t nmSerial = 0; bool nmSend = false; float nmDt = 0;
        if (nmOn) {
            nmSerial = ++g_nmSerial;
            nmDt = float(frameMs);              // nominal game time to the next position sample
            fr->moveEnable = 2; fr->moveSerial = nmSerial; fr->moveMaxMs = 60;
            for (int k = 0; k < 3; k++) fr->camVelocity[k] = 2.0f * g_nmD[k] / (nmDt * 0.001f);
            int every = g_nmEvery.load();
            nmSend = FwSetNextMove && !(every > 0 && nmSerial % every == 0);
        }
        bool lateOff = g_lateOff.load() != 0;
        if (lateOff) fr->late.enable = 0;      // sinceQpc stays: it is the time base of the translation
        // ---- LiGetLast must still hold the previous game frame's own result after the extra frames that ran since
        if (lastLrValid) {
            FwPresenterStats st{}; FwPresenterGetStats(&st);
            if (st.extraPresents != lastLrExtra) {
                LiResult now{}; pLiGetLast(&now); C.lastCmp++;
                if (memcmp(&now, &lastLr, sizeof now) != 0 && C.lastBad++ < 5)
                    printf("  LiGetLast after %u extra frames: applied %d dx %d dy %d age %.2f, the game frame's was applied %d dx %d dy %d age %.2f\n",
                           st.extraPresents - lastLrExtra, now.applied, now.dx, now.dy, now.ageMs, lastLr.applied, lastLr.dx, lastLr.dy, lastLr.ageMs);
            }
        }
        g_event(1, fr);
        // "nextmove": the game knows its next position shortly after this frame's render event (as on Unity's main thread)
        if (nmSend) FwSetNextMove(nmSerial, g_nmD[0], g_nmD[1], g_nmD[2], nmDt);
        // screen effects drawn after the warp (0.6.6): their overlay goes to the presenter after event 1, before the final blit
        bool ovThis = g_ovOn.load() != 0 && g_ovEvent != nullptr;
        if (ovThis) {
            static FwOverlay ovRing[4]; static int ovSlot = 0; FwOverlay* o = &ovRing[ovSlot]; ovSlot = (ovSlot + 1) & 3;
            bool fs = g_ovFlipStore.load() != 0;
            o->k = fs ? (void*)G.ovKf.Get() : (void*)G.ovK.Get(); o->w = fs ? (void*)G.ovWf.Get() : (void*)G.ovW.Get();
            o->flipV = g_ovSendFail.load() ? -1 : (fs ? 1 : 0); o->size = (int32_t)sizeof(FwOverlay);
            static const bool wrongFlip = _wgetenv(L"FW_PTEST_OV_WRONGFLIP") && _wtoi(_wgetenv(L"FW_PTEST_OV_WRONGFLIP")) != 0;   // negative control: the check must then fail
            if (wrongFlip && o->flipV >= 0) o->flipV ^= 1;
            g_ovEvent(1, o);
        }
        LiResult lr{}; pLiGetLast(&lr);
        { FwPresenterStats st{}; FwPresenterGetStats(&st); lastLr = lr; lastLrExtra = st.extraPresents; lastLrValid = true; }
        if (lateOff) lr = LiResult{};          // no late build happened: rotation 0, LiGetLast would be stale
        float sgMove[3] = {0, 0, 0}, sgMs = 0; FwGetLastMove(sgMove, &sgMs);
        g_lastSgMs = sgMs;
        if (nmOn) { if (sgMs == 0 && sgMove[0] == 0 && sgMove[1] == 0 && sgMove[2] == 0) g_nmSgOk++; else if (g_nmSgBad++ < 5) printf("  mode 2 single warp frame %u translated %.4f,%.4f,%.4f (%.2f ms)\n", f, sgMove[0], sgMove[1], sgMove[2], sgMs); }
        g_spd[f & 255] = sgMs > 0 ? sqrtf(sgMove[0] * sgMove[0] + sgMove[1] * sgMove[1] + sgMove[2] * sgMove[2]) / (sgMs * 0.001f) : 0;
        g_spdSent[f & 255] = sqrtf(vel[0] * vel[0] + vel[1] * vel[1] + vel[2] * vel[2]);

        // ---- final blit + HUD into the back buffer (this is the window in which the presenter must stay out)
        UINT stride = 8, off = 0;
        g_ctx->IASetInputLayout(G.il.Get()); g_ctx->IASetVertexBuffers(0, 1, G.vb.GetAddressOf(), &stride, &off);
        g_ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
        g_ctx->VSSetShader(G.vs.Get(), nullptr, 0); g_ctx->PSSetShader(G.psBlit.Get(), nullptr, 0);
        g_ctx->VSSetConstantBuffers(0, 1, G.cb.GetAddressOf()); g_ctx->PSSetConstantBuffers(0, 1, G.cb.GetAddressOf());
        g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF); g_ctx->OMSetDepthStencilState(G.dss.Get(), 0); g_ctx->RSSetState(G.rsNoScissor.Get());
        D3D11_VIEWPORT vp{0, 0, float(G.bbW), float(G.bbH), 0, 1}; g_ctx->RSSetViewports(1, &vp);
        g_ctx->OMSetRenderTargets(1, G.bbRtv.GetAddressOf(), nullptr);
        g_ctx->PSSetShaderResources(0, 1, G.outputSrv.GetAddressOf());
        g_ctx->PSSetSamplers(0, 1, variant ? G.sampLin.GetAddressOf() : G.samp.GetAddressOf());
        bool flipB = variant || g_blitFlip.load() != 0; float gain = g_blitGain.load();
        bool checkable = gain == 1.0f && !darkScene;   // the picture is the position code at full brightness
        if (ovThis) { ID3D11ShaderResourceView* ov2[2] = {G.ovKSrv.Get(), G.ovWSrv.Get()}; g_ctx->PSSetShaderResources(1, 2, ov2); }
        G.setCB(-1, 1, 1, -1, 0, 0, 0, variant ? 1 : 0, flipB ? 1 : 0, gain, ovThis ? 1 : 0);
        g_ctx->Draw(4, 0);
        ID3D11ShaderResourceView* nullSrv = nullptr; g_ctx->PSSetShaderResources(0, 1, &nullSrv);
        if (ovThis) { ID3D11ShaderResourceView* none2[2] = {}; g_ctx->PSSetShaderResources(1, 2, none2); }
        // like the plugin's postfix on SSAAImpl.OnRenderImage: the back buffer holds the final scene, the UI comes next
        if (g_sendEvent2.load()) g_event(2, nullptr);
        uint8_t hc[4]; hudColour(f, hc);
        g_ctx->PSSetShader(G.psSolid.Get(), nullptr, 0);
        // HUD rectangle in scene pixels -> NDC; in the flipped variant it is drawn at the mirrored rows, like a flipped UI
        float nx0 = HX0 * 2.0f / SW - 1, nx1 = HX1 * 2.0f / SW - 1, ny0 = 1 - HY0 * 2.0f / SH, ny1 = 1 - HY1 * 2.0f / SH;
        if (flipB) { ny0 = -ny0; ny1 = -ny1; }
        G.setCB(nx0, ny0, nx1, ny1, hc[0] / 255.0f, hc[1] / 255.0f, hc[2] / 255.0f);
        g_ctx->Draw(4, 0);
        {   // opaque, blue saturated; then white at 50 % alpha
            float sx0 = SX0 * 2.0f / SW - 1, sx1 = SX1 * 2.0f / SW - 1, sy0 = 1 - SY0 * 2.0f / SH, sy1 = 1 - SY1 * 2.0f / SH;
            if (flipB) { sy0 = -sy0; sy1 = -sy1; }
            G.setCB(sx0, sy0, sx1, sy1, hc[0] / 255.0f, hc[1] / 255.0f, 1.0f);
            g_ctx->Draw(4, 0);
            float tx0 = TX0 * 2.0f / SW - 1, tx1 = TX1 * 2.0f / SW - 1, ty0 = 1 - TY0 * 2.0f / SH, ty1 = 1 - TY1 * 2.0f / SH;
            if (flipB) { ty0 = -ty0; ty1 = -ty1; }
            g_ctx->OMSetBlendState(G.alphaBlend.Get(), nullptr, 0xFFFFFFFF);
            G.setCB(tx0, ty0, tx1, ty1, 1, 1, 1, 0, 0, 0.5f);
            g_ctx->Draw(4, 0);
            g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF);
        }
        g_ctx->Flush();
        if ((f & 3) == 0 && frameUs <= 0) Sleep(2);          // keep the window open a little on some frames

        // ---- the game's frame must be exactly what the game drew
        if (frameUs <= 0 && ((f & 3) == 1 || variant) && checkable) {   // a black / faded final frame is not the warp output
            ComPtr<ID3D11Texture2D> bb; g_sc->GetBuffer(0, IID_PPV_ARGS(&bb));
            bool ok = G.rbBB.read(bb.Get());
            bb.Reset();
            if (ok) {
                C.gameChecks++;
                const Readback& rb = G.rbBB; bool good = true;
                double sxs = double(rb.w) / SW, sys = double(rb.h) / SH;
                for (int y = HY0 + 3; y < HY1 - 3 && good; y += 2) for (int x = HX0 + 3; x < HX1 - 3; x += 3) {
                    int X = int((x + 0.5) * sxs), Y = int((y + 0.5) * sys); if (flipB) Y = rb.h - 1 - Y;
                    const uint8_t* p = rb.at(X, Y);
                    if (p[0] != hc[0] || p[1] != hc[1] || p[2] != hc[2]) { good = false; if (g_dmgSay-- > 0) printf("  frame %u: HUD pixel (%d,%d) is %d,%d,%d expected %d,%d,%d\n", f, x, y, p[0], p[1], p[2], hc[0], hc[1], hc[2]); break; }
                }
                if (good && !variant && !flipB && G.rbOut.read(G.output.Get())) {
                    for (int y = 8; y < int(SH) && good; y += 16) for (int x = 8; x < int(SW); x += 16) {
                        if (y >= HY0 && y < HY1 && ((x >= HX0 && x < HX1) || (x >= SX0 && x < SX1) || (x >= TX0 && x < TX1))) continue;
                        if (ovThis && (inOvA(x, y) || inOvB(x, y))) continue;   // the screen effects drawn after the warp
                        const uint16_t* h = (const uint16_t*)G.rbOut.at(x, y); const uint8_t* p = rb.at(x, y);
                        for (int c = 0; c < 3; c++) {
                            float v = PackedVector::XMConvertHalfToFloat(h[c]); v = v < 0 ? 0 : (v > 1 ? 1 : v);
                            if (abs(int(lroundf(v * 255)) - int(p[c])) > 1) { good = false; if (g_dmgSay-- > 0) printf("  frame %u: pixel (%d,%d) channel %d: output %.5f (-> %ld) but back buffer %d\n", f, x, y, c, v, lroundf(v * 255), p[c]); break; }
                        }
                        if (!good) break;
                    }
                    // the single-warp path itself: centre pixel against the late result
                    if (lr.applied >= 0) {
                        float dmove[3] = {vel[0] * sgMs * 0.001f, vel[1] * sgMs * 0.001f, vel[2] * sgMs * 0.001f};
                        float tgt[16]; buildTarget(ren, lr.yawDeg, lr.pitchDeg, filterOff ? dmove : sgMove, tgt);
                        if (sgMs > 0 && filterOff) {
                            C.mvCons++; for (int k = 0; k < 3; k++) if (fabs(sgMove[k] - dmove[k]) > 1e-4 + 0.01 * fabs(dmove[k])) { C.mvConsBad++; break; }
                            static const int pts[3][3] = {{300, 450, 1}, {230, 400, 1}, {1000, 200, 0}};
                            bool nearOk = true, farOk = true;
                            for (auto& q : pts) {
                                int qx, qy; decode(rb.at(q[0], q[1]), qx, qy);
                                MoveErr me = movePoint(qx, qy, ren, lr.yawDeg, lr.pitchDeg, filterOff ? dmove : sgMove, proj, q[2] ? G.depthNear : G.depthValue, q[0], q[1]);
                                if (!me.ok) { (q[2] ? nearOk : farOk) = false; if (g_say-- > 0) printf("  single warp frame %u: %s pixel (%d,%d) shows source (%d,%d), a true re-render at p+d shows (%.1f,%.1f); move %.1f ms\n", f, q[2] ? "near" : "far", q[0], q[1], qx, qy, me.ex, me.ey, sgMs); }
                            }
                            if (nearOk) C.mvSgNearOk++; else C.mvSgNearBad++;
                            if (farOk) C.mvSgFarOk++; else C.mvSgFarBad++;
                        }
                        int sx, sy; decode(rb.at(SW / 2, SH / 2), sx, sy);
                        double ex, ey; expectedSource(ren, tgt, proj, G.depthValue, SW / 2, SH / 2, ex, ey);
                        if (fabs(sx - ex) <= 2 && fabs(sy - ey) <= 2) C.singleOk++; else if (C.singleBad++ < 5) printf("  single warp frame %u: centre source (%d,%d) expected (%.1f,%.1f)\n", f, sx, sy, ex, ey);
                        // the pixel in the middle of the mask rectangle: unmoved with the mask, warped with a null mask
                        int mx = (MX0 + MX1) / 2, my = (MY0 + MY1) / 2, qx, qy; decode(rb.at(mx, my), qx, qy);
                        if (useMask) { if (qx == mx && qy == my) C.sgMaskOk++; else C.sgMaskBad++; }
                        else if (lr.dx != 0 || lr.dy != 0) {
                            double mxe, mye; expectedSource(ren, tgt, proj, G.depthValue, mx, my, mxe, mye);
                            if (fabs(qx - mxe) <= 2 && fabs(qy - mye) <= 2 && (qx != mx || qy != my)) C.sgNoMaskOk++;
                            else if (C.sgNoMaskBad++ < 5) printf("  single warp frame %u (no mask): pixel shows source (%d,%d), expected (%.1f,%.1f)\n", f, qx, qy, mxe, mye);
                        }
                    }
                }
                if (!good) { if (C.gameBad++ < 5) printf("  game frame %u damaged before its Present\n", f); }
            }
        }
        if (frameUs > 0) {
            { int64_t until = tEvent + int64_t(shutThis) * g_qf / 1000000; while (qpc() < until) YieldProcessor(); }
            int64_t w = qpc() - tEvent; workQ = workQ > 0 ? workQ * 0.9 + w * 0.1 : double(w);
            while (qpc() < deadline) YieldProcessor();
            deadline += periodQ;
        }
        HRESULT hr = g_skipGamePresent.load() ? S_OK : g_sc->Present(0, DXGI_PRESENT_ALLOW_TEARING);
        if (FAILED(hr)) { if (C.presentFail++ < 5) printf("  game Present failed 0x%08lX\n", hr); }
        FwPresenterStats st{}; int presenterOn = FwPresenterGetStats(&st);
        // The presenter's frame counter stands still while it is off: writing then would replace the record of the last
        // frame it saw, and a capture of that frame checked later would be compared with a newer frame.
        static FrameRecord unused; FrameRecord& rec = presenterOn ? g_rec[st.gameFrames & 255] : unused;
        rec.frame = f; memcpy(rec.ren, ren, 64); rec.pitch = pitch; rec.variant = variant; rec.mask = useMask; memcpy(rec.vel, vel, 12); rec.filterOff = filterOff;
        rec.ov = ovThis && !g_ovSendFail.load(); rec.flip = flipB; rec.gain = checkable ? 1.0f : (darkScene ? -1.0f : gain); rec.sgYaw = lr.applied == 1 ? lr.yawDeg : 0; rec.sgPitch = lr.applied == 1 ? lr.pitchDeg : 0;
        rec.pgf = st.gameFrames; rec.nmMode = nmOn != 0; rec.nmSerial = nmSerial; rec.nmSent = nmSend; memcpy(rec.nmD, g_nmD, 12); rec.nmDt = nmDt;
        rec.valid = true;
        // ---- the engine reuses its render textures: nothing of this frame survives in them
        g_ctx->CopyResource(G.color.Get(), G.garbageColor.Get());
        g_ctx->CopyResource(G.depth.Get(), G.garbageDepth.Get());
        g_ctx->CopyResource(G.mask.Get(), G.garbageMask.Get());
        g_ctx->CopyResource(G.output.Get(), G.garbageColor.Get());
        g_frame = f;
    }
    G.bbRtv.Reset();
    return 0;
}

// ---- another layer's swap chain (as NVIDIA Smooth Motion's NvPresent64.dll): its own device, window and thread. Presents
// alternate between Present and Present1, so a double count through the two hooks would show. Commands (g_lyCmd, acknowledged
// through g_lyAck, run between two presents): 1 resize, 2 release and create a new chain on the same window, 3 release, 9 no-op.
static int (*FwPresenterGetLayerStats)(FwLayerStats*, int) = nullptr;   // optional (newer FwNative only)
static std::atomic<int> g_lyRun{0}, g_lyCmd{0}, g_lyQuit{0}, g_lyIntervalMs{10};
static std::atomic<uint32_t> g_lyAck{0}, g_lyMade{0}, g_lyMade1{0}, g_lyPresentFail{0};
static std::atomic<HRESULT> g_lyCmdHr{S_OK};
static HWND g_lyHwnd; static bool g_lySoft = false;
static DWORD WINAPI layerThread(void*) {
    ComPtr<ID3D11Device> dev; ComPtr<ID3D11DeviceContext> ctx;
    HRESULT hr = D3D11CreateDevice(nullptr, g_lySoft ? D3D_DRIVER_TYPE_WARP : D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &dev, nullptr, &ctx);
    ComPtr<IDXGIFactory2> fac;
    if (SUCCEEDED(hr)) { ComPtr<IDXGIDevice> dd; dev.As(&dd); ComPtr<IDXGIAdapter> ad; dd->GetAdapter(&ad); hr = ad->GetParent(IID_PPV_ARGS(&fac)); }
    ComPtr<IDXGISwapChain1> sc;
    auto make = [&]() -> HRESULT {
        if (!fac) return E_FAIL;
        DXGI_SWAP_CHAIN_DESC1 d{}; d.Width = 256; d.Height = 256; d.Format = DXGI_FORMAT_B8G8R8A8_UNORM; d.SampleDesc.Count = 1;
        d.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT; d.BufferCount = 2; d.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        return fac->CreateSwapChainForHwnd(dev.Get(), g_lyHwnd, &d, nullptr, nullptr, &sc);
    };
    g_lyCmdHr = FAILED(hr) ? hr : make(); ++g_lyAck;
    uint32_t k = 0;
    while (!g_lyQuit) {
        int cmd = g_lyCmd.exchange(0);
        if (cmd == 1) { g_lyCmdHr = sc ? sc->ResizeBuffers(0, (k & 1) ? 320 : 256, 256, DXGI_FORMAT_UNKNOWN, 0) : E_POINTER; ++g_lyAck; }
        else if (cmd == 2) { sc.Reset(); ctx->ClearState(); ctx->Flush(); g_lyCmdHr = make(); ++g_lyAck; }
        else if (cmd == 3) { sc.Reset(); ctx->ClearState(); ctx->Flush(); g_lyCmdHr = S_OK; ++g_lyAck; }
        else if (cmd) ++g_lyAck;
        if (!g_lyRun.load() || !sc) { Sleep(1); continue; }
        if (k++ & 1) { DXGI_PRESENT_PARAMETERS pp{}; hr = sc->Present1(0, 0, &pp); ++g_lyMade1; } else hr = sc->Present(0, 0);
        ++g_lyMade; if (FAILED(hr)) ++g_lyPresentFail;
        Sleep(g_lyIntervalMs.load());
    }
    return 0;
}

static DWORD WINAPI pushThread(void*) {
    int n = 0;
    while (!g_quit) { int dx = g_pushDx.load(), dy = g_pushDy.load(); if (dx || dy) pLiDebugPush(dx, dy); int sp = g_slowPush.load(); if (sp > 0 && ++n >= sp) { n = 0; pLiDebugPush(1, 0); } Sleep(1); }
    return 0;
}

static LRESULT CALLBACK wndProc(HWND h, UINT m, WPARAM w, LPARAM l) { return DefWindowProcW(h, m, w, l); }
static void pump(int ms) {
    int64_t end = qpc() + int64_t(ms) * g_qf / 1000;
    static uint32_t lastFrame = 0; static int64_t lastChange = 0;
    if (!lastChange) lastChange = qpc();
    while (qpc() < end) {
        MSG msg; while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&msg);
        uint32_t f = g_frame.load();
        if (f != lastFrame) { lastFrame = f; lastChange = qpc(); }
        else if ((qpc() - lastChange) / g_qf >= 8) { printf("FAIL: DEADLOCK: the game thread made no frame for 8 s (frame %u)\n", f); fflush(stdout); TerminateProcess(GetCurrentProcess(), 3); }
        Sleep(5);
    }
}
static void waitFrames(uint32_t n) { uint32_t until = g_frame.load() + n; while (g_frame.load() < until) pump(20); }
static FwPresenterStats stats() { FwPresenterStats s{}; FwPresenterGetStats(&s); return s; }
// mouse pattern: right, down, left, up; `ms` per leg
static void mouseCycle(int legs, int ms, int speed) {
    static const int d[4][2] = {{1, 0}, {0, 1}, {-1, 0}, {0, -1}};
    for (int i = 0; i < legs; i++) { g_pushDx = d[i & 3][0] * speed; g_pushDy = d[i & 3][1] * speed; pump(ms); }
    g_pushDx = 0; g_pushDy = 0;
}

// ---------------------------------------------------------------- "cost" mode (not part of quick / full / dlss)
// What each part costs the game, in fps. A lean "game" of its own at FW_PTEST_W x FW_PTEST_H (default 3840x2160), FP16
// scene colour like the game: a full-screen GPU-load shader (iterations calibrated in a warm-up so that an un-warped frame
// takes about 12.5 ms, override FW_PTEST_ITERS), render event 1, the final blit, render event 2, a HUD bar, Present(0) with
// tearing. No read-backs, no checks. The mouse turns all the time (extra frames always have something new). Phases of
// FW_PTEST_PHASE_S seconds (default 8): (a) no warp at all, (b) single warp, (c) presenter at 200 Hz with default keys,
// (d) the same with tuning 43 = each bit, then all bits. Tuning 40 = FW_PTEST_COSTN (default 4) all along; each phase
// prints the game fps, the shown fps and FwNative's "cost:" line for exactly that phase.
static const char kCostHlsl[] = R"(
cbuffer C : register(b0) { float4 colour; uint iters; float t; float2 pad; };
Texture2D t0 : register(t0); SamplerState s0 : register(s0);
struct V { float4 p : SV_Position; float2 uv : TEXCOORD0; };
V vs(uint id : SV_VertexID) { V o; o.uv = float2((id << 1) & 2, id & 2); o.p = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1); return o; }
float4 psLoad(V i) : SV_Target {   // a serial chain per pixel: the compiler cannot shorten it
    float2 p = i.uv * 64.0;
    float a = t;
    [loop] for (uint k = 0; k < iters; k++) a = frac(sin(dot(p, float2(12.9898, 78.233)) + a) * 43758.5453);
    float3 c = float3(frac(i.uv.x * 16.0), frac(i.uv.y * 9.0), 0.5) * (0.75 + 0.25 * a);
    return float4(c, 1);
}
float4 psBlit(V i) : SV_Target { return float4(saturate(t0.SampleLevel(s0, i.uv, 0).rgb), 1); }
float4 psSolid(V i) : SV_Target { return colour; }
)";
struct CostCB { float colour[4]; uint32_t iters; float t; float pad[2]; };   // 32 bytes
struct CostGame {
    ComPtr<ID3D11VertexShader> vs; ComPtr<ID3D11PixelShader> psLoad, psBlit, psSolid;
    ComPtr<ID3D11Buffer> cb; ComPtr<ID3D11SamplerState> samp; ComPtr<ID3D11RasterizerState> rs;
    ComPtr<ID3D11Texture2D> color, depth, output, mask;
    ComPtr<ID3D11RenderTargetView> colorRtv, bbRtv;
    ComPtr<ID3D11ShaderResourceView> colorSrv, outputSrv;
    uint32_t W = 3840, H = 2160;
};
static CostGame CG;
static std::atomic<int> g_cgWarp{0}, g_cgRelease{0};
static std::atomic<uint32_t> g_cgIters{1000};
static int64_t g_cgFrameStart = 0;        // game thread only: when its last Present returned
static double g_cgGapMs = 9.0;            // CPU time of the game's render thread from Present to render event 1 (FW_PTEST_GAP_MS)
static int g_cgCalls = 0;
static std::atomic<int64_t> g_cgCallQ{0};

static bool costGameInit() {
    ComPtr<ID3DBlob> v, p1, p2, p3, err;
    auto comp = [&](const char* entry, const char* target, ComPtr<ID3DBlob>& out) {
        HRESULT hr = D3DCompile(kCostHlsl, sizeof(kCostHlsl) - 1, "cost", nullptr, nullptr, entry, target, 0, 0, &out, &err);
        if (FAILED(hr)) printf("cost shader %s did not compile: %s\n", entry, err ? (const char*)err->GetBufferPointer() : "");
        return SUCCEEDED(hr);
    };
    if (!comp("vs", "vs_5_0", v) || !comp("psLoad", "ps_5_0", p1) || !comp("psBlit", "ps_5_0", p2) || !comp("psSolid", "ps_5_0", p3)) return false;
    g_dev->CreateVertexShader(v->GetBufferPointer(), v->GetBufferSize(), nullptr, &CG.vs);
    g_dev->CreatePixelShader(p1->GetBufferPointer(), p1->GetBufferSize(), nullptr, &CG.psLoad);
    g_dev->CreatePixelShader(p2->GetBufferPointer(), p2->GetBufferSize(), nullptr, &CG.psBlit);
    g_dev->CreatePixelShader(p3->GetBufferPointer(), p3->GetBufferSize(), nullptr, &CG.psSolid);
    D3D11_BUFFER_DESC bd{}; bd.ByteWidth = sizeof(CostCB); bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER; bd.Usage = D3D11_USAGE_DYNAMIC; bd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    g_dev->CreateBuffer(&bd, nullptr, &CG.cb);
    D3D11_SAMPLER_DESC sm{}; sm.Filter = D3D11_FILTER_MIN_MAG_MIP_POINT; sm.AddressU = sm.AddressV = sm.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP; sm.MaxLOD = D3D11_FLOAT32_MAX;
    g_dev->CreateSamplerState(&sm, &CG.samp);
    D3D11_RASTERIZER_DESC rd{}; rd.FillMode = D3D11_FILL_SOLID; rd.CullMode = D3D11_CULL_NONE; rd.DepthClipEnable = TRUE;
    g_dev->CreateRasterizerState(&rd, &CG.rs);
    const uint32_t W = CG.W, H = CG.H;
    CG.color = makeTex(W, H, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET);
    CG.output = makeTex(W, H, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS);
    {   // depth: a far wall (20 m) with a near block (3 m), reversed Z
        std::vector<float> dp(size_t(W) * H, clipDepth(kFarZ));
        for (uint32_t y = H * 2 / 5; y < H * 4 / 5; y++) for (uint32_t x = W / 8; x < W * 3 / 8; x++) dp[size_t(y) * W + x] = clipDepth(kNearZ);
        CG.depth = makeTex(W, H, DXGI_FORMAT_R32_FLOAT, D3D11_BIND_SHADER_RESOURCE, dp.data(), W * 4);
    }
    {   // no-warp mask: a "gun" in the lower right
        std::vector<uint8_t> mk(size_t(W) * H, 0);
        for (uint32_t y = H * 7 / 10; y < H; y++) for (uint32_t x = W * 6 / 10; x < W * 9 / 10; x++) mk[size_t(y) * W + x] = 255;
        CG.mask = makeTex(W, H, DXGI_FORMAT_R8_UNORM, D3D11_BIND_SHADER_RESOURCE, mk.data(), W);
    }
    if (!CG.vs || !CG.psLoad || !CG.psBlit || !CG.psSolid || !CG.cb || !CG.samp || !CG.rs || !CG.color || !CG.output || !CG.depth || !CG.mask) return false;
    if (FAILED(g_dev->CreateRenderTargetView(CG.color.Get(), nullptr, &CG.colorRtv)) || FAILED(g_dev->CreateShaderResourceView(CG.color.Get(), nullptr, &CG.colorSrv)) ||
        FAILED(g_dev->CreateShaderResourceView(CG.output.Get(), nullptr, &CG.outputSrv))) return false;
    ComPtr<ID3D11Texture2D> bb;
    if (FAILED(g_sc->GetBuffer(0, IID_PPV_ARGS(&bb))) || FAILED(g_dev->CreateRenderTargetView(bb.Get(), nullptr, &CG.bbRtv))) return false;
    return true;
}

static void costDraw(ID3D11PixelShader* ps, ID3D11RenderTargetView* rtv, ID3D11ShaderResourceView* srv, const D3D11_VIEWPORT& vp) {
    g_ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST); g_ctx->IASetInputLayout(nullptr);
    g_ctx->VSSetShader(CG.vs.Get(), nullptr, 0); g_ctx->PSSetShader(ps, nullptr, 0);
    g_ctx->PSSetConstantBuffers(0, 1, CG.cb.GetAddressOf()); g_ctx->PSSetSamplers(0, 1, CG.samp.GetAddressOf());
    g_ctx->PSSetShaderResources(0, 1, &srv);
    g_ctx->RSSetState(CG.rs.Get()); g_ctx->OMSetBlendState(nullptr, nullptr, 0xFFFFFFFF); g_ctx->OMSetDepthStencilState(nullptr, 0);
    g_ctx->RSSetViewports(1, &vp);
    g_ctx->OMSetRenderTargets(1, &rtv, nullptr);
    g_ctx->Draw(3, 0);
    ID3D11ShaderResourceView* none = nullptr; g_ctx->PSSetShaderResources(0, 1, &none);
    g_ctx->OMSetRenderTargets(0, nullptr, nullptr);
}

static DWORD WINAPI costGameThread(void*) {
    FwFrame* frames = (FwFrame*)_aligned_malloc(sizeof(FwFrame) * 4, 16); int slot = 0;
    static const float ident[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1};
    const uint32_t W = CG.W, H = CG.H;
    float proj[16]; projMatrix(proj, float(W) / H);
    D3D11_VIEWPORT full{0, 0, float(W), float(H), 0, 1};
    D3D11_VIEWPORT hud{float(W) * 0.05f, float(H) * 0.05f, float(W) * 0.2f, float(H) * 0.04f, 0, 1};
    while (!g_quit) {
        uint32_t f = g_frame.load() + 1;
        int64_t cx = 0, cy = 0; pLiTotals(&cx, &cy, nullptr, nullptr);
        int64_t mark = pLiNowQpc();
        float yaw = float(cx) * kDegPerCount, pitch = float(cy) * kDegPerCount;
        float ren[16]; pLiRotateView(ident, yaw, pitch, ren);
        D3D11_MAPPED_SUBRESOURCE m{};
        if (SUCCEEDED(g_ctx->Map(CG.cb.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &m))) {
            CostCB c{{0.9f, 0.8f, 0.2f, 1.0f}, g_cgIters.load(), (f & 1023) / 1024.0f, {0, 0}};
            memcpy(m.pData, &c, sizeof c); g_ctx->Unmap(CG.cb.Get(), 0);
        }
        costDraw(CG.psLoad.Get(), CG.colorRtv.Get(), nullptr, full);           // the scene (GPU load)
        // The game's render thread is busy on the CPU between its Present and render event 1 (it issues the scene's draw
        // calls): that is the window in which extra frames are presented. Without it this game went from Present straight
        // to render event 1 (all the frame time inside Present), the planner found no room and no extra frame was ever
        // shown. FW_PTEST_GAP_MS (default 9) after the previous Present, the scene already on the GPU.
        g_ctx->Flush();
        { int64_t until = g_cgFrameStart + (int64_t)(g_cgGapMs * 0.001 * g_qf);
          for (;;) { int64_t left = until - qpc(); if (left <= 0) break; if (left > g_qf / 400) Sleep(1); else YieldProcessor(); } }
        if (g_cgCalls) {
            // After the gap, so the wait cannot absorb the CPU overhead. Repeat a bound state without GPU draws.
            int64_t start = qpc();
            for (int i = 0; i < g_cgCalls; ++i) g_ctx->RSSetState(CG.rs.Get());
            g_cgCallQ += qpc() - start;
        }
        if (g_cgRelease.exchange(0)) g_event(3, nullptr);                      // after FwPresenterConfigure(0): release now
        bool warp = g_cgWarp.load() != 0;
        if (warp) {
            FwFrame* fr = frames + slot; slot = (slot + 1) & 3;
            memset(fr, 0, sizeof(*fr));
            fr->color = CG.color.Get(); fr->depth = CG.depth.Get(); fr->output = CG.output.Get(); fr->noWarpMask = CG.mask.Get();
            fr->width = W; fr->height = H; fr->depthWidth = W; fr->depthHeight = H; fr->depthInverted = 1; fr->warp = 1;
            memcpy(fr->targetWorldToView, ren, 64); memcpy(fr->renderedWorldToView, ren, 64);
            memcpy(fr->targetViewToClip, proj, 64); memcpy(fr->renderedViewToClip, proj, 64);
            fr->late.enable = 1; fr->late.mode = 1; fr->late.sinceQpc = mark; fr->late.baseCumX = cx; fr->late.baseCumY = cy;
            fr->late.degPerCountX = kDegPerCount; fr->late.degPerCountY = kDegPerCount; fr->late.pitchDeg = pitch;
            fr->late.pitchMinDeg = -90; fr->late.pitchMaxDeg = 90; fr->late.maxDeltaDeg = 15; fr->late.maxAgeMs = 50;
            g_event(1, fr);
        }
        // final blit (the single-warp output when warping), render event 2, the HUD: the window for extra frames is shut
        costDraw(CG.psBlit.Get(), CG.bbRtv.Get(), warp ? CG.outputSrv.Get() : CG.colorSrv.Get(), full);
        if (warp) g_event(2, nullptr);
        costDraw(CG.psSolid.Get(), CG.bbRtv.Get(), nullptr, hud);
        HRESULT hr = g_sc->Present(0, DXGI_PRESENT_ALLOW_TEARING);
        if (FAILED(hr) && C.presentFail++ < 5) printf("  game Present failed 0x%08lX\n", hr);
        g_cgFrameStart = qpc();
        g_frame = f;
    }
    return 0;
}

static int costMode(HMODULE fwm) {
    int (*FwPresenterCostLine)(char*, int) = (int (*)(char*, int))GetProcAddress(fwm, "FwPresenterCostLine");
    if (!FwPresenterCostLine) printf("note: FwPresenterCostLine not exported by this FwNative (older build): no cost lines\n");
    auto envI = [](const wchar_t* n, int d) { const wchar_t* v = _wgetenv(n); int x = v ? _wtoi(v) : 0; return x > 0 ? x : d; };
    CG.W = (uint32_t)envI(L"FW_PTEST_W", 3840); CG.H = (uint32_t)envI(L"FW_PTEST_H", 2160);
    int phaseS = envI(L"FW_PTEST_PHASE_S", 8), costN = envI(L"FW_PTEST_COSTN", 4), itersEnv = envI(L"FW_PTEST_ITERS", 0);
    WNDCLASSW wc{}; wc.lpfnWndProc = wndProc; wc.hInstance = GetModuleHandleW(nullptr); wc.lpszClassName = L"FwPresenterCost";
    RegisterClassW(&wc);
    g_hwnd = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, wc.lpszClassName, L"", WS_POPUP, 0, 0, CG.W, CG.H, nullptr, nullptr, wc.hInstance, nullptr);
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &g_dev, nullptr, &g_ctx);
    if (FAILED(hr)) { printf("D3D11CreateDevice failed 0x%08lX\n", hr); return 2; }
    ComPtr<IDXGIDevice> dd; g_dev.As(&dd); ComPtr<IDXGIAdapter> ad; dd->GetAdapter(&ad); ComPtr<IDXGIFactory2> fac; ad->GetParent(IID_PPV_ARGS(&fac));
    DXGI_ADAPTER_DESC adesc{}; ad->GetDesc(&adesc); printf("adapter: %ls\n", adesc.Description);
    DXGI_SWAP_CHAIN_DESC1 sd{}; sd.Width = CG.W; sd.Height = CG.H; sd.Format = DXGI_FORMAT_R8G8B8A8_UNORM; sd.SampleDesc.Count = 1;
    sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT; sd.BufferCount = 2; sd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD; sd.Flags = DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING;
    hr = fac->CreateSwapChainForHwnd(g_dev.Get(), g_hwnd, &sd, nullptr, nullptr, &g_sc);
    if (FAILED(hr)) { printf("CreateSwapChainForHwnd failed 0x%08lX\n", hr); return 2; }
    fac->MakeWindowAssociation(g_hwnd, DXGI_MWA_NO_WINDOW_CHANGES | DXGI_MWA_NO_ALT_ENTER);
    if (!costGameInit()) { printf("cost game init failed\n"); return 2; }
    g_cgGapMs = (double)envI(L"FW_PTEST_GAP_MS", 9);
    g_cgCalls = envI(L"FW_PTEST_CALLS", 0);
    bool isolate = envI(L"FW_PTEST_ISOLATE", 0) != 0;
    if (isolate && (!FwPresenterSetTuning(47, 0) || !FwPresenterSetTuning(44, 0))) {
        printf("cost isolation requires tuning keys 44 and 47\n"); return 2;
    }
    printf("render thread busy for %.0f ms between Present and render event 1 (the window for extra frames)\n", g_cgGapMs);
    printf("cost mode: %ux%u, FP16 scene colour, back buffer R8G8B8A8, phases of %d s, GPU timestamps on 1 frame in %d\n", CG.W, CG.H, phaseS, costN);
    FwPresenterSetTuning(40, float(costN));    // also installs the Present hook (game Present timing with the presenter off)
    CreateThread(nullptr, 0, pushThread, nullptr, 0, nullptr);
    HANDLE game = CreateThread(nullptr, 0, costGameThread, nullptr, 0, nullptr);
    g_pushDx = 2;                              // 100 deg/s, all the time
    // warm-up with the warp: NGX / the built-in warp start and create their feature
    g_cgWarp = 1; pump(3000);
    // GPU load: an un-warped frame of about 12.5 ms (80 fps)
    g_cgWarp = 0;
    if (itersEnv > 0) { g_cgIters = (uint32_t)itersEnv; printf("GPU load: %u iterations (FW_PTEST_ITERS)\n", g_cgIters.load()); }
    else {
        for (int k = 0; k < 8; k++) {
            pump(400); uint32_t f0 = g_frame.load(); int64_t t0 = qpc(); pump(1200);
            uint32_t n = g_frame.load() - f0; double ms = (qpc() - t0) * 1000.0 / g_qf / (n ? n : 1);
            printf("  calibration: %u iterations -> %.2f ms per un-warped frame\n", g_cgIters.load(), ms);
            if (fabs(ms - 12.5) < 0.6) break;
            double s = 12.5 / ms; if (s < 0.25) s = 0.25; if (s > 4.0) s = 4.0;
            double it = g_cgIters.load() * s; g_cgIters = it < 1 ? 1u : (uint32_t)it;
        }
        printf("GPU load: %u iterations\n", g_cgIters.load());
    }
    struct Res { const char* name; double game, shown; };
    std::vector<Res> res;
    auto phase = [&](const char* name) {
        pump(1000);                                                     // settle
        char junk[8]; if (FwPresenterCostLine) FwPresenterCostLine(junk, sizeof junk);   // a fresh cost window
        int64_t calls0 = g_cgCallQ.load();
        FwPresenterStats a = stats(); uint32_t f0 = g_frame.load(); int64_t t0 = qpc();
        pump(phaseS * 1000);
        FwPresenterStats b = stats(); uint32_t f1 = g_frame.load(); double s = (qpc() - t0) / double(g_qf);
        int64_t calls = g_cgCallQ.load() - calls0;
        static char line[4096]; line[0] = 0;
        if (FwPresenterCostLine && FwPresenterCostLine(line, sizeof line) <= 0) snprintf(line, sizeof line, "(no cost line: no render event 1 in this phase)");
        double game = (f1 - f0) / s, extra = (b.extraPresents - a.extraPresents) / s;
        printf("\n== %s: game %.1f fps, shown %.1f fps (extra %.1f/s, busy %u, failures %u)\n  %s\n", name, game, game + extra, extra,
               b.skippedBusy - a.skippedBusy, b.failures - a.failures, line);
        if (g_cgCalls && f1 != f0) printf("  %d RSSetState calls: %.3f ms per frame\n", g_cgCalls, calls * 1000.0 / g_qf / (f1 - f0));
        res.push_back({name, game, game + extra});
    };
    g_cgWarp = 0; phase("(a) no warp");
    g_cgWarp = 1; phase("(b) single warp");
    FwPresenterSetTuning(43, 0);
    if (isolate) {
        FwPresenterSetTuning(44, 1); phase("single + protection");
        FwPresenterSetTuning(44, 0); phase("single repeat");
        FwPresenterSetTuning(26, 2); FwPresenterConfigure(1, 200, 1); phase("presenter idle");
        FwPresenterSetTuning(26, 1); phase("idle + copies");
        // Force one-present plans, keeping the presenter and timing paths active.
        FwPresenterSetTuning(12, 1); FwPresenterSetTuning(26, 0); phase("no slots");
        FwPresenterSetTuning(47, 1); phase("no slots + backoff");
        FwPresenterSetTuning(47, 0); FwPresenterSetTuning(12, 16); phase("(c) presenter 200 Hz");
        FwPresenterSetTuning(47, 1); phase("200 Hz + backoff");
        FwPresenterSetTuning(47, 0); phase("200 Hz repeat");
        FwPresenterSetTuning(47, 1); pump(500);
        g_cgIters = 100; phase("light GPU + backoff");   // does the presenter recover without a restart?
        FwPresenterSetTuning(47, 0);
    } else {
        FwPresenterConfigure(1, 200, 1); phase("(c) presenter 200 Hz");
        static const int bits[5] = {1, 2, 4, 8, 16};
        static const char* names[5] = {"(d) lean bit 1", "(d) lean bit 2", "(d) lean bit 4", "(d) lean bit 8", "(d) lean bit 16"};
        for (int i = 0; i < 5; i++) { FwPresenterSetTuning(43, float(bits[i])); phase(names[i]); }
        FwPresenterSetTuning(43, 31); phase("(d) lean bits 1+2+4+8+16");
    }
    FwPresenterSetTuning(43, 0);
    FwPresenterConfigure(0, 0, 1); g_cgRelease = 1; pump(500);   // render event 3 gives the presenter's textures back
    printf("\n%-28s %10s %10s %12s %12s\n", "phase", "game fps", "shown fps", "game vs (a)", "game vs (b)");
    double base = res.empty() ? 0 : res[0].game;
    double single = res[1].game;
    for (auto& r : res) printf("%-28s %10.1f %10.1f %+11.1f %% %+11.1f %%\n", r.name, r.game, r.shown,
                               base > 0 ? (r.game - base) * 100.0 / base : 0.0, single > 0 ? (r.game - single) * 100.0 / single : 0.0);
    printf("(bit 16 reads only the no-warp mask in place; its single-warp-output half is not implemented. Present failures: %u)\n", C.presentFail.load());
    g_quit = true; WaitForSingleObject(game, 5000);
    TerminateProcess(GetCurrentProcess(), 0);
    return 0;
}

static int (*g_getBackend)() = nullptr;
// "light": drive the render stream synchronously. Use the game's typeless FP16 targets and a quarter-size
// RHalf map. The red/green channels are flat under the disc; blue carries a moving stripe pattern.
struct LightScene {
    UINT w, h;
    ComPtr<ID3D11Texture2D> color[3], gain[3], depth, output, typedOutput;
    ComPtr<ID3D11RenderTargetView> colorRtv[3];
    ComPtr<ID3D11ShaderResourceView> outSrv;
    Readback single, game, extra;
    std::vector<uint8_t> expected[3];
    static float peak(int level) { return level == 1 ? 3.0f : 4.0f; }
    static float stripe(int x) { return (x / 20) & 1 ? 0.1875f : 0.0625f; }
    bool init(UINT width, UINT height) {
        w = width; h = height;
        G.bbRtv.Reset(); g_ctx->ClearState();
        if (FAILED(g_sc->ResizeBuffers(0, w, h, DXGI_FORMAT_UNKNOWN, DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING)) || !G.makeBackbufferView()) return false;
        UINT bind = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
        std::vector<float> z(w * h, clipDepth(kFarZ));
        depth = makeTex(w, h, DXGI_FORMAT_R32_FLOAT, D3D11_BIND_SHADER_RESOURCE, z.data(), w * 4);
        output = makeTex(w, h, DXGI_FORMAT_R16G16B16A16_TYPELESS, bind | D3D11_BIND_UNORDERED_ACCESS);
        typedOutput = makeTex(w, h, DXGI_FORMAT_R16G16B16A16_FLOAT, D3D11_BIND_SHADER_RESOURCE);
        D3D11_SHADER_RESOURCE_VIEW_DESC sd{}; sd.Format = DXGI_FORMAT_R16G16B16A16_FLOAT; sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MipLevels = 1;
        D3D11_RENDER_TARGET_VIEW_DESC rd{}; rd.Format = sd.Format; rd.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
        if (!depth || !output || !typedOutput || FAILED(g_dev->CreateShaderResourceView(output.Get(), &sd, &outSrv))) return false;
        for (int l = 0; l < 3; ++l) {
            auto sample = [&](int x, int y) {
                float dx = (x * 4 + 2) - w * 0.61f, dy = (y * 4 + 2) - h * 0.34f;
                return dx * dx + dy * dy < h * h * 0.016f ? l * 0.5f : 0.0f;
            };
            std::vector<uint16_t> map(w * h / 16), pixels(w * h * 4);
            for (UINT y = 0; y < h / 4; ++y) for (UINT x = 0; x < w / 4; ++x)
                map[y * w / 4 + x] = PackedVector::XMConvertFloatToHalf(sample(x, y));
            expected[l].resize(w * h);
            for (UINT y = 0; y < h; ++y) for (UINT x = 0; x < w; ++x) {
                float u = (x + 0.5f) / 4 - 0.5f, v = (y + 0.5f) / 4 - 0.5f;
                int a = int(floorf(u)), b = int(floorf(v)); u -= a; v -= b;
                auto row = [&](int j) { return (1 - u) * sample(a, j) + u * sample(a + 1, j); };
                float g = 1 + (peak(l) - 1) * ((1 - v) * row(b) + v * row(b + 1));
                UINT i = y * w + x;
                expected[l][i] = uint8_t(lroundf(255 * 0.1875f * g));
                pixels[i * 4] = pixels[i * 4 + 1] = PackedVector::XMConvertFloatToHalf(0.1875f * g);
                pixels[i * 4 + 2] = PackedVector::XMConvertFloatToHalf(stripe(x) * g);
                pixels[i * 4 + 3] = PackedVector::XMConvertFloatToHalf(1);
            }
            gain[l] = makeTex(w / 4, h / 4, DXGI_FORMAT_R16_TYPELESS, bind, map.data(), w / 2);
            color[l] = makeTex(w, h, DXGI_FORMAT_R16G16B16A16_TYPELESS, bind, pixels.data(), w * 8);
            if (!gain[l] || !color[l] || FAILED(g_dev->CreateRenderTargetView(color[l].Get(), &rd, &colorRtv[l]))) return false;
        }
        return true;
    }
    void send(int level, bool enable = true) {
        FwLightGain e{gain[level].Get(), w / 4, h / 4, peak(level), g_frame.load() + 1, enable, 0};
        g_event(4, &e);
    }
    // Match the full pool including its edge. Away from it a 2 degree turn shifts the central stripes
    // by ~11 pixels at 640x360, ~17 at 960x540. Check that many pixels actually moved.
    bool picture(const Readback& rb, int level, bool turn, bool flip) const {
        int moved = 0, wrong = 0;
        for (UINT y = 0; y < h; ++y) for (UINT x = 0; x < w; ++x) {
            auto p = rb.at(x, flip ? h - 1 - y : y);
            if (abs(int(p[0]) - expected[level][y * w + x]) > 1 || abs(int(p[1]) - expected[level][y * w + x]) > 1) ++wrong;
            if (y == h * 3 / 4 && x > w / 4 && x < 3 * w / 4 && abs(p[2] - stripe(x) * 255) > 20) ++moved;
        }
        if (wrong || (turn ? moved < int(w / 8) : moved != 0)) {
            if (g_dmgSay-- > 0) printf("  level %d turn %d: %d wrong light pixels, %d stripe pixels moved\n", level, turn, wrong, moved);
            return false;
        }
        return true;
    }
    bool draw(int level, bool turn, bool flip, bool exact, bool lateTurn = false) {
        FwFrame f{};
        f.color = color[level].Get(); f.output = output.Get(); f.depth = depth.Get();
        f.width = f.depthWidth = w; f.height = f.depthHeight = h; f.depthInverted = f.warp = 1;
        f.renderedWorldToView[0] = f.renderedWorldToView[5] = f.renderedWorldToView[15] = 1; f.renderedWorldToView[10] = -1;
        memcpy(f.targetWorldToView, f.renderedWorldToView, 64);
        projMatrix(f.renderedViewToClip, float(w) / h); memcpy(f.targetViewToClip, f.renderedViewToClip, 64);
        f.late.enable = f.late.mode = 1; f.late.sinceQpc = pLiNowQpc();
        f.late.degPerCountX = f.late.degPerCountY = kDegPerCount;
        f.late.pitchMinDeg = -90; f.late.pitchMaxDeg = 90; f.late.maxDeltaDeg = 15; f.late.maxAgeMs = 500;
        f.late.baseCumX = turn ? -40 : 0;   // synthetic backend totals stay zero
        G.bindGameState();
        g_ctx->OMSetRenderTargets(1, colorRtv[level].GetAddressOf(), nullptr);
        g_event(1, &f);
        ComPtr<ID3D11RenderTargetView> restored; g_ctx->OMGetRenderTargets(1, &restored, nullptr);
        if (restored != colorRtv[level]) ++C.stateLeaks;
        g_ctx->OMSetRenderTargets(1, G.canvasRtv.GetAddressOf(), nullptr);
        if (level && !G.gameStateIntact()) ++C.stateLeaks;
        if (lateTurn) pLiDebugPush(40, 0);   // harness-local synthetic counter, after the single warp
        g_ctx->CopyResource(typedOutput.Get(), output.Get());
        if (!single.read(typedOutput.Get())) return false;
        G.bindGameState();
        g_ctx->RSSetState(G.rsNoScissor.Get()); g_ctx->OMSetBlendState(nullptr, nullptr, ~0u);
        D3D11_VIEWPORT vp{0, 0, float(w), float(h), 0, 1}; g_ctx->RSSetViewports(1, &vp);
        g_ctx->OMSetRenderTargets(1, G.bbRtv.GetAddressOf(), nullptr);
        g_ctx->PSSetShader(G.psBlit.Get(), nullptr, 0);
        g_ctx->PSSetShaderResources(0, 1, outSrv.GetAddressOf()); g_ctx->PSSetSamplers(0, 1, G.samp.GetAddressOf());
        G.setCB(-1, 1, 1, -1, 0, 0, 0, 0, flip);
        g_ctx->Draw(4, 0);
        ID3D11ShaderResourceView* none = nullptr; g_ctx->PSSetShaderResources(0, 1, &none);
        if (exact) g_event(2, nullptr);
        ComPtr<ID3D11Texture2D> bb;
        if (FAILED(g_sc->GetBuffer(0, IID_PPV_ARGS(&bb))) || !game.read(bb.Get())) return false;
        G.bindGameState();
        if (FAILED(g_sc->Present(0, DXGI_PRESENT_ALLOW_TEARING))) { ++C.presentFail; return false; }
        ++g_frame;
        return true;
    }
};

static int lightMode(HMODULE fwm) {
    int bad = 0;
    auto verdict = [&](bool ok, const char* what) { printf("%s  %s\n", ok ? "PASS" : "FAIL", what); if (!ok) ++bad; };
    auto size = (int (*)())GetProcAddress(fwm, "FwLightGainSize");
    verdict(size && size() == sizeof(FwLightGain), "event 4 ABI, 32 bytes");
    LightScene s;
    if (bad || !s.init(640, 360)) return 2;
    FwPresenterSetTuning(3, 0); FwPresenterSetTuning(4, 0);
    FwPresenterSetTuning(13, 0); FwPresenterSetTuning(15, 1);
    auto single = [&](int level, bool turn) {
        s.send(level);
        return s.draw(level, turn, false, false) && s.picture(s.game, level, turn, false);
    };
    bool off = single(2, false) && single(2, true);
    verdict(off && !stats().running && !stats().extraPresents, "Single warp before presenter startup, stationary and 2 degree turn");
    FwPresenterConfigure(1, 240, 1);
    int checked = 0, inGap = 0;
    uint32_t last = 0;
    std::vector<uint8_t> baseSingle, baseExtra;
    // Check each new capture, including captures made AFTER staging the next frame's different map.
    auto frame = [&](int level, bool turn, int next = 0, bool exact = false, int compare = 0, bool warm = false, bool lateTurn = false) {
        bool ok = s.draw(level, turn, exact, exact, lateTurn);
        if (!ok) return false;
        ok = s.picture(s.game, level, turn, exact);
        if (compare == 1) baseSingle = s.single.px;
        if (compare == 2) ok &= baseSingle == s.single.px;
        uint32_t id = stats().gameFrames;
        int seen = 0;
        int64_t start = qpc();
        uint32_t boundary = 0;
        if (next) { s.send(next); boundary = stats().extraPresents; }
        do {
            MSG msg; while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&msg);
            if (stats().extraPresents > last) {
                FwPresenterDebugInfo info{};
                if (FwPresenterDebugCopyLast(G.capture.Get(), &info) && info.extraIndex > last) {
                    last = info.extraIndex;
                    if (info.gameFrame == id) {
                        if (!s.extra.read(G.capture.Get())) return false;
                        ++seen; ++checked;
                        if (next && last > boundary) ++inGap;
                        ok &= info.hudMethod == int(exact) && fabsf(info.yawDeg - (turn || lateTurn ? 2.0f : 0.0f)) < 0.01f;
                        ok &= s.picture(s.extra, level, turn || lateTurn, exact);
                        if (!turn && !lateTurn) for (size_t i = 0; i < s.game.px.size(); ++i)
                            if (abs(int(s.extra.px[i]) - s.game.px[i]) > 1) { ok = false; break; }
                        if (compare == 1) baseExtra = s.extra.px;
                        if (compare == 2) ok &= baseExtra == s.extra.px;
                    }
                }
            }
            if (!G.gameStateIntact()) { ++C.stateLeaks; G.bindGameState(); }
            ++C.stateChecks;
            Sleep(1);
        } while (qpc() - start < g_qf / 20);
        if (!warm && !seen) printf("  frame %u had no extra capture\n", id);
        return ok && (warm || seen);
    };
    bool warm = true;
    for (int i = 0; i < 14; ++i) { s.send(2); warm &= frame(2, true, 0, false, 0, true); }
    verdict(warm, "presenter startup with light active");
    bool same = frame(0, true, 0, false, 1);
    s.send(0); same &= frame(0, true, 0, false, 2);
    s.send(2, false); same &= frame(0, true, 0, false, 2);
    verdict(same, "zero gain and enable 0 match no event, FP16 single and 8-bit extras bit-exact");
    s.send(2); verdict(frame(2, false), "stationary disc, extras match game within 1/255");
    s.send(2); verdict(frame(2, true), "2 degree turn keeps the disc fixed and moves stripes, game and difference composite");
    s.send(2); verdict(frame(2, false, 0, false, 0, false, true), "2 degree turn only on extra frames, disc fixed over moving stripes");
    pLiDebugPush(-40, 0);
    FwPresenterSetTuning(4, 1); FwPresenterSetTuning(43, 2);
    bool flipped = true;
    for (int i = 0; i < 14; ++i) { s.send(2); flipped &= frame(2, true, 0, true, 0, i < 13); }
    verdict(flipped, "flipped exact HUD composite, lean variant");
    FwPresenterSetTuning(4, 0); FwPresenterSetTuning(43, 0);
    int before = checked;
    bool paired = true;
    s.send(1);
    for (int i = 0; i < 24; ++i) paired &= frame(1 + i % 2, true, i == 23 ? 0 : 2 - i % 2);
    printf("  alternating frames: %d extra captures, %d between event 4 and 1\n", checked - before, inGap);
    verdict(paired && checked - before >= 72 && inGap >= 24, "matching brightness on alternating game frames and their extra frames");
    verdict(frame(0, true, 0, false, 2), "omitted event 4 clears the last gain");
    LightScene resized;
    if (!resized.init(960, 540)) return 2;
    s = std::move(resized);
    s.send(2); bool changed = frame(2, true);
    changed &= frame(0, true);
    verdict(changed, "resized colour, output, depth, gain and back buffer, then no gain");
    FwPresenterConfigure(0, 240, 1);
    s.send(2); g_event(3, nullptr);
    bool released = s.draw(0, true, false, false) && s.picture(s.game, 0, true, false) && single(2, true);
    s.send(1); g_event(3, nullptr);   // release while only the single warp owns textures
    FwPresenterConfigure(1, 240, 1);
    released &= frame(0, true, 0, false, 0, true);
    released &= frame(0, true);
    s.send(1); released &= frame(1, true);
    verdict(released, "off / release / Single warp / release / restart, no stale gain");
    FwPresenterConfigure(0, 240, 1); g_event(3, nullptr);
    FwStatus fs{}; FwGetStatus(&fs);
    printf("  %u single evaluates, %u extra presents (%d checked), %u state checks, %u leaks, %u presenter failures, backend %d\n",
           fs.evalCount, stats().extraPresents, checked, C.stateChecks.load(), C.stateLeaks.load(), stats().failures, g_getBackend ? g_getBackend() : 0);
    verdict(!C.stateLeaks && !C.presentFail && !stats().failures && !stats().running && fs.initOk && !fs.evalFailCount &&
            g_dev->GetDeviceRemovedReason() == S_OK, "game state intact, presenter joined, no warp, Present or device failures");
    printf("\nRESULT: %s (%d failed checks)\n", bad ? "FAIL" : "PASS", bad);
    TerminateProcess(GetCurrentProcess(), bad ? 1 : 0);   // as in quick: leave NGX shutdown order out of the test
    return bad ? 1 : 0;
}

int wmain(int argc, wchar_t** argv) {
    if (argc < 3) { printf("usage: ptest <FwNative.dll> <runtime folder> [quick]\n"); return 2; }
    bool quick = argc > 3 && !wcscmp(argv[3], L"quick");
    g_dlss = argc > 3 && !wcscmp(argv[3], L"dlss");
    setvbuf(stdout, nullptr, _IONBF, 0);
    LARGE_INTEGER qf; QueryPerformanceFrequency(&qf); g_qf = qf.QuadPart;
    timeBeginPeriod(1);
    HMODULE fwm = LoadLibraryW(argv[1]);
    if (!fwm) { printf("cannot load %ls (%lu)\n", argv[1], GetLastError()); return 2; }
    bool okb = bind(fwm, "FwSetup", FwSetup) & bind(fwm, "FwGetRenderEventFunc", FwGetRenderEventFunc) & bind(fwm, "FwGetStatus", FwGetStatus) &
               bind(fwm, "FwFrameSize", FwFrameSize) & bind(fwm, "FwPresenterConfigure", FwPresenterConfigure) & bind(fwm, "FwPresenterGetStats", FwPresenterGetStats) &
               bind(fwm, "FwPresenterSetTuning", FwPresenterSetTuning) & bind(fwm, "FwPresenterDebugVtable", FwPresenterDebugVtable) &
               bind(fwm, "FwPresenterDebugCopyLast", FwPresenterDebugCopyLast) & bind(fwm, "LiStart", pLiStart) & bind(fwm, "LiDebugPush", pLiDebugPush) &
               bind(fwm, "LiTotals", pLiTotals) & bind(fwm, "LiNowQpc", pLiNowQpc) & bind(fwm, "LiRotateView", pLiRotateView) & bind(fwm, "LiGetLast", pLiGetLast) &
               bind(fwm, "LiTranslateView", pLiTranslateView) & bind(fwm, "FwGetLastMove", FwGetLastMove);
    if (!okb) return 2;
    printf("FwFrameSize %d (harness %zu), FwPresenterStats %zu\n", FwFrameSize(), sizeof(FwFrame), sizeof(FwPresenterStats));
    if (FwFrameSize() != (int)sizeof(FwFrame)) return 2;
    wchar_t logDir[MAX_PATH]; GetFullPathNameW(L"log", MAX_PATH, logDir, nullptr);
    // FW_PTEST_BACKEND = 0 automatic (default), 1 NVIDIA only, 2 built-in warp only. FW_PTEST_WARP = 1 runs on Microsoft's
    // software adapter (no NVIDIA driver involved), the nearest thing to a non-RTX card this machine has.
    int wantBackend = _wgetenv(L"FW_PTEST_BACKEND") ? _wtoi(_wgetenv(L"FW_PTEST_BACKEND")) : 0;
    bool softAdapter = _wgetenv(L"FW_PTEST_WARP") && _wtoi(_wgetenv(L"FW_PTEST_WARP")) != 0;
    void (*FwSetWarpBackend)(int) = nullptr; int (*FwGetWarpBackend)() = nullptr;
    bind(fwm, "FwSetWarpBackend", FwSetWarpBackend); bind(fwm, "FwGetWarpBackend", FwGetWarpBackend);
    g_getBackend = FwGetWarpBackend;
    FwPresenterDebugPresents = (decltype(FwPresenterDebugPresents))GetProcAddress(fwm, "FwPresenterDebugPresents");
    FwPresenterDebugCalib = (decltype(FwPresenterDebugCalib))GetProcAddress(fwm, "FwPresenterDebugCalib");
    FwPresenterDebugPacing = (decltype(FwPresenterDebugPacing))GetProcAddress(fwm, "FwPresenterDebugPacing");
    FwPresenterGetLayerStats = (decltype(FwPresenterGetLayerStats))GetProcAddress(fwm, "FwPresenterGetLayerStats");
    if (_wgetenv(L"FW_PTEST_K46")) {
        g_k46 = (float)_wtof(_wgetenv(L"FW_PTEST_K46"));
        printf("tuning 46 (cost probe) = %.1f s for the whole run: %s\n", g_k46, FwPresenterSetTuning(46, g_k46) ? "accepted" : "REFUSED (FwNative without key 46)");
    }
    FwSetNextMove = (decltype(FwSetNextMove))GetProcAddress(fwm, "FwSetNextMove");
    FwHasNextMove = (decltype(FwHasNextMove))GetProcAddress(fwm, "FwHasNextMove");
    {   void* (*getOv)() = (void* (*)())GetProcAddress(fwm, "FwOverlayGetRenderEventFunc");   // optional (0.6.6 and newer)
        int (*ovSize)() = (int (*)())GetProcAddress(fwm, "FwOverlaySize");
        if (getOv && ovSize && ovSize() == (int)sizeof(FwOverlay)) g_ovEvent = (void(__stdcall*)(int, void*))getOv();
        printf("screen-effect overlay export: %s\n", g_ovEvent ? "present" : "absent (FwNative older than 0.6.6)"); }
    int haveFile = FwSetup(argv[2], logDir);
    if (FwSetWarpBackend) FwSetWarpBackend(wantBackend);
    // The test picture stores each pixel's position in its colour, low byte and high bits apart. Blending two neighbours
    // across a multiple of 256 gives a meaningless position, so the position checks need nearest-pixel sampling.
    if (_wgetenv(L"FW_PTEST_SHARP") && _wtoi(_wgetenv(L"FW_PTEST_SHARP")) != 0) { FwPresenterSetTuning(25, 1.0f); printf("built-in warp: nearest-pixel sampling for this run\n"); }
    printf("NVIDIA runtime file in %ls: %s | backend wanted %d | adapter %s\n", argv[2], haveFile ? "found" : "NOT found", wantBackend, softAdapter ? "software (WARP)" : "hardware");
    if (!haveFile && wantBackend == 1) { printf("nvngx_latewarp.dll not found in %ls\n", argv[2]); return 2; }
    g_event = (RenderEventFn)FwGetRenderEventFunc();
    if (pLiStart(LI_BACKEND_SYNTHETIC, nullptr) != LI_BACKEND_SYNTHETIC) { printf("LiStart failed\n"); return 2; }
    if (argc > 3 && !wcscmp(argv[3], L"cost")) return costMode(fwm);   // its own window, device and game (see costMode)

    // a window that is never shown
    WNDCLASSW wc{}; wc.lpfnWndProc = wndProc; wc.hInstance = GetModuleHandleW(nullptr); wc.lpszClassName = L"FwPresenterTest";
    RegisterClassW(&wc);
    g_hwnd = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, wc.lpszClassName, L"", WS_POPUP, 0, 0, SW, SH, nullptr, nullptr, wc.hInstance, nullptr);
    HWND hwnd2 = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, wc.lpszClassName, L"", WS_POPUP, 0, 0, 64, 64, nullptr, nullptr, wc.hInstance, nullptr);
    g_lyHwnd = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, wc.lpszClassName, L"", WS_POPUP, 0, 0, 256, 256, nullptr, nullptr, wc.hInstance, nullptr);
    g_lySoft = softAdapter;
    HRESULT hr = D3D11CreateDevice(nullptr, softAdapter ? D3D_DRIVER_TYPE_WARP : D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, nullptr, 0, D3D11_SDK_VERSION, &g_dev, nullptr, &g_ctx);
    if (FAILED(hr)) { printf("D3D11CreateDevice failed 0x%08lX\n", hr); return 2; }
    ComPtr<IDXGIDevice> dd; g_dev.As(&dd); ComPtr<IDXGIAdapter> ad; dd->GetAdapter(&ad); ComPtr<IDXGIFactory2> fac; ad->GetParent(IID_PPV_ARGS(&fac));
    DXGI_ADAPTER_DESC adesc{}; ad->GetDesc(&adesc); printf("adapter: %ls\n", adesc.Description);
    DXGI_SWAP_CHAIN_DESC1 sd{}; sd.Width = SW; sd.Height = SH; sd.Format = DXGI_FORMAT_R8G8B8A8_UNORM; sd.SampleDesc.Count = 1;
    sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT; sd.BufferCount = 2; sd.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD; sd.Flags = DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING;
    hr = fac->CreateSwapChainForHwnd(g_dev.Get(), g_hwnd, &sd, nullptr, nullptr, &g_sc);
    if (FAILED(hr)) { printf("CreateSwapChainForHwnd failed 0x%08lX\n", hr); return 2; }
    fac->MakeWindowAssociation(g_hwnd, DXGI_MWA_NO_WINDOW_CHANGES | DXGI_MWA_NO_ALT_ENTER);
    void* vtFlip = *(void**)g_sc.Get(); void* vtBlt = nullptr;
    { DXGI_SWAP_CHAIN_DESC1 b = sd; b.Width = b.Height = 64; b.SwapEffect = DXGI_SWAP_EFFECT_DISCARD; b.BufferCount = 1; b.Flags = 0;
      ComPtr<IDXGISwapChain1> s2; if (SUCCEEDED(fac->CreateSwapChainForHwnd(g_dev.Get(), hwnd2, &b, nullptr, nullptr, &s2))) vtBlt = *(void**)s2.Get(); }
    if (!G.init()) { printf("game init failed\n"); return 2; }
    if (argc > 3 && !wcscmp(argv[3], L"light")) return lightMode(fwm);
    if (g_dlss) {   // like the game: its own NGX init comes first, FwNative's is the second one in the process
        const wchar_t* paths[] = {argv[2]};
        NVSDK_NGX_FeatureCommonInfo ci{}; ci.PathListInfo.Path = paths; ci.PathListInfo.Length = 1;
        NVSDK_NGX_Result r = NVSDK_NGX_D3D11_Init(0x606C60Bull, logDir, g_dev.Get(), &ci, (NVSDK_NGX_Version)0x14);
        printf("game-side NGX init (DLSS) = 0x%08X\n", (unsigned)r);
        int avail = 0;
        if (NVSDK_NGX_SUCCEED(r) && NVSDK_NGX_SUCCEED(NVSDK_NGX_D3D11_GetCapabilityParameters(&g_dlssCap))) g_dlssCap->Get("SuperSampling.Available", &avail);
        printf("DLSS available: %d\n", avail);
        if (!avail) { printf("FAIL: DLSS not available, the dlss run proves nothing\n"); return 2; }
    }

    int bad = 0;
    auto verdict = [&](bool ok, const char* fmt, ...) { char b[600]; va_list a; va_start(a, fmt); vsnprintf(b, sizeof b, fmt, a); va_end(a); printf("%s  %s\n", ok ? "PASS" : "FAIL", b); if (!ok) bad++; };

    // ---- saved-pictures burst (tuning 24 = N, the plugin's F8): a new log\burst-<time>[-k] folder with N half-size BMPs
    // (<i>_game.bmp / <i>_extra.bmp) and index.txt (written last, one line per picture). wantExtra: 1 = some extra pictures
    // must be among them (presenter on and showing), 0 = only the game's own.
    auto burstDirs = [&]() {
        std::vector<std::wstring> v; WIN32_FIND_DATAW fd;
        HANDLE h = FindFirstFileW((std::wstring(logDir) + L"\\burst-*").c_str(), &fd);
        if (h != INVALID_HANDLE_VALUE) { do { if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) v.push_back(fd.cFileName); } while (FindNextFileW(h, &fd)); FindClose(h); }
        return v;
    };
    auto burstCheck = [&](int n, int wantExtra, const char* what) {
        std::vector<std::wstring> before = burstDirs();
        uint32_t gb = C.gameBad, sl = C.stateLeaks, pf = C.presentFail, f0 = g_frame.load();
        int64_t t0 = qpc();
        FwPresenterSetTuning(24, float(n));
        std::wstring dir; int lines = 0;
        while (dir.empty() && (qpc() - t0) / double(g_qf) < 10.0) {
            pump(100);
            for (auto& d : burstDirs()) {
                if (std::find(before.begin(), before.end(), d) != before.end()) continue;
                std::wstring full = std::wstring(logDir) + L"\\" + d;
                FILE* f = _wfopen((full + L"\\index.txt").c_str(), L"r");
                if (!f) continue;
                char line[1024]; lines = 0; while (fgets(line, sizeof line, f)) if (line[0] != ' ') lines++;
                fclose(f); dir = full; break;
            }
        }
        double sec = (qpc() - t0) / double(g_qf);
        uint32_t frames = g_frame.load() - f0;
        int game = 0, extra = 0, sizeOk = 0;
        if (!dir.empty()) {
            WIN32_FIND_DATAW fd; HANDLE h = FindFirstFileW((dir + L"\\*.bmp").c_str(), &fd);
            if (h != INVALID_HANDLE_VALUE) {
                do {
                    if (wcsstr(fd.cFileName, L"_game.bmp")) game++; else if (wcsstr(fd.cFileName, L"_extra.bmp")) extra++;
                    FILE* f = _wfopen((dir + L"\\" + fd.cFileName).c_str(), L"rb");
                    if (f) { uint8_t hd[54] = {}; if (fread(hd, 1, 54, f) == 54) { int32_t w, hh; memcpy(&w, hd + 18, 4); memcpy(&hh, hd + 22, 4); if (hd[0] == 'B' && hd[1] == 'M' && w == SW / 2 && hh == SH / 2) sizeOk++; } fclose(f); }
                } while (FindNextFileW(h, &fd));
                FindClose(h);
            }
        }
        bool kindsOk = wantExtra ? (extra > 0 && game > 0) : (extra == 0);
        verdict(!dir.empty() && lines == n && game + extra == n && sizeOk == n && kindsOk && frames >= (uint32_t)(wantExtra ? 1 : n) &&
                C.gameBad == gb && C.stateLeaks == sl && C.presentFail == pf,
                "burst of %d (%s): folder %ls after %.1f s, %d index lines, %d game + %d extra BMPs (%d of size %dx%d), %u game frames meanwhile; game frames intact, state intact, no Present failures",
                n, what, dir.empty() ? L"(none)" : dir.c_str() + wcslen(logDir) + 1, sec, lines, game, extra, sizeOk, SW / 2, SH / 2, frames);
    };

    // ---- pacing: shown rate (game presents + extra presents) against the target, and how evenly the presents are spaced.
    // The "game" runs on an absolute schedule (g_frameUs) and the mouse moves all the time, so every slot has something new.
    // Rate: expected = the target while the game is below it (within 2 %, and not above it by more than 0.5 % measuring
    // noise); no extra frames when the game is at or above it. Spacing (needs FwPresenterDebugPresents): intervals between
    // consecutive presents of any kind, in units of T = 1 / target; share inside [0.5 T, 1.5 T] must be >= 95 %, and
    // "wasted" extra frames (the game's present follows within 0.25 T) at most 1 % of the extras.
    auto pacingPhase = [&](int measureMs) {
        printf("\n== phase 11: pacing. Paced game at fixed rates, mouse moving all the time; shown = game presents + extra presents\n");
        // last plain pair: 6 ms between the render event and Present, as when the game's UI or a blocking Present keeps the window shut.
        // Game-like pairs (cost > 0), from the 11 Dec raid at 4K with the NVIDIA warp: shut 4.7 ms on average, varying by
        // +-4 ms (the shut-time deviation the presenter reports then is 1-2 ms, as in the game log), an extra frame costing 3 ms more than here (tuning key 32,
        // lock and context held), game rate wandering +-wander %. 'fits' means the target should be met. Otherwise
        // expect one extra on frames with room, never more than the target.
        struct Pair { int fps, hz, shutUs, jitUs; float costMs; int wander; bool fits; } pairs[] = {
            {75, 200, 0, 0, 0, 0, true}, {74, 240, 0, 0, 0, 0, true}, {87, 240, 0, 0, 0, 0, true}, {100, 240, 0, 0, 0, 0, true}, {60, 144, 0, 0, 0, 0, true},
            {98, 200, 0, 0, 0, 0, true}, {130, 120, 0, 0, 0, 0, true}, {60, 240, 6000, 0, 0, 0, true},
            {90, 150, 4700, 4000, 3.0f, 0, true}, {90, 240, 4700, 4000, 3.0f, 0, false}, {80, 150, 4700, 4000, 3.0f, 10, true}};
        bool onlyGame = _wgetenv(L"FW_PTEST_PACE") && !wcscmp(_wgetenv(L"FW_PTEST_PACE"), L"game");
        if (FwPresenterSetTuning(32, 0) == 0) printf("  (this FwNative has no test cost key 32: the game-like pairs run WITHOUT the 3 ms extra-frame cost and prove nothing)\n");
        if (!FwPresenterDebugPacing) printf("  (this FwNative has no FwPresenterDebugPacing: planned counts and render-event waits are not reported)\n");
        int checkWas = g_checkExtras.load(); g_checkExtras = 0;
        FwPresenterSetTuning(15, 0);           // no debug capture: the extra frames cost what they cost in the game
        g_pushDx = 2; g_pushDy = 0;
        static int64_t tq[16384]; static uint8_t kd[16384];
        std::vector<int64_t> pt; std::vector<uint8_t> pk;
        for (auto& pr : pairs) {
            bool gameLike = pr.costMs > 0;
            if (onlyGame && !gameLike) continue;
            g_frameUs = 1000000 / pr.fps; g_shutUs = pr.shutUs; g_shutJitterUs = pr.jitUs; g_wanderPct = pr.wander;
            FwPresenterSetTuning(32, pr.costMs); FwPresenterConfigure(1, pr.hz, 1);
            pump(1500);
            double before[19] = {}, dp[19] = {}; if (FwPresenterDebugPacing) FwPresenterDebugPacing(before, 19);
            uint64_t seq = 0;
            if (FwPresenterDebugPresents) while (FwPresenterDebugPresents(seq, tq, kd, 16384, &seq) == 16384) {}
            pt.clear(); pk.clear();
            FwPresenterStats x = stats(); int64_t t0 = qpc();
            g_d3dBlockQ = 0; g_d3dBlockN = 0; g_evLateQ = 0; g_evLateN = 0; g_evFrames = 0;
            for (int left = measureMs; left > 0; left -= 500) {
                pump(left < 500 ? left : 500);
                if (FwPresenterDebugPresents) { int n; while ((n = FwPresenterDebugPresents(seq, tq, kd, 16384, &seq)) > 0) { pt.insert(pt.end(), tq, tq + n); pk.insert(pk.end(), kd, kd + n); if (n < 16384) break; } }
            }
            FwPresenterStats y = stats(); int64_t t1 = qpc(); double sec = (t1 - t0) / double(g_qf);
            double game = (y.gameFrames - x.gameFrames) / sec, extra = (y.extraPresents - x.extraPresents) / sec, shown = game + extra;
            int fields = FwPresenterDebugPacing ? FwPresenterDebugPacing(dp, 19) : 0;
            bool havePace = fields >= 9;
            if (fields >= 19)
                printf("    extras: %.0f planned, %.0f tried, %u shown; %.0f frames fit none (short by %.3f ms avg), shut %.0f, late (includes shown) %.0f, idle %.0f\n",
                       dp[1] - dp[0], dp[15] - before[15], y.extraPresents - x.extraPresents, dp[13], dp[13] ? dp[14] / dp[13] : 0,
                       dp[16] - before[16], dp[17] - before[17], dp[18] - before[18]);
            uint32_t evF = g_evFrames.load(); double blkMs = g_d3dBlockQ.load() * 1000.0 / g_qf, evLateMs = g_evLateQ.load() * 1000.0 / g_qf;
            if (evF) printf("    harness render thread: blocked in its D3D calls %.3f ms per game frame (%u calls over 0.2 ms); render event later than planned by over 0.5 ms in %.1f %% of frames (%.3f ms per game frame)\n",
                            blkMs / evF, g_d3dBlockN.load(), g_evLateN.load() * 100.0 / evF, evLateMs / evF);
            if (pr.shutUs) printf("  (window shut %.1f ms before every game present%s)\n", pr.shutUs / 1000.0, pr.jitUs ? ", varying" : "");
            if (gameLike) printf("  [game-like: shut %.1f +- %.1f ms, extra frame cost +%.1f ms, game rate +-%d %%]\n", pr.shutUs / 1000.0, pr.jitUs / 1000.0, pr.costMs, pr.wander);
            if (havePace && dp[0] > 0)
                printf("    plan: %.2f presents per game frame planned, target asks %.2f (%.0f frames: set by the target %.0f, cut to fit %.0f, caps %.0f); open window %.2f ms, cost %.2f ms; "
                       "render event 1 (%.0f times) waited for our lock %.3f ms avg, %.3f ms worst\n",
                       dp[1] / dp[0], dp[2] / dp[0], dp[0], dp[3], dp[4], dp[5], dp[9], dp[10], dp[6], dp[6] > 0 ? dp[7] / dp[6] : 0.0, dp[8]);
            printf("  game %3d fps / target %3d Hz: measured game %.1f fps + extra %.1f fps = shown %.1f fps (%.1f %% of the target), busy skips %u\n",
                   pr.fps, pr.hz, game, extra, shown, shown * 100.0 / pr.hz, y.skippedBusy - x.skippedBusy);
            if (extra < 1.0 && game < pr.hz * 0.99) {   // diagnostics: is the mouse moving, what does the late build say
                int64_t c0x = 0, c0y = 0, c1x = 0, c1y = 0; pLiTotals(&c0x, &c0y, nullptr, nullptr); pump(100); pLiTotals(&c1x, &c1y, nullptr, nullptr);
                LiResult lr{}; pLiGetLast(&lr);
                printf("  !! no extra frames: mouse moved %lld,%lld counts in 100 ms; last late build applied %d dx %d dy %d age %.1f ms\n",
                       (long long)(c1x - c0x), (long long)(c1y - c0y), lr.applied, lr.dx, lr.dy, lr.ageMs);
            }
            if (game < pr.fps * 0.97) printf("  !! the harness game made only %.1f of %d fps: the machine is busy (another program on the GPU?), so this pair's timing is not meaningful; run it again\n", game, pr.fps);
            if (gameLike) {
                // The planner should request >= 98 % of target / game when the target fits.
                double need = pr.hz / game, planned = havePace && dp[0] > 0 ? dp[1] / dp[0] : 0;
                if (pr.fits) {
                    verdict(fabs(shown - pr.hz) <= 0.02 * pr.hz && shown <= pr.hz * 1.005, "pacing %d/%d game-like: shown %.1f fps within 2 %% of the %d Hz target and not above it", pr.fps, pr.hz, shown, pr.hz);
                    verdict(havePace && planned >= 0.98 * need, "pacing %d/%d game-like: %.2f presents per game frame planned, the target needs %.2f", pr.fps, pr.hz, planned, need);
                } else {
                    // 90/240: the jitter can put the rolling p20 below ~3.6 ms (cost + 0.3 guard + 0.2 start)
                    // for a run of frames. Quick has planned as few as 0.88 extras/frame. Require 95% delivery
                    // excluding only measured no-fit frames, with the same absolute 0.8 floor as 115/240 (a)
                    // so a planner that stops scheduling cannot pass. Older DLLs retain the original 0.9 check.
                    double minExtra = fields >= 19 ? std::max(0.8 * game, 0.95 * (game - dp[13] / sec)) : 0.9 * game;
                    verdict(extra >= minExtra && shown <= pr.hz * 1.005, "pacing %d/%d game-like (target out of reach): shown %.1f fps, need >= %.1f and not above the target", pr.fps, pr.hz, shown, game + minExtra);
                    verdict(havePace && dp[4] > 0.5 * dp[0], "pacing %d/%d game-like: the count was cut to what fits in %.0f of %.0f frames (the log says the target is out of reach)", pr.fps, pr.hz, dp[4], dp[0]);
                }
                // the game must not pay for it: its own rate kept, and render event 1 hardly ever waits for our lock
                verdict(game >= pr.fps * 0.97 * (pr.wander ? 0.9 : 1.0), "pacing %d/%d game-like: the game keeps its rate (%.1f fps)", pr.fps, pr.hz, game);
                verdict(havePace && dp[6] > 0 && dp[7] / dp[6] <= 0.10, "pacing %d/%d game-like: render event 1 waited for our lock %.3f ms avg (at most 0.1 ms), %.3f ms worst", pr.fps, pr.hz, dp[6] > 0 ? dp[7] / dp[6] : 0.0, dp[8]);
            }
            else if (game < pr.hz * 0.99) verdict(fabs(shown - pr.hz) <= 0.02 * pr.hz && shown <= pr.hz * 1.005, "pacing %d/%d: shown %.1f fps within 2 %% of the %d Hz target and not above it", pr.fps, pr.hz, shown, pr.hz);
            else verdict(extra < 1.0, "pacing %d/%d: game %.1f fps at or above the target: %.2f extra frames per second (none expected)", pr.fps, pr.hz, game, extra);
            if (!FwPresenterDebugPresents) { printf("  (this FwNative has no present log: spacing not measured)\n"); continue; }
            if (game >= pr.hz * 0.99) {   // control: the harness game's own steadiness with no extra frames at all
                double P = double(g_qf) / pr.fps; int64_t lastG = 0; uint32_t gN = 0, gOff = 0;
                for (size_t i = 0; i < pt.size(); i++) { if (pt[i] < t0 || pt[i] > t1 || pk[i] != 0) continue; if (lastG) { gN++; double r = (pt[i] - lastG) / P; if (r < 0.75 || r > 1.25) gOff++; } lastG = pt[i]; }
                printf("    harness game, no extra frames (control): %u of %u game-to-game intervals off its period by over 25 %%\n", gOff, gN);
                continue;
            }
            // With the window shut for a while before each game present, the interval from the last extra frame to the game's
            // present cannot be shorter than that shut time: the band's upper end is raised to shut + 0.5 T for that pair.
            double hi = std::max(1.5, pr.shutUs * 1e-6 * pr.hz + 0.5);
            double T = double(g_qf) / pr.hz; std::vector<double> iv; uint32_t nExtra = 0, wasted = 0, inBand = 0; double mn = 1e9, mx = 0, sum = 0, sum2 = 0;
            for (size_t i = 0; i < pt.size(); i++) {
                if (pt[i] < t0 || pt[i] > t1) continue;
                if (pk[i] == 1) { nExtra++; if (i + 1 < pt.size() && pk[i + 1] == 0 && (pt[i + 1] - pt[i]) < 0.25 * T) wasted++; }
                if (i + 1 < pt.size() && pt[i + 1] <= t1) { double d = (pt[i + 1] - pt[i]) / T; iv.push_back(d); sum += d; sum2 += d * d; mn = std::min(mn, d); mx = std::max(mx, d); inBand += d >= 0.5 && d <= hi; }
            }
            if (_wgetenv(L"FW_PTEST_PACEDUMP")) {   // diagnostics: kinds and intervals of the first presents
                printf("    ");
                for (size_t i = 0; i + 1 < pt.size() && i < 90; i++) printf("%c%.2f ", pk[i] ? 'e' : 'G', (pt[i + 1] - pt[i]) / T);
                printf("\n");
            }
            {   // diagnostics: how steady was the harness game itself (game present to game present against its period),
                // and how many wasted extra frames came right before a game present that was itself late
                double P = double(g_qf) / pr.fps; int64_t lastG = 0; uint32_t gN = 0, gOff = 0, wastedLate = 0;
                for (size_t i = 0; i < pt.size(); i++) {
                    if (pt[i] < t0 || pt[i] > t1 || pk[i] != 0) continue;
                    if (lastG) { gN++; double r = (pt[i] - lastG) / P; if (r < 0.75 || r > 1.25) gOff++;
                        if (i > 0 && pk[i - 1] == 1 && (pt[i] - pt[i - 1]) < 0.25 * T && (pt[i] - lastG) > 1.1 * P) wastedLate++; }
                    lastG = pt[i];
                }
                printf("    harness game: %u of %u game-to-game intervals off its period by over 25 %% (hitches of the test program itself); %u of the wasted extras preceded a game present that was over 10 %% late\n", gOff, gN, wastedLate);
            }
            double mean = iv.empty() ? 0 : sum / iv.size(), cv = iv.empty() ? 0 : sqrt(std::max(0.0, sum2 / iv.size() - mean * mean)) / mean;
            std::vector<double> so = iv; std::sort(so.begin(), so.end());
            double p5 = so.empty() ? 0 : so[so.size() * 5 / 100], p95 = so.empty() ? 0 : so[so.size() * 95 / 100];
            printf("    spacing over %zu intervals, in T = %.2f ms: mean %.3f, CV %.3f, min %.2f, 5th pct %.2f, 95th pct %.2f, max %.2f; inside [0.5, %.2f]: %.1f %%; wasted extras %u of %u\n",
                   iv.size(), 1000.0 / pr.hz, mean, cv, mn, p5, p95, mx, hi, iv.empty() ? 0 : inBand * 100.0 / iv.size(), wasted, nExtra);
            if (gameLike) { printf("    (game-like pair: spacing reported, not judged: with a short open window the extra frames sit early in the frame)\n"); continue; }
            verdict(!iv.empty() && inBand >= 0.95 * iv.size() && wasted <= nExtra / 100, "pacing %d/%d spacing: %.1f %% of present intervals inside [0.5 T, %.2f T], %u wasted extra frames of %u",
                    pr.fps, pr.hz, iv.empty() ? 0 : inBand * 100.0 / iv.size(), hi, wasted, nExtra);
        }
        g_pushDx = 0; g_frameUs = 0; g_shutUs = 0; g_shutJitterUs = 0; g_wanderPct = 0; g_frameMs = 40; FwPresenterSetTuning(32, 0);
        FwPresenterConfigure(1, 144, 1); FwPresenterSetTuning(15, 1); pump(300); g_checkExtras = checkWas;
    };

    // ---- pacing above 100 game fps (12 Dec raid, 4K, 240 Hz, NVIDIA warp; `pace` mode only). In the game at 111-132 fps the
    // window shut 5.2-6.5 ms per frame (open part 1.8-2.0 ms, 20th percentile) and the planner showed no extra frame for 14
    // minutes with its cost estimate frozen at 7.48 ms. Cases: (a) 115/240 with a cheap extra frame (+0.8 ms): one fits, at
    // least 0.8 extra per game frame; (b) 115/240 with +3 ms: none fits, so none may be shown and the game keeps its rate;
    // (c) 104/150 with the window shut 1.25 ms: the target fits; (d) the frozen estimate: +7.5 ms for 2 s, then +0.8 ms,
    // measured over the following 6 s, with tuning 46 = 0 (as before: reported) and 46 = 2 (one probe per 2 s: at least
    // 0.6 extra per game frame in the last 4 s). (a)-(c) start on a fresh presenter thread (fresh cost estimate).
    auto paceHighFps = [&]() {
        printf("\n== phase 11b: pacing above 100 game fps (game-like, window shut 5.5 ms; tuning 46 = %.0f for (a)-(c))\n", (double)g_k46);
        int checkWas = g_checkExtras.load(); g_checkExtras = 0;
        FwPresenterSetTuning(15, 0); g_pushDx = 2; g_pushDy = 0; g_wanderPct = 0;
        auto runFor = [&](int ms, double* game, double* extra, double* planned, double* openMs, double* costMs, double* blk) {
            double dp[11] = {}; if (FwPresenterDebugPacing) FwPresenterDebugPacing(dp, 11);
            FwPresenterStats x = stats(); int64_t t0 = qpc();
            g_d3dBlockQ = 0; g_d3dBlockN = 0; g_evFrames = 0;
            pump(ms);
            FwPresenterStats y = stats(); double sec = (qpc() - t0) / double(g_qf);
            *game = (y.gameFrames - x.gameFrames) / sec; *extra = (y.extraPresents - x.extraPresents) / sec;
            bool hp = FwPresenterDebugPacing && FwPresenterDebugPacing(dp, 11) >= 9 && dp[0] > 0;
            *planned = hp ? dp[1] / dp[0] : 0; *openMs = hp ? dp[9] : 0; *costMs = hp ? dp[10] : 0;
            uint32_t evF = g_evFrames.load(); *blk = evF ? g_d3dBlockQ.load() * 1000.0 / g_qf / evF : 0;
        };
        struct Case { const char* name; int fps, hz, shutUs, jitUs; float costMs; int fits; } cases[] = {
            {"(a) one fits", 115, 240, 5500, 500, 0.8f, 1}, {"(b) none fits", 115, 240, 5500, 500, 3.0f, 0}, {"(c) in-game 104/150", 104, 150, 1250, 500, 3.0f, 2}};
        for (auto& c : cases) {
            FwPresenterConfigure(0, 0, 1); pump(200);   // fresh presenter thread: fresh cost estimate
            g_frameUs = 1000000 / c.fps; g_shutUs = c.shutUs; g_shutJitterUs = c.jitUs;
            FwPresenterSetTuning(32, c.costMs); FwPresenterConfigure(1, c.hz, 1);
            pump(1500);
            double game, extra, planned, openMs, costMs, blk;
            runFor(5000, &game, &extra, &planned, &openMs, &costMs, &blk);
            printf("  %s: game %d fps / target %d Hz, shut %.2f +- %.2f ms, extra frame +%.1f ms: measured game %.1f fps + extra %.1f fps (%.2f per game frame), "
                   "%.2f presents per game frame planned, open window %.2f ms, cost %.2f ms; harness render thread blocked in D3D %.3f ms per game frame\n",
                   c.name, c.fps, c.hz, c.shutUs / 1000.0, c.jitUs / 1000.0, c.costMs, game, extra, game > 0 ? extra / game : 0.0, planned, openMs, costMs, blk);
            if (c.fits == 1) verdict(extra >= 0.8 * game && game + extra <= c.hz * 1.005, "pacing %d/%d high-fps %s: %.2f extra per game frame (at least 0.8) and not above the target", c.fps, c.hz, c.name, game > 0 ? extra / game : 0.0);
            else if (c.fits == 2) verdict(fabs(game + extra - c.hz) <= 0.02 * c.hz && game + extra <= c.hz * 1.005, "pacing %d/%d high-fps %s: shown %.1f fps within 2 %% of the target", c.fps, c.hz, c.name, game + extra);
            else verdict(extra <= 0.1 * game, "pacing %d/%d high-fps %s: %.2f extra per game frame (an extra frame does not fit: at most 0.1, probes only)", c.fps, c.hz, c.name, game > 0 ? extra / game : 0.0);
            verdict(game >= c.fps * 0.97, "pacing %d/%d high-fps %s: the game keeps its rate (%.1f fps)", c.fps, c.hz, c.name, game);
        }
        // (d) the frozen estimate, then probes, then probes with snapshot backoff.
        bool haveBackoff = FwPresenterSetTuning(47, 0) != 0 && FwPresenterGetLayerStats;
        for (int pass = 0; pass < (haveBackoff ? 3 : 2); pass++) {
            float k46 = pass ? 2.0f : 0.0f;
            FwPresenterConfigure(0, 0, 1); pump(200);
            if (pass == 2) { FwPresenterSetTuning(47, 1); printf("  (d) repeating with tuning 47 = 1\n"); }
            g_frameUs = 1000000 / 115; g_shutUs = 5500; g_shutJitterUs = 500;
            FwPresenterSetTuning(46, k46); FwPresenterSetTuning(32, 7.5f); FwPresenterConfigure(1, 240, 1);
            double game, extra, planned, openMs, costMs, blk;
            FwLayerStats start{}, end{};
            if (pass == 2) FwPresenterGetLayerStats(&start, sizeof start);
            runFor(2000, &game, &extra, &planned, &openMs, &costMs, &blk);
            if (pass == 2) {
                FwPresenterGetLayerStats(&end, sizeof end);
                uint32_t snaps = end.snapshotFrames - start.snapshotFrames;
                // The first snapshots teach the planner the high cost. Allow for startup, then copies should stop.
                verdict(snaps > 0 && snaps < 0.25 * game * 2, "tuning 47: %u snapshots in 2 s at %.1f fps before the probe", snaps, game);
            }
            printf("  (d) tuning 46 = %.0f, +7.5 ms for 2 s: game %.1f fps + extra %.1f fps, cost estimate %.2f ms\n", k46, game, extra, costMs);
            FwPresenterSetTuning(32, 0.8f);
            double g1, e1, p1, o1, c1, b1, g2, e2, p2, o2, c2, b2;
            runFor(2000, &g1, &e1, &p1, &o1, &c1, &b1);
            runFor(4000, &g2, &e2, &p2, &o2, &c2, &b2);
            printf("  (d) tuning 46 = %.0f, then +0.8 ms: first 2 s %.2f extra per game frame (cost estimate %.2f ms), next 4 s game %.1f fps + extra %.1f fps = %.2f per game frame, "
                   "%.2f planned, cost estimate %.2f ms, open %.2f ms; harness blocked in D3D %.3f ms per game frame\n",
                   k46, g1 > 0 ? e1 / g1 : 0.0, c1, g2, e2, g2 > 0 ? e2 / g2 : 0.0, p2, c2, o2, b2);
            if (pass) verdict(e2 >= 0.6 * g2, "pacing 115/240 frozen cost estimate, tuning 46 = 2: %.2f extra per game frame after the cost fell (at least 0.6)", g2 > 0 ? e2 / g2 : 0.0);
            else printf("  (d) as before (tuning 46 = 0): %s\n", e2 < 0.05 * g2 ? "the estimate stays frozen, no extra frames" : "extra frames came back without a probe");
        }
        if (haveBackoff) FwPresenterSetTuning(47, 0);
        FwPresenterSetTuning(46, g_k46);
        g_pushDx = 0; g_frameUs = 0; g_shutUs = 0; g_shutJitterUs = 0; g_frameMs = 40; FwPresenterSetTuning(32, 0);
        FwPresenterConfigure(1, 144, 1); FwPresenterSetTuning(15, 1); pump(300); g_checkExtras = checkWas;
    };

    // ---- final-blit calibration (11 Dec: a black fade-in locked sRGB->linear and the re-aim was lost for the session).
    // The game's final frame is black, then faded to 30 %, then lit; the blit is plain, then flipped plain. The presenter
    // must not lock a wrong colour step from a dark frame, must recover once the frame is lit, must accept both blits
    // (the flipped one found by the watchdog, without being told), and the re-aim must be visible in the lit cases.
    auto calibPhase = [&]() {
        printf("\n== phase 12: final-blit calibration: black, dark-scene and 30 %% faded final frames, plain and flipped-plain blits (game 25 fps, target 144 Hz)\n");
        if (!FwPresenterDebugCalib) printf("  (this FwNative has no FwPresenterDebugCalib: the state checks below fail, the pixel checks still run)\n");
        auto cal = [&](int* v) { for (int i = 0; i < 10; i++) v[i] = -1; if (FwPresenterDebugCalib) FwPresenterDebugCalib(v, 10); };
        auto calStr = [&](const int* v) { static char b[220]; snprintf(b, sizeof b, "xform %d flipV %d trusted %d, measurements %d, accepted %d, watchdog trips %d; flip test %d cells, pattern match %.2f unflipped / %.2f flipped",
                                                                    v[0], v[1], v[2], v[3], v[4], v[5], v[7], v[8] / 1000.0, v[9] / 1000.0); return b; };
        auto reEnable = [&]() { FwPresenterConfigure(0, 144, 1); pump(100); FwPresenterConfigure(1, 144, 1); };
        auto forget = [&]() { FwPresenterSetTuning(31, 1); };   // tests: as at process start (no transform ever accepted)
        auto lastInfo = [&]() { FwPresenterDebugInfo i{}; FwPresenterDebugCopyLast(nullptr, &i); return i; };
        g_frameMs = 40; g_variant = 0; g_sendEvent2 = 0; g_moveOn = 0; g_useMask = 1; g_lateOff = 0; g_debugView = 0; g_sceneDark = 0;
        FwPresenterSetTuning(2, 0); FwPresenterSetTuning(15, 1); g_checkExtras = 1;
        auto warpShown = [&](const char* what, int ms) {
            uint32_t d0 = C.exDirOk, db = C.exDirBad, v0 = C.exVisible, h0 = C.exHudOk, hb = C.exHudBad;
            pump(ms);
            verdict(C.exDirOk - d0 > 15 && C.exDirBad == db && C.exVisible - v0 > 10 && C.exHudOk - h0 > 15 && C.exHudBad == hb,
                    "%s: re-aim visible: centre is the re-warp in %u extra frames (%u wrong), %u of them differ from the game frame's own view there by over 2 px; HUD intact in %u (%u wrong)",
                    what, C.exDirOk.load() - d0, C.exDirBad.load() - db, C.exVisible.load() - v0, C.exHudOk.load() - h0, C.exHudBad.load() - hb);
        };
        int v[10];
        // A: nothing ever accepted (process start), the real game's flipped blit, and the raid starts on a black frame
        FwPresenterConfigure(0, 144, 1); g_blitFlip = 1; g_blitGain = 0.0f; waitFrames(3);
        g_pushDx = 2; FwPresenterConfigure(1, 144, 1); forget(); pump(2500); cal(v);
        printf("  black, never accepted: %s\n", calStr(v));
        verdict(v[2] == 0 && v[0] == 0 && v[1] == 0 && v[3] >= 2, "black final frame, nothing accepted yet: not trusted, plain not flipped in use (never sRGB->linear, no flip guessed from black), measured again (%d measurements)", v[3]);
        // B: a dark scene (5 %% brightness, exact blit; a night raid): too dark to accept, but the flip-only test must find the flip
        g_blitGain = 1.0f; g_sceneDark = 1; pump(2500); cal(v);
        printf("  dark scene: %s\n", calStr(v));
        verdict(v[0] == 0 && v[1] == 1, "dark scene, flipped blit, nothing accepted before: plain FLIPPED in use (trusted %d) from the flip-only test", v[2]);
        // hudMode 0 while not trusted: the composite stays on (no unmasked guess)
        if (v[2] == 0) { FwPresenterConfigure(1, 144, 0); pump(600); FwPresenterDebugInfo i = lastInfo(); cal(v);
            verdict(v[2] != 0 || i.hudMode == 1, "hudMode 0 while not trusted: extra frames still use the HUD composite (mode %d, trusted %d)", i.hudMode, v[2]);
            FwPresenterConfigure(1, 144, 1); }
        // C: lit
        g_sceneDark = 0; pump(2000); cal(v);
        printf("  lit: %s\n", calStr(v));
        verdict(v[2] == 1 && v[0] == 0 && v[1] == 1, "lit after the dark scene: flipped plain accepted (%s)", calStr(v));
        warpShown("lit, flipped blit", 1500);
        // D: re-enabled on a black, then a 30 %% faded frame: not trusted, the last accepted FLIPPED pair stays in use
        g_blitGain = 0.0f; waitFrames(3); reEnable(); pump(2000); cal(v);
        printf("  re-enabled on black: %s\n", calStr(v));
        verdict(v[2] == 0 && v[0] == 0 && v[1] == 1, "re-enabled on a black frame after flipped plain was accepted: not trusted, flipped plain kept (%s)", calStr(v));
        g_blitGain = 0.3f; pump(1500); cal(v);
        printf("  30 %% faded: %s\n", calStr(v));
        verdict(v[2] == 0 && v[0] == 0 && v[1] == 1, "30 %% faded frame: still not trusted, flipped plain kept (%s)", calStr(v));
        // the one case that tells "last accepted pair kept" from "flip-only guess": the flip-only test now says NOT flipped
        g_blitFlip = 0; pump(1500); cal(v);
        printf("  30 %% faded, blit turned plain: %s\n", calStr(v));
        verdict(v[2] == 0 && v[0] == 0 && v[1] == 1 && v[8] > v[9], "faded, the flip-only test says not flipped (%.2f / %.2f) but a pair was accepted before: the accepted flipped plain is kept, not the guess (%s)", v[8] / 1000.0, v[9] / 1000.0, calStr(v));
        g_blitFlip = 1; pump(300);
        g_blitGain = 1.0f; warpShown("lit after the black / faded re-enable (re-aim from the first lit second on)", 1500); cal(v);
        verdict(v[2] == 1 && v[0] == 0 && v[1] == 1, "lit again: flipped plain accepted again (%s)", calStr(v));
        // E: the blit turns plain, nobody tells the presenter: the watchdog must find it
        int trips0 = v[5]; g_blitFlip = 0; pump(3500); cal(v);
        printf("  plain blit, no request: %s\n", calStr(v));
        verdict(v[2] == 1 && v[0] == 0 && v[1] == 0 && v[5] > trips0, "plain blit, no request: the watchdog tripped and plain was accepted (%s)", calStr(v));
        warpShown("plain blit after the watchdog", 1500);
        // F: never accepted + a 30 %% fade: the flip-only test must not be fooled by the fade, either way round
        g_blitGain = 0.3f; g_blitFlip = 0; forget(); pump(2500); cal(v);
        printf("  never accepted, faded, plain blit: %s\n", calStr(v));
        verdict(v[2] == 0 && v[0] == 0 && v[1] == 0, "never accepted, 30 %% faded plain blit: not trusted, not flipped (%s)", calStr(v));
        g_blitFlip = 1; forget(); pump(2500); cal(v);
        printf("  never accepted, faded, flipped blit: %s\n", calStr(v));
        verdict(v[2] == 0 && v[0] == 0 && v[1] == 1, "never accepted, 30 %% faded flipped blit: not trusted, flipped (%s)", calStr(v));
        // key 28 while not trusted: the composite stays on
        FwPresenterSetTuning(28, 1); pump(600); { FwPresenterDebugInfo i = lastInfo(); cal(v);
            verdict(v[2] == 0 && i.hudMode == 1, "tuning 28 while not trusted: extra frames still use the HUD composite (mode %d)", i.hudMode); }
        FwPresenterSetTuning(28, 0);
        g_blitGain = 1.0f; pump(2000); cal(v);
        verdict(v[2] == 1 && v[0] == 0 && v[1] == 1, "lit: flipped plain accepted (%s)", calStr(v));
        // G: back to the plain blit, asked through key 16
        g_blitFlip = 0; pump(60); FwPresenterSetTuning(16, 1); pump(1500); cal(v);
        printf("  plain again (key 16): %s\n", calStr(v));
        verdict(v[2] == 1 && v[0] == 0 && v[1] == 0, "plain blit after tuning 16: accepted (%s)", calStr(v));
        warpShown("plain blit after tuning 16", 1500);
        // cost-isolation keys 26-29 (and 30, the watchdog switch): each one alone, with its key-off control
        {   bool known = FwPresenterSetTuning(26, 0) && FwPresenterSetTuning(27, 0) && FwPresenterSetTuning(28, 0) && FwPresenterSetTuning(29, 0) && FwPresenterSetTuning(30, 1);
            g_checkExtras = 0;
            auto extrasIn = [&](int ms) { FwPresenterStats x = stats(); pump(ms); FwPresenterStats y = stats(); return y.extraPresents - x.extraPresents; };
            FwPresenterSetTuning(26, 1); pump(200); uint32_t e1 = extrasIn(800);
            FwPresenterSetTuning(26, 2); pump(200); uint32_t e2 = extrasIn(800);
            FwPresenterSetTuning(26, 0); pump(300); uint32_t e0 = extrasIn(800);
            uint32_t f0 = stats().failures;
            verdict(known && e1 == 0 && e2 == 0 && e0 > 20, "diagnose keys 26-30 known (%d); key 26 = 1: %u extra presents in 0.8 s, = 2: %u, back to 0: %u", known, e1, e2, e0);
            auto from = [&]() { g_diagFrom = stats().extraPresents + 2; };
            g_checkExtras = 1;
            // 28: the HUD rectangle is missing from extra frames; off again: intact
            { uint32_t m0 = C.exHudMissing, p0 = C.exHudPresent, o0 = C.exHudOk, b0 = C.exHudBad;
              FwPresenterSetTuning(28, 1); from(); pump(1500);
              uint32_t m1 = C.exHudMissing - m0, p1 = C.exHudPresent - p0;
              FwPresenterSetTuning(28, 0); from(); o0 = C.exHudOk; b0 = C.exHudBad; m0 = C.exHudMissing; pump(1500);
              verdict(m1 > 10 && p1 == 0 && C.exHudOk - o0 > 10 && C.exHudBad == b0 && C.exHudMissing == m0,
                      "key 28 on: HUD rectangle missing in %u extra frames, present in %u; off again: intact in %u (%u wrong)", m1, p1, C.exHudOk.load() - o0, C.exHudBad.load() - b0); }
            // 29: the masked pixel is warped with the scene; off again: held still
            { uint32_t n0 = C.exNoMaskOk, nb = C.exNoMaskBad;
              FwPresenterSetTuning(29, 1); g_diagNoMask = 1; from(); pump(1500);
              uint32_t n1 = C.exNoMaskOk - n0, nb1 = C.exNoMaskBad - nb;
              FwPresenterSetTuning(29, 0); waitFrames(2); from(); g_diagNoMask = 0; uint32_t k0 = C.exMaskOk, kb = C.exMaskBad; pump(1500);
              verdict(n1 > 10 && nb1 == 0 && C.exMaskOk - k0 > 10 && C.exMaskBad == kb,
                      "key 29 on: masked pixel warped with the scene in %u extra frames (%u not); off again: held still in %u (%u wrong)", n1, nb1, C.exMaskOk.load() - k0, C.exMaskBad.load() - kb); }
            // 27: extra frames keep re-warping the copies made when it was switched on. Seen with key 28 on (no composite):
            // the scene turns dark, the extra frames stay bright; off again: dark like the game's frames
            { FwPresenterSetTuning(28, 1); pump(300); FwPresenterSetTuning(27, 1); pump(300);
              g_sceneDark = 1; pump(200); from(); g_probe = 1; uint32_t b0 = C.prBright, d0 = C.prDark, o0 = C.prOther; pump(1500);
              uint32_t b1 = C.prBright - b0, d1 = C.prDark - d0, o1 = C.prOther - o0;
              FwPresenterSetTuning(27, 0); waitFrames(2); from(); b0 = C.prBright; d0 = C.prDark; pump(1500);   // fresh copies from the next game frame on
              uint32_t b2 = C.prBright - b0, d2 = C.prDark - d0;
              g_probe = 0; FwPresenterSetTuning(28, 0); g_sceneDark = 0; from(); pump(300);
              verdict(b1 > 10 && d1 == 0 && d2 > 10 && b2 == 0,
                      "key 27 on (with 28): extra frames show the old lit picture in %u, the current dark one in %u (%u unclear); off again: dark in %u, old picture in %u", b1, d1, o1, d2, b2); }
            uint32_t f1 = stats().failures;
            verdict(f1 == f0, "diagnose keys: failures +%u", f1 - f0);
            cal(v); verdict(v[2] == 1 && v[0] == 0 && v[1] == 0, "after the diagnose keys: plain still trusted (%s)", calStr(v));
            warpShown("after the diagnose keys", 1500);
        }
        g_pushDx = 0; g_blitGain = 1.0f; g_blitFlip = 0; g_sceneDark = 0; pump(200);
    };

    // ---- another layer's swap chain (NVIDIA Smooth Motion: NvPresent64.dll presents on a chain of its own device and the
    // game's chain never reaches the hook). A: both chains present (the game's keeps its extra frames, the other is counted
    // exactly, Present and Present1 once each). B: the game's Present is suppressed while its render events go on: the other
    // chain owns the screen, no snapshot copies, rates reported. C: that chain resized, released and created again on the
    // same window (fails if we kept a reference), presenter stop/start in between. D: the game presents again: recovery.
    auto layerPhase = [&]() {
        printf("\n== phase 13: another layer's swap chain (own device, window and thread; Present and Present1), as NVIDIA Smooth Motion's NvPresent64.dll\n");
        if (!FwPresenterGetLayerStats) { verdict(false, "this FwNative has no FwPresenterGetLayerStats"); return; }
        auto ls = [&]() { FwLayerStats s{}; FwPresenterGetLayerStats(&s, (int)sizeof s); return s; };
        auto lyCmd = [&](int c) { uint32_t a = g_lyAck.load(); g_lyCmd = c; int64_t until = qpc() + 3 * g_qf; while (g_lyAck.load() == a && qpc() < until) pump(5); return g_lyAck.load() != a; };
        static HANDLE lyThread = nullptr;
        if (!lyThread) { uint32_t a = g_lyAck.load(); lyThread = CreateThread(nullptr, 0, layerThread, nullptr, 0, nullptr); int64_t until = qpc() + 5 * g_qf; while (g_lyAck.load() == a && qpc() < until) pump(5); }
        verdict(SUCCEEDED(g_lyCmdHr.load()), "second D3D11 device + flip swap chain on its own window created (0x%08lX)", (long)g_lyCmdHr.load());
        g_frameMs = 40; g_frameUs = 0; g_shutUs = 0; g_skipGamePresent = 0; g_sendEvent2 = 0; g_variant = 0; g_debugView = 0; g_useMask = 1; g_moveOn = 0;
        FwPresenterSetTuning(2, 0); FwPresenterSetTuning(15, 1); FwPresenterSetTuning(32, 0);
        bool fsKey = FwPresenterSetTuning(33, 0) != 0;   // frame statistics of the other chain: off (the default) for part A
        FwPresenterConfigure(1, 144, 1); g_checkExtras = 1; g_pushDx = 2; pump(1500);
        // A: both chains (frame-statistics sampling off, as by default in the game)
        { uint32_t db = C.exDirBad, hb = C.exHudBad, dOk = C.exDirOk; FwPresenterStats p0 = stats(); FwLayerStats a0 = ls(); uint32_t m0 = g_lyMade, m10 = g_lyMade1;
          g_lyIntervalMs = 10; g_lyRun = 1; pump(2600); FwLayerStats mid = ls(); pump(600);   // the rates are ~2 s averages
          g_lyRun = 0; lyCmd(9); pump(20);   // the thread is between two presents now: the counts can be compared exactly
          FwLayerStats a1 = ls(); FwPresenterStats p1 = stats(); uint32_t made = g_lyMade - m0, made1 = g_lyMade1 - m10, counted = a1.layerPresentsTotal - a0.layerPresentsTotal;
          printf("  both chains present: other chain %u presents made (%u of them Present1), %u counted by the hook; through the hook %.1f/s, frame statistics %.1f/s (-1 unknown), game %.1f frames/s (render event), %u thread(s); game's chain: %u extra presents\n",
                 made, made1, counted, mid.layerPresentsPerSec, mid.layerStatsPerSec, mid.gameEventsPerSec, mid.layerThreads, p1.extraPresents - p0.extraPresents);
          verdict(made > 100 && made1 > 40 && counted == made, "other chain: every Present and Present1 counted exactly once (%u made, %u counted)", made, counted);
          verdict(mid.layerActive == 0 && a1.layerActive == 0, "the game's chain presents too: layerActive %d / %d (extra frames stay on)", mid.layerActive, a1.layerActive);
          verdict(p1.extraPresents - p0.extraPresents > 100 && p1.failures == p0.failures && C.exDirBad == db && C.exHudBad == hb && C.exDirOk - dOk > 50,
                  "game's chain with the other chain presenting next to it: %u extra presents, failures +%u, re-aim right in %u (wrong %u), HUD wrong %u",
                  p1.extraPresents - p0.extraPresents, p1.failures - p0.failures, C.exDirOk.load() - dOk, C.exDirBad.load() - db, C.exHudBad.load() - hb);
          verdict(mid.layerPresentsPerSec > 40 && mid.layerPresentsPerSec < 140 && mid.layerThreads >= 1, "rate through the hook %.1f/s (the other thread presents about every 10 ms)", mid.layerPresentsPerSec); }
        { FwLayerStats k = ls(); static uint32_t s0; s0 = k.statsSamples;
          verdict(fsKey && k.layerStatsPerSec == -1.0f, "frame statistics off by default (key 33 = 0): rate reported %.1f (-1 = unknown), %u samples so far", k.layerStatsPerSec, s0); }
        // B: only the other chain reaches the hook (frame-statistics sampling switched on for B-D: key 33 = 1)
        FwPresenterSetTuning(33, 1);
        g_checkExtras = 0; g_lyRun = 1; g_skipGamePresent = 1; pump(1800);
        { FwLayerStats b0 = ls(); FwPresenterStats p0 = stats(); pump(2000); FwLayerStats b1 = ls(); FwPresenterStats p1 = stats();
          printf("  only the other chain: layerActive %d, through the hook %.1f/s, frame statistics %.1f/s (-1 unknown, %u samples), game %.1f frames/s, snapshot copies +%u, skipped +%u, extra presents +%u\n",
                 b1.layerActive, b1.layerPresentsPerSec, b1.layerStatsPerSec, b1.statsSamples - b0.statsSamples, b1.gameEventsPerSec, b1.snapshotFrames - b0.snapshotFrames, b1.snapshotsSkipped - b0.snapshotsSkipped, p1.extraPresents - p0.extraPresents);
          verdict(b0.layerActive == 1 && b1.layerActive == 1, "only the other chain presents: layerActive %d / %d", b0.layerActive, b1.layerActive);
          verdict(b1.snapshotFrames == b0.snapshotFrames && b1.snapshotsSkipped - b0.snapshotsSkipped > 30 && p1.extraPresents == p0.extraPresents,
                  "no snapshot work while it owns the screen: snapshot copies +%u, skipped +%u of the render events, extra presents +%u",
                  b1.snapshotFrames - b0.snapshotFrames, b1.snapshotsSkipped - b0.snapshotsSkipped, p1.extraPresents - p0.extraPresents);
          verdict(b1.gameEventsPerSec > 15 && b1.gameEventsPerSec < 35 && b1.layerPresentsPerSec > 40 && b1.layerPresentsPerSec < 140,
                  "rates reported: game %.1f frames/s from the render event (harness 25), other chain %.1f/s through the hook", b1.gameEventsPerSec, b1.layerPresentsPerSec);
          verdict(b1.statsSamples - b0.statsSamples >= 2 && (b1.layerStatsPerSec == -1.0f || b1.layerStatsPerSec >= 0.0f),
                  "frame statistics sampled %u times in 2 s, reported %.1f/s (-1 = unknown; a hidden window may give none)", b1.statsSamples - b0.statsSamples, b1.layerStatsPerSec);
          verdict(b1.nvPresentLoaded == 0, "NvPresent64.dll reported not loaded in the harness (%d)", b1.nvPresentLoaded); }
        // B2: a layer that only passes the game's frames through (one present per game frame): both measured rates must stay
        // under the 1.25 x game-rate margin the readout uses, so no "frame generation" rate is shown for it
        // Run as in the game: frame-statistics sampling off (key 33 = 0), so the readout can only use the hook count. With it on,
        // PresentCount on this hidden window rose 1.5-4x faster than the presents made: not a rate the readout may show.
        FwPresenterSetTuning(33, 0);
        g_lyIntervalMs = 40; pump(3500);
        { FwLayerStats t = ls(); double g = t.gameEventsPerSec;
          printf("  pass-through layer (one present per game frame): through the hook %.1f/s, frame statistics %.1f/s, game %.1f frames/s\n", t.layerPresentsPerSec, t.layerStatsPerSec, g);
          verdict(t.layerActive == 1 && g > 15 && t.layerPresentsPerSec > 0.6 * g && t.layerPresentsPerSec < 1.25 * g && t.layerStatsPerSec == -1.0f,
                  "pass-through layer: hook %.1f/s and frame statistics %.1f/s stay under 1.25 x the game's %.1f frames/s (the readout shows no driver rate)", t.layerPresentsPerSec, t.layerStatsPerSec, g); }
        FwPresenterSetTuning(33, 1);   // C-D: sampling on again, so the frame-statistics hand-off meets the release/resize cycles
        g_lyIntervalMs = 10; pump(2500);
        // C: resize / release + new chain on the same window, presenter stop/start in between
        { bool ok = true; uint32_t pf0 = g_lyPresentFail; FwPresenterStats f0 = stats(); int cycles = quick ? 6 : 20;
          for (int i = 0; i < cycles; i++) {
              if (!lyCmd(1) || FAILED(g_lyCmdHr.load())) { ok = false; printf("  !! resize of the other chain, cycle %d: 0x%08lX\n", i, (long)g_lyCmdHr.load()); }
              pump(60 + (i % 4) * 37);
              if (!lyCmd(2) || FAILED(g_lyCmdHr.load())) { ok = false; printf("  !! release + new chain on the same window, cycle %d: 0x%08lX (E_ACCESSDENIED: a reference to the old chain was kept)\n", i, (long)g_lyCmdHr.load()); }
              pump(60 + (i % 5) * 113);
              if (i % 3 == 2) { FwPresenterConfigure(0, 144, 1); pump(40); FwPresenterConfigure(1, 144, 1); pump(30); }
          }
          pump(1200);
          FwLayerStats c0 = ls(); pump(1500); FwLayerStats c1 = ls();
          verdict(ok && g_lyPresentFail == pf0 && c1.layerPresentsTotal - c0.layerPresentsTotal > 60 && c1.layerActive == 1 && stats().failures == f0.failures,
                  "%d resize + release/new-chain cycles of the other chain (presenter stop/start every third): all S_OK, the new chains counted (%u in 1.5 s), layerActive %d, failures +%u",
                  cycles, c1.layerPresentsTotal - c0.layerPresentsTotal, c1.layerActive, stats().failures - f0.failures); }
        // D: the game presents again
        g_skipGamePresent = 0; pump(1500);
        { FwLayerStats d0 = ls(); FwPresenterStats p0 = stats(); pump(1500); FwLayerStats d1 = ls(); FwPresenterStats p1 = stats();
          verdict(d0.layerActive == 0 && d1.layerActive == 0 && p1.extraPresents - p0.extraPresents > 50 && d1.snapshotFrames - d0.snapshotFrames > 25,
                  "the game's chain presents again: layerActive %d / %d, %u extra presents in 1.5 s, snapshot copies +%u (recovered by itself)",
                  d0.layerActive, d1.layerActive, p1.extraPresents - p0.extraPresents, d1.snapshotFrames - d0.snapshotFrames); }
        g_checkExtras = 1; pump(300);
        { uint32_t d0 = C.exDirOk, db = C.exDirBad, h0 = C.exHudOk, hb = C.exHudBad; pump(1500);
          verdict(C.exDirOk - d0 > 15 && C.exDirBad == db && C.exHudOk - h0 > 15 && C.exHudBad == hb, "after the recovery: re-aim right in %u extra frames (%u wrong), HUD intact in %u (%u wrong)",
                  C.exDirOk.load() - d0, C.exDirBad.load() - db, C.exHudOk.load() - h0, C.exHudBad.load() - hb); }
        g_lyRun = 0; lyCmd(3); pump(1300);
        { FwLayerStats e = ls(); verdict(e.layerActive == 0 && e.layerPresentsPerSec == 0.0f, "other chain released: layerActive %d, %.1f presents/s reported", e.layerActive, e.layerPresentsPerSec); }
        FwPresenterSetTuning(33, 0);
        g_pushDx = 0; pump(100);
    };

    { double w = mathCheck();
      verdict(w < 1e-3, "LiTranslateView = a view built directly at camera position p + d (2000 random rotations/positions, Unity and plain convention): max element error %.2g", w); }

    HANDLE game = CreateThread(nullptr, 0, gameThread, nullptr, 0, nullptr);
    HANDLE push = CreateThread(nullptr, 0, pushThread, nullptr, 0, nullptr);


    // ---- phase 14: screen-effect overlay (FwOverlay): effects drawn by the game AFTER the warp must stay fixed on screen in
    // extra frames, with the re-warped scene under them; every HUD method; flipped storage; the no-overlay marker; off again.
    auto overlayPhase = [&]() {
        g_say = 8;
        printf("\n== phase 14: screen-effect overlay (effects drawn after the warp): region A inverts, region B = 0.5 in + 0.5, fixed on screen over a turning scene\n");
        if (!g_ovEvent) { verdict(false, "FwOverlayGetRenderEventFunc / FwOverlaySize exported with a matching FwOverlay size"); return; }
        FwPresenterConfigure(1, 144, 1); FwPresenterSetTuning(15, 1); g_moveOn = 0; g_variant = 0; pump(300);
        auto run = [&](const char* what, int ev2, int t23, int legs) {
            g_checkExtras = 0; g_sendEvent2 = ev2; FwPresenterSetTuning(23, float(t23)); pump(400); g_checkExtras = 1;
            uint32_t a0 = C.ovAOk, ab = C.ovABad, b0 = C.ovBOk, bb = C.ovBBad, m0 = C.ovMoved, fb = C.ovFlagBad, o0 = C.ovOutOk, ob = C.ovOutBad,
                     h0 = C.exHudOk, hb = C.exHudBad, s0 = C.xSatOk, sb = C.xSatBad, d0 = C.exDirOk, db = C.exDirBad, mk = C.exMaskOk, mb = C.exMaskBad, x1 = C.xM1, x0 = C.xM0;
            FwPresenterStats sa = stats();
            mouseCycle(legs, 400, 2);
            FwPresenterStats sb2 = stats();
            bool hudOk = ev2 ? (C.xSatOk - s0 > 10 && C.xSatBad == sb) : (C.exHudOk - h0 > 10 && C.exHudBad == hb);
            bool methodOk = ev2 ? (C.xM1 - x1 > 10) : (C.xM0 - x0 > 10);
            verdict(C.ovAOk - a0 > 15 && C.ovABad == ab && C.ovBOk - b0 > 10 && C.ovBBad == bb && C.ovMoved - m0 > 5 && C.ovFlagBad == fb && C.ovOutOk - o0 > 10 && C.ovOutBad == ob,
                    "%s: inverted region exact re-warp under it in %u of %u extra frames (%u where the scene moved over 6 px under it), half region in %u of %u (max channel error %d of 255), next to them plain re-warp in %u (%u wrong); overlay flag wrong %u",
                    what, C.ovAOk.load() - a0, C.ovAOk.load() - a0 + C.ovABad.load() - ab, C.ovMoved.load() - m0, C.ovBOk.load() - b0, C.ovBOk.load() - b0 + C.ovBBad.load() - bb, C.ovBMaxErr.load(),
                    C.ovOutOk.load() - o0, C.ovOutBad.load() - ob, C.ovFlagBad.load() - fb);
            verdict(hudOk && methodOk && C.exDirOk - d0 > 10 && C.exDirBad == db && C.exMaskOk - mk > 10 && C.exMaskBad == mb && sb2.failures == sa.failures,
                    "%s: HUD method %s used, HUD %s, centre %u (%u wrong), masked pixel %u (%u wrong), presenter failures %u",
                    what, ev2 ? "exact" : "difference", hudOk ? "intact" : "WRONG", C.exDirOk.load() - d0, C.exDirBad.load() - db, C.exMaskOk.load() - mk, C.exMaskBad.load() - mb, sb2.failures - sa.failures);
        };
        g_ovFlipStore = 0; g_ovSendFail = 0; g_ovOn = 1; pump(300);
        // the final-blit calibration measured WITH the overlay on screen: it must still accept (the reference gets the overlay too)
        if (FwPresenterDebugCalib) {
            int c0[10] = {}; FwPresenterDebugCalib(c0, 10);
            FwPresenterSetTuning(16, 1); g_pushDx = 2; pump(1500); g_pushDx = 0;
            int c1[10] = {}; FwPresenterDebugCalib(c1, 10);
            verdict(c1[3] > c0[3] && c1[4] > c0[4] && c1[2] == 1 && c1[0] == 0 && c1[1] == 0, "final-blit calibration with the overlay on screen: %d new measurement(s), %d accepted, trusted %d, xform %d flipV %d (plain expected)", c1[3] - c0[3], c1[4] - c0[4], c1[2], c1[0], c1[1]);
        }
        run("difference method (no event 2)", 0, 0, quick ? 6 : 12);
        run("exact method (event 2)", 1, 0, quick ? 6 : 12);
        run("exact method, tuning 23 = 1", 1, 1, quick ? 4 : 8);
        g_ovFlipStore = 1; run("overlay stored upside down (flipV 1)", 1, 0, quick ? 4 : 8); g_ovFlipStore = 0;
        // the marker: effects drawn after the warp but no overlay -> no extra frames from those game frames
        { g_checkExtras = 0; g_ovSendFail = 1; pump(400); FwPresenterStats x = stats(); mouseCycle(4, 400, 2); FwPresenterStats y = stats(); g_ovSendFail = 0; pump(300); g_checkExtras = 1;
          verdict(y.extraPresents - x.extraPresents <= 3 && y.gameFrames - x.gameFrames > 20 && y.failures == x.failures, "no-overlay marker (flipV -1): %u extra presents over %u game frames with the mouse moving (none expected), failures %u", y.extraPresents - x.extraPresents, y.gameFrames - x.gameFrames, y.failures - x.failures); }
        // flipped + sRGB + scaled final blit with the overlay: calibration, exact HUD
        { g_variant = 1; g_wantResize = 1; waitFrames(5); pump(400); uint32_t so = C.xSatOk, sb = C.xSatBad, m1 = C.xM1; FwPresenterStats x = stats();
          mouseCycle(quick ? 4 : 8, 400, 2); FwPresenterStats y = stats();
          verdict(C.xSatOk - so > 10 && C.xSatBad == sb && C.xM1 - m1 > 10 && y.extraPresents - x.extraPresents > 30 && y.failures == x.failures, "flipped/sRGB/scaled blit with the overlay: exact method in %u extra frames, saturated HUD exact in %u (%u wrong), %u extra presents, failures %u",
                  C.xM1.load() - m1, C.xSatOk.load() - so, C.xSatBad.load() - sb, y.extraPresents - x.extraPresents, y.failures - x.failures);
          g_variant = 0; g_wantResize = 1; waitFrames(5); pump(400); }
        // off again: the same pixels are the plain re-warp (exactly the behaviour before 0.6.6)
        // The final blit was just switched back from flipped/sRGB/scaled: until a new measurement is accepted the presenter
        // keeps the last accepted (flipped) transform untrusted and shows the difference composite, which on that wrong
        // transform is the game's own frame (seen: 1 extra frame in 4 of 16 runs on both backends, its centre check failed too, overlay off).
        // Measure again with the mouse moving first, as the calibration step above does, so this checks the overlay only.
        { g_ovOn = 0; g_checkExtras = 0; FwPresenterSetTuning(16, 1); g_pushDx = 2; pump(1500); g_pushDx = 0; pump(400); g_say = 8; g_checkExtras = 1; uint32_t f0 = C.ovOffOk, fb = C.ovOffBad, gb = C.ovFlagBad;
          mouseCycle(quick ? 4 : 8, 400, 2);
          verdict(C.ovOffOk - f0 > 15 && C.ovOffBad == fb && C.ovFlagBad == gb, "overlay off again: region A pixels are the plain re-warp in %u of %u extra frames, overlay flag wrong %u", C.ovOffOk.load() - f0, C.ovOffOk.load() - f0 + C.ovOffBad.load() - fb, C.ovFlagBad.load() - gb); }
        g_sendEvent2 = 0; FwPresenterSetTuning(23, 0); pump(200);
    };
    // ---- "nextmove": movement mode 2 (FwFrame.moveEnable 2 + FwSetNextMove). Not part of quick / full. Game at about 60 fps,
    // moveEnable 2 with a rising moveSerial, FwSetNextMove(serial, d, frame time) right after each render event 1 except for
    // every 5th serial. Extra frames must move the camera from about 0 toward d, along d, never past it and never back within
    // one game frame; a frame whose FwSetNextMove never came shows no translation; the single warp none at all. Then the mouse
    // still (extra frames continue only while the translation grows), tuning 21 = 0 (none), and moveEnable 1 as before.
    auto nextMovePhase = [&]() {
        printf("\n== nextmove: movement mode 2, game about 60 fps, target 240 Hz, d = (%.2f, %.2f, %.2f) m per game frame, FwSetNextMove withheld for every %dth serial\n",
               g_nmD[0], g_nmD[1], g_nmD[2], g_nmEvery.load());
        verdict(FwSetNextMove && FwHasNextMove && FwHasNextMove() == 1, "exports FwSetNextMove and FwHasNextMove present, FwHasNextMove() = %d", FwHasNextMove ? FwHasNextMove() : -1);
        if (!FwSetNextMove) return;
        struct Smp { uint32_t extra, gf; float moveMs, move[3]; };
        // every extra frame's debug info (tuning 15), polled about once a millisecond; info only, no context call
        auto collect = [&](int ms, std::vector<Smp>& v) {
            v.clear(); uint32_t last = 0; int64_t end = qpc() + int64_t(ms) * g_qf / 1000;
            while (qpc() < end) {
                MSG msg; while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&msg);
                FwPresenterDebugInfo i{}; FwPresenterDebugCopyLast(nullptr, &i);
                if (i.extraIndex && i.extraIndex != last) { last = i.extraIndex; v.push_back({i.extraIndex, i.gameFrame, i.moveMs, {i.move[0], i.move[1], i.move[2]}}); }
                Sleep(1);
            }
        };
        struct Res { uint32_t n = 0, skipped = 0, sentN = 0, heldZero = 0, heldBad = 0, mono = 0, monoBad = 0, over = 0, offAxis = 0, msBad = 0, repeats = 0,
                     framesSent = 0, frameFirstLow = 0, frameReachHalf = 0; double maxF = 0; };
        auto eval = [&](const std::vector<Smp>& v, Res& R) {
            uint32_t gfNow = stats().gameFrames, curGf = 0; float prevLen = -1, prevMs = -1; bool haveCur = false, curSent = false; double frameMaxF = 0;
            auto closeFrame = [&]() { if (haveCur && curSent && frameMaxF > 0.5) R.frameReachHalf++; };
            for (const Smp& s : v) {
                const FrameRecord& r = g_rec[s.gf & 255];
                // the record must be this frame's and complete (written after the game's Present, on the game thread)
                if (s.gf + 2 > gfNow || gfNow - s.gf > 200 || !r.valid || r.pgf != s.gf || !r.nmMode) { R.skipped++; continue; }
                R.n++;
                bool first = !haveCur || s.gf != curGf;
                if (first) { closeFrame(); haveCur = true; curGf = s.gf; curSent = r.nmSent; prevLen = -1; prevMs = -1; frameMaxF = 0; }
                double mLen = sqrt(double(s.move[0]) * s.move[0] + double(s.move[1]) * s.move[1] + double(s.move[2]) * s.move[2]);
                if (!r.nmSent) {
                    if (mLen == 0 && s.moveMs == 0) R.heldZero++;
                    else { R.heldBad++; if (R.heldBad <= 6) printf("  extra %u (serial %d, FwSetNextMove withheld): move %.4f,%.4f,%.4f moveMs %.2f, expected none\n", s.extra, r.nmSerial, s.move[0], s.move[1], s.move[2], s.moveMs); }
                    continue;
                }
                R.sentN++;
                if (first) R.framesSent++;
                double d2 = double(r.nmD[0]) * r.nmD[0] + double(r.nmD[1]) * r.nmD[1] + double(r.nmD[2]) * r.nmD[2], dLen = sqrt(d2);
                double f = (double(s.move[0]) * r.nmD[0] + double(s.move[1]) * r.nmD[1] + double(s.move[2]) * r.nmD[2]) / d2;
                double perp = 0;
                for (int k = 0; k < 3; k++) { double e = s.move[k] - f * r.nmD[k]; perp += e * e; }
                perp = sqrt(perp);
                if (f > frameMaxF) frameMaxF = f;
                if (f > R.maxF) R.maxF = f;
                if (first && f < 0.5) R.frameFirstLow++;
                if (mLen > dLen * (1 + 1e-5) + 1e-7 || f > 1 + 1e-5) { R.over++; if (R.over <= 6) printf("  extra %u (serial %d): move %.4f,%.4f,%.4f is past d (f %.4f)\n", s.extra, r.nmSerial, s.move[0], s.move[1], s.move[2], f); }
                if (perp > 1e-5 + 1e-4 * dLen || f < -1e-6) { R.offAxis++; if (R.offAxis <= 6) printf("  extra %u (serial %d): move %.4f,%.4f,%.4f is not along d (f %.4f, %.5f m off)\n", s.extra, r.nmSerial, s.move[0], s.move[1], s.move[2], f, perp); }
                double wantMs = mLen > 0 ? f * r.nmDt : 0.0;   // moveMs = f x dtMs, 0 without a translation
                if (fabs(s.moveMs - wantMs) > 0.01 + 1e-3 * r.nmDt) { R.msBad++; if (R.msBad <= 6) printf("  extra %u (serial %d): moveMs %.3f, f x dtMs is %.3f\n", s.extra, r.nmSerial, s.moveMs, wantMs); }
                if (prevLen >= 0) {
                    if (mLen + 1e-6 >= prevLen) R.mono++;
                    else { R.monoBad++; if (R.monoBad <= 6) printf("  extra %u (serial %d): |move| %.5f m after %.5f m in the same game frame (went back)\n", s.extra, r.nmSerial, mLen, prevLen); }
                    if (s.moveMs == prevMs) R.repeats++;
                }
                prevLen = (float)mLen; prevMs = s.moveMs;
            }
            closeFrame();
        };
        g_frameMs = 16; g_variant = 0; g_sendEvent2 = 0; g_useMask = 1; g_lateOff = 0; g_debugView = 0; g_ovOn = 0;
        g_moveOn = 0; g_velX = 0; g_velY = 0; g_velZ = 0; g_filterOff = 1;
        FwPresenterSetTuning(22, 0); FwPresenterSetTuning(21, 1); FwPresenterSetTuning(42, 0); FwPresenterSetTuning(2, 0); FwPresenterSetTuning(15, 1);
        g_checkExtras = 1; g_nmEvery = 5; g_nmOn = 1;
        FwPresenterConfigure(1, 240, 1);
        g_pushDx = 1; g_pushDy = 0; pump(1500);          // the mouse moves: every slot has something new, also for the withheld frames
        double dp[13] = {}; if (FwPresenterDebugPacing) FwPresenterDebugPacing(dp, 13);   // resets its counters
        uint32_t px0 = C.nmPixOk, pb0 = C.nmPixBad, sg0 = g_nmSgOk, sgb0 = g_nmSgBad;
        std::vector<Smp> v; Res A; FwPresenterStats x = stats();
        for (int i = 0; i < 4; i++) { g_pushDx = (i & 1) ? -1 : 1; collect(2000, v); eval(v, A); }   // turn back and forth: the yaw stays bounded
        g_pushDx = 1;
        FwPresenterStats y = stats();
        int nPace = FwPresenterDebugPacing ? FwPresenterDebugPacing(dp, 13) : 0;
        printf("  mouse moving: %u game frames, %u extra presents; %u extra frames read (%u not judged: record not ready or overwritten), %u from frames with a next position, %u from withheld ones; largest f %.3f\n",
               y.gameFrames - x.gameFrames, y.extraPresents - x.extraPresents, A.n + A.skipped, A.skipped, A.sentN, A.heldZero + A.heldBad, A.maxF);
        verdict(A.sentN > 100 && A.over == 0 && A.offAxis == 0 && A.msBad == 0,
                "next position sent: %u extra frames, the move never past d (%u), always along d (%u off), moveMs = f x dtMs (%u wrong)", A.sentN, A.over, A.offAxis, A.msBad);
        verdict(A.mono > 50 && A.monoBad == 0, "within one game frame the move only grows: %u steps, %u went back", A.mono, A.monoBad);
        verdict(A.framesSent > 20 && A.frameFirstLow * 2 >= A.framesSent && A.frameReachHalf * 2 >= A.framesSent,
                "the move grows from about 0 toward d: first extra frame below half of d in %u of %u game frames, more than half reached in %u",
                A.frameFirstLow, A.framesSent, A.frameReachHalf);
        verdict(A.heldZero > 10 && A.heldBad == 0, "FwSetNextMove withheld: no translation in %u extra frames, %u with one", A.heldZero, A.heldBad);
        verdict(g_nmSgOk - sg0 > 50 && g_nmSgBad == sgb0, "single warp in mode 2: no translation in %u game frames, %u with one", g_nmSgOk.load() - sg0, g_nmSgBad.load() - sgb0);
        verdict(C.nmPixOk - px0 > 50 && C.nmPixBad == pb0, "centre pixel of extra frames = the re-warp with the reported move (flat 20 m surface): %u right, %u wrong", C.nmPixOk.load() - px0, C.nmPixBad.load() - pb0);
        verdict(nPace >= 13 && dp[11] > 0 && dp[12] > 0, "counters (FwPresenterDebugPacing [11] / [12]): next position available in %.0f extra-frame tries, not yet in %.0f (the withheld serials)", dp[11], dp[12]);
        verdict(y.failures == x.failures, "presenter failures: %u", y.failures - x.failures);

        // mouse still: extra frames only while the translation still grows (the idle skip ends them once f = 1)
        g_pushDx = 0; pump(500);
        Res B; x = stats(); int64_t tb = qpc();
        for (int i = 0; i < 2; i++) { collect(2000, v); eval(v, B); }
        y = stats(); double secB = (qpc() - tb) / double(g_qf);
        printf("  mouse still: %.1f game fps, %.1f extra fps; %u extra frames read from frames with a next position, %u from withheld ones\n",
               (y.gameFrames - x.gameFrames) / secB, (y.extraPresents - x.extraPresents) / secB, B.sentN, B.heldZero + B.heldBad);
        verdict(B.sentN > 20 && B.over == 0 && B.offAxis == 0 && B.monoBad == 0 && B.msBad == 0 && B.repeats == 0 && B.heldBad == 0,
                "mouse still: extra frames continue while the move grows (%u), none repeats the previous translation (%u), never past d (%u), along d (%u off), never back (%u), withheld frames without translation (%u wrong)",
                B.sentN, B.repeats, B.over, B.offAxis, B.monoBad, B.heldBad);

        // tuning 21 = 0: no further movement on extra frames = no translation at all in mode 2
        FwPresenterSetTuning(21, 0); g_pushDx = -1; pump(300);
        collect(2000, v);
        g_pushDx = 0;
        { uint32_t none = 0, some = 0;
          for (const Smp& s : v) { if (s.moveMs == 0 && s.move[0] == 0 && s.move[1] == 0 && s.move[2] == 0) none++; else some++; }
          verdict(none > 20 && some == 0, "tuning 21 = 0 in mode 2: no translation in %u extra frames, %u with one", none, some); }
        FwPresenterSetTuning(21, 1);

        // moveEnable 1 again: extrapolation as before (move = velocity x moveMs, the centre pixel the re-warp of that move).
        // Phase 7's velocity, mouse still (extra frames continue while the extrapolation time grows up to moveMaxMs).
        g_pushDx = 0; g_nmOn = 0; g_velX = 3.5f; g_velY = 0.4f; g_velZ = 1.5f; g_moveMaxMs = 60; g_moveOn = 1; pump(500);
        { uint32_t cb = C.mvConsBad, db = C.exDirBad, d0 = C.exDirOk, m1 = 0, m1Bad = 0;
          collect(3000, v);
          float vel[3] = {g_velX.load(), g_velY.load(), g_velZ.load()};
          for (const Smp& s : v) {
              if (s.moveMs <= 0) continue;
              m1++;
              for (int k = 0; k < 3; k++) { float want = vel[k] * s.moveMs * 0.001f; if (fabs(s.move[k] - want) > 1e-4 + 0.01 * fabs(want)) { m1Bad++; break; } }
          }
          verdict(m1 > 20 && m1Bad == 0 && C.mvConsBad == cb && C.exDirOk > d0 && C.exDirBad == db && g_lastSgMs.load() > 0,
                  "moveEnable 1 as before: move = velocity x moveMs in %u extra frames (%u wrong), centre right in %u (%u wrong), single warp translates (%.1f ms)",
                  m1, m1Bad, C.exDirOk.load() - d0, C.exDirBad.load() - db, g_lastSgMs.load()); }
        g_moveOn = 0; g_velX = 0; g_velY = 0; g_velZ = 0; g_pushDx = 0; g_frameMs = 40; pump(200);
    };
    if (argc > 3 && !wcscmp(argv[3], L"nextmove")) {   // movement mode 2 alone (not part of quick / full)
        waitFrames(10);
        nextMovePhase();
        FwPresenterConfigure(0, 0, 1);
        verdict(C.stateLeaks == 0 && C.gameBad == 0 && C.presentFail == 0, "game state intact (%u leaks), game frames intact (%u bad), game Present failures %u", C.stateLeaks.load(), C.gameBad.load(), C.presentFail.load());
        printf("\n%s (%d failed checks)\n", bad ? "RESULT: FAIL" : "RESULT: PASS", bad);
        TerminateProcess(GetCurrentProcess(), bad ? 1 : 0);
    }
    if (argc > 3 && !wcscmp(argv[3], L"overlay")) {  // the screen-effect overlay phase alone
        waitFrames(10);
        overlayPhase();
        FwPresenterConfigure(0, 0, 1);
        verdict(C.stateLeaks == 0 && C.gameBad == 0 && C.presentFail == 0, "game state intact (%u leaks), game frames intact (%u bad), game Present failures %u", C.stateLeaks.load(), C.gameBad.load(), C.presentFail.load());
        printf("\n%s (%d failed checks)\n", bad ? "RESULT: FAIL" : "RESULT: PASS", bad);
        TerminateProcess(GetCurrentProcess(), bad ? 1 : 0);
    }
    if (argc > 3 && !wcscmp(argv[3], L"pace")) {     // the pacing phase alone
        FwPresenterConfigure(1, 144, 1); waitFrames(20);
        pacingPhase(5000);
        if (!_wgetenv(L"FW_PTEST_NOHIGH")) paceHighFps();
        FwPresenterConfigure(0, 0, 1);
        printf("\n%s (%d failed checks)\n", bad ? "RESULT: FAIL" : "RESULT: PASS", bad);
        TerminateProcess(GetCurrentProcess(), bad ? 1 : 0);
    }
    if (argc > 3 && !wcscmp(argv[3], L"calib")) {    // the calibration phase alone
        waitFrames(10);
        calibPhase();
        FwPresenterConfigure(0, 0, 1);
        verdict(C.lastCmp > 20 && C.lastBad == 0, "LiGetLast after extra frames still holds the game frame's own result: %u of %u frames", C.lastCmp.load() - C.lastBad.load(), C.lastCmp.load());
        printf("\n%s (%d failed checks)\n", bad ? "RESULT: FAIL" : "RESULT: PASS", bad);
        TerminateProcess(GetCurrentProcess(), bad ? 1 : 0);
    }
    if (argc > 3 && !wcscmp(argv[3], L"layer")) {    // another layer's swap chain alone
        waitFrames(10);
        layerPhase();
        FwPresenterConfigure(0, 0, 1);
        verdict(C.stateLeaks == 0 && C.gameBad == 0 && C.presentFail == 0, "game state intact (%u leaks), game frames intact (%u bad), game Present failures %u", C.stateLeaks.load(), C.gameBad.load(), C.presentFail.load());
        printf("\n%s (%d failed checks)\n", bad ? "RESULT: FAIL" : "RESULT: PASS", bad);
        TerminateProcess(GetCurrentProcess(), bad ? 1 : 0);
    }
    if (argc > 3 && !wcscmp(argv[3], L"dbg")) {
        FwPresenterSetTuning(15, 1); FwPresenterConfigure(1, 144, 1); g_pushDx = 2; pump(1500);
        for (int v = 0; v < 4; v++) { printf("debug view %d\n", v); FwPresenterSetTuning(2, float(v)); pump(300); g_dump = 4; pump(700); }
        printf("hudMode 0\n"); FwPresenterSetTuning(2, 0); FwPresenterConfigure(1, 144, 0); pump(300); g_dump = 4; pump(700);
        TerminateProcess(GetCurrentProcess(), 0);
    }
    // ---- phase 0: presenter never enabled; the single-warp path alone
    printf("\n== phase 0: presenter off (hook not installed), single warp only\n");
    g_pushDx = 2; waitFrames(quick ? 20 : 60); g_pushDx = 0;
    FwStatus fs{}; FwGetStatus(&fs);
    FwPresenterStats s0 = stats();
    verdict(fs.initOk && fs.evalCount > 0 && fs.evalFailCount == 0, "NGX init ok, %u evaluates, %u failed, feature %ux%u", fs.evalCount, fs.evalFailCount, fs.width, fs.height);
    verdict(C.singleOk > 0 && C.singleBad == 0, "single-warp frames: centre pixel matches the late mouse in %u of %u checked frames", C.singleOk.load(), C.singleOk.load() + C.singleBad.load());
    verdict(s0.running == 0 && s0.extraPresents == 0 && FwPresenterDebugVtable() == nullptr, "presenter idle: running %d, extra presents %u, vtable untouched", s0.running, s0.extraPresents);
    // Single warp, presenter never switched on (the user's F8 case): the request installs the hook; only the game's pictures.
    burstCheck(12, 0, "presenter never on, hook installed by the request");
    verdict(FwPresenterDebugVtable() == vtFlip && stats().running == 0 && stats().extraPresents == 0, "after that burst: hook in place (vtable %p), presenter still idle", FwPresenterDebugVtable());

    // ---- phase 1: presenter on, 25 fps game, 144 Hz target
    printf("\n== phase 1: presenter on, game 25 fps, target 144 Hz, hudMode 1, LiParams mode 1 then 0\n");
    FwPresenterSetTuning(15, 1);   // capture
    FwPresenterConfigure(1, 144, 1);
    void* vtHook = FwPresenterDebugVtable();
    verdict(vtHook == vtFlip && (vtBlt == nullptr || vtHook == vtBlt), "patched vtable %p = flip-model swap chain's %p = blt-model swap chain's %p", vtHook, vtFlip, vtBlt);
    waitFrames(10);
    FwPresenterStats a = stats(); int64_t ta = qpc();
    mouseCycle(quick ? 8 : 40, 500, 2);          // 100 deg/s
    g_liMode = 0;
    mouseCycle(quick ? 8 : 40, 500, 2);
    FwPresenterStats b = stats(); double secs = (qpc() - ta) / double(g_qf);
    double gameHz = (b.gameFrames - a.gameFrames) / secs, extraHz = (b.extraPresents - a.extraPresents) / secs;
    printf("  swap chain: effect %d, %d buffers, flags 0x%X\n", b.swapEffect, b.bufferCount, b.swapFlags);
    printf("  %.1f s: game %.1f Hz, extra presents %.1f Hz, total %.1f Hz (stats: gameHz %.1f presentHz %.1f), skippedBusy %u, failures %u, last warp age %.1f ms, last lock wait %.3f ms\n",
           secs, gameHz, extraHz, gameHz + extraHz, b.gameHz, b.presentHz, b.skippedBusy - a.skippedBusy, b.failures, b.lastWarpAgeMs, b.lastLockWaitMs);
    verdict(gameHz + extraHz > 144 * 0.8 && gameHz + extraHz < 144 * 1.15, "present rate %.1f Hz for a 144 Hz target (game %.1f Hz)", gameHz + extraHz, gameHz);
    verdict(b.failures == 0, "presenter failures: %u", b.failures);
    verdict(C.exChecked > 50 && C.exDirBad == 0, "extra frames: centre pixel at the expected source in %u of %u (max error %.2f px), %u with a late mouse delta",
            C.exDirOk.load(), C.exDirOk.load() + C.exDirBad.load(), C.maxErrMilli.load() / 1000.0, C.exMoved.load());
    verdict(C.rightSign > 0 && C.downSign > 0, "direction: mouse right (+X) -> centre shows a source pixel further RIGHT (scene moves LEFT on screen) [%d]; mouse down (+Y) -> source further DOWN (scene moves UP) [%d]",
            C.rightSign.load(), C.downSign.load());
    verdict(C.exHudOk > 50 && C.exHudBad == 0, "hudMode 1: HUD rectangle intact (frame-coded colour) in %u of %u extra frames", C.exHudOk.load(), C.exHudOk.load() + C.exHudBad.load());
    verdict(C.exMaskOk > 50 && C.exMaskBad == 0, "no-warp mask: masked pixel unmoved in %u of %u extra frames", C.exMaskOk.load(), C.exMaskOk.load() + C.exMaskBad.load());

    // ---- phase 1b: null mask, then the mask again (the NGX parameter block persists between evaluates)
    printf("\n== phase 1b: noWarpMask = null, then the mask again\n");
    g_useMask = 0; pump(300);
    mouseCycle(quick ? 4 : 8, 400, 2);
    verdict(C.exNoMaskOk > 20 && C.exNoMaskBad == 0, "null mask, extra frames: the formerly masked pixel is warped like the rest in %u of %u", C.exNoMaskOk.load(), C.exNoMaskOk.load() + C.exNoMaskBad.load());
    verdict(C.sgNoMaskOk > 3 && C.sgNoMaskBad == 0, "null mask, single-warp frames: same, %u of %u", C.sgNoMaskOk.load(), C.sgNoMaskOk.load() + C.sgNoMaskBad.load());
    g_useMask = 1; pump(300);
    { uint32_t m0 = C.exMaskOk, b0 = C.exMaskBad, s0m = C.sgMaskOk, s0b = C.sgMaskBad;
      mouseCycle(quick ? 4 : 8, 400, 2);
      verdict(C.exMaskOk - m0 > 20 && C.exMaskBad == b0 && C.sgMaskOk - s0m > 3 && C.sgMaskBad == s0b, "mask back on: masked pixel unmoved in %u extra frames (%u wrong) and %u single-warp frames (%u wrong)",
              C.exMaskOk.load() - m0, C.exMaskBad.load() - b0, C.sgMaskOk.load() - s0m, C.sgMaskBad.load() - s0b); }

    // ---- phase 2: HUD mask debug view
    printf("\n== phase 2: debug view 1 (HUD mask)\n");
    g_debugView = 1; FwPresenterSetTuning(2, 1); pump(200);
    C.dbgMaskOk = 0; C.dbgMaskBad = 0;
    mouseCycle(4, 400, 2);
    verdict(C.dbgMaskOk > 10 && C.dbgMaskBad == 0, "HUD mask: white in the HUD rectangle, black in the scene, in %u of %u frames", C.dbgMaskOk.load(), C.dbgMaskOk.load() + C.dbgMaskBad.load());
    FwPresenterSetTuning(2, 0); pump(200); g_debugView = 0;

    // ---- phase 3: hudMode 0
    printf("\n== phase 3: hudMode 0 (HUD-less extra frames)\n");
    g_checkExtras = 0; FwPresenterConfigure(1, 144, 0); pump(300); g_checkExtras = 1;
    mouseCycle(4, 400, 2);
    verdict(C.exHudMissing > 10, "hudMode 0: HUD absent in %u extra frames, present in %u (expected: absent, debug only)", C.exHudMissing.load(), C.exHudPresent.load());
    g_checkExtras = 0; FwPresenterConfigure(1, 144, 1); pump(300); g_checkExtras = 1;

    // ---- phase 4: stop / start cycles while the game runs
    printf("\n== phase 4: stop/start cycles\n");
    g_pushDx = 2; bool cyclesOk = true; int cycles = quick ? 5 : 25;
    for (int i = 0; i < cycles; i++) {
        FwPresenterConfigure(0, 144, 1);
        FwPresenterStats x = stats(); pump(120); FwPresenterStats y = stats();
        if (x.running || y.extraPresents != x.extraPresents) { cyclesOk = false; printf("  cycle %d: running %d, extra presents moved %u -> %u while off\n", i, x.running, x.extraPresents, y.extraPresents); }
        FwPresenterConfigure(1, 144, 1);
        pump(i % 3 == 0 ? 30 : 400); FwPresenterStats z = stats();
        if (!z.running || (i % 3 != 0 && z.extraPresents == y.extraPresents)) { cyclesOk = false; printf("  cycle %d: running %d, no extra presents after restart (%u)\n", i, z.running, z.extraPresents); }
    }
    g_pushDx = 0;
    verdict(cyclesOk, "%d stop/start cycles: thread gone and no extra presents while off, presenting again after each start", cycles);
    uint32_t singleBefore = C.singleOk;
    FwPresenterConfigure(0, 144, 1); g_pushDx = 2; waitFrames(40); g_pushDx = 0;
    verdict(C.singleOk > singleBefore && C.singleBad == 0, "single-warp path with the presenter switched off again: %u more frames correct, %u wrong", C.singleOk.load() - singleBefore, C.singleBad.load());
    FwPresenterConfigure(1, 144, 1);

    // ---- phase 5: resize, and a final blit that scales, flips and converts to sRGB
    printf("\n== phase 5: ResizeBuffers to 1600x900; final blit flipped + linear->sRGB + scaled\n");
    uint32_t hudOkBefore = C.exHudOk, hudBadBefore = C.exHudBad;
    g_variant = 1; g_wantResize = 1; waitFrames(5);
    FwPresenterStats r0 = stats();
    mouseCycle(quick ? 4 : 12, 400, 2);
    FwPresenterStats r1 = stats();
    verdict(g_resizeOk == 1 && g_resizeFail == 0, "ResizeBuffers returned S_OK with the presenter running");
    verdict(r1.extraPresents - r0.extraPresents > 50 && r1.failures == 0, "after the resize: %u extra presents, failures %u", r1.extraPresents - r0.extraPresents, r1.failures);
    verdict(C.exHudOk - hudOkBefore > 20 && C.exHudBad == hudBadBefore, "scaled/flipped/sRGB blit: HUD rectangle intact in %u extra frames, wrong in %u", C.exHudOk.load() - hudOkBefore, C.exHudBad.load() - hudBadBefore);
    g_debugView = 1; FwPresenterSetTuning(2, 1); pump(200); C.dbgMaskOk = 0; C.dbgMaskBad = 0;
    mouseCycle(4, 400, 2);
    verdict(C.dbgMaskOk > 10 && C.dbgMaskBad == 0, "scaled/flipped/sRGB blit: HUD mask right in %u of %u frames (auto calibration found the blit)", C.dbgMaskOk.load(), C.dbgMaskOk.load() + C.dbgMaskBad.load());
    FwPresenterSetTuning(2, 0); pump(200); g_debugView = 0;
    g_variant = 0; g_wantResize = 1; waitFrames(5);
    verdict(g_resizeOk == 2 && g_resizeFail == 0, "ResizeBuffers back to 1280x720 returned S_OK");

    // ---- phase 6: fast game, high target: many frames, much lock contention
    printf("\n== phase 6: game 100 fps, target 400 Hz\n");
    g_frameMs = 10; FwPresenterConfigure(1, 400, 1); g_liMode = 1;
    FwPresenterSetTuning(11, 0);   // lock timeout 0: every collision with the game's lock is a skipped frame
    waitFrames(20);
    FwPresenterStats c0 = stats(); int64_t tc = qpc();
    mouseCycle(quick ? 8 : 60, 400, 1);
    FwPresenterStats c1 = stats(); secs = (qpc() - tc) / double(g_qf);
    printf("  %.1f s: game %.1f Hz, extra %.1f Hz, skippedBusy %u, failures %u\n", secs, (c1.gameFrames - c0.gameFrames) / secs, (c1.extraPresents - c0.extraPresents) / secs, c1.skippedBusy - c0.skippedBusy, c1.failures);
    verdict((c1.gameFrames - c0.gameFrames + c1.extraPresents - c0.extraPresents) / secs > 250, "present rate %.1f Hz for a 400 Hz target at 100 fps", (c1.gameFrames - c0.gameFrames + c1.extraPresents - c0.extraPresents) / secs);

    FwPresenterSetTuning(11, 1);

    // ---- phase 7: movement warp (camera translation), old HUD method (no render event 2)
    g_say = 8;
    printf("\n== phase 7: movement warp. Near surface %.0f m, far %.0f m, camera turned and pitched, velocity off the world axes\n", kNearZ, kFarZ);
    g_frameMs = 40; FwPresenterConfigure(1, 144, 1); g_liMode = 1;
    // A fixed, non-trivial yaw and pitch, the same in every run: 30 deg right, 8 deg down. The velocity below then moves the
    // camera 2.3 m/s sideways and 3.0 m/s TOWARDS the surfaces, which is the case where the runtime's parallax is least exact.
    { int64_t cx = 0, cy = 0; pLiTotals(&cx, &cy, nullptr, nullptr); g_offX = cx - 600; g_offY = cy - 160; pump(400);
      printf("  camera yaw %.1f deg, pitch %.1f deg\n", (cx - g_offX.load()) * kDegPerCount, (cy - g_offY.load()) * kDegPerCount); }
    FwPresenterSetTuning(22, 0); g_filterOff = 1;       // velocity used as sent, so the harness knows d = v * t
    auto settle = [&] { pump(300); };
    // control: movement on, velocity zero, mouse idle -> nothing to show
    g_moveMaxMs = 60; g_velX = 0; g_velY = 0; g_velZ = 0; g_moveOn = 1; settle();
    { FwPresenterStats x = stats(); pump(1500); FwPresenterStats y = stats();
      verdict(y.extraPresents - x.extraPresents <= 3, "standing still, mouse idle: %u extra presents in 1.5 s (idle skip intact)", y.extraPresents - x.extraPresents); }
    g_velX = 3.5f; g_velY = 0.4f; g_velZ = 1.5f; settle();
    { uint32_t n0 = C.mvExNearOk, f0 = C.mvExFarOk, s0n = C.mvSgNearOk, s0f = C.mvSgFarOk, d0 = C.exDirOk, db = C.exDirBad, hb = C.exHudBad, h0 = C.exHudOk, mk = C.exMaskOk, mb = C.exMaskBad;
      FwPresenterStats x = stats(); int64_t t0 = qpc(); pump(quick ? 3000 : 8000); FwPresenterStats y = stats(); double sec = (qpc() - t0) / double(g_qf);
      verdict((y.extraPresents - x.extraPresents) / sec > 30, "moving, mouse idle: extra presents continue, %.1f per second (game %.1f fps)", (y.extraPresents - x.extraPresents) / sec, (y.gameFrames - x.gameFrames) / sec);
      verdict(C.mvExNearOk - n0 > 30 && C.mvExNearBad == 0, "extra frames, NEAR surface (2 points): pixels where a true re-render at p+d puts them (2 px + 10 %% of the shift) in %u of %u", C.mvExNearOk.load() - n0, C.mvExNearOk.load() - n0 + C.mvExNearBad.load());
      verdict(C.mvExFarOk - f0 > 30 && C.mvExFarBad == 0 && C.exDirOk - d0 > 30 && C.exDirBad == db, "extra frames, FAR surface (off-centre point and centre): %u of %u, centre %u of %u", C.mvExFarOk.load() - f0, C.mvExFarOk.load() - f0 + C.mvExFarBad.load(), C.exDirOk.load() - d0, C.exDirOk.load() - d0 + C.exDirBad.load() - db);
      verdict(C.mvSgNearOk - s0n > 3 && C.mvSgNearBad == 0 && C.mvSgFarOk - s0f > 3 && C.mvSgFarBad == 0, "single-warp frames: near %u of %u, far %u of %u", C.mvSgNearOk.load() - s0n, C.mvSgNearOk.load() - s0n + C.mvSgNearBad.load(), C.mvSgFarOk.load() - s0f, C.mvSgFarOk.load() - s0f + C.mvSgFarBad.load());
      double n = double(std::max<int64_t>(1, C.mvN.load())) * 1000.0;
      printf("  translation only (%lld extra frames): mean shift of the shown source, near point %.2f px (true re-render %.2f), far centre %.2f px (true re-render %.2f)\n",
             (long long)C.mvN.load(), C.mvNearMeasMilli / n, C.mvNearExpMilli / n, C.mvFarMeasMilli / n, C.mvFarExpMilli / n);
      printf("  translation only: max position error against a true re-render %.2f px (worst %.1f %% of the shift)\n", C.mvMaxTrueMilli / 1000.0, C.mvMaxTruePermille / 10.0);
      verdict(C.mvN > 20 && C.mvSign == (int)C.mvN.load() && fabs(C.mvNearExpMilli / n) > 10 && fabs(C.mvNearMeasMilli / n) > 3 * fabs(C.mvFarMeasMilli / n),
              "parallax: near shift has the re-render's sign in %d of %lld frames, mean near shift %.1f px is over 3x the far shift %.1f px", C.mvSign.load(), (long long)C.mvN.load(), C.mvNearMeasMilli / n, C.mvFarMeasMilli / n);
      verdict(C.mvCons > 20 && C.mvConsBad == 0, "native translation = sent velocity x reported time in %u of %u frames (both paths)", C.mvCons.load() - C.mvConsBad.load(), C.mvCons.load());
      verdict(C.exHudOk - h0 > 30 && C.exHudBad == hb && C.exMaskOk - mk > 30 && C.exMaskBad == mb, "while moving: HUD rectangle intact in %u extra frames (%u wrong), masked pixel unmoved in %u (%u wrong)", C.exHudOk.load() - h0, C.exHudBad.load() - hb, C.exMaskOk.load() - mk, C.exMaskBad.load() - mb);
      // moving and turning very slowly (one count = 0.05 deg every 20 ms): is the pure-translation deviation tied to an exactly unrotated target?
      { int64_t keepT = C.mvMaxTrueMilli.exchange(0), keepP = C.mvMaxTruePermille.exchange(0); uint32_t a0 = C.mvExNearOk + C.mvExNearBad;
        g_slowPush = 20; pump(quick ? 2500 : 5000); g_slowPush = 0; pump(300);
        printf("  moving + turning 2.5 deg/s (%u extra frames): max error against a true re-render %.2f px (worst %.1f %% of the shift)\n", C.mvExNearOk + C.mvExNearBad - a0, C.mvMaxTrueMilli / 1000.0, C.mvMaxTruePermille / 10.0);
        atomicMax(C.mvMaxTrueMilli, keepT); atomicMax(C.mvMaxTruePermille, keepP); }
      // moving AND turning
      { int64_t keepT = C.mvMaxTrueMilli.exchange(0), keepP = C.mvMaxTruePermille.exchange(0);
      n0 = C.mvExNearOk; f0 = C.mvExFarOk; s0n = C.mvSgNearOk; uint32_t mv0 = C.exMoved;
      mouseCycle(quick ? 4 : 12, 400, 2);
      verdict(C.mvExNearOk - n0 > 30 && C.mvExNearBad == 0 && C.mvExFarOk - f0 > 30 && C.mvExFarBad == 0 && C.exDirBad == db && C.mvSgNearBad == 0 && C.mvSgFarBad == 0 && C.exMoved - mv0 > 20,
              "moving and turning: near %u, far %u extra frames right (%u/%u wrong), %u of them with a late mouse delta; single-warp near/far wrong %u/%u; centre wrong %u",
              C.mvExNearOk.load() - n0, C.mvExFarOk.load() - f0, C.mvExNearBad.load(), C.mvExFarBad.load(), C.exMoved.load() - mv0, C.mvSgNearBad.load(), C.mvSgFarBad.load(), C.exDirBad.load() - db);
      printf("  moving + turning 100 deg/s: max position error against a true re-render %.2f px (worst %.1f %% of the shift)\n", C.mvMaxTrueMilli / 1000.0, C.mvMaxTruePermille / 10.0);
      atomicMax(C.mvMaxTrueMilli, keepT); atomicMax(C.mvMaxTruePermille, keepP); } }
    // the cap: the single warp is already at moveMaxMs, so extra frames have nothing new while the mouse is idle
    g_moveMaxMs = 10; settle();
    { FwPresenterStats x = stats(); pump(1500); FwPresenterStats y = stats();
      verdict(fabs(g_lastSgMs.load() - 10.0f) < 0.01f && y.extraPresents - x.extraPresents <= 3 && C.mvSgNearBad == 0, "moveMaxMs 10: single warp extrapolates %.2f ms, %u extra presents in 1.5 s with an idle mouse (same image), near pixels still right", g_lastSgMs.load(), y.extraPresents - x.extraPresents); }
    g_moveMaxMs = 60;
    // tuning 21 = 0: extra frames keep the single warp's translation and do not extrapolate further
    FwPresenterSetTuning(21, 0); settle();
    { FwPresenterStats x = stats(); pump(1500); FwPresenterStats y = stats(); uint32_t n0 = C.mvExNearOk, c0 = C.mvCons;
      mouseCycle(4, 400, 2);
      verdict(y.extraPresents - x.extraPresents <= 3 && C.mvExNearOk - n0 > 20 && C.mvExNearBad == 0 && C.mvConsBad == 0 && C.mvCons > c0,
              "tuning 21 = 0: %u extra presents in 1.5 s with an idle mouse; while turning, %u extra frames keep the game frame's translation (%u wrong)", y.extraPresents - x.extraPresents, C.mvExNearOk.load() - n0, C.mvExNearBad.load()); }
    FwPresenterSetTuning(21, 1);
    // tuning 22: the low-pass on the velocity
    g_velX = 0; g_velY = 0; g_velZ = 0; g_checkExtras = 0; FwPresenterSetTuning(22, 50); g_filterOff = 0; waitFrames(12);
    g_velX = 3.5f; g_velY = 0.4f; g_velZ = 1.5f; waitFrames(16);
    { uint32_t f1 = g_frame.load(); int first = -1; float sent = 0;
      for (uint32_t k = f1 - 16; k <= f1 - 8; k++) if (g_spdSent[k & 255] > 3 && g_spdSent[(k - 1) & 255] == 0) { first = int(k); sent = g_spdSent[k & 255]; }
      float r0 = first >= 0 && sent > 0 ? g_spd[first & 255] / sent : -1, r8 = first >= 0 && sent > 0 ? g_spd[(first + 8) & 255] / sent : -1;
      verdict(first >= 0 && r0 > 0.3f && r0 < 0.8f && r8 > 0.95f && r8 < 1.01f, "tuning 22 = 50 ms: after a velocity step the single warp uses %.0f %% of it on the first frame (40 ms frames: 55 %% expected) and %.0f %% eight frames later", r0 * 100, r8 * 100); }
    FwPresenterSetTuning(22, 0); g_filterOff = 1; waitFrames(4); g_checkExtras = 1;

    // ---- phase 8: exact HUD from the pre-UI / post-UI pair (render event 2), scene turning and moving under it
    g_say = 8;
    printf("\n== phase 8: exact HUD (render event 2): opaque saturated, 50 %% white and opaque mid-colour rectangles over a moving warped scene\n");
    g_sendEvent2 = 1; pump(400);
    { uint32_t m1 = C.xM1, d0 = C.exDirOk, db = C.exDirBad, nb = C.mvExNearBad, n0 = C.mvExNearOk, mk = C.exMaskOk, mb = C.exMaskBad;
      mouseCycle(quick ? 8 : 24, 400, 2);
      verdict(C.xM1 - m1 > 50, "exact method used in %u extra frames", C.xM1.load() - m1);
      verdict(C.xSatOk > 50 && C.xSatBad == 0, "opaque HUD rectangle with a saturated channel: the game's pixels exactly in %u of %u extra frames", C.xSatOk.load(), C.xSatOk.load() + C.xSatBad.load());
      verdict(C.xTransOk > 50 && C.xTransBad == 0 && C.xTransMoved > 20, "50 %% white rectangle: the RE-WARPED scene under it in %u of %u extra frames (max channel error %d of 255 after un-blending; %u frames where it differs from the un-warped position by over 6 px)",
              C.xTransOk.load(), C.xTransOk.load() + C.xTransBad.load(), C.xTransMaxErr.load(), C.xTransMoved.load());
      verdict(C.exDirOk - d0 > 50 && C.exDirBad == db && C.mvExNearOk - n0 > 50 && C.mvExNearBad == nb && C.exMaskOk - mk > 50 && C.exMaskBad == mb, "scene pixels are the re-warp: centre %u (%u wrong), near surface %u (%u wrong), masked pixel %u (%u wrong)",
              C.exDirOk.load() - d0, C.exDirBad.load() - db, C.mvExNearOk.load() - n0, C.mvExNearBad.load() - nb, C.exMaskOk.load() - mk, C.exMaskBad.load() - mb);
      printf("  50 %% rectangle samples whose source lies within 32 px of the screen edge (not part of the check): %u, of which %u did not show the re-warped scene (the runtime fills in the un-warped picture there)\n", C.xEdge.load(), C.xEdgeOff.load());
      printf("  MEASURED LIMIT, opaque mid-colour rectangle (no saturated channel): exact in %u extra frames, off in %u, worst channel error %d of 255 (the minimum-alpha estimate is a lower bound)\n", C.xMidExact.load(), C.xMidOff.load(), C.xMidMax.load()); }
    g_checkExtras = 0; g_debugView = 1; FwPresenterSetTuning(2, 1); pump(200); C.xDbgOk = 0; C.xDbgBad = 0; g_checkExtras = 1;
    mouseCycle(4, 400, 2);
    verdict(C.xDbgOk > 10 && C.xDbgBad == 0, "coverage view: 1.0 in the saturated opaque rectangle, 0.5 in the 50 %% one, exactly 0 on every scene sample, in %u of %u frames", C.xDbgOk.load(), C.xDbgOk.load() + C.xDbgBad.load());
    g_checkExtras = 0; FwPresenterSetTuning(2, 0); pump(200); g_debugView = 0; g_checkExtras = 1;
    // same with the flipped + sRGB + scaled final blit (the game is calibrated flipV 1)
    { g_variant = 1; g_wantResize = 1; waitFrames(5); pump(400);
      uint32_t so = C.xSatOk, sb = C.xSatBad, m1 = C.xM1; int rok = g_resizeOk.load();
      mouseCycle(quick ? 4 : 12, 400, 2);
      verdict(C.xSatOk - so > 20 && C.xSatBad == sb && C.xM1 - m1 > 20, "flipped/sRGB/scaled blit: exact method in %u extra frames, saturated opaque rectangle exact in %u (%u wrong)", C.xM1.load() - m1, C.xSatOk.load() - so, C.xSatBad.load() - sb);
      g_checkExtras = 0; g_debugView = 1; FwPresenterSetTuning(2, 1); pump(200); C.xDbgOk = 0; C.xDbgBad = 0; g_checkExtras = 1;
      mouseCycle(4, 400, 2);
      verdict(C.xDbgOk > 10 && C.xDbgBad == 0, "flipped/sRGB/scaled blit, coverage view right in %u of %u frames", C.xDbgOk.load(), C.xDbgOk.load() + C.xDbgBad.load());
      g_checkExtras = 0; FwPresenterSetTuning(2, 0); pump(200); g_debugView = 0; g_checkExtras = 1;
      g_variant = 0; g_wantResize = 1; waitFrames(5); pump(400);
      verdict(g_resizeFail == 0 && g_resizeOk.load() == rok + 1, "ResizeBuffers twice with the pre-UI snapshot in use: S_OK both times, 0 failed"); }

    // ---- phase 9: fallbacks. Event 2 still sent but tuning 20 = 0; then tuning 20 = 1 and no event 2
    printf("\n== phase 9: fallback to the difference method (tuning 20 = 0; then no render event 2)\n");
    FwPresenterSetTuning(20, 0); pump(400);
    { uint32_t h0 = C.exHudOk, hb = C.exHudBad, m1 = C.xM1, m0 = C.xM0;
      mouseCycle(quick ? 4 : 8, 400, 2);
      verdict(C.xM0 - m0 > 20 && C.xM1 == m1 && C.exHudOk - h0 > 20 && C.exHudBad == hb, "tuning 20 = 0 with event 2 sent: old method in %u extra frames (exact in %u), HUD rectangle intact in %u, wrong in %u", C.xM0.load() - m0, C.xM1.load() - m1, C.exHudOk.load() - h0, C.exHudBad.load() - hb); }
    FwPresenterSetTuning(20, 1); g_sendEvent2 = 0; pump(400);
    { uint32_t h0 = C.exHudOk, hb = C.exHudBad, m1 = C.xM1, m0 = C.xM0;
      mouseCycle(quick ? 4 : 8, 400, 2);
      verdict(C.xM0 - m0 > 20 && C.xM1 == m1 && C.exHudOk - h0 > 20 && C.exHudBad == hb, "tuning 20 = 1 without event 2: old method in %u extra frames (exact in %u), HUD rectangle intact in %u, wrong in %u", C.xM0.load() - m0, C.xM1.load() - m1, C.exHudOk.load() - h0, C.exHudBad.load() - hb); }
    // ---- phase 10: paths next to the main ones
    printf("\n== phase 10: event 2 across stop/start, tuning 23 = 1, translation with late.enable = 0\n");
    g_say = 8; g_sendEvent2 = 1; pump(400);
    { bool ok = true; uint32_t gb = C.gameBad, sl = C.stateLeaks; FwPresenterStats f0 = stats();
      g_pushDx = 2; g_checkExtras = 0;
      for (int i = 0; i < (quick ? 4 : 10); i++) {
          FwPresenterConfigure(0, 144, 1); FwPresenterStats x = stats(); pump(150); FwPresenterStats y = stats();   // event 2 keeps coming while the presenter is off
          if (x.running || y.extraPresents != x.extraPresents) ok = false;
          FwPresenterConfigure(1, 144, 1); pump(i % 2 ? 60 : 400); FwPresenterStats z = stats();
          if (!z.running || (i % 2 == 0 && z.extraPresents == y.extraPresents)) ok = false;
      }
      g_pushDx = 0; pump(400); g_checkExtras = 1;
      uint32_t m1 = C.xM1, so = C.xSatOk, sb = C.xSatBad;
      mouseCycle(4, 400, 2);
      verdict(ok && C.gameBad == gb && C.stateLeaks == sl && stats().failures == f0.failures && C.xM1 - m1 > 20 && C.xSatOk - so > 20 && C.xSatBad == sb,
              "render event 2 sent through %d stop/start cycles (also while off): no extra presents while off, game frames and state intact, failures %u; afterwards exact method in %u extra frames, saturated rectangle exact in %u (%u wrong)",
              quick ? 4 : 10, stats().failures - f0.failures, C.xM1.load() - m1, C.xSatOk.load() - so, C.xSatBad.load() - sb); }
    FwPresenterSetTuning(23, 1); pump(400);
    { uint32_t so = C.xSatOk, sb = C.xSatBad, to = C.xTransOk, tb = C.xTransBad, d0 = C.exDirOk, db = C.exDirBad, nb = C.mvExNearBad;
      mouseCycle(quick ? 4 : 8, 400, 2);
      verdict(C.xSatOk - so > 20 && C.xSatBad == sb && C.xTransOk - to > 15 && C.xTransBad == tb && C.exDirOk - d0 > 20 && C.exDirBad == db && C.mvExNearBad == nb,
              "tuning 23 = 1 (exact coverage, difference against X(reference)): saturated rectangle exact in %u (%u wrong), 50 %% rectangle right in %u (%u wrong), centre %u (%u wrong)",
              C.xSatOk.load() - so, C.xSatBad.load() - sb, C.xTransOk.load() - to, C.xTransBad.load() - tb, C.exDirOk.load() - d0, C.exDirBad.load() - db); }
    FwPresenterSetTuning(23, 0); g_sendEvent2 = 0;
    g_lateOff = 1; pump(400);
    { uint32_t n0 = C.mvSgNearOk, nb = C.mvSgNearBad, f0 = C.mvSgFarOk, fb = C.mvSgFarBad, s0 = C.singleOk, sbad = C.singleBad; FwPresenterStats x = stats();
      waitFrames(quick ? 40 : 100); FwPresenterStats y = stats();
      verdict(C.mvSgNearOk - n0 > 5 && C.mvSgNearBad == nb && C.mvSgFarOk - f0 > 5 && C.mvSgFarBad == fb && C.singleOk - s0 > 5 && C.singleBad == sbad && y.extraPresents == x.extraPresents && g_lastSgMs.load() > 0,
              "late.enable = 0, moveEnable = 1: the single warp still translates (%.1f ms): near %u of %u, far %u of %u, centre %u of %u; no extra presents (%u)",
              g_lastSgMs.load(), C.mvSgNearOk.load() - n0, C.mvSgNearOk.load() - n0 + C.mvSgNearBad.load() - nb, C.mvSgFarOk.load() - f0, C.mvSgFarOk.load() - f0 + C.mvSgFarBad.load() - fb,
              C.singleOk.load() - s0, C.singleOk.load() - s0 + C.singleBad.load() - sbad, y.extraPresents - x.extraPresents); }
    g_lateOff = 0; pump(300);

    g_moveOn = 0; g_velX = 0; g_velY = 0; g_velZ = 0; pump(200);
    overlayPhase();
    printf("  movement checks, whole run: max position error against a true re-render %.2f px (worst %.1f %% of the shift); %u point checks skipped (source off its surface or at the screen edge)\n", C.mvMaxTrueMilli / 1000.0, C.mvMaxTruePermille / 10.0, C.mvSkipped.load());

    calibPhase();
    pacingPhase(quick ? 3000 : 6000);
    layerPhase();

    if (g_dlss) verdict(g_dlssEvals > 1000 && g_dlssFails == 0, "DLSS evaluated %u times on the game thread next to the presenter, %u failed", g_dlssEvals.load(), g_dlssFails.load());
    // ---- end
    FwPresenterConfigure(1, 144, 1); g_pushDx = 2; pump(600);
    burstCheck(16, 1, "presenter on and showing extra frames, mouse moving");
    FwPresenterConfigure(0, 0, 1); g_pushDx = 0; pump(200);
    burstCheck(10, 0, "presenter switched off again, hook still in place");
    {   // the 3 s line: nothing reaches the hook, so nothing is saved, one line says why, and the request does not linger
        auto logHas = [&](const char* s) { std::string all; FILE* f = _wfopen((std::wstring(logDir) + L"\\fwnative.log").c_str(), L"r"); if (f) { char b[1024]; while (fgets(b, sizeof b, f)) all += b; fclose(f); } return all.find(s) != std::string::npos; };
        std::vector<std::wstring> before = burstDirs();
        g_skipGamePresent = 1; pump(200);
        FwPresenterSetTuning(24, 8); pump(3600);
        bool said = logHas("burst asked 3 s ago, nothing saved: no picture went to the screen through the hook");
        g_skipGamePresent = 0; pump(1500);
        bool none = burstDirs().size() == before.size();
        verdict(said && none, "burst asked while no game Present reaches the hook: the 3 s line names the reason (%s), and no folder appears once the game presents again (%s)", said ? "yes" : "NO", none ? "none" : "ONE DID");
        // a burst still collecting after 3 s (10 fps game, 40 pictures asked) is cut there and written with what it has
        g_frameMs = 100; pump(300);
        before = burstDirs(); int64_t t0 = qpc();
        FwPresenterSetTuning(24, 40);
        std::wstring dir; int lines = 0, bmps = 0;
        while (dir.empty() && (qpc() - t0) / double(g_qf) < 8.0) {
            pump(100);
            for (auto& d : burstDirs()) {
                if (std::find(before.begin(), before.end(), d) != before.end()) continue;
                std::wstring full = std::wstring(logDir) + L"\\" + d;
                FILE* f = _wfopen((full + L"\\index.txt").c_str(), L"r"); if (!f) continue;
                char line[400]; while (fgets(line, sizeof line, f)) if (line[0] != ' ') lines++;
                fclose(f); dir = full;
                WIN32_FIND_DATAW fd; HANDLE h = FindFirstFileW((full + L"\\*.bmp").c_str(), &fd);
                if (h != INVALID_HANDLE_VALUE) { do bmps++; while (FindNextFileW(h, &fd)); FindClose(h); }
                break;
            }
        }
        double sec = (qpc() - t0) / double(g_qf);
        g_frameMs = 40; pump(300);
        verdict(!dir.empty() && lines >= 15 && lines < 40 && bmps == lines && logHas("burst still collecting 3 s after it was asked"),
                "burst of 40 at a 10 fps game: cut at 3 s and written with what it had: %d pictures, %d index lines, after %.1f s", bmps, lines, sec);
    }
    FwPresenterConfigure(0, 0, 1);
    FwPresenterStats e = stats();
    g_quit = true; WaitForSingleObject(game, 5000); WaitForSingleObject(push, 1000);
    printf("\n== totals\n");
    printf("  game frames %u (presenter saw %u), extra presents %u, skippedBusy %u, failures %u\n", g_frame.load(), e.gameFrames, e.extraPresents, e.skippedBusy, e.failures);
    verdict(C.stateLeaks == 0, "state leak check: game's bound state intact in %u of %u checks (16 per frame, between its draws)", C.stateChecks.load() - C.stateLeaks.load(), C.stateChecks.load());
    verdict(C.canvasBad == 0 && C.canvasChecks > 0, "game's own draws landed where they should: %u of %u canvas read-backs", C.canvasChecks.load() - C.canvasBad.load(), C.canvasChecks.load());
    verdict(C.gameBad == 0 && C.gameChecks > 0, "game frames intact at Present (back buffer read back): %u of %u", C.gameChecks.load() - C.gameBad.load(), C.gameChecks.load());
    verdict(C.singleBad == 0, "single-warp frames correct: %u of %u", C.singleOk.load(), C.singleOk.load() + C.singleBad.load());
    verdict(C.sgMaskBad == 0 && C.sgMaskOk > 0, "single-warp frames, masked pixel unmoved: %u of %u", C.sgMaskOk.load(), C.sgMaskOk.load() + C.sgMaskBad.load());
    verdict(C.presentFail == 0, "game Present failures: %u", C.presentFail.load());
    verdict(C.lastCmp > 20 && C.lastBad == 0, "LiGetLast after extra frames still holds the game frame's own result: %u of %u frames", C.lastCmp.load() - C.lastBad.load(), C.lastCmp.load());
    HRESULT removed = g_dev->GetDeviceRemovedReason();
    verdict(removed == S_OK, "GetDeviceRemovedReason = 0x%08lX", removed);
    verdict(e.running == 0, "presenter thread joined");
    FwGetStatus(&fs);
    printf("  single-warp evaluates %u, failed %u\n", fs.evalCount, fs.evalFailCount);
    printf("warp backend used: %s\n", !g_getBackend ? "?" : g_getBackend() == 2 ? "built-in" : g_getBackend() == 1 ? "NVIDIA" : "none");
    printf("\n%s (%d failed checks)\n", bad ? "RESULT: FAIL" : "RESULT: PASS", bad);
    fflush(stdout);
    // The swap chain goes away with the process; leaving through TerminateProcess keeps the NGX shutdown order out of the test.
    TerminateProcess(GetCurrentProcess(), bad ? 1 : 0);
    return bad ? 1 : 0;
}
