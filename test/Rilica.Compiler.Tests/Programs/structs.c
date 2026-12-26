// Structures passed and returned by value, of every shape that a calling convention treats in a way of its own: one
// that fits a register or two, one that does not, and one of a few numbers of the same kind.
extern void emit(long long value);

#define NOINLINE __attribute__((noinline))

struct one { int a; };
struct eight { int a, b; };
struct odd { int a; short b; char c; };
struct sixteen { long long a, b; };
struct twentyfour { long long a, b, c; };
struct bytes { unsigned char b[13]; };
struct mixed { int a; double b; };
struct mixed_narrow { float a; int b; };
struct f1 { float x; };
struct f2 { float x, y; };
struct f3 { float x, y, z; };
struct f4 { float x, y, z, w; };
struct d1 { double x; };
struct d2 { double x, y; };
struct d3 { double x, y, z; };
struct d4 { double x, y, z, w; };
struct d5 { double x, y, z, w, v; };
struct nested { struct f2 low; struct f2 high; };
struct nested_double { struct d1 x; double y[2]; };
struct deep { struct { short a; struct { char b; } c; } d; long long e; };
struct wide { __int128 v; };
struct quad2 { long double x, y; };
struct holder { struct sixteen (*make)(struct sixteen, int); struct f3 (*turn)(struct f3); };
union either { long long i; double d; };

static long long scale(double value) { return (long long)(value * 1000.0); }

NOINLINE struct one make_one(int a) { struct one s = { a }; return s; }
NOINLINE struct eight make_eight(int a, int b) { struct eight s = { a, b }; return s; }
NOINLINE struct odd make_odd(int a) { struct odd s = { a, (short)(a * 3), (char)(a + 1) }; return s; }
NOINLINE struct sixteen make_sixteen(long long a, long long b) { struct sixteen s = { a, b }; return s; }
NOINLINE struct twentyfour make_twentyfour(long long a) { struct twentyfour s = { a, a * 2, a * 3 }; return s; }
NOINLINE struct mixed make_mixed(int a, double b) { struct mixed s = { a, b }; return s; }
NOINLINE struct mixed_narrow make_mixed_narrow(float a, int b) { struct mixed_narrow s = { a, b }; return s; }
NOINLINE struct f1 make_f1(float x) { struct f1 s = { x }; return s; }
NOINLINE struct f2 make_f2(float x, float y) { struct f2 s = { x, y }; return s; }
NOINLINE struct f3 make_f3(float x) { struct f3 s = { x, x * 2, x * 3 }; return s; }
NOINLINE struct f4 make_f4(float x) { struct f4 s = { x, x * 2, x * 3, x * 4 }; return s; }
NOINLINE struct d1 make_d1(double x) { struct d1 s = { x }; return s; }
NOINLINE struct d2 make_d2(double x, double y) { struct d2 s = { x, y }; return s; }
NOINLINE struct d3 make_d3(double x) { struct d3 s = { x, x * 2, x * 3 }; return s; }
NOINLINE struct d4 make_d4(double x) { struct d4 s = { x, x * 2, x * 3, x * 4 }; return s; }
NOINLINE struct d5 make_d5(double x) { struct d5 s = { x, x * 2, x * 3, x * 4, x * 5 }; return s; }
NOINLINE struct nested make_nested(float x) { struct nested s = { { x, x + 1 }, { x + 2, x + 3 } }; return s; }
NOINLINE struct nested_double make_nested_double(double x) { struct nested_double s = { { x }, { x + 1, x + 2 } }; return s; }
NOINLINE struct deep make_deep(int a) { struct deep s = { { (short)a, { (char)(a * 2) } }, a * 5LL }; return s; }
NOINLINE struct wide make_wide(long long high, long long low) { struct wide s = { ((__int128)high << 64) | (unsigned long long)low }; return s; }
NOINLINE struct quad2 make_quad2(int x) { struct quad2 s = { x, x * 2.5L }; return s; }
NOINLINE union either make_either(double d) { union either u; u.d = d; return u; }

NOINLINE struct bytes make_bytes(int seed)
{
    struct bytes s;
    for (int i = 0; i < 13; i++) s.b[i] = (unsigned char)(seed * (i + 1));
    return s;
}

NOINLINE long long take_small(struct one a, struct eight b, struct odd c) { return a.a + 10LL * b.a + 100LL * b.b + 1000LL * c.a + 10000LL * c.b + 100000LL * c.c; }
NOINLINE long long take_sixteen(int before, struct sixteen a, long long between, struct sixteen b, int after)
{
    return before + 3 * a.a + 5 * a.b + 7 * between + 11 * b.a + 13 * b.b + 17 * after;
}

NOINLINE long long take_big(struct twentyfour a, struct d5 b) { a.a += 1; b.v += 1; return a.a + a.b * 2 + a.c * 3 + scale(b.x + b.y * 2 + b.z * 3 + b.w * 4 + b.v * 5); }
NOINLINE long long take_floats(struct f1 a, struct f2 b, struct f3 c, struct f4 d) { return scale(a.x + b.x * 2 + b.y * 3 + c.x * 4 + c.y * 5 + c.z * 6 + d.x * 7 + d.y * 8 + d.z * 9 + d.w * 10); }
NOINLINE long long take_doubles(struct d1 a, struct d2 b, struct d3 c, struct d4 d) { return scale(a.x + b.x * 2 + b.y * 3 + c.x * 4 + c.y * 5 + c.z * 6 + d.x * 7 + d.y * 8 + d.z * 9 + d.w * 10); }
NOINLINE long long take_mixed(struct mixed a, struct mixed_narrow b, struct nested c, struct nested_double d) { return a.a + scale(a.b) + scale(b.a) + b.b + scale(c.low.x + c.low.y * 2 + c.high.x * 3 + c.high.y * 4 + d.x.x * 5 + d.y[0] * 6 + d.y[1] * 7); }
NOINLINE long long take_wide(struct wide a, struct deep b, union either c) { return (long long)(a.v >> 64) + (long long)a.v + b.d.a * 3 + b.d.c.b * 5 + b.e * 7 + scale(c.d); }
NOINLINE long long take_quad(struct quad2 a) { return (long long)(a.x * 16 + a.y * 4); }

NOINLINE long long take_bytes(struct bytes s)
{
    long long sum = 0;
    for (int i = 0; i < 13; i++) sum = sum * 3 + s.b[i];
    return sum;
}

// More of them than there are registers for
NOINLINE long long take_many(struct sixteen a, struct sixteen b, struct sixteen c, struct sixteen d, struct sixteen e, struct d4 f, struct d4 g, struct d4 h)
{
    return a.a + 2 * a.b + 3 * b.a + 4 * b.b + 5 * c.a + 6 * c.b + 7 * d.a + 8 * d.b + 9 * e.a + 10 * e.b + scale(f.x + g.y * 2 + h.w * 3);
}

// One of two values, a value around a loop, and one kept in memory
NOINLINE struct sixteen choose(int which, struct sixteen a, struct sixteen b) { return which ? a : b; }
NOINLINE struct f3 turn(struct f3 v) { struct f3 r = { v.y, v.z, v.x }; return r; }
NOINLINE struct sixteen step(struct sixteen s, int by) { struct sixteen r = { s.b, s.a + s.b * by }; return r; }
NOINLINE struct sixteen loop(struct sixteen s, int count)
{
    for (int i = 0; i < count; i++) s = i % 3 == 0 ? step(s, 1) : make_sixteen(s.b + 1, s.a);
    return s;
}

NOINLINE struct d2 rotate(struct d2 v, int turns)
{
    while (turns-- > 0) { struct d2 r = { -v.y, v.x }; v = r; }
    return v;
}

static struct sixteen table[3] = { { 1, 2 }, { 3, 4 }, { 5, 6 } };
static volatile struct sixteen kept;
static const struct f4 constant = { 0.5f, 1.5f, 2.5f, 3.5f };

NOINLINE struct sixteen from_table(int i) { return table[i]; }
NOINLINE struct f4 a_constant(void) { return constant; }
NOINLINE void put(int i, struct sixteen s) { table[i] = s; }
NOINLINE struct sixteen forward(struct sixteen s) { return make_sixteen(s.b, s.a); }

static const struct holder holders[2] = { { step, turn }, { step, turn } };

typedef _Complex double cd;
typedef _Complex float cf;
NOINLINE cd conjugate(cd z) { return __builtin_conj(z); }
NOINLINE cd product(cd a, cd b) { cd r; __real__ r = __real__ a * __real__ b - __imag__ a * __imag__ b; __imag__ r = __real__ a * __imag__ b + __imag__ a * __real__ b; return r; }
NOINLINE cf narrow(cd z) { return (cf)z; }

static void emit16(struct sixteen s) { emit(s.a); emit(s.b); }

// A function that the caller names, behind a structure and in one
typedef long long visit(long long by, const long long *item);
static NOINLINE long long visited(long long by, const long long *item) { return by * *item; }
static NOINLINE long long visit_one(long long by, struct sixteen s, visit *function) { return s.b ? function(by, &s.a) : 0; }
struct visitor { visit *function; long long by; };
static NOINLINE long long visit_by(struct visitor visitor, const long long *item) { return visitor.function(visitor.by, item) + 1; }

void run(void)
{
    volatile int seven = 7;
    int n = seven;

    emit(take_small(make_one(n), make_eight(n + 1, -n), make_odd(n * 2)));
    emit(take_small(make_one(-n), make_eight(1 << 30, -(1 << 30)), make_odd(-n)));
    emit16(make_sixteen(n, -n));
    emit(take_sixteen(1, make_sixteen(n, 2), 3, make_sixteen(-n, 1LL << 40), 5));
    emit(take_big(make_twentyfour(n), make_d5(n * 0.5)));
    emit(take_floats(make_f1(n), make_f2(n * 0.5f, n * 0.25f), make_f3(n), make_f4(n * 1.5f)));
    emit(take_doubles(make_d1(n), make_d2(n * 0.5, n * 0.25), make_d3(n), make_d4(n * 1.5)));
    emit(take_mixed(make_mixed(n, n * 0.125), make_mixed_narrow(n * 0.5f, -n), make_nested(n), make_nested_double(n * 0.75)));
    emit(take_wide(make_wide(n, -n), make_deep(n), make_either(n * 0.5)));
    emit(take_quad(make_quad2(n)));
    emit(take_bytes(make_bytes(n * 5)));
    emit(make_bytes(n).b[12]);

    struct sixteen a = make_sixteen(n, 10), b = make_sixteen(20, n * 3);
    struct d4 d = make_d4(n);
    emit(take_many(a, b, a, b, a, d, make_d4(1), make_d4(n * 0.5)));

    emit16(choose(n & 1, a, b));
    emit16(choose(n & 8, a, b));
    emit16(loop(a, n));
    emit16(loop(b, 0));
    struct d2 r = rotate(make_d2(1.5, 2.5), n);
    emit(scale(r.x));
    emit(scale(r.y));

    emit16(from_table(n % 3));
    put(1, forward(a));
    emit16(from_table(1));
    kept.a = a.b;
    kept.b = a.a;
    emit(kept.a * 100 + kept.b);
    struct f4 c = a_constant();
    emit(scale(c.x + c.y * 2 + c.z * 3 + c.w * 4));

    const struct holder *h = &holders[n & 1];
    emit16(h->make(a, 3));
    struct f3 t = h->turn(make_f3(n * 0.5f));
    emit(scale(t.x + t.y * 10 + t.z * 100));

    long long (*volatile pointer)(struct f1, struct f2, struct f3, struct f4) = take_floats;
    emit(pointer(make_f1(1), make_f2(2, 3), make_f3(4), make_f4(5)));
    struct bytes (*volatile maker)(int) = make_bytes;
    emit(take_bytes(maker(3)));
    struct d4 (*volatile four)(double) = make_d4;
    emit(scale(four(2.5).w));

    cd z;
    __real__ z = n * 0.5;
    __imag__ z = -1.25;
    z = product(conjugate(z), z);
    emit(scale(__real__ z));
    emit(scale(__imag__ z));
    cf w = narrow(conjugate(product(z, z)));
    emit(scale(__real__ w));

    long long (*volatile one)(long long, struct sixteen, visit *) = visit_one;
    emit(one(3, make_sixteen(n, 1), visited));
    long long (*volatile by)(struct visitor, const long long *) = visit_by;
    emit(by((struct visitor){ visited, 5 }, &a.a));
}
