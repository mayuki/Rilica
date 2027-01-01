/* Types of functions, of which a program has pointers. */
#define _GNU_SOURCE
#include <stdarg.h>
#include <stddef.h>
#include <stdio.h>

/* By a typedef of a pointer or of the type itself, the first one where a name has others. A function need not have it */
typedef int (*compare)(const void *a, const void *b);
typedef size_t write_func(const char *data, size_t size, void *user);
typedef write_func *write_ptr;
typedef compare order;
typedef void (*only_by_variable_arguments)(int what, ...);
int set(int option, ...);

void sort(void *items, size_t count, compare by, const order then);
void write_by(write_func first, write_func *second, write_ptr third, write_ptr *others);

/* By the place where it is */
typedef struct stream {
    void *(*alloc)(void *user, unsigned count, unsigned size);
    void (*const free)(void *user, void *data);
    write_ptr write;
    compare by[2];
    int (*rows[2][3])(struct stream *);
    struct { void (*close)(void); } nested;
} stream;
int open_stream(stream *s, int (*)(int), void callback(stream *), void (**out)(void));
void (*replace(void (*handler)(int)))(int);
extern void (*hook)(const char *);
extern compare hooks[4];

/* What its own types are of */
typedef enum { LOW, HIGH } level;
typedef struct { int x, y; } point;
typedef level (*all_types)(_Bool, signed char, unsigned short, level, double, point, va_list, struct unseen *, int[4], point (*)(level), compare);
void nested_in(void (*outer)(int (*inner)(int, void (*innermost)(void))));

/* Of the C library, only where the library uses it */
void read_by(cookie_read_function_t *read);

/* What the description has nothing for, but pointers to it */
typedef int without_prototype();
typedef long double (*extended)(void);
typedef void (*takes_extended)(int, long double);
typedef struct {} nothing;
typedef void (*takes_nothing)(nothing);
typedef union { int *numbers; const char *text; } transparent __attribute__((transparent_union));
typedef void (*takes_transparent)(transparent);
struct large { char data[3000000000]; };
typedef struct large (*returns_large)(void);
typedef void (*takes_large)(int, struct large);
typedef void (*takes_opaque)(struct unseen);
void with_all(without_prototype *a, extended b, takes_extended c, takes_nothing d, takes_transparent e, returns_large f, takes_large g, takes_opaque h);

/* A function without types of its own says what a program gives it, and names that another type has */
void skipped(long double value, void (*done)(void));
struct same { int a; };
typedef void (*same)(struct same *);
struct owner { void (*same)(void); };
typedef void owner_same(int);
void same_names(same a, void (*b)(void));
typedef void (*first)(void (*)(short));
typedef void (*first_arg1)(long);

/* An enumeration can have more bits than an integer of C# */
enum wide : __int128 { WIDE = 1 };
struct with_wide { int before; enum wide value, values[2], *pointer; int after; };
typedef void (*takes_wide)(int, enum wide);
typedef enum wide (*returns_wide)(enum wide *);
enum wide wide_value(struct with_wide *s, takes_wide a, returns_wide b);
extern enum wide wides;
