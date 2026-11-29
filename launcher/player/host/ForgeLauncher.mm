// Forge launcher UI: shown before Unity starts. Lists imported games, imports a Windows game zip (unzip +
// ForgeConvert.dll on Mono, all on the phone), and starts Unity on the chosen game's converted data folder.
//
// Unity's own startup (UnityAppController) is simply deferred: this subclass doesn't call super's
// didFinishLaunching / didBecomeActive until Play is tapped. UnityDataBundleDir() (patched by LauncherBuild.cs)
// returns $FORGE_DATA_ROOT, the game folder that contains Data/.

#include <unistd.h>
#import <UIKit/UIKit.h>
#import "UnityAppController.h"

#include <sys/stat.h>
#include <time.h>
#include <vector>

extern "C" {
int forge_unzip (const char *zip_path, const char *dest, char *msg, int msg_cap);
void forge_set_progress_cb (void (*fn) (const char *msg, float frac));
void forge_import_log_open (const char *docs);
void forge_import_log (const char *fmt, ...);
int forge_mono_boot (void);
int forge_convert_run (int argc, const char **argv);
}

static NSString *Docs (void) { return NSSearchPathForDirectoriesInDomains (NSDocumentDirectory, NSUserDomainMask, YES).firstObject; }
static NSString *GamesDir (void) { return [Docs () stringByAppendingPathComponent: @"Forge/Games"]; }

@class ForgeLauncherVC;
static __weak ForgeLauncherVC *g_vc;

@interface ForgeAppController : UnityAppController
- (void)forgePlay: (NSString *)gameDir;
@end

// ------------------------------------------------------------------ import progress screen
@interface ForgeImportVC : UIViewController
@property (nonatomic, strong) UILabel *status;
@property (nonatomic, strong) UIProgressView *bar;
@property (nonatomic, strong) UITextView *logView;
@property (nonatomic, strong) UIButton *done;
@property (nonatomic, copy) void (^onDone) (void);
@end

@implementation ForgeImportVC
- (void)viewDidLoad
{
	[super viewDidLoad];
	self.view.backgroundColor = [UIColor colorWithRed: 0.08 green: 0.09 blue: 0.12 alpha: 1];
	_status = [UILabel new];
	_status.textColor = UIColor.whiteColor;
	_status.font = [UIFont boldSystemFontOfSize: 18];
	_status.numberOfLines = 2;
	_bar = [[UIProgressView alloc] initWithProgressViewStyle: UIProgressViewStyleDefault];
	_logView = [UITextView new];
	_logView.editable = NO;
	_logView.backgroundColor = [UIColor colorWithWhite: 0 alpha: 0.35];
	_logView.textColor = [UIColor colorWithWhite: 0.85 alpha: 1];
	_logView.font = [UIFont monospacedSystemFontOfSize: 11 weight: UIFontWeightRegular];
	_done = [UIButton buttonWithType: UIButtonTypeSystem];
	[_done setTitle: @"Done" forState: UIControlStateNormal];
	_done.titleLabel.font = [UIFont boldSystemFontOfSize: 18];
	_done.hidden = YES;
	[_done addTarget: self action: @selector (tapDone) forControlEvents: UIControlEventTouchUpInside];
	for (UIView *v in @[ _status, _bar, _logView, _done ]) {
		v.translatesAutoresizingMaskIntoConstraints = NO;
		[self.view addSubview: v];
	}
	UILayoutGuide *g = self.view.safeAreaLayoutGuide;
	[NSLayoutConstraint activateConstraints: @[
		[_status.topAnchor constraintEqualToAnchor: g.topAnchor constant: 16],
		[_status.leadingAnchor constraintEqualToAnchor: g.leadingAnchor constant: 16],
		[_status.trailingAnchor constraintEqualToAnchor: _done.leadingAnchor constant: -16],
		[_done.centerYAnchor constraintEqualToAnchor: _status.centerYAnchor],
		[_done.trailingAnchor constraintEqualToAnchor: g.trailingAnchor constant: -16],
		[_bar.topAnchor constraintEqualToAnchor: _status.bottomAnchor constant: 12],
		[_bar.leadingAnchor constraintEqualToAnchor: g.leadingAnchor constant: 16],
		[_bar.trailingAnchor constraintEqualToAnchor: g.trailingAnchor constant: -16],
		[_logView.topAnchor constraintEqualToAnchor: _bar.bottomAnchor constant: 12],
		[_logView.leadingAnchor constraintEqualToAnchor: g.leadingAnchor constant: 16],
		[_logView.trailingAnchor constraintEqualToAnchor: g.trailingAnchor constant: -16],
		[_logView.bottomAnchor constraintEqualToAnchor: g.bottomAnchor constant: -16],
	]];
}
- (void)setStatusText: (NSString *)s frac: (float)f
{
	_status.text = s;
	if (f >= 0)
		[_bar setProgress: f animated: NO];
}
- (void)appendLog: (NSString *)line
{
	NSString *t = _logView.text ?: @"";
	if (t.length > 20000)
		t = [t substringFromIndex: t.length - 15000];
	_logView.text = [t stringByAppendingFormat: @"%@\n", line];
	[_logView scrollRangeToVisible: NSMakeRange (_logView.text.length, 0)];
}
- (void)finish: (NSString *)s
{
	_status.text = s;
	_done.hidden = NO;
}
- (void)tapDone
{
	[self dismissViewControllerAnimated: YES completion: ^{ if (self.onDone) self.onDone (); }];
}
@end

static __weak ForgeImportVC *g_import_vc;
static NSString *g_last_line;

static void
progress_cb (const char *msg, float frac)
{
	NSString *m = [NSString stringWithUTF8String: msg ?: ""];
	dispatch_async (dispatch_get_main_queue (), ^{
		ForgeImportVC *vc = g_import_vc;
		if (!vc)
			return;
		if (frac < 0) {
			[vc appendLog: m];   // log line
		} else {
			[vc setStatusText: m frac: frac];
			if (![m isEqualToString: g_last_line]) {
				g_last_line = m;
				[vc appendLog: m];
			}
		}
	});
}

// ------------------------------------------------------------------ game list
@interface ForgeLauncherVC : UIViewController <UITableViewDataSource, UITableViewDelegate, UIDocumentPickerDelegate>
@property (nonatomic, strong) UITableView *table;
@property (nonatomic, strong) NSArray<NSDictionary *> *games;
@property (nonatomic, strong) NSArray<NSString *> *zips;
@property (nonatomic, weak) ForgeAppController *app;
@property (nonatomic) BOOL busy;
@end

@implementation ForgeLauncherVC
- (void)viewDidLoad
{
	[super viewDidLoad];
	self.view.backgroundColor = [UIColor colorWithRed: 0.08 green: 0.09 blue: 0.12 alpha: 1];
	UILabel *title = [UILabel new];
	title.text = @"Forge";
	title.textColor = UIColor.whiteColor;
	title.font = [UIFont boldSystemFontOfSize: 30];
	UILabel *sub = [UILabel new];
	sub.text = @"Windows Unity (Mono) games, converted on this phone";
	sub.textColor = [UIColor colorWithWhite: 0.7 alpha: 1];
	sub.font = [UIFont systemFontOfSize: 13];
	UIButton *imp = [UIButton buttonWithType: UIButtonTypeSystem];
	[imp setTitle: @"Import game zip…" forState: UIControlStateNormal];
	imp.titleLabel.font = [UIFont boldSystemFontOfSize: 17];
	[imp addTarget: self action: @selector (pickZip) forControlEvents: UIControlEventTouchUpInside];
	_table = [[UITableView alloc] initWithFrame: CGRectZero style: UITableViewStyleInsetGrouped];
	_table.dataSource = self;
	_table.delegate = self;
	_table.backgroundColor = UIColor.clearColor;
	for (UIView *v in @[ title, sub, imp, _table ]) {
		v.translatesAutoresizingMaskIntoConstraints = NO;
		[self.view addSubview: v];
	}
	UILayoutGuide *g = self.view.safeAreaLayoutGuide;
	[NSLayoutConstraint activateConstraints: @[
		[title.topAnchor constraintEqualToAnchor: g.topAnchor constant: 12],
		[title.leadingAnchor constraintEqualToAnchor: g.leadingAnchor constant: 20],
		[sub.topAnchor constraintEqualToAnchor: title.bottomAnchor constant: 2],
		[sub.leadingAnchor constraintEqualToAnchor: title.leadingAnchor],
		[imp.centerYAnchor constraintEqualToAnchor: title.centerYAnchor],
		[imp.trailingAnchor constraintEqualToAnchor: g.trailingAnchor constant: -20],
		[_table.topAnchor constraintEqualToAnchor: sub.bottomAnchor constant: 8],
		[_table.leadingAnchor constraintEqualToAnchor: g.leadingAnchor],
		[_table.trailingAnchor constraintEqualToAnchor: g.trailingAnchor],
		[_table.bottomAnchor constraintEqualToAnchor: self.view.bottomAnchor],
	]];
	[self reload];
}
- (void)viewDidAppear: (BOOL)animated
{
	[super viewDidAppear: animated];
	[self reload];
}
- (BOOL)prefersStatusBarHidden { return YES; }
- (UIInterfaceOrientationMask)supportedInterfaceOrientations { return UIInterfaceOrientationMaskLandscape; }

- (void)reload
{
	NSFileManager *fm = NSFileManager.defaultManager;
	NSMutableArray *games = [NSMutableArray new];
	for (NSString *d in [[fm contentsOfDirectoryAtPath: GamesDir () error: nil] sortedArrayUsingSelector: @selector (compare:)]) {
		if ([d hasPrefix: @"."])
			continue;
		NSString *dir = [GamesDir () stringByAppendingPathComponent: d];
		NSData *j = [NSData dataWithContentsOfFile: [dir stringByAppendingPathComponent: @"game.json"]];
		NSDictionary *info = j ? [NSJSONSerialization JSONObjectWithData: j options: 0 error: nil] : nil;
		NSMutableDictionary *e = [NSMutableDictionary dictionaryWithDictionary: [info isKindOfClass: NSDictionary.class] ? info : @{}];
		e [@"dir"] = dir;
		if (!e [@"name"])
			e [@"name"] = d;
		[games addObject: e];
	}
	_games = games;
	NSMutableArray *zips = [NSMutableArray new];
	for (NSString *f in [fm contentsOfDirectoryAtPath: Docs () error: nil])
		if ([f.pathExtension.lowercaseString isEqualToString: @"zip"])
			[zips addObject: f];
	_zips = zips;
	[_table reloadData];
}

- (NSInteger)numberOfSectionsInTableView: (UITableView *)t { return 2; }
- (NSString *)tableView: (UITableView *)t titleForHeaderInSection: (NSInteger)s
{
	return s == 0 ? @"Games" : @"Zips in Files → On My iPhone → Forge";
}
- (NSString *)tableView: (UITableView *)t titleForFooterInSection: (NSInteger)s
{
	if (s == 0 && _games.count == 0)
		return @"No games yet. Import the zip of a Windows game folder (the one with <Name>.exe and <Name>_Data).";
	if (s == 1)
		return @"Put a game zip into the Forge folder with the Files app, then tap it here. Logs: forge-import.log, player.log, forge.log.";
	return nil;
}
- (NSInteger)tableView: (UITableView *)t numberOfRowsInSection: (NSInteger)s { return s == 0 ? _games.count : _zips.count; }
- (UITableViewCell *)tableView: (UITableView *)t cellForRowAtIndexPath: (NSIndexPath *)ip
{
	UITableViewCell *c = [[UITableViewCell alloc] initWithStyle: UITableViewCellStyleSubtitle reuseIdentifier: nil];
	c.backgroundColor = [UIColor colorWithWhite: 1 alpha: 0.07];
	c.textLabel.textColor = UIColor.whiteColor;
	c.detailTextLabel.textColor = [UIColor colorWithWhite: 0.65 alpha: 1];
	if (ip.section == 0) {
		NSDictionary *g = _games [ip.row];
		c.textLabel.text = g [@"name"];
		NSString *state = g [@"status"] ?: @"incomplete";
		NSString *detail = [NSString stringWithFormat: @"Unity %@ · %@", g [@"unity"] ?: @"?", state];
		if ([g [@"problems"] intValue] > 0)
			detail = [detail stringByAppendingFormat: @" · %d conversion warnings", [g [@"problems"] intValue]];
		c.detailTextLabel.text = detail;
	} else {
		c.textLabel.text = _zips [ip.row];
		c.detailTextLabel.text = @"Tap to import";
	}
	return c;
}
- (void)tableView: (UITableView *)t didSelectRowAtIndexPath: (NSIndexPath *)ip
{
	[t deselectRowAtIndexPath: ip animated: YES];
	if (_busy)
		return;
	if (ip.section == 1) {
		[self importZip: [Docs () stringByAppendingPathComponent: _zips [ip.row]] deleteAfter: NO];
		return;
	}
	NSDictionary *g = _games [ip.row];
	UIAlertController *a = [UIAlertController alertControllerWithTitle: g [@"name"] message: g [@"note"] preferredStyle: UIAlertControllerStyleActionSheet];
	if ([g [@"status"] isEqualToString: @"ready"])
		[a addAction: [UIAlertAction actionWithTitle: @"Play" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) { [self.app forgePlay: g [@"dir"]]; }]];
	[a addAction: [UIAlertAction actionWithTitle: @"Re-convert" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) { [self reconvert: g [@"dir"]]; }]];
	[a addAction: [UIAlertAction actionWithTitle: @"Delete" style: UIAlertActionStyleDestructive handler: ^(UIAlertAction *x) {
		[NSFileManager.defaultManager removeItemAtPath: g [@"dir"] error: nil];
		[self reload];
	}]];
	[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
	a.popoverPresentationController.sourceView = [t cellForRowAtIndexPath: ip];
	[self presentViewController: a animated: YES completion: nil];
}

- (void)pickZip
{
	if (_busy)
		return;
	UIDocumentPickerViewController *p = [[UIDocumentPickerViewController alloc] initWithDocumentTypes: @[ @"public.zip-archive" ] inMode: UIDocumentPickerModeImport];
	p.delegate = self;
	[self presentViewController: p animated: YES completion: nil];
}
- (void)documentPicker: (UIDocumentPickerViewController *)c didPickDocumentsAtURLs: (NSArray<NSURL *> *)urls
{
	if (urls.count)
		[self importZip: urls.firstObject.path deleteAfter: YES];
}

- (ForgeImportVC *)showImportScreen
{
	ForgeImportVC *vc = [ForgeImportVC new];
	vc.modalPresentationStyle = UIModalPresentationFullScreen;
	__weak ForgeLauncherVC *me = self;
	vc.onDone = ^{ [me reload]; };
	[self presentViewController: vc animated: YES completion: nil];
	g_import_vc = vc;
	return vc;
}

- (void)runImportSteps: (NSArray<NSString *> *)args unzip: (NSString *)zip deleteAfter: (BOOL)del
{
	_busy = YES;
	ForgeImportVC *vc = [self showImportScreen];
	forge_import_log_open (Docs ().fileSystemRepresentation);
	forge_set_progress_cb (progress_cb);
	[UIApplication sharedApplication].idleTimerDisabled = YES;   // conversions take minutes: keep the screen on
	// Mono must first come up on the main thread
	if (!forge_mono_boot ()) {
		[vc finish: @"Mono failed to start (see launcher.log)"];
		_busy = NO;
		return;
	}
	NSString *bundle = NSBundle.mainBundle.bundlePath;
	NSString *docs = Docs ();
	dispatch_async (dispatch_get_global_queue (QOS_CLASS_USER_INITIATED, 0), ^{
		__block NSString *result = nil;
		NSString *raw = nil;
		NSMutableArray *cargs = [args mutableCopy];
		if (zip) {
			NSString *staging = [GamesDir () stringByAppendingPathComponent: [NSString stringWithFormat: @".import-%ld", (long) time (NULL)]];
			raw = [staging stringByAppendingPathComponent: @"raw"];
			[NSFileManager.defaultManager createDirectoryAtPath: raw withIntermediateDirectories: YES attributes: nil error: nil];
			progress_cb ("Unpacking", 0);
			forge_import_log ("unzip %s", zip.lastPathComponent.UTF8String);
			char msg [256] = "";
			int zr = forge_unzip (zip.fileSystemRepresentation, raw.fileSystemRepresentation, msg, sizeof (msg));
			forge_import_log ("unzip: %s", msg);
			if (del)
				[NSFileManager.defaultManager removeItemAtPath: zip error: nil];
			if (zr != 0) {
				result = [NSString stringWithFormat: @"Unzip failed: %s", msg];
				[NSFileManager.defaultManager removeItemAtPath: staging error: nil];
			} else {
				[cargs addObject: @"--raw"];
				[cargs addObject: raw];
				[cargs addObject: @"--staging"];
				[cargs addObject: staging];
			}
		}
		if (!result) {
			[cargs addObjectsFromArray: @[ @"--games", GamesDir (), @"--bundle", bundle, @"--docs", docs ]];
			std::vector<const char *> av;
			for (NSString *s in cargs)
				av.push_back (s.UTF8String);
			int rc = forge_convert_run ((int) av.size (), av.data ());
			result = rc == 0 ? @"Done: the game is ready" : rc == 2 ? @"Done, with warnings (see forge-import.log)"
				: [NSString stringWithFormat: @"Import failed (%d): see forge-import.log", rc];
		}
		dispatch_async (dispatch_get_main_queue (), ^{
			[UIApplication sharedApplication].idleTimerDisabled = NO;
			self.busy = NO;
			[vc setStatusText: result frac: 1];
			[vc finish: result];
		});
	});
}

- (void)importZip: (NSString *)zip deleteAfter: (BOOL)del
{
	[self runImportSteps: @[ @"import" ] unzip: zip deleteAfter: del];
}
- (void)reconvert: (NSString *)dir
{
	[self runImportSteps: @[ @"reconvert", dir ] unzip: nil deleteAfter: NO];
}
@end

// ------------------------------------------------------------------ app controller
@implementation ForgeAppController {
	UIWindow *_launcherWindow;
	NSDictionary *_launchOptions;
	BOOL _unityStarted;
}

- (BOOL)application: (UIApplication *)application didFinishLaunchingWithOptions: (NSDictionary *)launchOptions
{
	_launchOptions = launchOptions;
	// FORGE_DATA_ROOT given from outside (tests): straight into Unity
	if (getenv ("FORGE_DATA_ROOT")) {
		_unityStarted = YES;
		return [super application: application didFinishLaunchingWithOptions: launchOptions];
	}
	[NSFileManager.defaultManager createDirectoryAtPath: GamesDir () withIntermediateDirectories: YES attributes: nil error: nil];
	_launcherWindow = [[UIWindow alloc] initWithFrame: UIScreen.mainScreen.bounds];
	ForgeLauncherVC *vc = [ForgeLauncherVC new];
	vc.app = self;
	g_vc = vc;
	_launcherWindow.rootViewController = vc;
	[_launcherWindow makeKeyAndVisible];
	return YES;
}

- (void)forgePlay: (NSString *)gameDir
{
	if (_unityStarted)
		return;
	NSString *data = [gameDir stringByAppendingPathComponent: @"Data"];
	NSFileManager *fm = NSFileManager.defaultManager;
	if (![fm fileExistsAtPath: [data stringByAppendingPathComponent: @"globalgamemanagers"]]) {
		UIAlertController *a = [UIAlertController alertControllerWithTitle: @"Not converted" message: @"This game has no converted data. Re-convert it." preferredStyle: UIAlertControllerStyleAlert];
		[a addAction: [UIAlertAction actionWithTitle: @"OK" style: UIAlertActionStyleDefault handler: nil]];
		[_launcherWindow.rootViewController presentViewController: a animated: YES completion: nil];
		return;
	}
	// the launcher's runtime pieces (touch layer, shim) always come from this build
	NSString *forge = [NSBundle.mainBundle.bundlePath stringByAppendingPathComponent: @"MonoRuntime/Forge"];
	for (NSString *f in @[ @"ForgeShim.dll", @"ForgeTouch.dll" ]) {
		NSString *dst = [[data stringByAppendingPathComponent: @"Managed"] stringByAppendingPathComponent: f];
		[fm removeItemAtPath: dst error: nil];
		[fm copyItemAtPath: [forge stringByAppendingPathComponent: f] toPath: dst error: nil];
	}
	setenv ("FORGE_DATA_ROOT", gameDir.fileSystemRepresentation, 1);
	// PC games write next to the .exe (config.json, Logs/): relative paths go to the game's save folder
	NSString *saves = [[Docs () stringByAppendingPathComponent: @"Forge/Saves"] stringByAppendingPathComponent: gameDir.lastPathComponent];
	[fm createDirectoryAtPath: saves withIntermediateDirectories: YES attributes: nil error: nil];
	chdir (saves.fileSystemRepresentation);
	[gameDir writeToFile: [Docs () stringByAppendingPathComponent: @"Forge/last-game.txt"] atomically: YES encoding: NSUTF8StringEncoding error: nil];
	forge_import_log ("play %s", gameDir.lastPathComponent.UTF8String);
	_unityStarted = YES;
	UIApplication *app = UIApplication.sharedApplication;
	[super application: app didFinishLaunchingWithOptions: _launchOptions];
	[super applicationDidBecomeActive: app];
	_launcherWindow.hidden = YES;
	_launcherWindow.rootViewController = nil;
	_launcherWindow = nil;
}

// While the launcher UI is up, Unity hasn't started: keep its lifecycle handlers out of the way.
#define FORWARD(sel_, call_) if (_unityStarted && [UnityAppController instancesRespondToSelector: @selector (sel_)]) call_;
- (void)applicationDidBecomeActive: (UIApplication *)a { FORWARD (applicationDidBecomeActive:, [super applicationDidBecomeActive: a]) }
- (void)applicationWillResignActive: (UIApplication *)a { FORWARD (applicationWillResignActive:, [super applicationWillResignActive: a]) }
- (void)applicationDidEnterBackground: (UIApplication *)a { FORWARD (applicationDidEnterBackground:, [super applicationDidEnterBackground: a]) }
- (void)applicationWillEnterForeground: (UIApplication *)a { FORWARD (applicationWillEnterForeground:, [super applicationWillEnterForeground: a]) }
- (void)applicationWillTerminate: (UIApplication *)a { FORWARD (applicationWillTerminate:, [super applicationWillTerminate: a]) }
- (void)applicationDidReceiveMemoryWarning: (UIApplication *)a { FORWARD (applicationDidReceiveMemoryWarning:, [super applicationDidReceiveMemoryWarning: a]) }
- (UIInterfaceOrientationMask)application: (UIApplication *)a supportedInterfaceOrientationsForWindow: (UIWindow *)w
{
	if (_unityStarted && [UnityAppController instancesRespondToSelector: @selector (application:supportedInterfaceOrientationsForWindow:)])
		return [super application: a supportedInterfaceOrientationsForWindow: w];
	return UIInterfaceOrientationMaskLandscape;
}
@end

IMPL_APP_CONTROLLER_SUBCLASS (ForgeAppController)
