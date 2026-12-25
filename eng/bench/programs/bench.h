/*
 * What the drivers of eng/bench/programs.sh share. A driver is a C program with a library linked into it, which
 * runs paths of the library over an input and times them:
 *
 *   driver [-w MILLISECONDS] [-t MILLISECONDS] [-p PASSES] [-v] INPUT [NAME...]
 *
 * A pass is a path run once over the input. Each path is first run for the milliseconds of its warm-up (-w, 1000 by
 * default) and three times at least, so that a runtime which compiles the code while it runs has compiled it for
 * good, and then timed pass by pass for some milliseconds more (-t, 500 by default) and a number of passes at
 * least (-p, 5 by default). For each path the driver prints a line:
 *
 *   NAME LEAST MEDIAN FIRST CHECK
 *
 * the least and the median nanoseconds of the timed passes, the nanoseconds of the very first pass (with whatever
 * compiled the code for it), and a number of what the path made, in hexadecimal: every pass makes the same, and so
 * does the same driver compiled another way. With -v every pass is a line of its own before that
 * ("# NAME first NANOSECONDS", "warm-up", "pass"). The NAMEs choose the paths, by their names or the beginnings of
 * them; with none every path is run, and with a name that no path has, none: such a run is the program's start
 * and its end.
 *
 * The same file is compiled for the host and for WASI, so it keeps to what both have: the standard library of C
 * and clock_gettime.
 */
#ifndef BENCH_H
#define BENCH_H

#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#define BENCH_MOST_PASSES 4096

/* The input, as the driver was given it */
static unsigned char *bench_input;
static size_t bench_input_size;

static int bench_passes = 5, bench_verbose;
static uint64_t bench_warm_up = 1000, bench_timed = 500;
static char **bench_names;

static void bench_fail(const char *name, const char *what)
{
	fflush(stdout);
	fprintf(stderr, "%s: %s\n", name, what);
	exit(1);
}

static void *bench_allocate(size_t size)
{
	void *memory = malloc(size ? size : 1);
	if (!memory) bench_fail("bench", "out of memory");
	return memory;
}

static uint64_t bench_now(void)
{
	struct timespec time;
	clock_gettime(CLOCK_MONOTONIC, &time);
	return (uint64_t)time.tv_sec * 1000000000u + (uint64_t)time.tv_nsec;
}

/* FNV-1a: what a path made, as a number that the same work gives everywhere */
static uint64_t bench_hash(const void *data, size_t size)
{
	const unsigned char *bytes = data;
	uint64_t hash = 14695981039346656037u;
	for (size_t i = 0; i < size; i++) hash = (hash ^ bytes[i]) * 1099511628211u;
	return hash;
}

/*
 * The driver's arguments. The input is read whole, before anything is timed; a driver that makes its own data
 * (reads_input 0) still takes the argument, so that every driver is run the same way.
 */
static void bench_begin(int argc, char **argv, int reads_input)
{
	int at = 1;
	for (; at < argc && argv[at][0] == '-'; at++) {
		if (!strcmp(argv[at], "-v")) bench_verbose = 1;
		else if (!strcmp(argv[at], "-p") && at + 1 < argc) bench_passes = atoi(argv[++at]);
		else if (!strcmp(argv[at], "-w") && at + 1 < argc) bench_warm_up = strtoull(argv[++at], 0, 10);
		else if (!strcmp(argv[at], "-t") && at + 1 < argc) bench_timed = strtoull(argv[++at], 0, 10);
		else bench_fail(argv[at], "unknown option");
	}
	if (at >= argc || bench_passes < 1 || bench_passes > BENCH_MOST_PASSES) {
		fprintf(stderr, "usage: %s [-w MILLISECONDS] [-t MILLISECONDS] [-p PASSES] [-v] INPUT [NAME...]\n", argv[0]);
		exit(2);
	}
	bench_names = argv + at + 1;

	if (reads_input) {
		FILE *file = fopen(argv[at], "rb");
		long size = file && !fseek(file, 0, SEEK_END) ? ftell(file) : -1;
		if (size < 0 || fseek(file, 0, SEEK_SET)) bench_fail(argv[at], "cannot be read");
		bench_input_size = (size_t)size;
		bench_input = bench_allocate(bench_input_size);
		if (fread(bench_input, 1, bench_input_size, file) != bench_input_size)
			bench_fail(argv[at], "cannot be read");
		fclose(file);
	}
}

static int bench_chosen(const char *name)
{
	if (!*bench_names) return 1;
	for (char **chosen = bench_names; *chosen; chosen++)
		if (!strncmp(name, *chosen, strlen(*chosen))) return 1;
	return 0;
}

static uint64_t bench_time(void (*pass)(void))
{
	uint64_t start = bench_now();
	pass();
	return bench_now() - start;
}

/*
 * Times a path. `pass` is what is timed; `check`, which is not, says what the pass before it made, and fails if
 * that is wrong. It is asked after the first pass and after the last, where the code is the code that was timed.
 */
static void bench_path(const char *name, void (*pass)(void), uint64_t (*check)(void))
{
	static uint64_t times[BENCH_MOST_PASSES];
	uint64_t first, made, start;
	int passes = 0;
	if (!bench_chosen(name)) return;

	start = bench_now();
	first = bench_time(pass);
	made = check();
	if (bench_verbose) printf("# %s first %llu\n", name, (unsigned long long)first);
	do {
		uint64_t time = bench_time(pass);
		if (bench_verbose) printf("# %s warm-up %llu\n", name, (unsigned long long)time);
		passes++;
	} while (passes < 2 || bench_now() - start < bench_warm_up * 1000000u);

	/* The timed passes, kept in order: the least is the first of them and the median the middle one */
	start = bench_now();
	passes = 0;
	do {
		uint64_t time = bench_time(pass);
		int at = passes++;
		if (bench_verbose) printf("# %s pass %llu\n", name, (unsigned long long)time);
		for (; at > 0 && times[at - 1] > time; at--) times[at] = times[at - 1];
		times[at] = time;
	} while (passes < BENCH_MOST_PASSES && (passes < bench_passes || bench_now() - start < bench_timed * 1000000u));
	if (check() != made) bench_fail(name, "a pass made something else than the first");

	printf("%s %llu %llu %llu %016llx\n", name, (unsigned long long)times[0],
		(unsigned long long)times[(passes - 1) / 2], (unsigned long long)first, (unsigned long long)made);
	fflush(stdout);
}

#endif
