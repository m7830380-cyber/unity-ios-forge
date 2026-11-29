// Engine side of the Forge launcher (compiled into UnityFramework.framework). The launcher app (ForgeHost.mm, the
// main executable) loads this framework and starts Unity embedded (-[UnityFramework runEmbeddedWithArgc:...]), so
// UIKit's lifecycle events go to the app's delegate, not to Unity's controller. This subclass picks them up from
// notifications and forwards each transition exactly once (Unity may observe some of them itself).
// UnityDataBundleDir() (patched by LauncherBuild.cs) returns $FORGE_DATA_ROOT, the game folder that contains Data/.

#import <UIKit/UIKit.h>
#import "UnityAppController.h"

@interface ForgeAppController : UnityAppController
@end

@implementation ForgeAppController {
	BOOL _active, _background, _terminated, _observing;
}

- (BOOL)application: (UIApplication *)application didFinishLaunchingWithOptions: (NSDictionary *)launchOptions
{
	_background = YES;   // the first willEnterForeground / didBecomeActive pass through
	BOOL r = [super application: application didFinishLaunchingWithOptions: launchOptions];
	if (!_observing) {
		_observing = YES;
		NSNotificationCenter *nc = NSNotificationCenter.defaultCenter;
		[nc addObserver: self selector: @selector (forgeResign:) name: UIApplicationWillResignActiveNotification object: nil];
		[nc addObserver: self selector: @selector (forgeActive:) name: UIApplicationDidBecomeActiveNotification object: nil];
		[nc addObserver: self selector: @selector (forgeBackground:) name: UIApplicationDidEnterBackgroundNotification object: nil];
		[nc addObserver: self selector: @selector (forgeForeground:) name: UIApplicationWillEnterForegroundNotification object: nil];
		[nc addObserver: self selector: @selector (forgeTerminate:) name: UIApplicationWillTerminateNotification object: nil];
		[nc addObserver: self selector: @selector (forgeMemory:) name: UIApplicationDidReceiveMemoryWarningNotification object: nil];
	}
	return r;
}

- (void)forgeResign: (NSNotification *)n { [self applicationWillResignActive: UIApplication.sharedApplication]; }
- (void)forgeActive: (NSNotification *)n { [self applicationDidBecomeActive: UIApplication.sharedApplication]; }
- (void)forgeBackground: (NSNotification *)n { [self applicationDidEnterBackground: UIApplication.sharedApplication]; }
- (void)forgeForeground: (NSNotification *)n { [self applicationWillEnterForeground: UIApplication.sharedApplication]; }
- (void)forgeTerminate: (NSNotification *)n { [self applicationWillTerminate: UIApplication.sharedApplication]; }
- (void)forgeMemory: (NSNotification *)n
{
	if ([UnityAppController instancesRespondToSelector: @selector (applicationDidReceiveMemoryWarning:)])
		[super applicationDidReceiveMemoryWarning: UIApplication.sharedApplication];
}

- (void)applicationDidBecomeActive: (UIApplication *)a
{
	if (_active)
		return;
	_active = YES;
	[super applicationDidBecomeActive: a];
}
- (void)applicationWillResignActive: (UIApplication *)a
{
	if (!_active)
		return;
	_active = NO;
	[super applicationWillResignActive: a];
}
- (void)applicationDidEnterBackground: (UIApplication *)a
{
	if (_background)
		return;
	_background = YES;
	[super applicationDidEnterBackground: a];
}
- (void)applicationWillEnterForeground: (UIApplication *)a
{
	if (!_background)
		return;
	_background = NO;
	[super applicationWillEnterForeground: a];
}
- (void)applicationWillTerminate: (UIApplication *)a
{
	if (_terminated)
		return;
	_terminated = YES;
	[super applicationWillTerminate: a];
}
@end

IMPL_APP_CONTROLLER_SUBCLASS (ForgeAppController)
