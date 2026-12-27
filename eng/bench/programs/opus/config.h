/*
 * How eng/bench/programs.sh compiles Opus, in place of what its configure script writes: with floating point, and for AArch64 with
 * its functions of arm_neon.h, which every such processor runs (so it does not ask which it is).
 */
#define OPUS_BUILD 1
#define PACKAGE_VERSION "1.5.2"
#define VAR_ARRAYS 1
#define HAVE_LRINT 1
#define HAVE_LRINTF 1
#define HAVE_STDINT_H 1
#define FLOAT_APPROX 1
#define NDEBUG 1

#ifdef __ARM_NEON
#define OPUS_ARM_ASM 1
#define OPUS_ARM_MAY_HAVE_NEON_INTR 1
#define OPUS_ARM_PRESUME_NEON_INTR 1
#define OPUS_ARM_PRESUME_AARCH64_NEON_INTR 1
#endif
