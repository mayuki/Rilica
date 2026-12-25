/*
 * LZ4 over the input (eng/bench/programs.sh): compression as it is by default and at level 9 (the high-compression
 * half of the library), and decompression. The data is the library's frame format, as the lz4 tool writes it,
 * and goes through its streams in pieces of 64 KiB.
 */
#include "bench.h"
#include "lz4frame.h"

#define BUFFER (64u << 10)

static LZ4F_cctx *compressor;
static LZ4F_dctx *decompressor;
static unsigned char *compressed, *decompressed;
static size_t compressed_size, compressed_capacity, decompressed_size;
static int level;

static size_t least(size_t a, size_t b) { return a < b ? a : b; }

static size_t made(size_t result)
{
	if (LZ4F_isError(result)) bench_fail("lz4", LZ4F_getErrorName(result));
	return result;
}

static void compress_pass(void)
{
	LZ4F_preferences_t preferences = LZ4F_INIT_PREFERENCES;
	size_t at = 0;
	preferences.compressionLevel = level;
	preferences.frameInfo.contentChecksumFlag = LZ4F_contentChecksumEnabled;

	compressed_size = made(LZ4F_compressBegin(compressor, compressed, compressed_capacity, &preferences));
	for (; at < bench_input_size; at += BUFFER)
		compressed_size += made(LZ4F_compressUpdate(compressor, compressed + compressed_size,
			compressed_capacity - compressed_size, bench_input + at, least(BUFFER, bench_input_size - at), 0));
	compressed_size += made(LZ4F_compressEnd(compressor, compressed + compressed_size,
		compressed_capacity - compressed_size, 0));
}

static uint64_t compress_check(void) { return bench_hash(compressed, compressed_size); }

static void decompress_pass(void)
{
	size_t taken = 0;
	LZ4F_resetDecompressionContext(decompressor);

	decompressed_size = 0;
	while (taken < compressed_size) {
		size_t given = least(BUFFER, compressed_size - taken), room = least(BUFFER, bench_input_size - decompressed_size);
		made(LZ4F_decompress(decompressor, decompressed + decompressed_size, &room, compressed + taken, &given, 0));
		if (!given && !room) bench_fail("lz4", "the frame is longer than the input");
		decompressed_size += room;
		taken += given;
	}
}

static uint64_t decompress_check(void)
{
	if (decompressed_size != bench_input_size || memcmp(decompressed, bench_input, bench_input_size))
		bench_fail("lz4", "what was decompressed is not the input");
	return bench_hash(decompressed, decompressed_size);
}

int main(int argc, char **argv)
{
	LZ4F_preferences_t preferences = LZ4F_INIT_PREFERENCES;
	bench_begin(argc, argv, 1);
	compressed_capacity = LZ4F_compressBound(BUFFER, &preferences) * (bench_input_size / BUFFER + 2) + LZ4F_HEADER_SIZE_MAX;
	compressed = bench_allocate(compressed_capacity);
	decompressed = bench_allocate(bench_input_size);
	made(LZ4F_createCompressionContext(&compressor, LZ4F_VERSION));
	made(LZ4F_createDecompressionContext(&decompressor, LZ4F_VERSION));

	level = 9;
	bench_path("lz4.compress.9", compress_pass, compress_check);

	/* Last of the two, since its output is what is decompressed */
	level = 0;
	bench_path("lz4.compress", compress_pass, compress_check);
	if (bench_chosen("lz4.decompress")) {
		compress_pass();
		bench_path("lz4.decompress", decompress_pass, decompress_check);
	}

	LZ4F_freeCompressionContext(compressor);
	LZ4F_freeDecompressionContext(decompressor);
	return 0;
}
