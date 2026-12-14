// Standalone test for LateInput. Usage: litest math | litest di --inject-real-mouse | litest helper --inject-real-mouse
//  WARNING: di/helper steal the foreground and move the real cursor (SendInput). math touches nothing.
//  math   : checks LiRotateView / LiBuildTargetView against view matrices built directly from yaw/pitch.
//  di/helper : a small window registers raw mouse input the way Unity does (usage 1/2, flags 0) and
//           counts WM_INPUT. Phases: A no source, B source started, C window re-registers, D source
//           stopped. Each phase injects 100 x (+2,+1) then 100 x (-2,-1) relative moves (net zero,
//           about 0.4 s) and compares the window's signed sum with the source's at the half-way point.
#include <windows.h>
#include <cstdio>
#include <cmath>
#include <cstring>
#include <vector>
#include <algorithm>
#include "lateinput.h"

static long long g_wx, g_wy, g_wn;
static HWND g_hwnd;

static LRESULT CALLBACK proc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == WM_INPUT) {
        RAWINPUT ri; UINT sz = sizeof(ri);
        if (GetRawInputData((HRAWINPUT)l, RID_INPUT, &ri, &sz, sizeof(RAWINPUTHEADER)) != (UINT)-1 && ri.header.dwType == RIM_TYPEMOUSE &&
            !(ri.data.mouse.usFlags & MOUSE_MOVE_ABSOLUTE)) { g_wx += ri.data.mouse.lLastX; g_wy += ri.data.mouse.lLastY; g_wn++; }
    }
    return DefWindowProcW(h, m, w, l);
}
static void pump(int ms) {
    DWORD end = GetTickCount() + ms;
    do { MSG msg; while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&msg); Sleep(1); } while ((int)(end - GetTickCount()) > 0);
}
static void inject(int dx, int dy) {
    INPUT in{}; in.type = INPUT_MOUSE; in.mi.dx = dx; in.mi.dy = dy; in.mi.dwFlags = MOUSEEVENTF_MOVE;
    SendInput(1, &in, sizeof(in));
}
static void dumpReg(const char* when) {
    RAWINPUTDEVICE d[16]; UINT n = 16;
    UINT got = GetRegisteredRawInputDevices(d, &n, sizeof(RAWINPUTDEVICE));
    printf("  raw-input registrations %s: %d", when, (int)got);
    for (UINT i = 0; i < got && got != (UINT)-1; i++)
        printf(" [page %u usage %u flags 0x%lX hwnd %p%s]", d[i].usUsagePage, d[i].usUsage, d[i].dwFlags, (void*)d[i].hwndTarget, d[i].hwndTarget == g_hwnd ? " = test window" : "");
    printf("\n");
}
// Waits (up to 400 ms) for a moment at which the window's sum and the source's sum since t0 agree, so that the
// user moving the real mouse during the test does not show up as a difference between two reads.
static bool settle(bool source, long long t0, long long wx0, long long wy0, long long* wx, long long* wy, int* sx, int* sy, int* rc) {
    for (int i = 0; i < 80; i++) {
        pump(5);
        *wx = g_wx - wx0; *wy = g_wy - wy0;
        if (!source) { if (i >= 12) return true; continue; }
        *rc = LiSumSince(t0, sx, sy);
        if (i >= 4 && *rc == 1 && *sx == *wx && *sy == *wy) return true;
    }
    return false;
}
static bool phase(const char* name, bool source) {
    bool fg = GetForegroundWindow() == g_hwnd;
    long long wx0 = g_wx, wy0 = g_wy, wn0 = g_wn, wxm = 0, wym = 0, wxe = 0, wye = 0;
    int sxm = 0, sym = 0, sxe = 0, sye = 0, rc = 0;
    long long t0 = LiNowQpc();
    for (int i = 0; i < 100; i++) { inject(2, 1); pump(1); }
    bool okm = settle(source, t0, wx0, wy0, &wxm, &wym, &sxm, &sym, &rc);
    for (int i = 0; i < 100; i++) { inject(-2, -1); pump(1); }
    bool oke = settle(source, t0, wx0, wy0, &wxe, &wye, &sxe, &sye, &rc);
    bool fg2 = GetForegroundWindow() == g_hwnd;
    printf("%s: foreground %d/%d | window half (%lld,%lld) end (%lld,%lld) events %lld", name, fg, fg2, wxm, wym, wxe, wye, g_wn - wn0);
    bool ok = g_wn - wn0 >= 200 && okm && oke;
    if (source) printf(" | source rc %d half (%d,%d) end (%d,%d)", rc, sxm, sym, sxe, sye);
    if (!(fg && fg2)) { printf(" => INCONCLUSIVE (the window lost the foreground, a flags-0 registration only receives while focused)\n"); return false; }
    printf(" => %s\n", ok ? "OK" : "MISMATCH");
    return ok;
}

// ---- math ----
static void mul4(const double* a, const double* b, double* o) {  // column-major, o = a*b
    double t[16];
    for (int c = 0; c < 4; c++) for (int r = 0; r < 4; r++) { double s = 0; for (int k = 0; k < 4; k++) s += a[k * 4 + r] * b[c * 4 + k]; t[c * 4 + r] = s; }
    memcpy(o, t, sizeof(t));
}
// Unity: worldToCameraMatrix = Scale(1,1,-1) * (T(pos) * Ry(yaw) * Rx(pitch) * Rz(roll))^-1, angles in Unity's sense
// (yaw + = right, pitch + = down, roll + = counter-clockwise seen from behind... all left-handed Euler).
static void unityView(double yaw, double pitch, double roll, const double* pos, float* out) {
    const double d = 3.14159265358979323846 / 180;
    double cy = cos(yaw * d), sy = sin(yaw * d), cx = cos(pitch * d), sx = sin(pitch * d), cz = cos(roll * d), sz = sin(roll * d);
    double Ry[16] = {cy, 0, -sy, 0, 0, 1, 0, 0, sy, 0, cy, 0, 0, 0, 0, 1};
    double Rx[16] = {1, 0, 0, 0, 0, cx, sx, 0, 0, -sx, cx, 0, 0, 0, 0, 1};
    double Rz[16] = {cz, sz, 0, 0, -sz, cz, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
    double R[16]; mul4(Ry, Rx, R); mul4(R, Rz, R);
    // inverse of T*R = R^T * T(-pos)
    double Rt[16]; for (int c = 0; c < 4; c++) for (int r = 0; r < 4; r++) Rt[c * 4 + r] = R[r * 4 + c];
    double Tn[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, -pos[0], -pos[1], -pos[2], 1};
    double S[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, -1, 0, 0, 0, 0, 1};
    double V[16]; mul4(Rt, Tn, V); mul4(S, V, V);
    for (int i = 0; i < 16; i++) out[i] = (float)V[i];
}
static double maxDiff(const float* a, const float* b) { double m = 0; for (int i = 0; i < 16; i++) m = (std::max)(m, (double)fabs(a[i] - b[i])); return m; }
static void xform(const float* V, const double* w, double* v) { for (int r = 0; r < 3; r++) v[r] = V[r] * w[0] + V[4 + r] * w[1] + V[8 + r] * w[2] + V[12 + r]; }

static int mathTest() {
    int fails = 0;
    double pos[3] = {12.5, 1.7, -40.25};
    struct { double yaw, pitch, roll, dy, dp; } cases[] = {{0, 0, 0, 2, 0}, {0, 0, 0, 0, 3}, {30, 0, 0, 2, 0}, {137, 25, 0, 1.5, -0.8}, {-80, -60, 0, -3, 2}, {250, 80, 0, 4, 4}, {10, -85, 0, 5, 1}, {45, 20, 0, 0.01, 0.02}};
    for (auto& c : cases) {
        float V[16], want[16], got[16];
        unityView(c.yaw, c.pitch, c.roll, pos, V); unityView(c.yaw + c.dy, c.pitch + c.dp, c.roll, pos, want);
        LiRotateView(V, (float)c.dy, (float)c.dp, got);
        double e = maxDiff(want, got);
        printf("  yaw %6.1f pitch %6.1f + (%5.2f, %5.2f): max |element error| %.2e %s\n", c.yaw, c.pitch, c.dy, c.dp, e, e < 2e-5 ? "OK" : "FAIL");
        if (e >= 2e-5) fails++;
    }
    {   // direction check: a point straight ahead must move LEFT when the camera turns right, UP when it looks down.
        float V[16], T[16]; unityView(30, 10, 0, pos, V);
        const double d = 3.14159265358979323846 / 180;
        double f[3] = {sin(30 * d) * cos(10 * d), -sin(10 * d), cos(30 * d) * cos(10 * d)};
        double w[3] = {pos[0] + 10 * f[0], pos[1] + 10 * f[1], pos[2] + 10 * f[2]}, v0[3], v1[3], v2[3];
        xform(V, w, v0);
        LiRotateView(V, 2, 0, T); xform(T, w, v1);
        LiRotateView(V, 0, 2, T); xform(T, w, v2);
        bool ok = fabs(v0[0]) < 1e-3 && fabs(v0[1]) < 1e-3 && v0[2] < -9.9 && v1[0] < -0.3 && fabs(v1[1]) < 5e-3 && v2[1] > 0.3 && fabs(v2[0]) < 1e-3;
        printf("  point 10 m ahead: view (%.3f,%.3f,%.3f); after 2 deg right (%.3f,%.3f,%.3f); after 2 deg down (%.3f,%.3f,%.3f) %s\n", v0[0], v0[1], v0[2], v1[0], v1[1], v1[2], v2[0], v2[1], v2[2], ok ? "OK" : "FAIL");
        if (!ok) fails++;
        // What the plugin does today: targetView = Rotate(Euler(-pitch, yaw, 0)).inverse * view, here with yaw = 2, pitch = 0.
        // Euler(0,2,0)^-1 = Ry(-2) applied in VIEW space:
        double c = cos(2 * d), s = sin(2 * d);
        double x = c * v0[0] - s * v0[2];   // Ry(-2): x' = c x - s z
        printf("  existing plugin formula, 'yaw 2 right': the same point lands at view x = %.3f (%s)\n", x, x > 0 ? "moves RIGHT = camera actually turned LEFT" : "moves left");
    }
    {   // leaning camera (roll): yaw must still be about world up
        float V[16], want[16], got[16];
        unityView(40, 15, 12, pos, V); unityView(43, 15, 12, pos, want); LiRotateView(V, 3, 0, got);
        // With roll, Y(yaw+d) X(pitch) Z(roll) is still exactly "yaw about world up", so this must match.
        double e = maxDiff(want, got);
        printf("  rolled 12 deg, yaw +3: max error %.2e %s\n", e, e < 2e-5 ? "OK" : "FAIL"); if (e >= 2e-5) fails++;
    }
    {   // LiBuildTargetView with the synthetic source: counts -> degrees, pitch clamp, magnitude clamp
        LiStart(LI_BACKEND_SYNTHETIC, nullptr);
        float V[16], want[16], got[16]; LiResult r{};
        unityView(100, 85, 0, pos, V);
        LiDebugPush(5, 5);                          // before the mark: must not count
        LiParams p{}; p.enable = 1; p.sinceQpc = LiNowQpc(); p.degPerCountX = 0.02f; p.degPerCountY = 0.02f; p.pitchDeg = 85; p.pitchMinDeg = -90; p.pitchMaxDeg = 90; p.maxDeltaDeg = 20; p.maxAgeMs = 1000;
        Sleep(1); LiDebugPush(60, 200); LiDebugPush(40, 200);     // 100 counts yaw = 2 deg; 400 counts pitch = 8 deg -> clamped to 5
        int rc = LiBuildTargetView(&p, V, got, &r);
        unityView(102, 90, 0, pos, want);
        double e = maxDiff(want, got);
        bool ok = rc == 1 && r.dx == 100 && r.dy == 400 && fabs(r.yawDeg - 2) < 1e-4 && fabs(r.pitchDeg - 5) < 1e-4 && e < 5e-5;
        printf("  BuildTargetView: rc %d counts (%d,%d) -> yaw %.3f pitch %.3f (clamped at +90), max error %.2e %s\n", rc, r.dx, r.dy, r.yawDeg, r.pitchDeg, e, ok ? "OK" : "FAIL"); if (!ok) fails++;
        p.mode = 1; p.baseCumX = 65; p.baseCumY = 205; p.pitchDeg = 0; p.maxDeltaDeg = 1;   // mode 1: 40 and 200 counts beyond base -> (0.8, 4.0) -> length clamp 1
        rc = LiBuildTargetView(&p, V, got, &r);
        double len = sqrt(r.yawDeg * r.yawDeg + r.pitchDeg * r.pitchDeg);
        ok = rc == 1 && r.dx == 40 && r.dy == 200 && fabs(len - 1) < 1e-4;
        printf("  mode 1: counts (%d,%d) -> (%.3f,%.3f), length %.4f (limit 1) %s\n", r.dx, r.dy, r.yawDeg, r.pitchDeg, len, ok ? "OK" : "FAIL"); if (!ok) fails++;
        p.maxAgeMs = 0.0001f; rc = LiBuildTargetView(&p, V, got, &r);
        ok = rc == -3 && maxDiff(V, got) == 0;
        printf("  stale mark: rc %d, output == rendered view %s\n", rc, ok ? "OK" : "FAIL"); if (!ok) fails++;
        LiStop();
    }
    printf("MATH RESULT: %s\n", fails ? "FAIL" : "PASS");
    return fails;
}

int wmain(int argc, wchar_t** argv) {
    setvbuf(stdout, nullptr, _IONBF, 0);
    if (argc < 2) { printf("usage: litest math|di|helper\n"); return 2; }
    if (!wcscmp(argv[1], L"math")) return mathTest();
    if (argc < 3 || wcscmp(argv[2], L"--inject-real-mouse")) {
        printf("The di/helper tests take the foreground and move the REAL cursor with SendInput for about 2 s.\n"
               "Only run them when nobody is using the PC: litest %ls --inject-real-mouse\n", argv[1]);
        return 2;
    }
    int backend = !wcscmp(argv[1], L"di") ? LI_BACKEND_DINPUT : LI_BACKEND_HELPER;
    wchar_t helper[MAX_PATH]; GetModuleFileNameW(nullptr, helper, MAX_PATH);
    wcscpy(wcsrchr(helper, L'\\') + 1, L"lateinput_helper.exe");

    int mouse[3]; SystemParametersInfoW(SPI_GETMOUSE, 0, mouse, 0); int speed = 0; SystemParametersInfoW(SPI_GETMOUSESPEED, 0, &speed, 0);
    printf("backend %s | pointer settings: thresholds %d/%d accel %d speed %d\n", backend == LI_BACKEND_DINPUT ? "DirectInput8" : "helper process", mouse[0], mouse[1], mouse[2], speed);
    HINSTANCE inst = GetModuleHandleW(nullptr);
    WNDCLASSW wc{}; wc.lpfnWndProc = proc; wc.hInstance = inst; wc.lpszClassName = L"LiTest"; wc.hbrBackground = (HBRUSH)(COLOR_WINDOW + 1); wc.hCursor = LoadCursor(nullptr, IDC_ARROW);
    RegisterClassW(&wc);
    g_hwnd = CreateWindowExW(WS_EX_TOPMOST, wc.lpszClassName, L"LateInput self-test (closes in 5 s)", WS_OVERLAPPED | WS_CAPTION | WS_VISIBLE, 200, 200, 420, 90, nullptr, nullptr, inst, nullptr);
    RAWINPUTDEVICE rid{1, 2, 0, g_hwnd};   // what Unity's old input manager registers: mouse, no flags
    printf("window RegisterRawInputDevices(flags 0): %d\n", RegisterRawInputDevices(&rid, 1, sizeof(rid)));
    HWND prevFg = GetForegroundWindow();
    DWORD fgThread = prevFg ? GetWindowThreadProcessId(prevFg, nullptr) : 0;
    if (fgThread) AttachThreadInput(GetCurrentThreadId(), fgThread, TRUE);
    SetForegroundWindow(g_hwnd); BringWindowToTop(g_hwnd); SetFocus(g_hwnd);
    if (fgThread) AttachThreadInput(GetCurrentThreadId(), fgThread, FALSE);
    pump(150);
    printf("test window is foreground: %d\n", GetForegroundWindow() == g_hwnd);
    POINT cur; GetCursorPos(&cur);
    dumpReg("before source");
    int fails = 0;
    if (!phase("A no source       ", false)) fails++;
    int started = LiStart(backend, helper);
    printf("LiStart -> %d\n", started);
    pump(100);
    dumpReg("after source start");
    if (!phase("B source running  ", started != 0)) fails++;
    printf("window RegisterRawInputDevices again: %d\n", RegisterRawInputDevices(&rid, 1, sizeof(rid)));
    dumpReg("after window re-registers");
    if (!phase("C after re-register", started != 0)) fails++;

    // latency of the source: time from SendInput returning to the event being readable from another thread
    if (started) {
        std::vector<double> lat;
        for (int i = 0; i < 100; i++) {
            long long x0, y0, q; unsigned long long n0, n1; LiTotals(&x0, &y0, &q, &n0);
            long long t = LiNowQpc(); inject((i & 1) ? -1 : 1, 0);
            long long dl = t + LiQpcFreq() / 50; n1 = n0;
            while (n1 == n0 && LiNowQpc() < dl) LiTotals(&x0, &y0, &q, &n1);
            if (n1 != n0) lat.push_back((LiNowQpc() - t) * 1e6 / (double)LiQpcFreq());
            pump(2);
        }
        std::sort(lat.begin(), lat.end());
        if (!lat.empty()) printf("source latency over %d injected events: median %.0f us, p95 %.0f us, max %.0f us\n", (int)lat.size(), lat[lat.size() / 2], lat[lat.size() * 95 / 100], lat.back());
        else { printf("source latency: no events seen\n"); fails++; }
    }
    LiStop();
    pump(100);
    dumpReg("after source stop");
    if (!phase("D source stopped  ", false)) fails++;
    SetCursorPos(cur.x, cur.y);
    if (prevFg) SetForegroundWindow(prevFg);
    DestroyWindow(g_hwnd);
    printf("RESULT %s: %s\n", backend == LI_BACKEND_DINPUT ? "di" : "helper", fails ? "FAIL" : "PASS");
    return fails;
}
