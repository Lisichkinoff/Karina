#ifndef KARINA_AUDIO_H
#define KARINA_AUDIO_H
#include <stdint.h>

struct karina_audio {
    unsigned min_ms, max_ms, target_ms, stable;
};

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
