#ifndef KARINA_RECORDING_H
#define KARINA_RECORDING_H

#include <stdbool.h>
#include <stdatomic.h>

struct sc_packet_source;
struct karina_recording;
struct SDL_AudioStream;

struct karina_recording *
karina_recording_create(struct sc_packet_source *video,
                        struct sc_packet_source *audio);

void
karina_recording_destroy(struct karina_recording *recording);

void
karina_recording_set_privacy(struct karina_recording *recording, bool paused);

const atomic_bool *
karina_recording_privacy_flag(struct karina_recording *recording);

void
karina_recording_bind_audio(struct karina_recording *recording,
                            struct SDL_AudioStream *stream);

#endif
