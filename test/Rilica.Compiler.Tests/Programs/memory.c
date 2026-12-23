// Globals and their initializers, structures, arrays, bit fields, unaligned data, blocks of memory.
extern void emit(long long value);

struct point { int x, y; };
struct shape { const char *name; struct point corners[3]; long long area; struct shape *next; };

static struct shape second = { "second", { { 1, 2 }, { 3, 4 }, { 5, 6 } }, 60, 0 };
static struct shape first = { "first", { { 7, 8 }, { 9, 10 }, { 11, 12 } }, 30, &second };
static int table[10] = { 1, 1, 2, 3, 5, 8, 13, 21, 34, 55 };
static int *middle = &table[5];
static const char *const words[] = { "alpha", "beta", "gamma" };
static long long zeroed[64];
static char text[] = "mutable text";

struct bits {
    unsigned a : 3;
    unsigned b : 11;
    int c : 10;
    unsigned d : 24;
    unsigned long long e : 40;
    unsigned long long f : 7;
    int g : 1;
};

struct __attribute__((packed)) packed {
    char tag;
    int value;
    short half;
    long long wide;
    char tail;
};

union view {
    unsigned long long whole;
    unsigned int halves[2];
    unsigned short quarters[4];
    unsigned char bytes[8];
};

static __attribute__((noinline)) long long length(const char *s)
{
    long long n = 0;
    while (s[n]) n++;
    return n;
}

static __attribute__((noinline)) long long walk(const struct shape *shape)
{
    long long sum = 0;
    for (; shape; shape = shape->next) {
        sum = sum * 31 + shape->area + length(shape->name);
        for (int i = 0; i < 3; i++) sum += shape->corners[i].x * shape->corners[i].y;
    }
    return sum;
}

static __attribute__((noinline)) long long bitfields(struct bits *bits, unsigned long long seed)
{
    bits->a = seed;
    bits->b = seed >> 3;
    bits->c = (int)(seed >> 14);
    bits->d = seed >> 24;
    bits->e = seed * 0x9E3779B97F4A7C15ULL;
    bits->f = seed >> 5;
    bits->g = seed & 1;
    bits->b += 7;
    bits->c -= 100;
    bits->d ^= 0xABCDEF;
    bits->e += 0xFFFFFFFFFULL;
    return bits->a + bits->b * 3 + bits->c * 5 + (long long)bits->d * 7 + (long long)(bits->e % 1000003) * 11 + bits->f * 13 + bits->g * 17;
}

static __attribute__((noinline)) long long unaligned(struct packed *items, int count)
{
    long long sum = 0;
    for (int i = 0; i < count; i++) {
        items[i].tag = (char)i;
        items[i].value = i * 1000003;
        items[i].half = (short)(i * 257);
        items[i].wide = (long long)i * 0x0101010101010101LL;
        items[i].tail = (char)-i;
    }
    for (int i = 0; i < count; i++) sum += items[i].tag + items[i].value + items[i].half + items[i].wide + items[i].tail;
    return sum + sizeof(struct packed);
}

static __attribute__((noinline)) long long blocks(void)
{
    char buffer[100];
    long long sum = 0;
    __builtin_memset(buffer, 0x5A, sizeof(buffer));
    __builtin_memcpy(buffer + 10, text, sizeof(text));
    __builtin_memmove(buffer + 12, buffer + 10, 30);
    __builtin_memmove(buffer + 40, buffer + 45, 30);
    for (unsigned i = 0; i < sizeof(buffer); i++) sum = sum * 3 + buffer[i];
    struct shape copy = first;
    copy.corners[1].x = 100;
    sum += walk(&copy) - walk(&first);
    return sum;
}

static __attribute__((noinline)) long long variable_block(char *destination, const char *source, long long count, int fill)
{
    __builtin_memset(destination, fill, count);
    __builtin_memcpy(destination + 1, source, count / 2);
    __builtin_memmove(destination + 2, destination, count - 2);
    long long sum = 0;
    for (long long i = 0; i < count; i++) sum = sum * 7 + destination[i];
    return sum;
}

static long long counter(void)
{
    static long long calls;
    return ++calls;
}

void run(void)
{
    emit(walk(&first));
    emit(*middle + middle[-2] + middle[4]);
    emit(length(words[0]) * 100 + length(words[1]) * 10 + length(words[2]));
    emit(words[2][1]);
    long long sum = 0;
    for (int i = 0; i < 64; i++) sum |= zeroed[i];
    emit(sum);
    text[0] = 'M';
    emit(text[0] + text[1] + length(text));

    struct bits bits;
    for (unsigned long long seed = 1; seed < 1ULL << 40; seed = seed * 37 + 11) emit(bitfields(&bits, seed));
    emit(sizeof(struct bits));

    struct packed items[7];
    emit(unaligned(items, 7));

    union view view;
    view.whole = 0x0123456789ABCDEFULL;
    emit(view.halves[0] + view.halves[1] * 3LL + view.quarters[1] * 5LL + view.bytes[7] * 7LL);
    view.bytes[3] = 0xFF;
    view.quarters[3] = 0x1234;
    emit((long long)view.whole);

    emit(blocks());
    char scratch[64];
    emit(variable_block(scratch, "the quick brown fox jumps over the lazy dog", 40, 9));
    emit(variable_block(scratch, "abcdefgh", 3, 1));
    for (int i = 0; i < 3; i++) counter();
    emit(counter());

    long long matrix[4][5];
    for (int i = 0; i < 4; i++) for (int j = 0; j < 5; j++) matrix[i][j] = i * 10 + j;
    long long trace = 0;
    for (int i = 0; i < 4; i++) trace += matrix[i][i] * matrix[3 - i][4 - i];
    emit(trace);
}
