#include <unistd.h>

typedef int (*handler)(int);
// The selected definition in the other archive must replace this fallback.
__attribute__((weak)) int first(int x) { (void)x; return -1; }
extern int second(int);
extern handler opaque(void);
static int add(int x) { return x + 3; }
handler volatile table[] = {first, second, add};

int route(int choice, int value) {
    // The direct child exits. An indirect child must return to main.
    if (choice < 0) {
        int pid = fork();
        if (!pid) _exit(0);
        return pid;
    }
    handler before = table[2];
    handler selected = choice == 3 ? opaque() : table[choice];
    int result = selected(value);
    // Both this pointer and the target above live across the resume edge.
    return result < -1 ? -before(-result) : result;
}
