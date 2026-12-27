/*
 * QuickJS's interpreter over programs of JavaScript (eng/bench/programs.sh): calls, loops of integers, a sort that calls back,
 * strings and regular expressions, typed arrays, and objects of a class. As Lua's it jumps to the code of each instruction by a
 * table of addresses, in a function that is past every limit of .NET's JIT and that has its stack from `alloca`.
 */
#include "bench.h"
#include "quickjs.h"

/* Each gives a function, which is called for a pass and gives a number */
static const struct { const char *name, *code; } paths[] = {
	{ "quickjs.calls",
		"(() => { function fib(n) { return n < 2 ? n : fib(n - 1) + fib(n - 2) } return () => fib(24) })()" },
	{ "quickjs.loops",
		"(() => {\n"
		"  let s = 0;\n"
		"  for (let i = 1; i <= 200; i++) for (let j = 1; j <= 1000; j++) s = ((s * 31 + i) ^ j) & 0xffffff;\n"
		"  return s;\n"
		"})" },
	{ "quickjs.sort",
		"(() => {\n"
		"  let t = [], s = 42, h = 0;\n"
		"  for (let i = 0; i < 8000; i++) { s = (s * 1103 + 12345) & 0xfffff; t.push(s) }\n"
		"  t.sort((a, b) => a - b);\n"
		"  for (const x of t) h = (h * 33 + x) & 0xffffff;\n"
		"  return h;\n"
		"})" },
	{ "quickjs.strings",
		"(() => {\n"
		"  let t = [], n = 0;\n"
		"  for (let i = 0; i < 3000; i++) t.push(i + ':' + 'x'.repeat(i % 7));\n"
		"  const s = t.join(',');\n"
		"  for (const m of s.matchAll(/\\d+:x*/g)) n = (n * 31 + m[0].length) & 0xffffff;\n"
		"  return n + s.replace(/x/g, 'yy').length;\n"
		"})" },
	{ "quickjs.arrays",
		"(() => {\n"
		"  const a = new Float64Array(4096), b = new Int32Array(4096);\n"
		"  for (let i = 0; i < 4096; i++) { a[i] = i * 0.5; b[i] = i * 7 }\n"
		"  let s = 0;\n"
		"  for (let k = 0; k < 10; k++) for (let i = 0; i < 4096; i++) { a[i] = a[i] * 1.01 + b[i]; s += a[i] }\n"
		"  return Math.floor(s) % 1000003;\n"
		"})" },
	{ "quickjs.objects",
		"(() => {\n"
		"  class Node { constructor(value) { this.value = value; this.next = null } before(other) { other.next = this; return other } }\n"
		"  let head = new Node(0), s = 0;\n"
		"  for (let i = 1; i <= 10000; i++) head = head.before(new Node(i));\n"
		"  while (head) { s += head.value; head = head.next }\n"
		"  return s;\n"
		"})" },
};

static JSContext *context;
static JSValue function;
static double result;

static void failed(const char *name)
{
	const char *why = JS_ToCString(context, JS_GetException(context));
	bench_fail(name, why ? why : "an exception");
}

static void pass(void)
{
	JSValue value = JS_Call(context, function, JS_UNDEFINED, 0, 0);
	if (JS_IsException(value)) failed("quickjs");
	JS_ToFloat64(context, &result, value);
	JS_FreeValue(context, value);
}

static uint64_t check(void) { return bench_hash(&result, sizeof result); }

int main(int argc, char **argv)
{
	bench_begin(argc, argv, 0);
	JSRuntime *runtime = JS_NewRuntime();
	if (!runtime || !(context = JS_NewContext(runtime))) bench_fail("quickjs", "out of memory");

	for (size_t i = 0; i < sizeof paths / sizeof *paths; i++) {
		if (!bench_chosen(paths[i].name)) continue;
		function = JS_Eval(context, paths[i].code, strlen(paths[i].code), paths[i].name, 0);
		if (JS_IsException(function)) failed(paths[i].name);
		bench_path(paths[i].name, pass, check);
		JS_FreeValue(context, function);
	}

	JS_FreeContext(context);
	JS_FreeRuntime(runtime);
	return 0;
}
