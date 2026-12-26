/*
 * An image for the drivers that need one (eng/bench/programs.sh): the input of the others is text and code, which no
 * library of images is made for. It is computed, so that no picture has to be fetched, and in integers alone, so that
 * it is the same everywhere: noise of several sizes laid over each other, as clouds and landscapes are (most of a
 * photograph is smooth, and there is a little detail everywhere), with the edges of some shapes and the noise of a
 * sensor.
 */
#ifndef PHOTO_H
#define PHOTO_H

#include <stdint.h>

/* A number of 0 to 255 that belongs to a place of a grid */
static uint32_t photo_at(uint32_t x, uint32_t y, uint32_t seed)
{
	uint32_t h = x * 374761393u + y * 668265263u + seed * 2246822519u;
	h = (h ^ (h >> 13)) * 1274126177u;
	return (h ^ (h >> 16)) & 255;
}

/* The grid of cells of 1 << shift points with what is between its places filled in, 0 to 255 */
static int photo_noise(uint32_t x, uint32_t y, int shift, uint32_t seed)
{
	uint32_t cell = 1u << shift, column = x >> shift, row = y >> shift;
	int dx = (int)(x & (cell - 1)), dy = (int)(y & (cell - 1)), size = (int)cell;
	int top = (int)photo_at(column, row, seed) * (size - dx) + (int)photo_at(column + 1, row, seed) * dx;
	int bottom = (int)photo_at(column, row + 1, seed) * (size - dx) + (int)photo_at(column + 1, row + 1, seed) * dx;
	return (int)(((int64_t)top * (size - dy) + (int64_t)bottom * dy) >> (2 * shift));
}

/* Points of three bytes, red, green and blue, one row after another */
static void photo_make(unsigned char *rgb, int width, int height)
{
	for (int y = 0; y < height; y++)
		for (int x = 0; x < width; x++) {
			uint32_t px = (uint32_t)x, py = (uint32_t)y;
			int light = 0;
			for (int octave = 0; octave < 6; octave++) light += photo_noise(px, py, 8 - octave, (uint32_t)octave) >> octave;

			/* Discs, darker than what is around them, and a wall with straight edges */
			int cx = (x & 511) - 256, cy = (y & 511) - 256;
			if (cx * cx + cy * cy < 120 * 120) light = light * 5 / 8;
			if (((x + 2 * y) & 1023) < 160) light = light * 3 / 4 + 70;

			for (int c = 0; c < 3; c++) {
				int tint = photo_noise(px, py, 7, (uint32_t)(20 + c)) / 3;
				int value = light / 2 + tint - 20 + (int)(photo_at(px, py, (uint32_t)(30 + c)) >> 6);
				rgb[c] = (unsigned char)(value < 0 ? 0 : value > 255 ? 255 : value);
			}
			rgb += 3;
		}
}

#endif
