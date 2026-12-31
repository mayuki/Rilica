/* Macros that are constants, and all the others that a header has. */
#include <limits.h>
#include <stdbool.h>

#ifndef MACROS_H
#define MACROS_H

typedef unsigned long uLong;
enum color { RED = 2 };
enum wide { WIDE = 0x100000000 };
enum { SAME = 1, OTHER = 3 };

/* Integers: each with the type that it has in C, which is int for what is smaller */
#define Z_OK 0
#define Z_DEFAULT_COMPRESSION (-1)
#define SUM (Z_OK + /* a comment */ \
    2)
#define UNSIGNED 0x80000000
#define LONG 5L
#define LARGEST ((uLong)-1)
#define SIZE sizeof(int[4])
#define LETTER 'a'
#define QUOTE '"'
#define NARROW ((unsigned char)200)
#define YES true
#define OF_SYSTEM INT_MAX
#define LATER DEFINED_LATER
#define DEFINED_LATER 7
#define COLOR RED
#define COLOR_ITSELF ((enum color)RED)
#define COLOR_WIDE WIDE
#define SAME SAME
#define TRUNCATED ((int)1.9)
#define HIGHEST_BIT (1 << 31)
#define HIGHEST_BIT_OF_LONG ((uLong)1 << 63)

/* Text and floating-point numbers, as they are written */
#define VERSION "1.3.1"
#define TWO_PARTS "zlib " VERSION
#define ESCAPES "\t\"\\\x01\177 \?'{("
#define UTF8 "\u00e9\U0001F600"
#define UTF8_TOO u8"\u00e9"
#define EMPTY_TEXT ""
#define WITH_END "a\0" "1"
#define PI 3.25
#define MINUS (-1.5e300)
#define PLUS +0.5
#define SINGLE 1.1f

/* None: no value, or none that .NET has a constant for */
#define NOTHING
#define FUNCTION(a) (a)
#define TYPE unsigned long
#define STORAGE extern
#define ATTRIBUTE __attribute__((visibility("default")))
#define UNKNOWN not_declared
#define POINTER ((void *)0)
#define LARGE ((__int128)1 << 100)
#define WIDE_TEXT L"wide"
#define NO_TEXT "\351"
#define COMPUTED (1.0 / 4)
#define LONG_DOUBLE 1.5L
#define INFINITE 1e999
#define ZERO_DIVIDED (1 / 0)
#define SHIFTED_OUT (1 << 64)
#define SHIFTED_OUT_INSIDE (1 + (1L << (32 + 0) << +64))
#define SHIFTED_BACK (1 >> -1)
#define BITS 32
#define SHIFTED_BY_MACRO (1u << BITS)
#define SEVERAL 1, 2, 3
#define SEVERAL_TOO SEVERAL
#define _Reserved 1
#define __reserved 1
#define TAKEN_AWAY 1
#undef TAKEN_AWAY

/* None: another value in each place or on each day */
#define LINE __LINE__
#define INDIRECT_LINE (LINE + 1)
#define BUILT "on " __DATE__
#define COUNT __COUNTER__
#define PRAGMA _Pragma("GCC poison LAST") 1

/* What would take all that follows with it, or be a number in spite of an error */
#define BEGIN {
#define END }
#define OPEN (
#define CLOSE )
#define DO do {
#define EXTERN_C extern "C" {
#define PAIRS_BUT_NOT_NESTED }; int y = 1; enum { z = 1
#define HALF ( 1
#define INDIRECT_BEGIN BEGIN
#define INDIRECT_OPEN OPEN
#define INDIRECT_HALF HALF
#define INDIRECT_BOTH 1 CLOSE + OPEN 2
#define DIGRAPH <%

/* What clang does not end at in C */
#define OF_CPP ::name
#define INDIRECT_OF_CPP OF_CPP

/* The name of a parameter is no macro's */
#define line __LINE__
#define ADD(line, second) ((line) + (second))
#define ADDED ADD(3, 4)

/* An enumerator that is hidden, and one that is not */
enum { HIDDEN = 1, HIDDEN_BY_NOTHING = 2, CALLED = 3 };
#define HIDDEN ((void *)0)
#define HIDDEN_BY_NOTHING
#define CALLED(a) a

#define KEPT 1
#pragma push_macro("KEPT")
#undef KEPT
#define KEPT 2
#pragma pop_macro("KEPT")
#pragma push_macro("NOT_THERE")
#define NOT_THERE 1
#pragma pop_macro("NOT_THERE")

#undef Z_AGAIN
#define Z_AGAIN 1
#undef Z_AGAIN
#define Z_AGAIN 2
#define LAST 1000000

int function(void);

#endif
