// FwNative: calls NVIDIA Frame Warp (nvngx_latewarp.dll, NGX feature 15) on Unity's own D3D11 device.
// Driven from the BepInEx plugin through CommandBuffer.IssuePluginEventAndData, so the single-warp path
// runs on Unity's render thread. The optional re-warp presenter lives in presenter.cpp.
// Ships no NVIDIA code: the user supplies the DLL.
#include <windows.h>
#include <d3d11.h>
#include <dxgi.h>
#include <pdh.h>
#include <pdhmsg.h>
#include <vector>
#include <wrl/client.h>
#include <cstdio>
#include <cstdarg>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <atomic>
#include <string>
#include <nvsdk_ngx.h>
#define FW_NATIVE_EXPORT_LIGHT_SIZE   // the harness includes the ABI but resolves this optional export dynamically
#include "fwshared.h"

using Microsoft::WRL::ComPtr;
extern "C" float LiGetInputDelayMs();   // lateinput.cpp (linked into this DLL; not in lateinput.h)

static volatile int g_waitGpu = 0;
static volatile float g_lastGpuWaitMs = 0;

namespace {
const unsigned long long kAppId = 231313132ull;  // NVIDIA's public sample application id
fw::Lock g_mx;
std::mutex g_logMx;
std::wstring g_dllDir, g_logDir;
FILE* g_log = nullptr;
FwStatus g_st{};
ID3D11Device* g_dev = nullptr;
NVSDK_NGX_Parameter* g_params = nullptr;
NVSDK_NGX_Handle* g_feature = nullptr;
float g_mats[4][16];
// Which warp does the work: NVIDIA's runtime (needs its file and a card it accepts) or the built-in compute shader.
std::atomic<int> g_backendWant{0};   // 0 automatic (NVIDIA when it starts, else built-in), 1 NVIDIA only, 2 built-in only
bool g_haveRuntimeFile = false;      // nvngx_latewarp.dll is in the runtime folder
bool g_ngxTried = false, g_ngxOk = false;
int g_backendLogged = -1;
bool g_faulted = false;             // the render event threw once: off for the rest of the run
// Clean edge fill (FwSetCleanEdgeFill): 0 off (default) = the fills as before; bits 1 built-in warp, 2 NVIDIA holes, 4 NVIDIA dither pixels
std::atomic<int> g_cleanBits{0};
bool g_postFaulted = false;         // the post pass threw once: off for the rest of the run
bool useOwn() {
    int want = g_backendWant.load();
    if (want == 2) return true;
    if (want == 1) return false;
    return !g_haveRuntimeFile || (g_ngxTried && !g_ngxOk);
}
uint32_t g_frameId = 0;
// camera translation ("movement warp")
float g_velFilt[3] = {};          // low-passed FwFrame.camVelocity (tuning 22)
int64_t g_velQpc = 0;             // late.sinceQpc of the frame g_velFilt belongs to; 0 = no history
float g_lastMove[3] = {}, g_lastMoveMs = 0;   // what the last single warp applied
// Tuning 45 (latency measurement), render thread under g_mx: QPC at this frame's LiBuildTargetView (0 = not called or not
// measuring) and the input delay read right after it.
int64_t g_latBuildQpc = 0; float g_latDelayMs = 0;
// Movement mode 2: the next camera position, handed over by FwSetNextMove on Unity's main thread. A tiny ring under its own
// SRWLOCK: the writer (main thread) and the readers (presenter, render thread) hold it for a few copies only; nothing else
// is ever taken under it, so the main thread never waits on fw::mutex() or the D3D lock.
struct NmEntry { int32_t serial; float d[3]; float dtMs; int64_t setQpc; bool valid; };
SRWLOCK g_nmLock = SRWLOCK_INIT;
NmEntry g_nm[4] = {};
uint32_t g_nmNext = 0;                        // under g_nmLock
std::atomic<uint32_t> g_nmRejected{0};

// Lock held. out = the velocity both paths extrapolate with for this frame (zero when movement is off).
void filterVelocity(const FwFrame& f, float* out) {
    out[0] = out[1] = out[2] = 0;
    const float* v = f.camVelocity;
    if (f.moveEnable != 1 || !std::isfinite(v[0]) || !std::isfinite(v[1]) || !std::isfinite(v[2])) { g_velQpc = 0; return; }
    float tau = fw::tuning(22);
    double dt = g_velQpc ? (f.late.sinceQpc - g_velQpc) / (double)LiQpcFreq() : -1.0;
    if (tau <= 0 || dt <= 0 || dt > 0.25) memcpy(g_velFilt, v, 12);            // filter off, first frame, or a gap: start from the raw value
    else { float a = 1.0f - expf(float(-dt * 1000.0 / tau)); for (int i = 0; i < 3; i++) g_velFilt[i] += (v[i] - g_velFilt[i]) * a; }
    g_velQpc = f.late.sinceQpc;
    // below 2 cm/s the camera counts as standing still (also ends the filter's tail), in both paths
    if (g_velFilt[0] * g_velFilt[0] + g_velFilt[1] * g_velFilt[1] + g_velFilt[2] * g_velFilt[2] > 0.02f * 0.02f) memcpy(out, g_velFilt, 12);
}

bool initNgx(ID3D11Device* dev) {
    g_ngxTried = true; g_ngxOk = false;
    const wchar_t* paths[] = {g_dllDir.c_str()};
    NVSDK_NGX_FeatureCommonInfo common{};
    common.PathListInfo.Path = paths;
    common.PathListInfo.Length = 1;
    common.LoggingInfo.MinimumLoggingLevel = NVSDK_NGX_LOGGING_LEVEL_ON;
    NVSDK_NGX_Result r = NVSDK_NGX_D3D11_Init(kAppId, g_logDir.c_str(), dev, &common, NVSDK_NGX_Version_API);
    g_st.initResult = (uint32_t)r;
    fw::logf("NVSDK_NGX_D3D11_Init = 0x%08X (device %p)", (unsigned)r, (void*)dev);
    if (NVSDK_NGX_FAILED(r)) return false;

    ComPtr<IDXGIDevice> dxgiDev; ComPtr<IDXGIAdapter> adapter;
    if (SUCCEEDED(dev->QueryInterface(IID_PPV_ARGS(&dxgiDev))) && SUCCEEDED(dxgiDev->GetAdapter(&adapter))) {
        NVSDK_NGX_FeatureDiscoveryInfo info{};
        info.SDKVersion = NVSDK_NGX_Version_API;
        info.FeatureID = NVSDK_NGX_Feature_Reserved15;
        info.Identifier.IdentifierType = NVSDK_NGX_Application_Identifier_Type_Application_Id;
        info.Identifier.v.ApplicationId = kAppId;
        info.ApplicationDataPath = g_logDir.c_str();
        info.FeatureInfo = &common;
        NVSDK_NGX_FeatureRequirement req{};
        r = NVSDK_NGX_D3D11_GetFeatureRequirements(adapter.Get(), &info, &req);
        g_st.requirementsResult = (uint32_t)r;
        g_st.featureSupported = (uint32_t)req.FeatureSupported;
        fw::logf("GetFeatureRequirements = 0x%08X FeatureSupported=0x%X MinHW=0x%X MinOS=%s", (unsigned)r, (unsigned)req.FeatureSupported,
             req.MinHWArchitecture, req.MinOSVersion);
    }
    r = NVSDK_NGX_D3D11_AllocateParameters(&g_params);
    fw::logf("AllocateParameters = 0x%08X", (unsigned)r);
    if (NVSDK_NGX_FAILED(r) || !g_params) return false;
    g_ngxOk = true;
    return true;
}

// Returns true when the runtime wrote f.output this frame.
bool evaluate(const FwFrame& f, ID3D11Device* dev, ID3D11DeviceContext* ctx, LiResult* lr, const float* vel, float* moveMsOut) {
    auto* color = static_cast<ID3D11Resource*>(f.color);
    auto* depth = static_cast<ID3D11Resource*>(f.depth);
    auto* output = static_cast<ID3D11Resource*>(f.output);
    auto* mask = static_cast<ID3D11Resource*>(f.noWarpMask);
    if (!g_st.initTried) {
        D3D11_TEXTURE2D_DESC cd{}, dd{}, od{}, md{};
        ComPtr<ID3D11Texture2D> t;
        if (SUCCEEDED(color->QueryInterface(IID_PPV_ARGS(&t)))) t->GetDesc(&cd);
        if (SUCCEEDED(depth->QueryInterface(IID_PPV_ARGS(&t)))) t->GetDesc(&dd);
        if (SUCCEEDED(output->QueryInterface(IID_PPV_ARGS(&t)))) t->GetDesc(&od);
        if (mask && SUCCEEDED(mask->QueryInterface(IID_PPV_ARGS(&t)))) t->GetDesc(&md);
        fw::logf("first frame: colour %ux%u fmt %u bind 0x%X | depth %ux%u fmt %u bind 0x%X | output %ux%u fmt %u bind 0x%X | mask %ux%u fmt %u", cd.Width, cd.Height,
             cd.Format, cd.BindFlags, dd.Width, dd.Height, dd.Format, dd.BindFlags, od.Width, od.Height, od.Format, od.BindFlags, md.Width, md.Height, md.Format);
        g_st.initTried = 1; g_dev = dev;
    }
    if (dev != g_dev) {
        // Another graphics device than the one everything was set up on (the game rebuilt it). Nothing here can be used on
        // it: report "not running" so the hook shows the game's own picture instead of an output nobody writes.
        static bool said = false;
        if (!said) { said = true; fw::logf("the game's graphics device changed: Frame Warp stays off until the game is restarted"); }
        g_st.initOk = 0;
        return false;
    }
    if (g_faulted) { g_st.initOk = 0; return false; }
    // NVIDIA's runtime is started once, and only when it is wanted and its file is there.
    if (!g_ngxTried && g_haveRuntimeFile && g_backendWant.load() != 2) initNgx(dev);
    bool own = useOwn();
    g_st.initOk = own ? (fw::ownReady(dev) ? 1 : 0) : (g_ngxOk ? 1 : 0);
    int backend = !g_st.initOk ? 0 : own ? 2 : 1;
    if (backend != g_backendLogged) {
        g_backendLogged = backend;
        fw::logf("warp backend: %s", backend == 2 ? "built-in (any graphics card)" : backend == 1 ? "NVIDIA Frame Warp runtime" :
                 own ? "none (the built-in warp could not start)" : !g_haveRuntimeFile ? "none (NVIDIA only was chosen and nvngx_latewarp.dll is missing)" : "none (NVIDIA's runtime did not start on this card)");
    }
    if (!g_st.initOk) return false;

    NVSDK_NGX_Parameter* p = g_params;
    if (own) { g_st.width = f.width; g_st.height = f.height; }
    else if (!g_feature || g_st.width != f.width || g_st.height != f.height) {
        if (g_feature) { NVSDK_NGX_D3D11_ReleaseFeature(g_feature); g_feature = nullptr; }
        p->Set("Latewarp.Output.Width", f.width);
        p->Set("Latewarp.Output.Height", f.height);
        NVSDK_NGX_Result r = NVSDK_NGX_D3D11_CreateFeature(ctx, NVSDK_NGX_Feature_Reserved15, p, &g_feature);
        g_st.createResult = (uint32_t)r;
        fw::logf("CreateFeature(15) %ux%u = 0x%08X", f.width, f.height, (unsigned)r);
        if (NVSDK_NGX_FAILED(r)) {
            // NVIDIA's runtime started but refuses the warp on this card. Automatic: the built-in warp takes over in this
            // same event (the hook stops sending frames once it sees "not running", so there may be no next one).
            g_feature = nullptr; g_ngxOk = false;
            own = useOwn();
            if (!own || !fw::ownReady(dev)) { g_st.initOk = 0; return false; }
            g_st.initOk = 1;
            fw::logf("warp backend: built-in (NVIDIA's runtime refused the warp on this card)"); g_backendLogged = 2;
        }
        g_st.width = f.width; g_st.height = f.height;
    }

    // Like Reflex 2: let the GPU finish this frame first, so the mouse is sampled as late as possible.
    if (f.late.enable && g_waitGpu) {
        D3D11_QUERY_DESC qd{D3D11_QUERY_EVENT, 0};
        ComPtr<ID3D11Query> q;
        if (SUCCEEDED(dev->CreateQuery(&qd, &q))) {
            LARGE_INTEGER t0, t1, fq; QueryPerformanceFrequency(&fq); QueryPerformanceCounter(&t0);
            ctx->End(q.Get()); ctx->Flush();
            BOOL done = FALSE;
            for (;;) {
                if (ctx->GetData(q.Get(), &done, sizeof(done), 0) == S_OK && done) break;
                QueryPerformanceCounter(&t1);
                if ((t1.QuadPart - t0.QuadPart) * 1000 / fq.QuadPart > 100) break;   // never stall longer than 100 ms
                YieldProcessor();
            }
            QueryPerformanceCounter(&t1);
            g_lastGpuWaitMs = (float)((t1.QuadPart - t0.QuadPart) * 1000.0 / fq.QuadPart);
        }
    }
    // Look-ahead (moveSerial == 1 with moveEnable 0 / 1, see baseViewOf): the frame was rendered from a predicted pose;
    // targetWorldToView holds the game's own (base) view and the late delta is relative to that. Every refusal then lands
    // on the base view. Movement mode 2 has no translation here (the condition below needs moveEnable == 1).
    const float* baseView = baseViewOf(f);
    if (f.late.enable) {
        bool lat = fw::latencyOn();
        if (lat) g_latBuildQpc = LiNowQpc();                        // tuning 45: tWarp of this frame
        LiBuildTargetView(&f.late, baseView, g_mats[0], lr);
        if (lat) g_latDelayMs = LiGetInputDelayMs();                // the D this call used (lateinput reads it once per call)
    }
    else memcpy(g_mats[0], f.targetWorldToView, 64);
    // Camera translation since the frame's input mark, after the rotation: V = V_rot * T(-d).
    g_lastMove[0] = g_lastMove[1] = g_lastMove[2] = 0; g_lastMoveMs = 0;
    bool lateRefused = f.late.enable && (lr->applied == -1 || lr->applied == -3 || lr->applied == -5);   // hitch / implausible: no extrapolation either
    if (f.warp && f.moveEnable == 1 && f.moveMaxMs > 0 && f.late.sinceQpc > 0 && !lateRefused) {
        double ageMs = (LiNowQpc() - f.late.sinceQpc) * 1000.0 / (double)LiQpcFreq();
        bool tooOld = f.late.maxAgeMs > 0 && ageMs > f.late.maxAgeMs;
        if (ageMs > 0 && !tooOld) {
            // Tuning 42 (movement delay): the translation uses an age that is this much younger, never below 0. The gates
            // above keep the real age. 0 (default): exactly the arithmetic as before.
            double moveAge = ageMs;
            float dly = fw::tuning(42);
            if (dly > 0) { moveAge -= dly; if (!(moveAge > 0)) moveAge = 0; }
            float ms = (float)moveAge; if (ms > f.moveMaxMs) ms = f.moveMaxMs; if (ms > 250.0f) ms = 250.0f;
            float d[3] = {vel[0] * ms * 0.001f, vel[1] * ms * 0.001f, vel[2] * ms * 0.001f};
            float len2 = d[0] * d[0] + d[1] * d[1] + d[2] * d[2];
            if (std::isfinite(len2) && len2 > 0 && len2 < 25.0f) {      // never more than 5 m
                LiTranslateView(g_mats[0], d);
                memcpy(g_lastMove, d, 12); g_lastMoveMs = ms;
            }
        }
    }
    *moveMsOut = g_lastMoveMs;
    memcpy(g_mats[1], f.targetViewToClip, 64);
    memcpy(g_mats[2], f.renderedWorldToView, 64);
    memcpy(g_mats[3], f.renderedViewToClip, 64);

    float cpuMs = 0;
    fw::gpuStageBegin(ctx, fw::gWarp);      // tuning 40 (sampled frames only; otherwise nothing)
    auto* divided = fw::beginLightWarp(f, dev, ctx);
    NVSDK_NGX_Result r = (NVSDK_NGX_Result)fw::ngxWarp(ctx, divided ? divided : color, depth, mask, output, g_mats, f.depthInverted, f.warp, &cpuMs);
    if (divided) fw::endLightWarp(NVSDK_NGX_SUCCEED(r));   // a failed warp can leave last frame's already lit output
    fw::gpuStageEnd(ctx, fw::gWarp);
    g_st.lastEvalCpuMs = cpuMs;
    g_st.lastEvalResult = (uint32_t)r;
    ++g_st.evalCount;
    if (NVSDK_NGX_FAILED(r)) {
        if (g_st.evalFailCount++ < 5) fw::logf("EvaluateFeature failed: 0x%08X", (unsigned)r);
    } else if (g_st.evalCount == 1) {
        fw::logf("first EvaluateFeature ok (%.3f ms CPU)", g_st.lastEvalCpuMs);
    }
    // The gain path already cleared its private state and restored Unity's bindings.
    if (divided) return NVSDK_NGX_SUCCEED(r);
    // Leave nothing of ours bound to the compute stage: Unity does not know about it.
    ID3D11UnorderedAccessView* nullUav[8] = {};
    ID3D11ShaderResourceView* nullSrv[8] = {};
    ctx->CSSetUnorderedAccessViews(0, 8, nullUav, nullptr);
    ctx->CSSetShaderResources(0, 8, nullSrv);
    return NVSDK_NGX_SUCCEED(r);
}

void renderEvent(const FwFrame& f, float lockWaitMs) {
    auto* color = static_cast<ID3D11Resource*>(f.color);
    if (!color || !f.depth || !f.output) { fw::presenterLightGainEvent(nullptr); return; }
    ComPtr<ID3D11Device> dev; color->GetDevice(&dev);
    ComPtr<ID3D11DeviceContext> ctx; dev->GetImmediateContext(&ctx);
    fw::presenterRenderEventBegin(dev.Get(), ctx.Get(), lockWaitMs);
    LiResult lr{};
    float vel[3], moveMs = 0;
    filterVelocity(f, vel);
    bool lat = fw::latencyOn();       // tuning 45 (off: nothing of the measurement runs)
    if (lat) g_latBuildQpc = 0;
    bool ok = evaluate(f, dev.Get(), ctx.Get(), &lr, vel, &moveMs);
    if (lat) {
        // Mouse time in this frame's aim: unwarped (plain copy, warp failed, no late view) or refused (applied < 0) =
        // sinceQpc; warp ran = max(tWarp - D, sinceQpc). Look-ahead is not counted.
        int64_t since = f.late.sinceQpc, cam = since;
        if (g_latBuildQpc && ok && f.warp && lr.applied >= 0) {
            int64_t w = g_latBuildQpc - (int64_t)(g_latDelayMs * 0.001 * (double)LiQpcFreq());
            cam = w > since ? w : since;
        }
        fw::latencyGameFrame(since, cam);
        g_latBuildQpc = 0;
    }
    fw::presenterRenderEventEnd(f, ctx.Get(), ok, lr, vel, moveMs);
}

void guarded(const FwFrame* f, float lockWaitMs) {
    __try { renderEvent(*f, lockWaitMs); }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        g_st.initOk = 0; g_faulted = true;
        fw::logf("exception 0x%08lX inside the render event; Frame Warp disabled for this run", GetExceptionCode());
        fw::presenterRenderEventFault();
    }
}
void guardedPreUi() {
    __try { fw::presenterPreUiEvent(); }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        fw::logf("exception 0x%08lX inside render event 2 (pre-UI snapshot); presenter disabled", GetExceptionCode());
        fw::presenterRenderEventFault();
    }
}
void guardedLightGain(const FwLightGain* gain) {
    __try { fw::presenterLightGainEvent(gain); }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        fw::logf("exception 0x%08lX inside render event 4 (light gain); presenter disabled", GetExceptionCode());
        fw::presenterRenderEventFault();
    }
}
void guardedRelease() {
    __try { fw::presenterReleaseEvent(); }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        fw::logf("exception 0x%08lX inside render event 3 (release); presenter disabled", GetExceptionCode());
        fw::presenterRenderEventFault();
    }
}
// The lock of a render event, with the freeze watchdog told about the wait and the work.
struct EventLock {
    fw::WdScope wd{0, fw::wEventLock};
    std::lock_guard<fw::Lock> lk{g_mx};
    EventLock() { fw::wdSet(0, fw::wEvent); }
};
ComPtr<ID3D11Texture2D> g_typedMask;   // the typed mask copy of render event 1: written (and replaced) only there, under g_mx
void __stdcall onRenderEvent(int eventId, void* data) {
    if (eventId == 2) {            // the back buffer now holds the final scene without HUD (data is null)
        EventLock lk;
        int64_t t0 = fw::costOn() ? fw::costQpc() : 0;
        guardedPreUi();
        if (t0) fw::costCpu(fw::cEv2, fw::costQpc() - t0);
        return;
    }
    if (eventId == 3) {            // after FwPresenterConfigure(0): release now (data is never read)
        EventLock lk;
        guardedRelease();
        return;
    }
    if (eventId == 5) {            // a hooked frame without event 1: the back buffer is the game's from here (data is never read)
        EventLock lk;
        fw::presenterCloseWindowEvent();
        return;
    }
    if (eventId == 4 || (eventId == 1 && !data)) {
        EventLock lk;
        guardedLightGain(static_cast<const FwLightGain*>(data));
        return;
    }
    if (eventId != 1) return;
    LARGE_INTEGER a, b, q; QueryPerformanceFrequency(&q); QueryPerformanceCounter(&a);
    EventLock lk;
    QueryPerformanceCounter(&b);
    // Unity hands us the mask as R8_TYPELESS; the runtime rejected that in game (0xBAD00002). Give it a typed copy.
    FwFrame fr = *static_cast<const FwFrame*>(data);
    // Tuning 40: frame count, the 10 s line and GPU sampling, first thing under the lock (on the device of the frame).
    bool cost = fw::costOn();
    ComPtr<ID3D11DeviceContext> cctx;
    if (cost && fr.color) {
        ComPtr<ID3D11Device> d; static_cast<ID3D11Resource*>(fr.color)->GetDevice(&d);
        if (d) d->GetImmediateContext(&cctx);
        fw::costFrame(cctx.Get());
        fw::costCpu(fw::cEv1Wait, b.QuadPart - a.QuadPart);
    } else fw::costFrame(nullptr);   // tuning 40 off: only drops the GPU pool once if it was on; nothing else
    ComPtr<ID3D11Texture2D>& typedMask = g_typedMask; static bool maskOff = false;
    if (fr.noWarpMask && maskOff) fr.noWarpMask = nullptr;
    static int maskIdle = 0;
    if (fr.noWarpMask) maskIdle = 0;
    else if (typedMask && ++maskIdle > 600) typedMask.Reset();
    if (fr.noWarpMask) {
        ComPtr<ID3D11Texture2D> src;
        if (SUCCEEDED(static_cast<ID3D11Resource*>(fr.noWarpMask)->QueryInterface(IID_PPV_ARGS(&src)))) {
            D3D11_TEXTURE2D_DESC sd{}; src->GetDesc(&sd);
            D3D11_TEXTURE2D_DESC td{}; if (typedMask) typedMask->GetDesc(&td);
            ComPtr<ID3D11Device> dev; src->GetDevice(&dev);
            if (typedMask) { ComPtr<ID3D11Device> old; typedMask->GetDevice(&old); if (old != dev) typedMask.Reset(); }   // never copy across devices
            if (!typedMask || td.Width != sd.Width || td.Height != sd.Height) {
                typedMask.Reset();
                D3D11_TEXTURE2D_DESC nd{}; nd.Width = sd.Width; nd.Height = sd.Height; nd.MipLevels = 1; nd.ArraySize = 1;
                nd.Format = DXGI_FORMAT_R8_UNORM; nd.SampleDesc.Count = 1; nd.BindFlags = D3D11_BIND_SHADER_RESOURCE;
                HRESULT hr = dev->CreateTexture2D(&nd, nullptr, &typedMask);
                fw::logf("typed mask copy %ux%u R8_UNORM (source fmt %u mips %u samples %u): 0x%08X", sd.Width, sd.Height, sd.Format, sd.MipLevels, sd.SampleDesc.Count, (unsigned)hr);
            }
            bool sameFamily = sd.Format == DXGI_FORMAT_R8_TYPELESS || sd.Format == DXGI_FORMAT_R8_UNORM;
            if (typedMask && sameFamily && sd.MipLevels == 1 && sd.SampleDesc.Count == 1) {
                ComPtr<ID3D11DeviceContext> c; dev->GetImmediateContext(&c);
                fw::gpuStageBegin(c.Get(), fw::gTypedMask);
                c->CopyResource(typedMask.Get(), src.Get());
                fw::gpuStageEnd(c.Get(), fw::gTypedMask);
                fr.noWarpMask = typedMask.Get();
            } else fr.noWarpMask = nullptr;
        } else fr.noWarpMask = nullptr;
    }
    bool hadMask = fr.noWarpMask != nullptr;
    guarded(&fr, float((b.QuadPart - a.QuadPart) * 1000.0 / q.QuadPart));
    if (hadMask && g_st.initOk && !useOwn() && NVSDK_NGX_FAILED((NVSDK_NGX_Result)g_st.lastEvalResult)) {
        maskOff = true; fw::logf("evaluate failed with the no-warp mask (0x%08X): mask switched off for this session", g_st.lastEvalResult);
    }
    if (cost) { LARGE_INTEGER e; QueryPerformanceCounter(&e); fw::costCpu(fw::cEv1, e.QuadPart - b.QuadPart); }
}
}  // namespace

namespace fw {
int ownPostFill(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
                float (*mats)[16], int depthInverted, int bits);   // ownwarp.cpp: 1 ran, 0 shaders still compiling, -1 not run
void ownCleanPrepare();                                            // ownwarp.cpp: start compiling the clean-fill shaders (own thread)
}
namespace {
void postFillSeh(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
                 float (*mats)[16], int depthInverted, int bits, int* ok) {
    __try { *ok = fw::ownPostFill(ctx, color, depth, mask, output, mats, depthInverted, bits); }
    __except (EXCEPTION_EXECUTE_HANDLER) { g_postFaulted = true; *ok = -1; fw::logf("exception 0x%08lX in the clean edge fill after NVIDIA's warp; it is off for this run, NVIDIA's own fill stays", GetExceptionCode()); }
}
void postFillGuarded(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
                     float (*mats)[16], int depthInverted, int bits) {
    int ok = -1;
    postFillSeh(ctx, color, depth, mask, output, mats, depthInverted, bits, &ok);
    static int logged = 0;
    if (ok < 0 && logged++ == 0) fw::logf("clean edge fill after NVIDIA's warp did not run (see the line above if any); NVIDIA's own fill is shown");
}
}  // namespace

namespace {
// Tuning 41: the "show holes" pass after a successful warp (either backend). Never changes the result code.
void holesSeh(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
              float (*mats)[16], int depthInverted, int nvidia, int* ok) {
    __try { *ok = fw::ownHoles(ctx, color, depth, mask, output, mats, depthInverted, nvidia); }
    __except (EXCEPTION_EXECUTE_HANDLER) { *ok = -2; fw::logf("exception 0x%08lX in the show-holes pass", GetExceptionCode()); }
}
void holesGuarded(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
                  float (*mats)[16], int depthInverted, int nvidia) {
    static bool faulted = false;
    if (faulted) return;
    int ok = -1;
    holesSeh(ctx, color, depth, mask, output, mats, depthInverted, nvidia, &ok);
    if (ok == -2) faulted = true;
}
}  // namespace

namespace fw {
Lock& mutex() { return g_mx; }
ID3D11Device* device() { return g_dev; }
void lastSingleMove(float* dWorld3, float* ms) { if (dWorld3) memcpy(dWorld3, g_lastMove, 12); if (ms) *ms = g_lastMoveMs; }
bool nextMove(int32_t serial, NextMove* out) {
    LARGE_INTEGER now, fq; QueryPerformanceCounter(&now); QueryPerformanceFrequency(&fq);
    bool found = false;
    AcquireSRWLockShared(&g_nmLock);
    for (const NmEntry& e : g_nm) {
        // an entry older than 1 s is never this frame's (e.g. the managed side restarted its serials)
        if (e.valid && e.serial == serial && now.QuadPart - e.setQpc <= fq.QuadPart) {
            if (out) { memcpy(out->d, e.d, 12); out->dtMs = e.dtMs; out->setQpc = e.setQpc; }
            found = true; break;
        }
    }
    ReleaseSRWLockShared(&g_nmLock);
    return found;
}
uint32_t nextMoveRejected() { return g_nmRejected.load(); }
ID3D11Texture2D* typedMaskTexture() { return g_typedMask.Get(); }
bool featureReady(uint32_t w, uint32_t h) {
    if (!g_st.initOk || g_st.width != w || g_st.height != h) return false;
    return useOwn() ? ownReady(g_dev) : (g_ngxOk && g_feature != nullptr);
}
const wchar_t* logDir() { return g_logDir.c_str(); }
void logf(const char* fmt, ...) {
    if (!g_log) return;
    std::lock_guard<std::mutex> lk(g_logMx);
    SYSTEMTIME t; GetLocalTime(&t);
    fprintf(g_log, "[%02d:%02d:%02d.%03d] ", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds);
    va_list a; va_start(a, fmt); vfprintf(g_log, fmt, a); va_end(a);
    fputc('\n', g_log); fflush(g_log);
}
uint32_t ngxWarp(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
                 float (*mats)[16], int depthInverted, int warp, float* cpuMs) {
    if (useOwn()) {
        uint32_t ro = ownWarp(ctx, color, depth, mask, output, mats, depthInverted, warp, cpuMs);
        if (warp && ro == 1u && tuning(41) != 0) holesGuarded(ctx, color, depth, mask, output, mats, depthInverted, 0);   // tuning 41
        return ro;
    }
    NVSDK_NGX_Parameter* p = g_params;
    if (!p || !g_feature) return (uint32_t)NVSDK_NGX_Result_Fail;
    p->Set("Latewarp.HudlessColor", color);
    p->Set("Depth", depth);
    p->Set("Output", output);
    p->Set("Latewarp.NoWarpMask", mask);          // every evaluate, null included: the parameter block persists
    p->Set("Latewarp.WorldToViewMatrix", static_cast<void*>(mats[0]));
    p->Set("Latewarp.ViewToClipMatrix", static_cast<void*>(mats[1]));
    p->Set("Latewarp.PrevRenderedWorldToViewMatrix", static_cast<void*>(mats[2]));
    p->Set("Latewarp.PrevRenderedViewToClipMatrix", static_cast<void*>(mats[3]));
    p->Set("Latewarp.DepthInverted", depthInverted ? 1u : 0u);
    p->Set("Latewarp.IsRenderedFrame", warp ? 0u : 1u);
    p->Set("Latewarp.EvalFlags", 0u);
    p->Set("Latewarp.FrameID", ++g_frameId);
    LARGE_INTEGER a, b, q; QueryPerformanceFrequency(&q); QueryPerformanceCounter(&a);
    NVSDK_NGX_Result r = NVSDK_NGX_D3D11_EvaluateFeature(ctx, g_feature, p, nullptr);
    QueryPerformanceCounter(&b);
    if (cpuMs) *cpuMs = float((b.QuadPart - a.QuadPart) * 1000.0 / q.QuadPart);
    // Tuning 41 (show holes) first: it finds NVIDIA's holes by their un-warped pixels, which the clean fill would replace.
    if (warp && NVSDK_NGX_SUCCEED(r) && tuning(41) != 0) holesGuarded(ctx, color, depth, mask, output, mats, depthInverted, 1);
    // Clean edge fill: replaces only the pixels NVIDIA filled with the un-warped picture. Never changes the result code.
    int cb = g_cleanBits.load();
    if (warp && (cb & 6) && !g_postFaulted && NVSDK_NGX_SUCCEED(r)) postFillGuarded(ctx, color, depth, mask, output, mats, depthInverted, cb);
    return (uint32_t)r;
}
int cleanFillBits() { return g_cleanBits.load(); }
}  // namespace fw

FW_API int FwSetup(const wchar_t* runtimeDllDir, const wchar_t* logDir) {
    std::lock_guard<fw::Lock> lk(g_mx);
    g_dllDir = runtimeDllDir; g_logDir = logDir;
    CreateDirectoryW(logDir, nullptr);
    if (!g_log) g_log = _wfopen((g_logDir + L"\\fwnative.log").c_str(), L"w");
    fw::logf("FwSetup: runtime dir %ls", runtimeDllDir);
    g_haveRuntimeFile = GetFileAttributesW((g_dllDir + L"\\nvngx_latewarp.dll").c_str()) != INVALID_FILE_ATTRIBUTES;
    fw::logf("NVIDIA runtime file: %s", g_haveRuntimeFile ? "found" : "not found (the built-in warp is used)");
    // tests only: FW_TEST_CLEAN_FILL = clean edge fill bits from the start (the plugin sets it through FwSetCleanEdgeFill)
    wchar_t ev[16]; if (GetEnvironmentVariableW(L"FW_TEST_CLEAN_FILL", ev, 16) > 0) { g_cleanBits = _wtoi(ev) & 7; fw::logf("clean edge fill bits %d (FW_TEST_CLEAN_FILL)", g_cleanBits.load()); if (g_cleanBits.load()) fw::ownCleanPrepare(); }
    return g_haveRuntimeFile ? 1 : 0;
}
// 0 automatic, 1 NVIDIA only, 2 built-in only
// A changed choice also re-arms the start-up check: after "not running" (NVIDIA only without its file, a refused feature)
// the hook sends no more frames, so nothing else could ever look at the new choice. A fault stays final (g_faulted).
FW_API void FwSetWarpBackend(int want) {
    want = want < 0 || want > 2 ? 0 : want;
    if (g_backendWant.exchange(want) != want && !g_faulted) g_st.initTried = 0;
}
// What is doing the warp now: 0 nothing (yet), 1 NVIDIA's runtime, 2 the built-in warp
FW_API int FwGetWarpBackend() { return !g_st.initOk ? 0 : useOwn() ? 2 : 1; }
// Advanced: Picture input / Clean edge fill. 0 = off (the fills as before), 1 = on (built-in warp fill + the pass after
// NVIDIA's warp). Takes effect once its shaders are compiled (a few seconds after the first switch on, once per process).
FW_API void FwSetCleanEdgeFill(int on) {
    int bits = on ? 7 : 0;
    if (bits) fw::ownCleanPrepare();     // compiles on its own thread (about 2.5 s of CPU); the plain fill is used until then
    if (g_cleanBits.exchange(bits) != bits) fw::logf("clean edge fill %s", bits ? "on" : "off");
}
FW_API int FwGetCleanEdgeFill() { return g_cleanBits.load(); }
FW_API void* FwGetRenderEventFunc() { return (void*)onRenderEvent; }
FW_API void FwGetStatus(FwStatus* out) { if (out) *out = g_st; }
FW_API void FwSetWaitGpu(int on) { g_waitGpu = on; }
FW_API float FwLastGpuWaitMs() { return g_lastGpuWaitMs; }
FW_API int FwFrameSize() { return (int)sizeof(FwFrame); }
FW_API int FwLightGainSize() { return (int)sizeof(FwLightGain); }
FW_API int FwHasLookAhead() { return 1; }
// Movement mode 2 (FwFrame.moveEnable == 2, FwSetNextMove) is supported by this build.
FW_API int FwHasNextMove() { return 1; }
// Movement mode 2, Unity's MAIN thread, as soon as the next frame's camera position is known: (dx, dy, dz) = world-space
// displacement (Unity axes, the camVelocity x seconds convention) from position sample `serial` (FwFrame.moveSerial) to the
// next sample, dtMs = game time between the two samples. Never waits on the mod's lock or the D3D lock: a 4-entry ring
// under its own SRWLOCK, held for a few stores. The same serial again replaces its entry. Refused (counted, nothing
// stored): a non-finite value, |d| > 1 m, dtMs outside (1, 250).
FW_API void FwSetNextMove(int serial, float dx, float dy, float dz, float dtMs) {
    if (!std::isfinite(dx) || !std::isfinite(dy) || !std::isfinite(dz) || !std::isfinite(dtMs) ||
        dx * dx + dy * dy + dz * dz > 1.0f || !(dtMs > 1.0f && dtMs < 250.0f)) { g_nmRejected.fetch_add(1, std::memory_order_relaxed); return; }
    LARGE_INTEGER now; QueryPerformanceCounter(&now);
    AcquireSRWLockExclusive(&g_nmLock);
    NmEntry* slot = nullptr;
    for (NmEntry& e : g_nm) if (e.valid && e.serial == serial) { slot = &e; break; }
    if (!slot) slot = &g_nm[g_nmNext++ & 3];
    slot->serial = serial; slot->d[0] = dx; slot->d[1] = dy; slot->d[2] = dz; slot->dtMs = dtMs; slot->setQpc = now.QuadPart; slot->valid = true;
    ReleaseSRWLockExclusive(&g_nmLock);
}
// Tests / logs: the camera translation (world metres) and extrapolation time of the last single warp. Returns 1 when one was applied.
FW_API int FwGetLastMove(float* dWorld, float* ms) {
    if (dWorld) memcpy(dWorld, g_lastMove, 12);
    if (ms) *ms = g_lastMoveMs;
    return g_lastMoveMs > 0 ? 1 : 0;
}
// Readout / logs: video memory in use on the game's graphics card by every program together (what decides whether the
// card runs out; the same figure the driver's own tools show) and the card's size, in MB. Windows' "GPU Adapter Memory"
// counter, read through PDH: works for every vendor. The card is the one with the most dedicated memory in use. Own
// query, no device of the game and no lock of the mod; a call can take a few ms, so the plugin asks from a worker thread.
// (DXGI's per-process figure was tried first: it falls back whenever Windows re-budgets, so it under-reports.)
// Returns 1 when both numbers are valid.
FW_API int FwGetVideoMemory(float* usedMb, float* totalMb) {
    static std::mutex mx;
    static PDH_HQUERY q = nullptr; static PDH_HCOUNTER c = nullptr; static bool failed = false; static float total = 0;
    std::lock_guard<std::mutex> lk(mx);
    if (failed) return 0;
    if (!q) {
        if (PdhOpenQueryW(nullptr, 0, &q) != ERROR_SUCCESS || PdhAddEnglishCounterW(q, L"\\GPU Adapter Memory(*)\\Dedicated Usage", 0, &c) != ERROR_SUCCESS) {
            if (q) PdhCloseQuery(q);
            q = nullptr; failed = true; return 0;
        }
        ComPtr<IDXGIFactory1> f; ComPtr<IDXGIAdapter1> a; SIZE_T best = 0;
        if (SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&f))))
            for (UINT i = 0; f->EnumAdapters1(i, a.ReleaseAndGetAddressOf()) != DXGI_ERROR_NOT_FOUND; i++) {
                DXGI_ADAPTER_DESC1 d{}; if (SUCCEEDED(a->GetDesc1(&d)) && !(d.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) && d.DedicatedVideoMemory > best) best = d.DedicatedVideoMemory;
            }
        total = float(best / 1048576.0);
    }
    if (PdhCollectQueryData(q) != ERROR_SUCCESS) return 0;
    static std::vector<uint8_t> buf;
    DWORD size = (DWORD)buf.size(), n = 0;
    PDH_STATUS s = PdhGetFormattedCounterArrayW(c, PDH_FMT_LARGE, &size, &n, (PDH_FMT_COUNTERVALUE_ITEM_W*)buf.data());
    if (s == PDH_MORE_DATA) { buf.resize(size); s = PdhGetFormattedCounterArrayW(c, PDH_FMT_LARGE, &size, &n, (PDH_FMT_COUNTERVALUE_ITEM_W*)buf.data()); }
    if (s != ERROR_SUCCESS || !n) return 0;
    auto* it = (PDH_FMT_COUNTERVALUE_ITEM_W*)buf.data();
    long long used = 0;
    for (DWORD i = 0; i < n; i++) if (it[i].FmtValue.CStatus == ERROR_SUCCESS && it[i].FmtValue.largeValue > used) used = it[i].FmtValue.largeValue;
    if (total <= 0) return 0;
    if (usedMb) *usedMb = float(used / 1048576.0);
    if (totalMb) *totalMb = total;
    return 1;
}
static_assert(sizeof(FwFrame) == 400, "FwFrame layout changed: update the C# struct");
static_assert(sizeof(FwPresenterStats) == 48, "FwPresenterStats layout changed: update the C# struct");
