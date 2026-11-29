// Forge launcher app (the main executable; replaces Unity's MainApp/main.mm). It has no Unity and no Mono in it:
// it lists games and engines, downloads engines, unzips game zips, and loads ONE engine per process
// (UnityFramework.framework of a Unity line: the player + il2cpp->Mono shim + Mono + the importer). The engine's
// Mono runs the importer; the engine's Unity runs the game, embedded via -[UnityFramework runEmbeddedWithArgc:...].
//
// Engines: built in (the .app: Frameworks/UnityFramework.framework, MonoRuntime/, Data/) and downloaded ones in
// Documents/Forge/Engines/<line>/ (engine.json, UnityFramework.framework, MonoRuntime/, Data/). A downloaded engine
// of the same line replaces the built-in one until it is deleted.

#import <UIKit/UIKit.h>
#include <dlfcn.h>
#include <mach-o/dyld.h>
#include <mach-o/ldsyms.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#include <vector>

extern "C" {
int forge_unzip (const char *zip_path, const char *dest, char *msg, int msg_cap);
int forge_unzip_ex (const char *zip_path, const char *dest, int data_only, char *msg, int msg_cap);
int forge_zip_peek (const char *zip_path, const char *suffixes, uint8_t *buf, int cap);
void forge_set_progress_cb (void (*fn) (const char *msg, float frac));
void forge_import_log_open (const char *docs);
void forge_import_log (const char *fmt, ...);
}

static int g_argc;
static char **g_argv;

static NSString *Docs (void) { return NSSearchPathForDirectoriesInDomains (NSDocumentDirectory, NSUserDomainMask, YES).firstObject; }
static NSString *ForgeDir (void) { return [Docs () stringByAppendingPathComponent: @"Forge"]; }
static NSString *GamesDir (void) { return [ForgeDir () stringByAppendingPathComponent: @"Games"]; }
static NSString *EnginesDir (void) { return [ForgeDir () stringByAppendingPathComponent: @"Engines"]; }
static NSString *LibDir (void) { return NSSearchPathForDirectoriesInDomains (NSLibraryDirectory, NSUserDomainMask, YES).firstObject; }

static UIColor *BG (void) { return [UIColor colorWithRed: 0.08 green: 0.09 blue: 0.12 alpha: 1]; }
static UIColor *Dim (void) { return [UIColor colorWithWhite: 0.65 alpha: 1]; }
static UIColor *Warn (void) { return [UIColor colorWithRed: 1 green: 0.72 blue: 0.3 alpha: 1]; }

static void
Alert (UIViewController *on, NSString *title, NSString *msg)
{
	UIAlertController *a = [UIAlertController alertControllerWithTitle: title message: msg preferredStyle: UIAlertControllerStyleAlert];
	[a addAction: [UIAlertAction actionWithTitle: @"OK" style: UIAlertActionStyleDefault handler: nil]];
	[on presentViewController: a animated: YES completion: nil];
}

// ------------------------------------------------------------------ Unity versions
// "2020.3.1f1" -> "2020.3" (the engine line)
static NSString *
LineOf (NSString *unity)
{
	NSArray *p = [unity componentsSeparatedByString: @"."];
	return p.count >= 2 ? [NSString stringWithFormat: @"%@.%@", p [0], p [1]] : nil;
}

// The Unity version a game zip was built with, read from <Name>_Data/globalgamemanagers (or data.unity3d) inside
// the zip without unpacking it.
static NSString *
ZipUnityVersion (NSString *zip)
{
	uint8_t buf [512];
	int n = forge_zip_peek (zip.fileSystemRepresentation, "_Data/globalgamemanagers|_Data/data.unity3d|_Data/mainData", buf, sizeof (buf));
	if (n <= 0)
		return nil;
	NSString *s = [[NSString alloc] initWithBytes: buf length: (NSUInteger) n encoding: NSISOLatin1StringEncoding];
	NSRegularExpression *re = [NSRegularExpression regularExpressionWithPattern: @"(?:19|20|[6-9]0)\\d{2}\\.\\d+\\.\\d+[abfpx]\\d+" options: 0 error: nil];
	NSTextCheckingResult *m = [re firstMatchInString: s options: 0 range: NSMakeRange (0, s.length)];
	return m ? [s substringWithRange: m.range] : nil;
}

// ------------------------------------------------------------------ engines
@interface ForgeEngine : NSObject
@property (nonatomic, copy) NSString *line, *unity, *root;
@property (nonatomic, copy) NSArray<NSString *> *accepts;   // game lines this engine runs (built in 2020.3: 2019.4-2020.3)
@property (nonatomic) BOOL builtIn;
@property (nonatomic, copy) NSString *build;
- (NSString *)framework;
- (NSString *)binary;
@end

@implementation ForgeEngine
- (NSString *)framework
{
	return self.builtIn ? [self.root stringByAppendingPathComponent: @"Frameworks/UnityFramework.framework"]
	                    : [self.root stringByAppendingPathComponent: @"UnityFramework.framework"];
}
- (NSString *)binary { return [self.framework stringByAppendingPathComponent: @"UnityFramework"]; }
@end

static ForgeEngine *
BuiltInEngine (void)
{
	NSDictionary *info = NSBundle.mainBundle.infoDictionary;
	ForgeEngine *e = [ForgeEngine new];
	e.builtIn = YES;
	e.root = NSBundle.mainBundle.bundlePath;
	e.unity = info [@"ForgeEngineUnity"] ?: @"2020.3.48f1";
	e.line = info [@"ForgeEngineLine"] ?: LineOf (e.unity);
	NSString *acc = info [@"ForgeEngineAccepts"] ?: e.line;
	e.accepts = [acc componentsSeparatedByString: @" "];
	e.build = info [@"CFBundleVersion"];
	return e;
}

static ForgeEngine *
EngineAt (NSString *dir)
{
	NSData *j = [NSData dataWithContentsOfFile: [dir stringByAppendingPathComponent: @"engine.json"]];
	NSDictionary *d = j ? [NSJSONSerialization JSONObjectWithData: j options: 0 error: nil] : nil;
	if (![d isKindOfClass: NSDictionary.class] || ![d [@"line"] isKindOfClass: NSString.class])
		return nil;
	ForgeEngine *e = [ForgeEngine new];
	e.root = dir;
	e.line = d [@"line"];
	e.unity = d [@"unity"] ?: e.line;
	e.accepts = [d [@"accepts"] isKindOfClass: NSArray.class] ? d [@"accepts"] : @[ e.line ];
	e.build = [d [@"build"] description];
	if (![NSFileManager.defaultManager fileExistsAtPath: e.binary])
		return nil;
	return e;
}

// Installed engines, one per line (a downloaded engine replaces the built-in one of its line)
static NSArray<ForgeEngine *> *
InstalledEngines (void)
{
	NSMutableDictionary<NSString *, ForgeEngine *> *byLine = [NSMutableDictionary new];
	ForgeEngine *b = BuiltInEngine ();
	byLine [b.line] = b;
	for (NSString *d in [NSFileManager.defaultManager contentsOfDirectoryAtPath: EnginesDir () error: nil]) {
		if ([d hasPrefix: @"."])
			continue;
		ForgeEngine *e = EngineAt ([EnginesDir () stringByAppendingPathComponent: d]);
		if (e)
			byLine [e.line] = e;
	}
	return [byLine.allValues sortedArrayUsingComparator: ^NSComparisonResult (ForgeEngine *a, ForgeEngine *c) {
		return [a.line compare: c.line options: NSNumericSearch];
	}];
}

// The engine line a game of this Unity version needs
static NSString *
NeededLine (NSString *unity)
{
	NSString *l = LineOf (unity);
	if (!l)
		return nil;
	for (ForgeEngine *e in InstalledEngines ())
		if ([e.accepts containsObject: l])
			return e.line;
	ForgeEngine *b = BuiltInEngine ();
	if ([b.accepts containsObject: l])
		return b.line;
	return l;
}

static ForgeEngine *
EngineForUnity (NSString *unity)
{
	NSString *l = LineOf (unity);
	if (!l)
		return nil;
	for (ForgeEngine *e in InstalledEngines ())
		if ([e.accepts containsObject: l])
			return e;
	return nil;
}

// ------------------------------------------------------------------ the engine loaded into this process
typedef int (*boot_fn) (void);
typedef int (*convert_fn) (int, const char **);
typedef void (*progress_set_fn) (void (*) (const char *, float));
typedef void (*sink_set_fn) (void (*) (const char *));

@protocol ForgeUFW <NSObject>
- (void)setExecuteHeader: (const struct mach_header_64 *)header;
- (void)runEmbeddedWithArgc: (int)argc argv: (char *[])argv appLaunchOpts: (NSDictionary *)opts;
- (id)appController;
@end
@protocol ForgeUFWClass <NSObject>
+ (id<ForgeUFW>)getInstance;
@end

static ForgeEngine *g_engine;
static void *g_engine_handle;
static NSBundle *g_engine_bundle;
static boot_fn g_boot;
static convert_fn g_convert;
static id<ForgeUFW> g_ufw;
static BOOL g_unity_running;

static void host_log_sink (const char *line) { forge_import_log ("%s", line); }
static void progress_cb (const char *msg, float frac);

// nil on success, else what went wrong (shown to the user)
static NSString *
LoadEngine (ForgeEngine *e)
{
	if (g_engine)
		return [g_engine.root isEqualToString: e.root] ? nil : @"switch";
	setenv ("FORGE_ENGINE_ROOT", e.root.fileSystemRepresentation, 1);
	void *h = dlopen (e.binary.fileSystemRepresentation, RTLD_NOW | RTLD_GLOBAL);
	if (!h) {
		const char *err = dlerror ();
		forge_import_log ("engine %s: dlopen failed: %s", e.line.UTF8String, err ?: "?");
		return [NSString stringWithFormat: @"The Unity %@ engine could not be loaded:\n%s", e.line, err ?: "?"];
	}
	NSBundle *b = [NSBundle bundleWithPath: e.framework];
	NSError *err = nil;
	if (![b loadAndReturnError: &err])
		forge_import_log ("engine %s: NSBundle load: %s", e.line.UTF8String, err.description.UTF8String);
	g_engine = e;
	g_engine_handle = h;
	g_engine_bundle = b;
	g_boot = (boot_fn) dlsym (h, "forge_mono_boot");
	g_convert = (convert_fn) dlsym (h, "forge_convert_run");
	if (progress_set_fn p = (progress_set_fn) dlsym (h, "forge_set_progress_cb"))
		p (progress_cb);
	if (sink_set_fn s = (sink_set_fn) dlsym (h, "forge_set_log_sink"))
		s (host_log_sink);
	forge_import_log ("engine %s (Unity %s, %s) loaded", e.line.UTF8String, e.unity.UTF8String, e.builtIn ? "built in" : "downloaded");
	return nil;
}

// ------------------------------------------------------------------ engine downloads (GitHub release `engines`)
static NSString *const kDefaultSource = @"m7830380-cyber/unity-ios-forge-private";

static NSString *Source (void) { return [NSUserDefaults.standardUserDefaults stringForKey: @"engineSource"] ?: kDefaultSource; }
static NSString *TokenPath (void) { return [LibDir () stringByAppendingPathComponent: @"forge-github-token"]; }
static NSString *
Token (void)
{
	NSString *t = [NSString stringWithContentsOfFile: TokenPath () encoding: NSUTF8StringEncoding error: nil];
	t = [t stringByTrimmingCharactersInSet: NSCharacterSet.whitespaceAndNewlineCharacterSet];
	return t.length ? t : nil;
}
static void
SetToken (NSString *t)
{
	t = [t stringByTrimmingCharactersInSet: NSCharacterSet.whitespaceAndNewlineCharacterSet];
	if (!t.length) {
		[NSFileManager.defaultManager removeItemAtPath: TokenPath () error: nil];
		return;
	}
	[t writeToFile: TokenPath () atomically: YES encoding: NSUTF8StringEncoding error: nil];
	[NSFileManager.defaultManager setAttributes: @{ NSFileProtectionKey: NSFileProtectionCompleteUntilFirstUserAuthentication } ofItemAtPath: TokenPath () error: nil];
}

static NSMutableURLRequest *
GitHubRequest (NSString *url, NSString *accept)
{
	NSMutableURLRequest *r = [NSMutableURLRequest requestWithURL: [NSURL URLWithString: url]];
	[r setValue: accept forHTTPHeaderField: @"Accept"];
	[r setValue: @"forge-launcher" forHTTPHeaderField: @"User-Agent"];
	if (NSString *t = Token ())
		[r setValue: [@"Bearer " stringByAppendingString: t] forHTTPHeaderField: @"Authorization"];
	return r;
}

@interface ForgeDownloads : NSObject <NSURLSessionDownloadDelegate, NSURLSessionTaskDelegate>
@property (nonatomic, strong) NSURLSession *session;
@property (nonatomic, strong) NSMutableDictionary<NSString *, NSNumber *> *progress;   // line -> 0..1 (installing: 1)
@property (nonatomic, strong) NSMutableDictionary<NSNumber *, NSString *> *taskLine;
@property (nonatomic, copy) void (^changed) (void);
@property (nonatomic, copy) void (^finished) (NSString *line, NSString *error);
+ (instancetype)shared;
- (void)download: (NSDictionary *)asset line: (NSString *)line;
- (void)installZip: (NSString *)zip line: (NSString *)line deleteAfter: (BOOL)del;
@end

@implementation ForgeDownloads
+ (instancetype)shared
{
	static ForgeDownloads *d;
	static dispatch_once_t once;
	dispatch_once (&once, ^{
		d = [ForgeDownloads new];
		d.progress = [NSMutableDictionary new];
		d.taskLine = [NSMutableDictionary new];
		d.session = [NSURLSession sessionWithConfiguration: NSURLSessionConfiguration.defaultSessionConfiguration delegate: d delegateQueue: NSOperationQueue.mainQueue];
	});
	return d;
}

- (void)download: (NSDictionary *)asset line: (NSString *)line
{
	if (self.progress [line])
		return;
	// private repo: the API asset URL (needs the token); public: the browser URL works without one
	NSMutableURLRequest *r = Token () ? GitHubRequest (asset [@"url"], @"application/octet-stream")
	                                  : GitHubRequest (asset [@"browser_download_url"], @"application/octet-stream");
	NSURLSessionDownloadTask *t = [self.session downloadTaskWithRequest: r];
	self.taskLine [@(t.taskIdentifier)] = line;
	self.progress [line] = @0;
	forge_import_log ("engine %s: downloading %s", line.UTF8String, [asset [@"name"] UTF8String]);
	[t resume];
	if (self.changed)
		self.changed ();
}

// GitHub answers asset downloads with a redirect to its storage, which rejects the API token
- (void)URLSession: (NSURLSession *)s task: (NSURLSessionTask *)t willPerformHTTPRedirection: (NSHTTPURLResponse *)resp
        newRequest: (NSURLRequest *)req completionHandler: (void (^) (NSURLRequest *))done
{
	NSMutableURLRequest *r = [req mutableCopy];
	if (![r.URL.host isEqualToString: @"api.github.com"])
		[r setValue: nil forHTTPHeaderField: @"Authorization"];
	done (r);
}

- (void)URLSession: (NSURLSession *)s downloadTask: (NSURLSessionDownloadTask *)t didWriteData: (int64_t)w
 totalBytesWritten: (int64_t)total totalBytesExpectedToWrite: (int64_t)expected
{
	NSString *line = self.taskLine [@(t.taskIdentifier)];
	if (!line || expected <= 0)
		return;
	self.progress [line] = @(0.95 * (double) total / (double) expected);
	if (self.changed)
		self.changed ();
}

- (void)URLSession: (NSURLSession *)s downloadTask: (NSURLSessionDownloadTask *)t didFinishDownloadingToURL: (NSURL *)loc
{
	NSString *line = self.taskLine [@(t.taskIdentifier)];
	NSInteger code = [t.response isKindOfClass: NSHTTPURLResponse.class] ? ((NSHTTPURLResponse *) t.response).statusCode : 0;
	if (!line)
		return;
	if (code != 200) {
		[self.taskLine removeObjectForKey: @(t.taskIdentifier)];
		[self done: line error: [NSString stringWithFormat: @"Download failed (HTTP %ld). %@", (long) code,
		                                                    code == 404 || code == 401 ? @"Check the GitHub token in Engines → Settings." : @""]];
		return;
	}
	// the file at loc is deleted when this returns: move it first
	NSString *zip = [NSTemporaryDirectory () stringByAppendingPathComponent: [NSString stringWithFormat: @"engine-%@.zip", line]];
	[NSFileManager.defaultManager removeItemAtPath: zip error: nil];
	[NSFileManager.defaultManager moveItemAtPath: loc.path toPath: zip error: nil];
	[self.taskLine removeObjectForKey: @(t.taskIdentifier)];
	[self.progress removeObjectForKey: line];
	[self installZip: zip line: line deleteAfter: YES];
}

- (void)URLSession: (NSURLSession *)s task: (NSURLSessionTask *)t didCompleteWithError: (NSError *)error
{
	NSString *line = self.taskLine [@(t.taskIdentifier)];
	if (line && error) {
		[self.taskLine removeObjectForKey: @(t.taskIdentifier)];
		[self done: line error: error.localizedDescription];
	}
}

- (void)done: (NSString *)line error: (NSString *)err
{
	[self.progress removeObjectForKey: line];
	forge_import_log ("engine %s: %s", line.UTF8String, err ? err.UTF8String : "installed");
	if (self.finished)
		self.finished (line, err);
	if (self.changed)
		self.changed ();
}

// Engine zip: engine.json + UnityFramework.framework + MonoRuntime/ + Data/ (at the top or in one folder).
// line: expected line, or nil (a zip picked in Files).
- (void)installZip: (NSString *)zip line: (NSString *)line deleteAfter: (BOOL)del
{
	NSString *key = line ?: @"(file)";
	self.progress [key] = @1;
	if (self.changed)
		self.changed ();
	dispatch_async (dispatch_get_global_queue (QOS_CLASS_USER_INITIATED, 0), ^{
		NSFileManager *fm = NSFileManager.defaultManager;
		NSString *tmp = [EnginesDir () stringByAppendingPathComponent: [NSString stringWithFormat: @".install-%ld", (long) time (NULL)]];
		[fm createDirectoryAtPath: tmp withIntermediateDirectories: YES attributes: nil error: nil];
		char msg [256] = "";
		int rc = forge_unzip_ex (zip.fileSystemRepresentation, tmp.fileSystemRepresentation, 0, msg, sizeof (msg));
		if (del)
			[fm removeItemAtPath: zip error: nil];
		NSString *err = nil;
		ForgeEngine *e = nil;
		if (rc != 0)
			err = [NSString stringWithFormat: @"Unzip failed: %s", msg];
		else {
			NSString *root = tmp;
			if (![fm fileExistsAtPath: [root stringByAppendingPathComponent: @"engine.json"]]) {
				NSArray *sub = [fm contentsOfDirectoryAtPath: tmp error: nil];
				if (sub.count == 1)
					root = [tmp stringByAppendingPathComponent: sub [0]];
			}
			e = EngineAt (root);
			if (!e)
				err = @"This zip is not a Forge engine (no engine.json / UnityFramework.framework).";
			else if (line && ![e.line isEqualToString: line])
				err = [NSString stringWithFormat: @"Expected the Unity %@ engine, the zip has %@.", line, e.line];
			else {
				chmod (e.binary.fileSystemRepresentation, 0755);
				NSString *dst = [EnginesDir () stringByAppendingPathComponent: e.line];
				[fm removeItemAtPath: dst error: nil];
				NSError *mv = nil;
				if (![fm moveItemAtPath: root toPath: dst error: &mv])
					err = mv.localizedDescription;
			}
		}
		[fm removeItemAtPath: tmp error: nil];
		dispatch_async (dispatch_get_main_queue (), ^{
			[self.progress removeObjectForKey: key];
			[self done: e.line ?: key error: err];
		});
	});
}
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
	self.view.backgroundColor = BG ();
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
- (BOOL)prefersStatusBarHidden { return YES; }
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

// ------------------------------------------------------------------ launcher screen: Games | Engines
@class ForgeHostDelegate;

@interface ForgeLauncherVC : UIViewController <UITableViewDataSource, UITableViewDelegate, UIDocumentPickerDelegate>
@property (nonatomic, strong) UITableView *table;
@property (nonatomic, strong) UISegmentedControl *tabs;
@property (nonatomic, strong) UIButton *action;
@property (nonatomic, strong) NSArray<NSDictionary *> *games;
@property (nonatomic, strong) NSArray<NSDictionary *> *zips;            // name, path, unity
@property (nonatomic, strong) NSArray<ForgeEngine *> *engines;
@property (nonatomic, strong) NSArray<NSDictionary *> *catalog;         // line, asset
@property (nonatomic, strong) NSArray<NSString *> *missing;             // lines needed by games/zips, not installed
@property (nonatomic, copy) NSString *catalogNote;
@property (nonatomic, copy) NSString *highlightLine;
@property (nonatomic) BOOL busy, pickingEngine;
@property (nonatomic, weak) ForgeHostDelegate *app;
@end

@interface ForgeHostDelegate : UIResponder <UIApplicationDelegate>
@property (nonatomic, strong) UIWindow *window;
@property (nonatomic, strong) NSDictionary *launchOptions;
- (void)play: (NSDictionary *)game from: (ForgeLauncherVC *)vc;
@end

static NSMutableDictionary<NSString *, NSString *> *g_zip_versions;   // "path|mtime" -> unity version

@implementation ForgeLauncherVC
- (void)viewDidLoad
{
	[super viewDidLoad];
	self.view.backgroundColor = BG ();
	UILabel *title = [UILabel new];
	title.text = @"Forge";
	title.textColor = UIColor.whiteColor;
	title.font = [UIFont boldSystemFontOfSize: 30];
	_tabs = [[UISegmentedControl alloc] initWithItems: @[ @"Games", @"Unity engines" ]];
	_tabs.selectedSegmentIndex = 0;
	[_tabs addTarget: self action: @selector (tabChanged) forControlEvents: UIControlEventValueChanged];
	_action = [UIButton buttonWithType: UIButtonTypeSystem];
	_action.titleLabel.font = [UIFont boldSystemFontOfSize: 17];
	[_action addTarget: self action: @selector (tapAction) forControlEvents: UIControlEventTouchUpInside];
	_table = [[UITableView alloc] initWithFrame: CGRectZero style: UITableViewStyleInsetGrouped];
	_table.dataSource = self;
	_table.delegate = self;
	_table.backgroundColor = UIColor.clearColor;
	for (UIView *v in @[ title, _tabs, _action, _table ]) {
		v.translatesAutoresizingMaskIntoConstraints = NO;
		[self.view addSubview: v];
	}
	UILayoutGuide *g = self.view.safeAreaLayoutGuide;
	[NSLayoutConstraint activateConstraints: @[
		[title.topAnchor constraintEqualToAnchor: g.topAnchor constant: 12],
		[title.leadingAnchor constraintEqualToAnchor: g.leadingAnchor constant: 20],
		[_tabs.centerYAnchor constraintEqualToAnchor: title.centerYAnchor],
		[_tabs.centerXAnchor constraintEqualToAnchor: g.centerXAnchor],
		[_tabs.widthAnchor constraintEqualToConstant: 280],
		[_action.centerYAnchor constraintEqualToAnchor: title.centerYAnchor],
		[_action.trailingAnchor constraintEqualToAnchor: g.trailingAnchor constant: -20],
		[_table.topAnchor constraintEqualToAnchor: title.bottomAnchor constant: 8],
		[_table.leadingAnchor constraintEqualToAnchor: g.leadingAnchor],
		[_table.trailingAnchor constraintEqualToAnchor: g.trailingAnchor],
		[_table.bottomAnchor constraintEqualToAnchor: self.view.bottomAnchor],
	]];
	__weak ForgeLauncherVC *me = self;
	ForgeDownloads *dl = ForgeDownloads.shared;
	dl.changed = ^{ [me.table reloadData]; };
	dl.finished = ^(NSString *line, NSString *err) {
		ForgeLauncherVC *vc = me;
		if (!vc)
			return;
		[vc reload];
		if (err)
			Alert (vc, [NSString stringWithFormat: @"Unity %@ engine", line], err);
		else if (g_engine && [g_engine.line isEqualToString: line])
			Alert (vc, [NSString stringWithFormat: @"Unity %@ engine installed", line],
			       @"The old copy of this engine is still running. Close Forge and open it again (with JIT) to use the new one.");
	};
	[self reload];
	[self refreshCatalog];
}
- (void)viewDidAppear: (BOOL)animated
{
	[super viewDidAppear: animated];
	[self reload];
}
- (BOOL)prefersStatusBarHidden { return YES; }
- (UIInterfaceOrientationMask)supportedInterfaceOrientations { return UIInterfaceOrientationMaskLandscape; }

- (void)tabChanged
{
	[self reload];
	if (_tabs.selectedSegmentIndex == 1 && !_catalog)
		[self refreshCatalog];
}
- (void)showEngines: (NSString *)line
{
	_highlightLine = line;
	_tabs.selectedSegmentIndex = 1;
	[self tabChanged];
}

- (void)reload
{
	NSFileManager *fm = NSFileManager.defaultManager;
	_engines = InstalledEngines ();
	NSMutableSet *missing = [NSMutableSet new];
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
		if ([e [@"unity"] isKindOfClass: NSString.class] && NeededLine (e [@"unity"]) && !EngineForUnity (e [@"unity"]))
			[missing addObject: NeededLine (e [@"unity"])];
		[games addObject: e];
	}
	_games = games;
	if (!g_zip_versions)
		g_zip_versions = [NSMutableDictionary new];
	NSMutableArray *zips = [NSMutableArray new];
	for (NSString *f in [[fm contentsOfDirectoryAtPath: Docs () error: nil] sortedArrayUsingSelector: @selector (compare:)]) {
		if (![f.pathExtension.lowercaseString isEqualToString: @"zip"])
			continue;
		NSString *p = [Docs () stringByAppendingPathComponent: f];
		NSDictionary *at = [fm attributesOfItemAtPath: p error: nil];
		NSString *key = [NSString stringWithFormat: @"%@|%@", p, at.fileModificationDate];
		NSString *v = g_zip_versions [key];
		if (!v) {
			v = ZipUnityVersion (p) ?: @"";
			g_zip_versions [key] = v;
		}
		if (v.length && NeededLine (v) && !EngineForUnity (v))
			[missing addObject: NeededLine (v)];
		[zips addObject: @{ @"name": f, @"path": p, @"unity": v }];
	}
	_zips = zips;
	_missing = [missing.allObjects sortedArrayUsingSelector: @selector (compare:)];
	[_action setTitle: _tabs.selectedSegmentIndex == 0 ? @"Import game zip…" : @"Refresh" forState: UIControlStateNormal];
	[_table reloadData];
}

- (void)tapAction
{
	if (_tabs.selectedSegmentIndex == 0)
		[self pickZip: NO];
	else
		[self refreshCatalog];
}

// ---- engine catalog: assets engine-<line>.zip of the release `engines` in the source repo
- (void)refreshCatalog
{
	_catalogNote = @"Checking for engines…";
	[_table reloadData];
	NSString *url = [NSString stringWithFormat: @"https://api.github.com/repos/%@/releases/tags/engines", Source ()];
	NSURLSessionDataTask *t = [NSURLSession.sharedSession dataTaskWithRequest: GitHubRequest (url, @"application/vnd.github+json")
	    completionHandler: ^(NSData *data, NSURLResponse *resp, NSError *error) {
		    NSInteger code = [resp isKindOfClass: NSHTTPURLResponse.class] ? ((NSHTTPURLResponse *) resp).statusCode : 0;
		    NSDictionary *rel = data ? [NSJSONSerialization JSONObjectWithData: data options: 0 error: nil] : nil;
		    NSMutableArray *cat = [NSMutableArray new];
		    NSString *note = nil;
		    if (error)
			    note = [@"Engine list unavailable: " stringByAppendingString: error.localizedDescription];
		    else if (code == 404 && !Token ())
			    note = @"Engine list not found. If the source repo is private, set a GitHub token in Settings below.";
		    else if (code == 404)
			    note = @"No engines published in the source yet (release “engines”).";
		    else if (code == 401 || code == 403)
			    note = [NSString stringWithFormat: @"GitHub refused the request (HTTP %ld): check the token.", (long) code];
		    else if (code != 200 || ![rel isKindOfClass: NSDictionary.class])
			    note = [NSString stringWithFormat: @"Engine list unavailable (HTTP %ld).", (long) code];
		    else {
			    NSRegularExpression *re = [NSRegularExpression regularExpressionWithPattern: @"^engine-(\\d+\\.\\d+)\\.zip$" options: 0 error: nil];
			    for (NSDictionary *a in rel [@"assets"]) {
				    NSString *n = a [@"name"];
				    NSTextCheckingResult *m = [n isKindOfClass: NSString.class] ? [re firstMatchInString: n options: 0 range: NSMakeRange (0, n.length)] : nil;
				    if (m)
					    [cat addObject: @{ @"line": [n substringWithRange: [m rangeAtIndex: 1]], @"asset": a }];
			    }
			    [cat sortUsingComparator: ^NSComparisonResult (NSDictionary *a, NSDictionary *b) { return [a [@"line"] compare: b [@"line"] options: NSNumericSearch]; }];
			    note = cat.count ? nil : @"No engines published in the source yet.";
		    }
		    dispatch_async (dispatch_get_main_queue (), ^{
			    self.catalog = cat;
			    self.catalogNote = note;
			    [self reload];
		    });
	    }];
	[t resume];
}

- (NSDictionary *)catalogEntry: (NSString *)line
{
	for (NSDictionary *c in _catalog)
		if ([c [@"line"] isEqualToString: line])
			return c;
	return nil;
}
- (ForgeEngine *)installed: (NSString *)line
{
	for (ForgeEngine *e in _engines)
		if ([e.line isEqualToString: line])
			return e;
	return nil;
}
// download rows: everything in the catalog + lines your games need that the catalog doesn't have
- (NSArray<NSString *> *)downloadLines
{
	NSMutableOrderedSet *s = [NSMutableOrderedSet new];
	for (NSDictionary *c in _catalog)
		[s addObject: c [@"line"]];
	for (NSString *l in _missing)
		[s addObject: l];
	return [s.array sortedArrayUsingComparator: ^NSComparisonResult (NSString *a, NSString *b) { return [a compare: b options: NSNumericSearch]; }];
}
- (NSArray<NSString *> *)neededBy: (NSString *)line
{
	NSMutableArray *r = [NSMutableArray new];
	for (NSDictionary *g in _games)
		if ([g [@"unity"] isKindOfClass: NSString.class] && [NeededLine (g [@"unity"]) isEqualToString: line])
			[r addObject: g [@"name"]];
	for (NSDictionary *z in _zips)
		if ([z [@"unity"] length] && [NeededLine (z [@"unity"]) isEqualToString: line])
			[r addObject: [z [@"name"] stringByDeletingPathExtension]];
	return r;
}

// ---- table
- (NSInteger)numberOfSectionsInTableView: (UITableView *)t { return _tabs.selectedSegmentIndex == 0 ? 2 : 3; }
- (NSString *)tableView: (UITableView *)t titleForHeaderInSection: (NSInteger)s
{
	if (_tabs.selectedSegmentIndex == 0)
		return s == 0 ? @"Games" : @"Zips in Files → On My iPhone → Forge";
	return @[ @"Installed engines", @"Download", @"Settings" ] [s];
}
- (NSString *)tableView: (UITableView *)t titleForFooterInSection: (NSInteger)s
{
	if (_tabs.selectedSegmentIndex == 0) {
		if (s == 0 && _games.count == 0)
			return @"No games yet. Import the zip of a Windows game folder (the one with <Name>.exe and <Name>_Data).";
		if (s == 1)
			return @"Put a game zip into the Forge folder with the Files app, then tap it here. Logs: forge-import.log, player.log, forge.log.";
		return nil;
	}
	if (s == 0)
		return @"A game runs on the engine of its Unity line (e.g. 2022.3.x games on the 2022.3 engine). One engine runs per session: switching engines means reopening Forge.";
	if (s == 1)
		return _catalogNote;
	return [NSString stringWithFormat: @"Engines come from the release “engines” of %@.", Source ()];
}
- (NSInteger)tableView: (UITableView *)t numberOfRowsInSection: (NSInteger)s
{
	if (_tabs.selectedSegmentIndex == 0)
		return s == 0 ? _games.count : _zips.count;
	if (s == 0)
		return _engines.count;
	if (s == 1)
		return [self downloadLines].count;
	return 4;
}
- (UITableViewCell *)tableView: (UITableView *)t cellForRowAtIndexPath: (NSIndexPath *)ip
{
	UITableViewCell *c = [[UITableViewCell alloc] initWithStyle: UITableViewCellStyleSubtitle reuseIdentifier: nil];
	c.backgroundColor = [UIColor colorWithWhite: 1 alpha: 0.07];
	c.textLabel.textColor = UIColor.whiteColor;
	c.detailTextLabel.textColor = Dim ();
	c.detailTextLabel.numberOfLines = 2;
	if (_tabs.selectedSegmentIndex == 0) {
		if (ip.section == 0) {
			NSDictionary *g = _games [ip.row];
			c.textLabel.text = g [@"name"];
			NSString *state = g [@"status"] ?: @"incomplete";
			NSString *detail = [NSString stringWithFormat: @"Unity %@ · %@", g [@"unity"] ?: @"?", state];
			if ([g [@"problems"] intValue] > 0)
				detail = [detail stringByAppendingFormat: @" · %d conversion warnings", [g [@"problems"] intValue]];
			if ([g [@"unity"] isKindOfClass: NSString.class] && NeededLine (g [@"unity"]) && !EngineForUnity (g [@"unity"])) {
				detail = [detail stringByAppendingFormat: @"\nNeeds the Unity %@ engine: install it in Unity engines", NeededLine (g [@"unity"])];
				c.detailTextLabel.textColor = Warn ();
			}
			c.detailTextLabel.text = detail;
		} else {
			NSDictionary *z = _zips [ip.row];
			c.textLabel.text = z [@"name"];
			NSString *v = z [@"unity"];
			if (!v.length)
				c.detailTextLabel.text = @"Tap to import";
			else if (EngineForUnity (v))
				c.detailTextLabel.text = [NSString stringWithFormat: @"Unity %@ · tap to import", v];
			else {
				c.detailTextLabel.text = [NSString stringWithFormat: @"Unity %@ · needs the Unity %@ engine (not installed)", v, NeededLine (v)];
				c.detailTextLabel.textColor = Warn ();
			}
		}
		return c;
	}
	if (ip.section == 0) {
		ForgeEngine *e = _engines [ip.row];
		c.textLabel.text = [NSString stringWithFormat: @"Unity %@", e.line];
		NSMutableString *d = [NSMutableString stringWithFormat: @"%@ · %@", e.unity, e.builtIn ? @"built in" : @"downloaded"];
		if (g_engine && [g_engine.root isEqualToString: e.root])
			[d appendString: @" · running"];
		if (e.accepts.count > 1 || ![e.accepts.firstObject isEqualToString: e.line])
			[d appendFormat: @"\nRuns games made with Unity %@", [e.accepts componentsJoinedByString: @", "]];
		c.detailTextLabel.text = d;
		c.accessoryType = UITableViewCellAccessoryCheckmark;
		c.tintColor = UIColor.systemGreenColor;
		return c;
	}
	if (ip.section == 1) {
		NSString *line = [self downloadLines] [ip.row];
		NSDictionary *cat = [self catalogEntry: line];
		ForgeEngine *have = [self installed: line];
		NSNumber *p = ForgeDownloads.shared.progress [line];
		NSArray *need = [self neededBy: line];
		c.textLabel.text = [NSString stringWithFormat: @"Unity %@", line];
		NSMutableString *d = [NSMutableString new];
		if (p)
			[d appendString: p.doubleValue >= 1 ? @"Installing…" : [NSString stringWithFormat: @"Downloading… %d%%", (int) (p.doubleValue * 100)]];
		else if (cat) {
			double mb = [cat [@"asset"] [@"size"] doubleValue] / 1048576.0;
			[d appendFormat: @"%.0f MB · %@", mb, have ? (have.builtIn ? @"tap to download (replaces the built-in copy)" : @"installed · tap to download again") : @"tap to download"];
		} else
			[d appendString: @"not available in the engine source yet"];
		if (need.count && !have) {
			[d appendFormat: @"\nNeeded by %@", [need componentsJoinedByString: @", "]];
			c.detailTextLabel.textColor = Warn ();
		}
		c.detailTextLabel.text = d;
		if ([line isEqualToString: _highlightLine])
			c.backgroundColor = [UIColor colorWithRed: 1 green: 0.72 blue: 0.3 alpha: 0.18];
		if (!cat && !p)
			c.textLabel.textColor = Dim ();
		return c;
	}
	switch (ip.row) {
	case 0:
		c.textLabel.text = @"Engine source";
		c.detailTextLabel.text = Source ();
		break;
	case 1:
		c.textLabel.text = @"GitHub token";
		c.detailTextLabel.text = Token () ? @"set (tap to change or clear)" : @"not set: needed when the source repo is private";
		break;
	case 2:
		c.textLabel.text = @"Add engine zip from Files…";
		c.detailTextLabel.text = @"an engine-<line>.zip you downloaded yourself";
		break;
	default:
		c.textLabel.text = @"Close Forge";
		c.detailTextLabel.text = @"to switch engines: then open Forge again from TrollStore with JIT";
		break;
	}
	return c;
}

- (void)tableView: (UITableView *)t didSelectRowAtIndexPath: (NSIndexPath *)ip
{
	[t deselectRowAtIndexPath: ip animated: YES];
	UIView *src = [t cellForRowAtIndexPath: ip];
	if (_tabs.selectedSegmentIndex == 0) {
		if (_busy)
			return;
		if (ip.section == 1) {
			[self importZip: _zips [ip.row] [@"path"] deleteAfter: NO];
			return;
		}
		NSDictionary *g = _games [ip.row];
		UIAlertController *a = [UIAlertController alertControllerWithTitle: g [@"name"] message: g [@"note"] preferredStyle: UIAlertControllerStyleActionSheet];
		if ([g [@"status"] isEqualToString: @"ready"])
			[a addAction: [UIAlertAction actionWithTitle: @"Play" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) { [self.app play: g from: self]; }]];
		[a addAction: [UIAlertAction actionWithTitle: @"Re-convert" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) { [self reconvert: g]; }]];
		[a addAction: [UIAlertAction actionWithTitle: @"Delete" style: UIAlertActionStyleDestructive handler: ^(UIAlertAction *x) {
			[NSFileManager.defaultManager removeItemAtPath: g [@"dir"] error: nil];
			[self reload];
		}]];
		[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
		a.popoverPresentationController.sourceView = src;
		[self presentViewController: a animated: YES completion: nil];
		return;
	}
	if (ip.section == 0) {
		ForgeEngine *e = _engines [ip.row];
		if (e.builtIn)
			return;
		UIAlertController *a = [UIAlertController alertControllerWithTitle: [NSString stringWithFormat: @"Unity %@ engine", e.line] message: e.unity preferredStyle: UIAlertControllerStyleActionSheet];
		[a addAction: [UIAlertAction actionWithTitle: @"Delete engine" style: UIAlertActionStyleDestructive handler: ^(UIAlertAction *x) {
			if (g_engine && [g_engine.root isEqualToString: e.root]) {
				Alert (self, @"Engine in use", @"This engine is running. Close Forge and open it again, then delete it.");
				return;
			}
			[NSFileManager.defaultManager removeItemAtPath: e.root error: nil];
			[self reload];
		}]];
		[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
		a.popoverPresentationController.sourceView = src;
		[self presentViewController: a animated: YES completion: nil];
		return;
	}
	if (ip.section == 1) {
		NSString *line = [self downloadLines] [ip.row];
		NSDictionary *cat = [self catalogEntry: line];
		if (ForgeDownloads.shared.progress [line])
			return;
		if (!cat) {
			Alert (self, [NSString stringWithFormat: @"Unity %@ engine", line],
			       [NSString stringWithFormat: @"No Unity %@ engine is published in %@ yet. Tap Refresh after it has been built, or add an engine zip from Files.", line, Source ()]);
			return;
		}
		[ForgeDownloads.shared download: cat [@"asset"] line: line];
		return;
	}
	switch (ip.row) {
	case 0: {
		UIAlertController *a = [UIAlertController alertControllerWithTitle: @"Engine source" message: @"GitHub repo (owner/name) whose release “engines” has the engine-<line>.zip files" preferredStyle: UIAlertControllerStyleAlert];
		[a addTextFieldWithConfigurationHandler: ^(UITextField *f) { f.text = Source (); f.autocapitalizationType = UITextAutocapitalizationTypeNone; f.autocorrectionType = UITextAutocorrectionTypeNo; }];
		[a addAction: [UIAlertAction actionWithTitle: @"Default" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) {
			[NSUserDefaults.standardUserDefaults removeObjectForKey: @"engineSource"];
			[self refreshCatalog];
		}]];
		[a addAction: [UIAlertAction actionWithTitle: @"Save" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) {
			NSString *v = [a.textFields.firstObject.text stringByTrimmingCharactersInSet: NSCharacterSet.whitespaceAndNewlineCharacterSet];
			if (v.length)
				[NSUserDefaults.standardUserDefaults setObject: v forKey: @"engineSource"];
			[self refreshCatalog];
		}]];
		[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
		[self presentViewController: a animated: YES completion: nil];
		break;
	}
	case 1: {
		UIAlertController *a = [UIAlertController alertControllerWithTitle: @"GitHub token"
		    message: @"A token that can read the source repo's releases (fine-grained, Contents: read-only). Stored only on this phone. Empty = clear."
		    preferredStyle: UIAlertControllerStyleAlert];
		[a addTextFieldWithConfigurationHandler: ^(UITextField *f) { f.placeholder = @"github_pat_…"; f.secureTextEntry = YES; }];
		[a addAction: [UIAlertAction actionWithTitle: @"Save" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) {
			SetToken (a.textFields.firstObject.text ?: @"");
			[self refreshCatalog];
		}]];
		[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
		[self presentViewController: a animated: YES completion: nil];
		break;
	}
	case 2:
		[self pickZip: YES];
		break;
	default:
		exit (0);
	}
}

// ---- zips
- (void)pickZip: (BOOL)engine
{
	if (_busy)
		return;
	_pickingEngine = engine;
	UIDocumentPickerViewController *p = [[UIDocumentPickerViewController alloc] initWithDocumentTypes: @[ @"public.zip-archive" ] inMode: UIDocumentPickerModeImport];
	p.delegate = self;
	[self presentViewController: p animated: YES completion: nil];
}
- (void)documentPicker: (UIDocumentPickerViewController *)c didPickDocumentsAtURLs: (NSArray<NSURL *> *)urls
{
	if (!urls.count)
		return;
	if (_pickingEngine)
		[ForgeDownloads.shared installZip: urls.firstObject.path line: nil deleteAfter: YES];
	else
		[self importZip: urls.firstObject.path deleteAfter: YES];
}

// The engine for a game of this Unity version, loaded into this process; nil (after telling the user) if that's
// not possible right now. what: "import" / "play" (for the messages).
- (ForgeEngine *)engineFor: (NSString *)unity name: (NSString *)name what: (NSString *)what
{
	if (![unity isKindOfClass: NSString.class] || !LineOf (unity))
		unity = nil;   // unknown: the built-in engine
	ForgeEngine *e = unity ? EngineForUnity (unity) : BuiltInEngine ();
	if (!e) {
		NSString *line = NeededLine (unity);
		BOOL avail = [self catalogEntry: line] != nil;
		UIAlertController *a = [UIAlertController alertControllerWithTitle: [NSString stringWithFormat: @"Unity %@ engine needed", line]
		    message: [NSString stringWithFormat: @"%@ was made with Unity %@, and the Unity %@ engine isn't installed yet.\n\n%@",
		                                         name, unity, line,
		                                         avail ? @"Download it in Unity engines, then tap the game again."
		                                               : @"It isn't in the engine source yet either. Open Unity engines to check or add one from Files."]
		    preferredStyle: UIAlertControllerStyleAlert];
		if (avail)
			[a addAction: [UIAlertAction actionWithTitle: @"Download engine" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) {
				[ForgeDownloads.shared download: [self catalogEntry: line] [@"asset"] line: line];
				[self showEngines: line];
			}]];
		[a addAction: [UIAlertAction actionWithTitle: @"Open Unity engines" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) { [self showEngines: line]; }]];
		[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
		[self presentViewController: a animated: YES completion: nil];
		return nil;
	}
	if (ForgeDownloads.shared.progress [e.line]) {
		Alert (self, @"Engine is being installed", [NSString stringWithFormat: @"Wait for the Unity %@ engine download to finish.", e.line]);
		return nil;
	}
	NSString *err = LoadEngine (e);
	if ([err isEqualToString: @"switch"]) {
		UIAlertController *a = [UIAlertController alertControllerWithTitle: @"Different engine"
		    message: [NSString stringWithFormat: @"Forge is running the Unity %@ engine in this session; %@ needs Unity %@. Close Forge, open it again from TrollStore with JIT, then %@ it.",
		                                         g_engine.line, name, e.line, what]
		    preferredStyle: UIAlertControllerStyleAlert];
		[a addAction: [UIAlertAction actionWithTitle: @"Close Forge" style: UIAlertActionStyleDestructive handler: ^(UIAlertAction *x) { exit (0); }]];
		[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
		[self presentViewController: a animated: YES completion: nil];
		return nil;
	}
	if (err) {
		Alert (self, @"Engine failed to load", err);
		return nil;
	}
	return e;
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

- (void)runImportSteps: (NSArray<NSString *> *)args unzip: (NSString *)zip deleteAfter: (BOOL)del engine: (ForgeEngine *)engine
{
	_busy = YES;
	ForgeImportVC *vc = [self showImportScreen];
	forge_set_progress_cb (progress_cb);
	[UIApplication sharedApplication].idleTimerDisabled = YES;   // conversions take minutes: keep the screen on
	forge_import_log ("engine: Unity %s (%s)", engine.unity.UTF8String, engine.builtIn ? "built in" : "downloaded");
	// the engine's Mono must first come up on the main thread
	if (!g_boot || !g_convert || !g_boot ()) {
		[vc finish: @"Mono failed to start (see launcher.log)"];
		[UIApplication sharedApplication].idleTimerDisabled = NO;
		_busy = NO;
		return;
	}
	NSString *root = engine.root;
	NSString *docs = Docs ();
	convert_fn convert = g_convert;
	dispatch_async (dispatch_get_global_queue (QOS_CLASS_USER_INITIATED, 0), ^{
		__block NSString *result = nil;
		NSMutableArray *cargs = [args mutableCopy];
		if (zip) {
			NSString *staging = [GamesDir () stringByAppendingPathComponent: [NSString stringWithFormat: @".import-%ld", (long) time (NULL)]];
			NSString *raw = [staging stringByAppendingPathComponent: @"raw"];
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
			} else
				[cargs addObjectsFromArray: @[ @"--raw", raw, @"--staging", staging ]];
		}
		if (!result) {
			[cargs addObjectsFromArray: @[ @"--games", GamesDir (), @"--bundle", root, @"--docs", docs ]];
			std::vector<const char *> av;
			for (NSString *s in cargs)
				av.push_back (s.UTF8String);
			int rc = convert ((int) av.size (), av.data ());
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
	forge_import_log_open (Docs ().fileSystemRepresentation);
	NSString *unity = ZipUnityVersion (zip);
	forge_import_log ("import %s: Unity %s", zip.lastPathComponent.UTF8String, unity ? unity.UTF8String : "? (version not found in the zip)");
	// version not readable from the zip (unusual layout): the built-in engine tries, the importer reports what it finds
	ForgeEngine *e = [self engineFor: unity name: zip.lastPathComponent.stringByDeletingPathExtension what: @"import"];
	if (!e) {
		// a picked file lives in a temporary inbox: keep it in Documents so it can be imported later
		if (del) {
			NSString *keep = [Docs () stringByAppendingPathComponent: zip.lastPathComponent];
			if (![NSFileManager.defaultManager fileExistsAtPath: keep])
				[NSFileManager.defaultManager moveItemAtPath: zip toPath: keep error: nil];
			[self reload];
		}
		return;
	}
	[self runImportSteps: @[ @"import" ] unzip: zip deleteAfter: del engine: e];
}
- (void)reconvert: (NSDictionary *)g
{
	forge_import_log_open (Docs ().fileSystemRepresentation);
	ForgeEngine *e = [self engineFor: g [@"unity"] name: g [@"name"] what: @"re-convert"];
	if (e)
		[self runImportSteps: @[ @"reconvert", g [@"dir"] ] unzip: nil deleteAfter: NO engine: e];
}
@end

// ------------------------------------------------------------------ app delegate
@implementation ForgeHostDelegate {
	ForgeLauncherVC *_vc;
}

- (BOOL)application: (UIApplication *)application didFinishLaunchingWithOptions: (NSDictionary *)launchOptions
{
	_launchOptions = launchOptions;
	NSFileManager *fm = NSFileManager.defaultManager;
	[fm createDirectoryAtPath: GamesDir () withIntermediateDirectories: YES attributes: nil error: nil];
	[fm createDirectoryAtPath: EnginesDir () withIntermediateDirectories: YES attributes: nil error: nil];
	for (NSString *d in [fm contentsOfDirectoryAtPath: EnginesDir () error: nil])   // interrupted installs
		if ([d hasPrefix: @".install-"])
			[fm removeItemAtPath: [EnginesDir () stringByAppendingPathComponent: d] error: nil];
	_window = [[UIWindow alloc] initWithFrame: UIScreen.mainScreen.bounds];
	_vc = [ForgeLauncherVC new];
	_vc.app = self;
	_window.rootViewController = _vc;
	[_window makeKeyAndVisible];
	return YES;
}

- (void)play: (NSDictionary *)g from: (ForgeLauncherVC *)vc
{
	if (g_unity_running)
		return;
	NSString *gameDir = g [@"dir"];
	NSString *data = [gameDir stringByAppendingPathComponent: @"Data"];
	NSFileManager *fm = NSFileManager.defaultManager;
	if (![fm fileExistsAtPath: [data stringByAppendingPathComponent: @"globalgamemanagers"]]) {
		Alert (vc, @"Not converted", @"This game has no converted data. Re-convert it.");
		return;
	}
	ForgeEngine *e = [vc engineFor: g [@"unity"] name: g [@"name"] what: @"play"];
	if (!e)
		return;
	// the engine's runtime pieces (touch layer, shim) always come from the engine that runs the game
	NSString *forge = [e.root stringByAppendingPathComponent: @"MonoRuntime/Forge"];
	for (NSString *f in @[ @"ForgeShim.dll", @"ForgeTouch.dll" ]) {
		NSString *dst = [[data stringByAppendingPathComponent: @"Managed"] stringByAppendingPathComponent: f];
		[fm removeItemAtPath: dst error: nil];
		[fm copyItemAtPath: [forge stringByAppendingPathComponent: f] toPath: dst error: nil];
	}
	setenv ("FORGE_DATA_ROOT", gameDir.fileSystemRepresentation, 1);
	// PC games write next to the .exe (config.json, Logs/): relative paths go to the game's save folder
	NSString *saves = [[ForgeDir () stringByAppendingPathComponent: @"Saves"] stringByAppendingPathComponent: gameDir.lastPathComponent];
	[fm createDirectoryAtPath: saves withIntermediateDirectories: YES attributes: nil error: nil];
	chdir (saves.fileSystemRepresentation);
	[gameDir writeToFile: [ForgeDir () stringByAppendingPathComponent: @"last-game.txt"] atomically: YES encoding: NSUTF8StringEncoding error: nil];
	forge_import_log ("play %s on the Unity %s engine", gameDir.lastPathComponent.UTF8String, e.unity.UTF8String);

	Class<ForgeUFWClass> cls = (Class<ForgeUFWClass>) g_engine_bundle.principalClass ?: (Class<ForgeUFWClass>) NSClassFromString (@"UnityFramework");
	if (!cls) {
		Alert (vc, @"Engine failed to load", @"UnityFramework class not found in the engine.");
		return;
	}
	g_ufw = [cls getInstance];
	if (![g_ufw appController])
		[g_ufw setExecuteHeader: &_mh_execute_header];
	g_unity_running = YES;
	[g_ufw runEmbeddedWithArgc: g_argc argv: g_argv appLaunchOpts: _launchOptions];
	// Unity has its own window now
	_window.hidden = YES;
	_window.rootViewController = nil;
	_vc = nil;
}

- (UIInterfaceOrientationMask)application: (UIApplication *)a supportedInterfaceOrientationsForWindow: (UIWindow *)w
{
	id ac = g_unity_running ? [g_ufw appController] : nil;
	if (ac && [ac respondsToSelector: @selector (application:supportedInterfaceOrientationsForWindow:)])
		return [ac application: a supportedInterfaceOrientationsForWindow: w];
	return UIInterfaceOrientationMaskLandscape;
}
@end

// ------------------------------------------------------------------ main
// stdout/stderr (Unity player log, Mono) -> Documents/player.log, previous run kept as player-prev.log
static void
ForgeRedirectNativeLog (void)
{
	NSString *docs = Docs ();
	if (docs == nil)
		return;
	NSString *cur = [docs stringByAppendingPathComponent: @"player.log"];
	NSString *prev = [docs stringByAppendingPathComponent: @"player-prev.log"];
	NSFileManager *fm = NSFileManager.defaultManager;
	[fm removeItemAtPath: prev error: nil];
	[fm moveItemAtPath: cur toPath: prev error: nil];
	if (freopen (cur.fileSystemRepresentation, "w", stderr) != NULL) {
		setvbuf (stderr, NULL, _IONBF, 0);
		dup2 (fileno (stderr), fileno (stdout));
		setvbuf (stdout, NULL, _IOLBF, 0);
	}
}

int
main (int argc, char *argv [])
{
	@autoreleasepool {
		ForgeRedirectNativeLog ();
		g_argc = argc;
		g_argv = argv;
		return UIApplicationMain (argc, argv, nil, NSStringFromClass (ForgeHostDelegate.class));
	}
}
