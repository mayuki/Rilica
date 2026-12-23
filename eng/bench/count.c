/*
 * Runs a command and counts what the processor did for it in user mode, by the processor's own counters: the
 * instructions, the cycles, the branches and the branches it mispredicted, of every thread and child of the command.
 * Each line the command prints is passed on with four numbers after it, the counts since the line before; the last
 * line is "# counted" with the counts of the whole run. eng/bench/kbench.sh --count runs a subject through it.
 *
 *   count COMMAND [ARGUMENT ...]
 *
 * For Linux (perf_event_open), and for a machine whose counters are there: a virtual machine often has none, and
 * the call fails. Time differs from run to run by several percent and the instructions by a small part of one, so
 * these are what a change of a few percent is told by. They are not the time: code laid out another way runs the
 * same instructions and mispredicts other branches.
 *
 * A line is counted when it arrives, which is a moment after the command wrote it: what the command did in between
 * is counted with the line before.
 */
#define _GNU_SOURCE
#include <linux/perf_event.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <unistd.h>

enum { COUNTERS = 4 };

static const uint64_t events[COUNTERS] = {
	PERF_COUNT_HW_INSTRUCTIONS, PERF_COUNT_HW_CPU_CYCLES, PERF_COUNT_HW_BRANCH_INSTRUCTIONS, PERF_COUNT_HW_BRANCH_MISSES,
};
static int counters[COUNTERS];
static int scaled;

static int open_counters(pid_t pid)
{
	for (int i = 0; i < COUNTERS; i++) {
		struct perf_event_attr attr;
		memset(&attr, 0, sizeof attr);
		attr.type = PERF_TYPE_HARDWARE;
		attr.size = sizeof attr;
		attr.config = events[i];
		attr.read_format = PERF_FORMAT_TOTAL_TIME_ENABLED | PERF_FORMAT_TOTAL_TIME_RUNNING;
		/* From the exec on, so that nothing of this program is counted; and of what the command starts */
		attr.disabled = 1;
		attr.enable_on_exec = 1;
		attr.inherit = 1;
		/* User mode only: a user who is not root may count no more (perf_event_paranoid of 2) */
		attr.exclude_kernel = 1;
		attr.exclude_hv = 1;
		counters[i] = (int)syscall(SYS_perf_event_open, &attr, pid, -1, -1, 0);
		if (counters[i] < 0) return -1;
	}
	return 0;
}

static int read_counters(uint64_t values[COUNTERS])
{
	for (int i = 0; i < COUNTERS; i++) {
		uint64_t data[3]; /* the value, the time it was enabled, the time it ran */
		if (read(counters[i], data, sizeof data) != sizeof data) return -1;
		values[i] = data[0];
		if (data[1] != data[2]) scaled = 1;
	}
	return 0;
}

static void print_counts(const char *line, const uint64_t now[COUNTERS], const uint64_t last[COUNTERS])
{
	fputs(line, stdout);
	for (int i = 0; i < COUNTERS; i++) printf(" %llu", (unsigned long long)(now[i] - last[i]));
	putchar('\n');
}

int main(int argc, char **argv)
{
	static char chunk[1 << 16], line[1 << 16];
	uint64_t last[COUNTERS] = { 0 }, now[COUNTERS], zero[COUNTERS] = { 0 };
	size_t length = 0;
	int go[2], output[2], status;
	ssize_t count;
	pid_t pid;

	if (argc < 2) {
		fputs("usage: count COMMAND [ARGUMENT ...]\n", stderr);
		return 2;
	}
	if (pipe(go) < 0 || pipe(output) < 0 || (pid = fork()) < 0) {
		perror("count");
		return 126;
	}

	if (pid == 0) {
		/* The counters begin at the exec: not before they are open */
		char byte;
		close(go[1]);
		close(output[0]);
		if (read(go[0], &byte, 1) != 1) _exit(126);
		close(go[0]);
		dup2(output[1], 1);
		close(output[1]);
		execvp(argv[1], argv + 1);
		perror(argv[1]);
		_exit(127);
	}

	close(go[0]);
	close(output[1]);
	if (open_counters(pid) < 0) {
		perror("count: perf_event_open (are the processor's counters there?)");
		kill(pid, SIGKILL);
		return 126;
	}
	if (write(go[1], "", 1) != 1) return 126;
	close(go[1]);

	while ((count = read(output[0], chunk, sizeof chunk)) > 0) {
		if (read_counters(now) < 0) break;
		for (ssize_t i = 0; i < count; i++) {
			if (chunk[i] != '\n') {
				if (length < sizeof line - 1) line[length++] = chunk[i];
				continue;
			}
			line[length] = 0;
			length = 0;
			print_counts(line, now, last);
			memcpy(last, now, sizeof last);
		}
		fflush(stdout);
	}

	waitpid(pid, &status, 0);
	if (read_counters(now) < 0) {
		perror("count: reading a counter");
		return 126;
	}
	if (length > 0) {
		line[length] = 0;
		print_counts(line, now, last);
	}
	print_counts("# counted", now, zero);
	if (scaled) fputs("count: a counter did not count all the time (more events than counters): its number is an estimate\n", stderr);
	return WIFEXITED(status) ? WEXITSTATUS(status) : 128 + WTERMSIG(status);
}
