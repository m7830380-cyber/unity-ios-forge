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

typedef NSString *(*strategy_t)(void);
static const struct { const char *name; strategy_t fn; } STRATS[] = {
    { "S3 mprotect toggle RW<->RX", s_toggle },
    { "S5 dual mapping (vm_remap)", s_dual },
    { "S4 MAP_JIT + jit_write_protect", s_mapjit_wp },
    { "S1 RWX + MAP_JIT", s_rwx_mapjit },
    { "S2 RWX plain", s_rwx_plain },
};
#define NSTRATS (sizeof STRATS / sizeof STRATS[0])

static NSString *probe(void) {
    PG = getpagesize();
    NSString *resPath = docs(@"jitprobe.txt"), *markPath = docs(@"jitprobe.pending");
    NSMutableDictionary *res = [NSMutableDictionary dictionaryWithContentsOfFile:docs(@"jitprobe.plist")] ?: [NSMutableDictionary new];

    NSString *pending = [NSString stringWithContentsOfFile:markPath encoding:NSUTF8StringEncoding error:nil];
    if (pending.length) res[pending] = @"CRASHED (app was killed)";
    [[NSFileManager defaultManager] removeItemAtPath:markPath error:nil];

    uint32_t flags = 0; csops(getpid(), CS_OPS_STATUS, &flags, sizeof flags);
    NSMutableString *out = [NSMutableString new];
    [out appendFormat:@"iOS %@  %@\n", UIDevice.currentDevice.systemVersion, UIDevice.currentDevice.model];
    [out appendFormat:@"cs flags 0x%08x  CS_DEBUGGED=%d  get-task-allow=%d\n\n", flags, !!(flags & CS_DEBUGGED), !!(flags & CS_GET_TASK_ALLOW)];
    // results depend on whether JIT was enabled for this launch, so key them by that
    NSString *mode = (flags & CS_DEBUGGED) ? @"debugged" : @"plain";

    for (size_t i = 0; i < NSTRATS; i++) {
        NSString *key = [NSString stringWithFormat:@"%@|%s", mode, STRATS[i].name];
        if (!res[key]) {
            [key writeToFile:markPath atomically:YES encoding:NSUTF8StringEncoding error:nil];
            sync();
            res[key] = STRATS[i].fn();
            [[NSFileManager defaultManager] removeItemAtPath:markPath error:nil];
            [res writeToFile:docs(@"jitprobe.plist") atomically:YES];
        }
    }
    for (NSString *m in @[ @"plain", @"debugged" ]) {
        BOOL any = NO;
        for (size_t i = 0; i < NSTRATS; i++) {
            NSString *v = res[[NSString stringWithFormat:@"%@|%s", m, STRATS[i].name]];
            if (!v) continue;
            if (!any) [out appendFormat:@"[%@ launch]\n", [m isEqual:@"plain"] ? @"normal" : @"JIT-enabled"];
            any = YES;
            [out appendFormat:@"  %s: %@\n", STRATS[i].name, v];
        }
        if (any) [out appendString:@"\n"];
    }
    [out appendString:@"Open it once normally and once with TrollStore \"Open with JIT\", then send this text."];
    [out writeToFile:resPath atomically:YES encoding:NSUTF8StringEncoding error:nil];
    return out;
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
    b.frame = CGRectMake(12, self.view.bounds.size.height - 48, 200, 40);
    b.autoresizingMask = UIViewAutoresizingFlexibleTopMargin;
    [b addTarget:self action:@selector(copyText) forControlEvents:UIControlEventTouchUpInside];
    [self.view addSubview:b];
    _tv.text = probe();
}
- (void)copyText { UIPasteboard.generalPasteboard.string = _tv.text; }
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
