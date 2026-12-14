// LateInput: a mouse source that does not depend on Unity's main-thread message pump, plus the
// "warp to where the mouse is now" view matrix. Own code only; no NVIDIA or game code.
//
// Threading: LiStart/LiStop from any one thread. Everything else is safe from any thread at any
// time (single-writer ring, readers never block the writer).
#pragma once
#include <stdint.h>

#ifdef LI_STATIC
#define LI_API extern "C"
#else
#define LI_API extern "C" __declspec(dllexport)
#endif

enum { LI_BACKEND_NONE = 0, LI_BACKEND_DINPUT = 1, LI_BACKEND_HELPER = 2, LI_BACKEND_SYNTHETIC = 3 };

#pragma pack(push, 8)
struct LiParams {            // 64 bytes, blittable; filled on the main thread for one rendered frame
    int32_t enable;          // 0: target view = rendered view
    int32_t mode;            // 0: counts since sinceQpc.  1: counts beyond baseCumX/Y
    int64_t sinceQpc;        // QPC at which the game sampled the input that this frame was rendered with
    int64_t baseCumX, baseCumY;  // mode 1: source running totals the game had consumed for this frame
    float degPerCountX;      // yaw degrees, + = turn right, per +X count
    float degPerCountY;      // pitch degrees, + = look DOWN (EFT Rotation.y / Unity euler x), per +Y count
    float pitchDeg;          // game pitch of the rendered frame (down +), for the clamp
    float pitchMinDeg, pitchMaxDeg;  // clamp range for pitchDeg + delta; min >= max disables the clamp
    float maxDeltaDeg;       // limit on sqrt(yaw^2 + pitch^2) of the late delta; <= 0 disables
    float maxAgeMs;          // no warp when now - sinceQpc is above this (hitch); <= 0 disables
    float reserved;          // flick cut (managed ClampToTurnLimit); the input delay is NOT here: see LiSetInputDelayMs in lateinput.cpp
};
struct LiResult {            // what the last LiBuildTargetView did, for logs
    int32_t applied;         // 1 = a late delta was applied, 0 = passthrough, <0 = why not (-1 off, -2 no source, -3 too old, -4 ring lost)
    int32_t dx, dy;          // late counts used
    float yawDeg, pitchDeg;  // late rotation applied after clamps
    float ageMs;             // now - sinceQpc
};
#pragma pack(pop)

// backend: LI_BACKEND_*. helperExe is needed for LI_BACKEND_HELPER only. Returns the running backend or 0.
LI_API int LiStart(int backend, const wchar_t* helperExe);
LI_API void LiStop();
LI_API int LiBackend();
LI_API int64_t LiNowQpc();
LI_API int64_t LiQpcFreq();
// Running totals since LiStart. Returns 1 when a source is running.
LI_API int LiTotals(int64_t* cumX, int64_t* cumY, int64_t* lastEventQpc, uint64_t* events);
// Counts with event time > sinceQpc. Returns 1 ok, 0 no source, -1 sinceQpc is older than the ring.
LI_API int LiSumSince(int64_t sinceQpc, int32_t* dx, int32_t* dy);
// Running totals as of time qpc (events with time <= qpc). Same return codes.
LI_API int LiTotalsAt(int64_t qpc, int64_t* cumX, int64_t* cumY);
// renderedView / outView: 16 floats in the FwFrame layout (Unity Matrix4x4 m[0..15], column-major,
// worldToCameraMatrix). Call on the render thread right before EvaluateFeature. outView may alias
// renderedView. Always writes outView. Returns LiResult.applied.
LI_API int LiBuildTargetView(const LiParams* p, const float* renderedView, float* outView, LiResult* result);
// Pure math, no mouse: rendered view turned yawDeg right (about world up) and pitchDownDeg down
// (about the camera's horizontal right axis), rotating about the camera position.
LI_API void LiRotateView(const float* renderedView, float yawDeg, float pitchDownDeg, float* outView);
// Pure math, no mouse: the camera of `view` (same layout) moved by dWorld (3 floats, world space, metres), in place:
// view = view * T(-dWorld). Apply it after the rotation.
LI_API void LiTranslateView(float* view, const float* dWorld);
LI_API void LiGetLast(LiResult* out);
LI_API int LiParamsSize();
// LI_BACKEND_SYNTHETIC only: append one event (for tests).
LI_API void LiDebugPush(int32_t dx, int32_t dy);

// ---- shared with lateinput_helper.exe ----
#ifdef __cplusplus
#include <atomic>
namespace li {
const uint32_t kMagic = 0x4C49524E;  // 'LIRN'
const uint32_t kRingSize = 8192;      // power of two; 8 kHz mouse = 1 s of history
struct Entry { int64_t qpc, cumX, cumY; };
struct Ring {
    uint32_t magic, size;
    std::atomic<uint64_t> head;       // entries written so far; entry i lives in e[i % size]
    std::atomic<uint32_t> writerReady;
    uint32_t pad;
    Entry e[kRingSize];
};
inline void push(Ring* r, int64_t qpc, int32_t dx, int32_t dy) {  // single writer
    uint64_t h = r->head.load(std::memory_order_relaxed);
    Entry n{qpc, dx, dy};
    if (h) { const Entry& l = r->e[(h - 1) & (kRingSize - 1)]; n.cumX += l.cumX; n.cumY += l.cumY; }
    r->e[h & (kRingSize - 1)] = n;
    r->head.store(h + 1, std::memory_order_release);
}
}
#endif
