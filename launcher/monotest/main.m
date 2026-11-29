// Mono JIT test: boots Unity's Mono (W^X-patched) on iOS and runs JitTest.Run() from JitTest.dll,
// against the game's own BCL. Needs TrollStore "Open with JIT".
#import <UIKit/UIKit.h>
#include <mono/jit/jit.h>
#include <mono/metadata/assembly.h>
#include <mono/metadata/mono-config.h>
#include <mono/metadata/object.h>
#include <mono/metadata/class.h>

extern int csops(pid_t pid, unsigned int ops, void *useraddr, size_t usersize);
extern void mono_forge_code_arena_info(void **start, size_t *size, size_t *used);
#define CS_DEBUGGED 0x10000000

static NSString *docs(NSString *n) {
    return [NSSearchPathForDirectoriesInDomains(NSDocumentDirectory, NSUserDomainMask, YES)[0] stringByAppendingPathComponent:n];
}

static NSString *runMono(void) {
    NSMutableString *out = [NSMutableString new];
    uint32_t flags = 0; csops(getpid(), 0, &flags, sizeof flags);
    [out appendFormat:@"iOS %@  CS_DEBUGGED=%d\n", UIDevice.currentDevice.systemVersion, !!(flags & CS_DEBUGGED)];
    if (!(flags & CS_DEBUGGED)) {
        [out appendString:@"\nJIT is not enabled for this launch.\nClose the app and open it with TrollStore \"Open with JIT\".\n"];
        return out;
    }
    NSString *b = NSBundle.mainBundle.bundlePath;
    NSString *managed = [b stringByAppendingPathComponent:@"Managed"], *etc = [b stringByAppendingPathComponent:@"etc"];
    CFAbsoluteTime t0 = CFAbsoluteTimeGetCurrent();
    mono_set_dirs(managed.UTF8String, etc.UTF8String);
    mono_set_assemblies_path(managed.UTF8String);
    mono_config_parse(NULL);
    MonoDomain *dom = mono_jit_init_version("jittest", "v4.0.30319");
    if (!dom) { [out appendString:@"mono_jit_init failed\n"]; return out; }
    [out appendFormat:@"mono init %.0f ms\n", (CFAbsoluteTimeGetCurrent() - t0) * 1000];
    MonoAssembly *a = mono_domain_assembly_open(dom, [b stringByAppendingPathComponent:@"JitTest.dll"].UTF8String);
    if (!a) { [out appendString:@"could not load JitTest.dll\n"]; return out; }
    MonoClass *k = mono_class_from_name(mono_assembly_get_image(a), "", "JitTest");
    MonoMethod *m = k ? mono_class_get_method_from_name(k, "Run", 0) : NULL;
    if (!m) { [out appendString:@"JitTest.Run not found\n"]; return out; }
    MonoObject *exc = NULL;
    t0 = CFAbsoluteTimeGetCurrent();
    MonoObject *r = mono_runtime_invoke(m, NULL, NULL, &exc);
    double total = (CFAbsoluteTimeGetCurrent() - t0) * 1000;
    if (exc) {
        MonoObject *e2 = NULL; MonoString *s = mono_object_to_string(exc, &e2);
        char *c = s ? mono_string_to_utf8(s) : NULL;
        [out appendFormat:@"UNCAUGHT: %s\n", c ? c : "?"];
    } else if (r) {
        char *c = mono_string_to_utf8((MonoString *)r);
        [out appendFormat:@"\n%s", c];
    }
    void *as; size_t asz, used; mono_forge_code_arena_info(&as, &asz, &used);
    [out appendFormat:@"\ntotal %.0f ms; code arena %zu MB reserved, %zu KB used\n", total, asz >> 20, used >> 10];
    return out;
}

@interface VC : UIViewController
@end
@implementation VC { UITextView *_tv; }
- (void)viewDidLoad {
    [super viewDidLoad];
    self.view.backgroundColor = UIColor.systemBackgroundColor;
    _tv = [[UITextView alloc] initWithFrame:CGRectInset(self.view.bounds, 8, 50)];
    _tv.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
    _tv.editable = NO;
    _tv.font = [UIFont monospacedSystemFontOfSize:11 weight:UIFontWeightRegular];
    _tv.text = @"running...";
    [self.view addSubview:_tv];
    UIButton *bt = [UIButton buttonWithType:UIButtonTypeSystem];
    [bt setTitle:@"Copy results" forState:UIControlStateNormal];
    bt.frame = CGRectMake(12, self.view.bounds.size.height - 48, 200, 40);
    bt.autoresizingMask = UIViewAutoresizingFlexibleTopMargin;
    [bt addTarget:self action:@selector(copyText) forControlEvents:UIControlEventTouchUpInside];
    [self.view addSubview:bt];
    NSThread *th = [[NSThread alloc] initWithBlock:^{
        NSString *s = runMono();
        [s writeToFile:docs(@"monotest.txt") atomically:YES encoding:NSUTF8StringEncoding error:nil];
        dispatch_async(dispatch_get_main_queue(), ^{ self->_tv.text = s; });
    }];
    th.stackSize = 16 << 20;
    [th start];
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
