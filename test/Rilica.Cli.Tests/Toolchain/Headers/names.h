/* Where the names of the types are from. */

/* A typedef is before a tag, the first before others, and one of a qualified type or of a pointer is no name of the type */
typedef const struct tagged constant_tagged;
typedef struct tagged *tagged_ptr;
typedef struct tagged tagged_t;
typedef struct tagged tagged_too;
struct tagged { int a; };

/* By its place: the first field of several, through arrays and pointers */
struct owner {
    struct { int a; } item[3][2];
    struct { int z; } *more, *again;
    union { int i; struct { char c; } inner; } u;
    enum { ON, OFF } state;
    struct { struct { long deep; } level; } nested;
    int (*callback)(struct { int unseen; } *);
};

/* By a typedef that leads to it */
typedef struct { int x; } *Handle;
typedef union { int x; float y; } Pair[2];
typedef enum { UP, DOWN } *Direction;
typedef struct { int first; } First, Second;
typedef struct { int both; } *BothPtr, Both;
struct holder { Handle handle; };

/* Two types of one name, and names that a description has for its own types */
struct same { int a; };
typedef struct different { int b; } same;
typedef enum { NONE } owner_u;
struct u8 { int a; };
union func { int a; };

/* Only a parameter has it */
void use(Handle handle, Pair pair, struct only_here *here, struct { int a; } *nowhere);
void use_too(struct same *a, same *b, constant_tagged *c, Direction d, struct u8 *e);
