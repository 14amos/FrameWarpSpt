// LateInput native module. See lateinput.h. Builds as LateInput.dll, or add this file to the
// FwNative.dll cl line (then the Li* exports live in FwNative.dll).
// /DLI_NO_DINPUT leaves the DirectInput backend out (recommended for the game build: litest shows that
// DirectInput takes over the process's raw-input registration, which would cut off Unity's mouse).
#include <windows.h>
#ifndef LI_NO_DINPUT
#define DIRECTINPUT_VERSION 0x0800
#include <dinput.h>
#endif
#include <cmath>
#include <cstring>
#include <string>
#include "lateinput.h"

namespace {
using li::Entry; using li::Ring; using li::kRingSize;

Ring* g_ring = nullptr;          // local allocation or a view of the helper's mapping
Ring* g_localRing = nullptr;
HANDLE g_map = nullptr, g_stopEvt = nullptr, g_thread = nullptr, g_helperProc = nullptr;
std::atomic<int> g_backend{0};
std::atomic<bool> g_quit{false};
// Last LiBuildTargetView result per caller: the game frame's warp (render thread, LiBuildTargetView) and the presenter's
// extra frames (presenter thread, LiBuildTargetViewExtra). LiGetLast returns the game frame's: with one shared slot the
// readout's "without" latency mixed in the extra frames' results (11 Dec).
LiResult g_last{}, g_lastExtra{};
int64_t g_freq = 0;
// Input delay D in ms (LiSetInputDelayMs; 0 = aim at the newest counts, as before). Global, not in LiParams: LiParams.reserved
// carries the flick cut. Read once per buildTargetView, so the game frame's warp and every extra frame use the value in force.
std::atomic<float> g_inputDelayMs{0.0f};

int64_t qpcNow() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }

#ifndef LI_NO_DINPUT
// ---- DirectInput backend: buffered system mouse, background + non-exclusive, own thread ----
LRESULT CALLBACK hiddenProc(HWND h, UINT m, WPARAM w, LPARAM l) { return DefWindowProcW(h, m, w, l); }

DWORD WINAPI dinputThread(void* readyEvt) {
    HINSTANCE inst = GetModuleHandleW(nullptr);
    WNDCLASSW wc{}; wc.lpfnWndProc = hiddenProc; wc.hInstance = inst; wc.lpszClassName = L"LateInputDI";
    RegisterClassW(&wc);
    // DirectInput wants a top-level window of this process; it is never shown.
    HWND hwnd = CreateWindowExW(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, wc.lpszClassName, L"", WS_POPUP, 0, 0, 1, 1, nullptr, nullptr, inst, nullptr);
    IDirectInput8W* di = nullptr; IDirectInputDevice8W* dev = nullptr;
    HANDLE evt = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    bool ok = hwnd && SUCCEEDED(DirectInput8Create(inst, DIRECTINPUT_VERSION, IID_IDirectInput8W, (void**)&di, nullptr)) &&
              SUCCEEDED(di->CreateDevice(GUID_SysMouse, &dev, nullptr)) && SUCCEEDED(dev->SetDataFormat(&c_dfDIMouse2)) &&
              SUCCEEDED(dev->SetCooperativeLevel(hwnd, DISCL_BACKGROUND | DISCL_NONEXCLUSIVE));
    if (ok) {
        DIPROPDWORD buf{}; buf.diph.dwSize = sizeof(buf); buf.diph.dwHeaderSize = sizeof(DIPROPHEADER); buf.diph.dwHow = DIPH_DEVICE; buf.dwData = 1024;
        DIPROPDWORD rel = buf; rel.dwData = DIPROPAXISMODE_REL;
        ok = SUCCEEDED(dev->SetProperty(DIPROP_BUFFERSIZE, &buf.diph)) && SUCCEEDED(dev->SetProperty(DIPROP_AXISMODE, &rel.diph)) &&
             SUCCEEDED(dev->SetEventNotification(evt)) && SUCCEEDED(dev->Acquire());
    }
    if (ok) { SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL); g_ring->writerReady = 1; }
    SetEvent((HANDLE)readyEvt);
    while (ok && !g_quit) {
        DWORD w = MsgWaitForMultipleObjects(1, &evt, FALSE, 100, QS_ALLINPUT);
        MSG msg; while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&msg);
        if (w != WAIT_OBJECT_0) continue;
        DIDEVICEOBJECTDATA d[256]; DWORD n = 256;
        HRESULT hr = dev->GetDeviceData(sizeof(DIDEVICEOBJECTDATA), d, &n, 0);
        if (hr == DIERR_INPUTLOST || hr == DIERR_NOTACQUIRED) { dev->Acquire(); continue; }
        if (FAILED(hr)) continue;
        int64_t now = qpcNow();
        // One ring entry per DirectInput sequence number, so an X+Y packet stays one event.
        int32_t dx = 0, dy = 0; DWORD seq = n ? d[0].dwSequence : 0; bool any = false;
        for (DWORD i = 0; i < n; i++) {
            if (d[i].dwSequence != seq) { if (any) li::push(g_ring, now, dx, dy); dx = dy = 0; any = false; seq = d[i].dwSequence; }
            if (d[i].dwOfs == DIMOFS_X) { dx += (int32_t)d[i].dwData; any = true; }
            else if (d[i].dwOfs == DIMOFS_Y) { dy += (int32_t)d[i].dwData; any = true; }
        }
        if (any) li::push(g_ring, now, dx, dy);
    }
    if (dev) { dev->Unacquire(); dev->SetEventNotification(nullptr); dev->Release(); }
    if (di) di->Release();
    if (evt) CloseHandle(evt);
    if (hwnd) DestroyWindow(hwnd);
    UnregisterClassW(wc.lpszClassName, inst);
    return 0;
}
#endif

void cleanup() {
    g_quit = true;
    if (g_stopEvt) SetEvent(g_stopEvt);
    if (g_thread) { WaitForSingleObject(g_thread, 2000); CloseHandle(g_thread); g_thread = nullptr; }
    if (g_helperProc) { if (WaitForSingleObject(g_helperProc, 1000) != WAIT_OBJECT_0) TerminateProcess(g_helperProc, 0); CloseHandle(g_helperProc); g_helperProc = nullptr; }
    Ring* r = g_ring; g_ring = nullptr;
    (void)r;  // Neither the local ring nor the mapped view is freed: a render-thread reader may still hold the pointer.
    if (g_map) { CloseHandle(g_map); g_map = nullptr; }
    if (g_stopEvt) { CloseHandle(g_stopEvt); g_stopEvt = nullptr; }
    g_backend = 0;
}

// Latest entry index (as a count from the start) whose qpc <= t, in [lo, h). Returns lo-1 when none.
int64_t findAtOrBefore(const Ring* r, uint64_t lo, uint64_t h, int64_t t) {
    int64_t a = (int64_t)lo, b = (int64_t)h - 1, best = (int64_t)lo - 1;
    while (a <= b) {
        int64_t m = (a + b) / 2;
        if (r->e[m & (kRingSize - 1)].qpc <= t) { best = m; a = m + 1; } else b = m - 1;
    }
    return best;
}

// cum totals at time t (t = INT64_MAX for "now"). 1 ok, 0 no source, -1 t older than the ring.
int totalsAt(int64_t t, int64_t* cx, int64_t* cy, int64_t* lastQpc, uint64_t* events) {
    const Ring* r = g_ring;
    if (!r) return 0;
    for (int attempt = 0; attempt < 4; attempt++) {
        uint64_t h = r->head.load(std::memory_order_acquire);
        if (events) *events = h;
        if (h == 0) { *cx = *cy = 0; if (lastQpc) *lastQpc = 0; return 1; }
        const uint64_t guard = 64;
        uint64_t lo = h > kRingSize - guard ? h - (kRingSize - guard) : 0;
        int64_t i = findAtOrBefore(r, lo, h, t);
        Entry e{};
        if (i >= (int64_t)lo) e = r->e[i & (kRingSize - 1)];
        else if (lo != 0) { if (r->head.load(std::memory_order_acquire) - lo < kRingSize) return -1; continue; }
        // else: t is before the first event ever, totals are zero
        if (r->head.load(std::memory_order_acquire) - lo >= kRingSize) continue;  // overwritten while reading
        *cx = e.cumX; *cy = e.cumY; if (lastQpc) *lastQpc = e.qpc;
        return 1;
    }
    return -1;
}

// ---- matrices: Unity layout, element (row r, column c) = f[c * 4 + r], column vectors ----
struct M3 { double m[3][3]; };
M3 mul(const M3& a, const M3& b) {
    M3 o{};
    for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) o.m[r][c] = a.m[r][0] * b.m[0][c] + a.m[r][1] * b.m[1][c] + a.m[r][2] * b.m[2][c];
    return o;
}
M3 axisAngle(double x, double y, double z, double rad) {  // Rodrigues; same sense as Unity's Quaternion.AngleAxis
    double c = cos(rad), s = sin(rad), t = 1 - c;
    return M3{{{t * x * x + c, t * x * y - s * z, t * x * z + s * y}, {t * x * y + s * z, t * y * y + c, t * y * z - s * x}, {t * x * z - s * y, t * y * z + s * x, t * z * z + c}}};
}
void rotateView(const float* V, double yawDeg, double pitchDownDeg, float* out) {
    const double d2r = 3.14159265358979323846 / 180.0;
    M3 R; double t[3];
    for (int r = 0; r < 3; r++) { for (int c = 0; c < 3; c++) R.m[r][c] = V[c * 4 + r]; t[r] = V[12 + r]; }
    // camera position p = -R^T t ; camera right in world = row 0 of R
    double p[3]; for (int c = 0; c < 3; c++) p[c] = -(R.m[0][c] * t[0] + R.m[1][c] * t[1] + R.m[2][c] * t[2]);
    double hx = R.m[0][0], hz = R.m[0][2], hl = sqrt(hx * hx + hz * hz);
    if (hl < 1e-6) { hx = 1; hz = 0; hl = 1; }
    hx /= hl; hz /= hl;
    // camera motion = Yaw(up, +yaw) * Pitch(h, +pitchDown) about p; the view takes the inverse.
    M3 W = mul(axisAngle(hx, 0, hz, -pitchDownDeg * d2r), axisAngle(0, 1, 0, -yawDeg * d2r));
    M3 RW = mul(R, W);
    float o[16];
    for (int r = 0; r < 3; r++) {
        for (int c = 0; c < 3; c++) o[c * 4 + r] = (float)RW.m[r][c];
        o[12 + r] = (float)-(RW.m[r][0] * p[0] + RW.m[r][1] * p[1] + RW.m[r][2] * p[2]);
        o[r * 4 + 3] = V[r * 4 + 3];
    }
    o[15] = V[15];
    memcpy(out, o, sizeof(o));
}
}  // namespace

LI_API int64_t LiNowQpc() { return qpcNow(); }
LI_API int64_t LiQpcFreq() { if (!g_freq) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); g_freq = f.QuadPart; } return g_freq; }
LI_API int LiBackend() { return g_backend; }
LI_API int LiParamsSize() { return (int)sizeof(LiParams); }
LI_API void LiGetLast(LiResult* out) { if (out) *out = g_last; }

LI_API void LiStop() { cleanup(); }

LI_API int LiStart(int backend, const wchar_t* helperExe) {
    if (g_backend) cleanup();
    g_quit = false;
    LiQpcFreq();
#ifdef LI_NO_DINPUT
    if (backend == LI_BACKEND_DINPUT) return 0;
#endif
    if (backend == LI_BACKEND_DINPUT || backend == LI_BACKEND_SYNTHETIC) {
        if (!g_localRing) g_localRing = (Ring*)VirtualAlloc(nullptr, sizeof(Ring), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (!g_localRing) return 0;
        memset((void*)g_localRing, 0, sizeof(Ring));
        g_localRing->magic = li::kMagic; g_localRing->size = kRingSize;
        g_ring = g_localRing;
#ifndef LI_NO_DINPUT
        if (backend == LI_BACKEND_DINPUT) {
            HANDLE ready = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            g_thread = CreateThread(nullptr, 0, dinputThread, ready, 0, nullptr);
            WaitForSingleObject(ready, 3000); CloseHandle(ready);
            if (!g_ring->writerReady) { cleanup(); return 0; }
        } else
#endif
            g_ring->writerReady = 1;
    } else if (backend == LI_BACKEND_HELPER) {
        if (!helperExe || GetFileAttributesW(helperExe) == INVALID_FILE_ATTRIBUTES) return 0;
        wchar_t name[64], evt[64]; DWORD pid = GetCurrentProcessId();
        swprintf(name, 64, L"Local\\LateInputRing_%lu", pid); swprintf(evt, 64, L"Local\\LateInputStop_%lu", pid);
        g_map = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, (DWORD)sizeof(Ring), name);
        g_stopEvt = CreateEventW(nullptr, TRUE, FALSE, evt);
        Ring* r = g_map ? (Ring*)MapViewOfFile(g_map, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(Ring)) : nullptr;
        if (!r || !g_stopEvt) { cleanup(); return 0; }
        ResetEvent(g_stopEvt);
        memset((void*)r, 0, sizeof(Ring)); r->magic = li::kMagic; r->size = kRingSize;
        g_ring = r;
        std::wstring cmd = L"\"" + std::wstring(helperExe) + L"\" " + std::to_wstring(pid);
        STARTUPINFOW si{}; si.cb = sizeof(si); PROCESS_INFORMATION pi{};
        if (!CreateProcessW(helperExe, cmd.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) { cleanup(); return 0; }
        CloseHandle(pi.hThread); g_helperProc = pi.hProcess;
        for (int i = 0; i < 300 && !r->writerReady; i++) { if (WaitForSingleObject(g_helperProc, 10) == WAIT_OBJECT_0) break; }
        if (!r->writerReady) { cleanup(); return 0; }
    } else return 0;
    g_backend = backend;
    return backend;
}

LI_API void LiDebugPush(int32_t dx, int32_t dy) { if (g_backend == LI_BACKEND_SYNTHETIC && g_ring) li::push(g_ring, qpcNow(), dx, dy); }

LI_API int LiTotals(int64_t* cumX, int64_t* cumY, int64_t* lastEventQpc, uint64_t* events) {
    int64_t x = 0, y = 0, q = 0; uint64_t n = 0;
    int r = totalsAt(INT64_MAX, &x, &y, &q, &n);
    // A helper that has exited leaves frozen totals behind: report that as "no source".
    if (r == 1 && g_helperProc && WaitForSingleObject(g_helperProc, 0) == WAIT_OBJECT_0) r = 0;
    if (cumX) *cumX = x; if (cumY) *cumY = y; if (lastEventQpc) *lastEventQpc = q; if (events) *events = n;
    return r == 1 ? 1 : 0;
}
LI_API int LiTotalsAt(int64_t qpc, int64_t* cumX, int64_t* cumY) {
    int64_t x = 0, y = 0;
    int r = totalsAt(qpc, &x, &y, nullptr, nullptr);
    if (cumX) *cumX = x; if (cumY) *cumY = y;
    return r;
}
LI_API int LiSumSince(int64_t sinceQpc, int32_t* dx, int32_t* dy) {
    if (dx) *dx = 0; if (dy) *dy = 0;
    int64_t x0, y0, x1, y1;
    // "then" first: an event landing between the two reads is counted, never dropped.
    int r = totalsAt(sinceQpc, &x0, &y0, nullptr, nullptr);
    if (r != 1) return r;
    r = totalsAt(INT64_MAX, &x1, &y1, nullptr, nullptr);
    if (r != 1) return r;
    if (dx) *dx = (int32_t)(x1 - x0); if (dy) *dy = (int32_t)(y1 - y0);
    return 1;
}

LI_API void LiRotateView(const float* renderedView, float yawDeg, float pitchDownDeg, float* outView) { rotateView(renderedView, yawDeg, pitchDownDeg, outView); }

LI_API void LiTranslateView(float* view, const float* d) {
    if (!view || !d) return;
    // t' = t - R * d ; element (row r, column c) = view[c * 4 + r]
    for (int r = 0; r < 3; r++) view[12 + r] = float((double)view[12 + r] - ((double)view[r] * d[0] + (double)view[4 + r] * d[1] + (double)view[8 + r] * d[2]));
}

namespace {
int buildTargetView(const LiParams* p, const float* renderedView, float* outView, LiResult* result, LiResult& slot) {
    LiResult res{};
    auto done = [&](int code) { res.applied = code; slot = res; if (result) *result = res; return code; };
    if (outView != renderedView) memmove(outView, renderedView, 64);
    if (!p || !p->enable) return done(-1);
    int64_t now = qpcNow();
    res.ageMs = float((now - p->sinceQpc) * 1000.0 / (double)LiQpcFreq());
    if (p->maxAgeMs > 0 && (res.ageMs > p->maxAgeMs || res.ageMs < 0)) return done(-3);
    int64_t dx, dy;
    const float delayMs = g_inputDelayMs.load(std::memory_order_relaxed);
    if (delayMs > 0.0f) {
        // Aim at the counts up to now - D, never before the frame's own input sample: tCut = max(now - D, sinceQpc).
        // delayed = totals(tCut) - base. Mode 0: base = totals(sinceQpc) (0 once D >= age). Mode 1: base = consumed totals,
        // so the backlog the game had not used at sinceQpc always stays in.
        int64_t tCut = now - (int64_t)((double)delayMs * (double)LiQpcFreq() / 1000.0);
        if (tCut < p->sinceQpc) tCut = p->sinceQpc;
        int64_t bx, by, ax, ay;
        if (p->mode == 1) { bx = p->baseCumX; by = p->baseCumY; }
        else { int r = totalsAt(p->sinceQpc, &bx, &by, nullptr, nullptr); if (r != 1) return done(r == 0 ? -2 : -4); }
        int r = totalsAt(tCut, &ax, &ay, nullptr, nullptr);
        if (r != 1) return done(r == 0 ? -2 : -4);
        dx = ax - bx; dy = ay - by;
    } else if (p->mode == 1) {
        int64_t cx, cy; int r = totalsAt(INT64_MAX, &cx, &cy, nullptr, nullptr);
        if (r != 1) return done(r == 0 ? -2 : -4);
        dx = cx - p->baseCumX; dy = cy - p->baseCumY;
    } else {
        int32_t sx, sy; int r = LiSumSince(p->sinceQpc, &sx, &sy);
        if (r != 1) return done(r == 0 ? -2 : -4);
        dx = sx; dy = sy;
    }
    res.dx = (int32_t)dx; res.dy = (int32_t)dy;
    if (dx == 0 && dy == 0) return done(0);
    double yaw = dx * (double)p->degPerCountX, pitch = dy * (double)p->degPerCountY;
    if (p->maxDeltaDeg > 0) {   // same shape as EFT's RotationSpeedClamp: limit the vector length
        double len = sqrt(yaw * yaw + pitch * pitch);
        if (len > p->maxDeltaDeg) {
            // reserved > maxDeltaDeg (managed ClampToTurnLimit): up to reserved this is a real flick that the game's own turn
            // limit will cut, so it is shown cut to maxDeltaDeg, same direction (as EFT's ClampRotation). reserved <= maxDeltaDeg
            // (0, older managed code): refused as before.
            if (p->reserved > p->maxDeltaDeg && len <= p->reserved) {
                double k = p->maxDeltaDeg / len;
                yaw *= k; pitch *= k;
            } else return done(-5);   // implausible jump (count bookkeeping slip or a hitch): no warp this frame, never a lurch
        }
    }
    if (p->pitchMinDeg < p->pitchMaxDeg) {
        double np = p->pitchDeg + pitch;
        if (np < p->pitchMinDeg) np = p->pitchMinDeg;
        if (np > p->pitchMaxDeg) np = p->pitchMaxDeg;
        pitch = np - p->pitchDeg;
    }
    if (!std::isfinite(yaw) || !std::isfinite(pitch)) return done(-1);
    res.yawDeg = (float)yaw; res.pitchDeg = (float)pitch;
    rotateView(renderedView, yaw, pitch, outView);
    return done(1);
}
}  // namespace

LI_API int LiBuildTargetView(const LiParams* p, const float* renderedView, float* outView, LiResult* result) {
    return buildTargetView(p, renderedView, outView, result, g_last);
}
// Same as LiBuildTargetView for the presenter's extra frames: does not touch what LiGetLast returns.
LI_API int LiBuildTargetViewExtra(const LiParams* p, const float* renderedView, float* outView, LiResult* result) {
    return buildTargetView(p, renderedView, outView, result, g_lastExtra);
}
LI_API void LiGetLastExtra(LiResult* out) { if (out) *out = g_lastExtra; }
// Input delay for every following LiBuildTargetView / LiBuildTargetViewExtra, in ms, clamped to 0..30 (not finite = 0).
// Returns the value stored. Kept across LiStart / LiStop.
LI_API float LiSetInputDelayMs(float ms) {
    float v = std::isfinite(ms) ? (ms < 0.0f ? 0.0f : ms > 30.0f ? 30.0f : ms) : 0.0f;
    g_inputDelayMs.store(v, std::memory_order_relaxed);
    return v;
}
LI_API float LiGetInputDelayMs() { return g_inputDelayMs.load(std::memory_order_relaxed); }
