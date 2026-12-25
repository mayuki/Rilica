/*
 * Zstandard over the input (eng/bench/programs.sh): compression at four levels, which are four of its strategies
 * (1 fast, 3 double fast, 9 lazy, 19 optimal), and decompression. The input and the output go through the
 * library's streams in the sizes it recommends, and the contexts are made once, as a program that compresses much
 * keeps them.
 *
 * Level 19 is given the first 1 MiB of the input only: it takes a hundred times as long for a byte as level 1.
 */
#include "bench.h"
#include "zstd.h"

static ZSTD_CCtx *compressor;
static ZSTD_DCtx *decompressor;
static unsigned char *compressed, *decompressed;
static size_t compressed_size, compressed_capacity, decompressed_size, source_size;
static int level;

static size_t least(size_t a, size_t b) { return a < b ? a : b; }

static void compress_pass(void)
{
	size_t step = ZSTD_CStreamInSize(), taken = 0, left;
	ZSTD_outBuffer output = { compressed, compressed_capacity, 0 };
	ZSTD_CCtx_reset(compressor, ZSTD_reset_session_only);
	ZSTD_CCtx_setParameter(compressor, ZSTD_c_compressionLevel, level);

	do {
		ZSTD_inBuffer input = { bench_input + taken, least(step, source_size - taken), 0 };
		int last = taken + input.size == source_size;
		do {
			left = ZSTD_compressStream2(compressor, &output, &input, last ? ZSTD_e_end : ZSTD_e_continue);
			if (ZSTD_isError(left)) bench_fail("zstd", ZSTD_getErrorName(left));
		} while (last ? left != 0 : input.pos != input.size);
		taken += input.size;
	} while (taken < source_size);
	compressed_size = output.pos;
}

static uint64_t compress_check(void) { return bench_hash(compressed, compressed_size); }

static void decompress_pass(void)
{
	size_t step = ZSTD_DStreamInSize(), room = ZSTD_DStreamOutSize(), taken = 0;
	ZSTD_DCtx_reset(decompressor, ZSTD_reset_session_only);

	decompressed_size = 0;
	while (taken < compressed_size) {
		ZSTD_inBuffer input = { compressed + taken, least(step, compressed_size - taken), 0 };
		while (input.pos < input.size) {
			ZSTD_outBuffer output = { decompressed + decompressed_size, least(room, source_size - decompressed_size), 0 };
			size_t left = ZSTD_decompressStream(decompressor, &output, &input);
			if (ZSTD_isError(left)) bench_fail("zstd", ZSTD_getErrorName(left));
			decompressed_size += output.pos;
		}
		taken += input.size;
	}
}

static uint64_t decompress_check(void)
{
	if (decompressed_size != source_size || memcmp(decompressed, bench_input, source_size))
		bench_fail("zstd", "what was decompressed is not the input");
	return bench_hash(decompressed, decompressed_size);
}

int main(int argc, char **argv)
{
	bench_begin(argc, argv, 1);
	compressed_capacity = ZSTD_compressBound(bench_input_size);
	compressed = bench_allocate(compressed_capacity);
	decompressed = bench_allocate(bench_input_size);
	compressor = ZSTD_createCCtx();
	decompressor = ZSTD_createDCtx();
	if (!compressor || !decompressor) bench_fail("zstd", "out of memory");

	source_size = least(bench_input_size, 1u << 20);
	level = 19;
	bench_path("zstd.compress.19", compress_pass, compress_check);

	source_size = bench_input_size;
	level = 1;
	bench_path("zstd.compress.1", compress_pass, compress_check);
	level = 9;
	bench_path("zstd.compress.9", compress_pass, compress_check);

	/* Last of the four, since its output is what is decompressed */
	level = 3;
	bench_path("zstd.compress.3", compress_pass, compress_check);
	if (bench_chosen("zstd.decompress")) {
		compress_pass();
		bench_path("zstd.decompress", decompress_pass, decompress_check);
	}

	ZSTD_freeCCtx(compressor);
	ZSTD_freeDCtx(decompressor);
	return 0;
}
