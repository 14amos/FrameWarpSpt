// Re-warp presenter: between two Presents of the game, a thread of ours warps the LAST rendered frame to the
// newest mouse position and presents it, so camera rotation is shown at a higher rate than the game renders.
//
// Rules this file keeps:
//  - one lock (fw::mutex()) around: the render event, the game's Present (hook), our evaluate + present.
//    The presenter only try-locks it; on contention the extra frame is skipped.
//  - lock order: fw::mutex() first, then the D3D11 multithread lock (ID3D11Multithread::Enter).
//  - the immediate context belongs to Unity: everything we do on it from our thread happens inside Enter/Leave and
//    inside our own ID3DDeviceContextState, which is cleared before Unity's state is swapped back.
//  - no reference to the swap chain or its back buffers is kept between two operations.
//  - never between the render event and the return of the game's Present (the game is drawing its HUD then).
//    Render event 2 (pre-UI snapshot) falls into that span: it runs on the render thread, under the lock, and only
//    copies the back buffer; it presents nothing and binds nothing.
#include <windows.h>
#include <d3d11_4.h>
#include <dxgi1_5.h>
#include <d3d12.h>          // only for __uuidof in the identification of another layer's swap chain (no D3D12 calls)
#include <wrl/client.h>
#include <atomic>
#include <cmath>
#include <algorithm>
#include <cstring>
#include <mutex>
#include <vector>
#include <string>
#include <ctime>
#include "fwshared.h"

using Microsoft::WRL::ComPtr;
using fw::logf;
namespace fw { void ageWarpTextures(); void dropWarpTextures(); }   // ownwarp.cpp, lock held
// lateinput.cpp: LiBuildTargetView with its own last-result slot for extra frames (LiGetLast keeps the game frame's).
extern "C" int LiBuildTargetViewExtra(const LiParams* p, const float* renderedView, float* outView, LiResult* result);

namespace {
// ---------------------------------------------------------------- tuning (FwPresenterSetTuning)
enum Key {
    kTolerance = 1,       // hudMode 1: channel difference (0..1) above which a pixel counts as HUD. Default 0.04
    kDebugView = 2,       // 0 normal, 1 HUD mask (white = taken from the game's frame), 2 warped HUD-less only, 3 difference x8, 4 gain / gainMax
    kXform = 3,           // colour step of the game's final blit: -1 auto, 0 none, 1 linear->sRGB, 2 sRGB->linear
    kFlipV = 4,           // final blit flips vertically: -1 auto, 0 no, 1 yes
    kHudRef = 5,          // what the game showed under its HUD: 0 the single-warp output (default), 1 the HUD-less image, 2 per pixel the closer one
    kDilate = 6,          // grow the HUD mask by one pixel (default 1)
    kAgeFrames = 7,       // mouse-mark age limit for extra frames, in game-frame times (default 3)
    kAgeCapMs = 8,        // upper bound of that limit in ms (default 250)
    kDeltaScale = 9,      // LiParams.maxDeltaDeg multiplier for extra frames (default 3)
    kDeltaCapDeg = 10,    // and its upper bound in degrees (default 45)
    kLockTimeoutMs = 11,  // how long the presenter waits for the lock before skipping (default 1)
    kMaxMultiple = 12,    // most presents per game frame, the game's own included (default 16)
    kSkipIdle = 13,       // 1 = no extra present when the mouse did not move since the last shown image (default 1)
    kAllowExclusiveFs = 14, // 1 = also present in exclusive fullscreen (default 0)
    kCapture = 15,        // tests: keep a copy of every extra frame for FwPresenterDebugCopyLast
    kRecalibrate = 16,    // any value: measure the final blit again
    kDoNotWait = 17,      // 1 = extra presents use DXGI_PRESENT_DO_NOT_WAIT; a Present that would block is skipped (default 1)
    kHudMethod = 20,      // 1 = exact HUD from the pre-UI / post-UI back buffer pair when render event 2 was seen this frame (default), 0 = always the difference-vs-reference estimate
    kMoveExtra = 21,      // 1 = extra frames also extrapolate the camera translation (default 1)
    kMoveTauMs = 22,      // low-pass time constant for FwFrame.camVelocity in ms, 0 = use it as given (default 50)
    kExactBase = 23,      // exact HUD: what the re-warp is compared with. 0 = the pre-UI back buffer (default), 1 = X(reference) as in the old method
    kBurst = 24,          // diagnostics: save the next N presented pictures (game and extra) as half-size BMPs next to the log
    kOwnSharp = 25,       // built-in warp: 1 = take the nearest source pixel (sharper, slightly jagged), 0 = blend neighbours (default)
    // Cost isolation (diagnosis only, all live, default 0 = normal behaviour). The D3D11 multithread protection stays on in
    // every combination: switching it off while the presenter thread may enter the context is not safe.
    kDiagPresenter = 26,  // 0 normal; 1 = snapshots and final-frame copies continue, the thread never takes the lock or presents;
                          // 2 = also no snapshots / final-frame / pre-UI copies: only the multithread protection is left on
    kDiagNoSnapshot = 27, // 1 = skip the per-frame snapshot copies (colour, depth, single-warp output, mask): extra frames re-warp a stale picture
    kDiagNoHudPass = 28,  // 1 = skip the HUD-difference composite: extra frames show the warped HUD-less image (HUD missing in extra frames)
    kDiagNoMask = 29,     // 1 = skip the no-warp mask copy and pass no mask: the gun warps with the scene in extra frames
    kCalWatchdog = 30,    // 1 = watchdog: recalibrate the final blit when most of the picture counts as HUD for about 1 s while turning (default 1)
    kCalForget = 31,      // tests: any value forgets every accepted final-blit transform (as at process start) and measures again
    kTestExtraCostMs = 32, // tests: spin this many ms inside each extra frame, lock and context held (models the game's 2.5-3.5 ms NVIDIA warp at 4K)
    kLayerFrameStats = 33, // 1 = sample GetFrameStatistics of another layer's swap chain from the presenter thread (default 0: off).
                           // Off because it holds a reference to a chain we do not own and puts a mutex on its Release; not
                           // provably free of a lock-order or destroy-on-our-thread problem against an unknown owner (NvPresent64.dll)
    // 34 .. 39: taken / reserved elsewhere, not accepted here
    kCostLog = 40,        // 0 off (default). N >= 1: cost accounting, one "cost:" line in the log every 10 s; GPU timestamps on one
                          // game frame in N and one extra frame in N. Installs the Present hook (also with Single warp)
    kShowHoles = 41,      // 0 off (default). 1: pixels the warp could not fill are solid black (single warp and extra frames)
    kMoveDelayMs = 42,    // default 0: ms subtracted from the age used for the camera translation only (never below 0)
    kLean = 43,           // bits, default 0 (each bit clear = as before): 1 idle check before the D3D lock, 2 composite without
                          // the unused HUD-difference terms in the exact method, 4 back-buffer render-target view cached,
                          // 8 no snapshot / pre-UI / final copies when no extra frame can follow, 16 the typed no-warp mask
                          // read in place (the single-warp output half of 16 is NOT implemented)
    kProtectOnly = 44,    // 0 off (default). 1: diagnostic. While the presenter is OFF (Single warp), D3D11 multithread protection is
                          // switched on anyway, to measure what the protection alone costs the game. Nothing else changes
    kLatencyLog = 45,     // 0 off (default). 1: camera latency measurement (mouse input -> Present returned), one "latency:" line
                          // every 5 s, FwPresenterGetLatency. Installs the Present hook (also with Single warp). No D3D call of its own
    kCostProbeS = 46,     // 0 off (default, as before). S > 0: the pacing planner's extra-frame cost estimate may not stay stale:
                          // when the cost alone cut every frame to no extra frame and nothing was measured for S seconds, one
                          // probe extra frame right after the game's Present re-measures it (at most one per S seconds)
    kBackoff = 47,        // opt-in: skip snapshots during sustained one-present plans or repeated nonblocking Present refusals
    kKeyCount
};
bool keyAccepted(int key) { return key > 0 && key < kKeyCount && !(key >= 34 && key <= 39); }
std::atomic<float> g_t[kKeyCount];
struct TuneInit { TuneInit() {
    for (auto& v : g_t) v = 0;
    g_t[kTolerance] = 0.04f; g_t[kXform] = -1; g_t[kFlipV] = -1; g_t[kDilate] = 1; g_t[kAgeFrames] = 3; g_t[kAgeCapMs] = 250;
    g_t[kDeltaScale] = 3; g_t[kDeltaCapDeg] = 45; g_t[kLockTimeoutMs] = 1; g_t[kMaxMultiple] = 16; g_t[kSkipIdle] = 1; g_t[kDoNotWait] = 1;
    g_t[kHudMethod] = 1; g_t[kMoveExtra] = 1; g_t[kMoveTauMs] = 50; g_t[kCalWatchdog] = 1;
} } g_tuneInit;
// Bit 4 (cached back-buffer view) is switched off here after review: the cached view keeps a reference on the back buffer
// between extra frames, ResizeBuffers1 is not hooked, and a swap chain Release would take our lock. It saves microseconds.
// The code for it stays (never reached) until those paths are covered and it has run on a GPU.
int leanBits() { float v = g_t[kLean].load(); return v > 0 && v < 1e6f ? ((int)v & ~4) : 0; }
bool costEnabled() { return g_t[kCostLog].load() >= 1.0f; }
bool latencyEnabled() { return g_t[kLatencyLog].load() >= 1.0f; }
std::atomic<int> g_enableEdge{0};          // presenter switched 0 -> 1: recalibrate the final blit at the next render event

// ---------------------------------------------------------------- shared atomics
std::atomic<int> g_enable{0}, g_targetHz{0}, g_hudMode{1}, g_running{0};
std::atomic<bool> g_windowOpen{false};
std::atomic<int64_t> g_lastGameQpc{0};
std::atomic<double> g_periodSec{0};
std::atomic<uint32_t> g_gameFrames{0}, g_extra{0}, g_skippedBusy{0}, g_failures{0};
std::atomic<uint32_t> g_slots{0}, g_idleSkips{0}, g_lateSlots{0};   // pacing: slots tried, nothing new to show, woke more than half a slot late
// Movement mode 2: extra-frame tries (extraPrep, after the late view, before the idle decision) whose snapshot frame's next
// position was already handed over (FwSetNextMove) / not yet. Process-wide; the pacing line prints the 10 s difference,
// FwPresenterDebugPacing [11] / [12] the change since its last call.
std::atomic<uint32_t> g_nmHave{0}, g_nmMissing{0}, g_dbgNmHave{0}, g_dbgNmMissing{0};
std::atomic<int> g_refreshHz{0};          // refresh rate of the monitor the game's window is on (0 = not known yet)
std::atomic<HWND> g_hwnd{nullptr};
std::atomic<int> g_lastN{0};
std::atomic<uint32_t> g_oneStreak{0};     // game frames in a row the planner gave 1 present (the game's own: no extra frame), tuning 43 bit 8
std::atomic<uint32_t> g_leanSnapSkipped{0};   // render events whose snapshot copies tuning 43 bit 8 left out
std::atomic<float> g_lastAgeMs{0}, g_presentHz{0}, g_gameHz{0}, g_hookWaitMs{0}, g_eventWaitMs{0}, g_holdMaxMs{0};
std::atomic<int> g_swapEffect{-1}, g_bufferCount{0}, g_swapFlags{0};
std::atomic<IDXGISwapChain*> g_sc{nullptr};          // the game's swap chain. NOT a reference: see the Release hook
std::atomic<IDXGISwapChain*> g_scSeen{nullptr};      // last swap chain ACCEPTED (on the game's device). Rejected ones go to g_scRej
std::atomic<int> g_scSeenOk{0};
// ---- another layer's swap chain: presents through the hook but is not on the game's device (NVIDIA Smooth Motion's
// NvPresent64.dll, an overlay). It is counted and identified, never drawn on. Kept apart from g_scSeen so that the game's
// chain and such a chain presenting in turn do not re-identify each other on every frame.
std::atomic<IDXGISwapChain*> g_scRej{nullptr};       // last chain rejected for the device reason. NOT a reference: cleared when it dies
std::atomic<uint32_t> g_lyTotal{0};                  // its presents through our hook (all such chains)
std::atomic<DWORD> g_lyTid[4];                       // the first 4 threads that presented on them, and their counts
std::atomic<uint32_t> g_lyTidN[4], g_lyTidOther{0};
std::atomic<int64_t> g_lyFirstQpc{0}, g_lyLastQpc{0};
std::atomic<uint32_t> g_lyLastSync{0}, g_lyLastFlags{0};
std::atomic<uint32_t> g_renderEvents{0}, g_snapFrames{0}, g_snapSkipped{0}, g_statsSamples{0};
std::atomic<int> g_lyActive{0};                      // presenter thread: state last logged (for the transition lines)
std::atomic<float> g_lyHookHz{0}, g_lyStatsHz{-1}, g_lyGameHz{0};
std::atomic<int64_t> g_lyStatsQpc{0}, g_identQpc{0};
// Frame statistics of that chain. The presenter thread asks (g_fsReq); the hooked Present of that chain, where the pointer
// is known to be alive, AddRefs it and puts it in g_fsSlot; the presenter thread takes it under g_fsMx, calls
// GetFrameStatistics and releases it at once. Every Release of that chain through the hook takes g_fsMx too and, when
// only our reference would be left, drops ours first: the owner's own last Release stays the last one, on its thread.
// No reference is kept between two samples (a lingering one would stop a new swap chain on that window).
std::recursive_mutex g_fsMx;   // recursive: a chain dying under it may Release itself again
std::atomic<int> g_fsReq{0}, g_fsClosed{1};          // closed: no presenter thread to take a hand-off (hook takes it back)
std::atomic<IDXGISwapChain*> g_fsSlot{nullptr}, g_fsHeld{nullptr};
HANDLE g_thread = nullptr, g_stopEvt = nullptr, g_wakeEvt = nullptr;
// Freeze watchdog: the step each side is in (fw::w*, 0 = not in our code) and since when (QPC).
std::atomic<int> g_wdStage[2] = {};
std::atomic<int64_t> g_wdQpc[2] = {};
HANDLE g_wdThread = nullptr, g_wdStop = nullptr;
std::mutex g_cfgMx;
int64_t g_freq = 0;
// Pacing: when the window for extra frames closes (render event 1) and how long it stays closed (EMA, seconds).
std::atomic<int64_t> g_closeQpc{0};
std::atomic<int64_t> g_closeAskQpc{0};   // when render event 1 asked for the lock (g_closeQpc minus its wait): the end of the open part
std::atomic<int64_t> g_openQpc{0};   // == g_lastGameQpc when the window opened at that game present (0: it did not)
std::atomic<double> g_closedSec{0}, g_closedDevSec{0};   // EMA of the shut time and of its deviation from that EMA
std::atomic<uint32_t> g_shutLost{0};                    // planned slots not reached because the window had shut
const uint32_t kOpenRing = 32;                          // open part of the last 32 game frames (seconds): game present -> render event 1
std::atomic<float> g_openRing[kOpenRing];
std::atomic<uint32_t> g_openN{0};
// Cost accounting for the pacing log, in QPC ticks. Written under fw::mutex() by the game's Present hook, read and reset
// by the presenter thread outside it (atomics; a lost max now and then is harmless).
std::atomic<int64_t> g_hookWaitSumQ{0}, g_hookWaitMaxQ{0}, g_hookWorkSumQ{0}, g_hookWorkMaxQ{0};
std::atomic<uint32_t> g_hookN{0};
std::atomic<int64_t> g_eventWaitSumUs{0}, g_eventWaitMaxUs{0}; std::atomic<uint32_t> g_eventN{0};   // render event 1: wait for our lock
// Tests (FwPresenterDebugPacing): the same, never reset by the pacing log; and the planner's per-frame plan.
std::atomic<int64_t> g_dbgEventWaitSumUs{0}, g_dbgEventWaitMaxUs{0}; std::atomic<uint32_t> g_dbgEventN{0};
std::atomic<uint32_t> g_dbgPlanFrames{0}, g_dbgPlanPresents{0}, g_dbgPlanWant{0}, g_dbgLimTarget{0}, g_dbgLimFit{0}, g_dbgLimCap{0};
std::atomic<float> g_dbgOpenMs{0}, g_dbgCostMs{0};
std::atomic<uint32_t> g_dbgNoFit{0};
std::atomic<uint32_t> g_noRoomStreak{0};   // game frames in a row cut to no extra frame because none fits (readout)
std::atomic<int64_t> g_dbgShortUs{0};
void atomicMaxQ(std::atomic<int64_t>& a, int64_t v) { int64_t o = a.load(); while (v > o && !a.compare_exchange_weak(o, v)) {} }

int64_t qpc() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }
double msSince(int64_t t0) { return (qpc() - t0) * 1000.0 / (double)g_freq; }

// ---------------------------------------------------------------- cost accounting (tuning 40; nothing runs while it is 0)
// CPU: QPC ticks per stage (sum, worst, count), atomics so any thread may add. GPU: a pool of timestamp groups, used under
// fw::mutex() only. A group is one TIMESTAMP_DISJOINT query with up to kGsPairs begin/end timestamp pairs, one pair per
// stage, so Unity's own work between two of our stages is never billed to us. A game group is opened at render event 1 of
// a sampled frame (one in N) and closed in the game's Present hook (or, without a Present through the hook, at the next
// render event 1); an extra-frame group is opened and closed inside one extra frame (inside Enter/Leave), never while a
// game group is open. Results are read with GetData(DONOTFLUSH) at later groups; not ready = looked at again, disjoint or
// older than 240 game frames = dropped. Queries are created once per slot and device: no allocation per frame.
struct CostAcc { std::atomic<int64_t> sum{0}, max{0}; std::atomic<uint32_t> n{0}; };
CostAcc g_cc[fw::kCostCpuN];
void costAdd(int s, int64_t t) {
    if (s < 0 || s >= fw::kCostCpuN || t < 0) return;
    g_cc[s].sum.fetch_add(t, std::memory_order_relaxed); atomicMaxQ(g_cc[s].max, t); g_cc[s].n.fetch_add(1, std::memory_order_relaxed);
}
const int kGsPairs = 10, kGsSlots = 24;
struct GSlot {
    ComPtr<ID3D11Query> dis, ts[kGsPairs * 2];
    int8_t st[kGsPairs] = {}; bool ended[kGsPairs] = {};
    int n = 0; bool busy = false, extra = false; uint32_t endFrame = 0;
};
GSlot g_gs[kGsSlots];
int g_gsCur = -1;                                   // the open group, -1 none
ComPtr<ID3D11Device> g_gsDev; ComPtr<ID3D11DeviceContext> g_gsCtx;   // device (and its immediate context) of the pool
double g_gSum[fw::kCostGpuN] = {}; uint32_t g_gN[fw::kCostGpuN] = {};
uint32_t g_gGame = 0, g_gExtra = 0, g_gLost = 0, g_gDisjoint = 0;
uint32_t g_costFrameNo = 0, g_costXNo = 0, g_costFrames = 0;
uint32_t g_costX0 = 0, g_costIdle0 = 0, g_costBusy0 = 0;
uint32_t g_presentBusy = 0, g_costPresentBusy0 = 0, g_costSnap0 = 0;   // fw::mutex() held
int64_t g_costLogQ = 0; bool g_costActive = false;

// ---------------------------------------------------------------- camera latency (tuning 45; nothing runs while it is 0)
// Per picture handed to the game's swap chain: tP = QPC when its Present returned, tCam = time of the newest mouse input
// in its aim. Unwarped / warp refused: tCam = LiParams.sinceQpc of the frame. Warp ran (applied >= 0): tCam =
// max(tWarp - D, sinceQpc), tWarp = QPC at its LiBuildTargetView(Extra) call, D = LiGetInputDelayMs read right after it.
// Look-ahead (prediction) is not counted. Age a = tP - tCam; the picture stays d = next tP - tP. "with": every present on
// the game's chain (game + extra), sum(a*d + d*d/2) / sum(d). "without": the game's presents only, a = tP - sinceQpc,
// d = to the next game present. Intervals over 100 ms are dropped, and so is the interval of a picture with no age
// (a game Present without a render event 1 before it: menus, loading). Recorded by the thread that presented: the
// game's Present (render thread, under fw::mutex() with the presenter on) and extra presents (presenter thread, under
// fw::mutex()); g_latLk is held only for the few stores and never across a Present. The 5 s line is written by the game's
// present path, outside g_latLk. No D3D call here.
extern "C" float LiGetInputDelayMs();   // lateinput.cpp (linked into this DLL)
SRWLOCK g_latLk = SRWLOCK_INIT;
struct LatWin {
    int64_t startQ = 0;
    double withNum = 0, withDen = 0, woNum = 0, woDen = 0;     // ms*ms, ms
    uint32_t gAll = 0, xAll = 0, gN = 0, xN = 0;                // presents (all) / with an age
    double gSum = 0, gMax = 0, xSum = 0, xMax = 0;              // ages, ms
};
struct LatPrev { int64_t tP = 0; double a = 0; bool valid = false; };
LatWin g_lw;
LatPrev g_lpAny, g_lpGame;          // last picture on screen (any kind) / last game present ("without" age)
float g_latOut[6] = {}; int g_latHave = 0;
// The game frame's values, from fwnative's render event 1 to the hook that sees its Present (both on the render thread).
std::atomic<int64_t> g_latPendSince{0}, g_latPendCam{0};

void latResetLocked() { g_lw = LatWin{}; g_lpAny = LatPrev{}; g_lpGame = LatPrev{}; g_latHave = 0; g_latPendSince = 0; g_latPendCam = 0; }
void latReset() { AcquireSRWLockExclusive(&g_latLk); latResetLocked(); ReleaseSRWLockExclusive(&g_latLk); }
void latAddInterval(double& num, double& den, const LatPrev& prev, int64_t tP) {
    if (!prev.valid || !g_freq) return;
    double d = (tP - prev.tP) * 1000.0 / (double)g_freq;
    if (!(d > 0) || d > 100.0) return;                          // hitch, menu, loading: not in the sums
    num += prev.a * d + d * d * 0.5; den += d;
}
// tCam / since <= 0: no age for this picture (it still ends the previous picture's interval).
void latRecord(int64_t tP, int64_t tCam, int64_t since, bool game) {
    if (!g_freq) return;
    char line[400]; line[0] = 0;
    AcquireSRWLockExclusive(&g_latLk);
    bool valid = tCam > 0 && tCam <= tP;
    double a = valid ? (tP - tCam) * 1000.0 / (double)g_freq : 0;
    if (!g_lw.startQ) g_lw.startQ = tP;
    latAddInterval(g_lw.withNum, g_lw.withDen, g_lpAny, tP);
    g_lpAny = LatPrev{tP, a, valid};
    if (game) {
        bool wv = since > 0 && since <= tP;
        latAddInterval(g_lw.woNum, g_lw.woDen, g_lpGame, tP);
        g_lpGame = LatPrev{tP, wv ? (tP - since) * 1000.0 / (double)g_freq : 0, wv};
        g_lw.gAll++;
        if (valid) { g_lw.gN++; g_lw.gSum += a; if (a > g_lw.gMax) g_lw.gMax = a; }
    } else {
        g_lw.xAll++;
        if (valid) { g_lw.xN++; g_lw.xSum += a; if (a > g_lw.xMax) g_lw.xMax = a; }
    }
    double secs = (tP - g_lw.startQ) / (double)g_freq;
    if (game && secs >= 5.0) {
        const LatWin& w = g_lw;
        double with = w.withDen > 0 ? w.withNum / w.withDen : 0, wo = w.woDen > 0 ? w.woNum / w.woDen : 0;
        double gm = w.gN ? w.gSum / w.gN : 0, xm = w.xN ? w.xSum / w.xN : 0;
        double gfps = w.gAll / secs, sfps = (w.gAll + w.xAll) / secs;
        float dly = LiGetInputDelayMs();
        if (w.withDen > 0 && w.woDen > 0) {
            float v[6] = {(float)with, (float)wo, (float)gfps, (float)(w.xAll / secs), (float)xm, (float)gm};
            memcpy(g_latOut, v, sizeof v); g_latHave = 6;
            snprintf(line, sizeof line, "latency: with %.1f ms (game presents %u mean %.1f max %.1f, extra presents %u mean %.1f max %.1f) | without %.1f ms | input delay %.1f ms | game %.1f fps, shown %.1f fps",
                     with, w.gN, gm, w.gMax, w.xN, xm, w.xMax, wo, dly, gfps, sfps);
        } else {
            g_latHave = 0;   // nothing measured in this window (menus, loading, warp not rendering): the export says so
            snprintf(line, sizeof line, "latency: nothing measured in the last %.1f s (%u game presents, %u with a mouse mark; %u extra presents): no frame was rendered through the warp event",
                     secs, w.gAll, w.gN, w.xAll);
        }
        g_lw = LatWin{}; g_lw.startQ = tP;   // the next window; the pictures on screen now carry over
    }
    ReleaseSRWLockExclusive(&g_latLk);
    if (line[0]) logf("%s", line);
}
// The game's Present returned at tP (render thread). Takes the pending values of its render event 1 (none: no age).
void latGamePresent(HRESULT hr, int64_t tP) {
    int64_t since = g_latPendSince.exchange(0), cam = g_latPendCam.exchange(0);
    if (FAILED(hr)) return;
    latRecord(tP, cam, since, true);
}

void gpuClose() {   // lock held, on a thread that may use the context
    if (g_gsCur < 0) return;
    GSlot& s = g_gs[g_gsCur]; g_gsCur = -1;
    if (g_gsCtx) g_gsCtx->End(s.dis.Get());
    s.busy = true; s.endFrame = g_costFrameNo;
}
void gpuPoolDrop() {   // lock held: forget every group (device change, tuning 40 off). Releases the queries.
    g_gsCur = -1;
    for (auto& s : g_gs) { s.dis.Reset(); for (auto& q : s.ts) q.Reset(); s.n = 0; s.busy = false; }
    g_gsCtx.Reset(); g_gsDev.Reset();
}
// The pool belongs to ctx's device (a new device: everything of the old one is dropped first).
bool gpuEnsureDev(ID3D11DeviceContext* ctx) {
    if (!ctx) return false;
    ComPtr<ID3D11Device> d; ctx->GetDevice(&d);
    if (!d) return false;
    if (d.Get() != g_gsDev.Get()) { gpuPoolDrop(); g_gsDev = d; g_gsCtx = ctx; }
    return true;
}
void gpuCollect() {    // lock held, on a thread that may use the context; never waits
    if (!g_gsCtx) return;
    for (auto& s : g_gs) {
        if (!s.busy) continue;
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj{};
        if (g_gsCtx->GetData(s.dis.Get(), &dj, sizeof dj, D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) {
            if (g_costFrameNo - s.endFrame > 240) { s.busy = false; g_gLost++; }
            continue;
        }
        UINT64 t[kGsPairs * 2] = {}; bool ok = true;
        for (int i = 0; i < s.n && ok; i++) {
            if (!s.ended[i]) continue;
            ok = g_gsCtx->GetData(s.ts[2 * i].Get(), &t[2 * i], sizeof(UINT64), D3D11_ASYNC_GETDATA_DONOTFLUSH) == S_OK &&
                 g_gsCtx->GetData(s.ts[2 * i + 1].Get(), &t[2 * i + 1], sizeof(UINT64), D3D11_ASYNC_GETDATA_DONOTFLUSH) == S_OK;
        }
        if (!ok) { if (g_costFrameNo - s.endFrame > 240) { s.busy = false; g_gLost++; } continue; }
        s.busy = false;
        if (dj.Disjoint || !dj.Frequency) { g_gDisjoint++; continue; }
        for (int i = 0; i < s.n; i++) {
            if (!s.ended[i] || t[2 * i + 1] < t[2 * i]) continue;
            int st = s.st[i];
            if (st >= 0 && st < fw::kCostGpuN) { g_gSum[st] += (t[2 * i + 1] - t[2 * i]) * 1000.0 / (double)dj.Frequency; g_gN[st]++; }
        }
        if (s.extra) g_gExtra++; else g_gGame++;
    }
}
bool gpuOpen(bool extra) {   // lock held, pool device set, no group open
    if (g_gsCur >= 0 || !g_gsDev || !g_gsCtx) return false;
    int k = -1;
    for (int i = 0; i < kGsSlots; i++) if (!g_gs[i].busy) { k = i; break; }
    if (k < 0) { g_gLost++; return false; }
    GSlot& s = g_gs[k];
    if (!s.dis) {
        D3D11_QUERY_DESC qd{D3D11_QUERY_TIMESTAMP_DISJOINT, 0};
        bool ok = SUCCEEDED(g_gsDev->CreateQuery(&qd, &s.dis));
        qd.Query = D3D11_QUERY_TIMESTAMP;
        for (auto& q : s.ts) if (ok && FAILED(g_gsDev->CreateQuery(&qd, &q))) ok = false;
        if (!ok) { s.dis.Reset(); for (auto& q : s.ts) q.Reset(); return false; }
    }
    g_gsCtx->Begin(s.dis.Get());
    s.n = 0; s.extra = extra; g_gsCur = k;
    return true;
}
void costReset(int64_t now) {   // lock held
    for (auto& a : g_cc) { a.sum = 0; a.max = 0; a.n = 0; }
    for (int i = 0; i < fw::kCostGpuN; i++) { g_gSum[i] = 0; g_gN[i] = 0; }
    g_gGame = g_gExtra = g_gLost = g_gDisjoint = 0; g_costFrames = 0;
    g_costX0 = g_extra.load(); g_costIdle0 = g_idleSkips.load(); g_costBusy0 = g_skippedBusy.load();
    g_costPresentBusy0 = g_presentBusy; g_costSnap0 = g_snapFrames.load();
    g_costLogQ = now;
}
// The "cost:" line (lock held).
int costCompose(int64_t now, char* out, size_t cap) {
    double secs = g_costLogQ ? (now - g_costLogQ) / (double)g_freq : 0.0, fq = (double)g_freq / 1000.0;
    auto avg = [&](int s) { uint32_t n = g_cc[s].n.load(); return n ? g_cc[s].sum.load() / fq / n : 0.0; };
    auto mx = [&](int s) { return g_cc[s].max.load() / fq; };
    uint32_t gf = g_costFrames;
    int64_t held = g_cc[fw::cEv1].sum.load() + g_cc[fw::cEv2].sum.load() + g_cc[fw::cOverlay].sum.load() + g_cc[fw::cHookWork].sum.load() + g_cc[fw::cPresent].sum.load();
    int o = snprintf(out, cap, "cost: %.1f s, game frames %u, extra frames %u, idle skips %u, busy skips %u (Present %u), snapshots %u | render thread ms avg/max: event 1 %.3f/%.3f (lock wait %.3f/%.3f), "
                     "event 2 %.3f/%.3f, overlay %.3f/%.3f, hook %.3f/%.3f (lock wait %.3f/%.3f), game Present %.3f/%.3f (%u), under our lock per game frame %.3f | "
                     "presenter ms avg/max: lock %.3f/%.3f per try (%u), context %.3f/%.3f per entered try (%u), Enter wait %.3f/%.3f",
                     secs, gf, g_extra.load() - g_costX0, g_idleSkips.load() - g_costIdle0, g_skippedBusy.load() - g_costBusy0,
                     g_presentBusy - g_costPresentBusy0, g_snapFrames.load() - g_costSnap0,
                     avg(fw::cEv1), mx(fw::cEv1), avg(fw::cEv1Wait), mx(fw::cEv1Wait), avg(fw::cEv2), mx(fw::cEv2), avg(fw::cOverlay), mx(fw::cOverlay),
                     avg(fw::cHookWork), mx(fw::cHookWork), avg(fw::cHookWait), mx(fw::cHookWait), avg(fw::cPresent), mx(fw::cPresent), g_cc[fw::cPresent].n.load(),
                     gf ? held / fq / gf : 0.0,
                     avg(fw::cXLock), mx(fw::cXLock), g_cc[fw::cXLock].n.load(), avg(fw::cXCtx), mx(fw::cXCtx), g_cc[fw::cXCtx].n.load(), avg(fw::cXEnter), mx(fw::cXEnter));
    if (o < 0 || (size_t)o >= cap) return o < 0 ? 0 : (int)cap - 1;
    static const char* names[fw::kCostGpuN] = {"typed mask", "warp", "colour", "depth", "output", "mask", "overlay", "pre-UI", "final", "x warp", "x composite", "x to Present"};
    o += snprintf(out + o, cap - o, " | GPU ms avg (%u game, %u extra groups read; %u disjoint, %u lost):", g_gGame, g_gExtra, g_gDisjoint, g_gLost);
    for (int s = 0; s < fw::kCostGpuN && o > 0 && (size_t)o < cap; s++) {
        int w = g_gN[s] ? snprintf(out + o, cap - o, " %s %.3f", names[s], g_gSum[s] / g_gN[s]) : snprintf(out + o, cap - o, " %s -", names[s]);
        if (w < 0) break;
        o += w;
    }
    return (size_t)o < cap ? o : (int)cap - 1;
}
// Another layer owns the screen hand-off: its chain presented within the last second and the game's own (accepted) chain
// did not. Nothing changes while the game's chain presents, so with Smooth Motion off this is always false.
bool layerOwnsScreen(int64_t now) {
    if (!g_freq) return false;
    int64_t ly = g_lyLastQpc.load(), gq = g_lastGameQpc.load();
    return ly && now - ly < g_freq && (!gq || now - gq >= g_freq);
}
bool nvPresentLoaded() { return GetModuleHandleW(L"NvPresent64.dll") != nullptr; }

// Tests: start time of every Present that reached the screen queue (kind 0 the game's, 1 extra). Written under fw::mutex().
const uint32_t kPresentRing = 16384;
int64_t g_prT[kPresentRing]; uint8_t g_prK[kPresentRing]; uint64_t g_prN = 0;
void notePresent(int64_t t, int kind) { g_prT[g_prN % kPresentRing] = t; g_prK[g_prN % kPresentRing] = (uint8_t)kind; g_prN++; }

// ---------------------------------------------------------------- hooks
typedef HRESULT(STDMETHODCALLTYPE* PresentFn)(IDXGISwapChain*, UINT, UINT);
typedef HRESULT(STDMETHODCALLTYPE* Present1Fn)(IDXGISwapChain1*, UINT, UINT, const DXGI_PRESENT_PARAMETERS*);
typedef HRESULT(STDMETHODCALLTYPE* ResizeFn)(IDXGISwapChain*, UINT, UINT, UINT, DXGI_FORMAT, UINT);
typedef ULONG(STDMETHODCALLTYPE* ReleaseFn)(IUnknown*);
PresentFn o_present = nullptr;
Present1Fn o_present1 = nullptr;
ResizeFn o_resize = nullptr;
ReleaseFn o_release = nullptr;
void** g_vtable = nullptr;
bool g_hooked = false;
std::atomic<int> g_presentLogs{0};

// ---------------------------------------------------------------- state under fw::mutex()
struct CB { float tol, tx, ty; int mode; int xform, flipV, hudRef, dilate; int debug, clampOut, exact, exactBase; int ovOn, ovFlip, ovPad0, ovPad1; };   // 64 bytes
// Event 4 can arrive while the previous snapshot is still being presented. Only event 1 swaps these
// copies, under fw::mutex(). Incoming is also used in Single warp, where S.dev need never exist.
struct GainCopy {
    ComPtr<ID3D11Texture2D> tex;
    ComPtr<ID3D11ShaderResourceView> srv;
};
GainCopy incoming;
bool gainPending = false;
float incomingMax = 1;
std::atomic<bool> g_wantGainPs{false};
struct LightPipeline {
    ComPtr<ID3D11Device> dev;
    ComPtr<ID3D11DeviceContext1> ctx;
    ComPtr<ID3DDeviceContextState> state, previous;
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> divide, multiply;
    ComPtr<ID3D11BlendState> blend;
    ComPtr<ID3D11SamplerState> sampler;
    ComPtr<ID3D11Buffer> cb;
    ComPtr<ID3D11Texture2D> temp;
    ComPtr<ID3D11RenderTargetView> tempRtv, outputRtv;
    D3D11_VIEWPORT vp{};
} L;
struct State {
    ComPtr<ID3D11Device> dev;
    int ovIdle = 0, preIdle = 0, lightIdle = 0;
    ComPtr<ID3D11DeviceContext> ctx;
    ComPtr<ID3D11DeviceContext1> ctx1;
    ComPtr<ID3D11Multithread> mt;
    bool mtOn = false, singleThreaded = false, refused = false;
    BOOL mtPrev = FALSE;
    int busyRun = 0, skipFrames = 0;   // key 47, under fw::mutex()
    ComPtr<ID3DDeviceContextState> ctxState;
    ID3DDeviceContextState* prevState = nullptr;   // Unity's state while ours is active
    // pipeline
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps;
    ComPtr<ID3D11SamplerState> samp;
    ComPtr<ID3D11Buffer> cb;
    ComPtr<ID3D11RasterizerState> rs;
    bool pipelineFailed = false;
    // snapshot of the last rendered frame
    ComPtr<ID3D11Texture2D> color, depth, mask, ref, warpOut, fin, pre, capture;
    ComPtr<ID3D11ShaderResourceView> colorSrv, refSrv, warpSrv, finSrv, preSrv;
    bool hasMask = false, snapValid = false, finValid = false, eventThisFrame = false;
    bool preThisFrame = false;   // render event 2 copied the back buffer for the frame being built
    bool preValid = false;       // S.pre and S.fin are the pre-UI / post-UI pair of the snapshot frame
    // screen-effect overlay of the snapshot frame (FwOverlay, 0.6.6): K = effects on black, W = effects on white
    ComPtr<ID3D11Texture2D> ovK, ovW;
    ComPtr<ID3D11ShaderResourceView> ovKSrv, ovWSrv;
    int ovState = 0;             // 0 none for this frame, 1 valid, -1 sent but the copy failed (extra frames skip: never shown without it)
    int ovFlip = 0;
    uint32_t ovFrames = 0, ovFails = 0;
    int lastMethod = -1, methodLogs = 0;
    // camera translation
    float vel[3] = {}; int moveEnable = 0; float moveMaxMs = 0, lastMoveMs = 0, singleMoveMs = 0;
    int32_t moveSerial = 0;         // movement mode 2: FwFrame.moveSerial of the snapshot frame
    int64_t presentQpc = 0;         // when the game's last Present returned (the window for its extra frames opened then)
    uint32_t w = 0, h = 0;
    float mats[4][16] = {};
    float renView[16] = {}, baseView[16] = {}, proj[16] = {};   // baseView: the game's own view (== renView without look-ahead)
    LiParams late{};
    int depthInverted = 0;
    int lastDx = 0, lastDy = 0;
    uint32_t snapGameFrame = 0;
    // swap chain facts
    bool fullscreen = false, tearing = false;
    uint32_t fsCheck = 0;
    // calibration of the final blit
    int calib = 0;   // 0 a measurement is wanted, 1 waiting for its read-back, 2 idle
    int calibKind = 0;              // of the measurement in flight: 0 full calibration, 1 watchdog sample (HUD share only)
    const char* calibReason = "first extra frame";
    ComPtr<ID3D11Texture2D> calTex, calStage;
    ComPtr<ID3D11RenderTargetView> calRtv;
    int xform = 0, flipV = 0;       // in use. While not trusted: the last trusted pair, else plain with the flip-only test's answer
    bool trusted = false;           // the last full calibration was accepted (or both values are forced): the re-warp can be shown as it is
    int trustX = -1, trustF = -1;   // last accepted pair (kept across size changes and re-enables as the fallback)
    int64_t calibDoneQpc = 0;       // end of the last full calibration (retry clock while not trusted)
    uint32_t calibRuns = 0, calibAccepted = 0, calibRejectStreak = 0;
    int64_t watchQpc = 0, watchHighSince = 0, watchLastSample = 0, watchCooldownUntil = 0;
    uint32_t watchTrips = 0;
    float watchShare = 0;
    bool calibFromWatch = false;    // the full measurement in flight was started by the watchdog
    bool unmaskedHeldLogged = false;
    float flipCorr[2] = {0, 0};     // last flip-only test: rank correlation of the final frame with X(reference), unflipped / flipped
    int flipCells = 0;
    int evalFails = 0, presentFails = 0;
    bool firstPresentLogged = false;
    // debug capture
    FwPresenterDebugInfo cap{};
    // hold-time bookkeeping
    double holdSumMs = 0; uint32_t holdN = 0; double holdMax = 0; int64_t holdLogQpc = 0;
    double enterSumMs = 0, enterMax = 0;
    // tuning 43 bit 4: render-target view of the game's back buffer, kept between extra frames (holds a reference to the
    // back buffer: dropped in the game's Present, ResizeBuffers, the swap chain's Release, dropSnapshots, presenter stop)
    ComPtr<ID3D11RenderTargetView> bbRtv; ID3D11Texture2D* bbRtvTex = nullptr; IDXGISwapChain* bbRtvSc = nullptr; DXGI_FORMAT bbRtvFmt = DXGI_FORMAT_UNKNOWN;
    GainCopy gain;
    bool gainValid = false;
    // composite shader variants (index: 1 lean = tuning 43 bit 2, 2 holes = tuning 41, 4 light); [0] is S.ps
    ComPtr<ID3D11PixelShader> psVar[8];
    // tuning 43 bit 16: fwnative's typed no-warp mask read in place instead of S.mask (held, refreshed every snapshot)
    ComPtr<ID3D11Texture2D> maskIn;
    bool copiesStale = false;    // a snapshot skipped some copies (in-place mask): diagnosis 27 must copy once before it freezes them
    // the single warp of the snapshot frame (F8 burst index)
    struct SwRec { float yaw = 0, pitch = 0, age = 0, moveMs = 0, move[3] = {0, 0, 0}; bool valid = false; } snapSw;
} S;
std::atomic<bool> g_bbRtvHeld{false};   // S.bbRtv is set (read without the lock by the swap chain's Release hook)
void dropRtvCache() { S.bbRtv.Reset(); S.bbRtvTex = nullptr; S.bbRtvSc = nullptr; g_bbRtvHeld = false; }   // lock held

// The transform in use stops being trusted (size / format change, re-enable, device or snapshots rebuilt): keep showing
// the last accepted pair until a new measurement is accepted.
void distrust(const char* why) {
    S.trusted = false; S.calibReason = why;
    if (S.trustX >= 0) { S.xform = S.trustX; S.flipV = S.trustF; }
}
void dropLight(bool keepIncoming = false) {
    S.gainValid = false; S.gain = {}; L = {};
    if (!keepIncoming || !gainPending) { gainPending = false; incoming = {}; }
    g_wantGainPs = false;
}
// keepWarpIo (Frame Warp switched off, same device): the textures NVIDIA's runtime is handed stay, with their views. Its
// runtime keeps memory for every texture it has seen until its feature is released (measured: the card's use grew at
// every off/on with fresh textures, and not with the built-in warp), so the same ones are handed over again at the next
// switch-on instead of new ones. ensureCopy replaces them if the size, the format or the device has changed by then.
void dropSnapshots(bool keepIncoming = false, bool keepWarpIo = false) {
    fw::dropWarpTextures();   // cached SRVs/UAVs would otherwise pin the snapshot textures
    S.busyRun = S.skipFrames = 0;
    dropLight(keepIncoming);
    S.snapValid = S.finValid = S.eventThisFrame = S.preThisFrame = S.preValid = false;
    g_windowOpen = false;
    if (!keepWarpIo) { S.color.Reset(); S.depth.Reset(); S.mask.Reset(); S.warpOut.Reset(); S.colorSrv.Reset(); S.warpSrv.Reset(); }
    S.ref.Reset(); S.fin.Reset(); S.pre.Reset(); S.capture.Reset();
    S.refSrv.Reset(); S.finSrv.Reset(); S.preSrv.Reset();
    S.ovK.Reset(); S.ovW.Reset(); S.ovKSrv.Reset(); S.ovWSrv.Reset(); S.ovState = 0;
    S.calTex.Reset(); S.calStage.Reset(); S.calRtv.Reset();
    S.calib = 0; S.calibKind = 0; distrust("snapshots rebuilt"); S.watchHighSince = 0;
    S.w = S.h = 0; S.cap = {};
    dropRtvCache(); S.maskIn.Reset(); S.copiesStale = false; S.snapSw = State::SwRec{};
}
void dropAll(bool keepWarpIo = false) {
    dropSnapshots(true, keepWarpIo);   // Begin can retire the old presenter between events 4 and 1
    S.vs.Reset(); S.ps.Reset(); S.samp.Reset(); S.cb.Reset(); S.rs.Reset(); S.ctxState.Reset();
    for (auto& p : S.psVar) p.Reset();
    S.mt.Reset(); S.ctx1.Reset(); S.ctx.Reset(); S.dev.Reset();
    S.mtOn = false; S.refused = false; S.pipelineFailed = false; S.evalFails = S.presentFails = 0;
}

DXGI_FORMAT typed(DXGI_FORMAT f) {   // a plain, non-sRGB typed format of the same family: copies and raw reads
    switch (f) {
        case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
        case DXGI_FORMAT_R32G32B32A32_TYPELESS: return DXGI_FORMAT_R32G32B32A32_FLOAT;
        case DXGI_FORMAT_R8G8B8A8_TYPELESS: case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: return DXGI_FORMAT_R8G8B8A8_UNORM;
        case DXGI_FORMAT_B8G8R8A8_TYPELESS: case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB: return DXGI_FORMAT_B8G8R8A8_UNORM;
        case DXGI_FORMAT_B8G8R8X8_TYPELESS: case DXGI_FORMAT_B8G8R8X8_UNORM_SRGB: return DXGI_FORMAT_B8G8R8X8_UNORM;
        case DXGI_FORMAT_R10G10B10A2_TYPELESS: return DXGI_FORMAT_R10G10B10A2_UNORM;
        case DXGI_FORMAT_R32_TYPELESS: case DXGI_FORMAT_D32_FLOAT: return DXGI_FORMAT_R32_FLOAT;
        case DXGI_FORMAT_R16_TYPELESS: case DXGI_FORMAT_D16_UNORM: return DXGI_FORMAT_R16_UNORM;
        case DXGI_FORMAT_R8_TYPELESS: return DXGI_FORMAT_R8_UNORM;
        default: return f;
    }
}
bool isFloatFormat(DXGI_FORMAT f) { return f == DXGI_FORMAT_R16G16B16A16_FLOAT || f == DXGI_FORMAT_R32G32B32A32_FLOAT || f == DXGI_FORMAT_R11G11B10_FLOAT; }

// (Re)creates `t` as a plain copy target for `src` (same size, typed format). Returns false when unusable.
bool ensureCopy(ComPtr<ID3D11Texture2D>& t, ComPtr<ID3D11ShaderResourceView>* srv, ID3D11Resource* src, UINT bind, const char* what,
                ID3D11Device* dev = nullptr, DXGI_FORMAT format = DXGI_FORMAT_UNKNOWN) {
    ComPtr<ID3D11Texture2D> s;
    if (!src || FAILED(src->QueryInterface(IID_PPV_ARGS(&s)))) return false;
    D3D11_TEXTURE2D_DESC sd; s->GetDesc(&sd);
    if (sd.SampleDesc.Count != 1) return false;
    DXGI_FORMAT fmt = format == DXGI_FORMAT_UNKNOWN ? typed(sd.Format) : format;
    if (!dev) dev = S.dev.Get();
    if (t) {
        D3D11_TEXTURE2D_DESC td; t->GetDesc(&td);
        ComPtr<ID3D11Device> own; t->GetDevice(&own);
        if (own.Get() != dev) { t.Reset(); if (srv) srv->Reset(); }   // kept across a switch-off, and the device is another one now
        else if (td.Width == sd.Width && td.Height == sd.Height && td.Format == fmt && (!srv || srv->Get())) return true;
        t.Reset(); if (srv) srv->Reset();
    }
    D3D11_TEXTURE2D_DESC td{}; td.Width = sd.Width; td.Height = sd.Height; td.MipLevels = 1; td.ArraySize = 1; td.Format = fmt;
    td.SampleDesc.Count = 1; td.Usage = D3D11_USAGE_DEFAULT; td.BindFlags = bind;
    HRESULT hr = dev->CreateTexture2D(&td, nullptr, &t);
    if (SUCCEEDED(hr) && srv) hr = dev->CreateShaderResourceView(t.Get(), nullptr, srv->ReleaseAndGetAddressOf());
    if (FAILED(hr)) { logf("presenter: creating the %s copy (%ux%u fmt %u) failed 0x%08lX", what, sd.Width, sd.Height, fmt, hr); t.Reset(); return false; }
    logf("presenter: %s copy %ux%u fmt %u (source fmt %u)", what, sd.Width, sd.Height, fmt, sd.Format);
    return true;
}

// ---------------------------------------------------------------- composite shader
const char kHlsl[] = R"(
Texture2D tWarp : register(t0);
Texture2D tFinal : register(t1);
Texture2D tRef : register(t2);
Texture2D tHudless : register(t3);
Texture2D tPre : register(t4);
Texture2D tOvK : register(t5);
Texture2D tOvW : register(t6);
SamplerState sLin : register(s0);
cbuffer C : register(b0) { float tol; float2 bbTexel; int mode; int xform; int flipV; int hudRef; int dilate; int debug; int clampOut; int exact; int exactBase; int ovOn; int ovFlip; int2 ovPad; };
struct V { float4 p : SV_Position; float2 uv : TEXCOORD0; };
V vs(uint id : SV_VertexID) { V o; o.uv = float2((id << 1) & 2, id & 2); o.p = float4(o.uv * float2(2, -2) + float2(-1, 1), 0, 1); return o; }
#ifdef FW_GAIN
Texture2D tGain : register(t7);
cbuffer L : register(b1) { float gainMax; float3 lightPad; };
float G(float2 uv) { return 1 + saturate(tGain.SampleLevel(sLin, uv, 0).r) * (gainMax - 1); }
float4 psDivide(V i) : SV_Target {
    float4 c = tWarp.Load(int3(i.p.xy, 0));
    // A pixel the light has blown out to white holds no information about the surface: dividing it gives a grey that is
    // too dark, and where the re-aim moves it to a place with less light it shows as a dark band (13 Dec raid). Such a
    // channel is left as it is: multiplied back it stays at white wherever it lands. Per channel and only from 0.97 up
    // (review): a coloured bright surface keeps its colour, and a still picture changes by at most 3 % in that channel.
    float3 keep = smoothstep(0.97, 0.999, c.rgb) * step(c.rgb, 1.002);
    return float4(c.rgb / lerp(G(i.uv).xxx, 1, keep), c.a);
}
float4 psMultiply(V i) : SV_Target { return float4(G(i.uv).xxx, 1); } // RGB-only destination colour blend
#endif
float3 toSrgb(float3 c) { return lerp(c * 12.92, 1.055 * pow(max(c, 1e-8), 1 / 2.4) - 0.055, step(0.0031308, c)); }
float3 toLin(float3 c) { return lerp(c / 12.92, pow((max(c, 0) + 0.055) / 1.055, 2.4), step(0.04045, c)); }
// hudless-space colour -> what the game's final blit writes into the back buffer
float3 X(float3 c) { if (clampOut) c = saturate(c); if (xform == 1) c = toSrgb(c); else if (xform == 2) c = toLin(c); return c; }
float2 U(float2 uv) { return flipV ? float2(uv.x, 1 - uv.y) : uv; }
float md(float3 a) { return max(a.r, max(a.g, a.b)); }
// Screen-effect overlay (0.6.6): what the game's screen-fixed effects do to a picture, per channel out = K + (W - K) * in,
// at q = the hudless-space coordinate. Applied to every hudless-space sample (re-warp, reference, HUD-less), so the
// composite compares like with like: the game's frame has the effects drawn after the warp. Off: the sample unchanged.
float3 OV(float3 c, float2 q) {
    if (!ovOn) return c;
    float2 o = ovFlip ? float2(q.x, 1 - q.y) : q;
    float3 k = tOvK.SampleLevel(sLin, o, 0).rgb, w = tOvW.SampleLevel(sLin, o, 0).rgb;
    return k + (w - k) * c;
}
float3 H(Texture2D t, float2 uv) { float2 q = U(uv); return OV(t.SampleLevel(sLin, q, 0).rgb, q); }   // a hudless-space picture at screen uv
void diffs(float2 uv, out float d1, out float d2) {
    float3 f = tFinal.SampleLevel(sLin, uv, 0).rgb;
    d1 = md(abs(f - X(H(tRef, uv))));
    d2 = md(abs(f - X(H(tHudless, uv))));
}
float hudDiff(float2 uv) { float d1, d2; diffs(uv, d1, d2); return hudRef == 0 ? d1 : (hudRef == 1 ? d2 : min(d1, d2)); }
float4 ps(V i) : SV_Target {
    float2 uv = i.uv;
    // calibration tiles: R, G = difference to X(reference) / X(HUD-less) x4, B = sqrt(brightness of the game's final frame
    // there), A = sqrt(brightness of this candidate's X(reference) there) (sqrt: more steps for dark pictures in 8 bits)
    if (mode == 2) { float d1, d2; diffs(uv, d1, d2);
        return float4(saturate(d1 * 4), saturate(d2 * 4), sqrt(saturate(md(tFinal.SampleLevel(sLin, uv, 0).rgb))), sqrt(saturate(md(X(H(tRef, uv)))))); }
#ifdef FW_HOLES
    if (tWarp.SampleLevel(sLin, U(uv), 0).a < -0.5) return float4(0, 0, 0, 1);   // tuning 41: the warp could not fill this pixel
#endif
#ifdef FW_GAIN
    float2 q = U(uv);
    float gain = G(q);
    if (debug == 4) return float4((gain / gainMax).xxx, 1);
    float3 w = X(OV(tWarp.SampleLevel(sLin, q, 0).rgb * gain, q));
#else
    float3 w = X(H(tWarp, uv));
#endif
    if (mode == 0) return float4(w, 1);
    float4 f = tFinal.SampleLevel(sLin, uv, 0);
#ifdef FW_LEAN
    float d1 = 0, d2 = 0; float3 r = 0;   // tuning 43 bit 2 (exact method only): the difference terms only where they are read
    if (!exact || exactBase) {
        diffs(uv, d1, d2);
        bool useHudless = hudRef == 1 || (hudRef == 2 && d2 < d1);
        r = X(useHudless ? H(tHudless, uv) : H(tRef, uv));
    }
#else
    float d1, d2; diffs(uv, d1, d2);
    bool useHudless = hudRef == 1 || (hudRef == 2 && d2 < d1);
    float3 r = X(useHudless ? H(tHudless, uv) : H(tRef, uv));
#endif
    if (exact) {
        // F = post-UI, P = pre-UI back buffer of the same frame: F = a U + (1 - a) P. The smallest coverage a that can
        // explain the pair, per channel; the re-warped scene then goes under the HUD: F' = F + (1 - a)(W - P).
        float3 P = tPre.SampleLevel(sLin, uv, 0).rgb;
        float3 Ps = saturate(P), dF = saturate(f.rgb) - Ps;
        float a = saturate(md(max(dF / max(1 - Ps, 1e-3), -dF / max(Ps, 1e-3))));
        bool untouched = md(abs(f.rgb - P)) < 0.5 / 255;
        if (untouched) a = 0;
        float3 base = exactBase ? r : P;
        float3 o = (untouched && !exactBase) ? w : f.rgb + (w - base) * (1 - a);
        if (debug == 1) return float4(a, a, a, 1);
        if (debug == 2) return float4(w, 1);
        if (debug == 3) return float4(saturate(md(abs(f.rgb - P)) * 8).xxx, 1);
        return float4(o, f.a);
    }
    float d = hudRef == 0 ? d1 : (hudRef == 1 ? d2 : min(d1, d2));
    if (dilate) {
        d = max(d, max(max(hudDiff(uv + float2(bbTexel.x, 0)), hudDiff(uv - float2(bbTexel.x, 0))),
                       max(hudDiff(uv + float2(0, bbTexel.y)), hudDiff(uv - float2(0, bbTexel.y)))));
    }
    float hud = smoothstep(tol, tol * 2, d);
    // The game's own frame plus what the re-warp changed in the scene; HUD pixels keep the game's frame untouched.
    float3 o = f.rgb + (w - r) * (1 - hud);
    if (debug == 1) return float4(hud, hud, hud, 1);
    if (debug == 2) return float4(w, 1);
    if (debug == 3) return float4(saturate(d * 8).xxx, 1);
    return float4(o, f.a);
}
)";

typedef HRESULT(WINAPI* D3DCompileFn)(LPCVOID, SIZE_T, LPCSTR, const void*, void*, LPCSTR, LPCSTR, UINT, UINT, ID3DBlob**, ID3DBlob**);

ID3DBlob *g_vsBlob = nullptr, *g_psBlob = nullptr;   // compiled once per process, on the presenter thread, outside every lock
void compileShaders() {
    if (g_psBlob) return;
    HMODULE comp = LoadLibraryW(L"d3dcompiler_47.dll");
    D3DCompileFn compile = comp ? (D3DCompileFn)GetProcAddress(comp, "D3DCompile") : nullptr;
    if (!compile) { logf("presenter: d3dcompiler_47.dll not available"); return; }
    ComPtr<ID3DBlob> vsb, psb, err;
    HRESULT hr = compile(kHlsl, sizeof(kHlsl) - 1, "fwpresenter", nullptr, nullptr, "vs", "vs_5_0", 0, 0, &vsb, &err);
    if (SUCCEEDED(hr)) hr = compile(kHlsl, sizeof(kHlsl) - 1, "fwpresenter", nullptr, nullptr, "ps", "ps_5_0", 0, 0, &psb, &err);
    if (FAILED(hr)) { logf("presenter: shader compile failed 0x%08lX %s", hr, err ? (const char*)err->GetBufferPointer() : ""); return; }
    g_vsBlob = vsb.Detach(); g_psBlob = psb.Detach();
}
// Variants of the composite pixel shader, compiled with FW_LEAN (1), FW_HOLES (2) and/or FW_GAIN (4). The
// default shader above is compiled without defines, so its preprocessed text is exactly the old one. Presenter thread,
// outside every lock, once per variant and process, only when a key asks for it.
ID3DBlob* g_psVarBlob[8] = {};
bool g_psVarTried[8] = {};
void compileVariant(int v) {
    if (v <= 0 || v > 7 || g_psVarBlob[v] || g_psVarTried[v]) return;
    g_psVarTried[v] = true;
    HMODULE comp = LoadLibraryW(L"d3dcompiler_47.dll");
    D3DCompileFn compile = comp ? (D3DCompileFn)GetProcAddress(comp, "D3DCompile") : nullptr;
    if (!compile) return;
    struct Macro { const char* name; const char* def; } defs[4] = {};
    int k = 0;
    if (v & 1) defs[k++] = {"FW_LEAN", "1"};
    if (v & 2) defs[k++] = {"FW_HOLES", "1"};
    if (v & 4) defs[k++] = {"FW_GAIN", "1"};
    ComPtr<ID3DBlob> psb, err;
    HRESULT hr = compile(kHlsl, sizeof(kHlsl) - 1, "fwpresenter", defs, nullptr, "ps", "ps_5_0", 0, 0, &psb, &err);
    if (FAILED(hr)) { logf("presenter: composite variant %d did not compile 0x%08lX %s", v, hr, err ? (const char*)err->GetBufferPointer() : ""); return; }
    g_psVarBlob[v] = psb.Detach();
    logf("presenter: composite variant %d compiled (%s%s%s)", v, (v & 1) ? "lean " : "", (v & 2) ? "holes " : "", (v & 4) ? "light" : "");
}
// Lock held (device call only). The variant's pixel shader, or null while it is not compiled (the caller uses S.ps).
ID3D11PixelShader* variantPs(int v) {
    if (v <= 0 || v > 7) return nullptr;
    if (!S.psVar[v] && g_psVarBlob[v] && S.dev)
        S.dev->CreatePixelShader(g_psVarBlob[v]->GetBufferPointer(), g_psVarBlob[v]->GetBufferSize(), nullptr, &S.psVar[v]);
    return S.psVar[v].Get();
}

// Lock held, but NOT the D3D lock: only device (not context) calls.
bool ensurePipeline() {
    if (S.ps && S.ctxState) return true;
    if (S.pipelineFailed) return false;
    S.pipelineFailed = true;   // cleared on success
    if (!g_psBlob) return false;
    ID3DBlob *vsb = g_vsBlob, *psb = g_psBlob;
    HRESULT hr = S.dev->CreateVertexShader(vsb->GetBufferPointer(), vsb->GetBufferSize(), nullptr, &S.vs);
    if (SUCCEEDED(hr)) hr = S.dev->CreatePixelShader(psb->GetBufferPointer(), psb->GetBufferSize(), nullptr, &S.ps);
    D3D11_SAMPLER_DESC sd{}; sd.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
    sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP; sd.MaxLOD = D3D11_FLOAT32_MAX; sd.ComparisonFunc = D3D11_COMPARISON_NEVER;
    if (SUCCEEDED(hr)) hr = S.dev->CreateSamplerState(&sd, &S.samp);
    D3D11_BUFFER_DESC bd{}; bd.ByteWidth = sizeof(CB); bd.Usage = D3D11_USAGE_DEFAULT; bd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    if (SUCCEEDED(hr)) hr = S.dev->CreateBuffer(&bd, nullptr, &S.cb);
    D3D11_RASTERIZER_DESC rd{}; rd.FillMode = D3D11_FILL_SOLID; rd.CullMode = D3D11_CULL_NONE; rd.DepthClipEnable = TRUE;
    if (SUCCEEDED(hr)) hr = S.dev->CreateRasterizerState(&rd, &S.rs);
    ComPtr<ID3D11Device1> dev1;
    if (SUCCEEDED(hr)) hr = S.dev.As(&dev1);
    if (SUCCEEDED(hr)) {
        D3D_FEATURE_LEVEL fl = S.dev->GetFeatureLevel(), got;
        hr = dev1->CreateDeviceContextState(0, &fl, 1, D3D11_SDK_VERSION, __uuidof(ID3D11Device), &got, &S.ctxState);
    }
    if (FAILED(hr) || !S.ctx1) { logf("presenter: pipeline / context state creation failed 0x%08lX", hr); S.ps.Reset(); S.ctxState.Reset(); return false; }
    S.pipelineFailed = false;
    return true;
}

// The single warp may be the only consumer. Never depend on the presenter thread, S.dev or its shader compiler.
bool ensureLightPipeline(ID3D11Device* dev, ID3D11DeviceContext* ctx) {
    if (L.dev) return L.state != nullptr;
    L.dev = dev;                         // a setup failure falls back to the ordinary warp until release
    static ComPtr<ID3DBlob> vs, div, mul;
    if (!mul) {
        static HMODULE mod = LoadLibraryW(L"d3dcompiler_47.dll");
        auto compile = mod ? (D3DCompileFn)GetProcAddress(mod, "D3DCompile") : nullptr;
        if (!compile) return false;
        const struct { const char* name; const char* def; } defs[] = {{"FW_GAIN", "1"}, {}};
        auto build = [&](const char* entry, const char* profile, ComPtr<ID3DBlob>& blob) {
            ComPtr<ID3DBlob> err;
            HRESULT hr = compile(kHlsl, sizeof(kHlsl) - 1, "fwlight", defs, nullptr, entry, profile, 0, 0, blob.ReleaseAndGetAddressOf(), &err);
            if (FAILED(hr)) logf("light: %s compile failed 0x%08lX %s", entry, hr, err ? (const char*)err->GetBufferPointer() : "");
            return SUCCEEDED(hr);
        };
        if (!build("vs", "vs_5_0", vs) || !build("psDivide", "ps_5_0", div) || !build("psMultiply", "ps_5_0", mul)) return false;
    }
    D3D11_BLEND_DESC bd{};
    auto& rt = bd.RenderTarget[0];
    rt.BlendEnable = TRUE; rt.SrcBlend = D3D11_BLEND_DEST_COLOR; rt.DestBlend = D3D11_BLEND_ZERO; rt.BlendOp = D3D11_BLEND_OP_ADD;
    rt.SrcBlendAlpha = D3D11_BLEND_ZERO; rt.DestBlendAlpha = D3D11_BLEND_ONE; rt.BlendOpAlpha = D3D11_BLEND_OP_ADD;
    rt.RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_RED | D3D11_COLOR_WRITE_ENABLE_GREEN | D3D11_COLOR_WRITE_ENABLE_BLUE;
    D3D11_SAMPLER_DESC sd{}; sd.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
    sd.AddressU = sd.AddressV = sd.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP; sd.ComparisonFunc = D3D11_COMPARISON_NEVER;
    D3D11_BUFFER_DESC cb{}; cb.ByteWidth = 16; cb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    ComPtr<ID3D11Device1> dev1;
    D3D_FEATURE_LEVEL fl = dev->GetFeatureLevel(), got;
    HRESULT hr = L.dev.As(&dev1);
    if (SUCCEEDED(hr)) hr = ctx->QueryInterface(IID_PPV_ARGS(&L.ctx));
    if (SUCCEEDED(hr)) hr = dev->CreateVertexShader(vs->GetBufferPointer(), vs->GetBufferSize(), nullptr, &L.vs);
    if (SUCCEEDED(hr)) hr = dev->CreatePixelShader(div->GetBufferPointer(), div->GetBufferSize(), nullptr, &L.divide);
    if (SUCCEEDED(hr)) hr = dev->CreatePixelShader(mul->GetBufferPointer(), mul->GetBufferSize(), nullptr, &L.multiply);
    if (SUCCEEDED(hr)) hr = dev->CreateBlendState(&bd, &L.blend);
    if (SUCCEEDED(hr)) hr = dev->CreateSamplerState(&sd, &L.sampler);
    if (SUCCEEDED(hr)) hr = dev->CreateBuffer(&cb, nullptr, &L.cb);
    if (SUCCEEDED(hr)) hr = dev1->CreateDeviceContextState(0, &fl, 1, D3D11_SDK_VERSION, __uuidof(ID3D11Device), &got, &L.state);
    if (FAILED(hr)) logf("light: pipeline creation failed 0x%08lX, using normal warp", hr);
    return SUCCEEDED(hr);
}

bool lightTarget(ComPtr<ID3D11Texture2D>& tex, ComPtr<ID3D11RenderTargetView>& rtv, ID3D11Resource* src) {
    if (rtv) return true;   // beginLightWarp invalidates the target on a size change
    return ensureCopy(tex, nullptr, src, D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE, "divided colour", L.dev.Get(),
                      DXGI_FORMAT_R16G16B16A16_FLOAT) && SUCCEEDED(L.dev->CreateRenderTargetView(tex.Get(), nullptr, &rtv));
}
void lightDraw(ID3D11RenderTargetView* target, ID3D11ShaderResourceView* color) {
    auto* c = L.ctx.Get();
    c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    c->VSSetShader(L.vs.Get(), nullptr, 0);
    c->PSSetShader(color ? L.divide.Get() : L.multiply.Get(), nullptr, 0);
    c->PSSetSamplers(0, 1, L.sampler.GetAddressOf());
    c->PSSetConstantBuffers(1, 1, L.cb.GetAddressOf());
    c->PSSetShaderResources(0, 1, &color);
    c->PSSetShaderResources(7, 1, incoming.srv.GetAddressOf());
    c->RSSetViewports(1, &L.vp);
    c->OMSetRenderTargets(1, &target, nullptr);
    if (!color) c->OMSetBlendState(L.blend.Get(), nullptr, ~0u);
    c->Draw(3, 0);
}
void restoreLightState() {
    if (!L.previous) return;
    L.ctx->ClearState();
    L.ctx->SwapDeviceContextState(L.previous.Get(), nullptr);
    L.previous.Reset(); L.outputRtv.Reset();
}

void bindPipeline(ID3D11RenderTargetView* rtv, const D3D11_VIEWPORT& vp, const CB& cb, ID3D11PixelShader* ps = nullptr) {
    ID3D11DeviceContext* c = S.ctx.Get();
    c->UpdateSubresource(S.cb.Get(), 0, nullptr, &cb, 0, 0);
    c->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    c->VSSetShader(S.vs.Get(), nullptr, 0);
    c->PSSetShader(ps ? ps : S.ps.Get(), nullptr, 0);
    bool ov = cb.ovOn != 0;
    ID3D11ShaderResourceView* srv[8] = {S.warpSrv.Get(), S.finSrv.Get(), S.refSrv.Get(), S.colorSrv.Get(), S.preSrv.Get(),
                                        ov ? S.ovKSrv.Get() : nullptr, ov ? S.ovWSrv.Get() : nullptr, S.gainValid ? S.gain.srv.Get() : nullptr};
    c->PSSetShaderResources(0, 8, srv);
    if (S.gainValid) c->PSSetConstantBuffers(1, 1, L.cb.GetAddressOf());
    c->PSSetSamplers(0, 1, S.samp.GetAddressOf());
    c->PSSetConstantBuffers(0, 1, S.cb.GetAddressOf());
    c->RSSetState(S.rs.Get());
    c->RSSetViewports(1, &vp);
    c->OMSetRenderTargets(1, &rtv, nullptr);
}

// ---------------------------------------------------------------- calibration: how does the final blit map the image?
// Six candidates (3 colour steps x flip) are compared with the game's real back buffer on a 64x36 grid.
const int kCalW = 64, kCalH = 36, kCalN = 6;
void calibDraw(const CB& base) {
    if (!S.calTex) {
        D3D11_TEXTURE2D_DESC td{}; td.Width = kCalW * kCalN; td.Height = kCalH; td.MipLevels = 1; td.ArraySize = 1; td.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        td.SampleDesc.Count = 1; td.BindFlags = D3D11_BIND_RENDER_TARGET;
        if (FAILED(S.dev->CreateTexture2D(&td, nullptr, &S.calTex)) || FAILED(S.dev->CreateRenderTargetView(S.calTex.Get(), nullptr, &S.calRtv))) return;
        td.BindFlags = 0; td.Usage = D3D11_USAGE_STAGING; td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(S.dev->CreateTexture2D(&td, nullptr, &S.calStage))) return;
    }
    for (int i = 0; i < kCalN; i++) {
        CB cb = base; cb.mode = 2; cb.xform = i % 3; cb.flipV = i / 3;
        D3D11_VIEWPORT vp{float(i * kCalW), 0, float(kCalW), float(kCalH), 0, 1};
        bindPipeline(S.calRtv.Get(), vp, cb);
        S.ctx->Draw(3, 0);
    }
    S.ctx->OMSetRenderTargets(0, nullptr, nullptr);
    ID3D11ShaderResourceView* none[8] = {};   // the re-warp output is written next (UAV): nothing of ours stays bound for reading
    S.ctx->PSSetShaderResources(0, 8, none);
    S.ctx->CopyResource(S.calStage.Get(), S.calTex.Get());
    S.ctx->Flush();
    S.calib = 1;
}
// Reading the tiles. A grid cell only takes part when it can tell the candidates apart:
//  - the game's final frame is lit there (brightness >= kLitMin): a black or near-black final frame "matches" the
//    sRGB->linear step of anything dark, which is how a black fade-in locked the wrong step (11 Dec);
//  - the best candidate matches (difference < kMatch) and the runner-up is at least kMargin further away.
// Such a cell votes for its best candidate. A full calibration is accepted only with at least kMinVotes votes, a winner
// with >= 70 % of them and >= 3x the runner-up's, and a winner that matches at least half of ALL lit cells (a faded
// final frame, 0.3 x the real blit, matches sRGB->linear in a band of mid-dark cells only, never in most of them).
// Rejected while nothing was ever accepted: plain, with the flip from a separate flip-only test (rank correlation of the
// brightness pattern, every non-black cell, >= kMinVotes cells, best >= 0.6 and >= 0.2 above the other), which also
// answers on a dark scene or during a fade; without a clear answer the flip stays as it was.
const float kLitMin = 0.06f, kMatch = 0.02f, kMargin = 0.04f;
const int kMinVotes = 24;
const double kRetrySec = 1.0, kWatchEverySec = 0.25, kWatchHoldSec = 1.0, kWatchCooldownSec = 10.0, kWatchShortCooldownSec = 1.5;
const char* kCandName[kCalN] = {"plain", "lin->sRGB", "sRGB->lin", "flipped plain", "flipped lin->sRGB", "flipped sRGB->lin"};
bool calibLogAllowed() {   // while never accepted: the first 5 rejected measurements in a row, then every 30th (about one line per 30 s)
    return S.calibRejectStreak <= 5 || S.calibRejectStreak % 30 == 0;
}
void calibRead() {   // never waits for the GPU
    D3D11_MAPPED_SUBRESOURCE m{};
    if (!S.calStage) { S.calib = 0; return; }
    HRESULT hr = S.ctx->Map(S.calStage.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &m);
    if (hr == DXGI_ERROR_WAS_STILL_DRAWING) return;
    int64_t now = qpc();
    if (FAILED(hr)) { S.calib = 2; S.calibDoneQpc = now; logf("presenter: calibration read-back failed 0x%08lX, keeping xform %d flip %d", hr, S.xform, S.flipV); return; }
    int tx = (int)g_t[kXform].load(), tf = (int)g_t[kFlipV].load();
    int hudRef = (int)g_t[kHudRef].load();
    const int N = kCalW * kCalH;
    int nLit = 0, nDisc = 0, votes[kCalN] = {}, cover[kCalN] = {}, hudLit = 0;
    float hudLim = g_t[kTolerance].load() * 1.5f;   // hud = smoothstep(tol, 2 tol, d) > 0.5
    // the pair the composite really uses (forced keys 3 / 4 included): that is the one the watchdog must judge
    int cur = (tx >= 0 ? tx : S.xform) + 3 * (tf >= 0 ? tf : S.flipV);
    int fbX = S.trustX >= 0 ? S.trustX : (tx >= 0 ? tx : 0);   // the flip-only test runs on this colour step
    // Flip-only test (used only while nothing was ever accepted): does the final frame's brightness PATTERN follow
    // X(reference) unflipped or flipped? Rank correlation, so it does not care about a fade's gain, a dark scene or the
    // exact colour step; a black frame (no cells) or an unrelated picture (a menu) gives no answer.
    static uint8_t fB[kCalW * kCalH], fA0[kCalW * kCalH], fA1[kCalW * kCalH];
    int nF = 0;
    for (int y = 0; y < kCalH; y++) {
        const uint8_t* row = (const uint8_t*)m.pData + (size_t)y * m.RowPitch;
        for (int x = 0; x < kCalW; x++) {
            float e[kCalN], hd = 0;
            for (int i = 0; i < kCalN; i++) {
                const uint8_t* p = row + ((size_t)i * kCalW + x) * 4;
                float d1 = p[0] / 1020.0f, d2 = p[1] / 1020.0f;
                e[i] = d1 < d2 ? d1 : d2;
                if (i == cur) hd = hudRef == 0 ? d1 : (hudRef == 1 ? d2 : e[i]);
            }
            uint8_t bq = row[((size_t)0 * kCalW + x) * 4 + 2];
            float lit = (bq / 255.0f) * (bq / 255.0f);
            if (lit >= 0.008f) {   // about 2/255: anything not black
                fB[nF] = bq; fA0[nF] = row[((size_t)fbX * kCalW + x) * 4 + 3]; fA1[nF] = row[((size_t)(fbX + 3) * kCalW + x) * 4 + 3]; nF++;
            }
            if (lit < kLitMin) continue;
            nLit++;
            hudLit += hd > hudLim;
            int b = -1, s = -1;
            for (int i = 0; i < kCalN; i++) {
                if ((tx >= 0 && i % 3 != tx) || (tf >= 0 && i / 3 != tf)) continue;
                if (e[i] < kMatch) cover[i]++;
                if (b < 0 || e[i] < e[b]) { s = b; b = i; } else if (s < 0 || e[i] < e[s]) s = i;
            }
            if (b >= 0 && e[b] < kMatch && (s < 0 || e[s] - e[b] >= kMargin)) { votes[b]++; nDisc++; }
        }
    }
    S.ctx->Unmap(S.calStage.Get(), 0);
    S.calib = 2;
    if (S.calibKind == 1) {   // watchdog sample: share of the lit picture the HUD composite would take from the game's frame
        // share of the LIT picture; with under a quarter of the picture lit (night, a fade) the lit cells are mostly the HUD
        // itself: no evidence either way
        S.watchShare = nLit * 4 >= N ? hudLit / float(nLit) : 0.0f;
        bool high = S.watchShare > 0.5f;
        if (!high || (S.watchLastSample && now - S.watchLastSample > g_freq / 2)) S.watchHighSince = 0;   // a gap: start over
        if (high && !S.watchHighSince) S.watchHighSince = now;
        S.watchLastSample = now;
        if (S.watchHighSince && now - S.watchHighSince >= (int64_t)(kWatchHoldSec * g_freq)) {
            S.watchHighSince = 0; S.watchCooldownUntil = now + (int64_t)(kWatchCooldownSec * g_freq); S.watchTrips++;
            if (S.watchTrips <= 10 || S.watchTrips % 10 == 0)
                logf("presenter: watchdog: %.0f %% of the picture counted as HUD for 1 s while turning with xform %d flipV %d: measuring the final blit again (trip %u)", S.watchShare * 100.0f, S.xform, S.flipV, S.watchTrips);
            S.calib = 0; S.calibKind = 0; S.calibReason = "watchdog"; S.calibFromWatch = true;
        }
        return;
    }
    bool fromWatch = S.calibFromWatch; S.calibFromWatch = false;
    // rank correlation (ties share their mean rank) of the final frame's brightness with the unflipped / flipped candidate
    auto rankCorr = [&](const uint8_t* a, const uint8_t* b, int n) -> float {
        if (n < 2) return 0.0f;
        double ra[256], rb[256]; int ha[256] = {}, hb[256] = {};
        for (int i = 0; i < n; i++) { ha[a[i]]++; hb[b[i]]++; }
        int ca = 0, cb2 = 0;
        for (int v = 0; v < 256; v++) { ra[v] = ca + (ha[v] - 1) * 0.5; ca += ha[v]; rb[v] = cb2 + (hb[v] - 1) * 0.5; cb2 += hb[v]; }
        double ma = (n - 1) * 0.5, sab = 0, saa = 0, sbb = 0;
        for (int i = 0; i < n; i++) { double x = ra[a[i]] - ma, y = rb[b[i]] - ma; sab += x * y; saa += x * x; sbb += y * y; }
        return (saa > 0 && sbb > 0) ? float(sab / sqrt(saa * sbb)) : 0.0f;
    };
    S.flipCells = nF;
    S.flipCorr[0] = rankCorr(fB, fA0, nF); S.flipCorr[1] = rankCorr(fB, fA1, nF);
    int flipAnswer = -1;   // -1 = no clear answer
    {   float c0 = S.flipCorr[0], c1 = S.flipCorr[1], hi = c0 > c1 ? c0 : c1, lo = c0 > c1 ? c1 : c0;
        if (nF >= kMinVotes && hi >= 0.6f && hi - lo >= 0.2f) flipAnswer = c1 > c0 ? 1 : 0; }
    S.calibDoneQpc = now; S.calibRuns++;
    int w = -1, r = -1;
    for (int i = 0; i < kCalN; i++) {
        if (w < 0 || votes[i] > votes[w]) { r = w; w = i; } else if (r < 0 || votes[i] > votes[r]) r = i;
    }
    int vr = r >= 0 ? votes[r] : 0;
    bool forced = tx >= 0 && tf >= 0;
    const char* why = nullptr;
    if (forced) why = nullptr;
    else if (nDisc < kMinVotes) why = "too few cells that tell the candidates apart (dark or uniform picture)";
    else if (votes[w] * 10 < nDisc * 7 || votes[w] < 3 * vr) why = "no clear winner";
    else if (cover[w] * 2 < nLit) why = "the winner matches less than half of the lit picture (fade, or something changes the picture after the hook)";
    bool accept = why == nullptr;
    int fx = forced ? tx : w % 3, ff = forced ? tf : w / 3;
    char counts[320];
    snprintf(counts, sizeof counts, "lit cells %d of %d, telling cells %d, votes plain %d lin->sRGB %d sRGB->lin %d | flipped %d %d %d, match share of lit [%.2f %.2f %.2f | %.2f %.2f %.2f], flip test %d cells, pattern match unflipped %.2f flipped %.2f",
             nLit, N, nDisc, votes[0], votes[1], votes[2], votes[3], votes[4], votes[5],
             nLit ? cover[0] / float(nLit) : 0.f, nLit ? cover[1] / float(nLit) : 0.f, nLit ? cover[2] / float(nLit) : 0.f,
             nLit ? cover[3] / float(nLit) : 0.f, nLit ? cover[4] / float(nLit) : 0.f, nLit ? cover[5] / float(nLit) : 0.f,
             nF, S.flipCorr[0], S.flipCorr[1]);
    if (accept) {
        bool changed = !S.trusted || fx != S.xform || ff != S.flipV;
        S.xform = fx; S.flipV = ff; S.trusted = true; S.trustX = fx; S.trustF = ff; S.calibAccepted++;
        S.calibRejectStreak = 0; S.watchHighSince = 0;
        // the watchdog's own measurement changed the pair: watch again soon (a flash may have produced a wrong winner)
        if (fromWatch && changed) S.watchCooldownUntil = now + (int64_t)(kWatchShortCooldownSec * g_freq);
        if (changed || S.calibAccepted <= 3 || S.calibAccepted % 20 == 0)
            logf("presenter: final-blit calibration #%u (%s): %s -> ACCEPTED %s (xform %d flipV %d)%s", S.calibRuns, S.calibReason, counts,
                 forced ? "forced by tuning 3 / 4" : kCandName[w], fx, ff, changed ? "" : ", unchanged");
    } else {
        S.calibRejectStreak++;
        bool wasTrusted = S.trusted;
        if (!wasTrusted) {
            // Not trusted: last accepted pair; without one, plain with the flip-only test's answer when it is clear.
            if (S.trustX >= 0) { S.xform = S.trustX; S.flipV = S.trustF; }
            else {
                S.xform = tx >= 0 ? tx : 0;
                if (tf >= 0) S.flipV = tf;
                else if (flipAnswer >= 0) S.flipV = flipAnswer;   // no clear answer: the last clear one stays
            }
        }
        if (calibLogAllowed())   // the streak also counts watchdog re-measures over a full-screen UI: same limit
            logf("presenter: final-blit calibration #%u (%s): %s -> REJECTED: %s; %s xform %d flipV %d (%s), %s",
                 S.calibRuns, S.calibReason, counts, why, wasTrusted ? "keeping the trusted" : "using", S.xform, S.flipV,
                 wasTrusted ? "trusted" : (S.trustX >= 0 ? "last accepted, not trusted" : "fallback, not trusted"),
                 wasTrusted ? "no retry" : "retrying in about 1 s");
    }
    S.calibReason = "retry";
}

// ---------------------------------------------------------------- one extra frame (lock + D3D lock held)
void restoreState() {
    if (!S.prevState) return;
    S.ctx->ClearState();   // our state object must not keep the back buffer or anything else alive
    S.ctx1->SwapDeviceContextState(S.prevState, nullptr);
    S.prevState->Release(); S.prevState = nullptr;
}

// 1 = presented, 0 = nothing to do, -1 = failure
// ---------------------------------------------------------------- burst capture (diagnostics)
// Tuning key 24 = N: the next N pictures handed to the screen (the game's own and the extra ones) are kept on the card,
// then written as half-size BMPs to <log folder>\burst-<time>\ with the mouse counts and age each was warped with.
// It works whenever the Present hook is in place, with the presenter on or off (the hook is installed on the request when it
// is not yet: Single warp never installs it otherwise).
// state: 0 idle, 1 collecting, 2 full (the presenter thread writes it out, or the hook takes it: see burstHook),
// 3 the hook is reading it back (burstDrainStep) and a thread of its own writes the files.
std::atomic<int> g_burstWant{0}, g_burstState{0};
struct BurstItem { ComPtr<ID3D11Texture2D> tex; int kind; int32_t dx, dy; float yaw, pitch, age, moveMs; double tMs; uint32_t gameFrame;
                   State::SwRec sw; float move[3]; bool moveKnown; };   // single warp of the frame; translation applied in this picture
// The single warp of the latest render event 1 (lock held), for the game's rows of a burst. seq = g_renderEvents at that
// event; a Present uses it only once and only when no other render event 1 came in between (a frame without event 1: none).
State::SwRec g_swLast; uint32_t g_swSeq = 0, g_swUsedSeq = 0;
std::vector<BurstItem> g_burst; int g_burstMax = 0; int64_t g_burstT0 = 0;   // under fw::mutex()
std::atomic<int64_t> g_burstFullQ{0};                // when it became full (state 2)
std::atomic<const char*> g_burstWhy{nullptr};        // why the last grab failed (for the 3 s line)
std::atomic<uint32_t> g_burstSeq{0};                 // request number: only the newest request's watch speaks
std::atomic<uint32_t> g_bhGame{0}, g_bhOther{0}, g_bhUnknown{0};   // since the request: game's / another layer's / not yet known chains through the hook
bool burstBusy() { return g_burstWant.load(std::memory_order_relaxed) > 0 || g_burstState.load(std::memory_order_relaxed) != 0; }

// Lock held, on a thread that may use the context.
void burstGrab(ID3D11Device* dev, ID3D11DeviceContext* c, ID3D11Texture2D* bb, int kind, const LiResult* res, float moveMs, uint32_t gameFrame,
               const State::SwRec* sw = nullptr, const float* move = nullptr) {
    int st = g_burstState.load();
    if (st == 0) {
        int want = g_burstWant.exchange(0);
        if (want <= 0) return;
        g_burst.clear(); g_burstMax = want > 64 ? 64 : want; g_burstT0 = qpc(); g_burstState = 1;
    } else if (st != 1) return;
    if (!dev || !c || !bb) return;
    D3D11_TEXTURE2D_DESC d{}; bb->GetDesc(&d);
    d.BindFlags = D3D11_BIND_SHADER_RESOURCE; d.Usage = D3D11_USAGE_DEFAULT; d.CPUAccessFlags = 0; d.MiscFlags = 0;
    BurstItem it{}; 
    if (FAILED(dev->CreateTexture2D(&d, nullptr, &it.tex))) {
        g_burstWhy = "a copy of the picture could not be made on the graphics card (out of video memory?)";
        g_burstFullQ = qpc(); g_burstState = g_burst.empty() ? 0 : 2; return;
    }
    c->CopyResource(it.tex.Get(), bb);
    it.kind = kind; it.gameFrame = gameFrame; it.moveMs = moveMs; it.tMs = (qpc() - g_burstT0) * 1000.0 / (double)g_freq;
    if (res) { it.dx = res->dx; it.dy = res->dy; it.yaw = res->yawDeg; it.pitch = res->pitchDeg; it.age = res->ageMs; }
    if (sw) it.sw = *sw;
    if (move) { memcpy(it.move, move, 12); it.moveKnown = true; }
    g_burst.push_back(it);
    if ((int)g_burst.size() >= g_burstMax) { g_burstFullQ = qpc(); g_burstState = 2; }
}

bool burstFormatOk(DXGI_FORMAT f) { int fmt = (int)f; return fmt == 27 || fmt == 28 || fmt == 29 || fmt == 87 || fmt == 88 || fmt == 90 || fmt == 91 || fmt == 23 || fmt == 24; }

// Half-size 24-bit BMP rows (bottom-up) of a mapped picture. False for formats it does not know (HDR float and others).
bool burstToBmp(const D3D11_MAPPED_SUBRESOURCE& m, const D3D11_TEXTURE2D_DESC& d, std::vector<uint8_t>& out, uint32_t& w, uint32_t& h) {
    int fmt = (int)d.Format; bool rgba = fmt == 27 || fmt == 28 || fmt == 29, bgra = fmt == 87 || fmt == 88 || fmt == 90 || fmt == 91, r10 = fmt == 23 || fmt == 24;
    if (!(rgba || bgra || r10)) return false;
    w = d.Width / 2; h = d.Height / 2; uint32_t row = (w * 3 + 3) & ~3u;
    out.assign((size_t)row * h, 0);
    for (uint32_t y = 0; y < h; y++) {
        const uint8_t* src = (const uint8_t*)m.pData + (size_t)(y * 2) * m.RowPitch;
        uint8_t* dst = out.data() + (size_t)(h - 1 - y) * row;      // BMP rows run bottom-up
        for (uint32_t x = 0; x < w; x++) {
            const uint8_t* px = src + (size_t)x * 8;
            if (r10) { uint32_t v; memcpy(&v, px, 4); dst[x * 3 + 2] = uint8_t((v & 1023) >> 2); dst[x * 3 + 1] = uint8_t(((v >> 10) & 1023) >> 2); dst[x * 3] = uint8_t(((v >> 20) & 1023) >> 2); }
            else if (rgba) { dst[x * 3] = px[2]; dst[x * 3 + 1] = px[1]; dst[x * 3 + 2] = px[0]; }
            else { dst[x * 3] = px[0]; dst[x * 3 + 1] = px[1]; dst[x * 3 + 2] = px[2]; }
        }
    }
    return true;
}

bool burstWriteBmp(const std::wstring& path, const std::vector<uint8_t>& out, uint32_t w, uint32_t h) {
    FILE* f = _wfopen(path.c_str(), L"wb");
    if (!f) return false;
    #pragma pack(push, 1)
    struct { uint16_t bm; uint32_t size; uint32_t rsv; uint32_t off; uint32_t hsz; int32_t w, h; uint16_t planes, bpp; uint32_t comp, isz; int32_t xp, yp; uint32_t cu, ci; } hd{};
    #pragma pack(pop)
    hd.bm = 0x4D42; hd.off = 54; hd.size = 54 + (uint32_t)out.size(); hd.hsz = 40; hd.w = (int32_t)w; hd.h = (int32_t)h; hd.planes = 1; hd.bpp = 24; hd.isz = (uint32_t)out.size();
    fwrite(&hd, 1, 54, f); fwrite(out.data(), 1, out.size(), f); fclose(f);
    return true;
}

// <log folder>\burst-<hhmmss>, created; -2, -3, ... when a folder of that name is already there (a burst in the same second,
// or an old one from another day), so no burst overwrites another.
std::wstring burstNewDir() {
    std::wstring base = std::wstring(fw::logDir());
    time_t t = time(nullptr); tm lt{}; localtime_s(&lt, &t);
    wchar_t name[64]; swprintf(name, 64, L"\\burst-%02d%02d%02d", lt.tm_hour, lt.tm_min, lt.tm_sec);
    std::wstring dir = base + name;
    for (int k = 2; k < 10; k++) {
        if (CreateDirectoryW(dir.c_str(), nullptr) || GetLastError() != ERROR_ALREADY_EXISTS) break;
        dir = base + name + L"-" + std::to_wstring(k);
    }
    CreateDirectoryW(dir.c_str(), nullptr);
    return dir;
}

// Columns up to "fmt W x H" are as before. Appended: the single warp of the frame (game rows: that frame's own; extra rows:
// the frame they re-warp; "single none" when that frame had no render event 1), then the camera translation applied in
// this picture in world metres ("move none" when not known).
std::string burstIndexLine(size_t i, const BurstItem& it, const D3D11_TEXTURE2D_DESC& d) {
    char b[512];
    int o = snprintf(b, sizeof b, "%02u %s t %.2f ms gameFrame %u counts (%d,%d) yaw %.3f pitch %.3f age %.2f ms moveMs %.2f fmt %d %ux%u", (unsigned)i, it.kind ? "extra" : "game ", it.tMs, it.gameFrame, it.dx, it.dy, it.yaw, it.pitch, it.age, it.moveMs, (int)d.Format, d.Width, d.Height);
    if (o < 0 || o >= (int)sizeof b) o = 0;
    int o2 = it.sw.valid ? snprintf(b + o, sizeof b - o, " single yaw %.3f pitch %.3f age %.2f ms moveMs %.2f", it.sw.yaw, it.sw.pitch, it.sw.age, it.sw.moveMs)
                         : snprintf(b + o, sizeof b - o, " single none");
    if (o2 > 0 && o + o2 < (int)sizeof b) o += o2;
    o2 = it.moveKnown ? snprintf(b + o, sizeof b - o, " move (%.4f,%.4f,%.4f) m\n", it.move[0], it.move[1], it.move[2]) : snprintf(b + o, sizeof b - o, " move none\n");
    if (o2 < 0 || o + o2 >= (int)sizeof b) { b[sizeof b - 2] = '\n'; b[sizeof b - 1] = 0; }
    return b;
}

// Lock held and context entered (presenter thread).
void burstWrite(ID3D11Device* dev, ID3D11DeviceContext* c) {
    std::wstring dir = burstNewDir();
    FILE* idx = _wfopen((dir + L"\\index.txt").c_str(), L"w");
    int written = 0;
    for (size_t i = 0; i < g_burst.size(); i++) {
        BurstItem& it = g_burst[i];
        D3D11_TEXTURE2D_DESC d{}; it.tex->GetDesc(&d);
        D3D11_TEXTURE2D_DESC sd = d; sd.BindFlags = 0; sd.Usage = D3D11_USAGE_STAGING; sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> stg;
        if (FAILED(dev->CreateTexture2D(&sd, nullptr, &stg))) { it.tex.Reset(); continue; }
        c->CopyResource(stg.Get(), it.tex.Get());
        it.tex.Reset();   // only staging is needed while converting and writing this picture
        D3D11_MAPPED_SUBRESOURCE m{}; if (FAILED(c->Map(stg.Get(), 0, D3D11_MAP_READ, 0, &m))) continue;
        std::vector<uint8_t> out; uint32_t w = 0, h = 0;
        if (burstToBmp(m, d, out, w, h)) {
            wchar_t fn[96]; swprintf(fn, 96, L"\\%02u_%s.bmp", (unsigned)i, it.kind ? L"extra" : L"game");
            if (burstWriteBmp(dir + fn, out, w, h)) written++;
        }
        c->Unmap(stg.Get(), 0);
        if (idx) fputs(burstIndexLine(i, it, d).c_str(), idx);
    }
    if (idx) fclose(idx);
    logf("presenter: burst of %u pictures written (%d files) to %ls", (unsigned)g_burst.size(), written, dir.c_str());
    g_burst.clear(); g_burstState = 0;
}

// ---- the same, written out from the hook (presenter off, or its thread not writing: see burstHook).
// Lifetime and locking: every D3D call happens in the game's Present on the game's render thread, under fw::mutex() (the
// thread that owns the immediate context; with the presenter off the context is not multithread protected, so no other
// thread may touch it). Per Present at most one staging copy of one saved picture and one non-blocking Map
// (DO_NOT_WAIT) of the copy made on an earlier Present: the game never waits for the GPU or for a file. The mapped picture is
// turned into a half-size BMP in memory, then the card copy is released. When all are read back, a short-lived thread gets
// the BMPs as plain memory (no D3D object, no lock of ours) and writes the files; it ends by itself. The DLL is pinned by
// installHooks, so that thread can outlive everything else.
struct BurstPic { std::vector<uint8_t> bmp; uint32_t w = 0, h = 0; int kind = 0; bool ok = false; };
struct BurstJob { std::vector<BurstPic> pics; std::string index; };
struct BurstDrain { ComPtr<ID3D11Texture2D> stg; int pending = -1; size_t pos = 0; int tries = 0; BurstJob* job = nullptr; } g_drain;   // under fw::mutex()

DWORD WINAPI burstWriterMain(void* p) {
    BurstJob* job = (BurstJob*)p;
    std::wstring dir = burstNewDir();
    int written = 0;
    for (size_t i = 0; i < job->pics.size(); i++) {
        BurstPic& pc = job->pics[i];
        if (!pc.ok) continue;
        wchar_t fn[96]; swprintf(fn, 96, L"\\%02u_%s.bmp", (unsigned)i, pc.kind ? L"extra" : L"game");
        if (burstWriteBmp(dir + fn, pc.bmp, pc.w, pc.h)) written++;
        std::vector<uint8_t>().swap(pc.bmp);
    }
    FILE* idx = _wfopen((dir + L"\\index.txt").c_str(), L"w");   // last: once it is there, the pictures are complete
    if (idx) { fputs(job->index.c_str(), idx); fclose(idx); }
    logf("presenter: burst of %u pictures written (%d files) to %ls (read back in the game's Present, written by a thread of its own)", (unsigned)job->pics.size(), written, dir.c_str());
    delete job;
    return 0;
}

// Lock held, game's render thread (its Present). One step per Present; state 3.
void burstDrainStep() {
    BurstDrain& D = g_drain;
    if (!D.job) { D.job = new BurstJob(); D.pos = 0; D.pending = -1; D.tries = 0; }
    if (D.pending >= 0) {
        BurstItem& it = g_burst[(size_t)D.pending];
        ComPtr<ID3D11Device> dev; it.tex->GetDevice(&dev);
        ComPtr<ID3D11DeviceContext> c; dev->GetImmediateContext(&c);
        D3D11_MAPPED_SUBRESOURCE m{};
        HRESULT hr = c->Map(D.stg.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &m);
        if (hr == DXGI_ERROR_WAS_STILL_DRAWING && ++D.tries < 240) return;   // the card has not got there yet: try at the next Present
        D3D11_TEXTURE2D_DESC d{}; it.tex->GetDesc(&d);
        BurstPic pc; pc.kind = it.kind;
        if (SUCCEEDED(hr)) { pc.ok = burstToBmp(m, d, pc.bmp, pc.w, pc.h); c->Unmap(D.stg.Get(), 0); }
        D.job->index += burstIndexLine((size_t)D.pending, it, d);
        if (FAILED(hr)) { char b[96]; snprintf(b, sizeof b, "   (picture %02d not read back: 0x%08lX)\n", D.pending, hr); D.job->index += b; }
        D.job->pics.push_back(std::move(pc));
        it.tex.Reset(); D.pending = -1; D.tries = 0; D.pos++;
    }
    while (D.pos < g_burst.size()) {   // the next one: a copy now, read back at a later Present
        BurstItem& it = g_burst[D.pos];
        D3D11_TEXTURE2D_DESC d{}; it.tex->GetDesc(&d);
        D3D11_TEXTURE2D_DESC sd = d; sd.BindFlags = 0; sd.Usage = D3D11_USAGE_STAGING; sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ; sd.MiscFlags = 0;
        if (D.stg) { D3D11_TEXTURE2D_DESC od{}; D.stg->GetDesc(&od); if (od.Width != sd.Width || od.Height != sd.Height || od.Format != sd.Format) D.stg.Reset(); }
        ComPtr<ID3D11Device> dev; it.tex->GetDevice(&dev);
        if (!burstFormatOk(d.Format) || (!D.stg && FAILED(dev->CreateTexture2D(&sd, nullptr, &D.stg)))) {
            D.job->index += burstIndexLine(D.pos, it, d);   // a format it cannot save (HDR) or no staging copy: listed, no picture
            D.job->pics.push_back(BurstPic{});
            it.tex.Reset(); D.pos++; continue;
        }
        ComPtr<ID3D11DeviceContext> c; dev->GetImmediateContext(&c);
        c->CopyResource(D.stg.Get(), it.tex.Get());
        D.pending = (int)D.pos;
        return;
    }
    // All read back: the files are written by a thread of their own.
    BurstJob* job = D.job; D.job = nullptr; D.stg.Reset(); g_burst.clear();
    if (job->pics.empty()) { logf("presenter: burst ended with no pictures saved%s%s", g_burstWhy.load() ? ": " : "", g_burstWhy.load() ? g_burstWhy.load() : ""); delete job; }
    else {
        HANDLE th = CreateThread(nullptr, 0, burstWriterMain, job, 0, nullptr);
        if (th) CloseHandle(th);
        else { logf("presenter: burst of %u pictures not written: CreateThread failed %lu", (unsigned)job->pics.size(), GetLastError()); delete job; }
    }
    g_burstState = 0;
}

// Lock held, game's render thread, in the game's Present before the original is called (presenter on or off): saves the
// back buffer while a burst collects, and writes a full burst out when the presenter thread will not (it is not running, or
// the burst has been full for half a second: its thread only writes while extra frames are being shown).
void burstHookBody(IDXGISwapChain* sc, uint32_t gameFrame) {
    int st = g_burstState.load();
    if (st == 1 || (st == 0 && g_burstWant.load() > 0)) {
        ComPtr<ID3D11Texture2D> bb; ComPtr<ID3D11Device> dev; ComPtr<ID3D11DeviceContext> c;
        if (FAILED(sc->GetBuffer(0, IID_PPV_ARGS(&bb))) || FAILED(sc->GetDevice(IID_PPV_ARGS(&dev)))) g_burstWhy = "the game's back buffer could not be read";
        else {
            dev->GetImmediateContext(&c);
            // this frame's single warp, when render event 1 ran since the previous Present
            bool fresh = g_swSeq != 0 && g_swSeq == g_renderEvents.load() && g_swSeq != g_swUsedSeq;
            State::SwRec none{};
            burstGrab(dev.Get(), c.Get(), bb.Get(), 0, nullptr, 0, gameFrame, fresh ? &g_swLast : &none, fresh ? g_swLast.move : nullptr);
            if (fresh) g_swUsedSeq = g_swSeq;
        }
        st = g_burstState.load();
    }
    if (st == 2) {
        int64_t fq = g_burstFullQ.load();
        bool threadWrites = g_running.load() && g_enable.load() && !(fq && qpc() - fq > g_freq / 2);
        if (threadWrites) return;
        g_burstState = 3; st = 3;
    }
    if (st == 3) burstDrainStep();
}

// The burst work runs inside the game's Present: nothing it does may reach the game as an exception (out of memory for a
// picture at 4K, a fault in a driver call). On one, the burst is dropped (its card copies released, state idle, request
// cleared) with one log line, and the game's Present goes on. No local objects here, so __try can be used.
void burstAbandon() {
    g_drain.stg.Reset();
    delete g_drain.job; g_drain.job = nullptr; g_drain.pending = -1; g_drain.pos = 0; g_drain.tries = 0;
    g_burst.clear();
    g_burstWant = 0; g_burstState = 0;
}
DWORD burstHookSeh(IDXGISwapChain* sc, uint32_t gameFrame) {
    __try { burstHookBody(sc, gameFrame); return 0; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return GetExceptionCode(); }
}
DWORD burstAbandonSeh() {
    __try { burstAbandon(); return 0; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return GetExceptionCode(); }
}
// Lock held, game's render thread (see burstHookBody).
void burstHook(IDXGISwapChain* sc, uint32_t gameFrame) {
    DWORD code = burstHookSeh(sc, gameFrame);
    if (!code) return;
    DWORD code2 = burstAbandonSeh();
    if (code2) { g_burstWant = 0; g_burstState = 0; }
    logf("presenter: exception 0x%08lX while saving burst pictures%s; this burst is dropped, the game goes on%s", code,
         code == 0xE06D7363 ? " (out of memory?)" : "", code2 ? " (cleaning up faulted too)" : "");
}

// 3 s after a request: if nothing was saved, one line saying why (and the request is dropped); a burst still collecting is
// cut there and written with what it has. Atomics and the log only: no D3D, no lock of ours.
DWORD WINAPI burstWatchMain(void* p) {
    uint32_t seq = (uint32_t)(uintptr_t)p;
    Sleep(3000);
    if (g_burstSeq.load() != seq) return 0;           // a newer request has its own watch
    int w = g_burstWant.load();
    if (w > 0) {
        int st = g_burstState.load();
        uint32_t game = g_bhGame.load(), other = g_bhOther.load(), unknown = g_bhUnknown.load();
        const char* why = g_burstWhy.load();
        char b[400];
        if (st >= 2) snprintf(b, sizeof b, "the previous burst is still being saved");
        else if (why) snprintf(b, sizeof b, "%s", why);
        else if (!game && other) snprintf(b, sizeof b, "the game's pictures did not come through its own swap chain: another layer presents them (NVIDIA Smooth Motion or an overlay, %u presents), and those cannot be copied", other);
        else if (!game && unknown) snprintf(b, sizeof b, "the game's swap chain is not known yet (no Frame Warp frame rendered so far, %u presents seen)", unknown);
        else if (!game) snprintf(b, sizeof b, "no picture went to the screen through the hook (game paused, minimised or loading?)");
        else snprintf(b, sizeof b, "%u game pictures went through the hook but none was copied", game);
        if (g_burstWant.compare_exchange_strong(w, 0)) logf("presenter: burst asked 3 s ago, nothing saved: %s", b);
        return 0;
    }
    int one = 1;
    if (g_burstState.compare_exchange_strong(one, 2)) { g_burstFullQ = qpc(); logf("presenter: burst still collecting 3 s after it was asked; saving the pictures it has"); }
    return 0;
}

// GPU timestamp pair of the open group (lock held; no group open: nothing). Shared by fw::gpuStageBegin / End.
void gsBegin(int stage) {
    if (g_gsCur < 0 || !g_gsCtx) return;
    GSlot& s = g_gs[g_gsCur];
    if (s.n >= kGsPairs) return;
    g_gsCtx->End(s.ts[2 * s.n].Get()); s.st[s.n] = (int8_t)stage; s.ended[s.n] = false; s.n++;
}
void gsEnd(int stage) {
    if (g_gsCur < 0 || !g_gsCtx) return;
    GSlot& s = g_gs[g_gsCur];
    for (int i = s.n - 1; i >= 0; i--) if (s.st[i] == stage && !s.ended[i]) { g_gsCtx->End(s.ts[2 * i + 1].Get()); s.ended[i] = true; return; }
}

// One extra frame, in two parts. extraPrep: everything that needs no context call (checks, the late view, the camera
// translation, the idle decision). extraDraw: the rest, inside Enter / Leave. Tuning 43 bit 1 clear (default): both run
// inside Enter, one after the other, with the calibration read-back where it always was (after the checks, before the
// late view). Bit 1 set: extraPrep runs before Enter without the read-back (a context Map), which then opens extraDraw.
// tWarp / tCam: tuning 45 only (0 while it is off): QPC at the LiBuildTargetViewExtra call and the mouse time in its aim.
struct ExtraPrep { IDXGISwapChain* sc; LiResult res; float moveMs; float move[3]; int debug; int64_t tWarp, tCam, since; };

// 1 = go on with extraDraw, 0 = nothing to show.
int extraPrep(double periodSec, ExtraPrep& p, bool calibReadHere) {
    if (!g_enable || !g_windowOpen || !S.snapValid || !S.finValid || !S.mtOn || !S.dev || S.dev.Get() != fw::device()) return 0;
    if (!fw::featureReady(S.w, S.h)) return 0;
    IDXGISwapChain* sc = g_sc.load();
    if (!sc) return 0;
    if (S.fullscreen && g_t[kAllowExclusiveFs].load() == 0) return 0;
    if (S.ovState < 0) return 0;   // the frame has screen effects drawn after the warp, but their overlay could not be copied: never show it bare
    if (S.gainValid && !variantPs(4)) return 0;   // hold the lit game frame until the presenter thread has compiled it
    if (calibReadHere && S.calib == 1) calibRead();

    LiParams lp = S.late;
    if (lp.maxAgeMs > 0) {
        float lim = g_t[kAgeFrames].load() * float(periodSec * 1000.0), cap = g_t[kAgeCapMs].load();
        if (lim > cap) lim = cap;
        if (lim > lp.maxAgeMs) lp.maxAgeMs = lim;
    }
    if (lp.maxDeltaDeg > 0) {
        float lim = lp.maxDeltaDeg * g_t[kDeltaScale].load(), cap = g_t[kDeltaCapDeg].load();
        if (lim > cap) lim = cap;
        if (lim > lp.maxDeltaDeg) lp.maxDeltaDeg = lim;
    }
    // Always from the snapshot's rendered view: the counts are absolute for that frame in both LiParams modes.
    LiResult res{};
    int64_t tWarp = latencyEnabled() ? qpc() : 0;    // tuning 45: time of the late view (0 = not measuring)
    int applied = LiBuildTargetViewExtra(&lp, S.baseView, S.mats[0], &res);   // own last-result slot: LiGetLast stays the game frame's
    if (applied < 0) return 0;                       // too old, no source: keep showing the game's frame
    int64_t tCam = 0;
    if (tWarp) {   // tuning 45: newest mouse time in this aim = max(tWarp - D, sinceQpc)
        tCam = tWarp - (int64_t)(LiGetInputDelayMs() * 0.001 * (double)g_freq);
        if (tCam < lp.sinceQpc) tCam = lp.sinceQpc;
    }
    // Camera translation since the frame's input mark, after the rotation (same rule as the single warp).
    float moveMs = 0, move[3] = {0, 0, 0};
    if (S.moveEnable == 1 && S.moveMaxMs > 0 && res.ageMs > 0) {
        float ms = res.ageMs;
        float dly = g_t[kMoveDelayMs].load();               // tuning 42: the translation uses a younger age (0: exactly as before)
        if (dly > 0) { ms -= dly; if (!(ms > 0)) ms = 0; }
        if (ms > S.moveMaxMs) ms = S.moveMaxMs; if (ms > 250.0f) ms = 250.0f;
        if (g_t[kMoveExtra].load() == 0) ms = S.singleMoveMs;   // off: keep the translation the game's frame was shown with, no further extrapolation
        float d[3] = {S.vel[0] * ms * 0.001f, S.vel[1] * ms * 0.001f, S.vel[2] * ms * 0.001f};
        float len2 = d[0] * d[0] + d[1] * d[1] + d[2] * d[2];
        if (std::isfinite(len2) && len2 < 25.0f && S.vel[0] * S.vel[0] + S.vel[1] * S.vel[1] + S.vel[2] * S.vel[2] > 0.02f * 0.02f) {   // 2 cm/s: standing still
            LiTranslateView(S.mats[0], d);
            memcpy(move, d, 12); moveMs = ms;
        }
    } else if (S.moveEnable == 2) {
        // Movement mode 2, "movement without guessing": toward the position the game has already computed for its next
        // frame, never past it. f = time since the game's Present of this snapshot returned / the game time to the next
        // sample, clamped to [0, 1]. Next position not handed over yet: no translation (rotation still shown). Tuning 42 does
        // not apply; tuning 21 = 0: no further movement on extra frames = none here (the single warp has none in mode 2).
        fw::NextMove nm{};
        if (fw::nextMove(S.moveSerial, &nm)) {
            ++g_nmHave; ++g_dbgNmHave;
            // The glide starts when the next position arrived, if that was after the game's Present (the usual case: the
            // game hands it over during its next frame), and still ends at t0 + dtMs. Starting it at t0 regardless would
            // hold still and then jump to the share of the frame already gone.
            double f = 0;
            int64_t t0 = S.presentQpc, tn = qpc();
            if (t0 > 0 && tn > t0 && g_freq > 0) {
                int64_t ta = nm.setQpc > t0 ? nm.setQpc : t0;
                int64_t tEnd = t0 + (int64_t)(nm.dtMs * 0.001 * (double)g_freq);
                f = tEnd > ta ? (double)(tn - ta) / (double)(tEnd - ta) : 1.0;   // arrived after the frame time was over: the whole step
            }
            if (!(f > 0)) f = 0; else if (f > 1) f = 1;
            if (g_t[kMoveExtra].load() == 0) f = 0;
            float ff = (float)f;
            float d[3] = {nm.d[0] * ff, nm.d[1] * ff, nm.d[2] * ff};
            float len2 = d[0] * d[0] + d[1] * d[1] + d[2] * d[2];
            if (std::isfinite(len2) && len2 > 1e-8f && len2 < 25.0f) {   // above 0.1 mm (and the general 5 m cap)
                LiTranslateView(S.mats[0], d);
                memcpy(move, d, 12); moveMs = (float)(f * nm.dtMs);   // grows with f, constant once f = 1: the idle skip below then applies
            }
        } else { ++g_nmMissing; ++g_dbgNmMissing; }
    }
    int debug = (int)g_t[kDebugView].load();
    // Nothing new to show: the mouse has not moved since the last shown image and the camera translation is the same
    // (not moving, or the extrapolation time has reached its cap).
    if (debug == 0 && g_t[kSkipIdle].load() != 0 && res.dx == S.lastDx && res.dy == S.lastDy && moveMs == S.lastMoveMs) { ++g_idleSkips; return 0; }
    p.sc = sc; p.res = res; p.moveMs = moveMs; memcpy(p.move, move, 12); p.debug = debug;
    p.tWarp = tWarp; p.tCam = tCam; p.since = lp.sinceQpc;
    return 1;
}

// After extraPrep returned 1, with Enter held. 1 = presented, 0 = nothing shown, -1 = failure.
int extraDraw(ExtraPrep& p, bool calibReadHere) {
    if (calibReadHere && S.calib == 1) calibRead();
    IDXGISwapChain* sc = p.sc;
    const LiResult& res = p.res;
    float moveMs = p.moveMs; const float* move = p.move;
    int debug = p.debug;
    int lean = leanBits();
    // Calibration schedule (the measurement itself is drawn below, next to this extra frame, which is shown anyway):
    // not trusted -> a full measurement about once a second; trusted and turning -> a watchdog sample every 0.25 s.
    // Diagnosis 27 (stale snapshot copies) makes the reference stale on purpose: no retries and no watchdog then, they
    // could only fail and would add their own cost to what is being measured. Both keys 3 and 4 forced: nothing to watch.
    bool staleDiag = g_t[kDiagNoSnapshot].load() != 0;
    bool bothForced = g_t[kXform].load() >= 0 && g_t[kFlipV].load() >= 0;
    if (S.calib == 2 && !staleDiag) {
        int64_t nowQ = qpc();
        if (!S.trusted && nowQ - S.calibDoneQpc >= (int64_t)(kRetrySec * g_freq)) { S.calib = 0; S.calibKind = 0; }
        else if (S.trusted && !bothForced && (res.dx != 0 || res.dy != 0) && g_t[kCalWatchdog].load() != 0 && nowQ >= S.watchCooldownUntil &&
                 nowQ - S.watchQpc >= (int64_t)(kWatchEverySec * g_freq)) { S.watchQpc = nowQ; S.calib = 0; S.calibKind = 1; }
    }
    memcpy(S.mats[1], S.proj, 64); memcpy(S.mats[2], S.renView, 64); memcpy(S.mats[3], S.proj, 64);

    ID3D11DeviceContext* c = S.ctx.Get();
    S.ctx1->SwapDeviceContextState(S.ctxState.Get(), &S.prevState);

    ComPtr<ID3D11Texture2D> bb;
    D3D11_TEXTURE2D_DESC bd{}, fd{};
    HRESULT hr = sc->GetBuffer(0, IID_PPV_ARGS(&bb));
    if (SUCCEEDED(hr)) { bb->GetDesc(&bd); S.fin->GetDesc(&fd); }
    if (FAILED(hr) || bd.Width != fd.Width || bd.Height != fd.Height || typed(bd.Format) != fd.Format) {
        S.finValid = false; g_windowOpen = false; bb.Reset(); dropRtvCache(); restoreState(); return 0;   // resized under us: wait for the next game frame
    }
    // Tuning 40: GPU timestamps of one extra frame in N (closed before its Present, or by doExtra after an early return).
    bool gx = false;
    if (costEnabled() && g_gsCur < 0) {
        int every = (int)g_t[kCostLog].load(); if (every < 1) every = 1;
        if ((g_costXNo++ % (uint32_t)every) == 0 && gpuEnsureDev(c)) { gpuCollect(); gx = gpuOpen(true); }
        if (gx) gsBegin(fw::gXTotal);
    }
    CB cb{}; cb.tol = g_t[kTolerance].load(); cb.tx = 1.0f / bd.Width; cb.ty = 1.0f / bd.Height;
    int forceX = (int)g_t[kXform].load(), forceF = (int)g_t[kFlipV].load();
    cb.xform = forceX >= 0 ? forceX : S.xform; cb.flipV = forceF >= 0 ? forceF : S.flipV;
    cb.hudRef = (int)g_t[kHudRef].load(); cb.dilate = g_t[kDilate].load() != 0;
    cb.debug = debug; cb.clampOut = isFloatFormat(fd.Format) ? 0 : 1;
    cb.ovOn = (S.ovState == 1 && S.ovKSrv && S.ovWSrv) ? 1 : 0; cb.ovFlip = S.ovFlip;
    int hudMode = g_hudMode.load();
    cb.mode = hudMode == 0 ? 0 : 1;
    if (g_t[kDiagNoHudPass].load() != 0 && debug == 0) cb.mode = 0;   // diagnosis: no HUD composite, the warped HUD-less image only
    bool trusted = S.trusted || (forceX >= 0 && forceF >= 0);
    // Not trusted: the warped image is never shown unmasked (HudMode 0, key 28). On a wrong fallback transform it would
    // be upside down or in the wrong colours on every extra frame; the difference composite shows the game's own frame
    // instead. Debug views stay as asked.
    if (!trusted && cb.mode == 0 && debug == 0) {
        cb.mode = 1;
        if (!S.unmaskedHeldLogged) { S.unmaskedHeldLogged = true; logf("presenter: final-blit calibration not trusted yet: extra frames use the HUD difference composite until it is (HudMode 0 / tuning 28 apply once trusted)"); }
    }
    if (S.calib == 0) calibDraw(cb);   // six small tiles + a copy; read back (without waiting) at a later extra frame
    D3D11_TEXTURE2D_DESC pd{}; if (S.pre) S.pre->GetDesc(&pd);
    // The exact method shows the re-warp itself wherever the UI did not draw, so it needs a trusted final-blit calibration.
    // Not trusted: the difference composite with the fallback transform. If that transform is wrong the composite shows
    // the game's own frame (no re-aim, but no wrong colours and an intact HUD); the next accepted measurement (retried
    // about once a second) brings the re-aim back. Showing the re-warp unmasked on a guessed transform would instead
    // put wrong colours and a smeared HUD on screen.
    int method = (cb.mode != 0 && g_t[kHudMethod].load() != 0 && trusted && S.preValid && S.preSrv && pd.Width == fd.Width && pd.Height == fd.Height && pd.Format == fd.Format) ? 1 : 0;
    cb.exact = method; cb.exactBase = g_t[kExactBase].load() != 0;
    if (hudMode != 0 && method != S.lastMethod && S.methodLogs < 16) {   // a frame without event 2 now and then must not flood the log
        S.lastMethod = method; S.methodLogs++;
        logf("presenter: HUD method %d (%s)", method, method ? "exact: pre-UI / post-UI back buffer pair, render event 2" :
             (g_t[kHudMethod].load() == 0 ? "difference vs reference, tuning 20 = 0" : !trusted ? "difference vs reference: the final-blit calibration is not trusted (yet)" : "difference vs reference: no render event 2 for this frame"));
    }

    bool useMask = S.hasMask && g_t[kDiagNoMask].load() == 0;
    // tuning 43 bit 16: the typed mask itself (render event 1 wrote it and nothing writes it before the next one)
    ID3D11Texture2D* maskTex = S.maskIn ? S.maskIn.Get() : S.mask.Get();
    if (gx) gsBegin(fw::gXEval);
    uint32_t r = fw::ngxWarp(c, S.gainValid ? L.temp.Get() : S.color.Get(), S.depth.Get(), useMask ? maskTex : nullptr, S.warpOut.Get(), S.mats, S.depthInverted, 1, nullptr);
    if (gx) gsEnd(fw::gXEval);
    if ((r & 0xFFF00000u) == 0xBAD00000u) {
        if (S.evalFails++ < 3) logf("presenter: EvaluateFeature failed 0x%08X", r);
        bb.Reset(); restoreState(); return -1;
    }
    S.evalFails = 0;
    c->ClearState();   // whatever the runtime left bound (inside our own state object)

    // Render-target view of the back buffer: made per extra frame, or (tuning 43 bit 4) kept while the same buffer of the
    // same swap chain comes back in the same format.
    ComPtr<ID3D11RenderTargetView> rtvLocal;
    ID3D11RenderTargetView* rtv = nullptr;
    D3D11_RENDER_TARGET_VIEW_DESC rvd{}; rvd.Format = fd.Format; rvd.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
    if (lean & 4) {
        if (S.bbRtv && (S.bbRtvTex != bb.Get() || S.bbRtvSc != sc || S.bbRtvFmt != fd.Format)) dropRtvCache();
        hr = S_OK;
        if (!S.bbRtv) {
            hr = S.dev->CreateRenderTargetView(bb.Get(), &rvd, &S.bbRtv);
            if (SUCCEEDED(hr)) { S.bbRtvTex = bb.Get(); S.bbRtvSc = sc; S.bbRtvFmt = fd.Format; g_bbRtvHeld = true; } else dropRtvCache();
        }
        rtv = S.bbRtv.Get();
    } else {
        if (S.bbRtv) dropRtvCache();
        hr = S.dev->CreateRenderTargetView(bb.Get(), &rvd, &rtvLocal);
        rtv = rtvLocal.Get();
    }
    if (FAILED(hr) || !rtv) { if (S.presentFails++ < 3) logf("presenter: back buffer view failed 0x%08lX (fmt %u)", hr, bd.Format); bb.Reset(); restoreState(); return -1; }
    D3D11_VIEWPORT vp{0, 0, float(bd.Width), float(bd.Height), 0, 1};
    // Variant of the composite: 1 = lean (tuning 43 bit 2, only with the exact method), 2 = holes (tuning 41). Not compiled
    // yet: the normal shader (identical output for lean; no black holes for a moment).
    int variant = (((lean & 2) && method == 1) ? 1 : 0) | (g_t[kShowHoles].load() != 0 ? 2 : 0);
    if (gx) gsBegin(fw::gXComp);
    if (S.gainValid) variant |= 4;
    ID3D11PixelShader* ps = variant ? variantPs(variant) : nullptr;
    if (!ps && S.gainValid) ps = S.psVar[4].Get();   // guaranteed by extraPrep
    bindPipeline(rtv, vp, cb, ps);
    c->Draw(3, 0);
    if (gx) gsEnd(fw::gXComp);
    c->OMSetRenderTargets(0, nullptr, nullptr);
    if (g_burstState.load() == 1 || g_burstWant.load() > 0) burstGrab(S.dev.Get(), c, bb.Get(), 1, &res, moveMs, S.snapGameFrame, &S.snapSw, move);
    bool capture = g_t[kCapture].load() != 0;
    if (capture) {
        if (S.capture) { D3D11_TEXTURE2D_DESC cd; S.capture->GetDesc(&cd); if (cd.Width != bd.Width || cd.Height != bd.Height || cd.Format != bd.Format) S.capture.Reset(); }
        if (!S.capture) { D3D11_TEXTURE2D_DESC cd = bd; cd.BindFlags = D3D11_BIND_SHADER_RESOURCE; cd.Usage = D3D11_USAGE_DEFAULT; cd.CPUAccessFlags = 0; cd.MiscFlags = 0; S.dev->CreateTexture2D(&cd, nullptr, &S.capture); }
        if (S.capture) c->CopyResource(S.capture.Get(), bb.Get());
    }
    c->ClearState();
    rtv = nullptr; rtvLocal.Reset(); bb.Reset();
    UINT flags = (S.tearing && !S.fullscreen) ? DXGI_PRESENT_ALLOW_TEARING : 0;
    if (g_t[kDoNotWait].load() != 0) flags |= DXGI_PRESENT_DO_NOT_WAIT;
    if (gx) { gsEnd(fw::gXTotal); gpuClose(); }
    int64_t tPresent = qpc();
    fw::wdSet(1, fw::wXPresent);
    hr = o_present(sc, 0, flags);      // the original, never through the vtable
    fw::wdSet(1, fw::wXDraw);
    int64_t tRet = p.tWarp ? qpc() : 0;   // tuning 45: Present returned
    if (SUCCEEDED(hr) && hr != DXGI_ERROR_WAS_STILL_DRAWING) notePresent(tPresent, 1);
    restoreState();
    if (!S.firstPresentLogged) { S.firstPresentLogged = true; logf("presenter: first extra Present(0, 0x%X) = 0x%08lX%s", flags, hr, hr == DXGI_STATUS_OCCLUDED ? " (DXGI_STATUS_OCCLUDED: the window is not visible)" : ""); }
    if (hr == DXGI_ERROR_WAS_STILL_DRAWING) {
        ++g_skippedBusy; ++g_presentBusy; S.cap = {};
        // The warp and composite are already submitted. After three consecutive refusals, stop this frame's
        // remaining slots and retry with a fresh snapshot every eighth frame until an extra Present succeeds.
        if (g_t[kBackoff].load() > 0 && g_t[kDiagNoSnapshot].load() == 0) {
            if (S.busyRun < 3) ++S.busyRun;
            if (S.busyRun == 3) { S.skipFrames = 7; g_windowOpen = false; }
        }
        return 0;
    }
    S.busyRun = S.skipFrames = 0;
    if (FAILED(hr)) {
        if (S.presentFails++ < 3) logf("presenter: Present failed 0x%08lX", hr);
        if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET) { logf("presenter: device lost, dropping snapshots"); dropSnapshots(); }
        return -1;
    }
    S.presentFails = 0;
    if (tRet) latRecord(tRet, p.tCam, p.since, false);   // tuning 45: an extra picture is on screen (fw::mutex() held)
    S.lastDx = res.dx; S.lastDy = res.dy; S.lastMoveMs = moveMs;
    uint32_t n = ++g_extra;
    g_lastAgeMs = res.ageMs;
    if (capture && S.capture) S.cap = FwPresenterDebugInfo{n, S.snapGameFrame, res.dx, res.dy, res.yawDeg, res.pitchDeg, res.ageMs, cb.mode, method, moveMs, {move[0], move[1], move[2]}, cb.ovOn};
    return 1;
}

int extraBody(double periodSec, ExtraPrep& p) {
    int g = extraPrep(periodSec, p, true);
    return g <= 0 ? g : extraDraw(p, false);
}

void faultCleanup() {
    __try { restoreState(); } __except (EXCEPTION_EXECUTE_HANDLER) {}
}
// prepped: extraPrep already ran (tuning 43 bit 1) and returned 1.
int guardedExtra(double periodSec, ExtraPrep* p, bool prepped) {
    __try { return prepped ? extraDraw(*p, true) : extraBody(periodSec, *p); }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        logf("presenter: exception 0x%08lX in an extra frame; presenter disabled", GetExceptionCode());
        faultCleanup();
        g_enable = 0;
        return -1;
    }
}
// Tuning 43 bit 1: extraPrep before Enter (lock held). Same fault rule as an extra frame.
int guardedPrep(double periodSec, ExtraPrep* p) {
    __try { return extraPrep(periodSec, *p, false); }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        logf("presenter: exception 0x%08lX before an extra frame; presenter disabled", GetExceptionCode());
        g_enable = 0;
        return -1;
    }
}
// A GPU timestamp group left open by an early return or a fault (inside Enter, presenter thread).
void gpuCloseGuarded() {
    __try { gpuClose(); } __except (EXCEPTION_EXECUTE_HANDLER) { g_gsCur = -1; }
}

// doExtra holds the mod's lock (and the D3D lock around the burst write) across these two calls. A fault in either must
// come back as a failure: unwinding to the thread's outer handler would leave both locks held and hang the game's render thread.
bool ensurePipelineGuarded() {
    __try { return ensurePipeline(); }
    __except (EXCEPTION_EXECUTE_HANDLER) { logf("presenter: exception 0x%08lX while setting up its pipeline", GetExceptionCode()); S.pipelineFailed = true; return false; }
}
void burstWriteGuarded(ID3D11Device* dev, ID3D11DeviceContext* ctx) {
    __try { burstWrite(dev, ctx); }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        logf("presenter: exception 0x%08lX while saving pictures (F8); this burst is dropped", GetExceptionCode());
        if (burstAbandonSeh()) { g_burstWant = 0; g_burstState = 0; }
    }
}

// 1 = an extra frame was presented, 0 = nothing shown (skipped, idle, failure).
int doExtra(double periodSec) {
    fw::Lock& mx = fw::mutex();
    int us = int(g_t[kLockTimeoutMs].load() * 1000.0f);
    if (us < 0) us = 0;
    if (!mx.try_lock_for(std::chrono::microseconds(us))) { ++g_skippedBusy; return 0; }
    bool cost = costEnabled();
    int64_t tLock = cost ? qpc() : 0;
    int r = 0;
    if (S.mtOn && S.mt && g_windowOpen && S.snapValid && S.finValid && !ensurePipelineGuarded()) r = -1;
    else if (S.mtOn && S.mt && g_windowOpen && S.snapValid && S.finValid) {
        ExtraPrep p{};
        bool early = (leanBits() & 1) != 0;            // tuning 43 bit 1: decide "nothing to show" before taking the D3D lock
        int go = early ? guardedPrep(periodSec, &p) : 1;
        if (go > 0 || (go == 0 && g_burstState.load() == 2)) {   // idle, but a full burst waits to be written: enter for that alone
            int64_t t0 = qpc();
            fw::wdSet(1, fw::wXEnter);
            S.mt->Enter();           // Unity's render thread cannot touch the context until Leave
            fw::wdSet(1, fw::wXDraw);
            double waited = msSince(t0); int64_t t1 = qpc();
            if (go > 0) {
                float tc = g_t[kTestExtraCostMs].load();   // tests only (0 in the game): the extra frame costs this much more, before its Present
                if (tc > 0) { int64_t until = qpc() + int64_t(tc * 0.001 * g_freq); while (qpc() < until) YieldProcessor(); }
                r = guardedExtra(periodSec, &p, early);
                if (g_gsCur >= 0) gpuCloseGuarded();       // tuning 40 only: a group an early return or a fault left open
            }
            if (g_burstState.load() == 2) burstWriteGuarded(S.dev.Get(), S.ctx.Get());
            S.mt->Leave();
            fw::wdSet(1, fw::wNone);
            if (cost) { int64_t t2 = qpc(); costAdd(fw::cXCtx, t2 - t1); costAdd(fw::cXEnter, t1 - t0); }
            double ms = msSince(t1);
            S.holdSumMs += ms; S.holdN++; if (ms > S.holdMax) S.holdMax = ms;
            S.enterSumMs += waited; if (waited > S.enterMax) S.enterMax = waited;
            if (msSince(S.holdLogQpc) > 10000.0 && S.holdN) {
                logf("presenter: %u game frames, %u extra presents, %u skipped (lock busy or Present would block), %u failures; context held %.3f ms avg / %.3f ms max per try "
                     "(after waiting %.3f ms avg / %.3f ms max for the game's own D3D call to end); game waited for our lock %.3f ms (hook) %.3f ms (render event)",
                     g_gameFrames.load(), g_extra.load(), g_skippedBusy.load(), g_failures.load(), S.holdSumMs / S.holdN, S.holdMax, S.enterSumMs / S.holdN, S.enterMax, g_hookWaitMs.load(), g_eventWaitMs.load());
                S.enterSumMs = 0; S.enterMax = 0;
                g_holdMaxMs = (float)S.holdMax;
                S.holdSumMs = 0; S.holdN = 0; S.holdMax = 0; S.holdLogQpc = qpc();
            }
        } else r = go;   // bit 1: nothing to show (0) or a fault before Enter (-1)
    }
    if (r < 0) {
        uint32_t f = ++g_failures;
        if (S.evalFails > 20 || S.presentFails > 20 || S.pipelineFailed) {
            if (g_enable.exchange(0)) logf("presenter: disabled after repeated failures (%u)", f);
        }
    }
    if (cost) costAdd(fw::cXLock, qpc() - tLock);
    mx.unlock();
    return r == 1 ? 1 : 0;
}

// ---------------------------------------------------------------- thread
// Refresh rate of the monitor the game's window is on. Extra frames above it only show as tear slices.
int queryRefreshHz() {
    HWND w = g_hwnd.load();
    if (!w) return 0;
    HMONITOR m = MonitorFromWindow(w, MONITOR_DEFAULTTONEAREST);
    MONITORINFOEXW mi{}; mi.cbSize = sizeof(mi);
    if (!m || !GetMonitorInfoW(m, &mi)) return 0;
    DEVMODEW dm{}; dm.dmSize = sizeof(dm);
    if (!EnumDisplaySettingsW(mi.szDevice, ENUM_CURRENT_SETTINGS, &dm)) return 0;
    int hz = (int)dm.dmDisplayFrequency;
    return hz >= 30 && hz <= 2000 ? hz : 0;
}

// ---------------------------------------------------------------- another layer's swap chain (presenter thread)
// Takes a handed-over reference (see g_fsSlot), samples GetFrameStatistics and releases it at once. The rate is the change
// of PresentCount (what DXGI reports as presented to the screen for that chain; not verified against the display) per
// second over a baseline of about 2 s on the same chain: single 0.5 s samples swing by 10-20 %. Any error, DISJOINT,
// another chain or a gap starts over and gives "unknown" (-1) until a baseline of 1.5 s exists again.
// A fault inside the other layer's GetFrameStatistics must not unwind through the g_fsMx guard below (an owner whose Release
// then waits on a mutex nobody will free would hang): caught here, reported as an error (rate unknown).
HRESULT frameStatsGuarded(IDXGISwapChain* p, DXGI_FRAME_STATISTICS* st) {
    __try { return p->GetFrameStatistics(st); }
    __except (EXCEPTION_EXECUTE_HANDLER) { return E_UNEXPECTED; }
}
void fsService(int64_t) {
    if (!g_fsSlot.load()) return;
    const int kN = 8;
    static IDXGISwapChain* chain = nullptr; static UINT cnt[kN]; static int64_t at[kN]; static int n = 0;
    static int errLogs = 0;
    HRESULT hr; DXGI_FRAME_STATISTICS st{}; IDXGISwapChain* p; int64_t t;
    {   std::lock_guard<std::recursive_mutex> lk(g_fsMx);
        p = g_fsSlot.load();
        if (!p) return;
        g_fsHeld = p; g_fsSlot = nullptr;            // held first, then the slot cleared: hkRelease sees one of them
        hr = frameStatsGuarded(p, &st);              // our own reference keeps it alive; its owner's Release waits for g_fsMx
        t = qpc();
        o_release((IUnknown*)p);                     // never the last one: a last Release through the hook drains the slot first
        g_fsHeld = nullptr;
    }
    ++g_statsSamples;
    bool ok = SUCCEEDED(hr);
    if (!ok && errLogs < 3) { errLogs++; logf("presenter: frame statistics of the other swap chain: 0x%08lX%s -> rate unknown", hr, hr == DXGI_ERROR_FRAME_STATISTICS_DISJOINT ? " (DXGI_ERROR_FRAME_STATISTICS_DISJOINT)" : ""); }
    bool restart = !ok || p != chain || (n && (t - at[n - 1] > 2 * g_freq || st.PresentCount < cnt[n - 1]));
    if (restart) { n = 0; g_lyStatsHz = -1; }
    chain = p;
    if (!ok) return;
    if (n == kN) { memmove(cnt, cnt + 1, sizeof(UINT) * (kN - 1)); memmove(at, at + 1, sizeof(int64_t) * (kN - 1)); n--; }
    cnt[n] = st.PresentCount; at[n] = t; n++;
    int b = -1;   // the newest sample at least 1.5 s older than this one (up to about 3.5 s with 8 samples every 0.5 s)
    for (int i = n - 2; i >= 0; i--) if (t - at[i] >= g_freq * 3 / 2) { b = i; break; }
    if (b >= 0) { g_lyStatsHz = float((cnt[n - 1] - cnt[b]) / ((t - at[b]) / (double)g_freq)); g_lyStatsQpc = t; }
}
// Presenter thread is ending: no hand-off can be taken any more. A reference still in the slot is given back here; the
// hook takes back one it stores after this (g_fsClosed).
void fsClose() {
    g_fsReq = 0; g_fsClosed = 1;
    std::lock_guard<std::recursive_mutex> lk(g_fsMx);
    IDXGISwapChain* p = g_fsSlot.exchange(nullptr);
    if (p) o_release((IUnknown*)p);                  // its owner still holds it: a last Release would have drained the slot
}

// Every pass of the presenter thread, above its early exits: rates every 0.5 s, the state lines, the 10-second report.
void layerTick(int64_t now) {
    fsService(now);
    static int64_t tickQ = 0, repQ = 0, identChecked = 0;
    static uint32_t pTot = 0, pEv = 0, rTot = 0, rEv = 0, rTid[4] = {}, rOther = 0;
    static int offLogs = 0;
    static int64_t ringQ[5] = {}; static uint32_t ringT[5] = {}, ringE[5] = {}; static int ringN = 0;
    if (tickQ && now - tickQ < g_freq / 2) return;
    uint32_t tot = g_lyTotal.load(), ev = g_renderEvents.load();
    // rates over the last ~2 s (5 ticks 0.5 s apart): a 0.5 s window of a 25 Hz count alone swings by 8 %
    if (tickQ && now - tickQ > 5 * g_freq) ringN = 0;   // the thread was stopped: start over
    if (ringN == 5) { memmove(ringQ, ringQ + 1, sizeof(int64_t) * 4); memmove(ringT, ringT + 1, sizeof(uint32_t) * 4); memmove(ringE, ringE + 1, sizeof(uint32_t) * 4); ringN--; }
    ringQ[ringN] = now; ringT[ringN] = tot; ringE[ringN] = ev; ringN++;
    if (ringN >= 2) { double dt = (now - ringQ[0]) / (double)g_freq; g_lyHookHz = float((tot - ringT[0]) / dt); g_lyGameHz = float((ev - ringE[0]) / dt); }
    tickQ = now; pTot = tot; pEv = ev;
    int64_t lyLast = g_lyLastQpc.load();
    bool recent = lyLast && now - lyLast < g_freq;
    if (!recent) g_lyHookHz = 0;
    int64_t sq = g_lyStatsQpc.load();
    if (g_lyStatsHz.load() >= 0 && (!sq || now - sq > 2 * g_freq)) g_lyStatsHz = -1;
    if (g_t[kLayerFrameStats].load() != 0 && recent && g_scRej.load() && !g_fsSlot.load() && !g_fsClosed.load()) g_fsReq = 1;   // one hand-off at a time; off by default
    bool owns = layerOwnsScreen(now);
    int was = g_lyActive.exchange(owns ? 1 : 0);
    if (owns && !was && offLogs < 8) {
        offLogs++;
        logf("presenter: extra frames are off: another layer (NvPresent64.dll loaded: %s) owns the screen hand-off; single warp per game frame continues", nvPresentLoaded() ? "yes" : "no");
    }
    if (!owns && was && offLogs < 8) logf("presenter: extra frames back on: the game's own swap chain presents through the hook again");
    int64_t iq = g_identQpc.load();
    if (iq && iq != identChecked && now - iq >= 10 * g_freq) {
        identChecked = iq;
        logf("presenter: other swap chain, 10 s after it was first seen: NvPresent64.dll loaded: %s", nvPresentLoaded() ? "yes" : "no");
    }
    if (!repQ || now - repQ >= 10 * g_freq) {
        uint32_t tid[4], tn[4], oth = g_lyTidOther.load();
        for (int i = 0; i < 4; i++) { tid[i] = g_lyTid[i].load(); tn[i] = g_lyTidN[i].load(); }
        double secs = repQ ? (now - repQ) / (double)g_freq : 0;
        if (secs > 0 && tot != rTot) {
            char thr[200] = ""; size_t o = 0;
            for (int i = 0; i < 4; i++) if (tid[i] && tn[i] != rTid[i]) o += snprintf(thr + o, sizeof thr - o, "%sthread %lu: %.1f", o ? ", " : "", (unsigned long)tid[i], (tn[i] - rTid[i]) / secs);
            if (oth != rOther && o < sizeof thr) snprintf(thr + o, sizeof thr - o, "%sother threads: %.1f", o ? ", " : "", (oth - rOther) / secs);
            double hook = (tot - rTot) / secs, game = (ev - rEv) / secs, stats = g_lyStatsHz.load();
            char statsTxt[48]; if (stats >= 0) snprintf(statsTxt, sizeof statsTxt, "%.1f", stats); else snprintf(statsTxt, sizeof statsTxt, "unknown");
            double shown = stats >= 0 ? stats : hook;
            char verdict[160];
            if (!owns) snprintf(verdict, sizeof verdict, "no verdict: the game's own chain presents through the hook too, so this chain is beside the game, not its frame generation");
            else if (game < 1.0) snprintf(verdict, sizeof verdict, "no verdict: no warp render events in this window (game rate unknown)");
            else if (shown >= game * 1.25) snprintf(verdict, sizeof verdict, "a driver layer shows about %.1f pictures per game frame%s", shown / game, stats >= 0 ? "" : " (from the hook count)");
            else snprintf(verdict, sizeof verdict, "no extra pictures seen (the driver layer may be passing frames through)");
            int64_t fq = g_lyFirstQpc.load();
            logf("presenter: other swap chain, last %.1f s: %.1f presents/s through our hook (%s), %s presents/s by frame statistics (PresentCount), game %.1f frames/s (render event), "
                 "last sync interval %u flags 0x%X, first present through the hook %.1f s ago, last %.1f ms ago, %u in all, extra frames %s -> %s",
                 secs, hook, thr, statsTxt, game, g_lyLastSync.load(), g_lyLastFlags.load(), fq ? (now - fq) / (double)g_freq : -1.0,
                 lyLast ? (now - lyLast) * 1000.0 / (double)g_freq : -1.0, tot, owns ? "off (it owns the screen)" : "on (the game's chain presents too)", verdict);
        }
        repQ = now; rTot = tot; rEv = ev; rOther = oth; for (int i = 0; i < 4; i++) rTid[i] = tn[i];
    }
}

// Pacing. The target is a total rate (the game's presents and ours) of hz. A game frame of length P has room for P * hz
// presents, a fraction in general. Each game frame gets a whole number n of presents (its own one included), the
// fractional rest is carried to the next frame (error diffusion), so the average is hz and not game fps x round(P * hz).
// The carry is settled against what really happened: the real length of the frame x hz, minus the game's present and
// the slots we used (busy skips and slots dropped because the thread woke late are not used: they are made up). It is clamped to +-1 so a stall or a long idle phase never turns into a burst.
// Within a frame the n - 1 extra frames are evenly spaced, the game's own present closing the last interval. When the
// window for extra frames shuts well before the game's present (render event 1 .. Present returned, measured), the
// slots are moved closer together so all of them still fit in the open part: an extra frame due while the window is
// shut could not be shown, and one shown right before the game's present would be wasted. The game's present is
// never waited for or delayed. A slot passed by more than half a spacing (thread woke late) is dropped, not caught up.
// If the game is later than predicted, extra frames continue at the even spacing until it presents (as before).
//
// How many fit (11 Dec, second pacing round). The open part is measured per frame (game present -> render event 1) and
// its 20th percentile over the last 32 frames is used, with the cost of one extra frame (75th percentile of the last 32
// shown, not capped) and a 0.3 ms guard: the last extra frame must start by open - cost - guard, the ones before it one
// cost apart. That gives the most extra frames that fit; the count is the smaller of what the target asks and that,
// and the 10-second log says which of the two set it. Before, the margin was the cost (capped at 2 ms) + 2 x the
// deviation of the shut time (up to 8 ms) and no slot could be closer than half a target period: in a raid (shut 4.7 ms,
// deviation 2 ms, NVIDIA warp 3.4 ms at 4K) that left no room in most frames and 150 Hz at 90 game fps planned 1.2
// presents per frame instead of 1.67 although one extra frame fitted. When even spacing does not fit, the slots are
// squeezed toward the start of the frame (uniformly while one cost apart is still possible, else exactly one cost apart
// ending at the latest safe start). Early extra frames are uneven (a short interval after the game's present, a long
// one before the next): that is the price of the count; the target is still never exceeded.
void threadLoop(HANDLE timer) {
    // The counters are process-wide and survive a stop/start: the first log window starts from their current values.
    int64_t refreshQpc = 0; int64_t paceLogQpc = qpc();
    uint32_t pSlots = g_slots, pExtra = g_extra, pIdle = g_idleSkips, pLate = g_lateSlots, pBusy = g_skippedBusy, pGame = g_gameFrames;
    uint32_t pNmHave = g_nmHave, pNmMiss = g_nmMissing, pNmRej = fw::nextMoveRejected();
    g_eventN = 0; g_eventWaitSumUs = 0; g_eventWaitMaxUs = 0;
    g_hookN = 0; g_hookWaitSumQ = 0; g_hookWaitMaxQ = 0; g_hookWorkSumQ = 0; g_hookWorkMaxQ = 0;
    int64_t rateQpc = qpc(); uint32_t rateGame = g_gameFrames, rateExtra = g_extra;
    // plan of the current game frame
    int64_t planTg = 0, planEvenQ = 0, planPQ = 0, planK = 1; int planN = 0; uint32_t planSlots = 0; double carry = 0;
    const int kMaxSlots = 64;
    int64_t planDue[kMaxSlots + 1] = {}, planLate[kMaxSlots + 1] = {};   // per extra frame k = 1 .. planN - 1: due time, drop after
    double wantSum = 0, fitSum = 0; uint32_t limTarget = 0, limFit = 0, limCap = 0, limGame = 0;   // for the log: what set the count
    double openUsedMs = 0, costUsedMs = 0;
    // extra-frame cost samples (seconds, doExtra when it showed a frame), newest last; aged when no sample comes for 0.5 s
    const int kCostRing = 32; double costRing[kCostRing] = {}; int costN = 0, costPos = 0; int64_t costLastQ = 0;
    // tuning 46: when the last real cost sample came (the ageing below moves costLastQ, not this), the last probe, and
    // whether the current frame's single extra frame is a probe; counters for the log
    int64_t costSampleQ = 0, probeQ = 0; bool planProbe = false; uint32_t probeN = 0, probeShown = 0; double probeLastMs = 0;
    auto pct = [](const double* v, int n, double q) { double t[64]; for (int i = 0; i < n; i++) t[i] = v[i]; std::sort(t, t + n); int i = (int)(q * (n - 1) + 0.5); return t[i]; };
    bool planShutCounted = false; uint32_t pShut = g_shutLost;
    // 'lost to the shut window' only counts slots of a frame whose window really opened and was then shut by the next
    // render event; menus, frames without a warp, diagnosis 26 = 2 or a resize are not the shut window.
    auto shutByEvent = [](int64_t tgq) { return g_openQpc.load() == tgq && g_closeQpc.load() > tgq; };
    double planSum = 0; uint32_t planCount = 0;               // for the log: presents per game frame planned
    double closedSum = 0; uint32_t closedN = 0;
    int64_t exSumQ = 0, exMaxQ = 0; uint32_t exShown = 0;     // CPU time of doExtra on this thread
    g_oneStreak = 0;
    while (g_enable.load() && WaitForSingleObject(g_stopEvt, 0) != WAIT_OBJECT_0) {
        int64_t now = qpc();
        {   // composite variants asked for by tuning 43 bit 2 / tuning 41: compiled here, outside every lock (once each)
            bool vl = (leanBits() & 2) != 0, vh = g_t[kShowHoles].load() != 0;
            if (vl) compileVariant(vh ? 3 : 1);
            if (vh) compileVariant(2);
            if (g_wantGainPs.load(std::memory_order_relaxed)) {
                compileVariant(4);
                if (vl) compileVariant(vh ? 7 : 5);
                if (vh) compileVariant(6);
            }
        }
        layerTick(now);   // another layer's swap chain: rates, logs, frame statistics (cheap unless 0.5 s passed)
        double since = (now - rateQpc) / (double)g_freq;
        if (since >= 0.5) {
            uint32_t g = g_gameFrames, e = g_extra;
            g_gameHz = float((g - rateGame) / since); g_presentHz = float((g - rateGame + e - rateExtra) / since);
            rateQpc = now; rateGame = g; rateExtra = e;
        }
        int64_t tg = g_lastGameQpc.load(); double P = g_periodSec.load();
        HANDLE idle[2] = {g_stopEvt, g_wakeEvt};
        if (tg == 0 || P <= 0) { planTg = 0; WaitForMultipleObjects(2, idle, FALSE, 50); continue; }
        if (!refreshQpc || now - refreshQpc > 2 * g_freq) {
            refreshQpc = now;
            int r = queryRefreshHz();
            if (r && r != g_refreshHz.exchange(r)) logf("presenter: monitor refresh %d Hz%s", r, g_targetHz.load() > 0 ? "" : " (automatic target)");
        }
        int hz = g_targetHz.load();
        if (hz <= 0) hz = g_refreshHz.load();          // automatic: the monitor's refresh rate
        if (now - paceLogQpc > 10 * g_freq) {
            uint32_t sl = g_slots, ex = g_extra, id = g_idleSkips, la = g_lateSlots, bu = g_skippedBusy, ga = g_gameFrames;
            double secs = (now - paceLogQpc) / (double)g_freq, fq = (double)g_freq / 1000.0;
            uint32_t hn = g_hookN.exchange(0);
            int64_t hws = g_hookWaitSumQ.exchange(0), hwm = g_hookWaitMaxQ.exchange(0), hks = g_hookWorkSumQ.exchange(0), hkm = g_hookWorkMaxQ.exchange(0);
            uint32_t en = g_eventN.exchange(0); int64_t ews = g_eventWaitSumUs.exchange(0), ewm = g_eventWaitMaxUs.exchange(0);
            if (sl != pSlots || ga != pGame) {
                double shown = (ga - pGame + ex - pExtra) / secs;
                // When the open window, not the target, set the count in most frames: say plainly that the target is out of reach.
                char reach[200] = "";
                if (planCount && hz > 0 && limFit * 2 > planCount)
                    snprintf(reach, sizeof reach, " -> the target is out of reach at this game rate: about %.0f fps fit (game %.0f fps x %.2f presents per frame)",
                             (ga - pGame) / secs * (fitSum / planCount), (ga - pGame) / secs, fitSum / planCount);
                // Movement mode 2 (only when it was used in this window): did the game hand over its next position in time?
                uint32_t nmH = g_nmHave.load() - pNmHave, nmM = g_nmMissing.load() - pNmMiss, nmR = fw::nextMoveRejected() - pNmRej;
                char nmTxt[200] = "";
                if (nmH || nmM || nmR)
                    snprintf(nmTxt, sizeof nmTxt, " | movement mode 2: next position available in %u extra-frame tries, not yet in %u (%.1f %% available); FwSetNextMove refused %u",
                             nmH, nmM, nmH + nmM ? nmH * 100.0 / (nmH + nmM) : 0.0, nmR);
                char prTxt[160] = "";
                if (g_t[kCostProbeS].load() > 0 || probeN)
                    snprintf(prTxt, sizeof prTxt, " | cost probes (tuning 46 = %.1f s): %u planned, %u shown, last %.2f ms", g_t[kCostProbeS].load(), probeN, probeShown, probeLastMs);
                probeN = probeShown = 0;
                logf("presenter pacing: target %d Hz (%s) | last %.1f s: shown %.1f fps = %.1f %% of the target (game %.1f fps + extra %.1f fps), "
                     "%.2f presents per game frame planned, slots %u, nothing new %u, busy %u, late %u, lost to the shut window %u, window shut %.2f ms per frame (deviation %.2f ms) | "
                     "doExtra CPU %.3f ms avg per extra frame shown, %.3f ms worst | game's Present hook: waited for our lock %.3f ms avg, %.3f ms worst; "
                     "its own work before Present %.3f ms avg, %.3f ms worst | render event 1 waited for our lock %.3f ms avg, %.3f ms worst "
                     "(the presenter can only hold the lock up to the render event: the window is shut from there to Present)"
                     " | plan: the target asks %.2f presents per game frame, %.2f fit; count set by the target in %.0f %% of frames, cut to what fits in the open window in %.0f %%, "
                     "by the 16-per-frame / 2 kHz caps in %.0f %%, none needed (game at or above the target) in %.0f %%; open window %.2f ms (20th percentile), extra frame cost %.2f ms (75th percentile)%s%s%s",
                     hz, g_targetHz.load() > 0 ? "set" : "monitor refresh", secs, shown, hz > 0 ? shown * 100.0 / hz : 0.0,
                     (ga - pGame) / secs, (ex - pExtra) / secs, planCount ? planSum / planCount : 0.0,
                     sl - pSlots, id - pIdle, bu - pBusy, la - pLate, g_shutLost.load() - pShut, closedN ? closedSum / closedN * 1000.0 : 0.0, g_closedDevSec.load() * 1000.0,
                     exShown ? exSumQ / fq / exShown : 0.0, exMaxQ / fq,
                     hn ? hws / fq / hn : 0.0, hwm / fq, hn ? hks / fq / hn : 0.0, hkm / fq, en ? ews / 1000.0 / en : 0.0, ewm / 1000.0,
                     planCount ? wantSum / planCount : 0.0, planCount ? fitSum / planCount : 0.0,
                     planCount ? limTarget * 100.0 / planCount : 0.0, planCount ? limFit * 100.0 / planCount : 0.0,
                     planCount ? limCap * 100.0 / planCount : 0.0, planCount ? limGame * 100.0 / planCount : 0.0, openUsedMs, costUsedMs, reach, nmTxt, prTxt);
            }
            pSlots = sl; pExtra = ex; pIdle = id; pLate = la; pBusy = bu; pGame = ga; pShut = g_shutLost; paceLogQpc = now;
            pNmHave = g_nmHave; pNmMiss = g_nmMissing; pNmRej = fw::nextMoveRejected();
            planSum = 0; planCount = 0; closedSum = 0; closedN = 0; exSumQ = 0; exMaxQ = 0; exShown = 0;
            wantSum = 0; fitSum = 0; limTarget = limFit = limCap = limGame = 0;
        }
        if (tg != planTg) {
            // settle the frame that just ended, then plan the new one
            double dtF = (tg - planTg) / (double)g_freq;
            if (planTg && hz > 0 && dtF < 0.25) {
                carry += dtF * hz - (1.0 + planSlots);
                if (carry > 1.0) carry = 1.0; else if (carry < -1.0) carry = -1.0;
            } else carry = 0;
            planTg = tg; planSlots = 0; planK = 1; planShutCounted = false;
            int n, lim = 0;                                   // lim: 0 target, 1 fits, 2 caps, 3 the game alone reaches the target
            if (hz <= 0) n = 3;                               // no target and no refresh rate known (as before)
            else if (P * hz <= 1.0 || g_gameHz.load() >= hz) { n = 1; carry = 0; lim = 3; }   // the game alone reaches the target (smoothed period or its rate over the last 0.5 s): no extra frames
            else { n = (int)floor(P * hz + carry); if (n < 1) n = 1; }
            int want = n;
            int maxN = (int)g_t[kMaxMultiple].load();
            if (maxN > kMaxSlots + 1) maxN = kMaxSlots + 1;
            if (n > maxN) { n = maxN; lim = 2; }
            int n2k = (int)floor(P * 2000.0);                 // never above 2 kHz
            if (n > n2k) { n = n2k; lim = 2; }
            if (n < 1) n = 1;
            double closed = g_closedSec.load();
            closedSum += closed; closedN++;
            // open part of the frame (20th percentile of the last 32 measured; before there are 8: P - average shut time)
            double open = P - closed;
            { uint32_t on = g_openN.load(); int m = on < kOpenRing ? (int)on : (int)kOpenRing;
              if (m >= 8) { double v[kOpenRing]; for (int i = 0; i < m; i++) v[i] = g_openRing[i].load(); open = pct(v, m, 0.2); } }
            if (open > P) open = P;
            // cost of one extra frame: 75th percentile of the last 32 shown (1 ms until there are 4). No sample for 0.5 s
            // (the window was too short for the estimate, or nothing was shown): the largest sample gives way to the median,
            // so one stall cannot keep extra frames off for good.
            if (costN > 0 && now - costLastQ > g_freq / 2) {
                int mi = 0; for (int i = 1; i < costN; i++) if (costRing[i] > costRing[mi]) mi = i;
                costRing[mi] = pct(costRing, costN, 0.5); costLastQ = now;
            }
            double cost = costN >= 4 ? pct(costRing, costN, 0.75) : 0.001;
            if (cost < 0.0002) cost = 0.0002;
            const double guard = 0.0003, t0 = 0.0002;          // guard before render event 1; earliest start after the game's present
            double L = open - cost - guard;                   // latest start of the last extra frame, from the game's present
            int fit = L >= t0 ? (int)floor((L - t0) / cost) + 1 : 0;   // extra frames that fit, one cost apart
            if (n > 1 && n - 1 > fit) { n = fit + 1; lim = 1; }
            if (lim == 0 && hz > 0 && n < want) lim = 2;
            // Tuning 46, cost probe. The estimate above only learns from extra frames that were shown, and its ageing only
            // brings the largest sample down to the median: once every sample is high (11-12 Dec raid: 7.48 ms, frozen for
            // 14 minutes, also at 72-78 fps with an 8 ms open window) no extra frame is ever planned again. A probe is one
            // extra frame at the earliest start (t0 after the game's Present, the most room before render event 1), planned
            // only when the cost alone left this frame without one, the target wants one, no sample came for S seconds and
            // at least 0.5 ms of the open window is left after t0 and the guard. Its sample replaces the whole ring.
            planProbe = false;
            {   float ps = g_t[kCostProbeS].load();
                if (ps > 0 && hz > 0 && lim == 1 && n == 1 && want > 1 && maxN > 1 && n2k > 1 && costN >= 4 &&
                    now - costSampleQ > (int64_t)(ps * g_freq) && now - probeQ > (int64_t)(ps * g_freq) && open - guard - t0 >= 0.0005) {
                    // Key 47 can have suppressed this snapshot. Re-arm copies for the next frame without
                    // spending the probe timer on a closed window (the streak increments to one below).
                    if (g_t[kBackoff].load() > 0 && !g_windowOpen.load())
                        g_oneStreak = 0;
                    else { n = 2; planProbe = true; probeQ = now; ++probeN; }
                } }
            openUsedMs = open * 1000.0; costUsedMs = cost * 1000.0;
            if (lim == 1 && n == 1) { ++g_dbgNoFit; g_dbgShortUs += (int64_t)((t0 - L) * 1e6 + 0.5); g_noRoomStreak.fetch_add(1); }
            else g_noRoomStreak = 0;
            g_dbgOpenMs = (float)openUsedMs; g_dbgCostMs = (float)costUsedMs;
            if (hz > 0) { wantSum += want; int fn = fit + 1 < maxN ? fit + 1 : maxN; fitSum += lim == 3 ? 1 : fn; }
            if (lim == 0) limTarget++; else if (lim == 1) limFit++; else if (lim == 2) limCap++; else limGame++;
            if (lim == 0) ++g_dbgLimTarget; else if (lim == 1) ++g_dbgLimFit; else if (lim == 2) ++g_dbgLimCap;
            g_dbgPlanWant += (uint32_t)want;
            if (n > 1) {
                int e = n - 1;
                double sEven = P / n, s;
                // due time of extra frame k (seconds after the game's present) and the latest it may still start
                for (int k = 1; k <= e; k++) {
                    double due, latest = L - (e - k) * cost;
                    if (e * sEven <= L && sEven >= cost) due = k * sEven;      // even spacing fits (and the slots do not overlap)
                    else if ((s = L / e) >= cost) due = k * s;                 // squeezed, still evenly
                    else due = latest;                                         // tight: one cost apart, ending at L
                    double prevDue = k > 1 ? (planDue[k - 1] - tg) / (double)g_freq : 0.0;
                    double tol = (due - prevDue) * 0.5; if (tol < 0.0005) tol = 0.0005;
                    double lateBy = due + tol < latest ? due + tol : latest; if (lateBy < due) lateBy = due;
                    planDue[k] = tg + (int64_t)(due * g_freq); planLate[k] = tg + (int64_t)(lateBy * g_freq);
                }
                if (planProbe) { planDue[1] = tg + (int64_t)(t0 * g_freq); planLate[1] = tg + (int64_t)((t0 + 0.0005) * g_freq); }   // probe: at t0, dropped if 0.5 ms late
                planEvenQ = (int64_t)(P / n * g_freq); planPQ = (int64_t)(P * g_freq);
                if (planEvenQ < 1) n = 1;
            }
            planN = n; g_lastN = n;                           // presents planned for this game frame, its own included
            if (n <= 1) g_oneStreak.fetch_add(1); else g_oneStreak = 0;
            planSum += n; planCount++;
            ++g_dbgPlanFrames; g_dbgPlanPresents += (uint32_t)n;
        }
        if (planN <= 1) { WaitForMultipleObjects(2, idle, FALSE, 20); continue; }
        if (!g_windowOpen.load()) {
            if (planK < planN && !planShutCounted && shutByEvent(tg)) { g_shutLost += uint32_t(planN - planK); planShutCounted = true; }
            WaitForMultipleObjects(2, idle, FALSE, 50); continue;
        }
        auto dueOf = [&](int64_t k) { return k < planN ? planDue[k] : tg + planPQ + (k - planN + 1) * planEvenQ; };
        auto lateOf = [&](int64_t k) { return k < planN ? planLate[k] : dueOf(k) + planEvenQ / 2; };
        int64_t due = dueOf(planK);
        while (now > lateOf(planK)) { ++g_lateSlots; planK++; due = dueOf(planK); }   // missed: dropped, not caught up
        // Sleep until shortly before the slot, then spin: a timer alone is too coarse for slots of 2 to 4 ms.
        int64_t spinQ = g_freq / 2500;                 // 0.4 ms
        int64_t wait100ns = (due - spinQ - now) * 10000000 / g_freq;
        if (wait100ns > 0) {
            if (timer) {
                LARGE_INTEGER li; li.QuadPart = -wait100ns;
                SetWaitableTimer(timer, &li, 0, nullptr, nullptr, FALSE);
                // The game's present (wake event) ends the wait too: its frame gets a new plan at once, instead of the
                // thread sleeping through it to a slot of the old plan and starting the new frame late.
                HANDLE h[3] = {g_stopEvt, timer, g_wakeEvt};
                DWORD w = WaitForMultipleObjects(3, h, FALSE, 1000);
                if (w == WAIT_OBJECT_0) break;
                if (w == WAIT_OBJECT_0 + 2) continue;
            } else {
                HANDLE h[2] = {g_stopEvt, g_wakeEvt};
                DWORD w = WaitForMultipleObjects(2, h, FALSE, DWORD(wait100ns / 10000) + 1);
                if (w == WAIT_OBJECT_0) break;
                if (w == WAIT_OBJECT_0 + 1) continue;
            }
        }
        while (qpc() < due && g_lastGameQpc.load() == tg && g_enable.load()) YieldProcessor();
        if (g_lastGameQpc.load() != tg) continue;   // the game presented meanwhile: new plan
        if (!g_windowOpen.load()) { if (planK < planN && !planShutCounted && shutByEvent(tg)) { g_shutLost += uint32_t(planN - planK); planShutCounted = true; } continue; }
        int64_t lateQ = lateOf(planK);
        int64_t t0 = qpc();
        ++g_slots; planK++;
        // Late (shown anyway): a planned slot that started over 0.1 ms after its late time. In a tight frame the late time
        // is the due time itself, and the spin ends a few microseconds after it: those are not late (the first version of
        // this planner counted them, e.g. 'late 214' of 604 slots). Dropping such slots instead was tried and showed no
        // gain for the game in ptest (11 Dec, render event lateness unchanged), only fewer extra frames.
        if (t0 > lateQ + (planK - 1 < planN ? g_freq / 10000 : 0)) ++g_lateSlots;
        uint32_t busy0 = g_skippedBusy.load();
        int shown = g_t[kDiagPresenter].load() >= 1 ? 0 : doExtra(P);   // diagnosis 26: the thread keeps its schedule, no lock, no present
        int64_t d = qpc() - t0;
        // A slot counts as used unless it was skipped as busy (lock taken, Present would block): those are made up in a
        // later frame through the carry (at most one per frame). Nothing new to show counts as used: no burst after idle.
        // The window shut between the check above and the frame (render event came early): not used, counted as lost.
        bool shutNow = !shown && !g_windowOpen.load() && g_lastGameQpc.load() == tg;
        if (shutNow && planK - 1 < planN && !planShutCounted && shutByEvent(tg)) { g_shutLost += uint32_t(planN - planK + 1); planShutCounted = true; }
        if (g_skippedBusy.load() == busy0 && !shutNow) ++planSlots;
        if (shown) {
            exSumQ += d; exShown++;
            // the planner's cost: not capped (a 3.4 ms NVIDIA warp at 4K must count as 3.4 ms); a stall is one sample of
            // 32 under a 75th percentile, and the ageing above stops a run of them from keeping extra frames off for good
            if (planProbe && planK == 2) {   // tuning 46: the probe's sample replaces the stale ring (one stall keeps it off for S s more)
                for (int i = 0; i < kCostRing; i++) costRing[i] = d / (double)g_freq;
                costN = kCostRing; costPos = 0; ++probeShown; probeLastMs = d * 1000.0 / g_freq;
            } else { costRing[costPos] = d / (double)g_freq; costPos = (costPos + 1) % kCostRing; if (costN < kCostRing) costN++; }
            costLastQ = costSampleQ = qpc();
        }
        if (d > exMaxQ) exMaxQ = d;
    }
}
void guardedThread(HANDLE timer) {
    __try { compileShaders(); threadLoop(timer); }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        g_enable = 0;
        logf("presenter: exception 0x%08lX in the presenter thread; presenter disabled", GetExceptionCode());
    }
}
DWORD WINAPI threadMain(void*) {
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
    HANDLE timer = CreateWaitableTimerExW(nullptr, nullptr, 0x00000002 /*CREATE_WAITABLE_TIMER_HIGH_RESOLUTION*/, TIMER_ALL_ACCESS);
    if (!timer) timer = CreateWaitableTimerW(nullptr, TRUE, nullptr);
    g_fsClosed = 0;   // frame-statistics hand-offs can be taken from here on
    guardedThread(timer);
    fsClose();        // whatever ended the loop: no reference of another layer's chain stays with us
    if (timer) CloseHandle(timer);
    g_running = 0;
    return 0;
}

// ---------------------------------------------------------------- the game's Present
// Tells us when the swap chain dies through an interface we do not hook.
const GUID kNotifierGuid = {0x6f1d2a53, 0x18c4, 0x4b7e, {0x9a, 0x35, 0x52, 0x0e, 0x7b, 0x41, 0xc8, 0x11}};
const GUID kOtherNotifierGuid = {0x6f1d2a54, 0x18c4, 0x4b7e, {0x9a, 0x35, 0x52, 0x0e, 0x7b, 0x41, 0xc8, 0x11}};
struct Notifier : IUnknown {
    LONG rc = 1; IDXGISwapChain* sc; bool other;
    explicit Notifier(IDXGISwapChain* s, bool otherLayer = false) : sc(s), other(otherLayer) {}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (iid == __uuidof(IUnknown)) { *out = this; AddRef(); return S_OK; }
        *out = nullptr; return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return InterlockedIncrement(&rc); }
    ULONG STDMETHODCALLTYPE Release() override {
        LONG r = InterlockedDecrement(&rc);
        if (r == 0 && other) {   // another layer's chain died (maybe through an interface we do not hook): forget the pointer
            IDXGISwapChain* s = sc; g_scRej.compare_exchange_strong(s, nullptr);
            delete this;
        } else if (r == 0) {
            { std::lock_guard<fw::Lock> lk(fw::mutex());
              if (g_sc.load() == sc) { g_sc = nullptr; g_windowOpen = false; S.finValid = false; S.preValid = S.preThisFrame = false; }
              if (S.bbRtvSc == sc) dropRtvCache();
              if (g_scSeen.load() == sc) g_scSeen = nullptr; }
            delete this;
        }
        return r;
    }
};

void logFirstPresent(IDXGISwapChain* sc, UINT sync, UINT flags, const char* via, bool ours) {
    if (g_presentLogs.fetch_add(1) >= 6) return;
    DXGI_SWAP_CHAIN_DESC d{}; sc->GetDesc(&d);
    BOOL fs = FALSE; sc->GetFullscreenState(&fs, nullptr);
    logf("%s hooked: swap chain %p %s | swap effect %d, %u buffers, flags 0x%X (tearing %s), format %d, %ux%u, windowed %d, exclusive fullscreen %d | "
         "this call: sync interval %u, present flags 0x%X, thread %lu",
         via, (void*)sc, ours ? "on the warp device (the game's)" : "NOT on the warp device (another layer's: counted, never drawn on)", (int)d.SwapEffect, d.BufferCount, d.Flags,
         (d.Flags & DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING) ? "yes" : "no", (int)d.BufferDesc.Format, d.BufferDesc.Width, d.BufferDesc.Height, d.Windowed, fs,
         sync, flags, GetCurrentThreadId());
}

// The game's window when no accepted chain told us yet: a visible, unowned top-level window of this process (Unity's first).
BOOL CALLBACK findGameWindowCb(HWND h, LPARAM lp) {
    DWORD pid = 0; GetWindowThreadProcessId(h, &pid);
    if (pid != GetCurrentProcessId() || !IsWindowVisible(h) || GetWindow(h, GW_OWNER)) return TRUE;
    HWND* out = (HWND*)lp; wchar_t cls[64] = L""; GetClassNameW(h, cls, 64);
    if (!wcscmp(cls, L"UnityWndClass")) { *out = h; return FALSE; }
    if (!*out) *out = h;
    return TRUE;
}
const wchar_t* moduleOf(const void* p, wchar_t* buf, DWORD n) {
    HMODULE m = nullptr; buf[0] = 0;
    if (p && GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)p, &m) && GetModuleFileNameW(m, buf, n)) {
        const wchar_t* s = wcsrchr(buf, L'\\'); return s ? s + 1 : buf;
    }
    return L"?";
}
// Once per new chain rejected for the device reason (at most 3 blocks per process), on the thread presenting on it, where
// it is alive. Only queries: nothing is drawn, nothing kept.
void identifyOther(IDXGISwapChain* sc) {
    static std::atomic<int> blocks{0};
    if (blocks.fetch_add(1) >= 3) return;
    g_identQpc = qpc();
    ComPtr<IUnknown> devU; HRESULT hDev = sc->GetDevice(__uuidof(IUnknown), (void**)devU.GetAddressOf());
    HRESULT q11 = E_POINTER, q12 = E_POINTER, qQ = E_POINTER;
    if (devU) { ComPtr<ID3D11Device> a; q11 = devU.As(&a); ComPtr<ID3D12Device> b; q12 = devU.As(&b); ComPtr<ID3D12CommandQueue> c; qQ = devU.As(&c); }
    DXGI_SWAP_CHAIN_DESC d{}; HRESULT hDesc = sc->GetDesc(&d);
    HWND out = SUCCEEDED(hDesc) ? d.OutputWindow : nullptr, game = g_hwnd.load();
    const char* gameHow = "from the game's own swap chain";
    if (!game) { EnumWindows(findGameWindowCb, (LPARAM)&game); gameHow = game ? "visible top-level window of this process" : "unknown"; }
    wchar_t c1[64] = L"-", c2[64] = L"-";
    if (out) GetClassNameW(out, c1, 64);
    if (game) GetClassNameW(game, c2, 64);
    void* vt = *(void**)sc;
    wchar_t mDev[MAX_PATH], mVt[MAX_PATH], nvp[MAX_PATH] = L"";
    const wchar_t* devMod = moduleOf(devU ? *(void**)devU.Get() : nullptr, mDev, MAX_PATH);
    const wchar_t* vtMod = moduleOf(vt, mVt, MAX_PATH);
    HMODULE nv = GetModuleHandleW(L"NvPresent64.dll");
    if (nv) GetModuleFileNameW(nv, nvp, MAX_PATH);
    logf("presenter: other swap chain %p identified (thread %lu): GetDevice(IUnknown) = 0x%08lX -> %p (its vtable in %ls), game's warp device %p | "
         "as ID3D11Device 0x%08lX, as ID3D12Device 0x%08lX, as ID3D12CommandQueue 0x%08lX | output window %p (class %ls, GetDesc 0x%08lX) vs game window %p (class %ls, %s): %s | "
         "swap chain vtable %p (in %ls) vs patched %p: %s | NvPresent64.dll loaded: %s%s%ls (checked again in 10 s)",
         (void*)sc, GetCurrentThreadId(), hDev, (void*)devU.Get(), devMod, (void*)fw::device(),
         q11, q12, qQ, (void*)out, c1, hDesc, (void*)game, c2, gameHow, !out || !game ? "cannot compare" : out == game ? "SAME window" : "different windows",
         vt, vtMod, (void*)g_vtable, vt == (void*)g_vtable ? "same" : "different",
         nv ? "yes" : "no", nv ? ", " : "", nvp);
}

// 1 = the game's swap chain (on the warp device), -1 = rejected for the device reason (another layer's), 0 = not known yet
// (no render event so far, nothing to compare with).
int isGameSwapChain(IDXGISwapChain* sc, UINT sync, UINT flags, const char* via) {
    if (g_scSeen.load() == sc) return 1;
    if (g_scRej.load() == sc) return -1;
    ID3D11Device* want = fw::device();
    if (!want) return 0;                     // nothing rendered through us yet
    ComPtr<ID3D11Device> d;
    bool ok = SUCCEEDED(sc->GetDevice(IID_PPV_ARGS(&d))) && d.Get() == want;
    d.Reset();
    logFirstPresent(sc, sync, flags, via, ok);
    if (ok) {
        g_scSeenOk = 1; g_scSeen = sc;
        DXGI_SWAP_CHAIN_DESC desc{}; sc->GetDesc(&desc);
        g_swapEffect = (int)desc.SwapEffect; g_bufferCount = (int)desc.BufferCount; g_swapFlags = (int)desc.Flags;
        Notifier* n = new Notifier(sc);
        sc->SetPrivateDataInterface(kNotifierGuid, n);
        n->Release();
        return 1;
    }
    identifyOther(sc);
    // A notifier of its own (set once per chain) forgets the pointer when the chain dies through an interface we do not hook,
    // so a later chain at the same address is checked again instead of being taken for this one.
    IUnknown* ex = nullptr; UINT sz = sizeof(ex);
    if (SUCCEEDED(sc->GetPrivateData(kOtherNotifierGuid, &sz, &ex)) && ex) ex->Release();
    else { Notifier* n = new Notifier(sc, true); sc->SetPrivateDataInterface(kOtherNotifierGuid, n); n->Release(); }
    g_scRej = sc;
    return -1;
}

// A Present on another layer's chain (hook path): atomics only, no lock, no D3D call. When the presenter thread asked for
// a frame-statistics sample, the chain (alive: its owner is presenting on it) is AddRef'd and handed over.
void layerPresent(IDXGISwapChain* sc, UINT sync, UINT flags) {
    int64_t now = qpc();
    g_lyTotal.fetch_add(1, std::memory_order_relaxed);
    DWORD tid = GetCurrentThreadId();
    int i = 0;
    for (; i < 4; i++) {
        DWORD t = g_lyTid[i].load(std::memory_order_relaxed);
        if (t == tid) break;
        if (t == 0) { DWORD z = 0; if (g_lyTid[i].compare_exchange_strong(z, tid) || z == tid) break; }
    }
    if (i < 4) g_lyTidN[i].fetch_add(1, std::memory_order_relaxed); else g_lyTidOther.fetch_add(1, std::memory_order_relaxed);
    int64_t z = 0; g_lyFirstQpc.compare_exchange_strong(z, now);
    g_lyLastSync.store(sync, std::memory_order_relaxed); g_lyLastFlags.store(flags, std::memory_order_relaxed);
    g_lyLastQpc.store(now);
    if (g_fsReq.load(std::memory_order_relaxed) && g_fsReq.exchange(0) && !g_fsClosed.load()) {
        sc->AddRef();
        IDXGISwapChain* empty = nullptr;
        if (!g_fsSlot.compare_exchange_strong(empty, sc)) o_release((IUnknown*)sc);   // one at a time (its owner holds it: not the last)
        else if (g_fsClosed.load()) {                                                  // the thread ended meanwhile: take it back
            IDXGISwapChain* p = g_fsSlot.exchange(nullptr);
            if (p) o_release((IUnknown*)p);
        }
    }
}

void burstCount(int kind) { (kind > 0 ? g_bhGame : kind < 0 ? g_bhOther : g_bhUnknown).fetch_add(1, std::memory_order_relaxed); }

// Presenter off and a burst asked or in progress: only the burst's own work, then the original Present. Nothing of the
// presenter's state (swap chain pointer, counters, window) is touched.
template <class Call> HRESULT burstOnlyPresent(IDXGISwapChain* sc, UINT sync, UINT flags, const char* via, Call& call) {
    int kind = isGameSwapChain(sc, sync, flags, via);
    burstCount(kind);
    if (kind > 0) { std::lock_guard<fw::Lock> lk(fw::mutex()); burstHook(sc, g_bhGame.load()); }
    return call();
}

// Presenter off and tuning 40 on (Single warp, or after F10): the game's Present is timed, the open GPU group of the frame is
// closed, and a burst is served as in burstOnlyPresent. Nothing of the presenter's own state is touched.
template <class Call> HRESULT costOnlyPresent(IDXGISwapChain* sc, UINT sync, UINT flags, const char* via, Call& call) {
    int kind = isGameSwapChain(sc, sync, flags, via);
    if (burstBusy()) burstCount(kind);
    if (kind <= 0) return call();
    {   int64_t t0 = qpc();
        std::lock_guard<fw::Lock> lk(fw::mutex());
        int64_t tLocked = qpc();
        if (burstBusy()) burstHook(sc, g_bhGame.load());
        gpuClose();
        int64_t tEnd = qpc();
        costAdd(fw::cHookWait, tLocked - t0); costAdd(fw::cHookWork, tEnd - tLocked);
    }
    int64_t tCall = qpc();
    HRESULT hr = call();
    int64_t tRet = qpc();
    costAdd(fw::cPresent, tRet - tCall);
    if (latencyEnabled()) latGamePresent(hr, tRet);   // tuning 45 (with 40 on and the presenter off)
    return hr;
}

// Presenter off, tuning 40 off, tuning 45 on: the game's Present is timed for the latency measurement only; a burst is served
// as in burstOnlyPresent. Nothing of the presenter's own state is touched; no lock of ours around the Present.
template <class Call> HRESULT latencyOnlyPresent(IDXGISwapChain* sc, UINT sync, UINT flags, const char* via, Call& call) {
    int kind = isGameSwapChain(sc, sync, flags, via);
    if (burstBusy()) { burstCount(kind); if (kind > 0) { std::lock_guard<fw::Lock> lk(fw::mutex()); burstHook(sc, g_bhGame.load()); } }
    HRESULT hr = call();
    if (kind > 0) latGamePresent(hr, qpc());
    return hr;
}

template <class Call> HRESULT gamePresent(IDXGISwapChain* sc, UINT sync, UINT flags, const char* via, Call&& call) {
    if (flags & DXGI_PRESENT_TEST) return call();
    if (!g_enable.load()) {
        if (costEnabled()) return costOnlyPresent(sc, sync, flags, via, call);
        if (latencyEnabled()) return latencyOnlyPresent(sc, sync, flags, via, call);   // tuning 45
        if (!burstBusy()) return call();
        return burstOnlyPresent(sc, sync, flags, via, call);
    }
    int kind = isGameSwapChain(sc, sync, flags, via);
    if (kind <= 0) { if (burstBusy()) burstCount(kind); if (kind < 0) layerPresent(sc, sync, flags); return call(); }
    int64_t t0 = qpc();
    fw::WdScope wd(0, fw::wGameLock);
    std::lock_guard<fw::Lock> lk(fw::mutex());
    fw::wdSet(0, fw::wGameWork);
    int64_t tLocked = qpc();
    g_hookWaitMs = float((tLocked - t0) * 1000.0 / (double)g_freq);
    g_hookWaitSumQ += tLocked - t0; atomicMaxQ(g_hookWaitMaxQ, tLocked - t0);
    if (g_bbRtvHeld.load()) dropRtvCache();   // tuning 43 bit 4: no back-buffer view of ours across the game's own Present
    // The finished frame, HUD included, for the HUD recomposite of the extra frames.
    if (S.eventThisFrame && S.snapValid && S.ctx && g_t[kDiagPresenter].load() < 2) {
        ComPtr<ID3D11Texture2D> bb;
        if (SUCCEEDED(sc->GetBuffer(0, IID_PPV_ARGS(&bb))) && ensureCopy(S.fin, std::addressof(S.finSrv), bb.Get(), D3D11_BIND_SHADER_RESOURCE, "final frame")) {
            gsBegin(fw::gFin);
            S.ctx->CopyResource(S.fin.Get(), bb.Get());
            gsEnd(fw::gFin);
            S.finValid = true;
        } else S.finValid = false;
    } else { S.snapValid = false; S.finValid = false; }   // no warp event this frame (menu, warp off): nothing to re-warp
    S.preValid = S.finValid && S.preThisFrame;            // event 2 ran between this frame's warp event and this Present
    S.eventThisFrame = false; S.preThisFrame = false;
    if (burstBusy()) { burstCount(1); burstHook(sc, g_gameFrames.load() + 1); }   // also frames without a warp (menus, flash screens)
    if (g_gsCur >= 0) gpuClose();                         // tuning 40: this frame's GPU group ends before the game's Present
    int64_t tCall = qpc();
    g_hookWorkSumQ += tCall - tLocked; atomicMaxQ(g_hookWorkMaxQ, tCall - tLocked); ++g_hookN;
    bool cost = costEnabled();
    if (cost) { costAdd(fw::cHookWait, tLocked - t0); costAdd(fw::cHookWork, tCall - tLocked); }
    fw::wdSet(0, fw::wGamePresent);
    HRESULT hr = call();
    fw::wdSet(0, fw::wGameWork);
    int64_t tLat = latencyEnabled() ? qpc() : 0;   // tuning 45: the game's Present returned
    if (cost) costAdd(fw::cPresent, qpc() - tCall);
    if (tLat) latGamePresent(hr, tLat);            // fw::mutex() held: serialised with the extra presents
    if (SUCCEEDED(hr)) notePresent(tCall, 0);
    int64_t now = qpc(), last = g_lastGameQpc.load();
    if (last) {
        double dt = (now - last) / (double)g_freq, p = g_periodSec.load();
        if (dt < 1.0) g_periodSec = p > 0 ? p * 0.8 + dt * 0.2 : dt; else g_periodSec = 0;
        // How long the window for extra frames was shut this frame: from render event 1 until the game's Present returned.
        int64_t closeQ = g_closeQpc.load();
        if (closeQ > last && closeQ <= now) {
            double c = (now - closeQ) / (double)g_freq, pc = g_closedSec.load();
            g_closedSec = pc > 0 ? pc * 0.8 + c * 0.2 : c;
            double dv = pc > 0 ? fabs(c - pc) : 0, pd = g_closedDevSec.load();
            if (dv > 0.004) dv = 0.004;   // one hitch must not stop extra frames for long
            g_closedDevSec = pd * 0.9 + dv * 0.1;
            // The open part itself, per frame: from the previous game present (the window opened) to render event 1 (it shut).
            // This is what the planner fits extra frames into. Its spread is not the shut time's: a Present that blocks
            // longer makes the shut time and the frame longer together while the open part stays the same.
            uint32_t k = g_openN.fetch_add(1);
            int64_t askQ = g_closeAskQpc.load(); if (askQ < last || askQ > closeQ) askQ = closeQ;   // a wait for our lock is not open time
            g_openRing[k % kOpenRing] = float((askQ - last) / (double)g_freq);
        }
    }
    g_lastGameQpc = now;
    uint32_t gf = ++g_gameFrames;
    if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET) { logf("presenter: the game's Present reports device loss 0x%08lX, dropping snapshots", hr); dropSnapshots(); }
    if ((S.fsCheck++ & 31) == 0) {
        DXGI_SWAP_CHAIN_DESC d{}; BOOL fs = FALSE;
        if (SUCCEEDED(sc->GetDesc(&d))) { g_hwnd = d.OutputWindow; S.tearing = (d.Flags & DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING) != 0; g_swapEffect = (int)d.SwapEffect; g_bufferCount = (int)d.BufferCount; g_swapFlags = (int)d.Flags; }
        if (SUCCEEDED(sc->GetFullscreenState(&fs, nullptr))) {
            if (!!fs != S.fullscreen) logf("presenter: exclusive fullscreen %d%s", fs, fs && g_t[kAllowExclusiveFs].load() == 0 ? " (no extra presents in this mode; borderless is required)" : "");
            S.fullscreen = !!fs;
        }
    }
    g_sc = sc;
    S.snapGameFrame = gf;
    S.presentQpc = now;              // movement mode 2: t0 of the extra frames of this snapshot (no extra frame runs before this)
    g_windowOpen = S.snapValid && S.finValid;
    g_openQpc = (S.snapValid && S.finValid) ? now : 0;   // the window opened for the frame presented at `now`
    SetEvent(g_wakeEvt);
    return hr;
}

HRESULT STDMETHODCALLTYPE hkPresent(IDXGISwapChain* sc, UINT sync, UINT flags) {
    return gamePresent(sc, sync, flags, "IDXGISwapChain::Present", [&] { return o_present(sc, sync, flags); });
}
HRESULT STDMETHODCALLTYPE hkPresent1(IDXGISwapChain1* sc, UINT sync, UINT flags, const DXGI_PRESENT_PARAMETERS* pp) {
    return gamePresent(sc, sync, flags, "IDXGISwapChain1::Present1", [&] { return o_present1(sc, sync, flags, pp); });
}
HRESULT STDMETHODCALLTYPE hkResize(IDXGISwapChain* sc, UINT n, UINT w, UINT h, DXGI_FORMAT f, UINT flags) {
    if (g_fsSlot.load() == sc) {   // another layer's chain with a frame-statistics reference waiting for us: give it back first
        std::lock_guard<std::recursive_mutex> lk(g_fsMx);
        IDXGISwapChain* p = sc;
        if (g_fsSlot.compare_exchange_strong(p, nullptr)) o_release((IUnknown*)sc);   // its owner is calling us: not the last
    }
    if (g_sc.load() != sc && g_scSeen.load() != sc) return o_resize(sc, n, w, h, f, flags);
    fw::WdScope wd(0, fw::wResize);
    std::lock_guard<fw::Lock> lk(fw::mutex());
    S.snapValid = S.finValid = S.preValid = S.preThisFrame = false; g_windowOpen = false;
    S.fin.Reset(); S.finSrv.Reset(); S.pre.Reset(); S.preSrv.Reset(); S.capture.Reset(); S.cap = {};
    dropRtvCache();                // tuning 43 bit 4: our view holds a back-buffer reference, which ResizeBuffers refuses
    if (S.ctx) S.ctx->Flush();     // views of ours that are already released must really be gone
    HRESULT hr = o_resize(sc, n, w, h, f, flags);
    logf("presenter: ResizeBuffers(%u, %ux%u, fmt %d, flags 0x%X) = 0x%08lX", n, w, h, (int)f, flags, hr);
    S.fsCheck = 0; S.calib = 0; S.calibKind = 0; distrust("swap chain resized");
    return hr;
}
// Another layer's chain (or one whose reference the frame-statistics sampler has): under g_fsMx, so the sampler is never
// inside it while it dies. When only our handed-over reference would be left, ours goes first and the owner's Release is
// the last one, on the owner's thread (the owner is told 0, which is then true).
ULONG releaseOther(IUnknown* self) {
    std::lock_guard<std::recursive_mutex> lk(g_fsMx);
    bool ours = (IUnknown*)g_fsSlot.load() == self;   // g_fsHeld is null here: the sampler holds g_fsMx while it uses it
    ULONG r = o_release(self);
    if (ours && r == 1) {
        IDXGISwapChain* p = (IDXGISwapChain*)self;
        if (g_fsSlot.compare_exchange_strong(p, nullptr)) {
            r = o_release(self);
            static std::atomic<int> said{0};
            if (said.fetch_add(1) < 3) logf("presenter: other swap chain %p released by its owner while our frame-statistics reference waited: ours given back first, its own Release was the last one (%lu left)", (void*)self, r);
        }
    }
    if (r == 0) { IDXGISwapChain* s = (IDXGISwapChain*)self; g_scRej.compare_exchange_strong(s, nullptr); }
    return r;
}
ULONG STDMETHODCALLTYPE hkRelease(IUnknown* self) {
    if ((IUnknown*)g_sc.load() != self) {
        // g_fsMx only while a frame-statistics reference of this chain is in flight (slot or sampler; only with key 33 on).
        // Otherwise a plain Release, no lock: the pointer is forgotten when the chain dies.
        if ((IUnknown*)g_fsSlot.load() == self || (IUnknown*)g_fsHeld.load() == self) return releaseOther(self);
        if ((IUnknown*)g_scRej.load() != self) return o_release(self);
        ULONG r = o_release(self);
        if (r == 0) { IDXGISwapChain* s = (IDXGISwapChain*)self; g_scRej.compare_exchange_strong(s, nullptr); }
        return r;
    }
    // Tuning 43 bit 4 only: a cached back-buffer view of ours may count towards this chain. It is dropped before the count is
    // looked at, so the owner's last Release is still the last one (and the "last reference" path below still sees it).
    if (g_bbRtvHeld.load()) { std::lock_guard<fw::Lock> lk(fw::mutex()); if (S.bbRtvSc == (IDXGISwapChain*)self) dropRtvCache(); }
    // Our lock is only taken for what may be the last reference (lock order: ours first, never under the D3D lock otherwise).
    self->AddRef();
    if (o_release(self) > 1) return o_release(self);
    fw::WdScope wd(0, fw::wRelease);
    std::lock_guard<fw::Lock> lk(fw::mutex());   // the presenter is not inside the swap chain while it may die
    ULONG r = o_release(self);
    if (r == 0) {
        if ((IUnknown*)g_sc.load() == self) { g_sc = nullptr; g_windowOpen = false; S.finValid = false; S.preValid = S.preThisFrame = false; }
        if ((IUnknown*)g_scSeen.load() == self) g_scSeen = nullptr;
    }
    return r;
}

bool patch(void** vt, int slot, void* hook, void** orig) {
    DWORD old;
    if (!VirtualProtect(&vt[slot], sizeof(void*), PAGE_READWRITE, &old)) return false;
    *orig = vt[slot];                                  // set before the hook can be reached
    InterlockedExchangePointer(&vt[slot], hook);
    VirtualProtect(&vt[slot], sizeof(void*), old, &old);
    return true;
}

// The swap chain class has one vtable for every swap chain of the process. It is read from a throwaway
// composition swap chain on a software device: no window, and nothing of the game's device is touched.
bool installHooks() {
    if (g_hooked) return true;
    ComPtr<ID3D11Device> dev;
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, &dev, nullptr, nullptr);
    ComPtr<IDXGIDevice> dxgiDev; ComPtr<IDXGIAdapter> adapter; ComPtr<IDXGIFactory2> factory; ComPtr<IDXGISwapChain1> sc;
    if (SUCCEEDED(hr)) hr = dev.As(&dxgiDev);
    if (SUCCEEDED(hr)) hr = dxgiDev->GetAdapter(&adapter);
    if (SUCCEEDED(hr)) hr = adapter->GetParent(IID_PPV_ARGS(&factory));
    DXGI_SWAP_CHAIN_DESC1 d{}; d.Width = 8; d.Height = 8; d.Format = DXGI_FORMAT_B8G8R8A8_UNORM; d.SampleDesc.Count = 1;
    d.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT; d.BufferCount = 2; d.Scaling = DXGI_SCALING_STRETCH;
    d.SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL; d.AlphaMode = DXGI_ALPHA_MODE_PREMULTIPLIED;
    if (SUCCEEDED(hr)) hr = factory->CreateSwapChainForComposition(dev.Get(), &d, nullptr, &sc);
    if (FAILED(hr) || !sc) { logf("presenter: could not create the throwaway swap chain (0x%08lX); Present is not hooked", hr); return false; }
    void** vt = *(void***)sc.Get();
    HMODULE pin = nullptr;   // the patch points into this DLL for the rest of the process
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)&installHooks, &pin);
    // Once only: after a partly failed attempt some slots already hold our hooks, and a second attempt would save our own
    // hook as "the previous function" (endless recursion on the next Present).
    static bool patchTried = false;
    if (patchTried) { logf("presenter: the swap chain was only partly hooked earlier; extra frames stay off until the game is restarted"); return false; }
    patchTried = true;
    bool ok = patch(vt, 8, (void*)hkPresent, (void**)&o_present) && patch(vt, 13, (void*)hkResize, (void**)&o_resize) &&
              patch(vt, 22, (void*)hkPresent1, (void**)&o_present1) && patch(vt, 2, (void*)hkRelease, (void**)&o_release);
    g_vtable = vt; g_hooked = ok;
    HMODULE owner = nullptr; wchar_t name[MAX_PATH] = L"?";
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)o_present, &owner)) GetModuleFileNameW(owner, name, MAX_PATH);
    logf("presenter: swap chain vtable %p patched (Present, Present1, ResizeBuffers, Release): %s; previous Present %p in %ls", (void*)vt, ok ? "ok" : "FAILED", (void*)o_present, name);
    return ok;
}
}  // namespace

// ---------------------------------------------------------------- called from the render event (lock held, render thread)
namespace {
// Tuning 44 (diagnostic): multithread protection on with the presenter off. Its own state, apart from S: switched off
// (to what it was) before the presenter can switch its own on, and on only while the presenter holds nothing.
struct ProtectOnly { ComPtr<ID3D11Multithread> mt; ID3D11Device* dev = nullptr; BOOL prev = FALSE; bool on = false; } P;
void protectOnlyOff(const char* why) {
    if (!P.on) return;
    if (!P.prev && P.mt) P.mt->SetMultithreadProtected(FALSE);
    logf("presenter: protection-only test off (%s), protection %s", why, P.prev ? "left on (was on before)" : "restored to off");
    P = ProtectOnly{};
}
void protectOnlyOn(ID3D11Device* dev, ID3D11DeviceContext* ctx) {
    if (P.on || S.mtOn || g_running.load() || g_enable.load() || g_t[kProtectOnly].load() == 0) return;
    static bool told = false;   // one line when the test cannot run (render thread only)
    ComPtr<ID3D11Multithread> mt;
    if ((dev->GetCreationFlags() & D3D11_CREATE_DEVICE_SINGLETHREADED) || FAILED(ctx->QueryInterface(IID_PPV_ARGS(&mt))) || !mt) {
        if (!told) { told = true; logf("presenter: protection-only test (tuning 44) CANNOT run on this device: nothing is being measured"); }
        return;
    }
    P.prev = mt->SetMultithreadProtected(TRUE);
    P.mt = mt; P.dev = dev; P.on = true;
    logf("presenter: protection-only test on (tuning 44): D3D11 multithread protection now %d (was %d), presenter off%s", mt->GetMultithreadProtected() != FALSE, P.prev,
         P.prev ? ". It was ALREADY ON before us: this test measures nothing" : "");
}
}  // namespace
namespace fw {
void presenterLightGainEvent(const FwLightGain* gain) {
    gainPending = false;
    if (!gain || !gain->enable || !gain->gain || !(gain->gainMax > 1)) return;
    auto* src = static_cast<ID3D11Texture2D*>(gain->gain);
    D3D11_TEXTURE2D_DESC d{}; src->GetDesc(&d);
    if (d.Width != gain->width || d.Height != gain->height || d.MipLevels != 1 || d.ArraySize != 1 || d.SampleDesc.Count != 1 ||
        (d.Format != DXGI_FORMAT_R16_FLOAT && d.Format != DXGI_FORMAT_R16_TYPELESS)) return;
    ComPtr<ID3D11Device> dev; src->GetDevice(&dev);
    if (incoming.tex) {
        ComPtr<ID3D11Device> old; incoming.tex->GetDevice(&old);
        if (old != dev) incoming = {};
    }
    if (!ensureCopy(incoming.tex, std::addressof(incoming.srv), src, D3D11_BIND_SHADER_RESOURCE, "light gain", dev.Get(), DXGI_FORMAT_R16_FLOAT)) return;
    ComPtr<ID3D11DeviceContext> ctx; dev->GetImmediateContext(&ctx);
    ctx->CopyResource(incoming.tex.Get(), src);
    incomingMax = (std::min)(gain->gainMax, 64.0f);
    gainPending = true;
}

ID3D11Resource* beginLightWarp(const FwFrame& f, ID3D11Device* dev, ID3D11DeviceContext* ctx) {
    if (L.temp && (L.vp.Width != float(f.width) || L.vp.Height != float(f.height))) {
        L.tempRtv.Reset(); L.temp.Reset();
        S.gain = {};
        if (!gainPending) incoming = {};
    }
    if (!gainPending) return nullptr;
    gainPending = false;   // any failed setup takes the ordinary path for both the game and its extras
    ComPtr<ID3D11Device> owner; incoming.tex->GetDevice(&owner);
    if (owner.Get() != dev) { incoming = {}; return nullptr; }
    if (!ensureLightPipeline(dev, ctx)) return nullptr;
    auto* color = static_cast<ID3D11Texture2D*>(f.color);
    auto* output = static_cast<ID3D11Texture2D*>(f.output);
    D3D11_TEXTURE2D_DESC cd{}, od{}; color->GetDesc(&cd); output->GetDesc(&od);
    auto usable = [&](const D3D11_TEXTURE2D_DESC& d) {
        return d.Width == f.width && d.Height == f.height && d.SampleDesc.Count == 1 && d.ArraySize == 1 &&
               typed(d.Format) == DXGI_FORMAT_R16G16B16A16_FLOAT;
    };
    if (!usable(cd) || !usable(od) || !(cd.BindFlags & D3D11_BIND_SHADER_RESOURCE) || !(od.BindFlags & D3D11_BIND_RENDER_TARGET)) {
        static bool said = false;
        if (!said) { said = true; logf("light: colour (fmt %u bind 0x%X) or output (fmt %u bind 0x%X) cannot take the light gain; normal warp", cd.Format, cd.BindFlags, od.Format, od.BindFlags); }
        return nullptr;
    }
    L.vp = {0, 0, float(f.width), float(f.height), 0, 1};
    if (!lightTarget(L.temp, L.tempRtv, color)) return nullptr;
    D3D11_SHADER_RESOURCE_VIEW_DESC sd{}; sd.Format = typed(cd.Format); sd.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MipLevels = 1;
    D3D11_RENDER_TARGET_VIEW_DESC rd{}; rd.Format = typed(od.Format); rd.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
    ComPtr<ID3D11ShaderResourceView> srv;
    if (FAILED(dev->CreateShaderResourceView(color, &sd, &srv)) || FAILED(dev->CreateRenderTargetView(output, &rd, &L.outputRtv))) return nullptr;
    // Save Unity's entire state (including any colour/output RTV) across both draws AND the runtime.
    L.ctx->SwapDeviceContextState(L.state.Get(), &L.previous);
    const float cb[4] = {incomingMax};
    ctx->UpdateSubresource(L.cb.Get(), 0, nullptr, cb, 0, 0);
    lightDraw(L.tempRtv.Get(), srv.Get());
    ctx->ClearState();   // release the RTV before the warp reads its texture
    gainPending = true;
    return L.temp.Get();
}
void endLightWarp(bool success) {
    L.ctx->ClearState();   // runtime UAVs
    if (success) lightDraw(L.outputRtv.Get(), nullptr);
    restoreLightState();
}

// The previous window is closed. Allow short gaps without reallocating.
// Event 4 may already have staged this frame's gain, even in Single warp.
static void trimIdleTextures() {
    ageWarpTextures();
    if (gainPending) S.lightIdle = 0;
    else if ((L.temp || incoming.tex || S.gain.tex) && ++S.lightIdle > 600) {
        L.tempRtv.Reset(); L.temp.Reset(); S.gain = {}; incoming = {}; S.gainValid = false;
    }
    if ((S.ovK || S.ovW) && ++S.ovIdle > 600) {
        S.ovKSrv.Reset(); S.ovWSrv.Reset(); S.ovK.Reset(); S.ovW.Reset(); S.ovState = 0;
    }
    if (S.pre && ++S.preIdle > 600) { S.preSrv.Reset(); S.pre.Reset(); S.preValid = false; }
    if (S.capture && !g_t[kCapture].load()) { S.capture.Reset(); S.cap = {}; }
}

// Render event 5: the hook ran for this game frame but sends no event 1 (pause, gate, error). The game now draws its final
// picture and HUD into the back buffer, so no extra frame of the previous picture may be drawn there any more. The game's
// Present then finds no event for this frame and drops the snapshot as before.
void presenterCloseWindowEvent() {
    g_windowOpen = false;
    gainPending = false;
    if (!S.eventThisFrame) trimIdleTextures();
}

void presenterRenderEventBegin(ID3D11Device* dev, ID3D11DeviceContext* ctx, float lockWaitMs) {
    g_renderEvents.fetch_add(1, std::memory_order_relaxed);   // game frames per second when the game's chain is not seen (another layer)
    g_windowOpen = false;            // from here until the game's Present returns the back buffer belongs to the game
    g_closeQpc = qpc();
    g_closeAskQpc = g_closeQpc.load() - (int64_t)(lockWaitMs * 0.001 * g_freq);
    S.preThisFrame = false;
    trimIdleTextures();
    g_eventWaitMs = lockWaitMs;
    { int64_t us = (int64_t)(lockWaitMs * 1000.0f); g_eventWaitSumUs += us; atomicMaxQ(g_eventWaitMaxUs, us); ++g_eventN;
      g_dbgEventWaitSumUs += us; atomicMaxQ(g_dbgEventWaitMaxUs, us); ++g_dbgEventN; }
    bool en = g_enable.load() != 0;
    if (L.dev && L.dev.Get() != dev) dropLight(true);
    if (P.on && (en || P.dev != dev || g_t[kProtectOnly].load() == 0)) protectOnlyOff(en ? "presenter on" : P.dev != dev ? "device changed" : "setting off");
    if (S.dev && S.dev.Get() != dev) { logf("presenter: device changed, dropping everything"); dropAll(); }
    if (!S.dev) {
        if (!en) { protectOnlyOn(dev, ctx); return; }
        S.dev = dev; S.ctx = ctx;
        S.ctx.As(&S.ctx1); S.ctx.As(&S.mt);
        S.singleThreaded = (dev->GetCreationFlags() & D3D11_CREATE_DEVICE_SINGLETHREADED) != 0;
        if (!g_freq) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); g_freq = f.QuadPart; }
        S.holdLogQpc = qpc();
    }
    // Both switches of the multithread protection happen here, on the thread that owns the context and while it is
    // not inside a D3D call.
    if (en && !S.mtOn && !S.refused) {
        if (!S.mt || !S.ctx1 || S.singleThreaded) {
            S.refused = true;
            logf("presenter: cannot run on this device (multithread interface %d, context1 %d, single-threaded device %d)", S.mt != nullptr, S.ctx1 != nullptr, S.singleThreaded);
        } else {
            S.mtPrev = S.mt->SetMultithreadProtected(TRUE);
            S.mtOn = S.mt->GetMultithreadProtected() != FALSE;
            logf("presenter: D3D11 multithread protection on (was %d), render thread %lu", S.mtPrev, GetCurrentThreadId());
            if (!S.mtOn) S.refused = true;
        }
    }
    if (!en && !g_running.load() && S.dev) {
        if (S.mtOn && !S.mtPrev) { S.mt->SetMultithreadProtected(FALSE); logf("presenter: D3D11 multithread protection restored to off"); }
        dropAll(true);               // presenter is off: give the memory back (all but what NVIDIA's runtime was handed)
    }
    if (!en) protectOnlyOn(dev, ctx);
}

void presenterRenderEventEnd(const FwFrame& f, ID3D11DeviceContext* ctx, bool evalOk, const LiResult& lr, const float* vel, float moveMs) {
    bool gain = gainPending; gainPending = false; S.gainValid = false;
    S.ovState = 0;   // a new frame has no screen-effect overlay until its own overlay event (after this one) brings it
    {   // what this frame's single warp did, for the F8 burst index (presenter on or off)
        State::SwRec sw; sw.valid = true; sw.yaw = lr.yawDeg; sw.pitch = lr.pitchDeg; sw.age = lr.ageMs; float ms = 0;
        fw::lastSingleMove(sw.move, &ms); sw.moveMs = ms;
        g_swLast = sw; g_swSeq = g_renderEvents.load(); if (!g_swSeq) g_swSeq = 1;
    }
    if (!g_enable.load() || !S.dev || !S.mtOn) return;
    S.snapValid = false; S.finValid = false;
    bool backoff = g_t[kBackoff].load() > 0 && g_t[kDiagPresenter].load() == 0 && g_t[kDiagNoSnapshot].load() == 0;
    if (!backoff || g_enableEdge.load()) S.busyRun = S.skipFrames = 0;
    if (S.refused) return;   // said once in the log; stays off until the presenter is switched off and on again
    // Extra frames only make sense when this frame was warped to the live mouse.
    if (!evalOk || !f.warp || !f.late.enable) return;
    if (g_t[kDiagPresenter].load() >= 2) return;   // diagnosis: presenter idle, only the multithread protection stays on
    // Another layer owns the screen hand-off (the game's chain does not present through us): nothing could show extra
    // frames, so no copies. The first game Present through the hook ends this at the next frame.
    if (layerOwnsScreen(qpc())) { g_snapSkipped.fetch_add(1, std::memory_order_relaxed); return; }
    int lean = leanBits();
    // Tuning 43 bit 8 or 47: no extra frame expected (the planner gave the last 8 game frames 1 present each, the
    // presenter thread is not running, or exclusive fullscreen without tuning 14): no snapshot at all. snapValid stays false,
    // so the final-frame copy, render event 2 and the overlay event copy nothing either, and the window does not open for
    // this frame. The next frame that is snapshotted makes every copy in this same event: no extra frame ever sees a mix.
    if (backoff && S.skipFrames > 0) { --S.skipFrames; return; }
    if (((lean & 8) || backoff) && g_t[kDiagNoSnapshot].load() == 0 &&
        (g_oneStreak.load() >= 8 || !g_running.load() || (S.fullscreen && g_t[kAllowExclusiveFs].load() == 0))) {
        g_leanSnapSkipped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    auto* color = static_cast<ID3D11Resource*>(f.color);
    auto* depth = static_cast<ID3D11Resource*>(f.depth);
    auto* output = static_cast<ID3D11Resource*>(f.output);
    auto* mask = static_cast<ID3D11Resource*>(f.noWarpMask);
    // Tuning 43 bit 16: the mask is read in place when it is fwnative's own typed copy. That texture is written only in
    // render event 1 (fwnative.cpp onRenderEvent, under this lock, while the window for extra frames is shut), so until the
    // next render event 1 it holds exactly what the copy would hold. Diagnosis 27 (stale snapshots) and 29 (no mask): copies.
    bool maskInPlace = (lean & 16) && mask && mask == static_cast<ID3D11Resource*>(fw::typedMaskTexture()) &&
                       g_t[kDiagNoSnapshot].load() == 0 && g_t[kDiagNoMask].load() == 0;
    bool ok = ensureCopy(S.color, std::addressof(S.colorSrv), color, D3D11_BIND_SHADER_RESOURCE, "HUD-less colour") &&
              ensureCopy(S.depth, nullptr, depth, D3D11_BIND_SHADER_RESOURCE, "depth") &&
              ensureCopy(S.ref, std::addressof(S.refSrv), output, D3D11_BIND_SHADER_RESOURCE, "single-warp output") &&
              ensureCopy(S.warpOut, std::addressof(S.warpSrv), output, D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_UNORDERED_ACCESS, "re-warp output");
    if (ok && mask && !maskInPlace) ok = ensureCopy(S.mask, nullptr, mask, D3D11_BIND_SHADER_RESOURCE, "no-warp mask");
    if (!ok) { if (!S.refused) { S.refused = true; ++g_failures; logf("presenter: snapshot textures unavailable; no extra frames"); } return; }
    if (S.w != f.width || S.h != f.height) { S.w = f.width; S.h = f.height; S.calib = 0; S.calibKind = 0; distrust("size changed"); }
    if (g_enableEdge.exchange(0) != 0) { S.calib = 0; S.calibKind = 0; distrust("presenter switched on"); }
    // key 16: measure again; a rejected result keeps a trusted transform (the plugin sends it at +4 s and +12 s)
    if (g_t[kRecalibrate].exchange(0) != 0) { S.calib = 0; S.calibKind = 0; S.calibReason = "asked (tuning 16)"; }
    if (g_t[kCalForget].exchange(0) != 0) {   // tests: as at process start
        S.trustX = S.trustF = -1; S.xform = S.flipV = 0; S.trusted = false; S.calibRejectStreak = 0; S.unmaskedHeldLogged = false;
        S.calib = 0; S.calibKind = 0; S.calibReason = "accepted transforms forgotten (tuning 31)";
        logf("presenter: tuning 31: every accepted final-blit transform forgotten, using plain / not flipped until a measurement says otherwise");
    }
    // diagnosis 27: keep re-warping the stale copies (but copy once if the last snapshot read the mask in place)
    if (g_t[kDiagNoSnapshot].load() == 0 || !S.snapGameFrame || S.copiesStale || gain) {
        gsBegin(fw::gColor); ctx->CopyResource(S.color.Get(), color); gsEnd(fw::gColor);
        gsBegin(fw::gDepth); ctx->CopyResource(S.depth.Get(), depth); gsEnd(fw::gDepth);
        gsBegin(fw::gRef); ctx->CopyResource(S.ref.Get(), output); gsEnd(fw::gRef);
        if (maskInPlace) { S.maskIn = static_cast<ID3D11Texture2D*>(mask); S.mask.Reset(); S.copiesStale = true; }
        else {
            S.maskIn.Reset(); S.copiesStale = false;
            if (mask && g_t[kDiagNoMask].load() == 0) { gsBegin(fw::gMask); ctx->CopyResource(S.mask.Get(), mask); gsEnd(fw::gMask); }
        }
        // Event 1 already divided this exact half-float colour with the same shader and gain.
        // L.temp is read-only until the next event 1 closes the window. Event 4 only writes incoming.
        if (gain) {
            std::swap(S.gain, incoming);   // only now may event 4 reuse the old gain; b1 was written in this same event 1
            S.gainValid = true;
            S.copiesStale = true;          // diagnosis 27 must not freeze a lit snapshot into a later unlit frame
            g_wantGainPs = true;
        }
        g_snapFrames.fetch_add(1, std::memory_order_relaxed);
    }
    S.hasMask = mask != nullptr;
    S.snapSw = g_swLast;
    memcpy(S.renView, f.renderedWorldToView, 64);
    memcpy(S.baseView, baseViewOf(f), 64);   // look-ahead flag with moveEnable 0 / 1; mode 2: targetWorldToView (fwshared.h)
    memcpy(S.proj, f.renderedViewToClip, 64);
    S.late = f.late;
    S.depthInverted = f.depthInverted;
    S.lastDx = lr.applied == 1 ? lr.dx : 0; S.lastDy = lr.applied == 1 ? lr.dy : 0;
    memcpy(S.vel, vel, 12); S.moveEnable = f.moveEnable; S.moveMaxMs = f.moveMaxMs; S.lastMoveMs = S.singleMoveMs = moveMs;
    S.moveSerial = f.moveSerial;     // mode 2: key of the FwSetNextMove ring (mode 2's single warp has moveMs 0)
    S.snapValid = true; S.eventThisFrame = true;
}

// Render event 2: the final blit is in the back buffer and the UI has not been drawn yet. Lock held, render thread.
// One CopyResource on the thread that owns the context; nothing is bound, nothing is presented, the window stays closed.
void presenterPreUiEvent() {
    S.preThisFrame = false;
    if (!g_enable.load() || !S.dev || !S.mtOn || !S.ctx || !S.eventThisFrame || !S.snapValid) return;   // only for a frame we snapshot
    if (g_t[kDiagPresenter].load() >= 2) return;
    IDXGISwapChain* sc = g_sc.load();        // set at the game's first Present; cleared under this lock when it dies
    if (!sc) return;
    ComPtr<ID3D11Texture2D> bb;
    if (FAILED(sc->GetBuffer(0, IID_PPV_ARGS(&bb)))) return;
    if (!ensureCopy(S.pre, std::addressof(S.preSrv), bb.Get(), D3D11_BIND_SHADER_RESOURCE, "pre-UI back buffer")) return;
    gsBegin(fw::gPre);
    S.ctx->CopyResource(S.pre.Get(), bb.Get());
    gsEnd(fw::gPre);
    S.preThisFrame = true; S.preIdle = 0;
}

// Render event 3 (after FwPresenterConfigure(0)): the release that render event 1 would do, without waiting for one.
// Same rule as there: only while the presenter is off and its thread is gone. The multithread protection is put back to
// what it was before we switched it on (mtPrev): left on when it was already on (someone else may rely on it).
void presenterReleaseEvent() {
    protectOnlyOff("render event 3");
    gainPending = false;
    if (g_enable.load() || g_running.load()) return;
    if (!S.dev) { dropLight(); dropWarpTextures(); return; }
    if (S.mtOn && !S.mtPrev && S.mt) { S.mt->SetMultithreadProtected(FALSE); logf("presenter: D3D11 multithread protection restored to off (render event 3)"); }
    dropAll(true);
    logf("presenter: textures and pipeline released (render event 3)");
}

bool latencyOn() { return latencyEnabled(); }
// Render event 1 (render thread, lock held): the values of this game frame, taken by the hook that sees its Present.
void latencyGameFrame(int64_t sinceQpc, int64_t camQpc) { g_latPendSince = sinceQpc; g_latPendCam = camQpc; }
bool costOn() { return costEnabled(); }
int64_t costQpc() { return qpc(); }
void costCpu(int stage, int64_t ticks) { if (costEnabled()) costAdd(stage, ticks); }
void gpuStageBegin(ID3D11DeviceContext*, int stage) { gsBegin(stage); }
void gpuStageEnd(ID3D11DeviceContext*, int stage) { gsEnd(stage); }
// Render event 1, lock held, render thread, before anything else of the event.
void costFrame(ID3D11DeviceContext* ctx) {
    if (!costEnabled()) {
        if (g_gsDev) { gpuClose(); gpuPoolDrop(); }   // switched off: the queries go
        g_costActive = false;
        return;
    }
    if (!g_freq) { LARGE_INTEGER fq; QueryPerformanceFrequency(&fq); g_freq = fq.QuadPart; }
    int64_t now = qpc();
    if (g_gsCur >= 0) gpuClose();   // the last frame's group had no Present through the hook: closed here, read back as usual
    if (!g_costActive) { costReset(now); g_costActive = true; }
    else if (now - g_costLogQ >= 10 * g_freq) {
        char line[1600]; costCompose(now, line, sizeof line); logf("%s", line);
        costReset(now);
    }
    g_costFrames++;
    g_costFrameNo++;
    int every = (int)g_t[kCostLog].load(); if (every < 1) every = 1;
    if (ctx && gpuEnsureDev(ctx)) {
        gpuCollect();
        if (g_costFrameNo % (uint32_t)every == 0) gpuOpen(false);
    }
}

float tuning(int key) { return key > 0 && key < kKeyCount ? g_t[key].load() : 0.0f; }

// Screen-effect overlay (FwOverlay, 0.6.6): render thread, after render event 1 of the same frame and before the game's
// Present (the window for extra frames is shut all that time). Copies K and W next to the frame's snapshot. Any problem:
// the frame is marked so that the presenter makes no extra frames from it (never a frame without the effects), one log line.
void presenterOverlayEvent(const FwOverlay* o) {
    S.ovState = 0;
    if (!g_enable.load() || !S.dev || !S.mtOn || !S.ctx || !S.eventThisFrame || !S.snapValid) return;   // no snapshot this frame: nothing to go with
    if (g_t[kDiagPresenter].load() >= 2) return;
    if (o && o->size >= (int32_t)sizeof(FwOverlay) && o->flipV < 0) { S.ovState = -1; return; }   // effects drawn after the warp, but no overlay: no extra frames from this one
    if (!o || o->size < (int32_t)sizeof(FwOverlay) || !o->k || !o->w) return;   // no effects drawn after the warp this frame
    auto* k = static_cast<ID3D11Resource*>(o->k);
    auto* w = static_cast<ID3D11Resource*>(o->w);
    bool ok = ensureCopy(S.ovK, std::addressof(S.ovKSrv), k, D3D11_BIND_SHADER_RESOURCE, "screen-effect overlay (black)") &&
              ensureCopy(S.ovW, std::addressof(S.ovWSrv), w, D3D11_BIND_SHADER_RESOURCE, "screen-effect overlay (white)");
    D3D11_TEXTURE2D_DESC kd{}, cd{};
    if (ok) { S.ovK->GetDesc(&kd); if (S.color) S.color->GetDesc(&cd); ok = S.color && kd.Width == cd.Width && kd.Height == cd.Height; }
    if (!ok) {
        S.ovState = -1;
        if (S.ovFails++ < 3) logf("presenter: screen-effect overlay unusable (copy failed or size %ux%u differs from the picture %ux%u); no extra frames from frames that have one", kd.Width, kd.Height, cd.Width, cd.Height);
        return;
    }
    gsBegin(fw::gOverlay);
    S.ctx->CopyResource(S.ovK.Get(), k);
    S.ctx->CopyResource(S.ovW.Get(), w);
    gsEnd(fw::gOverlay);
    S.ovFlip = o->flipV ? 1 : 0;
    S.ovState = 1; S.ovIdle = 0;
    if (S.ovFrames++ == 0) logf("presenter: screen-effect overlay received (%ux%u, flip %d): extra frames draw the screen effects after the re-warp", kd.Width, kd.Height, S.ovFlip);
}

void presenterRenderEventFault() {
    g_enable = 0; g_windowOpen = false;
    restoreLightState();
    dropLight();
    S.snapValid = S.finValid = S.preValid = S.preThisFrame = false;
}
}  // namespace fw

// ---------------------------------------------------------------- exports
// Screen-effect overlay (0.6.6): the render-event callback for IssuePluginEventAndData(FwOverlayGetRenderEventFunc(), 1, FwOverlay*).
// Its own callback, so fwnative.cpp's events 1 and 2 are untouched. Lock taken like the other render events.
static void guardedOverlay(const FwOverlay* o) {
    __try { fw::presenterOverlayEvent(o); }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        logf("presenter: exception 0x%08lX in the screen-effect overlay event; presenter disabled", GetExceptionCode());
        fw::presenterRenderEventFault();
    }
}
static void __stdcall onOverlayEvent(int eventId, void* data) {
    if (eventId != 1) return;
    std::lock_guard<fw::Lock> lk(fw::mutex());
    int64_t t0 = costEnabled() ? qpc() : 0;
    guardedOverlay(static_cast<const FwOverlay*>(data));
    if (t0) costAdd(fw::cOverlay, qpc() - t0);
}
FW_API void* FwOverlayGetRenderEventFunc() { return (void*)&onOverlayEvent; }
FW_API int FwOverlaySize() { return (int)sizeof(FwOverlay); }

namespace fw {
void wdSet(int side, int stage) { g_wdQpc[side].store(qpc(), std::memory_order_relaxed); g_wdStage[side].store(stage, std::memory_order_relaxed); }
int wdGet(int side) { return g_wdStage[side].load(std::memory_order_relaxed); }
}
namespace {
const char* wdName(int s) {
    switch (s) {
    case fw::wEventLock:   return "waiting for Frame Warp's lock at a render event (the extra-frame thread has it)";
    case fw::wEvent:       return "inside Frame Warp's render event (the warp of the game's frame)";
    case fw::wGameLock:    return "waiting for Frame Warp's lock before the game's Present (the extra-frame thread has it)";
    case fw::wGameWork:    return "inside Frame Warp's work around the game's Present";
    case fw::wGamePresent: return "inside the game's own Present call (Windows / the graphics driver)";
    case fw::wResize:      return "inside ResizeBuffers (window or resolution change)";
    case fw::wRelease:     return "releasing the swap chain";
    case fw::wXEnter:      return "waiting for the game's current D3D call to end";
    case fw::wXDraw:       return "drawing an extra frame";
    case fw::wXPresent:    return "inside the Present call of an extra frame (Windows / the graphics driver)";
    }
    return "not in Frame Warp code";
}
// One line when a side has been in one step for over 2 s, one when it moves on; one when the game shows no frame for 5 s
// without being in our code. Reads atomics only and never takes a lock other than the log's, so it keeps running whatever
// the other threads are stuck in.
DWORD WINAPI wdMain(void*) {
    static const char* who[2] = {"the game", "the extra-frame thread"};
    int64_t said[2] = {0, 0}, start = qpc(), quietSaid = 0;
    while (WaitForSingleObject(g_wdStop, 500) == WAIT_TIMEOUT) {
        int64_t now = qpc();
        for (int i = 0; i < 2; i++) {
            int s = g_wdStage[i].load(); int64_t t = g_wdQpc[i].load();
            if (said[i] && (t != said[i] || !s)) {
                logf("watchdog: %s moved on after about %.1f s", who[i], (now - said[i]) / (double)g_freq);
                said[i] = 0;
            }
            if (!s || said[i] || s != g_wdStage[i].load() || t != g_wdQpc[i].load()) continue;   // changed while we read it
            double sec = (now - t) / (double)g_freq;
            if (sec < 2.0) continue;
            int o = g_wdStage[1 - i].load();
            said[i] = t;
            logf("watchdog: FREEZE: %s has been %s for %.1f s. Meanwhile %s is %s%s. %u game frames, %u extra frames so far.",
                 who[i], wdName(s), sec, who[1 - i], wdName(o), o ? "" : " (or waiting for the next frame)", g_gameFrames.load(), g_extra.load());
        }
        int64_t last = g_lastGameQpc.load(); if (last < start) last = start;
        double quiet = (now - last) / (double)g_freq;
        if (quietSaid && last != quietSaid) { logf("watchdog: the game shows frames again"); quietSaid = 0; }
        if (!quietSaid && quiet > 5.0 && !g_wdStage[0].load() && g_gameFrames.load() > 0) {
            quietSaid = last;
            int o = g_wdStage[1].load();
            logf("watchdog: the game has shown no frame for %.1f s and is not inside Frame Warp code (a loading screen does this too; "
                 "a freeze here is in the game, another mod or the driver). The extra-frame thread is %s.", quiet, o ? wdName(o) : "idle");
        }
    }
    return 0;
}
void wdStart() {
    if (g_wdThread) return;
    if (!g_wdStop) g_wdStop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!g_wdStop) return;
    ResetEvent(g_wdStop);
    g_wdThread = CreateThread(nullptr, 0, wdMain, nullptr, 0, nullptr);
}
void wdStopNow() {
    if (!g_wdThread) return;
    SetEvent(g_wdStop);
    WaitForSingleObject(g_wdThread, 2000);
    CloseHandle(g_wdThread); g_wdThread = nullptr;
}
}  // namespace

FW_API void FwPresenterConfigure(int enable, int targetHz, int hudMode) {
    std::lock_guard<std::mutex> lk(g_cfgMx);
    if (!g_freq) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); g_freq = f.QuadPart; }
    g_targetHz = targetHz < 0 ? 0 : targetHz;
    if (hudMode == 2) { static bool said; if (!said) { said = true; logf("presenter: hudMode 2 (runtime Backbuffer/UIColorAlpha inputs) is not implemented, using hudMode 1"); } hudMode = 1; }
    g_hudMode = hudMode <= 0 ? 0 : 1;
    if (enable) {
        if (!installHooks()) return;
        if (!g_stopEvt) { g_stopEvt = CreateEventW(nullptr, TRUE, FALSE, nullptr); g_wakeEvt = CreateEventW(nullptr, FALSE, FALSE, nullptr); }
        if (g_thread && !g_running.load()) { WaitForSingleObject(g_thread, 5000); CloseHandle(g_thread); g_thread = nullptr; }   // ended on its own
        bool was = g_enable.exchange(1) != 0;
        if (!was) g_enableEdge = 1;   // the render event recalibrates the final blit (under the lock)
        if (!g_thread) {
            ResetEvent(g_stopEvt);
            g_running = 1;
            g_thread = CreateThread(nullptr, 0, threadMain, nullptr, 0, nullptr);
            if (!g_thread) { g_running = 0; g_enable = 0; logf("presenter: CreateThread failed %lu", GetLastError()); return; }
        }
        wdStart();
        if (!was) {
            // Last seen before this switch-on: another layer's chain presented more recently than the game's own one.
            bool layer = layerOwnsScreen(qpc()) && g_scRej.load();   // presented within 1 s, the game's chain did not
            g_lyActive = layer ? 1 : 0;   // the presenter thread logs only a change from here
            if (layer) logf("presenter: ON (target %d Hz, hudMode %d), but extra frames are off: another layer (NvPresent64.dll loaded: %s) owns the screen hand-off; single warp per game frame continues",
                            g_targetHz.load(), g_hudMode.load(), nvPresentLoaded() ? "yes" : "no");
            else logf("presenter: ON, target %d Hz, hudMode %d", g_targetHz.load(), g_hudMode.load());
        }
        if (!was) { char e[16]; DWORD n = GetEnvironmentVariableA("FW_TEST_BURST", e, 16); if (n > 0 && n < 16) g_burstWant = atoi(e); }   // test harness only
    } else {
        bool was = g_enable.exchange(0) != 0;
        g_windowOpen = false;
        wdStopNow();
        if (g_thread) {
            SetEvent(g_stopEvt);
            if (WaitForSingleObject(g_thread, 5000) != WAIT_OBJECT_0) logf("presenter: thread did not stop within 5 s");
            CloseHandle(g_thread); g_thread = nullptr; g_running = 0;
        }
        // tuning 43 bit 4: our cached back-buffer view goes now if the lock is free (a view is not bound anywhere between
        // extra frames, so releasing it on this thread is a plain Release); otherwise at the game's next Present / Release
        if (g_bbRtvHeld.load() && fw::mutex().try_lock()) { dropRtvCache(); fw::mutex().unlock(); }
        if (was) logf("presenter: OFF (%u game frames, %u extra presents, %u skipped, %u failures)", g_gameFrames.load(), g_extra.load(), g_skippedBusy.load(), g_failures.load());
    }
}

FW_API int FwPresenterGetStats(FwPresenterStats* out) {
    if (!out) return 0;
    out->running = g_running.load();
    out->swapEffect = g_swapEffect; out->bufferCount = g_bufferCount; out->swapFlags = g_swapFlags;
    out->gameFrames = g_gameFrames; out->extraPresents = g_extra; out->skippedBusy = g_skippedBusy; out->failures = g_failures;
    out->lastWarpAgeMs = g_lastAgeMs; out->presentHz = g_running.load() ? g_presentHz.load() : 0; out->gameHz = g_running.load() ? g_gameHz.load() : 0;
    float a = g_hookWaitMs, b = g_eventWaitMs;
    out->lastLockWaitMs = a > b ? a : b;
    return g_enable.load();
}

FW_API int FwPresenterStatsSize() { return (int)sizeof(FwPresenterStats); }

// Another layer's swap chain (see FwLayerStats in fwshared.h). Writes at most `size` bytes; returns sizeof(FwLayerStats).
// The rates are measured by the presenter thread (0 / -1 while it is not running).
FW_API int FwPresenterGetLayerStats(FwLayerStats* out, int size) {
    if (!out || size <= 0) return 0;
    FwLayerStats s{};
    int64_t now = qpc(), ly = g_lyLastQpc.load();
    bool recent = g_freq && ly && now - ly < g_freq, run = g_running.load() != 0;
    s.layerActive = layerOwnsScreen(now) ? 1 : 0;
    s.nvPresentLoaded = nvPresentLoaded() ? 1 : 0;
    s.layerPresentsPerSec = recent && run ? g_lyHookHz.load() : 0.0f;
    s.layerStatsPerSec = recent && run ? g_lyStatsHz.load() : -1.0f;
    s.gameEventsPerSec = run ? g_lyGameHz.load() : 0.0f;
    s.layerPresentsTotal = g_lyTotal.load();
    for (auto& t : g_lyTid) s.layerThreads += t.load() != 0;
    s.lastSyncInterval = g_lyLastSync.load(); s.lastFlags = g_lyLastFlags.load();
    s.snapshotFrames = g_snapFrames.load(); s.snapshotsSkipped = g_snapSkipped.load(); s.statsSamples = g_statsSamples.load();
    memcpy(out, &s, (size_t)size < sizeof s ? (size_t)size : sizeof s);
    return (int)sizeof(FwLayerStats);
}

// key: see enum Key at the top of this file. Returns 1 when the key exists.
FW_API int FwPresenterSetTuning(int key, float value) {
    if (!keyAccepted(key)) return 0;
    g_t[key] = value;
    if (key == kXform || key == kFlipV) g_t[kRecalibrate] = 1;
    if (key == kShowHoles && value != 0) fw::ownHolesPrepare();   // its shader compiles on a thread of its own (once per process)
    if (key == kCostLog && value >= 1) {
        // The game's Present is timed in the hook: with Single warp (presenter never on) the hook is put in place now, as
        // for the burst. With the presenter off it then only times the Present and closes the frame's GPU group.
        std::lock_guard<std::mutex> lk(g_cfgMx);
        if (!g_freq) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); g_freq = f.QuadPart; }
        if (!g_hooked && !installHooks()) logf("presenter: cost log on, but the Present hook could not be installed (no game Present timing)");
        logf("presenter: cost log on (GPU timestamps on 1 frame in %d)", (int)value);
    }
    if (key == kLatencyLog) {
        // Measured at the game's Present (and at extra presents): with Single warp the hook is put in place now, as for
        // key 40. With the presenter off it then only reads QPC after the game's Present. Every change starts a new window.
        std::lock_guard<std::mutex> lk(g_cfgMx);
        if (!g_freq) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); g_freq = f.QuadPart; }
        latReset();
        if (value >= 1) {
            if (!g_hooked && !installHooks()) logf("presenter: latency measurement on, but the Present hook could not be installed (nothing will be measured)");
            logf("presenter: latency measurement on (tuning 45): one \"latency:\" line every 5 s; prediction not counted, mouse and monitor not included");
        } else logf("presenter: latency measurement off (tuning 45)");
    }
    if (key == kBurst && value >= 1) {
        // Pictures are taken in the game's Present: with Single warp (presenter never switched on) the hook is put in place
        // now. It stays for the rest of the process; with the presenter off it only acts while a burst is asked or saved.
        std::lock_guard<std::mutex> lk(g_cfgMx);
        if (!g_freq) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); g_freq = f.QuadPart; }
        if (!g_hooked && !installHooks()) { logf("presenter: burst asked, nothing will be saved: the Present hook could not be installed"); return 1; }
        g_burstWhy = nullptr; g_bhGame = 0; g_bhOther = 0; g_bhUnknown = 0;
        uint32_t seq = ++g_burstSeq;
        g_burstWant = (int)value;
        logf("presenter: burst of %d pictures asked (presenter %s)", (int)value > 64 ? 64 : (int)value, g_enable.load() ? "on" : "off");
        HANDLE th = CreateThread(nullptr, 0, burstWatchMain, (void*)(uintptr_t)seq, 0, nullptr);
        if (th) CloseHandle(th);
    }
    return 1;
}

// Tests: QPC start times of the presents that reached the queue (kind 0 the game's, 1 extra), oldest first, from sequence
// number `since` on (older ones than the ring holds are lost). Returns how many were written; *next = sequence to ask for next.
FW_API int FwPresenterDebugPresents(uint64_t since, int64_t* qpcOut, uint8_t* kindOut, int max, uint64_t* next) {
    std::lock_guard<fw::Lock> lk(fw::mutex());
    uint64_t first = g_prN > kPresentRing ? g_prN - kPresentRing : 0;
    if (since < first) since = first;
    int n = 0;
    for (uint64_t i = since; i < g_prN && n < max; i++, n++) { qpcOut[n] = g_prT[i % kPresentRing]; kindOut[n] = g_prK[i % kPresentRing]; }
    if (next) *next = since + n;
    return n;
}

// Tests: final-blit calibration state. out[0] xform in use, [1] flipV in use, [2] trusted, [3] full measurements done,
// [4] accepted, [5] watchdog trips, [6] measurement state (0 wanted, 1 in flight, 2 idle), [7] cells of the last flip-only
// test, [8] / [9] its pattern match unflipped / flipped x 1000. Returns the number written.
FW_API int FwPresenterDebugCalib(int* out, int n) {
    std::lock_guard<fw::Lock> lk(fw::mutex());
    int v[10] = {S.xform, S.flipV, S.trusted ? 1 : 0, (int)S.calibRuns, (int)S.calibAccepted, (int)S.watchTrips, S.calib,
                 S.flipCells, (int)lroundf(S.flipCorr[0] * 1000.0f), (int)lroundf(S.flipCorr[1] * 1000.0f)};
    int k = 0;
    for (; out && k < n && k < 10; k++) out[k] = v[k];
    return k;
}

// Tests: pacing counters since the last call unless marked latest or cumulative. out[0] game frames planned, [1] presents planned (the game's
// own included), [2] presents the target asked for, [3] frames whose count the target set, [4] frames cut to what fits in the
// open window, [5] frames cut by the 16-per-frame / 2 kHz caps, [6] render event 1 waits for our lock, [7] their total ms,
// [8] their worst ms, [9] open window used by the planner (ms, latest), [10] extra-frame cost used by the planner (ms, latest),
// [11] / [12] movement mode 2: extra-frame tries with the next position already handed over / not yet.
// [13] plans cut to zero extras by fit, [14] total shortfall for those plans (ms).
// [15..18] cumulative slots tried, lost to shut window, late (includes shown), idle.
// Fields a build does not have stay 0. Returns the number written.
FW_API int FwPresenterDebugPacing(double* out, int n) {
    double v[] = {(double)g_dbgPlanFrames.exchange(0), (double)g_dbgPlanPresents.exchange(0), (double)g_dbgPlanWant.exchange(0),
                    (double)g_dbgLimTarget.exchange(0), (double)g_dbgLimFit.exchange(0), (double)g_dbgLimCap.exchange(0),
                    (double)g_dbgEventN.exchange(0), g_dbgEventWaitSumUs.exchange(0) / 1000.0, g_dbgEventWaitMaxUs.exchange(0) / 1000.0,
                    (double)g_dbgOpenMs.load(), (double)g_dbgCostMs.load(), (double)g_dbgNmHave.exchange(0), (double)g_dbgNmMissing.exchange(0),
                    (double)g_dbgNoFit.exchange(0), g_dbgShortUs.exchange(0) / 1000.0,
                    (double)g_slots.load(), (double)g_shutLost.load(), (double)g_lateSlots.load(), (double)g_idleSkips.load()};
    int k = 0;
    for (; out && k < n && k < (int)_countof(v); k++) out[k] = v[k];
    return k;
}

// Tuning 40, tests: ends the current cost window now. Writes its "cost:" line (as the 10-second line, which it also logs)
// into buf (at most size bytes, always 0-terminated), resets the window and returns the line's length; 0 while tuning 40 is
// off or no window is open yet. Reads only numbers already collected: no context call, so any thread may ask.
FW_API int FwPresenterCostLine(char* buf, int size) {
    std::lock_guard<fw::Lock> lk(fw::mutex());
    if (buf && size > 0) buf[0] = 0;
    if (!costEnabled() || !g_costActive || !g_freq) return 0;
    char line[1600];
    int64_t now = qpc();
    int n = costCompose(now, line, sizeof line);
    logf("%s", line);
    costReset(now);
    if (buf && size > 0) { int k = n < size - 1 ? n : size - 1; memcpy(buf, line, (size_t)k); buf[k] = 0; }
    return n;
}

// Readout: out[0] game frames in a row the planner cut to no extra frame because none fits in the open window (0 while
// extra frames are planned, the target is met without them, or the presenter is off), [1] open window used (ms, latest),
// [2] extra-frame cost used (ms, latest). Returns the number written. Any thread; no D3D call, no lock of the mod.
FW_API int FwPresenterGetPlan(float* out, int n) {
    float v[3] = {g_running.load() && g_enable.load() ? (float)g_noRoomStreak.load() : 0.0f, g_dbgOpenMs.load(), g_dbgCostMs.load()};
    int k = 0;
    for (; out && k < n && k < 3; k++) out[k] = v[k];
    return k;
}

// Tuning 45: the last completed 5 s latency window. out[0] with ms, [1] without ms, [2] game presents/s, [3] extra
// presents/s, [4] mean age of extra presents (ms), [5] mean age of game presents (ms). Returns the number written; 0 while
// key 45 is off or no window with a measurement is complete yet. Any thread; no D3D call, no lock of the mod.
FW_API int FwPresenterGetLatency(float* out, int n) {
    if (!out || n <= 0 || !latencyEnabled()) return 0;
    AcquireSRWLockShared(&g_latLk);
    int k = 0;
    for (; k < n && k < g_latHave; k++) out[k] = g_latOut[k];
    ReleaseSRWLockShared(&g_latLk);
    return k;
}

// Tests: the vtable that was patched (compare with a real swap chain's) and the last extra frame.
FW_API void* FwPresenterDebugVtable() { return (void*)g_vtable; }
FW_API int FwPresenterDebugCopyLast(void* dstTexture, FwPresenterDebugInfo* info) {
    std::lock_guard<fw::Lock> lk(fw::mutex());
    if (info) *info = S.cap;
    if (!S.capture || !S.cap.extraIndex || !dstTexture || !S.ctx) return 0;
    S.ctx->CopyResource(static_cast<ID3D11Resource*>(dstTexture), S.capture.Get());
    return 1;
}
