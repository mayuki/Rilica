// Normal musl startup runs once. The host records the stack pointer just before
// entering the application and uses that same boundary when resuming a child.
extern int poc_begin(int, char **);
int main(int argc, char **argv) { return poc_begin(argc, argv); }
volatile int poc_replaying;
void poc_set_replay(int enabled) { poc_replaying=enabled; }

// On a hot loop the normal path only reads one guest word. Cross the
// managed boundary when a snapshot has been requested by another thread.
extern void poc_pause(void);
static _Atomic int pending;
void poc_request(int value) { __c11_atomic_store(&pending, value, __ATOMIC_RELEASE); }
void poc_poll(void) { if (__c11_atomic_load(&pending, __ATOMIC_ACQUIRE)) poc_pause(); }
