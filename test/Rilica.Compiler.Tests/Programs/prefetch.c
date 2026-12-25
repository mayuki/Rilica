// Computing the address must have its usual effects even when the host ignores the hint.
extern void emit(long long value);

static int calls;

static __attribute__((noinline)) int *next(int *p)
{
    calls++;
    return p + 1;
}

void run(void)
{
    int values[] = { 1, 2, 3, 4 };
    for (int i = 0; i < 4; i++) {
        __builtin_prefetch(next(values + i), 0, 3);
        __builtin_prefetch(values + i, 1, 0);
        values[i] += calls;
        emit(values[i]);
    }
    emit(calls);
}
