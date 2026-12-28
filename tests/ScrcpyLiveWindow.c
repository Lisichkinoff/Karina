// Send native move/resize messages while the scrcpy SDL event loop is suspended.
#include <stdio.h>
#include <string.h>
#include <SDL3/SDL.h>
#define SDL_MAIN_HANDLED
#include <SDL3/SDL_main.h>
#include <libavcodec/avcodec.h>
#include "screen.h"
#include "mouse_sdk.h"
#include "karina-audio.h"
#include "karina-camera.h"
#include "karina-video.h"
#include "util/log.h"
#include "sdl_hints.h"
#include "scrcpy-recording.h"
#include "trait/packet_sink.h"
#include "trait/packet_source.h"
#define COBJMACROS
#include <d3d11.h>
#include <windows.h>

static int
exercise_modal_loop(struct sc_screen *screen, AVFrame *frame, HWND hwnd,
                    bool resize) {
    RECT original;
    if (!GetWindowRect(hwnd, &original)) return -1;
    int64_t before = screen->frame->pts < 0 ? 0 : screen->frame->pts;
    SendMessageW(hwnd, WM_ENTERSIZEMOVE, 0, 0);
    for (int sample = 1; sample <= 30; ++sample) {
        if (av_frame_make_writable(frame) < 0) return -1;
        for (int y = 0; y < frame->height; ++y)
            memset(frame->data[0] + y * frame->linesize[0], sample * 4 + 16, frame->width);
        for (int plane = 1; plane <= 2; ++plane)
            for (int y = 0; y < frame->height / 2; ++y)
                memset(frame->data[plane] + y * frame->linesize[plane], 128, frame->width / 2);
        ++frame->pts;
        screen->frame_sink.ops->push(&screen->frame_sink, frame);
        SDL_Delay(18);
        if (sample <= 20) {
            SetWindowPos(hwnd, NULL, original.left + (resize ? 0 : sample), original.top,
                         original.right - original.left + (resize ? sample : 0),
                         original.bottom - original.top, SWP_NOACTIVATE | SWP_NOZORDER);
        }
        // The system's sizing loop still dispatches Win32 messages, including
        // SDL's WM_TIMER, but does not consume from SDL_WaitEvent.
        MSG message;
        while (PeekMessageW(&message, hwnd, 0, 0, PM_REMOVE))
            DispatchMessageW(&message);
    }
    int64_t after = screen->frame->pts < 0 ? 0 : screen->frame->pts;
    SendMessageW(hwnd, WM_EXITSIZEMOVE, 0, 0);
    return (int)(after - before);
}

static bool
toggle_fullscreen_from_toolbar(struct sc_screen *screen, HWND hwnd,
                               bool expected) {
    UINT message = RegisterWindowMessageW(L"Karina.Scrcpy.ToggleFullscreen");
    if (!message || !PostMessageW(hwnd, message, 0, 0)) return false;
    Uint64 deadline = SDL_GetTicks() + 1500;
    do {
        SDL_Event event;
        while (SDL_PollEvent(&event)) sc_screen_handle_event(screen, &event);
        bool fullscreen = (SDL_GetWindowFlags(screen->window) & SDL_WINDOW_FULLSCREEN) != 0;
        if (fullscreen == expected) return true;
        SDL_Delay(10);
    } while (SDL_GetTicks() < deadline);
    return false;
}

static bool
window_is_pinned(struct sc_screen *screen, HWND hwnd, bool expected) {
    bool sdl_pinned = (SDL_GetWindowFlags(screen->window) & SDL_WINDOW_ALWAYS_ON_TOP) != 0;
    bool hwnd_pinned = (GetWindowLongPtrW(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
    return sdl_pinned == expected && hwnd_pinned == expected;
}

static bool
set_pinned_from_toolbar(struct sc_screen *screen, HWND hwnd, bool expected) {
    UINT message = RegisterWindowMessageW(L"Karina.Scrcpy.SetAlwaysOnTop");
    if (!message || !PostMessageW(hwnd, message, expected, 0)) return false;
    Uint64 deadline = SDL_GetTicks() + 1500;
    do {
        SDL_Event event;
        while (SDL_PollEvent(&event)) sc_screen_handle_event(screen, &event);
        if (window_is_pinned(screen, hwnd, expected)) return true;
        SDL_Delay(10);
    } while (SDL_GetTicks() < deadline);
    return false;
}

static bool
change_privacy_from_toolbar(struct sc_screen *screen, HWND hwnd, bool expected) {
    UINT message = RegisterWindowMessageW(L"Karina.Scrcpy.SetPrivacy");
    if (!message || !PostMessageW(hwnd, message, expected, 0)) return false;
    Uint64 deadline = SDL_GetTicks() + 1500;
    do {
        SDL_Event event;
        while (SDL_PollEvent(&event)) sc_screen_handle_event(screen, &event);
        if (screen->privacy_paused == expected
                && atomic_load(karina_recording_privacy_flag(screen->karina_recording)) == expected) return true;
        SDL_Delay(10);
    } while (SDL_GetTicks() < deadline);
    return false;
}

static void
controller_ended(struct sc_controller *controller, bool error, void *userdata) {
    (void) controller;
    (void) error;
    (void) userdata;
}

static bool
exercise_mouse_backlog(void) {
    static const struct sc_controller_callbacks callbacks = {
        .on_ended = controller_ended,
    };
    struct sc_controller controller;
    if (!sc_controller_init(&controller, SC_SOCKET_NONE, &callbacks, NULL))
        return false;
    // Block the consumer just as a slow transport would. Exercise both
    // the SDK mouse path and a full queue with no motion to merge.
    struct sc_mouse_sdk mouse;
    sc_mouse_sdk_init(&mouse, &controller, true);
    struct sc_mouse_processor *mp = &mouse.mouse_processor;
    struct sc_mouse_motion_event move = {.pointer_id = SC_POINTER_ID_MOUSE};
    struct sc_mouse_click_event click = {
        .pointer_id = SC_POINTER_ID_MOUSE, .button = SC_MOUSE_BUTTON_LEFT,
        .action = SC_ACTION_DOWN, .buttons_state = SC_MOUSE_BUTTON_LEFT,
    };
    for (int i = 0; i < 80; ++i) {
        move.position.point.x = i;
        mp->ops->process_mouse_motion(mp, &move);
    }
    mp->ops->process_mouse_click(mp, &click);
    move.buttons_state = SC_MOUSE_BUTTON_LEFT;
    for (int i = 0; i < 80; ++i) {
        move.position.point.x = i;
        mp->ops->process_mouse_motion(mp, &move);
    }
    click.action = SC_ACTION_UP;
    click.buttons_state = 0;
    mp->ops->process_mouse_click(mp, &click);
    size_t pending = sc_vecdeque_size(&controller.queue);
    int downs = 0, ups = 0, last_drag = -1;
    bool ordered = true;
    while (!sc_vecdeque_is_empty(&controller.queue)) {
        struct sc_control_msg msg = sc_vecdeque_pop(&controller.queue);
        switch (msg.inject_touch_event.action) {
            case AMOTION_EVENT_ACTION_DOWN: ++downs; break;
            case AMOTION_EVENT_ACTION_MOVE:
                ordered &= downs == 1 && !ups;
                last_drag = msg.inject_touch_event.position.point.x;
                break;
            case AMOTION_EVENT_ACTION_UP: ++ups; break;
            default: ordered &= !downs && !ups; break;
        }
    }
    for (int i = 0; i < 40; ++i) {
        click.action = SC_ACTION_DOWN;
        click.buttons_state = SC_MOUSE_BUTTON_LEFT;
        mp->ops->process_mouse_click(mp, &click);
        click.action = SC_ACTION_UP;
        click.buttons_state = 0;
        mp->ops->process_mouse_click(mp, &click);
    }
    size_t edges = sc_vecdeque_size(&controller.queue);
    for (size_t i = 0; i < edges; ++i) {
        struct sc_control_msg msg = sc_vecdeque_pop(&controller.queue);
        ordered &= msg.inject_touch_event.action ==
            (i % 2 ? AMOTION_EVENT_ACTION_UP : AMOTION_EVENT_ACTION_DOWN);
    }
    printf("Mouse backlog: pending=%zu, down=%d, up=%d, last_drag=%d, click edges=%zu/80\n",
           pending, downs, ups, last_drag, edges);
    sc_controller_destroy(&controller);
    return ordered && pending <= 8 && downs == 1 && ups == 1
        && last_drag == 79 && edges == 80;
}

static bool
turn_screen_off_twice(struct sc_screen *screen, HWND hwnd) {
    static const struct sc_controller_callbacks callbacks = {
        .on_ended = controller_ended,
    };
    struct sc_controller controller;
    if (!sc_controller_init(&controller, SC_SOCKET_NONE, &callbacks, NULL))
        return false;
    screen->im.controller = &controller;

    UINT message = RegisterWindowMessageW(L"Karina.Scrcpy.TurnScreenOff");
    bool ok = message && PostMessageW(hwnd, message, 0, 0)
                      && PostMessageW(hwnd, message, 0, 0);
    SDL_Event event;
    while (SDL_PollEvent(&event)) sc_screen_handle_event(screen, &event);
    ok = ok && sc_vecdeque_size(&controller.queue) == 2;
    for (unsigned i = 0; ok && i < 2; ++i) {
        struct sc_control_msg request = sc_vecdeque_pop(&controller.queue);
        ok = request.type == SC_CONTROL_MSG_TYPE_SET_DISPLAY_POWER
          && !request.set_display_power.on;
        sc_control_msg_destroy(&request);
    }

    UINT rate = RegisterWindowMessageW(L"Karina.Scrcpy.Rate");
    ok = ok && rate && PostMessageW(hwnd, rate, 23, -1) && PostMessageW(hwnd, rate, 16, 5);
    while (SDL_PollEvent(&event)) sc_screen_handle_event(screen, &event);
    ok = ok && sc_vecdeque_size(&controller.queue) == 2;
    for (unsigned i = 0; ok && i < 2; ++i) {
        struct sc_control_msg request = sc_vecdeque_pop(&controller.queue);
        uint8_t bytes[3];
        ok = request.type == SC_CONTROL_MSG_TYPE_KARINA_RATE
            && sc_control_msg_serialize(&request, bytes) == 3 && bytes[0] == 190
            && bytes[1] == (i ? 16 : 23) && bytes[2] == (i ? 5 : 255);
        sc_control_msg_destroy(&request);
    }
    struct sc_key_processor keyboard = {.hid = true};
    extern struct sc_control_msg karina_layout_map(HKL layout);
    HKL installed[64];
    int count = GetKeyboardLayoutList(64, installed);
    ok = ok && count > 0;
    for (int i = 0; ok && i < count; ++i) {
        struct sc_control_msg map = karina_layout_map(installed[i]);
        uint8_t bytes[73];
        ok = map.type == SC_CONTROL_MSG_TYPE_KARINA_LAYOUT
            && sc_control_msg_serialize(&map, bytes) == sizeof(bytes) && bytes[0] == 191;
        if ((uintptr_t) installed[i] == 0x04190419) {
            ok = ok && map.karina_layout[0] == 0x0444 && map.karina_layout[5] == 0x0430;
        }
        printf("Layout %04x, A/F positions: %04x %04x, packet: %s\n",
               LOWORD(installed[i]), map.karina_layout[0], map.karina_layout[5], ok ? "PASS" : "FAIL");
    }
    screen->im.kp = &keyboard;
    UINT sync = RegisterWindowMessageW(L"Karina.Scrcpy.SyncKeyboard");
    ok = ok && sync && PostMessageW(hwnd, sync, 1, 0);
    while (SDL_PollEvent(&event)) sc_screen_handle_event(screen, &event);
    SDL_Event changed = {.type = SDL_EVENT_KEYMAP_CHANGED};
    sc_screen_handle_event(screen, &changed);
    if (SDL_GetKeyboardFocus() == screen->window) {
        ok = ok && sc_vecdeque_size(&controller.queue) == 1;
        if (ok) {
            struct sc_control_msg request = sc_vecdeque_pop(&controller.queue);
            uint8_t bytes[73];
            ok = request.type == SC_CONTROL_MSG_TYPE_KARINA_LAYOUT
                && sc_control_msg_serialize(&request, bytes) == sizeof(bytes)
                && bytes[0] == 191 && (bytes[1] || bytes[2]);
            sc_control_msg_destroy(&request);
            printf("Focused keyboard sends one Windows layout: %s\n", ok ? "PASS" : "FAIL");
        }
    }
    PostMessageW(hwnd, sync, 0, 0);
    while (SDL_PollEvent(&event)) sc_screen_handle_event(screen, &event);
    ok = ok && sc_vecdeque_size(&controller.queue) == 1;
    if (ok) {
        struct sc_control_msg cancel = sc_vecdeque_pop(&controller.queue);
        ok = cancel.type == SC_CONTROL_MSG_TYPE_KARINA_LAYOUT && !cancel.karina_layout[0];
    }
    changed.type = SDL_EVENT_WINDOW_FOCUS_GAINED;
    sc_screen_handle_event(screen, &changed);
    ok = ok && !sc_vecdeque_size(&controller.queue);
    screen->im.kp = NULL;
    screen->im.controller = NULL;
    sc_controller_destroy(&controller);
    return ok;
}

static bool
exercise_privacy(struct sc_screen *screen, AVFrame *frame, HWND hwnd) {
    wchar_t event_name[64];
    swprintf(event_name, 64, L"Local\\Karina.Privacy.Fixture.%lu", GetCurrentProcessId());
    HANDLE toggle = CreateEventW(NULL, FALSE, FALSE, event_name);
    if (!toggle) return false;
    SetEnvironmentVariableW(L"KARINA_RECORD_EVENT", event_name);
    SetEnvironmentVariableW(L"KARINA_RECORD_PREFIX", L"karina-preview-test");
    struct sc_packet_source video;
    sc_packet_source_init(&video);
    screen->karina_recording = karina_recording_create(&video, NULL);
    bool ok = screen->karina_recording
           && change_privacy_from_toolbar(screen, hwnd, true)
           && exercise_modal_loop(screen, frame, hwnd, true) >= 25
           && screen->privacy_paused
           && change_privacy_from_toolbar(screen, hwnd, false);
    karina_recording_destroy(screen->karina_recording);
    screen->karina_recording = NULL;
    CloseHandle(toggle);
    return ok;
}

static bool
read_rendered_pixel(SDL_Renderer *renderer, SDL_Texture *texture, Uint8 rgba[4]) {
    if (!SDL_RenderTexture(renderer, texture, NULL, NULL)) return false;
    SDL_Rect rect = {20, 20, 1, 1};
    SDL_Surface *surface = SDL_RenderReadPixels(renderer, &rect);
    if (!surface) return false;
    bool ok = SDL_ReadSurfacePixel(surface, 0, 0, &rgba[0], &rgba[1], &rgba[2], &rgba[3]);
    SDL_DestroySurface(surface);
    return ok && SDL_RenderPresent(renderer);
}

static bool
exercise_picture(SDL_Renderer *renderer) {
    char name[96];
    snprintf(name, sizeof(name), "Local\\Karina.Picture.Test.%lu", GetCurrentProcessId());
    HANDLE map = CreateFileMappingA(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, 28, name);
    if (!map) return false;
    LONG *v = MapViewOfFile(map, FILE_MAP_WRITE, 0, 0, 28);
    if (!v) { CloseHandle(map); return false; }
    karina_video_destroy();
    SDL_setenv_unsafe("KARINA_PICTURE", name, 1);
    v[1] = v[2] = v[4] = 100;
    bool ok = true;
    for (int i = 0; i < 4 && ok; ++i) {
        v[0] = i == 1 || i == 2 ? 25 : 0;
        v[6] = i == 2;
        if (i == 3) v[2] = 0;
        SDL_SetRenderDrawColor(renderer, 100, 50, 20, 255);
        SDL_RenderClear(renderer);
        SDL_FRect area = {0, 0, 40, 40};
        SDL_RenderFillRect(renderer, &area);
        karina_filter(renderer, area);
        SDL_Rect rect = {20, 20, 30, 1};
        SDL_Surface *surface = SDL_RenderReadPixels(renderer, &rect);
        Uint8 r,g,b,a,outside;
        ok = surface && SDL_ReadSurfacePixel(surface, 29, 0, &outside, &g, &b, &a)
             && outside == 100 && SDL_ReadSurfacePixel(surface, 0, 0, &r, &g, &b, &a)
             && (i == 3 ? r == g && g == b : i == 1 ? r > 160 && r < 166 : r == 100);
        if (surface) SDL_DestroySurface(surface);
        SDL_RenderPresent(renderer);
    }
    karina_video_destroy();
    SDL_unsetenv_unsafe("KARINA_PICTURE");
    UnmapViewOfFile(v);
    CloseHandle(map);
    printf("D3D11 color, bypass and borders: %s\n", ok ? "PASS" : "FAIL");
    return ok;
}

static bool
upload_software_frame(struct sc_texture *tex, const AVFrame *frame, bool direct) {
    if (direct) return sc_texture_update(tex, frame);
    return SDL_UpdateYUVTexture(sc_texture_get(tex), NULL,
                                frame->data[0], frame->linesize[0],
                                frame->data[1], frame->linesize[1],
                                frame->data[2], frame->linesize[2]);
}

static double
measure_upload(SDL_Renderer *renderer, struct sc_texture *tex,
               const AVFrame *frame, bool direct) {
    const unsigned samples = 24;
    Uint64 elapsed = 0;
    for (unsigned i = 0; i < samples; ++i) {
        Uint64 start = SDL_GetPerformanceCounter();
        if (!upload_software_frame(tex, frame, direct)) return -1;
        elapsed += SDL_GetPerformanceCounter() - start;
        if (!SDL_RenderTexture(renderer, sc_texture_get(tex), NULL, NULL)
                || !SDL_RenderPresent(renderer)) return -1;
    }
    return elapsed * 1000.0 / SDL_GetPerformanceFrequency() / samples;
}

static bool
exercise_software_upload(SDL_Renderer *renderer, int width, int height) {
    struct sc_texture tex;
    if (!sc_texture_init(&tex, renderer, false, SC_HWDEC_MODE_DISABLED)) return false;
    AVFrame *frame = av_frame_alloc();
    bool ok = false;
    if (!frame) goto done;
    frame->width = width;
    frame->height = height;
    frame->format = AV_PIX_FMT_YUV420P;
    frame->colorspace = AVCOL_SPC_BT709;
    frame->color_range = AVCOL_RANGE_MPEG;
    if (av_frame_get_buffer(frame, 0) < 0) goto done;
    memset(frame->data[0], 82, frame->linesize[0] * frame->height);
    memset(frame->data[1], 90, frame->linesize[1] * (frame->height / 2));
    memset(frame->data[2], 235, frame->linesize[2] * (frame->height / 2));

    Uint8 direct[4], reference[4];
    if (!upload_software_frame(&tex, frame, true)
            || !read_rendered_pixel(renderer, sc_texture_get(&tex), direct)
            || !upload_software_frame(&tex, frame, false)
            || !read_rendered_pixel(renderer, sc_texture_get(&tex), reference)
            || memcmp(direct, reference, sizeof(direct)) != 0) goto done;

    double staging_ms = measure_upload(renderer, &tex, frame, false);
    double direct_ms = measure_upload(renderer, &tex, frame, true);
    printf("%dx%d software upload on this PC: SDL staging %.3f ms, selected path %.3f ms per frame\n",
           width, height, staging_ms, direct_ms);
    ok = staging_ms >= 0 && direct_ms >= 0;

done:
    av_frame_free(&frame);
    sc_texture_destroy(&tex);
    return ok;
}

static bool
exercise_d3d11va_textures(SDL_Renderer *renderer, UINT width, UINT height) {
    ID3D11Device *device = SDL_GetPointerProperty(SDL_GetRendererProperties(renderer),
                             SDL_PROP_RENDERER_D3D11_DEVICE_POINTER, NULL);
    if (!device) {
        puts("Hardware texture test skipped (no D3D11 device)");
        return true;
    }
    D3D11_TEXTURE2D_DESC desc = {
        .Width = width, .Height = height, .MipLevels = 1, .ArraySize = 1,
        .Format = DXGI_FORMAT_NV12, .SampleDesc = {1, 0}, .Usage = D3D11_USAGE_DEFAULT,
    };
    unsigned char *pixels = SDL_malloc(width * height * 3 / 2);
    if (!pixels) return false;
    memset(pixels, 82, width * height);
    memset(pixels + width * height, 128, width * height / 2);
    D3D11_SUBRESOURCE_DATA source = {.pSysMem = pixels, .SysMemPitch = width};
    ID3D11Texture2D *surface = NULL;
    HRESULT result = ID3D11Device_CreateTexture2D(device, &desc, &source, &surface);
    if (FAILED(result)) {
        SDL_free(pixels);
        puts("Hardware texture test skipped (NV12 surface unavailable)");
        return true;
    }

    struct sc_texture tex;
    bool initialized = sc_texture_init(&tex, renderer, false, SC_HWDEC_MODE_D3D11VA);
    AVBufferRef *metadata = av_buffer_allocz(sizeof(AVHWFramesContext));
    bool ok = false;
    if (initialized && metadata) {
        AVHWFramesContext *frames = (AVHWFramesContext *) metadata->data;
        frames->width = width;
        frames->height = height;
        frames->sw_format = AV_PIX_FMT_NV12;
        AVFrame frame = {
            .width = width, .height = height, .format = AV_PIX_FMT_D3D11,
            .colorspace = AVCOL_SPC_BT709, .color_range = AVCOL_RANGE_MPEG,
            .data = {(uint8_t *) surface}, .hw_frames_ctx = metadata,
        };
        Uint8 first[4], second[4], third[4];
        if (sc_texture_update(&tex, &frame)) {
            SDL_Texture *previous = sc_texture_get(&tex);
            // Change the source luminance. Rotation must present the newest
            // image immediately, including when reusing the first texture.
            ID3D11DeviceContext *ctx = NULL;
            ID3D11Device_GetImmediateContext(device, &ctx);
            memset(pixels, 200, width * height);
            ID3D11DeviceContext_UpdateSubresource(ctx, (ID3D11Resource *) surface,
                                                  0, NULL, pixels, width, 0);
            ID3D11DeviceContext_Release(ctx);
            ok = read_rendered_pixel(renderer, previous, first)
              && sc_texture_update(&tex, &frame)
              && sc_texture_get(&tex) != previous
              && read_rendered_pixel(renderer, sc_texture_get(&tex), second)
              && second[0] > first[0] + 50
              && sc_texture_update(&tex, &frame)
              && sc_texture_get(&tex) == previous
              && read_rendered_pixel(renderer, previous, third)
              && memcmp(second, third, sizeof(second)) == 0;
        }
    }
    av_buffer_unref(&metadata);
    if (initialized) sc_texture_destroy(&tex);
    ID3D11Texture2D_Release(surface);
    SDL_free(pixels);
    printf("%ux%u hardware texture rotation: %s\n", width, height, ok ? "PASS" : "FAIL");
    return ok;
}

int
main(void) {
    SDL_SetMainReady();
    sc_log_configure();
    sc_set_log_level(SC_LOG_LEVEL_INFO);
    if (!exercise_mouse_backlog()) return 1;
    struct karina_camera cam = {0}, other = {0};
    wchar_t test_camera[80];
    swprintf(test_camera, 80, L"Local\\Karina.Camera.Test.%lu", GetCurrentProcessId());
    if (!karina_camera_start(&cam, test_camera, 4, 2) ||
        karina_camera_start(&other, test_camera, 4, 2)) return 1;
    BYTE y[] = {1,2,3,4,0,5,6,7,8,0}, u[] = {9,11}, v[] = {10,12};
    AVFrame picture = {.width=4,.height=2,.format=AV_PIX_FMT_YUV420P,
                       .linesize={5,2,2},.data={y,u,v}};
    for (int i = 0; i < 5; i++) karina_camera_frame(&cam, &picture);
    DWORD *header = (DWORD *) cam.data;
    if (header[1] != 5 || header[2] != 2 || header[7] != 4 || header[8] != 2) return 1;
    for (int i = 0; i < 12; i++)
        if (cam.data[header[3 + header[1] % 3] + 32 + i] != i + 1) return 1;
    karina_camera_close(&cam);
    puts("PASS Camera NV12 planes, padded rows, frame rotation and exclusive output");
    struct karina_audio audio = {70, 200, 120, 0};
    if (karina_audio_update(&audio, 48000, 480) != 140) return 1;
    for (int i = 0; i < 10; ++i) karina_audio_update(&audio, 48000, 240);
    if (audio.target_ms != 200) return 1;
    for (int i = 0; i < 14; ++i) karina_audio_update(&audio, 48000, 0);
    if (audio.target_ms != 200 || karina_audio_update(&audio, 48000, 0) != 190) return 1;
    for (int i = 0; i < 240; ++i) karina_audio_update(&audio, 48000, 0);
    if (audio.target_ms != 70) return 1;
    puts("PASS Audio jitter growth, slow recovery and bounds");
    karina_audio_mode(&audio, 3, 50, true, true);
    if (audio.target_ms != 120 || karina_audio_update(&audio, 48000, 480) != 140) return 1;
    karina_audio_mode(&audio, 0, 25, false, true);
    if (audio.target_ms != 25 || audio.stable != 0) return 1;
    puts("PASS Stable Wi-Fi audio and live reset to USB low latency");
    sc_sdl_set_hints(NULL, false);
    if (!SDL_Init(SDL_INIT_VIDEO)) return 1;
    struct sc_screen screen = {0};
    struct sc_screen_params params = {
        .video = true,
        .always_on_top = true,
        .window_title = "Karina live frame test",
        .window_x = SC_WINDOW_POSITION_UNDEFINED,
        .window_y = SC_WINDOW_POSITION_UNDEFINED,
        .window_width = 320,
        .window_height = 240,
        .hwdec_mode = SC_HWDEC_MODE_DISABLED,
    };
    if (!sc_screen_init(&screen, &params)) return 1;
    AVCodecContext codec = {.width = 160, .height = 120, .pix_fmt = AV_PIX_FMT_YUV420P};
    struct sc_stream_session session = {.video = {.width = 160, .height = 120}};
    if (!screen.frame_sink.ops->open(&screen.frame_sink, &codec, &session)) return 1;
    SDL_Event event;
    while (SDL_PollEvent(&event)) sc_screen_handle_event(&screen, &event);
    HWND hwnd = SDL_GetPointerProperty(SDL_GetWindowProperties(screen.window),
                                       SDL_PROP_WINDOW_WIN32_HWND_POINTER, NULL);
    if (!hwnd || !screen.window_shown) return 1;
    bool unpinned = window_is_pinned(&screen, hwnd, true)
                 && set_pinned_from_toolbar(&screen, hwnd, false);
    bool fullscreen = toggle_fullscreen_from_toolbar(&screen, hwnd, true)
                   && window_is_pinned(&screen, hwnd, false)
                   && toggle_fullscreen_from_toolbar(&screen, hwnd, false)
                   && window_is_pinned(&screen, hwnd, false);
    extern atomic_int karina_volume;
    extern atomic_int karina_audio_request;
    UINT audio_message = RegisterWindowMessageW(L"Karina.Scrcpy.AudioMode");
    PostMessageW(hwnd, audio_message, 3, 0);
    SDL_PumpEvents();
    if (atomic_load(&karina_audio_request) != 3) return 1;
    PostMessageW(hwnd, audio_message, 8, 0);
    SDL_PumpEvents();
    if (atomic_load(&karina_audio_request) != 3) return 1;
    UINT view = RegisterWindowMessageW(L"Karina.Scrcpy.View");
    SDL_SyncWindow(screen.window);
    while (SDL_PollEvent(&event)) sc_screen_handle_event(&screen, &event);
    float initial = screen.rect.w;
    bool live = view && PostMessageW(hwnd, view, MAKELONG(150, 37), 0x124242a);
    while (SDL_PollEvent(&event)) sc_screen_handle_event(&screen, &event);
    int w, h;
    SDL_GetWindowSize(screen.window, &w, &h);
    struct sc_point point = sc_screen_convert_window_to_frame_coords(&screen, w / 2, h / 2);
    printf("Zoom %f -> %f, window %dx%d, center %d,%d, gain %d\n",
           initial, screen.rect.w, w, h, point.x, point.y, atomic_load(&karina_volume));
    live = live && atomic_load(&karina_volume) == 37 && SDL_fabsf(screen.rect.w - initial * 1.5f) < 1.f
        && abs(point.x - 80) <= 1 && abs(point.y - 60) <= 1
        && toggle_fullscreen_from_toolbar(&screen, hwnd, true);
    SDL_SyncWindow(screen.window);
    while (SDL_PollEvent(&event)) sc_screen_handle_event(&screen, &event);
    SDL_GetWindowSize(screen.window, &w, &h);
    printf("Fill %fx%f, window %dx%d\n", screen.rect.w, screen.rect.h, w, h);
    live = live && screen.rect.w >= w && screen.rect.h >= h;
    SDL_Event escape = {.key = {.type = SDL_EVENT_KEY_DOWN, .key = SDLK_ESCAPE}};
    sc_screen_handle_event(&screen, &escape);
    escape.type = SDL_EVENT_KEY_UP;
    sc_screen_handle_event(&screen, &escape);
    PostMessageW(hwnd, view, MAKELONG(100, 100), 0);
    SDL_SyncWindow(screen.window);
    while (SDL_PollEvent(&event)) sc_screen_handle_event(&screen, &event);
    printf("Escape, fullscreen %d, gain %d\n",
           !!(SDL_GetWindowFlags(screen.window) & SDL_WINDOW_FULLSCREEN), atomic_load(&karina_volume));
    live = live && !(SDL_GetWindowFlags(screen.window) & SDL_WINDOW_FULLSCREEN)
        && atomic_load(&karina_volume) == 100;
    printf("Live zoom, center input, gain, fill and Escape: %s\n", live ? "PASS" : "FAIL");
    bool pinning = unpinned && set_pinned_from_toolbar(&screen, hwnd, true)
                && set_pinned_from_toolbar(&screen, hwnd, false);
    AVFrame *frame = av_frame_alloc();
    if (!frame) return 1;
    frame->width = 160;
    frame->height = 120;
    frame->format = AV_PIX_FMT_YUV420P;
    frame->pts = 0;
    if (av_frame_get_buffer(frame, 0) < 0) return 1;
    int moving = exercise_modal_loop(&screen, frame, hwnd, false);
    int resizing = exercise_modal_loop(&screen, frame, hwnd, true);
    bool privacy = exercise_privacy(&screen, frame, hwnd);
    bool screen_off = turn_screen_off_twice(&screen, hwnd);
    sc_screen_set_paused(&screen, true);
    int paused = exercise_modal_loop(&screen, frame, hwnd, false);
    while (SDL_PollEvent(&event)) sc_screen_handle_event(&screen, &event);
    bool video_upload = true;
    const char *renderer_name = SDL_GetRendererName(screen.renderer);
    if (renderer_name && strcmp(renderer_name, "direct3d11") == 0) {
        video_upload = exercise_picture(screen.renderer);
        const UINT sizes[][2] = {{576, 1280}, {1280, 720}, {864, 1920}, {3840, 2160}};
        for (size_t i = 0; video_upload && i < SDL_arraysize(sizes); ++i) {
            UINT width = sizes[i][0], height = sizes[i][1];
            video_upload = exercise_software_upload(screen.renderer, width, height)
                        && exercise_d3d11va_textures(screen.renderer, width, height);
        }
    } else {
        puts("Texture tests skipped (Direct3D 11 renderer unavailable)");
    }
    av_frame_free(&frame);
    screen.frame_sink.ops->close(&screen.frame_sink);
    sc_screen_destroy(&screen);
    SDL_Quit();
    printf("Frames advanced inside move: %d; inside resize: %d; manually paused: %d\n",
           moving, resizing, paused);
    printf("Fullscreen via toolbar message: %s\n", fullscreen ? "PASS" : "FAIL");
    printf("Pinning after a pinned launch: %s\n", pinning ? "PASS" : "FAIL");
    printf("Privacy pause and resume through the window message: %s\n", privacy ? "PASS" : "FAIL");
    printf("Turn off the phone screen twice via the toolbar: %s\n", screen_off ? "PASS" : "FAIL");
    return moving < 25 || resizing < 25 || paused != 0 || !fullscreen || !pinning
        || !video_upload || !privacy || !screen_off || !live;
}
