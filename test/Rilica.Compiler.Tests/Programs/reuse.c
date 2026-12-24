// One pointer that many accesses go through: over branches that some ways skip, in loops in which the pointer is
// another each time around, across calls that change what it points at, and where two pointers are the same.
extern void emit(long long value);

struct cell { long long value; long long weight; struct cell *next; struct cell *other; int count; int limit; };

static struct cell cells[10];
static struct cell *cursor;

static __attribute__((noinline)) void bump(struct cell *cell, long long by)
{
    cell->value += by;
    cell->count++;
}

static __attribute__((noinline)) struct cell *advance(void)
{
    struct cell *cell = cursor;
    cursor = cell->next ? cell->next : &cells[0];
    return cell;
}

// Some ways read through the pointer before the ways meet, and some do not
static __attribute__((noinline)) long long ways(struct cell *cell, int which)
{
    long long sum = 0;
    if (which & 1) sum += cell->value;
    if (which & 2) {
        cell->weight += which;
        sum += cell->weight * 2;
    } else if (which & 4) {
        sum -= 5;
    }

    sum += cell->count;
    if (which & 8) return sum + cell->limit;
    cell->limit = (int)sum;
    return sum * 3 + cell->value;
}

// A switch whose cases read different fields, and what follows all of them
static __attribute__((noinline)) long long cases(struct cell *cell, int which)
{
    long long sum;
    switch (which) {
    case 0: sum = cell->value; break;
    case 1: sum = cell->weight; cell->weight = 0; break;
    case 2: sum = 7; break;
    case 3: sum = cell->count + cell->limit; break;
    default: return -1;
    }

    return sum * 2 + cell->count + cell->value;
}

// A call between the accesses changes what the pointer points at, and not the pointer
static __attribute__((noinline)) long long across(struct cell *cell, long long by)
{
    long long before = cell->value + cell->count;
    bump(cell, by);
    long long between = cell->value * 10 + cell->count;
    if (by > 2) bump(cell->next ? cell->next : cell, by);
    return before + between * 100 + cell->value + cell->weight;
}

// The pointer is another each time around, and is read through before and after it changes
static __attribute__((noinline)) long long walk(struct cell *cell, int steps)
{
    long long sum = 0;
    struct cell *last = cell;
    for (int i = 0; i < steps && cell; i++) {
        sum += cell->value * (i + 1);
        if (cell->count > cell->limit) sum += cell->weight;
        last = cell;
        cell = (i & 1) && cell->other ? cell->other : cell->next;
        if (cell) sum ^= cell->count;
    }

    return last ? sum + last->value + last->weight : -1;
}

// A pointer that a call gives anew each time around
static __attribute__((noinline)) long long given(int rounds)
{
    long long sum = 0;
    for (int i = 0; i < rounds; i++) {
        struct cell *cell = advance();
        sum = sum * 3 + cell->value;
        cell->value += i;
        if (cell->weight > sum) sum += cell->weight - cell->count;
        cell->count += (int)(sum & 3);
    }

    return sum;
}

// Two pointers that may be one: what is written through one is read through the other
static __attribute__((noinline)) long long same(struct cell *a, struct cell *b)
{
    a->value += 100;
    b->value *= 2;
    a->weight = b->value + a->value;
    b->count = (int)a->weight;
    return a->value + b->weight + a->count + b->limit;
}

// Nested loops over a table of pointers, each read through several times
static __attribute__((noinline)) long long table(struct cell **rows, int count, int rounds)
{
    long long sum = 0;
    for (int round = 0; round < rounds; round++) {
        for (int i = 0; i < count; i++) {
            struct cell *cell = rows[i];
            if (!cell) continue;
            cell->weight += cell->value + round;
            if (cell->weight & 1) {
                sum += cell->weight;
                cell = cell->next ? cell->next : cell;
            }

            sum += cell->value - cell->count;
        }
    }

    return sum;
}

void run(void)
{
    for (int i = 0; i < 10; i++) {
        cells[i].value = i * 13 - 20;
        cells[i].weight = 100 - i * i;
        cells[i].count = i;
        cells[i].limit = 5;
        cells[i].next = i < 9 ? &cells[i + 1] : 0;
        cells[i].other = i % 3 ? &cells[i / 2] : 0;
    }

    for (int which = 0; which < 16; which++) emit(ways(&cells[which % 10], which));
    for (int which = 0; which < 5; which++) emit(cases(&cells[which + 2], which));
    for (int i = 0; i < 10; i += 3) emit(across(&cells[i], i));
    for (int i = 0; i < 10; i += 2) emit(walk(&cells[i], 3 + i));
    emit(walk(0, 4));

    cursor = &cells[4];
    emit(given(17));
    emit(same(&cells[1], &cells[2]));
    emit(same(&cells[3], &cells[3]));

    struct cell *rows[6] = { &cells[9], 0, &cells[0], &cells[5], &cells[5], &cells[2] };
    emit(table(rows, 6, 4));
    for (int i = 0; i < 10; i++) emit(cells[i].value * 7 + cells[i].weight * 3 + cells[i].count + cells[i].limit);
}
