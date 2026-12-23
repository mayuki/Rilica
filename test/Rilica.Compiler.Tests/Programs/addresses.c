// Addresses of the kinds a compiler can take apart: a pointer and a constant offset (a field), an index and a
// field, offsets that are negative or large, variables of the frame, and pointers found in memory.
extern void emit(long long value);

struct node { long long key; int low; int high; struct node *next; char tag[8]; long long weights[4]; };
struct big { char head[70000]; long long far; int further; };
struct inner { short a; long long b; };
struct outer { int id; struct inner items[5]; long long tail; };

static struct node nodes[6];
static struct big big;
static struct outer table[4];

// Fields of what a pointer points at: several of one object, read and written
static __attribute__((noinline)) long long fields(struct node *node, long long seed)
{
    node->key = seed;
    node->low = (int)(seed >> 3);
    node->high = node->low ^ (int)seed;
    node->tag[3] = (char)seed;
    node->weights[2] = node->key * 3 + node->high;
    node->weights[0] += node->weights[2] - node->tag[3];
    return node->key + node->low + node->high + node->weights[0] + node->weights[2];
}

// From a member back to what it is a member of: an offset below the pointer
#define container_of(pointer, type, member) ((type *)((char *)(pointer) - __builtin_offsetof(type, member)))
static __attribute__((noinline)) long long owner(long long *weight)
{
    struct node *node = container_of(weight, struct node, weights[1]);
    node->low += 5;
    return node->key * 7 + node->low + weight[-1] + weight[1];
}

// An element chosen by an index, and a field of it: used once, and used several times
static __attribute__((noinline)) long long indexed(struct outer *outer, long long i, long long j)
{
    outer[i].items[j].b += outer[i].id + j;
    outer[i].items[j].a = (short)(outer[i].items[j].b >> 2);
    long long sum = outer[i].items[j].a + outer[i].tail;
    long long *slot = &outer[i].items[j].b;
    *slot ^= sum;
    emit((long long)((char *)slot - (char *)outer));
    return sum + *slot;
}

// An offset past what is folded into an access, and one from a pointer in the middle
static __attribute__((noinline)) long long distant(struct big *b, long long value)
{
    b->far = value;
    b->further = (int)(value * 3);
    char *middle = &b->head[69990];
    middle[1] = 7;
    return b->far + b->further + middle[1] + *(long long *)(middle + 10);
}

// A chain of pointers found in memory
static __attribute__((noinline)) long long chain(struct node *node)
{
    long long sum = 0;
    while (node) {
        sum = sum * 3 + node->key + (node->next ? node->next->low : -1);
        node = node->next;
    }
    return sum;
}

// Variables of the frame: used here, and through a pointer by a callee
static __attribute__((noinline)) void fill(struct inner *items, int count, long long seed)
{
    for (int i = 0; i < count; i++) {
        items[i].a = (short)(seed + i);
        items[i].b = seed * (i + 1);
    }
}

static __attribute__((noinline)) long long frame(long long seed)
{
    struct inner local[6];
    struct node node = { 0 };
    volatile long long guard = seed;
    fill(local, 6, seed);
    node.key = local[2].b + local[5].a;
    node.next = &node;
    node.weights[3] = fields(&node, seed + 1);
    local[1].b += node.next->weights[3] + guard;
    return local[1].b + local[4].a + node.high + node.next->key;
}

void run(void)
{
    for (long long i = 0; i < 6; i++) {
        emit(fields(&nodes[i], 1000 + i * 37));
        nodes[i].next = i < 5 ? &nodes[i + 1] : 0;
    }

    emit(owner(&nodes[2].weights[1]));
    emit(nodes[2].low);

    for (long long i = 0; i < 4; i++) {
        table[i].id = (int)(i * 11);
        table[i].tail = i - 2;
        for (long long j = 0; j < 5; j++) emit(indexed(table, i, j));
    }

    emit(distant(&big, 0x123456789LL));
    emit(big.head[69991]);
    emit(chain(&nodes[1]));
    emit(frame(77));
    emit(frame(-3));
}
