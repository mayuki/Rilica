/*
 * bzip2 over the input (eng/bench/programs.sh): compression in blocks of 900 kB, which is sorting for the most
 * part, and decompression. They are given the first 4 MiB of the input only, since a byte takes them long, through
 * buffers of 64 KiB.
 */
#include "bench.h"
#include "bzlib.h"

#define BUFFER (64u << 10)

static char *compressed, *decompressed;
static size_t compressed_size, compressed_capacity, decompressed_size, source_size;

static unsigned part(size_t left) { return left < BUFFER ? (unsigned)left : BUFFER; }

static void compress_pass(void)
{
	bz_stream stream = { 0 };
	size_t taken = 0;
	int result;
	if (BZ2_bzCompressInit(&stream, 9, 0, 0) != BZ_OK) bench_fail("bzip2", "BZ2_bzCompressInit");

	stream.next_out = compressed;
	compressed_size = 0;
	do {
		int last = source_size - taken <= BUFFER;
		stream.next_in = (char *)bench_input + taken;
		stream.avail_in = part(source_size - taken);
		taken += stream.avail_in;
		do {
			stream.avail_out = part(compressed_capacity - compressed_size);
			result = BZ2_bzCompress(&stream, last ? BZ_FINISH : BZ_RUN);
			if (result < 0) bench_fail("bzip2", "BZ2_bzCompress");
			compressed_size = (size_t)(stream.next_out - compressed);
		} while (stream.avail_out == 0);
	} while (result != BZ_STREAM_END);
	BZ2_bzCompressEnd(&stream);
}

static uint64_t compress_check(void) { return bench_hash(compressed, compressed_size); }

static void decompress_pass(void)
{
	bz_stream stream = { 0 };
	size_t taken = 0;
	int result;
	if (BZ2_bzDecompressInit(&stream, 0, 0) != BZ_OK) bench_fail("bzip2", "BZ2_bzDecompressInit");

	stream.next_out = decompressed;
	decompressed_size = 0;
	do {
		stream.next_in = compressed + taken;
		stream.avail_in = part(compressed_size - taken);
		taken += stream.avail_in;
		do {
			stream.avail_out = part(source_size - decompressed_size);
			result = BZ2_bzDecompress(&stream);
			if (result < 0) bench_fail("bzip2", "BZ2_bzDecompress");
			decompressed_size = (size_t)(stream.next_out - decompressed);
		} while (stream.avail_out == 0 && result != BZ_STREAM_END);
	} while (result != BZ_STREAM_END && taken < compressed_size);
	BZ2_bzDecompressEnd(&stream);
}

static uint64_t decompress_check(void)
{
	if (decompressed_size != source_size || memcmp(decompressed, bench_input, source_size))
		bench_fail("bzip2", "what was decompressed is not the input");
	return bench_hash(decompressed, decompressed_size);
}

int main(int argc, char **argv)
{
	bench_begin(argc, argv, 1);
	source_size = bench_input_size < (4u << 20) ? bench_input_size : 4u << 20;
	compressed_capacity = source_size + source_size / 100 + 600 + BUFFER;
	compressed = bench_allocate(compressed_capacity);
	decompressed = bench_allocate(source_size);

	bench_path("bzip2.compress", compress_pass, compress_check);
	if (bench_chosen("bzip2.decompress")) {
		compress_pass();
		bench_path("bzip2.decompress", decompress_pass, decompress_check);
	}
	return 0;
}
