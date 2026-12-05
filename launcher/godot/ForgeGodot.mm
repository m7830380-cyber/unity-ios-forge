// Godot engine wrapper for ReForge (compiled into GodotFramework.framework).
// Linked against Godot's official libgodot.ios.a (and MoltenVK.xcframework when present).
// Loaded dynamically via dlopen() by ForgeHost.mm and started in-process via forge_godot_run().

#import <UIKit/UIKit.h>
#include <dlfcn.h>
#include <libkern/OSCacheControl.h>
#include <stdlib.h>

extern "C" int gargc __attribute__((weak));
extern "C" char **gargv __attribute__((weak));

void godot_ios_plugins_initialize() {}
void godot_ios_plugins_deinitialize() {}
void godot_apple_embedded_plugins_initialize() {}
void godot_apple_embedded_plugins_deinitialize() {}
extern "C" __attribute__((weak)) void __clear_cache(void *start, void *end) {
	sys_icache_invalidate(start, (size_t)((char *)end - (char *)start));
}
extern "C" __attribute__((weak)) bool SDL_IsAppleTV(void) { return false; }
extern "C" __attribute__((weak)) bool SDL_IsIPad(void) {
	return UIDevice.currentDevice.userInterfaceIdiom == UIUserInterfaceIdiomPad;
}

@interface ForgeGodotBridge : NSObject
@property (nonatomic, strong) id<UIApplicationDelegate> delegate;
@property (nonatomic, assign) BOOL active;
@property (nonatomic, assign) BOOL background;
@end

@implementation ForgeGodotBridge

- (void)startObserving {
	NSNotificationCenter *nc = NSNotificationCenter.defaultCenter;
	[nc addObserver:self selector:@selector(onResign:) name:UIApplicationWillResignActiveNotification object:nil];
	[nc addObserver:self selector:@selector(onActive:) name:UIApplicationDidBecomeActiveNotification object:nil];
	[nc addObserver:self selector:@selector(onBackground:) name:UIApplicationDidEnterBackgroundNotification object:nil];
	[nc addObserver:self selector:@selector(onForeground:) name:UIApplicationWillEnterForegroundNotification object:nil];
	[nc addObserver:self selector:@selector(onTerminate:) name:UIApplicationWillTerminateNotification object:nil];
	[nc addObserver:self selector:@selector(onMemory:) name:UIApplicationDidReceiveMemoryWarningNotification object:nil];
}

- (void)onResign:(NSNotification *)n {
	if (!self.active) return;
	self.active = NO;
	if ([self.delegate respondsToSelector:@selector(applicationWillResignActive:)])
		[self.delegate applicationWillResignActive:UIApplication.sharedApplication];
}

- (void)onActive:(NSNotification *)n {
	if (self.active) return;
	self.active = YES;
	if ([self.delegate respondsToSelector:@selector(applicationDidBecomeActive:)])
		[self.delegate applicationDidBecomeActive:UIApplication.sharedApplication];
}

- (void)onBackground:(NSNotification *)n {
	if (self.background) return;
	self.background = YES;
	if ([self.delegate respondsToSelector:@selector(applicationDidEnterBackground:)])
		[self.delegate applicationDidEnterBackground:UIApplication.sharedApplication];
}

- (void)onForeground:(NSNotification *)n {
	if (!self.background) return;
	self.background = NO;
	if ([self.delegate respondsToSelector:@selector(applicationWillEnterForeground:)])
		[self.delegate applicationWillEnterForeground:UIApplication.sharedApplication];
}

- (void)onTerminate:(NSNotification *)n {
	if ([self.delegate respondsToSelector:@selector(applicationWillTerminate:)])
		[self.delegate applicationWillTerminate:UIApplication.sharedApplication];
}

- (void)onMemory:(NSNotification *)n {
	if ([self.delegate respondsToSelector:@selector(applicationDidReceiveMemoryWarning:)])
		[self.delegate applicationDidReceiveMemoryWarning:UIApplication.sharedApplication];
}

@end

static ForgeGodotBridge *g_bridge;

extern "C" __attribute__((visibility("default")))
id<UIApplicationDelegate> forge_godot_run(int argc, char *argv[], NSDictionary *launchOpts) {
	setenv("MVK_CONFIG_FULL_IMAGE_VIEW_SWIZZLE", "1", 1);
	if (&gargc) gargc = argc;
	if (&gargv) gargv = argv;

	Class delCls = NSClassFromString(@"GodotApplicalitionDelegate");
	if (!delCls) delCls = NSClassFromString(@"AppDelegate");
	if (!delCls) return nil;

	id<UIApplicationDelegate> del = [delCls new];
	g_bridge = [ForgeGodotBridge new];
	g_bridge.delegate = del;
	g_bridge.background = NO;
	g_bridge.active = YES;

	UIApplication *app = UIApplication.sharedApplication;
	if ([del respondsToSelector:@selector(application:willFinishLaunchingWithOptions:)])
		[del application:app willFinishLaunchingWithOptions:launchOpts];
	if ([del respondsToSelector:@selector(application:didFinishLaunchingWithOptions:)])
		[del application:app didFinishLaunchingWithOptions:launchOpts];
	if ([del respondsToSelector:@selector(applicationDidBecomeActive:)])
		[del applicationDidBecomeActive:app];

	[g_bridge startObserving];
	return del;
}
