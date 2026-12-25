/*
 * zlib over the input (eng/bench/programs.sh): deflate at three levels, inflate, and the two checksums. The input
 * and the output go through buffers of 64 KiB, as a tool that compresses a file passes them.
 *
 * Level 9 is given the first 4 MiB of the input only: a byte takes it three times as long as level 6.
 */
#include "bench.h"
#include "zlib.h"

#define BUFFER (64u << 10)

static unsigned char *deflated, *inflated;
static size_t deflated_size, deflated_capacity, inflated_size, source_size;
static int level;
static uLong checksum;

/* The least of two sizes, as the width that zlib counts a buffer in */
static uInt part(size_t left) { return left < BUFFER ? (uInt)left : BUFFER; }

static void deflate_pass(void)
{
	z_stream stream = { 0 };
	size_t taken = 0;
	int result;
	if (deflateInit(&stream, level) != Z_OK) bench_fail("zlib", "deflateInit");

	stream.next_out = deflated;
	deflated_size = 0;
	do {
		int last = source_size - taken <= BUFFER;
		stream.next_in = bench_input + taken;
		stream.avail_in = part(source_size - taken);
		taken += stream.avail_in;
		do {
			stream.avail_out = part(deflated_capacity - deflated_size);
			result = deflate(&stream, last ? Z_FINISH : Z_NO_FLUSH);
			if (result == Z_STREAM_ERROR) bench_fail("zlib", "deflate");
			deflated_size = (size_t)(stream.next_out - deflated);
		} while (stream.avail_out == 0);
	} while (result != Z_STREAM_END);
	deflateEnd(&stream);
}

static uint64_t deflate_check(void) { return bench_hash(deflated, deflated_size); }

static void inflate_pass(void)
{
	z_stream stream = { 0 };
	size_t taken = 0;
	int result;
	if (inflateInit(&stream) != Z_OK) bench_fail("zlib", "inflateInit");

	stream.next_out = inflated;
	inflated_size = 0;
	do {
		stream.next_in = deflated + taken;
		stream.avail_in = part(deflated_size - taken);
		taken += stream.avail_in;
		do {
			stream.avail_out = part(bench_input_size - inflated_size);
			result = inflate(&stream, Z_NO_FLUSH);
			if (result != Z_OK && result != Z_STREAM_END && result != Z_BUF_ERROR) bench_fail("zlib", "inflate");
			inflated_size = (size_t)(stream.next_out - inflated);
		} while (stream.avail_out == 0 && result != Z_STREAM_END);
	} while (result != Z_STREAM_END && taken < deflated_size);
	inflateEnd(&stream);
}

static uint64_t inflate_check(void)
{
	if (inflated_size != bench_input_size || memcmp(inflated, bench_input, bench_input_size))
		bench_fail("zlib", "what was inflated is not the input");
	return bench_hash(inflated, inflated_size);
}

static void crc32_pass(void)
{
	checksum = crc32(0, Z_NULL, 0);
	for (size_t at = 0; at < bench_input_size; at += BUFFER)
		checksum = crc32(checksum, bench_input + at, part(bench_input_size - at));
}

static void adler32_pass(void)
{
	checksum = adler32(0, Z_NULL, 0);
	for (size_t at = 0; at < bench_input_size; at += BUFFER)
		checksum = adler32(checksum, bench_input + at, part(bench_input_size - at));
}

static uint64_t checksum_check(void) { return checksum; }

int main(int argc, char **argv)
{
	bench_begin(argc, argv, 1);
	deflated_capacity = deflateBound(0, (uLong)bench_input_size) + BUFFER;
	deflated = bench_allocate(deflated_capacity);
	inflated = bench_allocate(bench_input_size);

	source_size = bench_input_size < (4u << 20) ? bench_input_size : 4u << 20;
	level = 9;
	bench_path("zlib.deflate.9", deflate_pass, deflate_check);

	source_size = bench_input_size;
	level = 1;
	bench_path("zlib.deflate.1", deflate_pass, deflate_check);

	/* Last of the three, since its output is what is inflated */
	level = 6;
	bench_path("zlib.deflate.6", deflate_pass, deflate_check);
	if (bench_chosen("zlib.inflate")) {
		deflate_pass();
		bench_path("zlib.inflate", inflate_pass, inflate_check);
	}

	bench_path("zlib.crc32", crc32_pass, checksum_check);
	bench_path("zlib.adler32", adler32_pass, checksum_check);
	return 0;
}
