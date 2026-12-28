/*
 * zaudio: the thin native part of ZEngine.Audio. Wraps miniaudio's engine (device, decoding, resampling, distance
 * attenuation, panning, Doppler) behind a small flat C interface and adds one node of our own, the room effect
 * (reverb + echo). Everything that runs on the audio thread is in here, so no managed code (and no garbage
 * collection pause) can reach it. Built by tools/build-audio.ps1; miniaudio.h is fetched there (pinned version and hash).
 *
 * Graph:  voice (placed in space: -> muffle) -> bus group (music, ambient, effects, interface)
 *         music, interface ------------------> output
 *         ambient, effects -> room (dry + reverb + echo) -> output
 */
#define MA_NO_ENCODING
#define MA_NO_GENERATION
#define MA_NO_RESOURCE_MANAGER
#define MA_NO_NULL /* no silent fallback device: a missing sound card must be reported, the engine then uses its own null backend */
#if defined(_WIN32)
#define MA_ENABLE_ONLY_SPECIFIC_BACKENDS
#define MA_ENABLE_WASAPI
#endif
#define MINIAUDIO_IMPLEMENTATION
#include "miniaudio.h"

#include <math.h>
#include <stdlib.h>
#include <string.h>

#if defined(_WIN32)
#define ZA_API __declspec(dllexport)
#else
#define ZA_API __attribute__((visibility("default")))
#endif

/* Must equal Native.AbiVersion in Miniaudio/Native.cs; raise both on any change to a signature or struct below. */
#define ZA_ABI_VERSION 2

#define ZA_CHANNELS 2
#define ZA_BUSES 4 /* order of the managed enum AudioBus */
#define ZA_BUS_AMBIENT 1
#define ZA_BUS_EFFECTS 2
#define ZA_LINES 8
#define ZA_BLOCK 64 /* effect parameters move once per this many frames */
#define ZA_MAX_PRE_DELAY 0.25f
#define ZA_MAX_ECHO_DELAY 2.0f
#define ZA_SMOOTH_SECONDS 0.05f
#define ZA_TAP_FADE_SECONDS 0.1f
#define ZA_TINY 1e-20f

/* ---- delay line with one moving tap ------------------------------------------------------------------------------ */

/* Changing the delay of a running line crossfades from the old tap to the new one; sliding the tap would bend the pitch. */
typedef struct
{
    float* data; /* capacity * ZA_CHANNELS */
    ma_uint32 capacity;
    ma_uint32 write;
    ma_uint32 tap;
    ma_uint32 nextTap;
    float fade; /* 0 = only tap, 1 = only nextTap */
} za_delay;

static ma_bool32 za_delay_init(za_delay* line, ma_uint32 frames)
{
    memset(line, 0, sizeof(*line));
    line->capacity = frames + 1;
    line->data = (float*)calloc((size_t)line->capacity * ZA_CHANNELS, sizeof(float));
    line->tap = 1;
    line->nextTap = 1;
    return line->data != NULL;
}

/* silent: the line is not audible right now, so the tap jumps instead of fading. */
static void za_delay_aim(za_delay* line, ma_uint32 frames, ma_bool32 silent)
{
    if (frames < 1)
        frames = 1;
    if (frames > line->capacity - 1)
        frames = line->capacity - 1;
    if (silent)
    {
        line->tap = frames;
        line->fade = 0.0f;
    }
    if (line->fade == 0.0f)
        line->nextTap = frames; /* a running crossfade finishes first; the next block aims again */
}

static void za_delay_read(za_delay* line, float fadeStep, float* out)
{
    const float* a = line->data + (size_t)((line->write + line->capacity - line->tap) % line->capacity) * ZA_CHANNELS;
    if (line->tap == line->nextTap)
    {
        out[0] = a[0];
        out[1] = a[1];
        return;
    }
    const float* b = line->data + (size_t)((line->write + line->capacity - line->nextTap) % line->capacity) * ZA_CHANNELS;
    line->fade += fadeStep;
    if (line->fade >= 1.0f)
    {
        line->tap = line->nextTap;
        line->fade = 0.0f;
        out[0] = b[0];
        out[1] = b[1];
        return;
    }
    out[0] = a[0] + (b[0] - a[0]) * line->fade;
    out[1] = a[1] + (b[1] - a[1]) * line->fade;
}

static float za_flush(float value)
{
    return fabsf(value) < ZA_TINY ? 0.0f : value;
}

static void za_delay_write(za_delay* line, float left, float right)
{
    float* at = line->data + (size_t)line->write * ZA_CHANNELS;
    at[0] = za_flush(left);
    at[1] = za_flush(right);
    line->write = (line->write + 1) % line->capacity;
}

/* ---- room effect: reverb (feedback delay network) and echo -------------------------------------------------------- */

typedef struct
{
    float* data;
    ma_uint32 length;
    ma_uint32 at;
} za_ring;

typedef struct
{
    ma_node_base base; /* first: the node is passed around as ma_node */
    float sampleRate;

    /* Targets, written by the game thread. */
    ma_atomic_float reverbWet;
    ma_atomic_float reverbDecay;
    ma_atomic_float reverbDamping;
    ma_atomic_float reverbPreDelay;
    ma_atomic_float echoMix;
    ma_atomic_float echoDelay;
    ma_atomic_float echoDecay;

    /* Everything below belongs to the audio thread. */
    float wet, decay, damping, mix, echoFeedback;
    za_delay preDelay;
    za_delay echo;
    za_ring diffusers[ZA_CHANNELS][2];
    za_ring lines[ZA_LINES];
    float lowpass[ZA_LINES];
} za_room;

/* Mutually prime delays at 48 kHz (about 30 to 90 ms), scaled to the running sample rate. Even lines carry the left channel, odd the right. */
static const ma_uint32 za_line_lengths[ZA_LINES] = { 1423, 1777, 2137, 2557, 2953, 3391, 3821, 4349 };
static const ma_uint32 za_diffuser_lengths[ZA_CHANNELS][2] = { { 225, 556 }, { 341, 441 } };

static ma_bool32 za_ring_init(za_ring* ring, ma_uint32 lengthAt48k, float sampleRate)
{
    ring->length = (ma_uint32)(lengthAt48k * sampleRate / 48000.0f + 0.5f);
    ring->at = 0;
    ring->data = (float*)calloc(ring->length, sizeof(float));
    return ring->data != NULL;
}

static float za_diffuse(za_ring* ring, float in)
{
    const float gain = 0.6f;
    float delayed = ring->data[ring->at];
    float feed = in + delayed * gain;
    ring->data[ring->at] = za_flush(feed);
    ring->at = ring->at + 1 == ring->length ? 0 : ring->at + 1;
    return delayed - feed * gain;
}

static float za_ease(float current, float target, float amount)
{
    float next = current + (target - current) * amount;
    return fabsf(target - next) < 1e-6f ? target : next;
}

static void za_room_block(za_room* room, const float* in, float* out, ma_uint32 frames)
{
    float ease = 1.0f - expf(-(float)frames / (ZA_SMOOTH_SECONDS * room->sampleRate));
    float fadeStep = 1.0f / (ZA_TAP_FADE_SECONDS * room->sampleRate);
    float wet = room->wet, mix = room->mix;
    float gains[ZA_LINES];
    float energy = 0.0f;
    ma_uint32 i, frame;

    room->wet = za_ease(wet, ma_atomic_float_get(&room->reverbWet), ease);
    room->mix = za_ease(mix, ma_atomic_float_get(&room->echoMix), ease);
    room->decay = za_ease(room->decay, ma_atomic_float_get(&room->reverbDecay), ease);
    room->damping = za_ease(room->damping, ma_atomic_float_get(&room->reverbDamping), ease);
    room->echoFeedback = za_ease(room->echoFeedback, ma_atomic_float_get(&room->echoDecay), ease);
    za_delay_aim(&room->preDelay, (ma_uint32)(ma_atomic_float_get(&room->reverbPreDelay) * room->sampleRate + 0.5f), wet == 0.0f);
    za_delay_aim(&room->echo, (ma_uint32)(ma_atomic_float_get(&room->echoDelay) * room->sampleRate + 0.5f), mix == 0.0f);
    for (i = 0; i < ZA_LINES; i++)
    {
        /* Each trip through a line loses what makes the whole network fall by 60 dB in `decay` seconds. */
        gains[i] = powf(10.0f, -3.0f * (float)room->lines[i].length / (room->decay * room->sampleRate));
        energy += gains[i] * gains[i];
    }
    /* Keeps the steady loudness about the same for every decay time, so `wet` alone sets the level. */
    float inputGain = sqrtf(1.0f - energy / ZA_LINES);

    for (frame = 0; frame < frames; frame++)
    {
        float along = (float)(frame + 1) / (float)frames;
        float wetNow = wet + (room->wet - wet) * along;
        float mixNow = mix + (room->mix - mix) * along;
        float dry[2], early[2], repeat[2], taps[ZA_LINES];
        float sum = 0.0f, left = 0.0f, right = 0.0f;
        dry[0] = in[frame * 2];
        dry[1] = in[frame * 2 + 1];

        za_delay_read(&room->preDelay, fadeStep, early);
        za_delay_write(&room->preDelay, dry[0], dry[1]);
        early[0] = za_diffuse(&room->diffusers[0][1], za_diffuse(&room->diffusers[0][0], early[0])) * inputGain;
        early[1] = za_diffuse(&room->diffusers[1][1], za_diffuse(&room->diffusers[1][0], early[1])) * inputGain;
        for (i = 0; i < ZA_LINES; i++)
        {
            float tap = room->lines[i].data[room->lines[i].at];
            room->lowpass[i] = za_flush(tap + (room->lowpass[i] - tap) * room->damping);
            taps[i] = room->lowpass[i] * gains[i];
            sum += taps[i];
        }
        sum *= 2.0f / ZA_LINES; /* Householder reflection: mixes every line into every other and keeps the energy */
        for (i = 0; i < ZA_LINES; i++)
        {
            za_ring* line = &room->lines[i];
            float sign = (i & 2) ? -1.0f : 1.0f;
            line->data[line->at] = za_flush(early[i & 1] * sign + taps[i] - sum);
            line->at = line->at + 1 == line->length ? 0 : line->at + 1;
            if (i & 1)
                right += taps[i] * sign;
            else
                left += taps[i] * sign;
        }

        za_delay_read(&room->echo, fadeStep, repeat);
        za_delay_write(&room->echo, dry[0] + repeat[0] * room->echoFeedback, dry[1] + repeat[1] * room->echoFeedback);

        out[frame * 2] = dry[0] + left * wetNow + repeat[0] * mixNow;
        out[frame * 2 + 1] = dry[1] + right * wetNow + repeat[1] * mixNow;
    }
}

static void za_room_process(ma_node* node, const float** framesIn, ma_uint32* frameCountIn, float** framesOut, ma_uint32* frameCountOut)
{
    za_room* room = (za_room*)node;
    ma_uint32 done = 0;
    (void)frameCountIn;
    while (done < *frameCountOut)
    {
        ma_uint32 count = *frameCountOut - done;
        if (count > ZA_BLOCK)
            count = ZA_BLOCK;
        za_room_block(room, framesIn[0] + (size_t)done * ZA_CHANNELS, framesOut[0] + (size_t)done * ZA_CHANNELS, count);
        done += count;
    }
}

/* Continuous: the tails keep sounding while nothing feeds the room. */
static ma_node_vtable za_room_vtable = { za_room_process, NULL, 1, 1, MA_NODE_FLAG_CONTINUOUS_PROCESSING };

static void za_room_free(za_room* room)
{
    ma_uint32 i;
    free(room->preDelay.data);
    free(room->echo.data);
    for (i = 0; i < ZA_LINES; i++)
        free(room->lines[i].data);
    for (i = 0; i < ZA_CHANNELS; i++)
    {
        free(room->diffusers[i][0].data);
        free(room->diffusers[i][1].data);
    }
}

static ma_result za_room_init(ma_engine* engine, za_room* room)
{
    ma_uint32 channels = ZA_CHANNELS;
    ma_uint32 i;
    ma_bool32 ok;
    ma_node_config config;
    ma_result result;
    room->sampleRate = (float)ma_engine_get_sample_rate(engine);
    room->decay = 1.0f;
    ma_atomic_float_set(&room->reverbDecay, 1.0f);
    ok = za_delay_init(&room->preDelay, (ma_uint32)(ZA_MAX_PRE_DELAY * room->sampleRate));
    ok = za_delay_init(&room->echo, (ma_uint32)(ZA_MAX_ECHO_DELAY * room->sampleRate)) && ok;
    for (i = 0; i < ZA_LINES; i++)
        ok = za_ring_init(&room->lines[i], za_line_lengths[i], room->sampleRate) && ok;
    for (i = 0; i < ZA_CHANNELS; i++)
    {
        ok = za_ring_init(&room->diffusers[i][0], za_diffuser_lengths[i][0], room->sampleRate) && ok;
        ok = za_ring_init(&room->diffusers[i][1], za_diffuser_lengths[i][1], room->sampleRate) && ok;
    }
    if (!ok)
        return MA_OUT_OF_MEMORY;
    config = ma_node_config_init();
    config.vtable = &za_room_vtable;
    config.pInputChannels = &channels;
    config.pOutputChannels = &channels;
    result = ma_node_init(ma_engine_get_node_graph(engine), &config, NULL, &room->base);
    if (result != MA_SUCCESS)
        return result;
    return ma_node_attach_output_bus(&room->base, 0, ma_engine_get_endpoint(engine), 0);
}

/* ---- muffle: what stands between a voice and the listener ----------------------------------------------------------- */

/* What a fully blocked voice keeps, one for the whole mix. */
typedef struct
{
    ma_atomic_float cutoff; /* Hz */
    ma_atomic_float volume;
} za_muffle_settings;

/* Two one-pole low-passes and a gain, per voice. A free voice passes through untouched, bit for bit. */
typedef struct
{
    ma_node_base base;
    za_muffle_settings* settings;
    ma_atomic_float target; /* 0 free .. 1 blocked */
    float sampleRate;
    float now;
    ma_bool32 started; /* the first block takes the target at once: a sound that starts behind a wall starts muffled */
    float low[ZA_CHANNELS][2];
} za_muffle;

#define ZA_MUFFLE_OPEN 20000.0f

static void za_muffle_block(za_muffle* muffle, const float* in, float* out, ma_uint32 frames)
{
    float target = ma_atomic_float_get(&muffle->target);
    float step, cutoff, a, mix, gain, share, before;
    ma_uint32 frame, c;
    if (!muffle->started)
    {
        muffle->now = target;
        muffle->started = MA_TRUE;
    }
    before = muffle->now;
    step = (float)frames / (0.02f * muffle->sampleRate);
    if (target > muffle->now)
        muffle->now = muffle->now + step < target ? muffle->now + step : target;
    else
        muffle->now = muffle->now - step > target ? muffle->now - step : target;
    if (muffle->now <= 0.0f && before <= 0.0f)
    {
        memcpy(out, in, (size_t)frames * ZA_CHANNELS * sizeof(float));
        for (c = 0; c < ZA_CHANNELS; c++)
            muffle->low[c][0] = muffle->low[c][1] = in[(frames - 1) * ZA_CHANNELS + c];
        return;
    }
    cutoff = ZA_MUFFLE_OPEN * powf(ma_atomic_float_get(&muffle->settings->cutoff) / ZA_MUFFLE_OPEN, muffle->now);
    a = 1.0f - expf(-6.2831853f * cutoff / muffle->sampleRate);
    for (frame = 0; frame < frames; frame++)
    {
        share = before + (muffle->now - before) * (float)(frame + 1) / (float)frames;
        gain = 1.0f + (ma_atomic_float_get(&muffle->settings->volume) - 1.0f) * share;
        mix = share < 0.05f ? share * 20.0f : 1.0f; /* fades the filter in, so that leaving "free" makes no step */
        for (c = 0; c < ZA_CHANNELS; c++)
        {
            float dry = in[frame * ZA_CHANNELS + c];
            muffle->low[c][0] = za_flush(muffle->low[c][0] + a * (dry - muffle->low[c][0]));
            muffle->low[c][1] = za_flush(muffle->low[c][1] + a * (muffle->low[c][0] - muffle->low[c][1]));
            out[frame * ZA_CHANNELS + c] = (dry + (muffle->low[c][1] - dry) * mix) * gain;
        }
    }
}

static void za_muffle_process(ma_node* node, const float** framesIn, ma_uint32* frameCountIn, float** framesOut, ma_uint32* frameCountOut)
{
    ma_uint32 done = 0;
    (void)frameCountIn;
    while (done < *frameCountOut)
    {
        ma_uint32 count = *frameCountOut - done;
        if (count > ZA_BLOCK)
            count = ZA_BLOCK;
        za_muffle_block((za_muffle*)node, framesIn[0] + (size_t)done * ZA_CHANNELS, framesOut[0] + (size_t)done * ZA_CHANNELS, count);
        done += count;
    }
}

static ma_node_vtable za_muffle_vtable = { za_muffle_process, NULL, 1, 1, 0 };

static ma_result za_muffle_init(ma_engine* engine, za_muffle_settings* settings, float blocked, za_muffle* muffle)
{
    ma_uint32 channels = ZA_CHANNELS;
    ma_node_config config = ma_node_config_init();
    muffle->settings = settings;
    muffle->sampleRate = (float)ma_engine_get_sample_rate(engine);
    ma_atomic_float_set(&muffle->target, blocked);
    config.vtable = &za_muffle_vtable;
    config.pInputChannels = &channels;
    config.pOutputChannels = &channels;
    return ma_node_init(ma_engine_get_node_graph(engine), &config, NULL, &muffle->base);
}

/* ---- samples, voices, engine --------------------------------------------------------------------------------------- */

/*
 * A sound: decoded to 32-bit float, or (encoded != NULL) the file image, which every voice decodes as it plays (long
 * music). Counted: the managed side holds one reference, every voice one more (game thread only).
 */
typedef struct
{
    float* frames;
    void* encoded;
    size_t encodedSize;
    ma_uint64 frameCount;
    ma_uint32 channels;
    ma_uint32 sampleRate;
    ma_int32 references;
} za_sample;

typedef struct
{
    float position[3];
    float velocity[3];
    float volume;
    float pitch;
    float minDistance;
    float maxDistance;
    float rolloff;
    float doppler;
    ma_int32 bus;
    ma_int32 attenuation; /* managed AttenuationModel: 0 none (not placed in space), 1 inverse, 2 linear, 3 exponential */
    ma_int32 loop;
    float occlusion; /* 0 free .. 1 blocked; only voices placed in space */
    ma_uint64 startTime; /* frame of the mix (zaudio_time) at which it starts; 0 = at once */
} za_voice_desc;

typedef struct
{
    ma_sound sound;
    ma_audio_buffer_ref source;
    ma_decoder decoder; /* instead of source, for an encoded sample */
    za_muffle muffle;
    ma_bool32 muffled; /* the voice is placed in space and goes through muffle */
    za_sample* sample;
    ma_bool32 stopping;
} za_voice;

typedef struct
{
    ma_engine engine;
    ma_sound_group buses[ZA_BUSES];
    za_room room;
    za_muffle_settings muffle;
} za_audio;

ZA_API ma_int32 zaudio_abi_version(void)
{
    return ZA_ABI_VERSION;
}

ZA_API const char* zaudio_miniaudio_version(void)
{
    return MA_VERSION_STRING;
}

ZA_API const char* zaudio_result_text(ma_int32 result)
{
    return ma_result_description((ma_result)result);
}

/* offline: no device; the caller pulls the mix with zaudio_read. */
ZA_API za_audio* zaudio_create(ma_int32 offline, ma_uint32 sampleRate, ma_int32* resultOut)
{
    ma_engine_config config = ma_engine_config_init();
    ma_result result;
    ma_uint32 i;
    za_audio* audio = (za_audio*)calloc(1, sizeof(za_audio));
    *resultOut = MA_OUT_OF_MEMORY;
    if (audio == NULL)
        return NULL;
    config.listenerCount = 1;
    config.channels = ZA_CHANNELS;
    config.sampleRate = sampleRate;
    config.noDevice = offline ? MA_TRUE : MA_FALSE;
    config.noAutoStart = MA_TRUE;
    config.defaultVolumeSmoothTimeInPCMFrames = sampleRate / 100;
    result = ma_engine_init(&config, &audio->engine);
    if (result != MA_SUCCESS)
    {
        free(audio);
        *resultOut = result;
        return NULL;
    }
    ma_atomic_float_set(&audio->muffle.cutoff, ZA_MUFFLE_OPEN);
    ma_atomic_float_set(&audio->muffle.volume, 1.0f);
    result = za_room_init(&audio->engine, &audio->room);
    for (i = 0; i < ZA_BUSES && result == MA_SUCCESS; i++)
    {
        result = ma_sound_group_init(&audio->engine, MA_SOUND_FLAG_NO_PITCH | MA_SOUND_FLAG_NO_SPATIALIZATION, NULL, &audio->buses[i]);
        if (result == MA_SUCCESS && (i == ZA_BUS_AMBIENT || i == ZA_BUS_EFFECTS))
            result = ma_node_attach_output_bus(&audio->buses[i], 0, &audio->room.base, 0);
    }
    if (result == MA_SUCCESS && !offline)
        result = ma_engine_start(&audio->engine);
    *resultOut = result;
    if (result == MA_SUCCESS)
        return audio;
    ma_engine_uninit(&audio->engine); /* stops the device; the process gives up on audio here, so nodes are not torn down one by one */
    za_room_free(&audio->room);
    free(audio);
    return NULL;
}

/* Every voice must be freed first. */
ZA_API void zaudio_destroy(za_audio* audio)
{
    ma_uint32 i;
    if (ma_engine_get_device(&audio->engine) != NULL)
        ma_engine_stop(&audio->engine);
    for (i = 0; i < ZA_BUSES; i++)
        ma_sound_group_uninit(&audio->buses[i]);
    ma_node_uninit(&audio->room.base, NULL);
    ma_engine_uninit(&audio->engine);
    za_room_free(&audio->room);
    free(audio);
}

/* Name of the playback device (UTF-8), empty when offline. */
ZA_API void zaudio_device_name(za_audio* audio, char* buffer, ma_int32 capacity)
{
    ma_device* device = ma_engine_get_device(&audio->engine);
    buffer[0] = 0;
    if (device != NULL)
        ma_device_get_name(device, ma_device_type_playback, buffer, (size_t)capacity, NULL);
}

ZA_API ma_int32 zaudio_read(za_audio* audio, float* frames, ma_uint32 frameCount)
{
    return ma_engine_read_pcm_frames(&audio->engine, frames, frameCount, NULL);
}

static za_sample* za_sample_wrap(float* frames, ma_uint64 frameCount, ma_uint32 channels, ma_uint32 sampleRate)
{
    za_sample* sample = (za_sample*)calloc(1, sizeof(za_sample));
    if (sample == NULL)
        return NULL;
    sample->frames = frames;
    sample->frameCount = frameCount;
    sample->channels = channels;
    sample->sampleRate = sampleRate;
    sample->references = 1;
    return sample;
}

/* Copies the frames. */
ZA_API za_sample* zaudio_sample_create(const float* frames, ma_uint64 frameCount, ma_uint32 channels, ma_uint32 sampleRate)
{
    size_t bytes = (size_t)(frameCount * channels) * sizeof(float);
    float* copy = (float*)ma_malloc(bytes, NULL);
    za_sample* sample;
    if (copy == NULL)
        return NULL;
    memcpy(copy, frames, bytes);
    sample = za_sample_wrap(copy, frameCount, channels, sampleRate);
    if (sample == NULL)
        ma_free(copy, NULL);
    return sample;
}

/* Decodes a whole wav, flac or mp3 file image; channels and rate stay as in the file. */
ZA_API za_sample* zaudio_sample_decode(const void* data, ma_uint64 size, ma_int32* resultOut)
{
    ma_decoder_config config = ma_decoder_config_init(ma_format_f32, 0, 0);
    ma_uint64 frameCount = 0;
    void* frames = NULL;
    za_sample* sample;
    ma_result result = ma_decode_memory(data, (size_t)size, &config, &frameCount, &frames);
    if (result == MA_SUCCESS && frameCount == 0)
        result = MA_INVALID_FILE;
    *resultOut = result;
    if (result != MA_SUCCESS)
    {
        ma_free(frames, NULL);
        return NULL;
    }
    sample = za_sample_wrap((float*)frames, frameCount, config.channels, config.sampleRate);
    if (sample == NULL)
    {
        ma_free(frames, NULL);
        *resultOut = MA_OUT_OF_MEMORY;
    }
    return sample;
}

/* Keeps a copy of the file image; every voice decodes it as it plays. */
ZA_API za_sample* zaudio_sample_stream(const void* data, ma_uint64 size, ma_int32* resultOut)
{
    ma_decoder_config config = ma_decoder_config_init(ma_format_f32, 0, 0);
    ma_decoder decoder;
    ma_uint64 frameCount = 0;
    ma_uint32 channels, sampleRate;
    za_sample* sample;
    void* copy = ma_malloc((size_t)size, NULL);
    *resultOut = MA_OUT_OF_MEMORY;
    if (copy == NULL)
        return NULL;
    memcpy(copy, data, (size_t)size);
    *resultOut = ma_decoder_init_memory(copy, (size_t)size, &config, &decoder);
    if (*resultOut != MA_SUCCESS)
    {
        ma_free(copy, NULL);
        return NULL;
    }
    channels = decoder.outputChannels;
    sampleRate = decoder.outputSampleRate;
    *resultOut = ma_decoder_get_length_in_pcm_frames(&decoder, &frameCount);
    ma_decoder_uninit(&decoder);
    if (*resultOut == MA_SUCCESS && frameCount == 0)
        *resultOut = MA_INVALID_FILE;
    sample = *resultOut == MA_SUCCESS ? za_sample_wrap(NULL, frameCount, channels, sampleRate) : NULL;
    if (sample == NULL)
    {
        ma_free(copy, NULL);
        return NULL;
    }
    sample->encoded = copy;
    sample->encodedSize = (size_t)size;
    return sample;
}

ZA_API void zaudio_sample_info(const za_sample* sample, ma_uint64* frameCount, ma_uint32* channels, ma_uint32* sampleRate)
{
    *frameCount = sample->frameCount;
    *channels = sample->channels;
    *sampleRate = sample->sampleRate;
}

/* Drops the caller's reference; the data goes when the last voice playing it is freed. */
ZA_API void zaudio_sample_release(za_sample* sample)
{
    if (--sample->references > 0)
        return;
    ma_free(sample->frames, NULL);
    ma_free(sample->encoded, NULL);
    free(sample);
}

ZA_API void zaudio_voice_move(za_voice* voice, float px, float py, float pz, float vx, float vy, float vz)
{
    ma_sound_set_position(&voice->sound, px, py, pz);
    ma_sound_set_velocity(&voice->sound, vx, vy, vz);
}

/* 0 free .. 1 blocked; nothing for a voice not placed in space. */
ZA_API void zaudio_voice_occlude(za_voice* voice, float blocked)
{
    if (voice->muffled)
        ma_atomic_float_set(&voice->muffle.target, blocked);
}

/* Glides there within 10 ms. */
ZA_API void zaudio_voice_volume(za_voice* voice, float volume)
{
    ma_sound_set_volume(&voice->sound, volume);
}

/* Frames mixed so far: the clock of za_voice_desc.startTime. */
ZA_API ma_uint64 zaudio_time(za_audio* audio)
{
    return ma_engine_get_time_in_pcm_frames(&audio->engine);
}

static void za_voice_source_free(za_voice* voice, const za_sample* sample)
{
    if (sample->encoded != NULL)
        ma_decoder_uninit(&voice->decoder);
    else
        ma_audio_buffer_ref_uninit(&voice->source);
}

/* Starts playing at the next mixed block, or at desc->startTime. NULL when miniaudio refuses (out of memory). */
ZA_API za_voice* zaudio_voice_play(za_audio* audio, za_sample* sample, const za_voice_desc* desc)
{
    static const ma_attenuation_model models[] = { ma_attenuation_model_none, ma_attenuation_model_inverse, ma_attenuation_model_linear, ma_attenuation_model_exponential };
    za_voice* voice = (za_voice*)calloc(1, sizeof(za_voice));
    ma_uint32 flags = desc->attenuation == 0 ? MA_SOUND_FLAG_NO_SPATIALIZATION : 0;
    ma_data_source* source;
    ma_result result;
    if (voice == NULL)
        return NULL;
    if (sample->encoded != NULL)
    {
        ma_decoder_config config = ma_decoder_config_init(ma_format_f32, 0, 0);
        result = ma_decoder_init_memory(sample->encoded, sample->encodedSize, &config, &voice->decoder);
        source = &voice->decoder;
    }
    else
    {
        result = ma_audio_buffer_ref_init(ma_format_f32, sample->channels, sample->frames, sample->frameCount, &voice->source);
        voice->source.sampleRate = sample->sampleRate;
        source = &voice->source;
    }
    if (result != MA_SUCCESS)
    {
        free(voice);
        return NULL;
    }
    if (ma_sound_init_from_data_source(&audio->engine, source, flags, &audio->buses[desc->bus], &voice->sound) != MA_SUCCESS)
    {
        za_voice_source_free(voice, sample);
        free(voice);
        return NULL;
    }
    voice->sample = sample;
    sample->references++;
    if (desc->attenuation != 0 && za_muffle_init(&audio->engine, &audio->muffle, desc->occlusion, &voice->muffle) == MA_SUCCESS)
    {
        voice->muffled = MA_TRUE;
        ma_node_attach_output_bus(&voice->muffle.base, 0, &audio->buses[desc->bus], 0);
        ma_node_attach_output_bus(&voice->sound, 0, &voice->muffle.base, 0);
    }
    ma_sound_set_volume(&voice->sound, desc->volume);
    ma_sound_set_pitch(&voice->sound, desc->pitch);
    ma_sound_set_looping(&voice->sound, desc->loop ? MA_TRUE : MA_FALSE);
    if (desc->attenuation != 0)
    {
        ma_sound_set_attenuation_model(&voice->sound, models[desc->attenuation]);
        ma_sound_set_min_distance(&voice->sound, desc->minDistance);
        ma_sound_set_max_distance(&voice->sound, desc->maxDistance);
        ma_sound_set_rolloff(&voice->sound, desc->rolloff);
        ma_sound_set_doppler_factor(&voice->sound, desc->doppler);
        zaudio_voice_move(voice, desc->position[0], desc->position[1], desc->position[2], desc->velocity[0], desc->velocity[1], desc->velocity[2]);
    }
    if (desc->startTime != 0)
        ma_sound_set_start_time_in_pcm_frames(&voice->sound, desc->startTime);
    ma_sound_start(&voice->sound);
    return voice;
}

ZA_API void zaudio_voice_stop(za_voice* voice, ma_uint32 fadeMilliseconds)
{
    voice->stopping = MA_TRUE;
    ma_sound_stop_with_fade_in_milliseconds(&voice->sound, fadeMilliseconds);
}

ZA_API ma_int32 zaudio_voice_finished(const za_voice* voice)
{
    return ma_sound_at_end(&voice->sound) || (voice->stopping && !ma_sound_is_playing(&voice->sound));
}

ZA_API void zaudio_voice_free(za_voice* voice)
{
    ma_sound_uninit(&voice->sound);
    if (voice->muffled)
        ma_node_uninit(&voice->muffle.base, NULL);
    za_voice_source_free(voice, voice->sample);
    zaudio_sample_release(voice->sample);
    free(voice);
}

ZA_API void zaudio_set_listener(za_audio* audio, const float* position, const float* forward, const float* up, const float* velocity)
{
    ma_engine_listener_set_position(&audio->engine, 0, position[0], position[1], position[2]);
    ma_engine_listener_set_direction(&audio->engine, 0, forward[0], forward[1], forward[2]);
    ma_engine_listener_set_world_up(&audio->engine, 0, up[0], up[1], up[2]);
    ma_engine_listener_set_velocity(&audio->engine, 0, velocity[0], velocity[1], velocity[2]);
}

ZA_API void zaudio_set_master_volume(za_audio* audio, float volume)
{
    ma_engine_set_volume(&audio->engine, volume);
}

ZA_API void zaudio_set_bus_volume(za_audio* audio, ma_int32 bus, float volume)
{
    ma_sound_group_set_volume(&audio->buses[bus], volume);
}

/* A paused bus keeps its voices where they are. */
ZA_API void zaudio_set_bus_paused(za_audio* audio, ma_int32 bus, ma_int32 paused)
{
    if (paused)
        ma_sound_group_stop(&audio->buses[bus]);
    else
        ma_sound_group_start(&audio->buses[bus]);
}

static float za_clamp(float value, float low, float high)
{
    return value < low ? low : value > high ? high : value;
}

/* What a fully blocked voice keeps: the frequencies below cutoff (Hz) and this share of its volume. */
ZA_API void zaudio_set_occlusion(za_audio* audio, float cutoff, float volume)
{
    ma_atomic_float_set(&audio->muffle.cutoff, za_clamp(cutoff, 20.0f, ZA_MUFFLE_OPEN));
    ma_atomic_float_set(&audio->muffle.volume, za_clamp(volume, 0.0f, 1.0f));
}

ZA_API void zaudio_set_reverb(za_audio* audio, float wet, float decay, float damping, float preDelay)
{
    ma_atomic_float_set(&audio->room.reverbWet, za_clamp(wet, 0.0f, 1.0f));
    ma_atomic_float_set(&audio->room.reverbDecay, za_clamp(decay, 0.05f, 30.0f));
    ma_atomic_float_set(&audio->room.reverbDamping, za_clamp(damping, 0.0f, 0.95f));
    ma_atomic_float_set(&audio->room.reverbPreDelay, za_clamp(preDelay, 0.0f, ZA_MAX_PRE_DELAY));
}

ZA_API void zaudio_set_echo(za_audio* audio, float mix, float delay, float decay)
{
    ma_atomic_float_set(&audio->room.echoMix, za_clamp(mix, 0.0f, 1.0f));
    ma_atomic_float_set(&audio->room.echoDelay, za_clamp(delay, 0.0f, ZA_MAX_ECHO_DELAY));
    ma_atomic_float_set(&audio->room.echoDecay, za_clamp(decay, 0.0f, 0.95f));
}
