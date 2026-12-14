// lateinput_helper.exe <parentPid>: reads raw mouse input in ITS OWN process (raw-input registration
// is per process, so the game's own registration is untouched) and writes running totals with QPC
// stamps into the ring that the parent created. Exits when the parent exits or signals stop.
#include <windows.h>
#include <cstdlib>
#include <cwchar>
#include "lateinput.h"

static li::Ring* g_ring;

static LRESULT CALLBACK proc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == WM_INPUT) {
        LARGE_INTEGER t; QueryPerformanceCounter(&t);
        RAWINPUT ri; UINT sz = sizeof(ri);
        if (GetRawInputData((HRAWINPUT)l, RID_INPUT, &ri, &sz, sizeof(RAWINPUTHEADER)) != (UINT)-1 && ri.header.dwType == RIM_TYPEMOUSE &&
            !(ri.data.mouse.usFlags & MOUSE_MOVE_ABSOLUTE) && (ri.data.mouse.lLastX || ri.data.mouse.lLastY))
            li::push(g_ring, t.QuadPart, ri.data.mouse.lLastX, ri.data.mouse.lLastY);
    }
    return DefWindowProcW(h, m, w, l);
}

int WINAPI wWinMain(HINSTANCE inst, HINSTANCE, PWSTR cmd, int) {
    DWORD pid = wcstoul(cmd, nullptr, 10);
    if (!pid) return 2;
    wchar_t name[64], evt[64];
    swprintf(name, 64, L"Local\\LateInputRing_%lu", pid); swprintf(evt, 64, L"Local\\LateInputStop_%lu", pid);
    HANDLE parent = OpenProcess(SYNCHRONIZE, FALSE, pid);
    HANDLE map = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, name);
    HANDLE stop = OpenEventW(SYNCHRONIZE, FALSE, evt);
    g_ring = map ? (li::Ring*)MapViewOfFile(map, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(li::Ring)) : nullptr;
    if (!parent || !stop || !g_ring || g_ring->magic != li::kMagic) return 3;
    WNDCLASSW wc{}; wc.lpfnWndProc = proc; wc.hInstance = inst; wc.lpszClassName = L"LateInputHelper";
    RegisterClassW(&wc);
    HWND hwnd = CreateWindowExW(0, wc.lpszClassName, L"", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, inst, nullptr);
    RAWINPUTDEVICE rid{1, 2, RIDEV_INPUTSINK, hwnd};
    if (!hwnd || !RegisterRawInputDevices(&rid, 1, sizeof(rid))) return 4;
    SetPriorityClass(GetCurrentProcess(), HIGH_PRIORITY_CLASS);
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_TIME_CRITICAL);
    g_ring->writerReady = 1;
    HANDLE hs[2] = {parent, stop};
    for (;;) {
        DWORD w = MsgWaitForMultipleObjects(2, hs, FALSE, INFINITE, QS_ALLINPUT);
        if (w == WAIT_OBJECT_0 || w == WAIT_OBJECT_0 + 1 || w == WAIT_FAILED) break;
        MSG msg; while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&msg);
    }
    return 0;
}
