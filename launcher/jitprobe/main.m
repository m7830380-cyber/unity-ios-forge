// JIT probe: which way of getting executable memory works on this device?
//
// Each strategy writes `mov w0,#42; ret`, runs it, rewrites it to `mov w0,#7; ret` and runs it again
// (Mono patches code after emitting it, so rewriting must work too). A strategy that kills the app
// (code-signing faults are SIGKILL, uncatchable) is recorded in a marker file and reported as CRASHED
// on the next launch, which then carries on with the remaining strategies.
#import <UIKit/UIKit.h>
#include <sys/mman.h>
#include <dlfcn.h>
#include <unistd.h>
#include <mach/mach.h>
#include <libkern/OSCacheControl.h>
#include <signal.h>
#include <pthread.h>

extern int csops(pid_t pid, unsigned int ops, void *useraddr, size_t usersize);
#define CS_OPS_STATUS 0
#define CS_GET_TASK_ALLOW 0x00000004
#define CS_DEBUGGED 0x10000000

static const uint32_t CODE42[] = { 0x52800540, 0xd65f03c0 };   // mov w0,#42 ; ret
static const uint32_t CODE7[]  = { 0x528000e0, 0xd65f03c0 };   // mov w0,#7  ; ret
typedef int (*fn_t)(void);
static size_t PG;

static NSString *docs(NSString *name) {
    NSString *d = NSSearchPathForDirectoriesInDomains(NSDocumentDirectory, NSUserDomainMask, YES)[0];
    return [d stringByAppendingPathComponent:name];
}

static int run(void *exec) { sys_icache_invalidate(exec, sizeof CODE42); return ((fn_t)exec)(); }

static NSString *check(int a, int b) {
    if (a == 42 && b == 7) return @"OK";
    return [NSString stringWithFormat:@"WRONG (%d, %d)", a, b];
}

// S1: one RWX mapping with MAP_JIT (needs dynamic-codesigning or CS_DEBUGGED)
static NSString *s_rwx_mapjit(void) {
    void *p = mmap(NULL, PG, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANON | MAP_JIT, -1, 0);
    if (p == MAP_FAILED) return [NSString stringWithFormat:@"mmap failed: %s", strerror(errno)];
    memcpy(p, CODE42, sizeof CODE42); int a = run(p);
    memcpy(p, CODE7, sizeof CODE7); int b = run(p);
    munmap(p, PG); return check(a, b);
}

// S2: one RWX mapping, no MAP_JIT
static NSString *s_rwx_plain(void) {
    void *p = mmap(NULL, PG, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANON, -1, 0);
    if (p == MAP_FAILED) return [NSString stringWithFormat:@"mmap failed: %s", strerror(errno)];
    memcpy(p, CODE42, sizeof CODE42); int a = run(p);
    memcpy(p, CODE7, sizeof CODE7); int b = run(p);
    munmap(p, PG); return check(a, b);
}

// S3: RW -> mprotect RX -> run -> back to RW -> rewrite -> RX -> run (CS_DEBUGGED style)
static NSString *s_toggle(void) {
    void *p = mmap(NULL, PG, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON, -1, 0);
    if (p == MAP_FAILED) return [NSString stringWithFormat:@"mmap failed: %s", strerror(errno)];
    memcpy(p, CODE42, sizeof CODE42);
    if (mprotect(p, PG, PROT_READ | PROT_EXEC)) return [NSString stringWithFormat:@"mprotect RX failed: %s", strerror(errno)];
    int a = run(p);
    if (mprotect(p, PG, PROT_READ | PROT_WRITE)) return [NSString stringWithFormat:@"mprotect RW failed: %s", strerror(errno)];
    memcpy(p, CODE7, sizeof CODE7);
    if (mprotect(p, PG, PROT_READ | PROT_EXEC)) return [NSString stringWithFormat:@"mprotect RX(2) failed: %s", strerror(errno)];
    int b = run(p);
    munmap(p, PG); return check(a, b);
}

// S4: MAP_JIT + per-thread pthread_jit_write_protect_np (the macOS Apple Silicon way Mono already uses)
static NSString *s_mapjit_wp(void) {
    void (*wp)(int) = dlsym(RTLD_DEFAULT, "pthread_jit_write_protect_np");
    int (*supp)(void) = dlsym(RTLD_DEFAULT, "pthread_jit_write_protect_supported_np");
    if (!wp) return @"pthread_jit_write_protect_np not present";
    NSString *s = [NSString stringWithFormat:@"supported_np=%d; ", supp ? supp() : -1];
    void *p = mmap(NULL, PG, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANON | MAP_JIT, -1, 0);
    if (p == MAP_FAILED) return [s stringByAppendingFormat:@"mmap failed: %s", strerror(errno)];
    wp(0); memcpy(p, CODE42, sizeof CODE42); wp(1); int a = run(p);
    wp(0); memcpy(p, CODE7, sizeof CODE7); wp(1); int b = run(p);
    munmap(p, PG); return [s stringByAppendingString:check(a, b)];
}

// S5: dual mapping - RX view for executing, RW alias (vm_remap) for writing (QEMU split-wx style)
static NSString *s_dual(void) {
    void *rx = mmap(NULL, PG, PROT_READ | PROT_EXEC, MAP_PRIVATE | MAP_ANON | MAP_JIT, -1, 0);
    BOOL jit = YES;
    if (rx == MAP_FAILED) { jit = NO; rx = mmap(NULL, PG, PROT_READ | PROT_EXEC, MAP_PRIVATE | MAP_ANON, -1, 0); }
    if (rx == MAP_FAILED) return [NSString stringWithFormat:@"mmap failed: %s", strerror(errno)];
    vm_address_t rw = 0; vm_prot_t cur, max;
    kern_return_t kr = vm_remap(mach_task_self(), &rw, PG, 0, VM_FLAGS_ANYWHERE, mach_task_self(), (vm_address_t)rx,
                                FALSE, &cur, &max, VM_INHERIT_NONE);
    if (kr != KERN_SUCCESS) return [NSString stringWithFormat:@"vm_remap failed: %d", kr];
    if (mprotect((void *)rw, PG, PROT_READ | PROT_WRITE)) return [NSString stringWithFormat:@"alias mprotect RW failed: %s", strerror(errno)];
    memcpy((void *)rw, CODE42, sizeof CODE42); int a = run(rx);
    memcpy((void *)rw, CODE7, sizeof CODE7); int b = run(rx);
    return [NSString stringWithFormat:@"(MAP_JIT=%d) %@", jit, check(a, b)];
}


// S6: lazy page flipping from a fault handler (what Mono will do): page starts RX; a write faults ->
// handler makes it RW and the write retries; executing it then faults -> handler makes it RX again.
// Also checks a second thread executing while the main thread rewrites.
static void *g6page; static volatile int g6rw, g6faults;
static void s6_handler(int sig, siginfo_t *si, void *uc) {
    char *a = si->si_addr;
    if (a >= (char *)g6page && a < (char *)g6page + PG) {
        g6faults++;
        if (g6rw) { mprotect(g6page, PG, PROT_READ | PROT_EXEC); g6rw = 0; sys_icache_invalidate(g6page, PG); }
        else { mprotect(g6page, PG, PROT_READ | PROT_WRITE); g6rw = 1; }
        return;
    }
    signal(sig, SIG_DFL);
}
static volatile int g6stop, g6bad; static volatile long g6calls;
static void *s6_thread(void *x) {
    while (!g6stop) { int r = ((fn_t)g6page)(); if (r != 42 && r != 7) g6bad++; g6calls++; }
    return NULL;
}
static NSString *s_fault_flip(void) {
    struct sigaction sa = {0}, o1, o2; sa.sa_sigaction = s6_handler; sa.sa_flags = SA_SIGINFO; sigemptyset(&sa.sa_mask);
    sigaction(SIGBUS, &sa, &o1); sigaction(SIGSEGV, &sa, &o2);
    g6page = mmap(NULL, PG, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON, -1, 0);
    if (g6page == MAP_FAILED) return @"mmap failed";
    memcpy(g6page, CODE42, sizeof CODE42);
    mprotect(g6page, PG, PROT_READ | PROT_EXEC); g6rw = 0; sys_icache_invalidate(g6page, PG);
    int a = ((fn_t)g6page)();
    memcpy(g6page, CODE7, sizeof CODE7);           // faults: RX -> RW
    int b = ((fn_t)g6page)();                      // faults: RW -> RX
    int single = g6faults;
    pthread_t t; pthread_create(&t, NULL, s6_thread, NULL);
    for (int i = 0; i < 2000; i++) {
        volatile uint32_t *w = g6page; w[0] = (i & 1) ? CODE7[0] : CODE42[0];
        usleep(50);
    }
    g6stop = 1; pthread_join(t, NULL);
    sigaction(SIGBUS, &o1, NULL); sigaction(SIGSEGV, &o2, NULL);
    return [NSString stringWithFormat:@"%@ (faults %d single, %d total, other-thread calls %ld, bad %d)",
            check(a, b), single, g6faults, g6calls, g6bad];
}

typedef NSString *(*strategy_t)(void);
static const struct { const char *name; strategy_t fn; } STRATS[] = {
    { "S3 mprotect toggle RW<->RX", s_toggle },
    { "S5 dual mapping (vm_remap)", s_dual },
    { "S4 MAP_JIT + jit_write_protect", s_mapjit_wp },
    { "S1 RWX + MAP_JIT", s_rwx_mapjit },
    { "S2 RWX plain", s_rwx_plain },
    { "S6 fault-handler page flip", s_fault_flip },
};
#define NSTRATS (sizeof STRATS / sizeof STRATS[0])

static NSMutableDictionary *gRes;
static NSString *gMode;
static NSMutableString *gLog;

static NSString *render(NSString *status) {
    uint32_t flags = 0; csops(getpid(), CS_OPS_STATUS, &flags, sizeof flags);
    NSMutableString *out = [NSMutableString new];
    [out appendFormat:@"iOS %@  %@\n", UIDevice.currentDevice.systemVersion, UIDevice.currentDevice.model];
    [out appendFormat:@"cs flags 0x%08x  CS_DEBUGGED=%d  get-task-allow=%d\n", flags, !!(flags & CS_DEBUGGED), !!(flags & CS_GET_TASK_ALLOW)];
    [out appendFormat:@"this launch: %@\n\n", [gMode isEqual:@"plain"] ? @"normal" : @"JIT-enabled"];
    [out appendFormat:@">> %@\n\n", status];
    for (NSString *m in @[ @"plain", @"debugged" ]) {
        BOOL any = NO;
        for (size_t i = 0; i < NSTRATS; i++) {
            NSString *v = gRes[[NSString stringWithFormat:@"%@|%s", m, STRATS[i].name]];
            if (!v) continue;
            if (!any) [out appendFormat:@"[%@ launch]\n", [m isEqual:@"plain"] ? @"normal" : @"JIT-enabled"];
            any = YES;
            [out appendFormat:@"  %s: %@\n", STRATS[i].name, v];
        }
        if (any) [out appendString:@"\n"];
    }
    [out writeToFile:docs(@"jitprobe.txt") atomically:YES encoding:NSUTF8StringEncoding error:nil];
    return out;
}

static void probeInit(void) {
    PG = getpagesize();
    gRes = [NSMutableDictionary dictionaryWithContentsOfFile:docs(@"jitprobe.plist")] ?: [NSMutableDictionary new];
    NSString *markPath = docs(@"jitprobe.pending");
    NSString *pending = [NSString stringWithContentsOfFile:markPath encoding:NSUTF8StringEncoding error:nil];
    if (pending.length) gRes[pending] = @"CRASHED (app was killed)";
    [[NSFileManager defaultManager] removeItemAtPath:markPath error:nil];
    [gRes writeToFile:docs(@"jitprobe.plist") atomically:YES];
    uint32_t flags = 0; csops(getpid(), CS_OPS_STATUS, &flags, sizeof flags);
    gMode = (flags & CS_DEBUGGED) ? @"debugged" : @"plain";
}

// index of the next untested strategy for this launch mode, or -1
static long nextPending(void) {
    for (size_t i = 0; i < NSTRATS; i++)
        if (!gRes[[NSString stringWithFormat:@"%@|%s", gMode, STRATS[i].name]]) return (long)i;
    return -1;
}

static void runOne(long i) {
    NSString *key = [NSString stringWithFormat:@"%@|%s", gMode, STRATS[i].name];
    NSString *markPath = docs(@"jitprobe.pending");
    [key writeToFile:markPath atomically:YES encoding:NSUTF8StringEncoding error:nil];
    sync();
    gRes[key] = STRATS[i].fn();
    [[NSFileManager defaultManager] removeItemAtPath:markPath error:nil];
    [gRes writeToFile:docs(@"jitprobe.plist") atomically:YES];
}

@interface VC : UIViewController
@end
@implementation VC {
    UITextView *_tv;
}
- (void)viewDidLoad {
    [super viewDidLoad];
    self.view.backgroundColor = UIColor.systemBackgroundColor;
    _tv = [[UITextView alloc] initWithFrame:CGRectInset(self.view.bounds, 12, 50)];
    _tv.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
    _tv.editable = NO;
    _tv.font = [UIFont monospacedSystemFontOfSize:13 weight:UIFontWeightRegular];
    [self.view addSubview:_tv];
    UIButton *b = [UIButton buttonWithType:UIButtonTypeSystem];
    [b setTitle:@"Copy results" forState:UIControlStateNormal];
    b.frame = CGRectMake(12, self.view.bounds.size.height - 48, 140, 40);
    b.autoresizingMask = UIViewAutoresizingFlexibleTopMargin;
    [b addTarget:self action:@selector(copyText) forControlEvents:UIControlEventTouchUpInside];
    [self.view addSubview:b];
    UIButton *r = [UIButton buttonWithType:UIButtonTypeSystem];
    [r setTitle:@"Reset" forState:UIControlStateNormal];
    r.frame = CGRectMake(self.view.bounds.size.width - 112, self.view.bounds.size.height - 48, 100, 40);
    r.autoresizingMask = UIViewAutoresizingFlexibleTopMargin | UIViewAutoresizingFlexibleLeftMargin;
    [r addTarget:self action:@selector(reset) forControlEvents:UIControlEventTouchUpInside];
    [self.view addSubview:r];
    probeInit();
    [self step];
}
// Show the screen first, then run one test at a time with a visible pause, so a test that kills
// the app is obvious and every reopen makes progress.
- (void)step {
    long i = nextPending();
    if (i < 0) {
        _tv.text = render([NSString stringWithFormat:@"DONE for %@ launch. %@",
            [gMode isEqual:@"plain"] ? @"normal" : @"JIT-enabled",
            [gMode isEqual:@"plain"] ? @"Now open it with TrollStore \"Open with JIT\" (it may close a few times; keep reopening), then Copy results."
                                     : @"Tap Copy results and send them."]);
        return;
    }
    _tv.text = render([NSString stringWithFormat:@"Running %s ... if the app closes now, that's a result: just open it again (same way) and it continues.", STRATS[i].name]);
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(0.8 * NSEC_PER_SEC)), dispatch_get_main_queue(), ^{
        runOne(i);
        [self step];
    });
}
- (void)copyText { UIPasteboard.generalPasteboard.string = _tv.text; }
- (void)reset {
    for (NSString *f in @[ @"jitprobe.plist", @"jitprobe.pending", @"jitprobe.txt" ])
        [[NSFileManager defaultManager] removeItemAtPath:docs(f) error:nil];
    probeInit();
    [self step];
}
@end

@interface AD : UIResponder <UIApplicationDelegate>
@property (nonatomic, strong) UIWindow *window;
@end
@implementation AD
- (BOOL)application:(UIApplication *)a didFinishLaunchingWithOptions:(NSDictionary *)o {
    self.window = [[UIWindow alloc] initWithFrame:UIScreen.mainScreen.bounds];
    self.window.rootViewController = [VC new];
    [self.window makeKeyAndVisible];
    return YES;
}
@end

int main(int argc, char **argv) {
    @autoreleasepool { return UIApplicationMain(argc, argv, nil, NSStringFromClass(AD.class)); }
}
