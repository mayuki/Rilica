/*
 * Loops over arrays (eng/bench/programs.sh), of the kinds that a compiler makes vectors of where its target has
 * them: bytes that are summed, counted and changed one by one, samples of sound that are mixed, the points of an
 * image that are blended and made gray, and floating point numbers in the three forms a numeric program has most
 * (a scaled sum of two arrays, a length, a product of matrices). No library: the loops are the driver's own, so
 * what is measured is what the compiler and the runtime make of them. The bytes are the input; the rest is made
 * from it.
 *
 * Compiled for WebAssembly without its vectors (-msimd128) the loops are scalar: a subject of each kind is what
 * shows what vectors give.
 */
#include "bench.h"
#include <math.h>

#define NOINLINE __attribute__((noinline))

/* The numbers of elements: a pass of any path takes milliseconds */
#define SAMPLES (2u << 20)
#define PIXELS (1u << 20)
#define REALS (1u << 20)
#define ORDER 160

static unsigned char *text;
static int16_t *left, *right, *mixed;
static unsigned char *image, *under, *blended, *gray;
static int32_t *numbers;
static float *xs, *ys, *lengths;
static double *a, *b, *product;
static uint64_t result;

/* ---- Bytes ---- */

/* (Sums of 32 bits, which wrap: with sums of 64 the compiler takes two bytes at a time) */
static NOINLINE uint32_t sum(const unsigned char *bytes, size_t count)
{
	uint32_t total = 0;
	for (size_t i = 0; i < count; i++) total += bytes[i];
	return total;
}

static NOINLINE uint32_t count_of(const unsigned char *bytes, size_t count, unsigned char wanted)
{
	uint32_t found = 0;
	for (size_t i = 0; i < count; i++) found += bytes[i] == wanted;
	return found;
}

static NOINLINE void upper(unsigned char *restrict to, const unsigned char *restrict from, size_t count)
{
	for (size_t i = 0; i < count; i++) {
		unsigned char c = from[i];
		to[i] = c >= 'a' && c <= 'z' ? (unsigned char)(c - 32) : c;
	}
}

static void sum_pass(void) { result = sum(bench_input, bench_input_size); }
static void count_pass(void) { result = count_of(bench_input, bench_input_size, '\n'); }
static void upper_pass(void) { upper(text, bench_input, bench_input_size); }
static uint64_t result_check(void) { return result; }
static uint64_t upper_check(void) { return bench_hash(text, bench_input_size); }

/* ---- Integers ---- */

static NOINLINE int32_t greatest(const int32_t *values, size_t count)
{
	int32_t most = values[0];
	for (size_t i = 1; i < count; i++) most = values[i] > most ? values[i] : most;
	return most;
}

/* Two sounds of 16 bits as one, each by its share of 256, and kept within 16 bits */
static NOINLINE void mix(int16_t *restrict to, const int16_t *restrict first, const int16_t *restrict second, size_t count, int share)
{
	for (size_t i = 0; i < count; i++) {
		int sample = (first[i] * share + second[i] * (256 - share)) >> 7;
		to[i] = (int16_t)(sample > 32767 ? 32767 : sample < -32768 ? -32768 : sample);
	}
}

static void max_pass(void) { result = (uint64_t)(int64_t)greatest(numbers, SAMPLES); }
static void mix_pass(void) { mix(mixed, left, right, SAMPLES, 150); }
static uint64_t mix_check(void) { return bench_hash(mixed, SAMPLES * sizeof *mixed); }

/* ---- An image of four bytes a point: red, green, blue and how much of it covers what is under it ---- */

static NOINLINE void blend(unsigned char *restrict to, const unsigned char *restrict over, const unsigned char *restrict below, size_t points)
{
	for (size_t i = 0; i < points; i++) {
		unsigned cover = over[4 * i + 3];
		for (int c = 0; c < 3; c++)
			to[4 * i + c] = (unsigned char)((over[4 * i + c] * cover + below[4 * i + c] * (255 - cover) + 128) >> 8);
		to[4 * i + 3] = 255;
	}
}

static NOINLINE void to_gray(unsigned char *restrict to, const unsigned char *restrict from, size_t points)
{
	for (size_t i = 0; i < points; i++)
		to[i] = (unsigned char)((from[4 * i] * 77 + from[4 * i + 1] * 150 + from[4 * i + 2] * 29 + 128) >> 8);
}

static void blend_pass(void) { blend(blended, image, under, PIXELS); }
static void gray_pass(void) { to_gray(gray, image, PIXELS); }
static uint64_t blend_check(void) { return bench_hash(blended, PIXELS * 4); }
static uint64_t gray_check(void) { return bench_hash(gray, PIXELS); }

/* ---- Floating point numbers ---- */

static NOINLINE void saxpy(float *restrict y, const float *restrict x, float by, size_t count)
{
	for (size_t i = 0; i < count; i++) y[i] = by * x[i] + y[i];
}

static NOINLINE void length(float *restrict to, const float *restrict x, const float *restrict y, size_t count)
{
	for (size_t i = 0; i < count; i++) to[i] = sqrtf(x[i] * x[i] + y[i] * y[i]);
}

/* The product of two square matrices, with the innermost loop along the rows of both */
static NOINLINE void multiply(double *restrict to, const double *restrict m, const double *restrict n, int order)
{
	memset(to, 0, (size_t)order * order * sizeof *to);
	for (int i = 0; i < order; i++)
		for (int k = 0; k < order; k++) {
			double by = m[i * order + k];
			for (int j = 0; j < order; j++) to[i * order + j] += by * n[k * order + j];
		}
}

static void saxpy_pass(void)
{
	/* (the sum is put back to where it began, so that every pass adds to the same numbers) */
	for (size_t i = 0; i < REALS; i++) lengths[i] = ys[i];
	saxpy(lengths, xs, 0.75f, REALS);
}

static void length_pass(void) { length(lengths, xs, ys, REALS); }
static void matrix_pass(void) { multiply(product, a, b, ORDER); }
static uint64_t reals_check(void) { return bench_hash(lengths, REALS * sizeof *lengths); }
static uint64_t matrix_check(void) { return bench_hash(product, ORDER * ORDER * sizeof *product); }

int main(int argc, char **argv)
{
	uint32_t state = 2463534242u;
	bench_begin(argc, argv, 1);
	if (bench_input_size < 4 * PIXELS || bench_input_size < SAMPLES * sizeof *left) bench_fail("vector", "the input is too short");

	/* The sounds, the images and the numbers are the input's bytes, taken as they come */
	text = bench_allocate(bench_input_size);
	left = bench_allocate(SAMPLES * sizeof *left);
	right = bench_allocate(SAMPLES * sizeof *right);
	mixed = bench_allocate(SAMPLES * sizeof *mixed);
	numbers = bench_allocate(SAMPLES * sizeof *numbers);
	image = bench_allocate(PIXELS * 4);
	under = bench_allocate(PIXELS * 4);
	blended = bench_allocate(PIXELS * 4);
	gray = bench_allocate(PIXELS);
	memcpy(left, bench_input, SAMPLES * sizeof *left);
	memcpy(right, bench_input + bench_input_size - SAMPLES * sizeof *right, SAMPLES * sizeof *right);
	memcpy(image, bench_input, PIXELS * 4);
	memcpy(under, bench_input + bench_input_size - PIXELS * 4, PIXELS * 4);
	for (size_t i = 0; i < SAMPLES; i++) {
		state ^= state << 13, state ^= state >> 17, state ^= state << 5;
		numbers[i] = (int32_t)(state ^ bench_input[i]) >> 4;
	}

	xs = bench_allocate(REALS * sizeof *xs);
	ys = bench_allocate(REALS * sizeof *ys);
	lengths = bench_allocate(REALS * sizeof *lengths);
	for (size_t i = 0; i < REALS; i++) {
		xs[i] = (float)bench_input[i] / 16 - 4;
		ys[i] = (float)bench_input[bench_input_size - 1 - i] / 32 + 1;
	}

	a = bench_allocate(ORDER * ORDER * sizeof *a);
	b = bench_allocate(ORDER * ORDER * sizeof *b);
	product = bench_allocate(ORDER * ORDER * sizeof *product);
	for (size_t i = 0; i < ORDER * ORDER; i++) {
		a[i] = (double)bench_input[3 * i] / 64 - 1;
		b[i] = (double)bench_input[5 * i + 1] / 128 + 0.5;
	}

	bench_path("vector.sum", sum_pass, result_check);
	bench_path("vector.count", count_pass, result_check);
	bench_path("vector.upper", upper_pass, upper_check);
	bench_path("vector.max", max_pass, result_check);
	bench_path("vector.mix", mix_pass, mix_check);
	bench_path("vector.blend", blend_pass, blend_check);
	bench_path("vector.gray", gray_pass, gray_check);
	bench_path("vector.saxpy", saxpy_pass, reals_check);
	bench_path("vector.length", length_pass, reals_check);
	bench_path("vector.matrix", matrix_pass, matrix_check);
	return 0;
}
