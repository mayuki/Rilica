// The checksum instructions of AArch64 (-march=armv8-a+crc), as arm_acle.h has them and in the forms in which C code
// writes them as assembly, each against the division that they are. wrong() is the line of the first one that computes
// something else, and 0 where there is none.
#include <arm_acle.h>
#include <stdint.h>

#define ETHERNET 0xEDB88320u
#define CASTAGNOLI 0x82F63B78u

static uint32_t remainder_of(uint32_t sum, uint64_t data, int bytes, uint32_t polynomial)
{
    for (int i = 0; i < bytes; i++, data >>= 8)
    {
        sum ^= (uint8_t)data;
        for (int bit = 0; bit < 8; bit++)
            sum = sum >> 1 ^ (sum & 1 ? polynomial : 0);
    }
    return sum;
}

// As zlib has it: the sum is an unsigned long, in and out of one register
#define TIED(NAME, INSTRUCTION, DATA, REGISTER)                                                   \
    static unsigned long NAME(unsigned long sum, DATA data)                                       \
    {                                                                                             \
        __asm__ volatile(INSTRUCTION " %w0, %w0, %" REGISTER "1" : "+r"(sum) : "r"(data));        \
        return sum;                                                                               \
    }

TIED(tied_b, "crc32b", uint32_t, "w")
TIED(tied_h, "crc32h", uint32_t, "w")
TIED(tied_w, "crc32w", uint32_t, "w")
TIED(tied_x, "crc32x", uint64_t, "x")
TIED(tied_cb, "crc32cb", uint8_t, "w")
TIED(tied_ch, "crc32ch", uint16_t, "w")
TIED(tied_cw, "crc32cw", uint32_t, "w")
TIED(tied_cx, "crc32cx", uint64_t, "x")

// The sum by the number of its own input, or by the output's, which is the same register
static uint32_t first(uint32_t sum, uint64_t data)
{
    __asm__("crc32x\t%w0,%w1,%x2" : "=r"(sum) : "0"(sum), "r"(data));
    return sum;
}

static uint32_t first_as_output(uint32_t sum, uint32_t data)
{
    __asm__("crc32cw %w0, %w0, %w2" : "=r"(sum) : "0"(sum), "r"(data));
    return sum;
}

// Three registers, and the data before the sum; a register of 64 bits has no letter
static uint32_t apart(uint32_t sum, uint8_t data)
{
    uint32_t result;
    __asm__("crc32b %w0, %w1, %w2" : "=r"(result) : "r"(sum), "r"(data));
    return result;
}

static uint32_t swapped(uint32_t sum, uint64_t data)
{
    uint32_t result;
    __asm__("crc32cx %w0, %w2, %1" : "=&r"(result) : "r"(data), "r"(sum));
    return result;
}

static uint32_t named(uint32_t sum, uint16_t data)
{
    __asm__ __volatile__("crc32h %w[sum], %w[sum], %w[data]\n\t" : [sum] "+r"(sum) : [data] "r"(data));
    return sum;
}

// A number that is widened for the register
static uint32_t widened(uint32_t sum, uint32_t data)
{
    __asm__("crc32x %w0, %w0, %x1" : "+r"(sum) : "r"((uint64_t)data));
    return sum;
}

// The memory that the assembly is said to change is read again after it
static uint32_t around(uint32_t sum, volatile uint64_t *place, uint64_t *data)
{
    uint64_t before = *data;
    __asm__ volatile("crc32x %w0, %w0, %x1" : "+r"(sum) : "r"(*data) : "cc", "memory");
    *place = before;
    return sum ^ (uint32_t)(*data - before);
}

int wrong(void)
{
    uint64_t state = 0x9E3779B97F4A7C15, place;
    for (int i = 0; i < 3000; i++)
    {
        state ^= state << 13, state ^= state >> 7, state ^= state << 17;
        uint64_t data = i % 8 == 0 ? 0 : i % 8 == 1 ? ~0ull : state;
        uint32_t sum = i % 5 == 0 ? 0 : i % 5 == 1 ? ~0u : (uint32_t)(state >> 29);

        // The upper half of a sum's register is no part of it, and is zero in the result
        unsigned long wide = sum | state << 32;

#define CHECK(CALL, BYTES, POLYNOMIAL) if ((CALL) != remainder_of(sum, data, BYTES, POLYNOMIAL)) return __LINE__
        CHECK(__crc32b(sum, (uint8_t)data), 1, ETHERNET);
        CHECK(__crc32h(sum, (uint16_t)data), 2, ETHERNET);
        CHECK(__crc32w(sum, (uint32_t)data), 4, ETHERNET);
        CHECK(__crc32d(sum, data), 8, ETHERNET);
        CHECK(__crc32cb(sum, (uint8_t)data), 1, CASTAGNOLI);
        CHECK(__crc32ch(sum, (uint16_t)data), 2, CASTAGNOLI);
        CHECK(__crc32cw(sum, (uint32_t)data), 4, CASTAGNOLI);
        CHECK(__crc32cd(sum, data), 8, CASTAGNOLI);

        CHECK(tied_b(wide, (uint32_t)data), 1, ETHERNET);
        CHECK(tied_h(wide, (uint32_t)data), 2, ETHERNET);
        CHECK(tied_w(wide, (uint32_t)data), 4, ETHERNET);
        CHECK(tied_x(wide, data), 8, ETHERNET);
        CHECK(tied_cb(wide, (uint8_t)data), 1, CASTAGNOLI);
        CHECK(tied_ch(wide, (uint16_t)data), 2, CASTAGNOLI);
        CHECK(tied_cw(wide, (uint32_t)data), 4, CASTAGNOLI);
        CHECK(tied_cx(wide, data), 8, CASTAGNOLI);

        CHECK(first(sum, data), 8, ETHERNET);
        CHECK(first_as_output(sum, (uint32_t)data), 4, CASTAGNOLI);
        CHECK(apart(sum, (uint8_t)data), 1, ETHERNET);
        CHECK(swapped(sum, data), 8, CASTAGNOLI);
        CHECK(named(sum, (uint16_t)data), 2, ETHERNET);
        CHECK(around(sum, &place, &data), 8, ETHERNET);
        if (widened(sum, (uint32_t)data) != remainder_of(sum, (uint32_t)data, 8, ETHERNET)) return __LINE__;
    }
    return 0;
}
