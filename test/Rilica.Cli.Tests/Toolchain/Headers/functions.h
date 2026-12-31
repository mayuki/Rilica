/* What a function can take and return, and which functions and variables are those of a library. */
#ifndef FUNCTIONS_H
#define FUNCTIONS_H

#include <stdarg.h>
#include <stddef.h>
#include <stdint.h>

/* The numbers of C: a plain char has no sign on this processor, and a long has 64 bits */
_Bool numbers(char plain, signed char least, unsigned char byte, short s, unsigned short us, int i, unsigned u, float f);
double wide(long l, unsigned long ul, long long ll, unsigned long long ull, size_t size, ptrdiff_t difference, double d);
int8_t with_sizes(uint8_t a, int16_t b, uint32_t c, int64_t d, uintptr_t e, wchar_t f);

/* Names of names */
typedef unsigned char Byte;
typedef Byte Bytef;
typedef const Bytef *Text;
typedef void *Any;
Any names(Text text, const volatile Bytef *restrict bytes, Bytef **out, Any *any);

/* An array and a function are taken as pointers */
void arrays(int whole[4], const char *const names[], int rows[][3], int (*row)[3], int callback(void *), void (*const *callbacks)(int));

/* A declaration need not name its parameters, and two can name different ones */
int unnamed(int, const char *, int count);
int named_twice(int first, int);
int named_twice(int, int second);
int named_like_another(int, int arg1);

/* The keywords of C# */
void keywords(int in, int out, void *object, const char *string);

/* Whether a pointer can be null is no part of a type. Of a function that clang knows, version 22 says it itself */
void never_null(const char *_Nonnull text, char *_Nullable *_Nonnull texts, Text _Nonnull const constant);
int snprintf(char *restrict text, size_t size, const char *restrict format, ...);

int with_more(const char *format, ...);
int with_list(const char *format, va_list list);
int with_pointer_to_list(va_list *list);
void nothing(void);

/* A macro of the same name says nothing of the function */
int renamed(int value);
#define renamed(value) other(value)
long again(long value);
#define again renamed

/* Names in the object, which are those of the exports */
int name_in_c(int value) __asm__("name_in_object");
extern int variable_in_c __asm__("variable_in_object");

/* Variables: without a length only here */
extern int count;
extern const char version[];
extern const char *const messages[10];
extern struct hidden instance;
extern struct hidden *instances;
int defined_here;

/* Nothing of these is there for others */
static inline int inlined(int value) { return value; }
static int local(int value) { return value; }
static int own;
inline int without_a_body(int value) { return value; }

/* This is one that others can use: one of its declarations is not inline */
inline int inline_and_not(int value) { return value; }
extern int inline_and_not(int value);

/* What there is no type of .NET for */
int without_prototype();
long double extended(int value);
__int128 of_128_bits(void);
void takes_128_bits(int first, unsigned __int128 value);
void atomic(_Atomic int value);
void takes_atomic(_Atomic int *value);
void complex(_Complex double value);
typedef float four __attribute__((vector_size(16)));
four vector(void);
void takes_vector(four *value);
void takes_extended(long double *value);
void takes_unnamed(struct { int a; } value);

#endif
