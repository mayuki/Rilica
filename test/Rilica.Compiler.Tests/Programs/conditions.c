// Conditions made of conditions: both of two, either of two, neither, and those of more, where they decide a
// branch, a loop's end or a value, over numbers and over what pointers point at.
extern void emit(long long value);

struct item { long long key; int low; int high; struct item *next; unsigned char flags; };

static struct item items[8];
static int seen;

static __attribute__((noinline)) int note(int value)
{
    seen = seen * 3 + value;
    return value;
}

static __attribute__((noinline)) int both(int a, int b) { return a > 3 && b < 7 ? 11 : 22; }
static __attribute__((noinline)) int either(int a, int b) { return a > 3 || b < 7 ? 11 : 22; }
static __attribute__((noinline)) int neither(int a, int b) { return !(a > 3 || b < 7) ? 11 : 22; }
static __attribute__((noinline)) int not_both(int a, int b) { return !(a > 3 && b < 7) ? 11 : 22; }
static __attribute__((noinline)) int bits(int a, int b) { return (a > 3) & (b < 7) ? 11 : 22; }
static __attribute__((noinline)) int any_bit(int a, int b) { return (a > 3) | (b < 7) ? 11 : 22; }
static __attribute__((noinline)) int one_of(int a, int b) { return (a > 3) ^ (b < 7) ? 11 : 22; }

static __attribute__((noinline)) int three(int a, int b, int c)
{
    if ((a > 3 && b < 7) || c == 5) return 1;
    if (a < 0 || (b > 10 && c != 0) || a == b) return 2;
    if (!(a == 2 || b == 2) && c > 1) return 3;
    return 4;
}

// Between bounds, and the same with an unsigned trick a compiler may make of it
static __attribute__((noinline)) int within(long long v, long long low, long long high)
{
    int inside = v >= low && v <= high;
    int outside = v < low || v > high;
    return inside * 2 + outside + (low <= high && (v == low || v == high) ? 4 : 0);
}

// What is done in the second half is done only where the first half lets it
static __attribute__((noinline)) int telling(int a, int b)
{
    int result = 0;
    if (a > 3 && note(b) < 7) result += 1;
    if (a > 3 || note(b + 1) < 7) result += 2;
    int first = note(a) > 3, second = note(b) < 7;
    if (first & second) result += 4;
    return result;
}

// Fields of what a pointer points at, where the pointer itself is half of the condition
static __attribute__((noinline)) long long fields(struct item *item, long long key)
{
    long long sum = 0;
    if (item && item->key == key) sum += 1;
    if (item && item->low < item->high && item->flags) sum += 2;
    if (!item || item->key < 0 || item->next == 0) sum += 4;
    if (item && item->next && item->next->key > item->key) sum += item->next->key;
    if (item && (item->flags & 1) && (item->flags & 4)) sum += 8;
    return sum;
}

// A loop that ends on either of two things
static __attribute__((noinline)) long long find(struct item *item, long long key, int limit)
{
    long long steps = 0;
    while (item && item->key != key && steps < limit) {
        if (item->low > 2 && item->high > 2) steps += 10;
        item = item->next;
        steps++;
    }

    return steps * 100 + (item ? item->key : -1);
}

// The same over an array, with the values that such loops leave behind
static __attribute__((noinline)) long long scan(const int *values, int count, int low, int high)
{
    int i = 0, hits = 0;
    for (; i < count && values[i] != 0; i++) {
        if (values[i] >= low && values[i] <= high) hits++;
        else if (values[i] < low - 10 || values[i] > high + 10) hits += 100;
    }

    return hits * 1000 + i;
}

// Conditions kept as values, and used again
static __attribute__((noinline)) int kept(int a, int b, int c)
{
    int first = a > 3 && b < 7;
    int second = first || c;
    int third = first && !second;
    if (first && c > 0) return 100 + first + second * 2 + third * 4;
    return first + second * 2 + third * 4;
}

void run(void)
{
    static const int values[] = { 3, 4, 6, 7, -1, 0, 100 };
    for (int i = 0; i < 4; i++) {
        for (int j = 2; j < 6; j++) {
            int a = values[i], b = values[j];
            emit(both(a, b) + 100 * either(a, b));
            emit(neither(a, b) + 100 * not_both(a, b));
            emit(bits(a, b) + 100 * any_bit(a, b) + 10000 * one_of(a, b));
            emit(telling(a, b));
            emit(seen);
            for (int k = 0; k < 7; k += 2) {
                emit(three(a, b, values[k]) * 10 + three(b, values[k], a));
                emit(kept(a, b, values[k]) + 1000 * kept(values[k], a, b));
            }
        }
    }

    for (long long v = -2; v <= 6; v++) emit(within(v, 0, 4) * 10 + within(v, 3, 3) + 100 * within(v, 5, 1));

    for (int i = 0; i < 8; i++) {
        items[i].key = (i * 7) % 5 - 1;
        items[i].low = i;
        items[i].high = 7 - i;
        items[i].flags = (unsigned char)(i * 3);
        items[i].next = i < 7 ? &items[i + 1] : 0;
    }

    emit(fields(0, 1));
    for (int i = 0; i < 8; i++) {
        emit(fields(&items[i], items[i].key));
        emit(fields(&items[i], 9));
        emit(find(&items[i], 2, 5));
        emit(find(&items[i], 77, 3));
    }

    emit(find(0, 1, 5));

    static const int row[] = { 5, 9, 12, 40, -30, 7, 0, 8 };
    emit(scan(row, 8, 5, 10));
    emit(scan(row, 3, 9, 9));
    emit(scan(row, 0, 1, 2));
    emit(scan(row + 6, 2, 0, 0));
}
