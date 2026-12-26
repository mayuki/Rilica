// Checksums that C code keeps in 64 bits, as zlib does: what the instruction gives is a number of 32, but what the sum
// begins with, and what is done with it after a loop, need not be. wrong() is the line of the first that is not right.
#include <arm_acle.h>
#include <stdint.h>

#define CRC32B(SUM, BYTE) __asm__ volatile("crc32b %w0, %w0, %w1" : "+r"(SUM) : "r"(BYTE))
#define CRC32X(SUM, WORD) __asm__ volatile("crc32x %w0, %w0, %x1" : "+r"(SUM) : "r"(WORD))
#define APART __attribute__((noinline))

static uint32_t slowly(uint32_t sum, const void *data, long length)
{
    for (const unsigned char *bytes = data; length > 0; length--)
    {
        sum ^= *bytes++;
        for (int bit = 0; bit < 8; bit++)
            sum = sum >> 1 ^ (sum & 1 ? 0xEDB88320u : 0);
    }
    return sum;
}

// Bytes, words and bytes, and the complement around them: one sum in all loops
APART unsigned long like_zlib(unsigned long sum, const unsigned char *data, unsigned long length)
{
    sum = ~sum & 0xffffffff;
    while (length && ((uintptr_t)data & 7) != 0)
    {
        unsigned byte = *data++;
        length--;
        CRC32B(sum, byte);
    }
    unsigned long words = length >> 3;
    length &= 7;
    for (unsigned long i = 0; i < words; i++)
    {
        uint64_t word = ((const uint64_t *)data)[i];
        CRC32X(sum, word);
    }
    data += 8 * words;
    while (length--)
    {
        unsigned byte = *data++;
        CRC32B(sum, byte);
    }
    return sum ^ 0xffffffff;
}

// Three beside each other, the first of which goes on from what the caller has
APART void three(unsigned long *sums, const uint64_t *words, long count)
{
    unsigned long first = (uint32_t)sums[0], second = 0, third = 0;
    for (long i = 0; i < count; i++)
    {
        uint64_t a = words[i], b = words[i + count], c = words[i + 2 * count];
        CRC32X(first, a);
        CRC32X(second, b);
        CRC32X(third, c);
    }
    sums[0] = first;
    sums[1] = second;
    sums[2] = third;
}

APART unsigned long by_the_header(unsigned long sum, const uint64_t *words, long count)
{
    sum = (uint32_t)sum;
    for (long i = 0; i < count; i++)
        sum = __crc32d(sum, words[i]);
    return sum;
}

APART unsigned long two_a_turn(unsigned long sum, const uint64_t *words, long count)
{
    sum = (uint32_t)sum;
    for (long i = 0; i < count; i += 2)
    {
        CRC32X(sum, words[i]);
        CRC32X(sum, words[i + 1]);
    }
    return sum;
}

// All 64 bits of what the sum begins with are the caller's, and come back where there is no word
APART unsigned long as_it_is(unsigned long sum, const uint64_t *words, long count)
{
    for (long i = 0; i < count; i++)
        CRC32X(sum, words[i]);
    return sum;
}

APART unsigned long since_the_last(unsigned long sum, const uint64_t *words, long count, unsigned long *before)
{
    for (long i = 0; i < count; i++)
    {
        *before = sum;
        CRC32X(sum, words[i]);
    }
    return sum;
}

// Used in 64 bits in the loop and after it
APART unsigned long of_all(unsigned long sum, const uint64_t *words, long count, unsigned long *all)
{
    sum = (uint32_t)sum;
    unsigned long total = 0;
    for (long i = 0; i < count; i++)
    {
        CRC32X(sum, words[i]);
        total += sum << 7;
    }
    *all = total;
    return sum << 9 | sum >> 23;
}

// The sum is the data of another
APART unsigned long of_itself(unsigned long sum, const uint64_t *words, long count)
{
    unsigned long other = 0;
    sum = (uint32_t)sum;
    for (long i = 0; i < count; i++)
    {
        CRC32X(sum, words[i]);
        CRC32X(other, sum);
    }
    return other;
}

// Something else is the sum in some turns
APART unsigned long begun_again(unsigned long sum, const uint64_t *words, long count, unsigned long again)
{
    sum = (uint32_t)sum;
    for (long i = 0; i < count; i++)
    {
        if (words[i] % 3 == 0)
            sum = again;
        else
            CRC32X(sum, words[i]);
    }
    return sum;
}

#define CHECK(CONDITION) if (!(CONDITION)) return __LINE__
int wrong(void)
{
    static uint64_t words[60];
    uint64_t next = 88172645463325252u;
    for (int i = 0; i < 60; i++)
    {
        next ^= next << 13, next ^= next >> 7, next ^= next << 17;
        words[i] = next;
    }

    const unsigned long high = 0xABCDEF0100000000;
    for (int count = 0; count <= 20; count++)
    {
        uint32_t start = (uint32_t)words[count + 1], sum = slowly(start, words, 8 * count);
        for (int from = 0; from < 9; from++)
            for (int length = 8 * count; length < 8 * count + 8; length++)
                CHECK(like_zlib(high | start, (unsigned char *)words + from, length) ==
                    (uint32_t)~slowly(~start, (unsigned char *)words + from, length));

        unsigned long sums[] = { high | start, 1, 1 };
        three(sums, words, count);
        CHECK(sums[0] == sum && sums[1] == slowly(0, words + count, 8 * count) && sums[2] == slowly(0, words + 2 * count, 8 * count));

        CHECK(by_the_header(high | start, words, count) == sum);
        CHECK(two_a_turn(high | start, words, 2 * count) == slowly(start, words, 16 * count));
        CHECK(as_it_is(high | start, words, count) == (count ? sum : high | start));

        unsigned long before = 7;
        CHECK(since_the_last(high | start, words, count, &before) == (count ? sum : high | start));
        CHECK(before == (count == 0 ? 7 : count == 1 ? high | start : slowly(start, words, 8 * (count - 1))));

        unsigned long all, expected = 0, other = 0, again = start;
        for (int i = 0; i < count; i++)
        {
            unsigned long here = slowly(start, words, 8 * (i + 1));
            expected += here << 7;
            other = slowly(other, &here, 8);
            again = words[i] % 3 == 0 ? high | 5 : slowly(again, &words[i], 8);
        }
        CHECK(of_all(high | start, words, count, &all) == ((unsigned long)sum << 9 | sum >> 23) && all == expected);
        CHECK(of_itself(high | start, words, count) == other);
        CHECK(begun_again(high | start, words, count, high | 5) == again);
    }
    return 0;
}
