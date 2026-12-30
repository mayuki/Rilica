// Normal musl startup runs once. The host records the stack pointer just before
// entering the application and uses that same boundary when resuming a child.
extern int poc_begin(int, char **);
int main(int argc, char **argv) { return poc_begin(argc, argv); }
volatile int poc_replaying;
void poc_set_replay(int enabled) { poc_replaying=enabled; }
