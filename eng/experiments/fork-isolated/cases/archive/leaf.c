#include <unistd.h>

typedef int (*handler)(int);
extern handler volatile table[];
int calls;

int first(int x) {
    calls++;
    // Re-evaluating the table lookup in the child would pick the wrong target.
    table[0] = table[2];
    int pid = fork();
    return pid ? pid : -x;
}

int second(int x) {
    calls++;
    int pid = fork();
    return pid ? pid : -(x + 1);
}

static int hidden(int x) {
    int pid = fork();
    return pid ? pid : -x;
}

// The caller cannot trace this return value to the hidden callback.
handler opaque(void) { return hidden; }
