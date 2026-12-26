/*
 * libwebp over an image (eng/bench/programs.sh): lossy and lossless compression, the decompression of what each
 * made, and an image made smaller. What a compressor of images does that one of bytes does not is arithmetic on
 * blocks of points: transforms, predictions, sums of differences. The library has that in C and, for the processors
 * it knows, by their instructions for vectors: SSE2 on the host (what clang takes any x86-64 to have) and NEON for
 * AArch64, both as intrinsics.
 *
 * Lossless compression is given a quarter of the image: a point takes it several times as long.
 */
#include "bench.h"
#include "photo.h"
#include "webp/decode.h"
#include "webp/encode.h"

#define WIDTH 1024
#define HEIGHT 768

static unsigned char *photo, *decoded;
static WebPMemoryWriter lossy, lossless, *written;
static WebPPicture whole, smaller;
static WebPConfig config;
static int width, height;

static void encode_pass(void)
{
	WebPPicture picture;
	if (!WebPPictureInit(&picture)) bench_fail("webp", "WebPPictureInit");
	picture.width = width;
	picture.height = height;
	picture.use_argb = config.lossless;
	if (!WebPPictureImportRGB(&picture, photo, WIDTH * 3)) bench_fail("webp", "WebPPictureImportRGB");

	WebPMemoryWriterClear(written);
	picture.writer = WebPMemoryWrite;
	picture.custom_ptr = written;
	if (!WebPEncode(&config, &picture)) bench_fail("webp", "WebPEncode");
	WebPPictureFree(&picture);
}

static uint64_t encode_check(void) { return bench_hash(written->mem, written->size); }

static void decode_pass(void)
{
	if (!WebPDecodeRGBInto(written->mem, written->size, decoded, WIDTH * HEIGHT * 3, width * 3))
		bench_fail("webp", "WebPDecodeRGBInto");
}

static uint64_t decode_check(void)
{
	if (config.lossless)
		for (int y = 0; y < height; y++)
			if (memcmp(decoded + y * width * 3, photo + y * WIDTH * 3, (size_t)width * 3))
				bench_fail("webp", "what was decompressed is not the image");
	return bench_hash(decoded, (size_t)width * height * 3);
}

static void scale_pass(void)
{
	WebPPictureFree(&smaller);
	if (!WebPPictureCopy(&whole, &smaller) || !WebPPictureRescale(&smaller, WIDTH * 3 / 8, 0))
		bench_fail("webp", "WebPPictureRescale");
}

static uint64_t scale_check(void)
{
	uint64_t hash = 0;
	for (int y = 0; y < smaller.height; y++)
		hash = hash * 31 + bench_hash(smaller.argb + (size_t)y * smaller.argb_stride, (size_t)smaller.width * 4);
	return hash;
}

/* The two ways to compress, and what each made decompressed */
static void both(const char *encode, const char *decode, WebPMemoryWriter *to)
{
	written = to;
	WebPMemoryWriterInit(to);
	bench_path(encode, encode_pass, encode_check);
	if (!bench_chosen(decode)) return;
	encode_pass();
	bench_path(decode, decode_pass, decode_check);
}

int main(int argc, char **argv)
{
	bench_begin(argc, argv, 0);
	photo = bench_allocate(WIDTH * HEIGHT * 3);
	decoded = bench_allocate(WIDTH * HEIGHT * 3);
	photo_make(photo, WIDTH, HEIGHT);

	if (!WebPConfigInit(&config)) bench_fail("webp", "WebPConfigInit");
	width = WIDTH, height = HEIGHT;
	both("webp.lossy.encode", "webp.lossy.decode", &lossy);

	config.lossless = 1;
	width = WIDTH / 2, height = HEIGHT / 2;
	both("webp.lossless.encode", "webp.lossless.decode", &lossless);

	if (!WebPPictureInit(&whole) || !WebPPictureInit(&smaller)) bench_fail("webp", "WebPPictureInit");
	whole.width = WIDTH;
	whole.height = HEIGHT;
	whole.use_argb = 1;
	if (!WebPPictureImportRGB(&whole, photo, WIDTH * 3)) bench_fail("webp", "WebPPictureImportRGB");
	bench_path("webp.scale", scale_pass, scale_check);
	return 0;
}
