// Loops that take the words of memory into a checksum one after another, in the forms that C code has them in: the sum
// from "sum" of so many words from an address. one_by_one() is what each of the first part has to give.
#include <arm_acle.h>
#include <stdint.h>

#define CRC32X(SUM, WORD) __asm__ volatile("crc32x %w0, %w0, %x1" : "+r"(SUM) : "r"(WORD))

uint32_t one_by_one(uint32_t sum, const uint64_t *words, long count)
{
    for (long i = 0; i < count; i++)
    {
        uint64_t word = words[i];
        for (int half = 0; half < 2; half++, word >>= 32)
            sum = __crc32w(sum, (uint32_t)word);
    }
    return sum;
}

// ---- Those that are done many turns at a time ----

// zlib's: a sum of 64 bits, by assembly, and the number of the word
uint32_t counted(uint32_t start, const uint64_t *words, unsigned long count)
{
    unsigned long sum = start;
    for (unsigned long i = 0; i < count; i++)
    {
        uint64_t word = words[i];
        CRC32X(sum, word);
    }
    return sum;
}

// A pointer that is moved on, and the bytes that are left
uint32_t bytes_left(uint32_t sum, const uint64_t *words, unsigned long count)
{
    const unsigned char *bytes = (const unsigned char *)words;
    for (unsigned long length = 8 * count + 7; length >= 8; length -= 8, bytes += 8)
    {
        uint64_t word;
        __builtin_memcpy(&word, bytes, 8);
        sum = __crc32d(sum, word);
    }
    return sum;
}

// Up to a pointer to the end
uint32_t to_an_end(uint32_t sum, const uint64_t *words, long count)
{
    for (const uint64_t *end = words + count; words != end; words++)
        sum = __crc32d(sum, *words);
    return sum;
}

uint32_t before_an_end(uint32_t sum, const uint64_t *words, long count)
{
    for (const uint64_t *end = words + count; words < end; words++)
        sum = __crc32d(sum, *words);
    return sum;
}

// A number of 32 bits that goes down to zero
uint32_t down_to_zero(uint32_t sum, const uint64_t *words, unsigned count)
{
    while (count--)
        sum = __crc32d(sum, *words++);
    return sum;
}

// A number with a sign, and one more that a turn adds to and that is used after the loop
uint32_t with_a_sign(uint32_t sum, const uint64_t *words, int count)
{
    long more = 5;
    for (int i = 0; i < count; i++, more += 3)
        sum = __crc32d(sum, words[i]);
    return more == 5 + 3 * (long)(count > 0 ? count : 0) ? sum : ~sum;
}

// Entered without a question, and so at least one turn
uint32_t at_least_one(uint32_t sum, const uint64_t *words, long count)
{
    do
        sum = __crc32d(sum, *words++);
    while (--count > 0);
    return sum;
}

// ---- And those that are not ----

uint32_t writes(uint32_t sum, const uint64_t *words, long count, uint64_t *copy)
{
    for (long i = 0; i < count; i++)
    {
        sum = __crc32d(sum, words[i]);
        copy[i] = words[i];
    }
    return sum;
}

uint32_t every_other(uint32_t sum, const uint64_t *words, long count)
{
    for (long i = 0; i < count; i += 2)
        sum = __crc32d(sum, words[i]);
    return sum;
}

uint32_t backwards(uint32_t sum, const uint64_t *words, long count)
{
    for (long i = count; i > 0; i--)
        sum = __crc32d(sum, words[i - 1]);
    return sum;
}

uint32_t overlapping(uint32_t sum, const uint64_t *words, long count)
{
    for (long i = 0; i < count; i++)
    {
        uint64_t word;
        __builtin_memcpy(&word, (const char *)words + 4 * i, 8);
        sum = __crc32d(sum, word);
    }
    return sum;
}

uint32_t the_same(uint32_t sum, const uint64_t *words, long count)
{
    for (long i = 0; i < count; i++)
    {
        uint64_t word = words[0];
        __asm__ volatile("crc32x %w0, %w0, %x1" : "+r"(sum) : "r"(word) : "memory");
    }
    return sum;
}

uint32_t volatile_words(uint32_t sum, const volatile uint64_t *words, long count)
{
    for (long i = 0; i < count; i++)
        sum = __crc32d(sum, words[i]);
    return sum;
}

uint32_t atomic_words(uint32_t sum, const uint64_t *words, long count)
{
    for (long i = 0; i < count; i++)
        sum = __crc32d(sum, __atomic_load_n(&words[i], __ATOMIC_RELAXED));
    return sum;
}

uint32_t calls(uint32_t sum, const uint64_t *words, long count);
extern void turn(void);
static int turns;
__attribute__((noinline)) void turn(void) { __asm__ volatile("" : : : "memory"); turns++; }
uint32_t calls(uint32_t sum, const uint64_t *words, long count)
{
    for (long i = 0; i < count; i++, turn())
        sum = __crc32d(sum, words[i]);
    return sum;
}

// The sum before the last word is used, too
uint32_t uses_the_one_before(uint32_t sum, const uint64_t *words, long count)
{
    uint32_t before = 0;
    for (long i = 0; i < count; i++)
    {
        before = sum;
        sum = __crc32d(sum, words[i]);
    }
    return sum ^ before;
}

// The sums on the way are used
uint32_t adds_them(uint32_t sum, const uint64_t *words, long count)
{
    uint32_t all = 0;
    for (long i = 0; i < count; i++)
        all += sum = __crc32d(sum, words[i]);
    return all;
}

// It ends where the sum says so
uint32_t until_it_is(uint32_t sum, const uint64_t *words, long count)
{
    for (long i = 0; i < count && sum != 0x12345678; i++)
        sum = __crc32d(sum, words[i]);
    return sum;
}

// A word that something was done to
uint32_t of_changed_words(uint32_t sum, const uint64_t *words, long count)
{
    for (long i = 0; i < count; i++)
        sum = __crc32d(sum, words[i] ^ 1);
    return sum;
}

// The other polynomial, for which x64 has an instruction
uint32_t castagnoli(uint32_t sum, const uint64_t *words, long count)
{
    for (long i = 0; i < count; i++)
        sum = __crc32cd(sum, words[i]);
    return sum;
}
