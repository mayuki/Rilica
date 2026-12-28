/*
 * Opus (eng/bench/programs.sh): two seconds of stereo sound encoded and decoded as music, which its codec CELT does by a
 * transform and numbers of floating point, and as speech, which SILK does by predictions and integers that stop at the ends of
 * their type.
 */
#include "bench.h"
#include "opus.h"

enum { RATE = 48000, FRAMES = 2 * RATE, STEP = RATE / 50, STEPS = FRAMES / STEP, MOST = 1500 };

static int16_t *sound, *heard;
static unsigned char packets[STEPS][MOST];
static int sizes[STEPS];
static int is_speech;
static OpusEncoder *encoder;
static OpusDecoder *decoder;

/* What a sine is nearly, of a phase that is one for a turn: by products and sums alone, which are the same everywhere */
static double wave(double phase)
{
	double x = 2 * (phase - (double)(int64_t)phase) - 1;
	return -4 * x * (1 - (x < 0 ? -x : x));
}

/* Two voices that glide, with overtones, and a noise that comes and goes */
static void make_sound(void)
{
	double first = 0, second = 0, low = 0;
	uint32_t seed = 1;
	for (int i = 0; i < FRAMES; i++) {
		double t = (double)i / RATE, loud = 0.6 + 0.4 * wave(t * 0.8);
		first += (220 + 110 * wave(t * 0.2)) / RATE;
		second += (330 + 40 * wave(t * 0.33)) / RATE;
		seed = seed * 1664525 + 1013904223;
		low += ((int32_t)seed / 2147483648.0 - low) * 0.3;
		double left = wave(first) + 0.4 * wave(2 * first) + 0.2 * wave(5 * first), right = wave(second) + 0.3 * wave(3 * second);
		double noise = low * (0.3 + 0.3 * wave(t * 0.5));
		sound[2 * i] = (int16_t)((left * loud + noise + 0.2 * right) * 9000);
		sound[2 * i + 1] = (int16_t)((right * loud + 0.7 * noise + 0.2 * left) * 9000);
	}
}

static void encode(void)
{
	opus_encoder_init(encoder, RATE, 2, is_speech ? OPUS_APPLICATION_VOIP : OPUS_APPLICATION_AUDIO);
	opus_encoder_ctl(encoder, OPUS_SET_BITRATE(is_speech ? 24000 : 128000));
	opus_encoder_ctl(encoder, OPUS_SET_COMPLEXITY(10));
	if (is_speech) {
		opus_encoder_ctl(encoder, OPUS_SET_SIGNAL(OPUS_SIGNAL_VOICE));
		opus_encoder_ctl(encoder, OPUS_SET_MAX_BANDWIDTH(OPUS_BANDWIDTH_WIDEBAND));
	}
	for (int i = 0; i < STEPS; i++) {
		sizes[i] = opus_encode(encoder, sound + 2 * STEP * i, STEP, packets[i], MOST);
		if (sizes[i] < 0) bench_fail("opus", opus_strerror(sizes[i]));
	}
}

static uint64_t encoded(void)
{
	uint64_t hash = 0;
	for (int i = 0; i < STEPS; i++) hash = hash * 31 + bench_hash(packets[i], (size_t)sizes[i]);
	return hash;
}

static void decode(void)
{
	opus_decoder_init(decoder, RATE, 2);
	for (int i = 0; i < STEPS; i++)
		if (opus_decode(decoder, packets[i], sizes[i], heard + 2 * STEP * i, STEP, 0) != STEP) bench_fail("opus", "a packet was not decoded");
}

static uint64_t decoded(void) { return bench_hash(heard, FRAMES * 2 * sizeof *heard); }

int main(int argc, char **argv)
{
	bench_begin(argc, argv, 0);
	sound = bench_allocate(FRAMES * 2 * sizeof *sound);
	heard = bench_allocate(FRAMES * 2 * sizeof *heard);
	encoder = bench_allocate((size_t)opus_encoder_get_size(2));
	decoder = bench_allocate((size_t)opus_decoder_get_size(2));
	make_sound();

	bench_path("opus.music.encode", encode, encoded);
	if (bench_chosen("opus.music.decode")) encode();
	bench_path("opus.music.decode", decode, decoded);

	is_speech = 1;
	bench_path("opus.speech.encode", encode, encoded);
	if (bench_chosen("opus.speech.decode")) encode();
	bench_path("opus.speech.decode", decode, decoded);
	return 0;
}
