// Shared between fwnative.cpp (NGX + the single-warp render event) and presenter.cpp (re-warp presenter).
#pragma once
#include <windows.h>
#include <d3d11.h>
#include <cstdint>
#include <mutex>
#include "lateinput.h"

#define FW_API extern "C" __declspec(dllexport)

#pragma pack(push, 8)
struct FwFrame {       // 400 bytes (FwFrameSize()); must match the C# struct field by field
    void* color;       // ID3D11Texture2D*, scene colour without HUD (SRV)
    void* depth;       // ID3D11Texture2D*, R32_FLOAT device depth (SRV)
    void* output;      // ID3D11Texture2D*, UAV-capable, same size as colour
    void* noWarpMask;  // ID3D11Texture2D*, R8 (red > 0 = do not warp this pixel), colour size; may be null
    uint32_t width, height;
    uint32_t depthWidth, depthHeight;
    int32_t depthInverted;
    int32_t warp;      // 0 = plain copy through the runtime (IsRenderedFrame=1), 1 = warp
    float targetWorldToView[16];
    float targetViewToClip[16];
    float renderedWorldToView[16];
    float renderedViewToClip[16];
    LiParams late;     // late mouse sample: when enabled the target view is built here, on the render thread
    float camVelocity[3];  // world-space m/s of the camera body at the rendered frame (Unity world axes)
    int32_t moveEnable;    // 1 = extrapolate the camera translation: d = velocity * (now - late.sinceQpc)
                           // 2 = "movement without guessing": no translation in the single warp; extra frames move toward
                           //     the next position the game hands over with FwSetNextMove(moveSerial, ..), never past it.
                           //     camVelocity / moveMaxMs are still filled but not used for the translation.
    float moveMaxMs;       // cap on that extrapolation time, ms (<= 0: no translation); mode 1 only
    int32_t moveSerial;    // was reserved2. moveEnable 2: id of this frame's camera position sample (FwSetNextMove's serial).
                           // moveEnable 0 / 1: still the look-ahead flag (1 = targetWorldToView holds the base view), see baseViewOf
};
// The view the late delta is built on. moveEnable 0 / 1: as before (moveSerial == 1 is the look-ahead flag: the base view is
// targetWorldToView, else renderedWorldToView). moveEnable 2: the field is a serial, so targetWorldToView is always the base
// view; the managed side (WarpHook) stores the game's own view there in every frame (== renderedWorldToView without look-ahead).
inline const float* baseViewOf(const FwFrame& f) {
    if (f.moveEnable == 2) return f.targetWorldToView;
    return f.moveSerial == 1 ? f.targetWorldToView : f.renderedWorldToView;
}
struct FwStatus {
    int32_t initTried, initOk;
    uint32_t initResult, requirementsResult, featureSupported, createResult, lastEvalResult;
    uint32_t evalCount, evalFailCount;
    uint32_t width, height;
    float lastEvalCpuMs;
};
struct FwPresenterStats {  // 48 bytes
    int32_t running;          // 1 while the presenter thread exists
    int32_t swapEffect;       // DXGI_SWAP_EFFECT of the game's swap chain (0 discard, 1 sequential, 3 flip sequential, 4 flip discard); -1 = no Present seen yet
    int32_t bufferCount;
    int32_t swapFlags;        // DXGI_SWAP_CHAIN_FLAG bits; 0x800 = ALLOW_TEARING
    uint32_t gameFrames;      // game Presents seen while the presenter was enabled
    uint32_t extraPresents;   // re-warped frames we presented
    uint32_t skippedBusy;     // extra frames dropped because our lock was taken (game in its Present / render event)
    uint32_t failures;        // failed evaluates / presents / resource creation in the presenter
    float lastWarpAgeMs;      // age of the mouse mark at the last extra present
    float presentHz;          // game + extra presents per second (last ~0.5 s)
    float gameHz;             // game presents per second
    float lastLockWaitMs;     // how long the game last waited for our lock (hook + render event)
};
// FwPresenterGetLayerStats(out, size): a swap chain that is NOT on the game's device presents through the hook (NVIDIA
// Smooth Motion: NvPresent64.dll owns the hand-off to the screen). Fields are only ever appended; the call writes at most
// `size` bytes, so an older caller with a shorter struct stays valid.
struct FwLayerStats {      // 48 bytes
    int32_t layerActive;          // 1 = the only swap chain presenting is the other one (extra frames are off, single warp continues)
    int32_t nvPresentLoaded;      // NvPresent64.dll is loaded in the process
    float layerPresentsPerSec;    // presents on the other chain through our hook, last ~2 s
    float layerStatsPerSec;       // its GetFrameStatistics PresentCount per second over ~2 s (what DXGI reports as presented), -1 = unknown;
                                  // always -1 unless tuning key 33 (frame-statistics sampling, off by default) is set to 1
    float gameEventsPerSec;       // game frames per second, counted at the warp render event, last ~2 s
    uint32_t layerPresentsTotal;  // presents on other chains through our hook since the process started
    uint32_t layerThreads;        // distinct threads that presented on them (up to 4 tracked)
    uint32_t lastSyncInterval, lastFlags;   // of the latest such Present
    uint32_t snapshotFrames;      // render events that made the per-frame snapshot copies
    uint32_t snapshotsSkipped;    // render events whose copies were skipped because the other chain owns the screen
    uint32_t statsSamples;        // frame-statistics samples taken (successful or not)
};
// Screen-effect overlay for the extra frames (0.6.6, hook\OverlayRedraw.cs). The plugin keeps screen-fixed image effects
// (low-health veins, tunnel vision, flash-burn spots, night-vision rim) out of the picture the warp sees and draws them
// again after the warp. For the presenter's extra frames it hands over what those effects do to ANY picture as two
// textures: K = the effects applied to a black picture, W = the same applied to a white one. Every effect used is
// per-channel affine (out = a * in + b), so out = K + (W - K) * in for every pixel. Sent with
// IssuePluginEventAndData(FwOverlayGetRenderEventFunc(), 1, FwOverlay*) AFTER render event 1 of the same frame and
// before the game's Present (render-thread order); data = null or k/w = null: no overlay for this frame. Every frame
// without this event has no overlay. Same size as FwFrame.color, R16G16B16A16 (typeless/float), linear like FwFrame.color.
struct FwOverlay {     // 24 bytes
    void* k;           // ID3D11Texture2D*, effects applied to black
    void* w;           // ID3D11Texture2D*, effects applied to white
    int32_t flipV;     // 1 = stored upside down relative to FwFrame.color; -1 = this frame HAS effects drawn after the warp
                       // but no overlay for them (k, w ignored): the presenter makes no extra frames from it
    int32_t size;      // sizeof(FwOverlay) as the caller knows it (fields are only ever appended)
};
// Event 4 immediately before event 1 on the same render stream. FwFrame stays 400 bytes.
struct FwLightGain {
    void* gain;                 // R16_FLOAT, same orientation as FwFrame.color
    uint32_t width, height;     // gain texture dimensions
    float gainMax;              // G = 1 + saturate(sample) * (gainMax - 1)
    uint32_t frameId;           // diagnostic only, pairing is by order
    int32_t enable, reserved;
};
static_assert(sizeof(FwLightGain) == 32, "FwLightGain ABI");
struct FwPresenterDebugInfo {  // FwPresenterDebugCopyLast, tests only
    uint32_t extraIndex;      // value of extraPresents when the captured frame was presented; 0 = nothing captured
    uint32_t gameFrame;       // gameFrames when its snapshot was presented by the game
    int32_t dx, dy;           // late counts the frame was warped with
    float yawDeg, pitchDeg, ageMs;
    int32_t hudMode;
    int32_t hudMethod;        // 0 = difference vs reference (calibrated), 1 = exact pre-UI / post-UI
    float moveMs;             // extrapolation time the camera translation was built with (0 = none)
    float move[3];            // that translation, world metres
    int32_t overlay;          // 0.6.6: 1 = the screen-effect overlay (FwOverlay) was composited into this extra frame
};
#pragma pack(pop)
#ifdef FW_NATIVE_EXPORT_LIGHT_SIZE
FW_API int FwLightGainSize();
#endif

namespace fw {
using Lock = std::recursive_timed_mutex;
// --- fwnative.cpp ---
Lock& mutex();                                  // THE lock: render event, game Present (hook), presenter evaluate+present
void logf(const char* fmt, ...);
const wchar_t* logDir();                        // folder of fwnative.log
ID3D11Device* device();                         // the device NGX was initialised on (null before the first render event)
bool featureReady(uint32_t w, uint32_t h);      // feature 15 exists at this size
// One NGX evaluate with every parameter set (NoWarpMask included, null = none). mats: 4 x 16 floats that stay valid
// during the call: target view, target proj, rendered view, rendered proj. Lock held by the caller. Returns the NGX result.
uint32_t ngxWarp(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
                 float (*mats)[16], int depthInverted, int warp, float* cpuMs);
// --- ownwarp.cpp: the built-in warp (compute shader), same contract as ngxWarp; ngxWarp calls it when it is the backend ---
bool ownReady(ID3D11Device* dev);
uint32_t ownWarp(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
                 float (*mats)[16], int depthInverted, int warp, float* cpuMs);
// --- presenter.cpp ---
void presenterLightGainEvent(const FwLightGain* gain);
void presenterCloseWindowEvent();   // render event 5, lock held: no extra frame until the next event 1 + game Present
ID3D11Resource* beginLightWarp(const FwFrame& f, ID3D11Device* dev, ID3D11DeviceContext* ctx);
void endLightWarp(bool success);
void presenterRenderEventBegin(ID3D11Device* dev, ID3D11DeviceContext* ctx, float lockWaitMs);   // lock held, render thread
// vel: the (filtered) camera velocity the single warp used; moveMs: the extrapolation time it used (0 = no translation)
void presenterRenderEventEnd(const FwFrame& f, ID3D11DeviceContext* ctx, bool evalOk, const LiResult& lr, const float* vel, float moveMs);
void presenterPreUiEvent();                     // render event 2 (lock held, render thread): back buffer = final scene without HUD
float tuning(int key);                          // FwPresenterSetTuning value (0 for unknown keys)
void presenterRenderEventFault();               // the render event threw: drop everything
void presenterOverlayEvent(const FwOverlay* o); // FwOverlay event (lock held, render thread, after event 1 of the same frame)
// Render event 3 (lock held, render thread, data ignored): after FwPresenterConfigure(0), give back the textures and the
// multithread protection now instead of at the next render event 1. Does nothing while the presenter is on or its thread exists.
void presenterReleaseEvent();

// --- fwnative.cpp: what the last single warp applied (camera translation, world metres, and its extrapolation time)
void lastSingleMove(float* dWorld3, float* ms);
// --- fwnative.cpp: movement mode 2. FwSetNextMove (Unity's main thread) stores into a 4-entry ring under its own SRWLOCK
// (never fw::mutex(), never the D3D lock). Any thread may read: true = the entry for `serial` is there (set within the last
// second); d = world-space displacement from sample `serial` to the next sample, dtMs = game time between them.
struct NextMove { float d[3]; float dtMs; int64_t setQpc; };   // setQpc: when FwSetNextMove stored it
bool nextMove(int32_t serial, NextMove* out);
uint32_t nextMoveRejected();                    // FwSetNextMove calls refused (non-finite, |d| > 1 m, dtMs outside (1, 250))
// --- fwnative.cpp: the typed copy of the no-warp mask that render event 1 hands to the warp (written only there, under
// mutex(), before the warp; replaced only there on a size change). Null before the first masked frame.
ID3D11Texture2D* typedMaskTexture();

// --- ownwarp.cpp: "show holes" diagnostic (tuning 41). Paints the pixels the warp could not fill solid black (rgb 0,
// alpha -1 as a marker the presenter's composite recognises). nvidia = 1: the pixels NVIDIA's runtime left as the
// un-warped input although the warp moves them, with their source off screen or behind the gun (as the clean-edge-fill
// post pass detects them); 0: the built-in warp's failed lookups. Lock held, after a successful warp with warp = 1.
// Returns 1 ran, 0 its shader is still compiling (nothing changed), -1 not run.
int ownHoles(ID3D11DeviceContext* ctx, ID3D11Resource* color, ID3D11Resource* depth, ID3D11Resource* mask, ID3D11Resource* output,
             float (*mats)[16], int depthInverted, int nvidia);
void ownHolesPrepare();                         // start compiling its shader (own thread, once per process, never blocks)

// --- cost accounting (presenter.cpp, tuning 40). Everything is a no-op while tuning 40 is 0. CPU stages are QPC ticks
// (atomics, any thread); GPU stages are D3D11 timestamp pairs around our own commands on the immediate context, only on
// sampled game frames (one in N) and sampled extra frames, inside a group opened by costFrame (game) or the presenter
// (extra frame). Read back later without waiting (GetData DONOTFLUSH).
enum CostCpu {
    cEv1, cEv1Wait, cEv2, cOverlay, cHookWait, cHookWork, cPresent,   // game's render thread
    cXLock, cXCtx, cXEnter,                                              // presenter thread: lock held per try, Enter..Leave per entered try, Enter wait
    kCostCpuN
};
enum CostGpu {
    gTypedMask, gWarp, gColor, gDepth, gRef, gMask, gOverlay, gPre, gFin,   // game frame
    gXEval, gXComp, gXTotal,                                                // extra frame (gXTotal: first command .. just before Present)
    kCostGpuN
};
bool costOn();
// --- freeze watchdog (presenter.cpp). Each side says what it is about to do (one atomic store + a time stamp); a small
// thread writes one log line when a side has been in the same step for over 2 s, so the log of a frozen game shows where.
// side 0 = the game's threads (render events, Present hook), side 1 = the extra-frame thread.
enum { wNone, wEventLock, wEvent, wGameLock, wGameWork, wGamePresent, wResize, wRelease, wXEnter, wXDraw, wXPresent };
void wdSet(int side, int stage);
int wdGet(int side);
struct WdScope {   // the step for this scope; the one before it comes back at the end
    int side, prev;
    WdScope(int side_, int stage) : side(side_), prev(wdGet(side_)) { wdSet(side_, stage); }
    ~WdScope() { wdSet(side, prev); }
};
// --- camera latency (presenter.cpp, tuning 45). latencyOn: one atomic load. latencyGameFrame: render event 1 (render
// thread, lock held) hands over this game frame's LiParams.sinceQpc and the mouse time in its aim (tCam, QPC; <= 0 = none);
// the Present hook that sees the frame's Present takes them.
bool latencyOn();
void latencyGameFrame(int64_t sinceQpc, int64_t camQpc);
int64_t costQpc();
void costCpu(int stage, int64_t ticks);
void costFrame(ID3D11DeviceContext* ctx);       // render event 1, lock held, before anything else: count, 10 s line, GPU sampling
void gpuStageBegin(ID3D11DeviceContext* ctx, int stage);
void gpuStageEnd(ID3D11DeviceContext* ctx, int stage);
}
