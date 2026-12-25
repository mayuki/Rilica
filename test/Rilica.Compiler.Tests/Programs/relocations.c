// Addresses that are known before the program runs, wherever C lets them stand: in the initial value of a variable
// (a pointer to a variable, into it, just past it or before a member; in structures, arrays and structures of arrays;
// where nothing is aligned; among numbers and functions), and as values that the code itself has.
extern void emit(long long value);

struct item { int id; const char *name; long long weight; };
struct group { short count; struct item items[3]; struct item *best; const struct group *parent; };
struct action { long long (*run)(const struct item *, long long); const struct item *on; long long seed; };
struct __attribute__((packed)) loose { char tag; const long long *value; short half; const char *text; char tail; };
struct range { const int *begin, *end; long long length; };

static int numbers[8] = { 2, 3, 5, 7, 11, 13, 17, 19 };
static long long grid[3][4] = { { 1, 2, 3, 4 }, { 5, 6, 7, 8 }, { 9, 10, 11, 12 } };

// Into an array, past its end, back from there, and a pointer to such a pointer
static int *third = &numbers[3];
static int *const past = numbers + 8;
static int *last = &numbers[8] - 1;
static int **indirect = &third;
static int ***twice = &indirect;
static long long *cell = &grid[2][1];
static long long (*row)[4] = &grid[1];
static void *nothing = 0;
static void *self = &self;

static struct group root;
static struct group leaf = {
    3,
    { { 1, "one", 10 }, { 2, "two", 20 }, { 3, "three", 30 } },
    &leaf.items[2],
    &root,
};
static struct group root = { 1, { { 7, "seven", 70 }, { 0, 0, 0 } }, &leaf.items[1], &leaf };

static const char *const names[] = { "zero", "", "a longer name than the others", "zero", 0, "end" };
static const char *const *const inner_name = &names[2];
static const struct range ranges[] = {
    { numbers, numbers + 8, 8 },
    { &numbers[2], &numbers[5], 3 },
    { 0, 0, -5 },
};

// Nothing here is aligned: the pointers are at offsets 1 and 11 of 20 bytes
static const struct loose loosely[3] = {
    { 'a', &grid[0][3], 257, "first", 1 },
    { 'b', &grid[2][3], -2, "second", 2 },
    { 'c', 0, 3, 0, 3 },
};

static long long by_weight(const struct item *item, long long seed) { return item->weight * seed; }
static long long by_name(const struct item *item, long long seed)
{
    for (const char *c = item->name; *c; c++) seed = seed * 31 + *c;
    return seed;
}

// Functions, addresses and numbers in one structure
static const struct action actions[] = {
    { by_weight, &leaf.items[0], 3 },
    { by_name, &leaf.items[2], 5 },
    { by_weight, root.items, -1 },
};

// A distance between two places of one variable is a number
static const long long distances[] = {
    (const char *)&grid[2][3] - (const char *)&grid[0][1],
    &numbers[1] - &numbers[6],
    (long long)sizeof(numbers),
};

static __attribute__((noinline)) long long length(const char *s)
{
    long long n = 0;
    while (s && s[n]) n++;
    return n;
}

static __attribute__((noinline)) long long sum(const int *from, const int *to)
{
    long long total = 0;
    for (; from != to; from++) total = total * 3 + *from;
    return total;
}

// Addresses as what the code computes with: chosen, compared, returned, kept in a variable of the frame
static __attribute__((noinline)) int *choose(int which)
{
    switch (which) {
    case 0: return numbers;
    case 1: return &numbers[4];
    case 2: return third;
    case 3: return &root.items[0].id;
    default: return 0;
    }
}

static __attribute__((noinline)) const char *word(int which)
{
    // (a table of strings, which clang makes a table of distances where it may)
    switch (which) {
    case 0: return "nought";
    case 1: return "ace";
    case 2: return "deuce";
    case 3: return "trey";
    case 4: return "cater";
    case 5: return "cinque";
    case 6: return "sice";
    default: return "?";
    }
}

static __attribute__((noinline)) long long where(const int *p)
{
    if (p == &numbers[0]) return 1;
    if (p == &numbers[7]) return 2;
    if (p > &numbers[0] && p < &numbers[8]) return 100 + (p - numbers);
    return p ? -1 : 0;
}

static __attribute__((noinline)) void link_up(struct group *group, int which)
{
    // (two addresses stored side by side, which a vectorizer stores at once)
    group->items[1].name = which ? names[2] : "short";
    group->best = which ? &root.items[0] : &leaf.items[0];
    group->parent = which ? &leaf : &root;
}

static __attribute__((noinline)) void set_range(struct range *range)
{
    range->begin = &numbers[1];
    range->end = &numbers[6];
}

static __attribute__((noinline)) long long aligned(void)
{
    static _Alignas(64) char line[65];
    static _Alignas(8192) char page[3];
    static long long word;
    line[1] = 1;
    page[1] = 2;
    word++;
    return ((__UINTPTR_TYPE__)line & 63) + ((__UINTPTR_TYPE__)page & 8191) + ((__UINTPTR_TYPE__)&word & 7) + line[1] + page[1];
}

// Elements before the pointer the code has, and far after it
static char wide[200000];
static __attribute__((noinline)) long long around(char *middle)
{
    middle[-70000] = 3;
    middle[-1] = 4;
    middle[90000] = 5;
    wide[131072] += 6;
    return wide[30000] + wide[99999] * 10LL + wide[190000] * 100LL + wide[131072] * 1000LL;
}

static long long kept[4];
static __attribute__((noinline)) long long walk(long long rounds)
{
    // A pointer that goes round a loop, from one address of the program to another
    long long *at = kept;
    long long total = 0;
    for (long long i = 0; i < rounds; i++) {
        *at += i;
        total += *at;
        at = at == &kept[3] ? &kept[0] : at + 1;
    }
    return total * 7 + (at - kept);
}

void run(void)
{
    emit(*third); emit(past[-1]); emit(*last); emit(**indirect); emit(***twice);
    emit(*cell); emit((*row)[2]); emit(nothing == 0); emit(self == &self);

    for (const struct group *g = &leaf; g; g = g->parent == &leaf ? 0 : g->parent) {
        emit(g->count); emit(g->best->id); emit(length(g->best->name));
        for (int i = 0; i < 3; i++) emit(g->items[i].id + g->items[i].weight * 3 + length(g->items[i].name) * 1000);
    }

    for (int i = 0; i < 6; i++) emit(names[i] ? length(names[i]) : -1);
    emit(length(*inner_name)); emit(inner_name[-2][1]);
    for (int i = 0; i < 3; i++) emit(ranges[i].begin ? sum(ranges[i].begin, ranges[i].end) + ranges[i].length : ranges[i].length);
    for (int i = 0; i < 3; i++) emit(loosely[i].tag + (loosely[i].value ? *loosely[i].value : 0) * 100 + loosely[i].half * 3 + length(loosely[i].text) + loosely[i].tail);
    for (int i = 0; i < 3; i++) emit(actions[i].run(actions[i].on, actions[i].seed));
    for (int i = 0; i < 3; i++) emit(distances[i]);

    for (int i = 0; i < 5; i++) emit(choose(i) ? *choose(i) : -99);
    for (int i = 0; i < 8; i++) emit(length(word(i)) * 1000 + word(i)[0]);
    emit(where(numbers)); emit(where(&numbers[7])); emit(where(third)); emit(where(0)); emit(where(&root.items[0].id));

    struct group made = root;
    for (int i = 0; i < 2; i++) {
        link_up(&made, i);
        emit(length(made.items[1].name)); emit(made.best->id); emit(made.parent->count);
    }

    struct range range;
    set_range(&range);
    emit(sum(range.begin, range.end));
    emit(aligned());
    emit(around(&wide[100000]));
    emit(walk(11)); emit(walk(6));

    // What the data says is there to be changed
    *third = 1000; third = &numbers[0]; **indirect += 1; leaf.best = &leaf.items[0]; leaf.items[0].name = names[5];
    emit(sum(numbers, past)); emit(length(leaf.best->name)); emit(actions[0].run(&root.items[0], 2));
}
