/*
 * A micro-benchmark of a kernel's own work, for an aarch64 Linux guest: no C library, system calls only. Each
 * line it prints is a name, the nanoseconds one operation took and the number of operations
 * (eng/bench/kbench.sh runs it and sums up).
 *
 *   kbench [MILLISECONDS]    to rest after each line, for what counts the host's work between two lines
 */
typedef unsigned long u64;
typedef long s64;

static inline s64 sys6(long n, long a, long b, long c, long d, long e, long f)
{
	register long x8 __asm__("x8") = n;
	register long x0 __asm__("x0") = a;
	register long x1 __asm__("x1") = b;
	register long x2 __asm__("x2") = c;
	register long x3 __asm__("x3") = d;
	register long x4 __asm__("x4") = e;
	register long x5 __asm__("x5") = f;
	__asm__ volatile("svc #0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory", "cc");
	return x0;
}
#define sys(n, ...) sys_((n), ##__VA_ARGS__, 0, 0, 0, 0, 0, 0)
#define sys_(n, a, b, c, d, e, f, ...) sys6((n), (long)(a), (long)(b), (long)(c), (long)(d), (long)(e), (long)(f))

enum {
	SYS_openat = 56, SYS_close = 57, SYS_pipe2 = 59, SYS_read = 63, SYS_write = 64, SYS_newfstatat = 79,
	SYS_exit = 93, SYS_exit_group = 94, SYS_clock_gettime = 113, SYS_getppid = 173, SYS_munmap = 215,
	SYS_clone = 220, SYS_mmap = 222, SYS_wait4 = 260, SYS_unlinkat = 35, SYS_lseek = 62, SYS_nanosleep = 101,
};

static u64 now(void)
{
	u64 ts[2];
	sys(SYS_clock_gettime, 1, ts);
	return ts[0] * 1000000000ul + ts[1];
}

static void put(const char *s)
{
	u64 n = 0;
	while (s[n]) n++;
	sys(SYS_write, 1, s, n);
}

/*
 * The milliseconds to rest after a line (the program's argument; none by default). What counts the host's work
 * between two lines (count.c) counts a line when it arrives, a moment after it was written: the machine is idle
 * for that moment, and nothing of the next path is counted with the path before.
 */
static u64 rest;

static void line(const char *s)
{
	put(s);
	if (rest) {
		u64 ts[2] = { rest / 1000, rest % 1000 * 1000000 };
		sys(SYS_nanosleep, ts, 0);
	}
}

static char *number(char *at, u64 value)
{
	char digits[24];
	int i = 0;
	do { digits[i++] = '0' + value % 10; value /= 10; } while (value);
	while (i) *at++ = digits[--i];
	return at;
}

static void report(const char *name, u64 start, u64 ops)
{
	u64 ns = (now() - start) / ops;
	char text[96], *at = text;
	while (*name) *at++ = *name++;
	*at++ = ' ';
	at = number(at, ns);
	*at++ = ' ';
	at = number(at, ops);
	*at++ = '\n';
	*at = 0;
	/* (One write: a line in pieces would arrive over a while) */
	line(text);
}

static void die(const char *what)
{
	put("kbench: ");
	put(what);
	put(" failed\n");
	sys(SYS_exit_group, 1);
}

static char buffer[1 << 16];

static void run(long scale)
{
	u64 start, i, n;
	int zero = sys(SYS_openat, -100, "/dev/zero", 0);
	int null = sys(SYS_openat, -100, "/dev/null", 1);
	int fds[2], back[2];
	if (zero < 0 || null < 0) die("open");

	n = 400000 * scale;
	start = now();
	for (i = 0; i < n; i++) sys(SYS_getppid);
	report("getppid", start, n);

	n = 200000 * scale;
	start = now();
	for (i = 0; i < n; i++) sys(SYS_read, zero, buffer, 1);
	report("read", start, n);

	start = now();
	for (i = 0; i < n; i++) sys(SYS_write, null, buffer, 1);
	report("write", start, n);

	n = 60000 * scale;
	start = now();
	for (i = 0; i < n; i++) sys(SYS_newfstatat, -100, "/bin/busybox", buffer, 0);
	report("stat", start, n);

	start = now();
	for (i = 0; i < n; i++) {
		long f = sys(SYS_openat, -100, "/dev/null", 1);
		sys(SYS_close, f);
	}
	report("openclose", start, n);

	/* Memory: a mapping made, touched and unmapped; then page faults over a large one */
	n = 20000 * scale;
	start = now();
	for (i = 0; i < n; i++) {
		char *p = (char *)sys(SYS_mmap, 0, 65536, 3, 0x22, -1, 0);
		if ((s64)p < 0 && (s64)p > -4096) die("mmap");
		p[0] = 1;
		sys(SYS_munmap, p, 65536);
	}
	report("mmap", start, n);

	n = 8192;
	start = now();
	for (long round = 0; round < scale; round++) {
		char *p = (char *)sys(SYS_mmap, 0, n * 4096, 3, 0x22, -1, 0);
		if ((s64)p < 0 && (s64)p > -4096) die("mmap");
		for (i = 0; i < n; i++) p[i * 4096] = 1;
		sys(SYS_munmap, p, n * 4096);
	}
	report("fault", start, n * scale);

	/* Pipes: a byte through one in one process, 64 KiB through one, and two processes that hand a byte back and forth */
	if (sys(SYS_pipe2, fds, 0) < 0 || sys(SYS_pipe2, back, 0) < 0) die("pipe");
	n = 100000 * scale;
	start = now();
	for (i = 0; i < n; i++) {
		sys(SYS_write, fds[1], buffer, 1);
		sys(SYS_read, fds[0], buffer, 1);
	}
	report("pipe", start, n);

	n = 6000 * scale;
	start = now();
	for (i = 0; i < n; i++) {
		sys(SYS_write, fds[1], buffer, 32768);
		sys(SYS_read, fds[0], buffer, 32768);
	}
	report("pipe32k", start, n);

	n = 20000 * scale;
	if (sys(SYS_clone, 17, 0, 0, 0, 0) == 0) {
		char c;
		while (sys(SYS_read, fds[0], &c, 1) == 1 && c) sys(SYS_write, back[1], &c, 1);
		sys(SYS_exit, 0);
	}
	start = now();
	for (i = 0; i < n; i++) {
		char c = 1;
		sys(SYS_write, fds[1], &c, 1);
		sys(SYS_read, back[0], &c, 1);
	}
	report("switch", start, n);
	buffer[0] = 0;
	sys(SYS_write, fds[1], buffer, 1);
	sys(SYS_wait4, -1, 0, 0, 0);

	/* Processes: made, ended and waited for */
	n = 800 * scale;
	start = now();
	for (i = 0; i < n; i++) {
		long pid = sys(SYS_clone, 17, 0, 0, 0, 0);
		if (pid == 0) sys(SYS_exit, 0);
		if (pid < 0) die("clone");
		sys(SYS_wait4, pid, 0, 0, 0);
	}
	report("fork", start, n);

	/* A file on tmpfs: made, written and read in pages, removed */
	n = 40 * scale;
	start = now();
	for (i = 0; i < n; i++) {
		int f = sys(SYS_openat, -100, "/tmp/kbench.tmp", 0x242, 0600);
		if (f < 0) die("create");
		for (int k = 0; k < 256; k++) sys(SYS_write, f, buffer, 4096);
		sys(SYS_lseek, f, 0, 0);
		for (int k = 0; k < 256; k++) sys(SYS_read, f, buffer, 4096);
		sys(SYS_close, f);
		sys(SYS_unlinkat, -100, "/tmp/kbench.tmp", 0);
	}
	report("file", start, n * 512);
}

/* A program begins with the stack pointer at the number of its arguments, and the arguments after it */
__asm__(".text\n.globl _start\n_start:\n\tmov x0, sp\n\tb start\n");

__attribute__((used)) void start(u64 *stack)
{
	if (stack[0] > 1) {
		for (const char *digit = (const char *)stack[2]; *digit >= '0' && *digit <= '9'; digit++)
			rest = rest * 10 + (*digit - '0');
	}

	/* Twice: what a JIT compiles again by what it counted has then been compiled again */
	line("# warm-up\n");
	run(1);
	line("# measured\n");
	run(4);
	sys(SYS_exit_group, 0);
}
