/* Structures, unions and enumerations with their layout. */
#include <stdarg.h>
#include <stdint.h>

/* Known by a pointer alone, with a definition after its use, and in itself */
struct opaque;
typedef struct opaque *opaque_ptr;
typedef struct later later;
later *find(struct opaque *in);
struct later { later *next; opaque_ptr opaque; char kind; };

/* Bits are no fields, and what is after them is where it is */
struct bits { unsigned a : 3, : 2, b : 7; int after; struct { unsigned inner : 1; int beside; }; int last : 4; };

/* The members of what has no name are those of the structure */
struct members {
    int tag;
    union { int64_t number; double real; struct { short low, high; }; const char *text; };
    union { int i; float f; } named;
};

/* Arrays, of arrays, of pointers, of structures; and those that have no elements or no length */
struct arrays { uint8_t bytes[13]; int matrix[3][4]; void *reserved[6]; struct members members[2]; void (*handlers[2])(int); };
struct open { int count; int data[]; };
struct open_as_before { int count; int none[0]; int data[0]; };

/* Layouts that a declaration changes */
struct __attribute__((packed)) packed { char a; int64_t b; short c; };
#pragma pack(push, 2)
struct packed_to_two { char a; int64_t b; char c; };
#pragma pack(pop)
struct aligned { char a; _Alignas(32) int b; };
typedef struct { char a; double b; } __attribute__((aligned(64))) lines[2];
typedef struct { char c[3]; } small_of_four __attribute__((aligned(4)));
struct with_small { char before; small_of_four small; };
struct has_strange { long double extended; __int128 wide; va_list list; _Atomic int atomic; int after; };
struct empty {};
struct has_empty { struct empty nothing; int something; };
union either { int a; char b[6]; };
int by_value(struct members members, union either either);

/* What is not passed as its type says */
struct only_bits { int : 32; };
typedef union { int *numbers; const char *text; } transparent __attribute__((transparent_union));
int takes_empty(struct empty nothing);
struct only_bits returns_nothing(int value);
int takes_transparent(transparent value);
transparent returns_transparent(transparent *value);

/* More than a type of .NET can have; nothing is wrong with what is beside it */
struct large { int before; char data[200000000]; int after; };

/* Enumerations, whose integer and values clang knows */
enum signed_ones { LEAST = -5, NEXT, SKIPPED = 10, AFTER_SKIPPED };
typedef enum { FIRST, SECOND, THIRD } unsigned_ones;
typedef enum wide { SMALL = 1, LARGE = 0xFFFFFFFF0ull, LARGEST = 0xFFFFFFFFFFFFFFFFull } wide_ones;
typedef enum __attribute__((packed)) { TINY = 200 } tiny;
enum { ALONE = 7, NEGATIVE = -7, OF_64_BITS = 1ll << 40, WITHOUT_SIGN = 0xFFFFFFFFu };
enum { ALL = 0xFFFFFFFFFFFFFFFFull };
enum signed_ones turn(unsigned_ones a, wide_ones b, tiny *c);
enum truth : _Bool { NO, YES };
enum truth is(enum truth value);

/* A macro of the same name says nothing of the enumerator or the field */
#define SECOND 100
#define tag LEAST
#define next (*next)
#define ALONE 1
