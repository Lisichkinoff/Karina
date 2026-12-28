#ifndef KARINA_AUDIO_H
#define KARINA_AUDIO_H
#include <stdint.h>
#include <stdbool.h>

struct karina_audio {
    unsigned min_ms, max_ms, target_ms, stable;
};

// Bit 0 enables adaptation, bit 1 prefers stability over low latency.
static inline void
karina_audio_mode(struct karina_audio *audio, unsigned mode, unsigned initial,
                  bool wifi, bool low_latency) {
    bool stable = (mode & 2) != 0;
    audio->min_ms = stable ? (wifi ? 120 : 80)
                    : low_latency ? (wifi ? 50 : 25) : (wifi ? 70 : 40);
    audio->max_ms = wifi ? 200 : 100;
    audio->target_ms = stable && initial < audio->min_ms ? audio->min_ms : initial;
    audio->stable = 0;
}

static inline unsigned
karina_audio_update(struct karina_audio *audio, unsigned rate, uint32_t missing) {
    // One update per second on the decoder thread. Let scrcpy's clock
    // compensation move toward the new target without flushing the buffer.
    if (missing) {
        audio->stable = 0;
        if (missing >= rate / 200) { // at least 5ms of inserted silence
            audio->target_ms += 20;
            if (audio->target_ms > audio->max_ms) audio->target_ms = audio->max_ms;
        }
    } else if (++audio->stable >= 15) {
        audio->stable = 0;
        if (audio->target_ms >= audio->min_ms + 10) audio->target_ms -= 10;
    }
    return audio->target_ms;
}
#endif
