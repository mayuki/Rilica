// The intrinsics of arm_neon.h for AES, the products of GCM, SHA-1, SHA-256 and SHA-512, used as libraries use them. What
// they give is compared with .NET's own by CipherTests.
#include <arm_neon.h>

typedef unsigned char byte;

static uint32_t substitute(uint32_t word) {
    return vgetq_lane_u32(vreinterpretq_u32_u8(vaeseq_u8(vreinterpretq_u8_u32(vdupq_n_u32(word)), vdupq_n_u8(0))), 0);
}

static int expand(uint32_t *words, const byte *key, int size) {
    int count = size / 4, all = 4 * (count + 7);
    uint32_t constant = 1;
    __builtin_memcpy(words, key, size);
    for (int i = count; i < all; i++) {
        uint32_t word = words[i - 1];
        if (i % count == 0) {
            word = substitute(word);
            word = ((word >> 8) | (word << 24)) ^ constant;
            constant = (constant << 1) ^ (constant >= 0x80 ? 0x11B : 0);
        } else if (count > 6 && i % count == 4) {
            word = substitute(word);
        }
        words[i] = words[i - count] ^ word;
    }
    return all / 4 - 1;
}

void encrypt(byte *block, const byte *key, int size) {
    uint32_t words[60];
    int rounds = expand(words, key, size);
    uint8x16_t state = vld1q_u8(block);
    for (int i = 0; i < rounds - 1; i++)
        state = vaesmcq_u8(vaeseq_u8(state, vreinterpretq_u8_u32(vld1q_u32(words + 4 * i))));
    state = vaeseq_u8(state, vreinterpretq_u8_u32(vld1q_u32(words + 4 * (rounds - 1))));
    vst1q_u8(block, veorq_u8(state, vreinterpretq_u8_u32(vld1q_u32(words + 4 * rounds))));
}

void decrypt(byte *block, const byte *key, int size) {
    uint32_t words[60];
    int rounds = expand(words, key, size);
    uint8x16_t state = vaesdq_u8(vld1q_u8(block), vreinterpretq_u8_u32(vld1q_u32(words + 4 * rounds)));
    for (int i = rounds - 1; i > 0; i--)
        state = vaesdq_u8(vaesimcq_u8(state), vaesimcq_u8(vreinterpretq_u8_u32(vld1q_u32(words + 4 * i))));
    vst1q_u8(block, veorq_u8(state, vreinterpretq_u8_u32(vld1q_u32(words))));
}

// The four products of the halves of two numbers, and others
void products(uint64_t *results, const uint64_t *left, const uint64_t *right) {
    poly64x2_t a = vreinterpretq_p64_u64(vld1q_u64(left)), b = vreinterpretq_p64_u64(vld1q_u64(right));
    vst1q_u64(results, vreinterpretq_u64_p128(vmull_p64(vgetq_lane_p64(a, 0), vgetq_lane_p64(b, 0))));
    vst1q_u64(results + 2, vreinterpretq_u64_p128(vmull_p64(vgetq_lane_p64(a, 0), vgetq_lane_p64(b, 1))));
    vst1q_u64(results + 4, vreinterpretq_u64_p128(vmull_p64(vgetq_lane_p64(a, 1), vgetq_lane_p64(b, 0))));
    vst1q_u64(results + 6, vreinterpretq_u64_p128(vmull_high_p64(a, b)));
    vst1q_u64(results + 8, vreinterpretq_u64_p128(vmull_p64(left[0] + 1, right[1])));
    vst1q_u64(results + 10, vreinterpretq_u64_p128(vmull_p64(vgetq_lane_p64(a, 1), 0xC200000000000000)));

    // (of what is a product itself)
    poly64x2_t both = vreinterpretq_p64_p128(vmull_high_p64(a, b));
    vst1q_u64(results + 12, vreinterpretq_u64_p128(vmull_p64(vgetq_lane_p64(both, 1), vgetq_lane_p64(both, 0))));
}

static uint32x4_t word_of(const byte *block, int i) { return vreinterpretq_u32_u8(vrev32q_u8(vld1q_u8(block + 16 * i))); }

void sha1(uint32_t *state, const byte *blocks, long count) {
    static const uint32_t constants[] = { 0x5A827999, 0x6ED9EBA1, 0x8F1BBCDC, 0xCA62C1D6 };
    uint32x4_t abcd = vld1q_u32(state);
    uint32_t e = state[4];
    for (; count > 0; count--, blocks += 64) {
        uint32x4_t words[4], before = abcd;
        uint32_t last = e;
        for (int i = 0; i < 4; i++)
            words[i] = word_of(blocks, i);
        for (int i = 0; i < 20; i++) {
            uint32x4_t now = words[i % 4];
            if (i >= 4)
                now = words[i % 4] = vsha1su1q_u32(vsha1su0q_u32(now, words[(i + 1) % 4], words[(i + 2) % 4]), words[(i + 3) % 4]);
            now = vaddq_u32(now, vdupq_n_u32(constants[i / 5]));
            uint32_t next = vsha1h_u32(vgetq_lane_u32(abcd, 0));
            abcd = i < 5 ? vsha1cq_u32(abcd, e, now) : i / 5 == 2 ? vsha1mq_u32(abcd, e, now) : vsha1pq_u32(abcd, e, now);
            e = next;
        }
        abcd = vaddq_u32(abcd, before);
        e += last;
    }
    vst1q_u32(state, abcd);
    state[4] = e;
}

void sha256(uint32_t *state, const byte *blocks, long count, const uint32_t *constants) {
    uint32x4_t abcd = vld1q_u32(state), efgh = vld1q_u32(state + 4);
    for (; count > 0; count--, blocks += 64) {
        uint32x4_t words[4], first = abcd, second = efgh;
        for (int i = 0; i < 4; i++)
            words[i] = word_of(blocks, i);
        for (int i = 0; i < 16; i++) {
            uint32x4_t now = words[i % 4];
            if (i >= 4)
                now = words[i % 4] = vsha256su1q_u32(vsha256su0q_u32(now, words[(i + 1) % 4]), words[(i + 2) % 4], words[(i + 3) % 4]);
            now = vaddq_u32(now, vld1q_u32(constants + 4 * i));
            uint32x4_t before = abcd;
            abcd = vsha256hq_u32(abcd, efgh, now);
            efgh = vsha256h2q_u32(efgh, before, now);
        }
        abcd = vaddq_u32(abcd, first);
        efgh = vaddq_u32(efgh, second);
    }
    vst1q_u32(state, abcd);
    vst1q_u32(state + 4, efgh);
}

// (libraries have it for processors that they ask for it, in a function of its own)
__attribute__((target("sha3")))
void sha512(uint64_t *state, const byte *blocks, long count, const uint64_t *constants) {
    uint64x2_t ab = vld1q_u64(state), cd = vld1q_u64(state + 2), ef = vld1q_u64(state + 4), gh = vld1q_u64(state + 6);
    for (; count > 0; count--, blocks += 128) {
        uint64x2_t words[8], first = ab, second = cd, third = ef, fourth = gh;
        for (int i = 0; i < 8; i++)
            words[i] = vreinterpretq_u64_u8(vrev64q_u8(vld1q_u8(blocks + 16 * i)));
        for (int i = 0; i < 40; i++) {
            uint64x2_t now = words[i % 8];
            if (i >= 8)
                now = words[i % 8] = vsha512su1q_u64(
                    vsha512su0q_u64(now, words[(i + 1) % 8]), words[(i + 7) % 8], vextq_u64(words[(i + 4) % 8], words[(i + 5) % 8], 1));
            now = vaddq_u64(now, vld1q_u64(constants + 2 * i));
            uint64x2_t sums = vsha512hq_u64(vaddq_u64(vextq_u64(now, now, 1), gh), vextq_u64(ef, gh, 1), vextq_u64(cd, ef, 1));
            uint64x2_t next = vsha512h2q_u64(sums, cd, ab);
            gh = ef;
            ef = vaddq_u64(cd, sums);
            cd = ab;
            ab = next;
        }
        ab = vaddq_u64(ab, first);
        cd = vaddq_u64(cd, second);
        ef = vaddq_u64(ef, third);
        gh = vaddq_u64(gh, fourth);
    }
    vst1q_u64(state, ab);
    vst1q_u64(state + 2, cd);
    vst1q_u64(state + 4, ef);
    vst1q_u64(state + 6, gh);
}

// Each step by itself
void mix(byte *block) { vst1q_u8(block, vaesmcq_u8(vld1q_u8(block))); }
void mix_back(byte *block) { vst1q_u8(block, vaesimcq_u8(vld1q_u8(block))); }

// Where the test puts what it gives, and reads what it gets, whatever a pointer of the program is
static byte room[4096] __attribute__((aligned(16)));
byte *place(int at) { return room + at; }
void put(int at, int value) { room[at] = value; }
int get(int at) { return room[at]; }
