#include "scrcpy-recording.h"

#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <SDL3/SDL_audio.h>

#include "recorder.h"
#include "trait/packet_source.h"
#include "util/log.h"
#include "util/str.h"

struct karina_recording;

struct recording_input {
    struct sc_packet_sink sink;
    struct karina_recording *owner;
    AVCodecParameters *params;
    AVPacket *config;
    bool video;
};

struct karina_recording {
    struct recording_input video;
    struct recording_input audio;
    struct sc_recorder recorder;
    sc_mutex lock;
    sc_thread commands;
    HANDLE quit;
    HANDLE toggle;
    HANDLE finished;
    char *file_prefix;
    char *final_path;
    unsigned index;
    bool pending;
    bool active;
    bool with_audio;
    bool success;
    atomic_bool privacy;
    SDL_AudioStream *audio_playback;
    bool waiting_for_video;
    int64_t last_video_pts;
    int64_t minimum_audio_pts;
    int64_t offset_us;
};

const atomic_bool *
karina_recording_privacy_flag(struct karina_recording *recording) {
    return recording ? &recording->privacy : NULL;
}

void
karina_recording_bind_audio(struct karina_recording *recording,
                            SDL_AudioStream *stream) {
    if (!recording) return;
    sc_mutex_lock(&recording->lock);
    recording->audio_playback = stream;
    if (stream && atomic_load(&recording->privacy)) {
        SDL_SetAudioStreamGain(stream, 0.0f);
    }
    sc_mutex_unlock(&recording->lock);
}

void
karina_recording_set_privacy(struct karina_recording *recording, bool paused) {
    sc_mutex_lock(&recording->lock);
    if (paused) {
        atomic_store(&recording->privacy, true);
        recording->waiting_for_video = recording->active;
    }
    if (recording->audio_playback) {
        SDL_ClearAudioStream(recording->audio_playback);
        SDL_SetAudioStreamGain(recording->audio_playback, paused ? 0.0f : 1.0f);
    }
    if (!paused) {
        atomic_store(&recording->privacy, false);
    }
    sc_mutex_unlock(&recording->lock);
}

static void
recording_ended(struct sc_recorder *recorder, bool success, void *userdata) {
    (void) recorder;
    struct karina_recording *recording = userdata;
    recording->success = success;
    SetEvent(recording->finished);
}

static bool
add_stream(struct sc_packet_sink *sink, struct recording_input *input) {
    return sink->ops->open(sink, input->params, NULL)
        && (!input->config || sink->ops->push(sink, input->config) == SC_SINK_OK);
}

static void
finish_recording(struct karina_recording *recording) {
    sc_mutex_lock(&recording->lock);
    bool active = recording->active;
    bool pending = recording->pending;
    recording->pending = recording->active = false;
    sc_mutex_unlock(&recording->lock);
    if (!active) {
        if (pending) {
            LOGI("KARINA_REC canceled");
        }
        return;
    }

    sc_recorder_stop(&recording->recorder);
    sc_recorder_join(&recording->recorder);
    ResetEvent(recording->finished);
    wchar_t *partial = sc_str_to_wchars(recording->recorder.filename);
    wchar_t *final = sc_str_to_wchars(recording->final_path);
    if (recording->success && partial && final && MoveFileW(partial, final)) {
        LOGI("KARINA_REC saved %s", recording->final_path);
    } else {
        if (!recording->success && partial) {
            DeleteFileW(partial);
        }
        LOGE("KARINA_REC error");
    }
    free(partial);
    free(final);
    free(recording->final_path);
    sc_recorder_destroy(&recording->recorder);
}

static bool
start_recording(struct karina_recording *recording, const AVPacket *keyframe) {
    char *final = NULL;
    char *partial = NULL;
    bool started = false;
    if (asprintf(&final, "%s-%u.mp4", recording->file_prefix, ++recording->index) < 0
            || asprintf(&partial, "%s.part", final) < 0) {
        free(final);
        return false;
    }
    recording->with_audio = recording->audio.params && recording->audio.config;
    static const struct sc_recorder_callbacks callbacks = { .on_ended = recording_ended };
    if (sc_recorder_init(&recording->recorder, partial, SC_RECORD_FORMAT_MP4,
                         true, recording->with_audio, SC_ORIENTATION_0,
                         &callbacks, recording)) {
        // The output context exists when start returns. This gate keeps both
        // producers out until the codec headers and first keyframe are queued.
        started = sc_recorder_start(&recording->recorder);
        if (started) {
            struct sc_packet_sink *video = &recording->recorder.video_packet_sink;
            bool ok = add_stream(video, &recording->video)
                && (!recording->with_audio
                    || add_stream(&recording->recorder.audio_packet_sink, &recording->audio))
                && video->ops->push(video, keyframe) == SC_SINK_OK;
            if (!ok) {
                sc_recorder_stop(&recording->recorder);
                sc_recorder_join(&recording->recorder);
                ResetEvent(recording->finished);
                wchar_t *path = sc_str_to_wchars(partial);
                if (path) {
                    DeleteFileW(path);
                    free(path);
                }
                started = false;
            }
        }
        if (!started) {
            sc_recorder_destroy(&recording->recorder);
        }
    }
    free(partial);
    if (started) {
        recording->final_path = final;
        recording->waiting_for_video = false;
        recording->last_video_pts = keyframe->pts;
        recording->minimum_audio_pts = keyframe->pts;
        recording->offset_us = 0;
        LOGI("KARINA_REC started");
    } else {
        free(final);
    }
    return started;
}

static bool
input_open(struct sc_packet_sink *sink, const AVCodecParameters *params,
           const struct sc_stream_session *session) {
    (void) session;
    struct recording_input *input = (struct recording_input *) sink;
    sc_mutex_lock(&input->owner->lock);
    input->params = avcodec_parameters_alloc();
    if (input->params && avcodec_parameters_copy(input->params, params) < 0) {
        avcodec_parameters_free(&input->params);
    }
    sc_mutex_unlock(&input->owner->lock);
    // Recording failures must never stop the live mirror.
    return true;
}

static void
input_close(struct sc_packet_sink *sink) {
    struct recording_input *input = (struct recording_input *) sink;
    sc_mutex_lock(&input->owner->lock);
    avcodec_parameters_free(&input->params);
    av_packet_free(&input->config);
    sc_mutex_unlock(&input->owner->lock);
}

static enum sc_sink_result
video_session(struct sc_packet_sink *sink, const struct sc_stream_session *session) {
    struct recording_input *input = (struct recording_input *) sink;
    sc_mutex_lock(&input->owner->lock);
    if (input->params) {
        input->params->width = session->video.width;
        input->params->height = session->video.height;
    }
    av_packet_free(&input->config);
    sc_mutex_unlock(&input->owner->lock);
    return SC_SINK_OK;
}

static enum sc_sink_result
record_packet(struct karina_recording *recording,
              struct recording_input *input, const AVPacket *packet) {
    if (packet->pts != AV_NOPTS_VALUE) {
        if (recording->waiting_for_video) {
            if (!input->video || !(packet->flags & AV_PKT_FLAG_KEY)) return SC_SINK_OK;
            // A new segment must start at a keyframe. Remove the privacy gap
            // from the timestamps of both streams, retaining one frame step.
            int64_t gap = packet->pts - recording->last_video_pts - 16667;
            if (gap > 0) recording->offset_us += gap;
            recording->minimum_audio_pts = packet->pts;
            recording->waiting_for_video = false;
        }
        if (input->video) recording->last_video_pts = packet->pts;
        else if (packet->pts < recording->minimum_audio_pts) return SC_SINK_OK;
    }
    struct sc_packet_sink *target = input->video
        ? &recording->recorder.video_packet_sink : &recording->recorder.audio_packet_sink;
    if (!recording->offset_us || packet->pts == AV_NOPTS_VALUE) {
        return target->ops->push(target, packet);
    }
    AVPacket *adjusted = av_packet_clone(packet);
    if (!adjusted) return SC_SINK_KO;
    adjusted->pts -= recording->offset_us;
    if (adjusted->dts != AV_NOPTS_VALUE) adjusted->dts -= recording->offset_us;
    enum sc_sink_result result = target->ops->push(target, adjusted);
    av_packet_free(&adjusted);
    return result;
}

static enum sc_sink_result
input_push(struct sc_packet_sink *sink, const AVPacket *packet) {
    struct recording_input *input = (struct recording_input *) sink;
    struct karina_recording *recording = input->owner;
    sc_mutex_lock(&recording->lock);
    if (packet->pts == AV_NOPTS_VALUE) {
        av_packet_free(&input->config);
        input->config = av_packet_clone(packet);
    }
    if (atomic_load(&recording->privacy)) {
        sc_mutex_unlock(&recording->lock);
        return SC_SINK_OK;
    }
    // VP9 carries its stream parameters in keyframes. As in sc_recorder,
    // waiting for a separate config packet would leave recording pending.
    if (recording->pending && input->video && input->params
            && (input->config || input->params->codec_id == AV_CODEC_ID_VP9)
            && packet->pts != AV_NOPTS_VALUE && (packet->flags & AV_PKT_FLAG_KEY)) {
        recording->pending = false;
        recording->active = start_recording(recording, packet);
        if (!recording->active) {
            LOGE("KARINA_REC error");
        }
    } else if (recording->active && (input->video || recording->with_audio)) {
        if (record_packet(recording, input, packet) == SC_SINK_KO) {
            sc_recorder_stop(&recording->recorder);
        }
    }
    sc_mutex_unlock(&recording->lock);
    return SC_SINK_OK;
}

static int
handle_commands(void *data) {
    struct karina_recording *recording = data;
    HANDLE signals[] = { recording->quit, recording->finished, recording->toggle };
    for (;;) {
        DWORD signal = WaitForMultipleObjects(3, signals, FALSE, INFINITE);
        if (signal == WAIT_OBJECT_0 + 1) {
            finish_recording(recording);
        } else if (signal == WAIT_OBJECT_0 + 2) {
            sc_mutex_lock(&recording->lock);
            bool stop = recording->active || recording->pending;
            if (!stop) {
                recording->pending = true;
                LOGI("KARINA_REC waiting");
            }
            sc_mutex_unlock(&recording->lock);
            if (stop) {
                finish_recording(recording);
            }
        } else {
            finish_recording(recording);
            return 0;
        }
    }
}

static char *
read_environment(const wchar_t *name) {
    DWORD size = GetEnvironmentVariableW(name, NULL, 0);
    if (!size) {
        return NULL;
    }
    wchar_t *value = malloc(size * sizeof(*value));
    if (!value) {
        return NULL;
    }
    DWORD length = GetEnvironmentVariableW(name, value, size);
    char *utf8 = length && length < size ? sc_str_from_wchars(value) : NULL;
    free(value);
    return utf8;
}

struct karina_recording *
karina_recording_create(struct sc_packet_source *video,
                        struct sc_packet_source *audio) {
    wchar_t event[96];
    DWORD length = GetEnvironmentVariableW(L"KARINA_RECORD_EVENT", event,
                                           sizeof(event) / sizeof(*event));
    if (!length || length >= sizeof(event) / sizeof(*event)) {
        return NULL;
    }
    struct karina_recording *recording = calloc(1, sizeof(*recording));
    if (!recording) {
        return NULL;
    }
    atomic_init(&recording->privacy, false);
    recording->file_prefix = read_environment(L"KARINA_RECORD_PREFIX");
    recording->toggle = OpenEventW(SYNCHRONIZE, FALSE, event);
    recording->quit = CreateEventW(NULL, FALSE, FALSE, NULL);
    recording->finished = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (!recording->file_prefix || !recording->toggle
            || !recording->quit || !recording->finished || !sc_mutex_init(&recording->lock)) {
        goto failed;
    }
    if (!sc_thread_create(&recording->commands, handle_commands, "karina-record", recording)) {
        sc_mutex_destroy(&recording->lock);
        goto failed;
    }
    static const struct sc_packet_sink_ops video_ops = {
        .open = input_open, .close = input_close, .push = input_push,
        .push_session = video_session,
    };
    static const struct sc_packet_sink_ops audio_ops = {
        .open = input_open, .close = input_close, .push = input_push,
    };
    recording->video = (struct recording_input) {
        .sink.ops = &video_ops, .owner = recording, .video = true,
    };
    recording->audio = (struct recording_input) {
        .sink.ops = &audio_ops, .owner = recording,
    };
    sc_packet_source_add_sink(video, &recording->video.sink);
    if (audio) {
        sc_packet_source_add_sink(audio, &recording->audio.sink);
    }
    LOGI("KARINA_REC ready");
    return recording;

failed:
    if (recording->toggle) {
        CloseHandle(recording->toggle);
    }
    if (recording->quit) {
        CloseHandle(recording->quit);
    }
    if (recording->finished) {
        CloseHandle(recording->finished);
    }
    free(recording->file_prefix);
    free(recording);
    return NULL;
}

void
karina_recording_destroy(struct karina_recording *recording) {
    if (!recording) {
        return;
    }
    // Called after the video and audio demuxers have stopped.
    SetEvent(recording->quit);
    sc_thread_join(&recording->commands, NULL);
    CloseHandle(recording->toggle);
    CloseHandle(recording->quit);
    CloseHandle(recording->finished);
    sc_mutex_destroy(&recording->lock);
    free(recording->file_prefix);
    free(recording);
}
