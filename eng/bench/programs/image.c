/*
 * What programs do to an image, as they write it (eng/bench/programs.sh): no library, and plain C without
 * intrinsics, so what is measured is what the compiler and the runtime make of loops over points and rows. Where the
 * loops of vector.c take one element of each array at a time, these look at the points around one, look up tables by
 * what they read, and go through an image by its columns.
 */
#include "bench.h"
#include "photo.h"

#define NOINLINE __attribute__((noinline))
#define WIDTH 1280
#define HEIGHT 960
#define POINTS (WIDTH * HEIGHT)

static unsigned char *photo, *gray, *made;
static uint16_t *rows;
static size_t made_size;

static inline int within(int value, int most) { return value < 0 ? 0 : value > most ? most : value; }

/* A blur by the binomials 1 4 6 4 1, first down the columns and then along the rows; the border is left out */
static NOINLINE void blur(unsigned char *restrict to, const unsigned char *restrict from, uint16_t *restrict row, int width, int height)
{
	for (int y = 2; y < height - 2; y++) {
		const unsigned char *at = from + (size_t)y * width;
		for (int x = 0; x < width; x++)
			row[x] = (uint16_t)(at[x - 2 * width] + at[x + 2 * width] + 4 * (at[x - width] + at[x + width]) + 6 * at[x]);
		for (int x = 2; x < width - 2; x++)
			to[(size_t)y * width + x] = (unsigned char)((row[x - 2] + row[x + 2] + 4 * (row[x - 1] + row[x + 1]) + 6 * row[x] + 128) >> 8);
	}
}

/* How steep the image is at each point (Sobel): the sum of the two differences without their signs */
static NOINLINE void edges(unsigned char *restrict to, const unsigned char *restrict from, int width, int height)
{
	for (int y = 1; y < height - 1; y++) {
		const unsigned char *above = from + (size_t)(y - 1) * width, *at = above + width, *below = at + width;
		for (int x = 1; x < width - 1; x++) {
			int across = above[x + 1] - above[x - 1] + 2 * (at[x + 1] - at[x - 1]) + below[x + 1] - below[x - 1];
			int down = below[x - 1] - above[x - 1] + 2 * (below[x] - above[x]) + below[x + 1] - above[x + 1];
			int steep = abs(across) + abs(down);
			to[(size_t)y * width + x] = (unsigned char)(steep > 255 ? 255 : steep);
		}
	}
}

/* The mean of the nine points around each */
static NOINLINE void mean(unsigned char *restrict to, const unsigned char *restrict from, int width, int height)
{
	for (int y = 1; y < height - 1; y++) {
		const unsigned char *r0 = from + (size_t)(y - 1) * width, *r1 = r0 + width, *r2 = r1 + width;
		for (int x = 1; x < width - 1; x++)
			to[(size_t)y * width + x] = (unsigned char)((r0[x - 1] + r0[x] + r0[x + 1] + r1[x - 1] + r1[x] + r1[x + 1] + r2[x - 1] + r2[x] + r2[x + 1]) / 9);
	}
}

/* The middle one of the nine points around each (what takes single wrong points away): sorted by least and most */
#define ORDER(a, b) do { unsigned char t = a < b ? a : b; b = a < b ? b : a; a = t; } while (0)
static NOINLINE void median(unsigned char *restrict to, const unsigned char *restrict from, int width, int height)
{
	for (int y = 1; y < height - 1; y++) {
		const unsigned char *r0 = from + (size_t)(y - 1) * width, *r1 = r0 + width, *r2 = r1 + width;
		for (int x = 1; x < width - 1; x++) {
			unsigned char a = r0[x - 1], b = r0[x], c = r0[x + 1], d = r1[x - 1], e = r1[x], f = r1[x + 1], g = r2[x - 1], h = r2[x], i = r2[x + 1];
			ORDER(b, c); ORDER(e, f); ORDER(h, i); ORDER(a, b); ORDER(d, e); ORDER(g, h); ORDER(b, c); ORDER(e, f);
			ORDER(h, i); ORDER(a, d); ORDER(f, i); ORDER(e, h); ORDER(d, g); ORDER(b, e); ORDER(c, f); ORDER(e, h);
			ORDER(e, c); ORDER(g, e); ORDER(e, c);
			to[(size_t)y * width + x] = e;
		}
	}
}

/* The image in another size, each point mixed of the four around its place (bilinear, in fixed point) */
static NOINLINE void resize(unsigned char *restrict to, int to_width, int to_height, const unsigned char *restrict from, int width, int height)
{
	uint32_t step_x = (uint32_t)(((uint64_t)(width - 1) << 16) / (uint32_t)to_width);
	uint32_t step_y = (uint32_t)(((uint64_t)(height - 1) << 16) / (uint32_t)to_height);
	for (int y = 0; y < to_height; y++) {
		uint32_t place_y = (uint32_t)y * step_y, down = (place_y >> 8) & 255;
		const unsigned char *upper = from + (size_t)(place_y >> 16) * width * 3, *lower = upper + (size_t)width * 3;
		for (int x = 0; x < to_width; x++) {
			uint32_t place_x = (uint32_t)x * step_x, across = (place_x >> 8) & 255;
			const unsigned char *u = upper + (size_t)(place_x >> 16) * 3, *l = lower + (size_t)(place_x >> 16) * 3;
			for (int c = 0; c < 3; c++) {
				uint32_t top = u[c] * (256 - across) + u[c + 3] * across, bottom = l[c] * (256 - across) + l[c + 3] * across;
				*to++ = (unsigned char)((top * (256 - down) + bottom * down + (1u << 15)) >> 16);
			}
		}
	}
}

/* The light of an image spread over all of its range: counted, summed up, and looked up for each point */
static NOINLINE void equalize(unsigned char *restrict to, const unsigned char *restrict from, size_t points)
{
	uint32_t counts[256] = { 0 }, sum = 0;
	unsigned char table[256];
	for (size_t i = 0; i < points; i++) counts[from[i]]++;
	for (int i = 0; i < 256; i++) {
		sum += counts[i];
		table[i] = (unsigned char)(((uint64_t)sum * 255 + points / 2) / points);
	}
	for (size_t i = 0; i < points; i++) to[i] = table[from[i]];
}

/* Light and two colors (YCbCr) as a JPEG has them, and back: three bytes a point, each result kept in a byte */
static NOINLINE void to_ycc(unsigned char *restrict to, const unsigned char *restrict from, size_t points)
{
	for (size_t i = 0; i < points; i++, from += 3, to += 3) {
		int r = from[0], g = from[1], b = from[2];
		to[0] = (unsigned char)((19595 * r + 38470 * g + 7471 * b + 32768) >> 16);
		to[1] = (unsigned char)within((-11059 * r - 21709 * g + 32768 * b + (128 << 16) + 32767) >> 16, 255);
		to[2] = (unsigned char)within((32768 * r - 27439 * g - 5329 * b + (128 << 16) + 32767) >> 16, 255);
	}
}

static NOINLINE void from_ycc(unsigned char *restrict to, const unsigned char *restrict from, size_t points)
{
	for (size_t i = 0; i < points; i++, from += 3, to += 3) {
		int y = from[0] << 16, cb = from[1] - 128, cr = from[2] - 128;
		to[0] = (unsigned char)within((y + 91881 * cr + 32768) >> 16, 255);
		to[1] = (unsigned char)within((y - 22554 * cb - 46802 * cr + 32768) >> 16, 255);
		to[2] = (unsigned char)within((y + 116130 * cb + 32768) >> 16, 255);
	}
}

/* A quarter turn: what is read along a row is written down a column */
static NOINLINE void turn(unsigned char *restrict to, const unsigned char *restrict from, int width, int height)
{
	for (int y = 0; y < height; y++)
		for (int x = 0; x < width; x++) {
			const unsigned char *point = from + ((size_t)y * width + x) * 3;
			unsigned char *at = to + ((size_t)x * height + (height - 1 - y)) * 3;
			at[0] = point[0], at[1] = point[1], at[2] = point[2];
		}
}

static void blur_pass(void) { blur(made, gray, rows, WIDTH, HEIGHT); made_size = POINTS; }
static void edges_pass(void) { edges(made, gray, WIDTH, HEIGHT); made_size = POINTS; }
static void mean_pass(void) { mean(made, gray, WIDTH, HEIGHT); made_size = POINTS; }
static void median_pass(void) { median(made, gray, WIDTH, HEIGHT); made_size = POINTS; }
static void resize_pass(void) { resize(made, 1000, 700, photo, WIDTH, HEIGHT); made_size = 1000 * 700 * 3; }
static void equalize_pass(void) { equalize(made, gray, POINTS); made_size = POINTS; }
static void turn_pass(void) { turn(made, photo, WIDTH, HEIGHT); made_size = POINTS * 3; }

static void ycc_pass(void)
{
	to_ycc(made + POINTS * 3, photo, POINTS);
	from_ycc(made, made + POINTS * 3, POINTS);
	made_size = POINTS * 3;
}

static uint64_t made_check(void) { return bench_hash(made, made_size); }

int main(int argc, char **argv)
{
	bench_begin(argc, argv, 0);
	photo = bench_allocate(POINTS * 3);
	gray = bench_allocate(POINTS);
	made = bench_allocate(POINTS * 6);
	rows = bench_allocate(WIDTH * sizeof *rows);
	photo_make(photo, WIDTH, HEIGHT);
	memset(made, 0, POINTS * 6);
	for (size_t i = 0; i < POINTS; i++)
		gray[i] = (unsigned char)((photo[3 * i] * 77 + photo[3 * i + 1] * 150 + photo[3 * i + 2] * 29 + 128) >> 8);

	bench_path("image.blur", blur_pass, made_check);
	bench_path("image.edges", edges_pass, made_check);
	bench_path("image.mean", mean_pass, made_check);
	bench_path("image.median", median_pass, made_check);
	bench_path("image.resize", resize_pass, made_check);
	bench_path("image.equalize", equalize_pass, made_check);
	bench_path("image.ycc", ycc_pass, made_check);
	bench_path("image.turn", turn_pass, made_check);
	return 0;
}
