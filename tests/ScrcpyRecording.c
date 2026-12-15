#include <stdio.h>
#include <string.h>

#define SDL_MAIN_HANDLED
#include <SDL3/SDL.h>
#include <libavcodec/avcodec.h>
#include <windows.h>

#include "scrcpy-recording.h"
#include "trait/packet_source.h"

static HANDLE waiting, started, saved;

static void SDLCALL
observe_recording(void *unused, int category, SDL_LogPriority priority,
                  const char *message) {
    (void) unused;
    (void) category;
    (void) priority;
    if (!strcmp(message, "KARINA_REC waiting")) SetEvent(waiting);
    if (!strcmp(message, "KARINA_REC started")) SetEvent(started);
    if (!strncmp(message, "KARINA_REC saved ", 17)) SetEvent(saved);
    puts(message);
}

static bool
open_inputs(struct sc_packet_source *video, struct sc_packet_source *audio,
            enum AVCodecID codec) {
    AVCodecParameters video_params = { .codec_type = AVMEDIA_TYPE_VIDEO,
        .codec_id = codec, .width = 128, .height = 72, .format = AV_PIX_FMT_YUV420P };
    AVCodecParameters audio_params = { .codec_type = AVMEDIA_TYPE_AUDIO,
        .codec_id = AV_CODEC_ID_OPUS, .ch_layout = AV_CHANNEL_LAYOUT_STEREO, .sample_rate = 48000 };
    return sc_packet_source_sinks_open(video, &video_params, NULL)
        && sc_packet_source_sinks_open(audio, &audio_params, NULL);
}

int
main(int argc, char **argv) {
    if (argc != 3 || !SDL_Init(0)) return 1;
    const AVCodecDescriptor *descriptor = avcodec_descriptor_get_by_name(argv[2]);
    if (!descriptor || !avcodec_find_decoder(descriptor->id)) return 14;
    wchar_t event_name[64];
    swprintf(event_name, 64, L"Local\\Karina.Record.Fixture.%lu", GetCurrentProcessId());
    HANDLE toggle = CreateEventW(NULL, FALSE, FALSE, event_name);
    waiting = CreateEventW(NULL, FALSE, FALSE, NULL);
    started = CreateEventW(NULL, FALSE, FALSE, NULL);
    saved = CreateEventW(NULL, FALSE, FALSE, NULL);
    SDL_SetLogOutputFunction(observe_recording, NULL);
    SetEnvironmentVariableW(L"KARINA_RECORD_EVENT", event_name);
    struct sc_packet_source video_sink, audio_sink;
    sc_packet_source_init(&video_sink);
    sc_packet_source_init(&audio_sink);
    struct karina_recording *recording = karina_recording_create(&video_sink, &audio_sink);
    if (!recording) return 2;

    FILE *input = fopen(argv[1], "rb");
    if (!input || !open_inputs(&video_sink, &audio_sink, descriptor->id)) return 3;

    AVPacket *packet = av_packet_alloc();
    if (!packet) return 5;
    for (int attempt = 0; attempt < 2; ++attempt) {
        rewind(input);
        bool paused = false, resumed = false;
        if (!SetEvent(toggle) || WaitForSingleObject(waiting, 3000) != WAIT_OBJECT_0) return 7;
        for (int stream; (stream = fgetc(input)) != EOF; ) {
            int flags = fgetc(input);
            int64_t pts;
            uint32_t size;
            if (flags == EOF || fread(&pts, sizeof(pts), 1, input) != 1
                    || fread(&size, sizeof(size), 1, input) != 1
                    || size > 1024 * 1024 || av_new_packet(packet, size) < 0
                    || fread(packet->data, size, 1, input) != 1) return 6;
            packet->pts = packet->dts = pts;
            packet->flags = flags;
            if (attempt && stream == 0) {
                if (!paused && pts >= 200000) {
                    karina_recording_set_privacy(recording, true);
                    if (!atomic_load(karina_recording_privacy_flag(recording))) return 12;
                    paused = true;
                }
                if (paused && !resumed && pts >= 1100000) {
                    karina_recording_set_privacy(recording, false);
                    resumed = true;
                }
            }
            struct sc_packet_source *sink = stream == 0 ? &video_sink : &audio_sink;
            if (sc_packet_source_sinks_push(sink, packet) != SC_SINK_OK) return 8;
            av_packet_unref(packet);
        }
        if (attempt && !resumed) return 13;
        if (WaitForSingleObject(started, 3000) != WAIT_OBJECT_0) return 9;
        if (!attempt && (!SetEvent(toggle) || WaitForSingleObject(saved, 3000) != WAIT_OBJECT_0)) return 10;
    }
    sc_packet_source_sinks_close(&audio_sink);
    sc_packet_source_sinks_close(&video_sink);
    karina_recording_destroy(recording);
    if (WaitForSingleObject(saved, 3000) != WAIT_OBJECT_0) return 11;
    av_packet_free(&packet);
    fclose(input);
    CloseHandle(toggle);
    CloseHandle(waiting);
    CloseHandle(started);
    CloseHandle(saved);
    SDL_Quit();
    return 0;
}
