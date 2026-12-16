#ifndef KARINA_CAMERA_H
#define KARINA_CAMERA_H

#include <windows.h>
#include <libavutil/frame.h>
#include <SDL3/SDL.h>
#include <stdlib.h>
#include <string.h>
#include "util/log.h"

// Windows OBS Virtual Camera input ABI (win-dshow/shared-memory-queue.h).
// A scrcpy process owns just one camera. Only the decoder thread publishes.
struct karina_camera {
    HANDLE mapping;
    BYTE *data;
    DWORD width, height, stride, index;
    bool attempted;
};

static void
karina_camera_close(struct karina_camera *cam) {
    if (cam->data) {
        InterlockedExchange((LONG *) (cam->data + 8), 3);
        UnmapViewOfFile(cam->data);
    }
    if (cam->mapping) CloseHandle(cam->mapping);
    *cam = (struct karina_camera) {0};
}

static bool
karina_camera_start(struct karina_camera *cam, const wchar_t *name, int w, int h) {
    if (w <= 0 || h <= 0 || w > 4096 || h > 4096 || ((w | h) & 1)) return false;
    DWORD stride = (w * h * 3 / 2 + 32 + 31) & ~31u;
    DWORD bytes = 96 + 3 * stride;
    HANDLE map = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, bytes, name);
    if (!map) return false;
    if (GetLastError() == ERROR_ALREADY_EXISTS) {
        CloseHandle(map); // Never attach a second writer to OBS or another Karina session.
        return false;
    }
    BYTE *base = MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, bytes);
    if (!base) { CloseHandle(map); return false; }
    cam->mapping = map;
    cam->data = base;
    cam->width = w;
    cam->height = h;
    cam->stride = stride;
    DWORD *header = (DWORD *) base;
    header[2] = 1;
    for (int i = 0; i < 3; i++) header[3 + i] = 96 + i * stride;
    header[7] = w;
    header[8] = h;
    *(uint64_t *)(base + 40) = 10000000 / 30;
    return true;
}

static void
karina_camera_frame(struct karina_camera *cam, const AVFrame *frame) {
    if (!cam->data || frame->width != (int)cam->width || frame->height != (int)cam->height) return;
    DWORD w = cam->width, h = cam->height;
    DWORD sequence = ++cam->index;
    BYTE *slot = cam->data + 96 + (sequence % 3) * cam->stride;
    InterlockedExchange((LONG *)cam->data, sequence);
    *(uint64_t *)slot = SDL_GetTicksNS();
    BYTE *dest = slot + 32;
    for (int y = 0; y < (int) h; y++, dest += w)
        memcpy(dest, frame->data[0] + y * frame->linesize[0], w);
    for (int y = 0; y < (int) h / 2; y++, dest += w) {
        const BYTE *u = frame->data[1] + y * frame->linesize[1];
        const BYTE *v = frame->data[2] + y * frame->linesize[2];
        for (DWORD x = 0; x < w / 2; x++) {
            dest[x * 2] = u[x];
            dest[x * 2 + 1] = v[x];
        }
    }
    InterlockedExchange((LONG *)(cam->data + 4), sequence);
    InterlockedExchange((LONG *)(cam->data + 8), 2);
}

static struct karina_camera karina_webcam;

static void
karina_camera_push(const AVFrame *frame) {
    if (!karina_webcam.attempted) {
        karina_webcam.attempted = true;
        const char *enabled = getenv("KARINA_OBS_CAMERA");
        if (!enabled || strcmp(enabled, "1")) {
            LOGI("KARINA_CAM preview");
        } else if (frame->format == AV_PIX_FMT_YUV420P &&
                   karina_camera_start(&karina_webcam, L"OBSVirtualCamVideo", frame->width, frame->height)) {
            LOGI("KARINA_CAM live");
        } else {
            LOGW("KARINA_CAM unavailable");
        }
    }
    if (frame->format == AV_PIX_FMT_YUV420P) karina_camera_frame(&karina_webcam, frame);
}
#endif
