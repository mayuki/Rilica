#define ZSTD_STATIC_LINKING_ONLY
#include <zstd.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK(x) do { if (!(x)) { fprintf(stderr, "failed at %d: %s\n", __LINE__, #x); return 1; } } while (0)

int main(void) {
    const size_t size = 4 << 20;
    size_t capacity = ZSTD_compressBound(size);
    unsigned char *input = malloc(size), *output = malloc(size), *compressed = malloc(capacity);
    CHECK(input && output && compressed);
    for (size_t i = 0; i < size; ++i) input[i] = (i * 37 + i / 131) & 255;

    ZSTD_threadPool *pool = ZSTD_createThreadPool(3);
    ZSTD_CCtx *ctx = ZSTD_createCCtx();
    CHECK(pool && ctx);
    CHECK(!ZSTD_isError(ZSTD_CCtx_refThreadPool(ctx, pool)));
    CHECK(!ZSTD_isError(ZSTD_CCtx_setParameter(ctx, ZSTD_c_nbWorkers, 3)));
    CHECK(!ZSTD_isError(ZSTD_CCtx_setParameter(ctx, ZSTD_c_jobSize, 1 << 20)));
    for (int round = 0; round < 2; ++round) {
        ++input[round];
        size_t bytes = ZSTD_compress2(ctx, compressed, capacity, input, size);
        CHECK(!ZSTD_isError(bytes));
        CHECK(ZSTD_decompress(output, size, compressed, bytes) == size);
        CHECK(!memcmp(input, output, size));
        if (!round) {
            int status;
            pid_t child = fork();
            CHECK(child >= 0);
            if (child == 0) _exit(output[0] != 1 || output[1] != 37);
            CHECK(waitpid(child, &status, 0) == child && !status);
        }
    }
    ZSTD_freeCCtx(ctx);
    ZSTD_freeThreadPool(pool);
    free(compressed);
    free(output);
    free(input);
    puts("zstd: 3 workers, two 4 MiB round trips across fork");
    return 0;
}
