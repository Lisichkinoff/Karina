#pragma once
#include <SDL3/SDL.h>

// One video decoder and one presentation thread per mirror process.
void karina_decoded(Uint64 started, bool hardware, const char *decoder);
void karina_presented(Uint64 started);
void karina_filter(SDL_Renderer *renderer, SDL_FRect area);
void karina_video_destroy(void);
