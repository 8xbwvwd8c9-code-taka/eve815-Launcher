#include <windows.h>
#include <stdint.h>

#ifndef CAMERA_TEST
static const uintptr_t VA_HANDLE_MOVE = 0x00A1AC80;
static const uintptr_t VA_SELF_PLAYER = 0x015D5660;
static const uintptr_t VA_DIR_DELTA   = 0x015D5758;
static const uintptr_t VA_CAM_RECT    = 0x015D5918;
static const uintptr_t VA_VIEW_CENTER = 0x015DDA00;
static const uintptr_t VA_CAM_BASE    = 0x015DDA38;
static const uintptr_t VA_CAM_OFFSET  = 0x015DDA40;
static const uintptr_t VA_SCHED_TIMER = 0x00AF8D40;
static const uintptr_t VA_SPRITE_TABLE = 0x015D5678;
#endif

static const int32_t kHeadX[8] = {  0,  1,  1,  1,  0, -1, -1, -1 };
static const int32_t kHeadY[8] = { -1, -1,  0,  1,  1,  1,  0, -1 };

typedef void (__cdecl *HandleMoveFn)(uint8_t* pkt);
typedef void (__cdecl *TimerCbFn)(void* arg);
typedef void (__cdecl *SchedTimerFn)(uint32_t delayMs, TimerCbFn cb, void* arg);

static HandleMoveFn g_orig = NULL;
#ifndef CAMERA_TEST
static uint8_t* g_tramp = NULL;
#endif
static int g_timerActive = 0;

static DWORD   g_lastStepTick = 0;
static DWORD   g_animStartTick = 0;
static int32_t g_avgStepMs = 300;
static uint8_t g_curHd = 0;
static int     g_viewFlipped = 1;
static int32_t g_halfX = 0;
static int32_t g_halfY = 0;

#include "Camera.hpp"
static camera::Track axis = {};
static uintptr_t stepId = 0;
static int animationLength(const unsigned char* player){
    int gfx=*(const int16_t*)(player+0x0a);
    int action=(int8_t)player[0x62];
    if(gfx<0 || action<0 || action>=121)return 0;
    auto table=*(const unsigned char* const*)VA_SPRITE_TABLE;
    if(!table)return 0;
    int n=table[gfx*0x3c8+action*8+1];
    return n;
}
static void FlushPendingViewFlip() {
    if (!g_viewFlipped) {
        int32_t* view = (int32_t*)VA_VIEW_CENTER;
        view[0] += kHeadX[g_curHd] * 2;
        view[1] += kHeadY[g_curHd];
        g_viewFlipped = 1;
    }
}

static void __cdecl MainThreadSeamlessTick(void* arg) {
    (void)arg;
    __try {
        if (reinterpret_cast<uintptr_t>(arg) != stepId) return;
        int32_t* cam  = (int32_t*)VA_CAM_OFFSET;
        int32_t* base = (int32_t*)VA_CAM_BASE;
        int32_t* rect = (int32_t*)VA_CAM_RECT;

        DWORD elapsed = GetTickCount() - g_animStartTick;
        int32_t dur = g_avgStepMs;
        if (dur < 120) dur = 120;
        int32_t halfDur = dur / 2;

        if ((int32_t)elapsed >= dur) {
            FlushPendingViewFlip();
            cam[0] = base[0];
            cam[1] = base[1];
            g_timerActive = 0;
            return;
        }

        if (static_cast<int32_t>(elapsed) >= halfDur) FlushPendingViewFlip();
        const int dx = camera::offset(g_halfX, elapsed, dur);
        const int dy = camera::offset(g_halfY, elapsed, dur);
        cam[0] = camera::horizontalPixel(base[0], dx, rect[0], rect[2], axis);
        cam[1] = camera::verticalPixel(base[1], dy, rect[1], rect[3], axis);
        ((SchedTimerFn)VA_SCHED_TIMER)(16, MainThreadSeamlessTick, reinterpret_cast<void*>(stepId));
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        g_timerActive = 0;
    }
}

static void __cdecl HookedHandleMove(uint8_t* pkt) {
    if (g_orig) g_orig(pkt);
    if (!pkt) return;
    __try {
        uint32_t selfPtr = *(volatile uint32_t*)VA_SELF_PLAYER;
        if (selfPtr < 0x10000) return;
        uint32_t selfObjId = *(uint32_t*)(selfPtr + 4);
        uint32_t pktObjId  = *(uint32_t*)(pkt + 1);
        if (selfObjId && pktObjId == selfObjId) {
            ++stepId;
            g_timerActive = 0;
            FlushPendingViewFlip();

            DWORD now = GetTickCount();
            if (g_lastStepTick != 0) {
                DWORD dt = now - g_lastStepTick;
                g_avgStepMs = camera::estimate(g_avgStepMs, dt);
            }
            g_lastStepTick = now;

            uint8_t hd = pkt[9] & 7;
            g_curHd = hd;
            g_viewFlipped = 0;

            g_halfX = *(int32_t*)(VA_DIR_DELTA + hd * 8) * 2;
            g_halfY = *(int32_t*)(VA_DIR_DELTA + hd * 8 + 4) * 2;
            const int frames = (hd & 1) ? animationLength((const unsigned char*)selfPtr) : 0;
            axis = camera::track(hd, frames, g_halfX / 2, g_halfY / 2);

            int32_t* cam  = (int32_t*)VA_CAM_OFFSET;
            int32_t* base = (int32_t*)VA_CAM_BASE;
            cam[0] = base[0];
            cam[1] = base[1];
            g_animStartTick = now;

            if (!g_timerActive) {
                g_timerActive = 1;
                ((SchedTimerFn)VA_SCHED_TIMER)(16, MainThreadSeamlessTick, reinterpret_cast<void*>(stepId));
            }
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {}
}

#ifndef CAMERA_TEST
static DWORD WINAPI InstallThread(LPVOID) {
    const uint8_t expect[6] = { 0x55, 0x8B, 0xEC, 0x83, 0xEC, 0x2C };
    uint8_t* target = (uint8_t*)VA_HANDLE_MOVE;
    bool ready = false;
    for (int i = 0; i < 600; ++i) {
        __try {
            if (memcmp(target, expect, sizeof(expect)) == 0) {
                ready = true;
                break;
            }
        } __except (EXCEPTION_EXECUTE_HANDLER) {}
        Sleep(50);
    }
    if (!ready) {
        return 1;
    }
    g_tramp = (uint8_t*)VirtualAlloc(NULL, 32, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!g_tramp) return 1;
    memcpy(g_tramp, target, 6);
    g_tramp[6] = 0xE9;
    *(int32_t*)(g_tramp + 7) = (int32_t)((VA_HANDLE_MOVE + 6) - ((uintptr_t)g_tramp + 11));
    g_orig = (HandleMoveFn)g_tramp;

    DWORD oldProt = 0;
    if (!VirtualProtect(target, 6, PAGE_EXECUTE_READWRITE, &oldProt)) {
        return 1;
    }
    target[0] = 0xE9;
    *(int32_t*)(target + 1) = (int32_t)((uintptr_t)HookedHandleMove - (VA_HANDLE_MOVE + 5));
    target[5] = 0x90;
    VirtualProtect(target, 6, oldProt, &oldProt);
    FlushInstructionCache(GetCurrentProcess(), target, 6);
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE hInst, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(hInst);
        CreateThread(NULL, 0, InstallThread, NULL, 0, NULL);
    }
    return TRUE;
}
#endif