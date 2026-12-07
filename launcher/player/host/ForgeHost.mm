// Forge launcher app (the main executable; replaces Unity's MainApp/main.mm). It has no Unity and no Mono in it:
// it lists games and engines, downloads engines, unzips game zips, and loads ONE engine per process
// (UnityFramework.framework of a Unity line: the player + il2cpp->Mono shim + Mono + the importer). The engine's
// Mono runs the importer; the engine's Unity runs the game, embedded via -[UnityFramework runEmbeddedWithArgc:...].
//
// Engines: built in (the .app: Frameworks/UnityFramework.framework, MonoRuntime/, Data/) and downloaded ones in
// Documents/Forge/Engines/<line>/ (engine.json, UnityFramework.framework, MonoRuntime/, Data/). A downloaded engine
// of the same line replaces the built-in one until it is deleted.

#import <UIKit/UIKit.h>
#import <PhotosUI/PhotosUI.h>
#import <GameController/GameController.h>
#import <objc/runtime.h>
#import <os/lock.h>
#include <dlfcn.h>
#include <mach/mach.h>
#include <mach-o/dyld.h>
#include <mach-o/ldsyms.h>
#include <mach-o/loader.h>
#include <mach-o/nlist.h>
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
int forge_zip_peek_godot (const char *path, char *ver, int cap);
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


static void
Alert (UIViewController *on, NSString *title, NSString *msg)
{
	UIAlertController *a = [UIAlertController alertControllerWithTitle: title message: msg preferredStyle: UIAlertControllerStyleAlert];
	[a addAction: [UIAlertAction actionWithTitle: @"OK" style: UIAlertActionStyleDefault handler: nil]];
	[on presentViewController: a animated: YES completion: nil];
}

// ------------------------------------------------------------------ ReForge look: themes (Settings → Appearance)
static UIColor *RGB (uint32_t h, CGFloat a) { return [UIColor colorWithRed: ((h >> 16) & 255) / 255.0 green: ((h >> 8) & 255) / 255.0 blue: (h & 255) / 255.0 alpha: a]; }

typedef struct {
	const char *name;
	uint32_t bg, surface, surface2, ink, dim, accent, onAccent;
	BOOL light;
	CGFloat hue0, hueSpan, sat;   // game card gradients: hue band and saturation
} RFTheme;

static const RFTheme kThemes [] = {
	{ "Violet",   0x060608, 0x0F0F13, 0x18181E, 0xF3F3F6, 0x8A8A97, 0x8B5CF6, 0xFFFFFF, NO,  0.62, 0.26, 0.62 },
	{ "Ocean",    0x05070D, 0x0B111C, 0x131B2A, 0xEEF2FA, 0x8091AA, 0x3B82F6, 0xFFFFFF, NO,  0.53, 0.14, 0.65 },
	{ "Teal",     0x040A0A, 0x0A1414, 0x112020, 0xECF7F6, 0x7F9C99, 0x14B8A6, 0xFFFFFF, NO,  0.44, 0.12, 0.60 },
	{ "Forest",   0x050906, 0x0C130E, 0x142019, 0xEEF6F0, 0x84988A, 0x22C55E, 0xFFFFFF, NO,  0.24, 0.16, 0.55 },
	{ "Ember",    0x0A0605, 0x140D0B, 0x1F1512, 0xF7F1EE, 0x9C8A84, 0xF97316, 0xFFFFFF, NO,  0.97, 0.12, 0.70 },
	{ "Rose",     0x0A0508, 0x150B11, 0x21121A, 0xF8EEF3, 0xA08894, 0xEC4899, 0xFFFFFF, NO,  0.86, 0.12, 0.60 },
	{ "Graphite", 0x0A0A0A, 0x141414, 0x1F1F1F, 0xF5F5F5, 0x8E8E8E, 0xE5E5E5, 0x111111, NO,  0.00, 1.00, 0.00 },
	{ "Paper",    0xF2F2F5, 0xFFFFFF, 0xE8E8EE, 0x15151B, 0x6B6B78, 0x7C3AED, 0xFFFFFF, YES, 0.62, 0.26, 0.45 },
};
static const int kThemeCount = (int) (sizeof (kThemes) / sizeof (kThemes [0]));

static int
ThemeIndex (void)
{
	NSInteger i = [NSUserDefaults.standardUserDefaults integerForKey: @"theme"];
	return i >= 0 && i < kThemeCount ? (int) i : 0;
}
static const RFTheme &T (void) { return kThemes [ThemeIndex ()]; }
static UIColor *BG (void) { return RGB (T ().bg, 1); }
static UIColor *Surface (void) { return RGB (T ().surface, 1); }
static UIColor *Surface2 (void) { return RGB (T ().surface2, 1); }
static UIColor *Stroke (void) { return T ().light ? [UIColor colorWithWhite: 0 alpha: 0.08] : [UIColor colorWithWhite: 1 alpha: 0.07]; }
static UIColor *Ink (void) { return RGB (T ().ink, 1); }
static UIColor *Dim (void) { return RGB (T ().dim, 1); }
static UIColor *Accent (void) { return RGB (T ().accent, 1); }
static UIColor *OnAccent (void) { return RGB (T ().onAccent, 1); }
static UIColor *Warn (void) { return T ().light ? RGB (0xC27803, 1) : RGB (0xF5B44A, 1); }
static UIColor *Good (void) { return T ().light ? RGB (0x059669, 1) : RGB (0x34D399, 1); }
static UIColor *Bad (void) { return T ().light ? RGB (0xDC2626, 1) : RGB (0xF87171, 1); }
static NSString *AccentHex (void) { return [NSString stringWithFormat: @"%06X", T ().accent]; }

// ------------------------------------------------------------------ launcher preferences
// orientation: 0 auto-rotate, 1 landscape, 2 portrait. cardSize: 0 small, 1 medium, 2 large. sort: 0 recent, 1 name
static NSInteger Pref (NSString *k) { return [NSUserDefaults.standardUserDefaults integerForKey: k]; }
static void SetPref (NSString *k, NSInteger v) { [NSUserDefaults.standardUserDefaults setInteger: v forKey: k]; }
static UIInterfaceOrientationMask g_force_mask;   // set briefly while rotating to a game's orientation
static UIInterfaceOrientationMask
LauncherMask (void)
{
	if (g_force_mask)
		return g_force_mask;
	switch (Pref (@"orientation")) {
	case 1: return UIInterfaceOrientationMaskLandscape;
	case 2: return UIInterfaceOrientationMaskPortrait;
	default: return UIInterfaceOrientationMaskAllButUpsideDown;
	}
}

// ------------------------------------------------------------------ per-game launcher data
// Kept out of the game folder (re-convert rewrites game.json): display name and last-played time in the user
// defaults, keyed by the game's folder name; the custom icon in Documents/Forge/Icons/<folder>.png.
static NSString *IconsDir (void) { return [ForgeDir () stringByAppendingPathComponent: @"Icons"]; }
static NSString *IconPath (NSString *gameDir) { return [IconsDir () stringByAppendingPathComponent: [gameDir.lastPathComponent stringByAppendingPathExtension: @"png"]]; }

static NSDictionary *
GameMeta (NSString *gameDir)
{
	NSDictionary *all = [NSUserDefaults.standardUserDefaults dictionaryForKey: @"gameMeta"];
	NSDictionary *m = all [gameDir.lastPathComponent];
	return [m isKindOfClass: NSDictionary.class] ? m : @{};
}
static void
SetGameMeta (NSString *gameDir, NSString *key, id value)
{
	NSMutableDictionary *all = [[NSUserDefaults.standardUserDefaults dictionaryForKey: @"gameMeta"] mutableCopy] ?: [NSMutableDictionary new];
	NSMutableDictionary *m = [GameMeta (gameDir) mutableCopy];
	if (value)
		m [key] = value;
	else
		[m removeObjectForKey: key];
	if (m.count)
		all [gameDir.lastPathComponent] = m;
	else
		[all removeObjectForKey: gameDir.lastPathComponent];
	[NSUserDefaults.standardUserDefaults setObject: all forKey: @"gameMeta"];
}
static void
ForgetGame (NSString *gameDir)
{
	NSMutableDictionary *all = [[NSUserDefaults.standardUserDefaults dictionaryForKey: @"gameMeta"] mutableCopy];
	[all removeObjectForKey: gameDir.lastPathComponent];
	if (all)
		[NSUserDefaults.standardUserDefaults setObject: all forKey: @"gameMeta"];
	[NSFileManager.defaultManager removeItemAtPath: IconPath (gameDir) error: nil];
}

static NSCache<NSString *, UIImage *> *g_icons;
static UIImage *
GameIcon (NSString *gameDir)
{
	NSString *p = IconPath (gameDir);
	NSDictionary *at = [NSFileManager.defaultManager attributesOfItemAtPath: p error: nil];
	if (!at)
		return nil;
	if (!g_icons)
		g_icons = [NSCache new];
	NSString *key = [NSString stringWithFormat: @"%@|%@", p, at.fileModificationDate];
	UIImage *img = [g_icons objectForKey: key];
	if (!img && (img = [UIImage imageWithContentsOfFile: p]))
		[g_icons setObject: img forKey: key];
	return img;
}

// center square of the picture, 512 px, as the game's icon
static BOOL
SaveGameIcon (UIImage *src, NSString *gameDir)
{
	if (!src || src.size.width < 1 || src.size.height < 1)
		return NO;
	const CGFloat n = 512;
	UIGraphicsImageRendererFormat *fmt = [UIGraphicsImageRendererFormat preferredFormat];
	fmt.scale = 1;
	fmt.opaque = YES;
	UIImage *out = [[[UIGraphicsImageRenderer alloc] initWithSize: CGSizeMake (n, n) format: fmt] imageWithActions: ^(UIGraphicsImageRendererContext *ctx) {
		CGFloat k = MAX (n / src.size.width, n / src.size.height);
		CGSize s = CGSizeMake (src.size.width * k, src.size.height * k);
		[src drawInRect: CGRectMake ((n - s.width) / 2, (n - s.height) / 2, s.width, s.height)];
	}];
	[NSFileManager.defaultManager createDirectoryAtPath: IconsDir () withIntermediateDirectories: YES attributes: nil error: nil];
	return [UIImagePNGRepresentation (out) writeToFile: IconPath (gameDir) atomically: YES];
}

// the orientation a game's touch layout asks for (Saves/<game>/forge-layout.json, written by the in-game menu)
static NSString *
GameOrientation (NSString *gameDir)
{
	NSString *p = [[[ForgeDir () stringByAppendingPathComponent: @"Saves"] stringByAppendingPathComponent: gameDir.lastPathComponent]
	    stringByAppendingPathComponent: @"forge-layout.json"];
	NSData *j = [NSData dataWithContentsOfFile: p];
	NSDictionary *d = j ? [NSJSONSerialization JSONObjectWithData: j options: 0 error: nil] : nil;
	NSString *o = [d isKindOfClass: NSDictionary.class] ? d [@"orientation"] : nil;
	return [o isKindOfClass: NSString.class] && o.length ? o : @"landscape";
}

static UIFont *
Font (CGFloat size, UIFontWeight w)
{
	UIFont *f = [UIFont systemFontOfSize: size weight: w];
	UIFontDescriptor *d = [f.fontDescriptor fontDescriptorWithDesign: UIFontDescriptorSystemDesignRounded];
	return d ? [UIFont fontWithDescriptor: d size: size] : f;
}

static UIImage *
Sym (NSString *name, CGFloat pt, UIFontWeight w)
{
	UIImageSymbolConfiguration *c = [UIImageSymbolConfiguration configurationWithPointSize: pt weight: w >= UIFontWeightBold ? UIImageSymbolWeightBold : w >= UIFontWeightSemibold ? UIImageSymbolWeightSemibold : UIImageSymbolWeightMedium];
	return [UIImage systemImageNamed: name withConfiguration: c];
}

// pill button: primary = violet fill, else dark surface
static UIButton *
PillButton (NSString *title, NSString *symbol, BOOL primary)
{
	UIButtonConfiguration *c = primary ? [UIButtonConfiguration filledButtonConfiguration] : [UIButtonConfiguration grayButtonConfiguration];
	c.cornerStyle = UIButtonConfigurationCornerStyleCapsule;
	c.baseBackgroundColor = primary ? Accent () : Surface2 ();
	c.baseForegroundColor = primary ? OnAccent () : Ink ();
	c.image = symbol ? Sym (symbol, 13, UIFontWeightBold) : nil;
	c.imagePadding = 7;
	c.contentInsets = NSDirectionalEdgeInsetsMake (10, 16, 10, 18);
	NSDictionary *attrs = @{ NSFontAttributeName: Font (15, UIFontWeightSemibold) };
	c.attributedTitle = [[NSAttributedString alloc] initWithString: title attributes: attrs];
	UIButton *b = [UIButton buttonWithConfiguration: c primaryAction: nil];
	return b;
}
static void
SetPillTitle (UIButton *b, NSString *title, NSString *symbol)
{
	UIButtonConfiguration *c = b.configuration;
	c.attributedTitle = [[NSAttributedString alloc] initWithString: title attributes: @{ NSFontAttributeName: Font (15, UIFontWeightSemibold) }];
	c.image = symbol ? Sym (symbol, 13, UIFontWeightBold) : nil;
	b.configuration = c;
}

// small rounded status label
@interface RFChip : UILabel
- (void)setText: (NSString *)t color: (UIColor *)c;
@end
@implementation RFChip
- (instancetype)initWithFrame: (CGRect)f
{
	if ((self = [super initWithFrame: f])) {
		self.font = Font (11, UIFontWeightBold);
		self.textAlignment = NSTextAlignmentCenter;
		self.layer.cornerRadius = 8;
		self.layer.masksToBounds = YES;
	}
	return self;
}
- (CGSize)intrinsicContentSize
{
	if (!self.text.length)
		return CGSizeZero;
	CGSize s = [super intrinsicContentSize];
	return CGSizeMake (ceil (s.width) + 16, ceil (s.height) + 7);
}
- (CGSize)sizeThatFits: (CGSize)size { return [self intrinsicContentSize]; }
- (void)setText: (NSString *)t color: (UIColor *)c
{
	self.text = t;
	self.textColor = c;
	self.backgroundColor = [c colorWithAlphaComponent: 0.14];
	[self invalidateIntrinsicContentSize];
	[self sizeToFit];
}
@end

// game / zip card
@interface RFCard : UICollectionViewCell
@property (nonatomic, strong) UIView *art;
@property (nonatomic, strong) CAGradientLayer *grad;
@property (nonatomic, strong) UILabel *mono, *title, *sub;
@property (nonatomic, strong) UIImageView *glyph, *icon;
@property (nonatomic, strong) RFChip *chip;
- (void)setName: (NSString *)name seed: (NSString *)seed zip: (BOOL)zip icon: (UIImage *)icon;
@end
@implementation RFCard
- (instancetype)initWithFrame: (CGRect)f
{
	if ((self = [super initWithFrame: f])) {
		UIView *cv = self.contentView;
		cv.backgroundColor = Surface ();
		cv.layer.cornerRadius = 18;
		cv.layer.cornerCurve = kCACornerCurveContinuous;
		cv.layer.borderWidth = 1;
		cv.layer.borderColor = Stroke ().CGColor;
		cv.layer.masksToBounds = YES;
		_art = [UIView new];
		_grad = [CAGradientLayer layer];
		_grad.startPoint = CGPointMake (0, 0);
		_grad.endPoint = CGPointMake (1, 1);
		[_art.layer addSublayer: _grad];
		_mono = [UILabel new];
		_mono.font = Font (38, UIFontWeightHeavy);
		_mono.textColor = [UIColor colorWithWhite: 1 alpha: 0.92];
		_mono.textAlignment = NSTextAlignmentCenter;
		_glyph = [UIImageView new];
		_glyph.tintColor = [UIColor colorWithWhite: 1 alpha: 0.75];
		_glyph.contentMode = UIViewContentModeCenter;
		_icon = [UIImageView new];
		_icon.contentMode = UIViewContentModeScaleAspectFill;
		_icon.clipsToBounds = YES;
		_title = [UILabel new];
		_title.font = Font (15, UIFontWeightSemibold);
		_title.textColor = Ink ();
		_sub = [UILabel new];
		_sub.font = Font (12, UIFontWeightMedium);
		_sub.textColor = Dim ();
		_chip = [RFChip new];
		for (UIView *v in @[ _art, _title, _sub, _chip ]) {
			v.translatesAutoresizingMaskIntoConstraints = NO;
			[cv addSubview: v];
		}
		for (UIView *v in @[ _icon, _mono, _glyph ]) {
			v.translatesAutoresizingMaskIntoConstraints = NO;
			[_art addSubview: v];
		}
		[NSLayoutConstraint activateConstraints: @[
			[_icon.topAnchor constraintEqualToAnchor: _art.topAnchor],
			[_icon.bottomAnchor constraintEqualToAnchor: _art.bottomAnchor],
			[_icon.leadingAnchor constraintEqualToAnchor: _art.leadingAnchor],
			[_icon.trailingAnchor constraintEqualToAnchor: _art.trailingAnchor],
			[_art.topAnchor constraintEqualToAnchor: cv.topAnchor],
			[_art.leadingAnchor constraintEqualToAnchor: cv.leadingAnchor],
			[_art.trailingAnchor constraintEqualToAnchor: cv.trailingAnchor],
			[_art.heightAnchor constraintEqualToAnchor: cv.heightAnchor multiplier: 0.58],
			[_mono.centerXAnchor constraintEqualToAnchor: _art.centerXAnchor],
			[_mono.centerYAnchor constraintEqualToAnchor: _art.centerYAnchor],
			[_glyph.centerXAnchor constraintEqualToAnchor: _art.centerXAnchor],
			[_glyph.centerYAnchor constraintEqualToAnchor: _art.centerYAnchor],
			[_chip.topAnchor constraintEqualToAnchor: _art.topAnchor constant: 10],
			[_chip.trailingAnchor constraintEqualToAnchor: _art.trailingAnchor constant: -10],
			[_title.topAnchor constraintEqualToAnchor: _art.bottomAnchor constant: 12],
			[_title.leadingAnchor constraintEqualToAnchor: cv.leadingAnchor constant: 14],
			[_title.trailingAnchor constraintEqualToAnchor: cv.trailingAnchor constant: -14],
			[_sub.topAnchor constraintEqualToAnchor: _title.bottomAnchor constant: 3],
			[_sub.leadingAnchor constraintEqualToAnchor: _title.leadingAnchor],
			[_sub.trailingAnchor constraintEqualToAnchor: _title.trailingAnchor],
		]];
		UIView *sel = [UIView new];
		sel.backgroundColor = [Accent () colorWithAlphaComponent: 0.25];
		sel.layer.cornerRadius = 18;
		self.selectedBackgroundView = sel;
	}
	return self;
}
- (void)layoutSubviews
{
	[super layoutSubviews];
	[CATransaction begin];
	[CATransaction setDisableActions: YES];
	_grad.frame = _art.bounds;
	[CATransaction commit];
}
- (void)setHighlighted: (BOOL)h
{
	[super setHighlighted: h];
	[UIView animateWithDuration: 0.15 animations: ^{ self.contentView.transform = h ? CGAffineTransformMakeScale (0.97, 0.97) : CGAffineTransformIdentity; }];
}
- (void)setName: (NSString *)name seed: (NSString *)seed zip: (BOOL)zip icon: (UIImage *)icon
{
	_title.text = name;
	// gradient, hue from the name, kept in the theme's band
	uint32_t h = 2166136261u;
	for (NSUInteger i = 0; i < seed.length; i++)
		h = (h ^ [seed characterAtIndex: i]) * 16777619u;
	const RFTheme &th = T ();
	CGFloat hue = fmod (th.hue0 + (h % 1000) / 1000.0 * th.hueSpan, 1);
	_icon.image = icon;
	_icon.hidden = icon == nil;
	if (zip) {
		_grad.colors = @[ (id) Surface2 ().CGColor, (id) (th.light ? RGB (0xDCDCE4, 1) : RGB (0x0B0B0F, 1)).CGColor ];
		_glyph.image = Sym (@"doc.zipper", 30, UIFontWeightMedium);
		_glyph.tintColor = th.light ? Dim () : [UIColor colorWithWhite: 1 alpha: 0.75];
		_glyph.hidden = NO;
		_mono.hidden = YES;
	} else {
		CGFloat b0 = th.light ? 0.78 : 0.36, b1 = th.light ? 0.52 : 0.10;
		_grad.colors = @[ (id) [UIColor colorWithHue: hue saturation: th.sat brightness: b0 alpha: 1].CGColor,
			              (id) [UIColor colorWithHue: fmod (hue + 0.07, 1) saturation: MIN (1, th.sat * 1.2) brightness: b1 alpha: 1].CGColor ];
		NSMutableString *ini = [NSMutableString new];
		for (NSString *w in [name componentsSeparatedByCharactersInSet: [NSCharacterSet characterSetWithCharactersInString: @" _-."]]) {
			if (w.length && ini.length < 2)
				[ini appendString: [w substringToIndex: 1].uppercaseString];
		}
		_mono.text = ini.length ? ini : @"?";
		_mono.hidden = icon != nil;
		_glyph.hidden = YES;
	}
}
@end

// section title in the library
@interface RFHeader : UICollectionReusableView
@property (nonatomic, strong) UILabel *label, *detail;
@end
@implementation RFHeader
- (instancetype)initWithFrame: (CGRect)f
{
	if ((self = [super initWithFrame: f])) {
		_label = [UILabel new];
		_label.font = Font (13, UIFontWeightBold);
		_label.textColor = Dim ();
		_detail = [UILabel new];
		_detail.font = Font (12, UIFontWeightMedium);
		_detail.textColor = [Dim () colorWithAlphaComponent: 0.7];
		_detail.textAlignment = NSTextAlignmentRight;
		for (UIView *v in @[ _label, _detail ]) {
			v.translatesAutoresizingMaskIntoConstraints = NO;
			[self addSubview: v];
		}
		[NSLayoutConstraint activateConstraints: @[
			[_label.leadingAnchor constraintEqualToAnchor: self.leadingAnchor constant: 7],
			[_label.bottomAnchor constraintEqualToAnchor: self.bottomAnchor constant: -6],
			[_detail.trailingAnchor constraintEqualToAnchor: self.trailingAnchor constant: -7],
			[_detail.lastBaselineAnchor constraintEqualToAnchor: _label.lastBaselineAnchor],
			[_detail.leadingAnchor constraintGreaterThanOrEqualToAnchor: _label.trailingAnchor constant: 12],
		]];
	}
	return self;
}
- (void)setTitle: (NSString *)t
{
	_label.attributedText = [[NSAttributedString alloc] initWithString: t.uppercaseString attributes: @{ NSKernAttributeName: @1.2 }];
}
@end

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
@property (nonatomic, copy) NSString *kind;    // @"unity" or @"godot"
@property (nonatomic, copy) NSString *line, *unity, *root;
@property (nonatomic, copy) NSString *ident;   // "6000.3" (line engine), "6000.3.5f1" (per-version), or "godot-4.3"
@property (nonatomic, copy) NSArray<NSString *> *accepts;   // game lines this engine runs (built in 2020.3: 2019.4-2020.3)
@property (nonatomic) BOOL builtIn;
@property (nonatomic, copy) NSString *build;
- (NSString *)framework;
- (NSString *)binary;
@end

@implementation ForgeEngine
- (NSString *)framework
{
	if ([self.kind isEqualToString: @"godot"])
		return [self.root stringByAppendingPathComponent: @"GodotFramework.framework"];
	return self.builtIn ? [self.root stringByAppendingPathComponent: @"Frameworks/UnityFramework.framework"]
	                    : [self.root stringByAppendingPathComponent: @"UnityFramework.framework"];
}
- (NSString *)binary
{
	return [self.framework stringByAppendingPathComponent: [self.kind isEqualToString: @"godot"] ? @"GodotFramework" : @"UnityFramework"];
}
@end

static ForgeEngine *
BuiltInEngine (void)
{
	NSDictionary *info = NSBundle.mainBundle.infoDictionary;
	ForgeEngine *e = [ForgeEngine new];
	e.kind = @"unity";
	e.builtIn = YES;
	e.root = NSBundle.mainBundle.bundlePath;
	e.unity = info [@"ForgeEngineUnity"] ?: @"2020.3.48f1";
	e.line = info [@"ForgeEngineLine"] ?: LineOf (e.unity);
	e.ident = e.line;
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
	e.kind = [d [@"kind"] isKindOfClass: NSString.class] ? d [@"kind"] : @"unity";
	e.root = dir;
	e.line = d [@"line"];
	e.unity = d [@"unity"] ?: e.line;
	e.ident = [d [@"id"] isKindOfClass: NSString.class] ? d [@"id"] : e.line;
	e.accepts = [d [@"accepts"] isKindOfClass: NSArray.class] ? d [@"accepts"] : @[ e.line ];
	e.build = [d [@"build"] description];
	if (![NSFileManager.defaultManager fileExistsAtPath: e.binary])
		return nil;
	return e;
}

// Installed engines, one per id (a downloaded line engine replaces the built-in one of its line)
static NSArray<ForgeEngine *> *
InstalledEngines (void)
{
	NSMutableDictionary<NSString *, ForgeEngine *> *byLine = [NSMutableDictionary new];
	ForgeEngine *b = BuiltInEngine ();
	byLine [b.ident] = b;
	for (NSString *d in [NSFileManager.defaultManager contentsOfDirectoryAtPath: EnginesDir () error: nil]) {
		if ([d hasPrefix: @"."])
			continue;
		ForgeEngine *e = EngineAt ([EnginesDir () stringByAppendingPathComponent: d]);
		if (e)
			byLine [e.ident] = e;
	}
	return [byLine.allValues sortedArrayUsingComparator: ^NSComparisonResult (ForgeEngine *a, ForgeEngine *c) {
		NSComparisonResult r = [a.line compare: c.line options: NSNumericSearch];
		return r != NSOrderedSame ? r : [a.ident compare: c.ident options: NSNumericSearch];
	}];
}

// ids of the engines published in the engine source (filled by the Engines tab's catalog refresh)
static NSSet<NSString *> *g_catalog_ids;

// The engine line a game of this Unity version needs
static NSString *
NeededLine (NSString *unity)
{
	NSString *l = LineOf (unity);
	if (!l)
		return nil;
	// a per-version engine of exactly this Unity version, when one is published
	if ([g_catalog_ids containsObject: unity])
		return unity;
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
	BOOL wantGodot = [unity hasPrefix: @"godot-"];
	// 1. built for exactly this version  2. the line engine  3. any engine running the line (newest patch first)
	NSArray<ForgeEngine *> *all = InstalledEngines ();
	for (ForgeEngine *e in all)
		if ([e.kind isEqualToString: wantGodot ? @"godot" : @"unity"] && [e.unity isEqualToString: unity] && [e.accepts containsObject: l])
			return e;
	for (ForgeEngine *e in all)
		if ([e.kind isEqualToString: wantGodot ? @"godot" : @"unity"] && [e.ident isEqualToString: l])
			return e;
	for (ForgeEngine *e in all.reverseObjectEnumerator)
		if ([e.kind isEqualToString: wantGodot ? @"godot" : @"unity"] && [e.accepts containsObject: l])
			return e;
	return nil;
}

// ------------------------------------------------------------------ the engine loaded into this process
typedef int (*boot_fn) (void);
typedef int (*convert_fn) (int, const char **);
typedef void (*progress_set_fn) (void (*) (const char *, float));
typedef void (*sink_set_fn) (void (*) (const char *));
typedef id<UIApplicationDelegate> (*godot_run_fn) (int, char *[], NSDictionary *);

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
static godot_run_fn g_godot_run;
static id<UIApplicationDelegate> g_godot_delegate;
static id<ForgeUFW> g_ufw;
static BOOL g_unity_running;

static void host_log_sink (const char *line) { forge_import_log ("%s", line); }
static void progress_cb (const char *msg, float frac);

// Unity 2021.3 iOS builds can collide HLSLcc's Shader::~Shader() with Unity::Shader::~Shader()
// (both mangle to __ZN6ShaderD2Ev as weak symbols, so ld64 picks HLSLcc's destructor).
// When Unity::Shader is destroyed during Resources.UnloadUnusedAssets(), it runs HLSLcc's
// destructor on a Unity::Shader object and aborts in operator delete(). Detect that collision
// and point Unity::Shader's vtable dtor slots at NamedObject::~NamedObject().
static void
PatchBrokenShaderDtor (const void *symInEngine)
{
	if (!symInEngine)
		return;
	Dl_info info = {};
	if (!dladdr (symInEngine, &info) || !info.dli_fbase)
		return;
	const struct mach_header_64 *mh = (const struct mach_header_64 *) info.dli_fbase;
	if (mh->magic != MH_MAGIC_64)
		return;

	uint64_t textVm = 0, linkeditVm = 0, linkeditOff = 0, dataConstVm = 0, dataConstSize = 0;
	bool hasText = false, hasLinkedit = false, hasDataConst = false;
	const struct symtab_command *symtab = NULL;

	const uint8_t *cmdPtr = (const uint8_t *) (mh + 1);
	for (uint32_t i = 0; i < mh->ncmds; i++) {
		const struct load_command *lc = (const struct load_command *) cmdPtr;
		if (lc->cmd == LC_SEGMENT_64) {
			const struct segment_command_64 *seg = (const struct segment_command_64 *) lc;
			if (strcmp (seg->segname, SEG_TEXT) == 0) {
				textVm = seg->vmaddr;
				hasText = true;
			} else if (strcmp (seg->segname, SEG_LINKEDIT) == 0) {
				linkeditVm = seg->vmaddr;
				linkeditOff = seg->fileoff;
				hasLinkedit = true;
			} else if (strcmp (seg->segname, "__DATA_CONST") == 0) {
				dataConstVm = seg->vmaddr;
				dataConstSize = seg->vmsize;
				hasDataConst = true;
			}
		} else if (lc->cmd == LC_SYMTAB) {
			symtab = (const struct symtab_command *) lc;
		}
		cmdPtr += lc->cmdsize;
	}
	if (!hasText || !hasLinkedit || !hasDataConst || !symtab || !symtab->nsyms)
		return;

	uintptr_t slide = (uintptr_t) mh - (uintptr_t) textVm;
	uintptr_t linkeditBase = slide + (uintptr_t) linkeditVm - (uintptr_t) linkeditOff;
	const struct nlist_64 *syms = (const struct nlist_64 *) (linkeditBase + symtab->symoff);
	const char *strs = (const char *) (linkeditBase + symtab->stroff);

	uint64_t shaderD0 = 0, shaderD1 = 0, shaderD2 = 0, namedD0 = 0, namedD1 = 0;
	for (uint32_t i = 0; i < symtab->nsyms; i++) {
		if (!syms[i].n_value)
			continue;
		const char *name = strs + syms[i].n_un.n_strx;
		if (strcmp (name, "__ZN6ShaderD0Ev") == 0)
			shaderD0 = syms[i].n_value;
		else if (strcmp (name, "__ZN6ShaderD1Ev") == 0)
			shaderD1 = syms[i].n_value;
		else if (strcmp (name, "__ZN6ShaderD2Ev") == 0)
			shaderD2 = syms[i].n_value;
		else if (strcmp (name, "__ZN11NamedObjectD0Ev") == 0)
			namedD0 = syms[i].n_value;
		else if (strcmp (name, "__ZN11NamedObjectD1Ev") == 0)
			namedD1 = syms[i].n_value;
	}
	if (!shaderD0 || !shaderD1 || !shaderD2 || !namedD0 || !namedD1)
		return;

	uint32_t ins = *(const uint32_t *) (slide + (uintptr_t) shaderD1);
	if ((ins & 0xfc000000u) != 0x14000000u)
		return;
	int32_t imm26 = (int32_t) (ins << 6) >> 6;
	uint64_t target = (uint64_t) ((int64_t) shaderD1 + (int64_t) imm26 * 4);
	if (target != shaderD2 || llabs ((int64_t) shaderD1 - (int64_t) shaderD2) <= 0x400000)
		return;

	uint64_t want0 = (uint64_t) (slide + (uintptr_t) shaderD1);
	uint64_t want1 = (uint64_t) (slide + (uintptr_t) shaderD0);
	uint64_t *dc = (uint64_t *) (slide + (uintptr_t) dataConstVm);
	size_t nwords = (size_t) (dataConstSize / sizeof (uint64_t));
	for (size_t i = 0; i + 1 < nwords; i++) {
		if (dc[i] == want0 && dc[i + 1] == want1) {
			vm_address_t pageStart = trunc_page ((vm_address_t) &dc[i]);
			vm_size_t pageLen = round_page ((vm_address_t) &dc[i + 2]) - pageStart;
			kern_return_t kr = vm_protect (mach_task_self (), pageStart, pageLen, FALSE, VM_PROT_READ | VM_PROT_WRITE | VM_PROT_COPY);
			if (kr != KERN_SUCCESS)
				kr = vm_protect (mach_task_self (), pageStart, pageLen, FALSE, VM_PROT_READ | VM_PROT_WRITE);
			if (kr != KERN_SUCCESS) {
				forge_import_log ("Shader::~Shader patch: vm_protect failed (%d)", (int) kr);
				return;
			}
			dc[i] = (uint64_t) (slide + (uintptr_t) namedD1);
			dc[i + 1] = (uint64_t) (slide + (uintptr_t) namedD0);
			vm_protect (mach_task_self (), pageStart, pageLen, FALSE, VM_PROT_READ);
			forge_import_log ("patched Shader::~Shader ODR collision (%#llx -> NamedObject)", (unsigned long long) shaderD2);
			return;
		}
	}
}

// nil on success, else what went wrong (shown to the user)
static NSString *
LoadEngine (ForgeEngine *e)
{
	if (g_engine)
		return [g_engine.root isEqualToString: e.root] ? nil : @"switch";
	setenv ("FORGE_ENGINE_ROOT", e.root.fileSystemRepresentation, 1);
	// the importer can be updated on its own (forge-convert.zip): engines prefer it over their built-in copy
	setenv ("FORGE_CONVERT_DIR", [ForgeDir () stringByAppendingPathComponent: @"Convert"].fileSystemRepresentation, 1);
	static dispatch_once_t l2dOnce;
	dispatch_once (&l2dOnce, ^{
		NSString *l2d = [NSBundle.mainBundle.privateFrameworksPath stringByAppendingPathComponent: @"Live2DCubismCore.framework/Live2DCubismCore"];
		if ([NSFileManager.defaultManager fileExistsAtPath: l2d])
			dlopen (l2d.fileSystemRepresentation, RTLD_NOW | RTLD_GLOBAL);
	});
	void *h = dlopen (e.binary.fileSystemRepresentation, RTLD_NOW | RTLD_GLOBAL);
	if (!h) {
		const char *err = dlerror ();
		forge_import_log ("engine %s: dlopen failed: %s", e.line.UTF8String, err ?: "?");
		return [NSString stringWithFormat: @"The %@ %@ engine could not be loaded:\n%s",
		                                    [e.kind isEqualToString: @"godot"] ? @"Godot" : @"Unity", e.line, err ?: "?"];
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
	g_godot_run = (godot_run_fn) dlsym (h, "forge_godot_run");
	if (g_boot)
		PatchBrokenShaderDtor ((const void *) g_boot);
	if (progress_set_fn p = (progress_set_fn) dlsym (h, "forge_set_progress_cb"))
		p (progress_cb);
	if (sink_set_fn s = (sink_set_fn) dlsym (h, "forge_set_log_sink"))
		s (host_log_sink);
	forge_import_log ("engine %s (%s, %s) loaded", e.line.UTF8String, e.unity.UTF8String, e.builtIn ? "built in" : "downloaded");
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

// ------------------------------------------------------------------ OpenRouter AI controls generator
static NSString *OpenRouterKeyPath (void) { return [LibDir () stringByAppendingPathComponent: @"forge-openrouter-key"]; }
static NSString *
OpenRouterKey (void)
{
	NSString *t = [NSString stringWithContentsOfFile: OpenRouterKeyPath () encoding: NSUTF8StringEncoding error: nil];
	t = [t stringByTrimmingCharactersInSet: NSCharacterSet.whitespaceAndNewlineCharacterSet];
	return t.length ? t : nil;
}
static void
SetOpenRouterKey (NSString *t)
{
	t = [t stringByTrimmingCharactersInSet: NSCharacterSet.whitespaceAndNewlineCharacterSet];
	if (!t.length) {
		[NSFileManager.defaultManager removeItemAtPath: OpenRouterKeyPath () error: nil];
		return;
	}
	[t writeToFile: OpenRouterKeyPath () atomically: YES encoding: NSUTF8StringEncoding error: nil];
	[NSFileManager.defaultManager setAttributes: @{ NSFileProtectionKey: NSFileProtectionCompleteUntilFirstUserAuthentication } ofItemAtPath: OpenRouterKeyPath () error: nil];
}
static NSString *OpenRouterModel (void) { return [NSUserDefaults.standardUserDefaults stringForKey: @"openRouterModel"] ?: @"openrouter/free"; }

static NSString *
GameLayoutPath (NSString *gameDir)
{
	NSString *saves = [[ForgeDir () stringByAppendingPathComponent: @"Saves"] stringByAppendingPathComponent: gameDir.lastPathComponent];
	return [saves stringByAppendingPathComponent: @"forge-layout.json"];
}

static NSString *
ShortLabelForKey (NSString *key, NSArray *where)
{
	static NSDictionary *fixed;
	if (!fixed)
		fixed = @{
			@"Space": @"Jump", @"Mouse0": @"Fire", @"Mouse1": @"Aim", @"Mouse2": @"Mid",
			@"Escape": @"Pause", @"Tab": @"Inv", @"Return": @"OK", @"LeftShift": @"Sprint",
			@"LeftControl": @"Crouch", @"C": @"Crouch", @"E": @"Use", @"F": @"Use", @"R": @"Reload", @"Q": @"Prev"
		};
	for (NSString *w in where) {
		NSString *lw = w.lowercaseString;
		if ([lw containsString: @"jump"]) return @"Jump";
		if ([lw containsString: @"interact"]) return @"Use";
		if ([lw containsString: @"reload"]) return @"Reload";
		if ([lw containsString: @"inventory"] || [lw containsString: @"bag"]) return @"Inv";
		if ([lw containsString: @"pause"] || [lw containsString: @"menu"]) return @"Pause";
		if ([lw containsString: @"crouch"] || [lw containsString: @"duck"]) return @"Crouch";
		if ([lw containsString: @"sprint"] || [lw containsString: @"run"]) return @"Sprint";
		if ([lw containsString: @"attack"] || [lw containsString: @"shoot"] || [lw containsString: @"fire"]) return @"Fire";
	}
	if (fixed [key])
		return fixed [key];
	return key.length > 6 ? [key substringToIndex: 6] : key;
}

static NSDictionary *
FallbackLayoutFromInputs (NSDictionary *inputs)
{
	BOOL mouseLook = [inputs [@"usesMouseLook"] boolValue] || [inputs [@"usesCursorLock"] boolValue];
	NSArray *axes = [inputs [@"axes"] isKindOfClass: NSArray.class] ? inputs [@"axes"] : @[];
	NSArray *keys = [inputs [@"keys"] isKindOfClass: NSArray.class] ? inputs [@"keys"] : @[];
	NSArray *buttons = [inputs [@"buttons"] isKindOfClass: NSArray.class] ? inputs [@"buttons"] : @[];

	NSMutableSet *keyNames = [NSMutableSet new];
	for (NSDictionary *k in keys)
		if ([k [@"name"] isKindOfClass: NSString.class])
			[keyNames addObject: k [@"name"]];

	NSMutableArray *controls = [NSMutableArray new];
	BOOL hasMoveAxes = [axes containsObject: @"Horizontal"] || [axes containsObject: @"Vertical"];
	BOOL hasWASD = [keyNames containsObject: @"W"] || [keyNames containsObject: @"A"] || [keyNames containsObject: @"S"] || [keyNames containsObject: @"D"];
	BOOL hasArrows = [keyNames containsObject: @"UpArrow"] || [keyNames containsObject: @"DownArrow"] || [keyNames containsObject: @"LeftArrow"] || [keyNames containsObject: @"RightArrow"];
	BOOL shiftIsEdge = NO;

	if (hasMoveAxes || hasWASD) {
		NSMutableDictionary *st = [@{
			@"type": @"stick", @"x": @0.15, @"y": @0.72, @"size": @0.22,
			@"up": @"W", @"down": @"S", @"left": @"A", @"right": @"D",
			@"floating": @YES, @"mode": mouseLook ? @"play" : @"all"
		} mutableCopy];
		if ([keyNames containsObject: @"LeftShift"]) {
			st [@"edgeKey"] = @"LeftShift";
			shiftIsEdge = YES;
		}
		[controls addObject: st];
	} else if (hasArrows) {
		[controls addObject: @{
			@"type": @"dpad", @"x": @0.15, @"y": @0.72, @"size": @0.22,
			@"up": @"UpArrow", @"down": @"DownArrow", @"left": @"LeftArrow", @"right": @"RightArrow",
			@"mode": @"all"
		}];
	}

	if (mouseLook) {
		[controls addObject: @{ @"type": @"look", @"x": @0.5, @"y": @0.0, @"w": @0.5, @"h": @1.0, @"mode": @"play" }];
	}

	NSSet *skip = [NSSet setWithObjects: @"W", @"A", @"S", @"D", @"UpArrow", @"DownArrow", @"LeftArrow", @"RightArrow",
	               @"F1", @"F2", @"F3", @"F4", @"F5", @"F6", @"F7", @"F8", @"F9", @"F10", @"F11", @"F12", nil];
	const CGFloat rightPos[][2] = { {0.86, 0.78}, {0.73, 0.78}, {0.86, 0.58}, {0.73, 0.58}, {0.86, 0.38}, {0.61, 0.78} };
	const CGFloat topPos[][2] = { {0.14, 0.12}, {0.26, 0.12}, {0.86, 0.12} };
	int ri = 0, ti = 0;
	for (NSDictionary *k in keys) {
		NSString *name = k [@"name"];
		if (![name isKindOfClass: NSString.class] || [skip containsObject: name])
			continue;
		if (shiftIsEdge && [name isEqualToString: @"LeftShift"])
			continue;
		NSArray *where = [k [@"where"] isKindOfClass: NSArray.class] ? k [@"where"] : @[];
		BOOL isMenu = [name isEqualToString: @"Escape"] || [name isEqualToString: @"Tab"] || [name isEqualToString: @"I"] || [name isEqualToString: @"M"];
		if (isMenu && ti < 3) {
			[controls addObject: @{
				@"type": @"button", @"x": @(topPos [ti][0]), @"y": @(topPos [ti][1]), @"size": @0.10,
				@"key": name, @"label": ShortLabelForKey (name, where), @"mode": @"all"
			}];
			ti++;
		} else if (!isMenu && ri < 6) {
			[controls addObject: @{
				@"type": @"button", @"x": @(rightPos [ri][0]), @"y": @(rightPos [ri][1]), @"size": @0.13,
				@"key": name, @"label": ShortLabelForKey (name, where), @"mode": mouseLook ? @"play" : @"all"
			}];
			ri++;
		}
	}
	NSDictionary *btnKeyMap = @{
		@"jump": @"Space", @"fire1": @"Mouse0", @"fire2": @"Mouse1", @"fire3": @"LeftShift",
		@"submit": @"Return", @"cancel": @"Escape", @"use": @"E", @"interact": @"E",
		@"attack": @"F", @"sprint": @"LeftShift", @"run": @"LeftShift",
		@"crouch": @"C", @"duck": @"C", @"restart": @"R"
	};
	NSMutableSet *usedKeys = [NSMutableSet new];
	for (NSDictionary *c in controls)
		if ([c [@"key"] isKindOfClass: NSString.class])
			[usedKeys addObject: c [@"key"]];
	for (NSDictionary *b in buttons) {
		NSString *bname = [b isKindOfClass: NSDictionary.class] ? b [@"name"] : nil;
		if (![bname isKindOfClass: NSString.class] || !bname.length)
			continue;
		NSString *lw = bname.lowercaseString;
		if ([lw isEqualToString: @"cheat"] || [lw isEqualToString: @"debug"])
			continue;
		NSString *mappedKey = btnKeyMap [lw] ?: bname;
		if ([usedKeys containsObject: mappedKey])
			continue;
		[usedKeys addObject: mappedKey];
		BOOL isMenuBtn = [lw isEqualToString: @"cancel"] || [lw isEqualToString: @"restart"];
		if (isMenuBtn && ti < 3) {
			[controls addObject: @{
				@"type": @"button", @"x": @(topPos [ti][0]), @"y": @(topPos [ti][1]), @"size": @0.10,
				@"key": mappedKey, @"label": bname.length > 6 ? [bname substringToIndex: 6] : bname, @"mode": @"all"
			}];
			ti++;
		} else if (!isMenuBtn && ri < 6) {
			[controls addObject: @{
				@"type": @"button", @"x": @(rightPos [ri][0]), @"y": @(rightPos [ri][1]), @"size": @0.13,
				@"key": mappedKey, @"label": bname.length > 6 ? [bname substringToIndex: 6] : bname, @"mode": mouseLook ? @"play" : @"all"
			}];
			ri++;
		}
	}

	return @{
		@"version": @2, @"opacity": @0.5, @"lookSensitivity": @1.0, @"fpsCap": @60,
		@"snap": @YES, @"pointer": mouseLook ? @"trackpad" : @"direct",
		@"orientation": @"landscape", @"controls": controls
	};
}

static NSDictionary *
SanitizeLayoutDict (NSDictionary *raw, NSDictionary *fallback)
{
	if (![raw isKindOfClass: NSDictionary.class] || ![raw [@"controls"] isKindOfClass: NSArray.class] || ![raw [@"controls"] count])
		return nil;
	NSMutableDictionary *out = [fallback mutableCopy];
	if ([raw [@"pointer"] isKindOfClass: NSString.class] && ([raw [@"pointer"] isEqualToString: @"direct"] || [raw [@"pointer"] isEqualToString: @"trackpad"]))
		out [@"pointer"] = raw [@"pointer"];
	if ([raw [@"orientation"] isKindOfClass: NSString.class] && ([raw [@"orientation"] isEqualToString: @"landscape"] || [raw [@"orientation"] isEqualToString: @"portrait"] || [raw [@"orientation"] isEqualToString: @"auto"]))
		out [@"orientation"] = raw [@"orientation"];

	NSSet *validTypes = [NSSet setWithObjects: @"button", @"stick", @"dpad", @"look", @"wheel", nil];
	NSMutableArray *clean = [NSMutableArray new];
	for (id item in raw [@"controls"]) {
		if (![item isKindOfClass: NSDictionary.class])
			continue;
		NSDictionary *c = item;
		NSString *type = [c [@"type"] isKindOfClass: NSString.class] ? c [@"type"] : @"button";
		if (![validTypes containsObject: type])
			continue;
		NSMutableDictionary *d = [c mutableCopy];
		d [@"type"] = type;
		double x = [c [@"x"] respondsToSelector: @selector(doubleValue)] ? [c [@"x"] doubleValue] : 0.5;
		double y = [c [@"y"] respondsToSelector: @selector(doubleValue)] ? [c [@"y"] doubleValue] : 0.5;
		double sz = [c [@"size"] respondsToSelector: @selector(doubleValue)] ? [c [@"size"] doubleValue] : 0.13;
		d [@"x"] = @(MIN (0.95, MAX (0.05, x)));
		d [@"y"] = @(MIN (0.95, MAX (0.05, y)));
		d [@"size"] = @(MIN (0.35, MAX (0.08, sz)));
		if ([type isEqualToString: @"look"]) {
			d [@"x"] = @(MIN (0.9, MAX (0.0, x)));
			d [@"y"] = @(MIN (0.9, MAX (0.0, y)));
			double w = [c [@"w"] respondsToSelector: @selector(doubleValue)] ? [c [@"w"] doubleValue] : 0.5;
			double h = [c [@"h"] respondsToSelector: @selector(doubleValue)] ? [c [@"h"] doubleValue] : 1.0;
			d [@"w"] = @(MIN (1.0, MAX (0.15, w)));
			d [@"h"] = @(MIN (1.0, MAX (0.15, h)));
		}
		if ([d [@"label"] isKindOfClass: NSString.class] && [d [@"label"] length] > 8)
			d [@"label"] = [d [@"label"] substringToIndex: 8];
		[clean addObject: d];
	}
	if (!clean.count)
		return nil;
	out [@"controls"] = clean;
	return out;
}

static void
GenerateLayoutWithAI (NSString *gameName, NSDictionary *inputs, void (^done) (NSDictionary *layout, NSString *note))
{
	NSDictionary *fallback = FallbackLayoutFromInputs (inputs);
	NSString *apiKey = OpenRouterKey ();
	if (!apiKey) {
		done (fallback, @"Generated locally (no OpenRouter API key set in Settings).");
		return;
	}
	NSData *inData = [NSJSONSerialization dataWithJSONObject: inputs options: 0 error: nil];
	NSString *inStr = inData ? [[NSString alloc] initWithData: inData encoding: NSUTF8StringEncoding] : @"{}";
	NSString *prompt = [NSString stringWithFormat:
		@"Generate an ergonomic mobile touch layout JSON for the PC Unity game \"%@\".\n"
		@"Detected inputs from the game's C# assemblies:\n%@\n\n"
		@"Output ONLY valid JSON (no markdown, no explanation) matching this exact schema:\n"
		@"{\"version\":2,\"pointer\":\"direct|trackpad\",\"orientation\":\"landscape|portrait\",\"controls\":[...]}\n"
		@"Each control has: type (\"button\"|\"stick\"|\"dpad\"|\"look\"|\"wheel\"), x (0..1 from left), y (0..1 from top), size (0.09..0.26, fraction of short screen side), mode (\"all\"|\"play\"|\"menu\").\n"
		@"- button: key (Unity KeyCode e.g. \"Space\",\"E\",\"Escape\",\"Tab\",\"LeftControl\",\"Mouse0\",\"Mouse1\"), label (<=6 chars), optional toggle (bool).\n"
		@"- stick/dpad: up, down, left, right (KeyCodes), optional edgeKey (e.g. \"LeftShift\" for sprint), floating (bool).\n"
		@"- look: x, y, w, h (screen fractions, e.g. x:0.5,y:0,w:0.5,h:1).\n"
		@"Rules: bottom-left stick/dpad if movement keys/axes exist; right-half look zone if usesMouseLook; bottom-right thumb arc for primary actions (mode \"play\"); top corners for Pause/Inv (mode \"all\"); skip F1-F12/debug keys.",
		gameName ?: @"Game", inStr];

	NSDictionary *body = @{
		@"model": OpenRouterModel (),
		@"temperature": @0.2,
		@"messages": @[
			@{ @"role": @"system", @"content": @"You output only raw valid JSON for mobile touch control layouts." },
			@{ @"role": @"user", @"content": prompt }
		]
	};
	NSMutableURLRequest *req = [NSMutableURLRequest requestWithURL: [NSURL URLWithString: @"https://openrouter.ai/api/v1/chat/completions"]];
	req.HTTPMethod = @"POST";
	req.timeoutInterval = 30;
	[req setValue: @"application/json" forHTTPHeaderField: @"Content-Type"];
	[req setValue: [@"Bearer " stringByAppendingString: apiKey] forHTTPHeaderField: @"Authorization"];
	req.HTTPBody = [NSJSONSerialization dataWithJSONObject: body options: 0 error: nil];

	[[NSURLSession.sharedSession dataTaskWithRequest: req completionHandler: ^(NSData *data, NSURLResponse *resp, NSError *err) {
		NSDictionary *parsed = nil;
		NSString *note = nil;
		if (!err && data) {
			id topObj = [NSJSONSerialization JSONObjectWithData: data options: 0 error: nil];
			NSDictionary *top = [topObj isKindOfClass: NSDictionary.class] ? topObj : nil;
			NSArray *choices = [top [@"choices"] isKindOfClass: NSArray.class] ? top [@"choices"] : nil;
			id firstChoice = choices.firstObject;
			NSDictionary *msg = ([firstChoice isKindOfClass: NSDictionary.class] && [firstChoice [@"message"] isKindOfClass: NSDictionary.class]) ? firstChoice [@"message"] : nil;
			NSString *content = [msg [@"content"] isKindOfClass: NSString.class] ? msg [@"content"] : nil;
			if (content) {
				NSString *s = [content stringByTrimmingCharactersInSet: NSCharacterSet.whitespaceAndNewlineCharacterSet];
				if ([s hasPrefix: @"```"]) {
					NSRange nl = [s rangeOfString: @"\n"];
					if (nl.location != NSNotFound) s = [s substringFromIndex: nl.location + 1];
					if ([s hasSuffix: @"```"]) s = [s substringToIndex: s.length - 3];
					s = [s stringByTrimmingCharactersInSet: NSCharacterSet.whitespaceAndNewlineCharacterSet];
				}
				NSData *jd = [s dataUsingEncoding: NSUTF8StringEncoding];
				id cand = jd ? [NSJSONSerialization JSONObjectWithData: jd options: 0 error: nil] : nil;
				parsed = SanitizeLayoutDict (cand, fallback);
			}
			id errObj = top [@"error"];
			if (!parsed && [errObj isKindOfClass: NSDictionary.class] && [errObj [@"message"] isKindOfClass: NSString.class])
				note = [NSString stringWithFormat: @"OpenRouter error (%@); used local fallback.", errObj [@"message"]];
			else if (!parsed && [errObj isKindOfClass: NSString.class])
				note = [NSString stringWithFormat: @"OpenRouter error (%@); used local fallback.", errObj];
		} else if (err) {
			note = [NSString stringWithFormat: @"Network error (%@); used local fallback.", err.localizedDescription];
		}
		if (parsed) {
			NSString *usedModel = OpenRouterModel ();
			dispatch_async (dispatch_get_main_queue (), ^{
				done (parsed, [NSString stringWithFormat: @"Generated by AI (%@).", usedModel]);
			});
		} else {
			dispatch_async (dispatch_get_main_queue (), ^{
				done (fallback, note ?: @"AI response invalid; used local fallback.");
			});
		}
	}] resume];
}

static NSMutableURLRequest *
GitHubRequest (NSString *url, NSString *accept)
{
	NSMutableURLRequest *r = [NSMutableURLRequest requestWithURL: [NSURL URLWithString: url]];
	r.cachePolicy = NSURLRequestReloadIgnoringLocalCacheData;   // a cached release listing hides a just-published update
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

// Parts that update on their own, published next to the engines and fetched whenever the asset changed (stamp =
// the asset's updated_at + size), so fixes need no engine rebuild:
//   forge-convert.zip -> Forge/Convert (the importer: ForgeConvert.dll + deps)
//   forge-touch.zip   -> Forge/Touch   (the in-game touch layer: ForgeTouch-ns20.dll for 2019-2021 engines,
//                                       ForgeTouch-ns21.dll for 2022+; copied into the game at Play)
static void
UpdateComponent (NSDictionary *asset, NSURLSession *session, NSString *name, NSString *mustHave, BOOL force, void (^done)(NSString *err))
{
	NSFileManager *fm = NSFileManager.defaultManager;
	NSString *dir = [ForgeDir () stringByAppendingPathComponent: name];
	NSString *stampFile = [dir stringByAppendingPathComponent: @"stamp.txt"];
	NSString *stamp = [NSString stringWithFormat: @"%@ %@", asset [@"updated_at"], asset [@"size"]];
	NSString *have = [NSString stringWithContentsOfFile: stampFile encoding: NSUTF8StringEncoding error: nil];
	if (!force && [have isEqualToString: stamp] && [fm fileExistsAtPath: [dir stringByAppendingPathComponent: mustHave]]) {
		if (done)
			dispatch_async (dispatch_get_main_queue (), ^{ done (nil); });
		return;
	}
	NSMutableURLRequest *r = Token () ? GitHubRequest (asset [@"url"], @"application/octet-stream")
	                                  : GitHubRequest (asset [@"browser_download_url"], @"application/octet-stream");
	NSURLSessionDownloadTask *t = [session downloadTaskWithRequest: r completionHandler: ^(NSURL *loc, NSURLResponse *resp, NSError *error) {
		NSInteger code = [resp isKindOfClass: NSHTTPURLResponse.class] ? ((NSHTTPURLResponse *) resp).statusCode : 0;
		if (!loc || code != 200) {
			NSString *msg = [NSString stringWithFormat: @"HTTP %ld%@", (long) code, error ? [@": " stringByAppendingString: error.localizedDescription] : @""];
			forge_import_log ("%s update: download failed (%s)", name.UTF8String, msg.UTF8String);
			if (done)
				dispatch_async (dispatch_get_main_queue (), ^{ done (msg); });
			return;
		}
		NSString *tmp = [ForgeDir () stringByAppendingPathComponent: [@".new-" stringByAppendingString: name]];
		[fm removeItemAtPath: tmp error: nil];
		[fm createDirectoryAtPath: tmp withIntermediateDirectories: YES attributes: nil error: nil];
		char msg [256] = "";
		if (forge_unzip_ex (loc.path.fileSystemRepresentation, tmp.fileSystemRepresentation, 0, msg, sizeof (msg)) != 0 ||
		    ![fm fileExistsAtPath: [tmp stringByAppendingPathComponent: mustHave]]) {
			NSString *emsg = [NSString stringWithFormat: @"bad zip %s", msg];
			forge_import_log ("%s update: %s", name.UTF8String, emsg.UTF8String);
			[fm removeItemAtPath: tmp error: nil];
			if (done)
				dispatch_async (dispatch_get_main_queue (), ^{ done (emsg); });
			return;
		}
		[stamp writeToFile: [tmp stringByAppendingPathComponent: @"stamp.txt"] atomically: YES encoding: NSUTF8StringEncoding error: nil];
		[fm removeItemAtPath: dir error: nil];
		[fm moveItemAtPath: tmp toPath: dir error: nil];
		forge_import_log ("%s updated (%s)", name.UTF8String, [asset [@"updated_at"] UTF8String]);
		if (done)
			dispatch_async (dispatch_get_main_queue (), ^{ done (nil); });
	}];
	[t resume];
}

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
			else if (line && ![e.ident isEqualToString: line])
				err = [NSString stringWithFormat: @"Expected the Unity %@ engine, the zip has %@.", line, e.ident];
			else {
				chmod (e.binary.fileSystemRepresentation, 0755);
				NSString *dst = [EnginesDir () stringByAppendingPathComponent: e.ident];
				[fm removeItemAtPath: dst error: nil];
				NSError *mv = nil;
				if (![fm moveItemAtPath: root toPath: dst error: &mv])
					err = mv.localizedDescription;
			}
		}
		[fm removeItemAtPath: tmp error: nil];
		dispatch_async (dispatch_get_main_queue (), ^{
			[self.progress removeObjectForKey: key];
			[self done: e.ident ?: key error: err];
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
	UILabel *kicker = [UILabel new];
	kicker.attributedText = [[NSAttributedString alloc] initWithString: @"CONVERTING ON THIS PHONE"
	    attributes: @{ NSKernAttributeName: @1.4, NSFontAttributeName: Font (11, UIFontWeightBold), NSForegroundColorAttributeName: Accent () }];
	_status = [UILabel new];
	_status.textColor = Ink ();
	_status.font = Font (22, UIFontWeightBold);
	_status.numberOfLines = 2;
	_bar = [[UIProgressView alloc] initWithProgressViewStyle: UIProgressViewStyleDefault];
	_bar.progressTintColor = Accent ();
	_bar.trackTintColor = Surface2 ();
	_bar.layer.cornerRadius = 3;
	_bar.clipsToBounds = YES;
	_logView = [UITextView new];
	_logView.editable = NO;
	_logView.backgroundColor = Surface ();
	_logView.textColor = Dim ();
	_logView.font = [UIFont monospacedSystemFontOfSize: 11 weight: UIFontWeightRegular];
	_logView.layer.cornerRadius = 14;
	_logView.layer.cornerCurve = kCACornerCurveContinuous;
	_logView.layer.borderWidth = 1;
	_logView.layer.borderColor = Stroke ().CGColor;
	_logView.textContainerInset = UIEdgeInsetsMake (12, 10, 12, 10);
	_done = PillButton (@"Done", @"checkmark", YES);
	_done.hidden = YES;
	[_done addTarget: self action: @selector (tapDone) forControlEvents: UIControlEventTouchUpInside];
	for (UIView *v in @[ kicker, _status, _bar, _logView, _done ]) {
		v.translatesAutoresizingMaskIntoConstraints = NO;
		[self.view addSubview: v];
	}
	UILayoutGuide *g = self.view.safeAreaLayoutGuide;
	[NSLayoutConstraint activateConstraints: @[
		[kicker.topAnchor constraintEqualToAnchor: g.topAnchor constant: 22],
		[kicker.leadingAnchor constraintEqualToAnchor: g.leadingAnchor constant: 28],
		[_status.topAnchor constraintEqualToAnchor: kicker.bottomAnchor constant: 6],
		[_status.leadingAnchor constraintEqualToAnchor: kicker.leadingAnchor],
		[_status.trailingAnchor constraintLessThanOrEqualToAnchor: _done.leadingAnchor constant: -16],
		[_done.centerYAnchor constraintEqualToAnchor: _status.centerYAnchor],
		[_done.trailingAnchor constraintEqualToAnchor: g.trailingAnchor constant: -28],
		[_bar.topAnchor constraintEqualToAnchor: _status.bottomAnchor constant: 16],
		[_bar.leadingAnchor constraintEqualToAnchor: kicker.leadingAnchor],
		[_bar.trailingAnchor constraintEqualToAnchor: g.trailingAnchor constant: -28],
		[_bar.heightAnchor constraintEqualToConstant: 6],
		[_logView.topAnchor constraintEqualToAnchor: _bar.bottomAnchor constant: 18],
		[_logView.leadingAnchor constraintEqualToAnchor: kicker.leadingAnchor],
		[_logView.trailingAnchor constraintEqualToAnchor: _bar.trailingAnchor],
		[_logView.bottomAnchor constraintEqualToAnchor: g.bottomAnchor constant: -18],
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

// ------------------------------------------------------------------ launcher screen: sidebar | Library / Engines / Settings
@class ForgeHostDelegate;

@interface ForgeLauncherVC : UIViewController <UITableViewDataSource, UITableViewDelegate, UICollectionViewDataSource, UICollectionViewDelegate, UIDocumentPickerDelegate, PHPickerViewControllerDelegate>
@property (nonatomic, strong) UITableView *table;
@property (nonatomic, strong) UICollectionView *grid;
@property (nonatomic, strong) UIView *empty;
@property (nonatomic, strong) NSArray<UIButton *> *nav, *barNav;   // sidebar (landscape) / bottom bar (portrait)
@property (nonatomic, strong) UIView *side, *bar;
@property (nonatomic, strong) UILayoutGuide *content;
@property (nonatomic, strong) NSLayoutConstraint *wideLeading, *narrowLeading, *wideBottom, *narrowBottom;
@property (nonatomic) BOOL narrow;
@property (nonatomic) NSInteger pickMode;                               // document picker: 0 game zip, 1 engine zip, 2 icon
@property (nonatomic, copy) NSString *iconGame;                         // game dir the picked icon is for
@property (nonatomic, strong) UILabel *pageTitle, *pageSub, *engineNote;
@property (nonatomic) NSInteger tab;                                    // 0 library, 1 engines, 2 settings
@property (nonatomic, strong) UIButton *action;
@property (nonatomic, strong) NSArray<NSDictionary *> *games;
@property (nonatomic, strong) NSArray<NSDictionary *> *zips;            // name, path, unity
@property (nonatomic, strong) NSArray<ForgeEngine *> *engines;
@property (nonatomic, strong) NSArray<NSDictionary *> *catalog;         // line (engine id: line or exact version), asset
@property (nonatomic, strong) NSMutableDictionary<NSString *, NSDictionary *> *compAssets;
@property (nonatomic, strong) NSMutableDictionary<NSString *, NSString *> *compStatus;
@property (nonatomic, strong) NSMutableSet<NSString *> *expanded;       // Unity lines opened in the download list
@property (nonatomic, strong) NSArray<NSString *> *missing;             // lines needed by games/zips, not installed
@property (nonatomic, copy) NSString *catalogNote;
@property (nonatomic, copy) NSString *highlightLine;
@property (nonatomic) BOOL busy;
@property (nonatomic, weak) ForgeHostDelegate *app;
@end

@interface ForgeHostDelegate : UIResponder <UIApplicationDelegate>
@property (nonatomic, strong) UIWindow *window;
@property (nonatomic, strong) NSDictionary *launchOptions;
- (void)play: (NSDictionary *)game from: (ForgeLauncherVC *)vc;
- (void)rebuildUI: (NSInteger)tab;
@end

static NSMutableDictionary<NSString *, NSString *> *g_zip_versions;   // "path|mtime" -> unity version

@implementation ForgeLauncherVC
- (UIView *)sidebar
{
	UIView *side = [UIView new];
	side.backgroundColor = Surface ();
	UIView *hair = [UIView new];
	hair.backgroundColor = Stroke ();
	UILabel *mark = [UILabel new];
	NSMutableAttributedString *w = [[NSMutableAttributedString alloc] initWithString: @"Re"
	    attributes: @{ NSFontAttributeName: Font (27, UIFontWeightHeavy), NSForegroundColorAttributeName: Accent () }];
	[w appendAttributedString: [[NSAttributedString alloc] initWithString: @"Forge"
	    attributes: @{ NSFontAttributeName: Font (27, UIFontWeightHeavy), NSForegroundColorAttributeName: Ink () }]];
	mark.attributedText = w;
	UILabel *tag = [UILabel new];
	tag.text = @"PC Unity games, on iOS";
	tag.font = Font (11, UIFontWeightMedium);
	tag.textColor = Dim ();
	NSMutableArray *nav = [NSMutableArray new];
	UIStackView *stack = [UIStackView new];
	stack.axis = UILayoutConstraintAxisVertical;
	stack.spacing = 4;
	NSArray *items = @[ @[ @"Library", @"square.grid.2x2.fill" ], @[ @"Engines", @"cpu" ], @[ @"Settings", @"gearshape.fill" ] ];
	for (NSUInteger i = 0; i < items.count; i++) {
		UIButtonConfiguration *c = [UIButtonConfiguration plainButtonConfiguration];
		c.image = Sym (items [i] [1], 15, UIFontWeightSemibold);
		c.imagePadding = 12;
		c.contentInsets = NSDirectionalEdgeInsetsMake (11, 14, 11, 14);
		c.attributedTitle = [[NSAttributedString alloc] initWithString: items [i] [0] attributes: @{ NSFontAttributeName: Font (15, UIFontWeightSemibold) }];
		c.background.cornerRadius = 12;
		UIButton *b = [UIButton buttonWithConfiguration: c primaryAction: nil];
		b.contentHorizontalAlignment = UIControlContentHorizontalAlignmentLeading;
		b.tag = (NSInteger) i;
		[b addTarget: self action: @selector (tapNav:) forControlEvents: UIControlEventTouchUpInside];
		[stack addArrangedSubview: b];
		[nav addObject: b];
	}
	_nav = nav;
	_engineNote = [UILabel new];
	_engineNote.font = Font (11, UIFontWeightMedium);
	_engineNote.textColor = Dim ();
	_engineNote.numberOfLines = 3;
	for (UIView *v in @[ hair, mark, tag, stack, _engineNote ]) {
		v.translatesAutoresizingMaskIntoConstraints = NO;
		[side addSubview: v];
	}
	UILayoutGuide *g = side.safeAreaLayoutGuide;
	[NSLayoutConstraint activateConstraints: @[
		[hair.topAnchor constraintEqualToAnchor: side.topAnchor],
		[hair.bottomAnchor constraintEqualToAnchor: side.bottomAnchor],
		[hair.trailingAnchor constraintEqualToAnchor: side.trailingAnchor],
		[hair.widthAnchor constraintEqualToConstant: 1],
		[mark.topAnchor constraintEqualToAnchor: g.topAnchor constant: 22],
		[mark.leadingAnchor constraintEqualToAnchor: g.leadingAnchor constant: 20],
		[tag.topAnchor constraintEqualToAnchor: mark.bottomAnchor constant: 2],
		[tag.leadingAnchor constraintEqualToAnchor: mark.leadingAnchor],
		[stack.topAnchor constraintEqualToAnchor: tag.bottomAnchor constant: 26],
		[stack.leadingAnchor constraintEqualToAnchor: g.leadingAnchor constant: 10],
		[stack.trailingAnchor constraintEqualToAnchor: side.trailingAnchor constant: -10],
		[_engineNote.leadingAnchor constraintEqualToAnchor: mark.leadingAnchor],
		[_engineNote.trailingAnchor constraintEqualToAnchor: side.trailingAnchor constant: -14],
		[_engineNote.bottomAnchor constraintEqualToAnchor: g.bottomAnchor constant: -16],
	]];
	return side;
}

// portrait: the three sections as a bottom tab bar
- (UIView *)bottomBar
{
	UIView *bar = [UIView new];
	bar.backgroundColor = Surface ();
	UIView *hair = [UIView new];
	hair.backgroundColor = Stroke ();
	UIStackView *stack = [UIStackView new];
	stack.axis = UILayoutConstraintAxisHorizontal;
	stack.distribution = UIStackViewDistributionFillEqually;
	NSMutableArray *nav = [NSMutableArray new];
	NSArray *items = @[ @[ @"Library", @"square.grid.2x2.fill" ], @[ @"Engines", @"cpu" ], @[ @"Settings", @"gearshape.fill" ] ];
	for (NSUInteger i = 0; i < items.count; i++) {
		UIButtonConfiguration *c = [UIButtonConfiguration plainButtonConfiguration];
		c.image = Sym (items [i] [1], 18, UIFontWeightSemibold);
		c.imagePlacement = NSDirectionalRectEdgeTop;
		c.imagePadding = 4;
		c.contentInsets = NSDirectionalEdgeInsetsMake (8, 4, 6, 4);
		UIButton *b = [UIButton buttonWithConfiguration: c primaryAction: nil];
		b.tag = (NSInteger) i;
		[b addTarget: self action: @selector (tapNav:) forControlEvents: UIControlEventTouchUpInside];
		[stack addArrangedSubview: b];
		[nav addObject: b];
	}
	_barNav = nav;
	for (UIView *v in @[ hair, stack ]) {
		v.translatesAutoresizingMaskIntoConstraints = NO;
		[bar addSubview: v];
	}
	[NSLayoutConstraint activateConstraints: @[
		[hair.topAnchor constraintEqualToAnchor: bar.topAnchor],
		[hair.leadingAnchor constraintEqualToAnchor: bar.leadingAnchor],
		[hair.trailingAnchor constraintEqualToAnchor: bar.trailingAnchor],
		[hair.heightAnchor constraintEqualToConstant: 1],
		[stack.topAnchor constraintEqualToAnchor: bar.topAnchor constant: 2],
		[stack.leadingAnchor constraintEqualToAnchor: bar.safeAreaLayoutGuide.leadingAnchor],
		[stack.trailingAnchor constraintEqualToAnchor: bar.safeAreaLayoutGuide.trailingAnchor],
		[stack.bottomAnchor constraintEqualToAnchor: bar.safeAreaLayoutGuide.bottomAnchor],
		[stack.heightAnchor constraintEqualToConstant: 56],
	]];
	return bar;
}

- (UICollectionViewLayout *)gridLayout
{
	__weak ForgeLauncherVC *me = self;
	UICollectionViewCompositionalLayout *L = [[UICollectionViewCompositionalLayout alloc] initWithSectionProvider:
	    ^NSCollectionLayoutSection *(NSInteger s, id<NSCollectionLayoutEnvironment> env) {
		    CGFloat w = env.container.effectiveContentSize.width;
		    CGFloat base = Pref (@"cardSize") == 1 ? 160 : Pref (@"cardSize") == 2 ? 250 : 196;   // 0 = medium (default)
		    NSInteger cols = MAX (2, (NSInteger) floor ((w - 34) / base));
		    CGFloat cellH = MIN (base, (w - 34) / cols) + 30;
		    NSCollectionLayoutItem *it = [NSCollectionLayoutItem itemWithLayoutSize:
		        [NSCollectionLayoutSize sizeWithWidthDimension: [NSCollectionLayoutDimension fractionalWidthDimension: 1.0 / cols]
		                                       heightDimension: [NSCollectionLayoutDimension fractionalHeightDimension: 1]]];
		    it.contentInsets = NSDirectionalEdgeInsetsMake (7, 7, 7, 7);
		    NSCollectionLayoutGroup *grp = [NSCollectionLayoutGroup horizontalGroupWithLayoutSize:
		        [NSCollectionLayoutSize sizeWithWidthDimension: [NSCollectionLayoutDimension fractionalWidthDimension: 1]
		                                       heightDimension: [NSCollectionLayoutDimension absoluteDimension: cellH]]
		                                                                     subitem: it count: cols];
		    NSCollectionLayoutSection *sec = [NSCollectionLayoutSection sectionWithGroup: grp];
		    BOOL any = s == 0 ? me.games.count > 0 : me.zips.count > 0;
		    sec.contentInsets = NSDirectionalEdgeInsetsMake (0, 17, any ? 16 : 0, 17);
		    if (any) {
			    NSCollectionLayoutBoundarySupplementaryItem *h = [NSCollectionLayoutBoundarySupplementaryItem
			        boundarySupplementaryItemWithLayoutSize: [NSCollectionLayoutSize sizeWithWidthDimension: [NSCollectionLayoutDimension fractionalWidthDimension: 1]
			                                                                         heightDimension: [NSCollectionLayoutDimension absoluteDimension: 34]]
			                                    elementKind: UICollectionElementKindSectionHeader
			                                      alignment: NSRectAlignmentTop];
			    sec.boundarySupplementaryItems = @[ h ];
		    }
		    return sec;
	    }];
	return L;
}

- (UIView *)emptyView
{
	UIView *v = [UIView new];
	UIImageView *ic = [[UIImageView alloc] initWithImage: Sym (@"gamecontroller.fill", 40, UIFontWeightMedium)];
	ic.tintColor = Accent ();
	UILabel *t = [UILabel new];
	t.text = @"Your library is empty";
	t.font = Font (20, UIFontWeightBold);
	t.textColor = Ink ();
	UILabel *d = [UILabel new];
	d.text = @"Zip a Windows Unity game folder (the one with Name.exe and Name_Data), then import it. "
	         @"It is converted right here on the phone.";
	d.font = Font (13, UIFontWeightMedium);
	d.textColor = Dim ();
	d.numberOfLines = 0;
	d.textAlignment = NSTextAlignmentCenter;
	UIButton *b = PillButton (@"Import game", @"plus", YES);
	[b addTarget: self action: @selector (tapAction) forControlEvents: UIControlEventTouchUpInside];
	UIStackView *s = [[UIStackView alloc] initWithArrangedSubviews: @[ ic, t, d, b ]];
	s.axis = UILayoutConstraintAxisVertical;
	s.alignment = UIStackViewAlignmentCenter;
	s.spacing = 10;
	[s setCustomSpacing: 18 afterView: d];
	s.translatesAutoresizingMaskIntoConstraints = NO;
	[v addSubview: s];
	[NSLayoutConstraint activateConstraints: @[
		[s.centerXAnchor constraintEqualToAnchor: v.centerXAnchor],
		[s.centerYAnchor constraintEqualToAnchor: v.centerYAnchor constant: -10],
		[s.widthAnchor constraintLessThanOrEqualToConstant: 380],
		[d.widthAnchor constraintLessThanOrEqualToConstant: 380],
	]];
	return v;
}

- (void)viewDidLoad
{
	[super viewDidLoad];
	self.view.backgroundColor = BG ();
	self.view.tintColor = Accent ();
	UIView *side = _side = [self sidebar];
	_bar = [self bottomBar];
	_content = [UILayoutGuide new];
	[self.view addLayoutGuide: _content];
	_pageTitle = [UILabel new];
	_pageTitle.font = Font (30, UIFontWeightBold);
	_pageTitle.textColor = Ink ();
	_pageSub = [UILabel new];
	_pageSub.font = Font (13, UIFontWeightMedium);
	_pageSub.textColor = Dim ();
	_action = PillButton (@"Import game", @"plus", YES);
	[_action addTarget: self action: @selector (tapAction) forControlEvents: UIControlEventTouchUpInside];
	_grid = [[UICollectionView alloc] initWithFrame: CGRectZero collectionViewLayout: [self gridLayout]];
	_grid.backgroundColor = UIColor.clearColor;
	_grid.dataSource = self;
	_grid.delegate = self;
	_grid.alwaysBounceVertical = YES;
	[_grid registerClass: RFCard.class forCellWithReuseIdentifier: @"card"];
	[_grid registerClass: RFHeader.class forSupplementaryViewOfKind: UICollectionElementKindSectionHeader withReuseIdentifier: @"head"];
	_empty = [self emptyView];
	_table = [[UITableView alloc] initWithFrame: CGRectZero style: UITableViewStyleInsetGrouped];
	_table.dataSource = self;
	_table.delegate = self;
	_table.backgroundColor = UIColor.clearColor;
	_table.separatorColor = Stroke ();
	_table.rowHeight = UITableViewAutomaticDimension;
	_table.estimatedRowHeight = 64;
	for (UIView *v in @[ side, _bar, _pageTitle, _pageSub, _action, _grid, _empty, _table ]) {
		v.translatesAutoresizingMaskIntoConstraints = NO;
		[self.view addSubview: v];
	}
	UILayoutGuide *g = self.view.safeAreaLayoutGuide;
	// landscape: sidebar | content. portrait: content over the bottom bar (see -applyNarrow:)
	_wideLeading = [_content.leadingAnchor constraintEqualToAnchor: side.trailingAnchor];
	_narrowLeading = [_content.leadingAnchor constraintEqualToAnchor: g.leadingAnchor constant: -8];
	_wideBottom = [_content.bottomAnchor constraintEqualToAnchor: self.view.bottomAnchor];
	_narrowBottom = [_content.bottomAnchor constraintEqualToAnchor: _bar.topAnchor];
	[NSLayoutConstraint activateConstraints: @[
		[_content.topAnchor constraintEqualToAnchor: g.topAnchor],
		[_content.trailingAnchor constraintEqualToAnchor: g.trailingAnchor],
		[_bar.leadingAnchor constraintEqualToAnchor: self.view.leadingAnchor],
		[_bar.trailingAnchor constraintEqualToAnchor: self.view.trailingAnchor],
		[_bar.bottomAnchor constraintEqualToAnchor: self.view.bottomAnchor],
		[side.topAnchor constraintEqualToAnchor: self.view.topAnchor],
		[side.bottomAnchor constraintEqualToAnchor: self.view.bottomAnchor],
		[side.leadingAnchor constraintEqualToAnchor: self.view.leadingAnchor],
		[side.trailingAnchor constraintEqualToAnchor: g.leadingAnchor constant: 214],
		[_pageTitle.topAnchor constraintEqualToAnchor: _content.topAnchor constant: 18],
		[_pageTitle.leadingAnchor constraintEqualToAnchor: _content.leadingAnchor constant: 28],
		[_pageSub.topAnchor constraintEqualToAnchor: _pageTitle.bottomAnchor constant: 1],
		[_pageSub.leadingAnchor constraintEqualToAnchor: _pageTitle.leadingAnchor],
		[_pageSub.trailingAnchor constraintLessThanOrEqualToAnchor: _action.leadingAnchor constant: -16],
		[_action.centerYAnchor constraintEqualToAnchor: _pageTitle.bottomAnchor],
		[_action.trailingAnchor constraintEqualToAnchor: g.trailingAnchor constant: -24],
		[_grid.topAnchor constraintEqualToAnchor: _pageSub.bottomAnchor constant: 10],
		[_grid.leadingAnchor constraintEqualToAnchor: _content.leadingAnchor constant: 4],
		[_grid.trailingAnchor constraintEqualToAnchor: g.trailingAnchor constant: -6],
		[_grid.bottomAnchor constraintEqualToAnchor: _content.bottomAnchor],
		[_empty.topAnchor constraintEqualToAnchor: _grid.topAnchor],
		[_empty.leadingAnchor constraintEqualToAnchor: _grid.leadingAnchor],
		[_empty.trailingAnchor constraintEqualToAnchor: _grid.trailingAnchor],
		[_empty.bottomAnchor constraintEqualToAnchor: _content.bottomAnchor],
		[_table.topAnchor constraintEqualToAnchor: _pageSub.bottomAnchor constant: 4],
		[_table.leadingAnchor constraintEqualToAnchor: _content.leadingAnchor constant: 8],
		[_table.trailingAnchor constraintEqualToAnchor: g.trailingAnchor constant: -8],
		[_table.bottomAnchor constraintEqualToAnchor: _content.bottomAnchor],
	]];
	[self applyNarrow: self.view.bounds.size.width < self.view.bounds.size.height];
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
		else if (g_engine && [g_engine.ident isEqualToString: line])
			Alert (vc, [NSString stringWithFormat: @"Unity %@ engine installed", line],
			       @"The old copy of this engine is still running. Close ReForge and open it again (with JIT) to use the new one.");
	};
	[self reload];
	[self refreshCatalog];
}
- (void)viewDidAppear: (BOOL)animated
{
	[super viewDidAppear: animated];
	[self reload];
	// the importer and touch layer update on their own: look for a new one on every launch, not only on the Engines tab
	static BOOL checked;
	if (!checked) { checked = YES; [self refreshCatalog]; }
}
- (BOOL)prefersStatusBarHidden { return YES; }
- (UIInterfaceOrientationMask)supportedInterfaceOrientations { return LauncherMask (); }
- (BOOL)shouldAutorotate { return YES; }

- (void)applyNarrow: (BOOL)n
{
	_narrow = n;
	_side.hidden = n;
	_bar.hidden = !n;
	_wideLeading.active = NO;
	_narrowLeading.active = NO;
	_wideBottom.active = NO;
	_narrowBottom.active = NO;
	(n ? _narrowLeading : _wideLeading).active = YES;
	(n ? _narrowBottom : _wideBottom).active = YES;
	_pageTitle.font = Font (n ? 26 : 30, UIFontWeightBold);
	[_grid.collectionViewLayout invalidateLayout];
}
- (void)viewWillLayoutSubviews
{
	[super viewWillLayoutSubviews];
	BOOL n = self.view.bounds.size.width < self.view.bounds.size.height;
	if (n != _narrow)
		[self applyNarrow: n];
}
- (void)viewWillTransitionToSize: (CGSize)size withTransitionCoordinator: (id<UIViewControllerTransitionCoordinator>)co
{
	[super viewWillTransitionToSize: size withTransitionCoordinator: co];
	[co animateAlongsideTransition: ^(id<UIViewControllerTransitionCoordinatorContext> ctx) {
		[self applyNarrow: size.width < size.height];
		[self.view layoutIfNeeded];
	} completion: nil];
}
// after the orientation preference changed: rotate now if the current orientation is no longer allowed
- (void)orientationChanged
{
	if (@available (iOS 16.0, *)) {
		[self setNeedsUpdateOfSupportedInterfaceOrientations];
		UIWindowScene *scene = self.view.window.windowScene;
		if (scene)
			[scene requestGeometryUpdateWithPreferences: [[UIWindowSceneGeometryPreferencesIOS alloc] initWithInterfaceOrientations: LauncherMask ()]
			                               errorHandler: nil];
	} else
		[UIViewController attemptRotationToDeviceOrientation];
}

- (void)tapNav: (UIButton *)b
{
	if (b.tag == _tab)
		return;
	_tab = b.tag;
	[self tabChanged];
}
- (void)tabChanged
{
	[self reload];
	if (_tab == 1 && !_catalog)
		[self refreshCatalog];
}
- (void)showEngines: (NSString *)line
{
	_highlightLine = line;
	_tab = 1;
	[self tabChanged];
}

- (void)styleChrome
{
	for (UIButton *b in _nav) {
		BOOL on = b.tag == _tab;
		UIButtonConfiguration *c = b.configuration;
		c.baseForegroundColor = on ? Accent () : Dim ();   // icon
		c.attributedTitle = [[NSAttributedString alloc] initWithString: @[ @"Library", @"Engines", @"Settings" ] [b.tag]
		    attributes: @{ NSFontAttributeName: Font (15, UIFontWeightSemibold), NSForegroundColorAttributeName: on ? Ink () : Dim () }];
		c.background.backgroundColor = on ? Surface2 () : UIColor.clearColor;
		b.configuration = c;
	}
	for (UIButton *b in _barNav) {
		BOOL on = b.tag == _tab;
		UIButtonConfiguration *c = b.configuration;
		c.baseForegroundColor = on ? Accent () : Dim ();
		c.attributedTitle = [[NSAttributedString alloc] initWithString: @[ @"Library", @"Engines", @"Settings" ] [b.tag]
		    attributes: @{ NSFontAttributeName: Font (11, UIFontWeightSemibold), NSForegroundColorAttributeName: on ? Accent () : Dim () }];
		b.configuration = c;
	}
	NSUInteger ready = 0;
	for (NSDictionary *g in _games)
		if ([g [@"status"] isEqualToString: @"ready"])
			ready++;
	if (_tab == 0) {
		_pageTitle.text = @"Library";
		_pageSub.text = _games.count || _zips.count
			? [NSString stringWithFormat: @"%lu game%@ · %lu ready to play%@", (unsigned long) _games.count, _games.count == 1 ? @"" : @"s", (unsigned long) ready,
			                             _zips.count ? [NSString stringWithFormat: @" · %lu zip%@ to import", (unsigned long) _zips.count, _zips.count == 1 ? @"" : @"s"] : @""]
			: @"Games you import show up here";
		SetPillTitle (_action, @"Import game", @"plus");
	} else if (_tab == 1) {
		_pageTitle.text = @"Engines";
		_pageSub.text = [NSString stringWithFormat: @"%lu installed%@", (unsigned long) _engines.count,
		                                           _missing.count ? [NSString stringWithFormat: @" · your games need %@", [_missing componentsJoinedByString: @", "]] : @""];
		SetPillTitle (_action, @"Refresh", @"arrow.clockwise");
	} else {
		_pageTitle.text = @"Settings";
		_pageSub.text = @"Appearance, engine source and app";
	}
	_action.hidden = _tab == 2;
	_grid.hidden = _tab != 0;
	_empty.hidden = _tab != 0 || _games.count || _zips.count;
	_table.hidden = _tab == 0;
	NSString *build = NSBundle.mainBundle.infoDictionary [@"CFBundleShortVersionString"] ?: @"";
	_engineNote.text = g_engine ? [NSString stringWithFormat: @"● Unity %@ engine running\nReForge %@", g_engine.ident, build]
	                            : [NSString stringWithFormat: @"No engine loaded yet\nReForge %@", build];
	_engineNote.textColor = g_engine ? Good () : Dim ();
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
		if (![e [@"name"] isKindOfClass: NSString.class])
			e [@"name"] = d;
		e [@"origName"] = e [@"name"];
		NSDictionary *meta = GameMeta (dir);
		if ([meta [@"name"] isKindOfClass: NSString.class] && [meta [@"name"] length])
			e [@"name"] = meta [@"name"];
		e [@"played"] = [meta [@"played"] isKindOfClass: NSNumber.class] ? meta [@"played"] : @0;
		if ([e [@"unity"] isKindOfClass: NSString.class] && NeededLine (e [@"unity"]) && !EngineForUnity (e [@"unity"]))
			[missing addObject: NeededLine (e [@"unity"])];
		[games addObject: e];
	}
	BOOL byName = Pref (@"sort") == 1;
	[games sortUsingComparator: ^NSComparisonResult (NSDictionary *a, NSDictionary *b) {
		if (!byName) {
			NSComparisonResult r = [b [@"played"] compare: a [@"played"]];   // most recently played first
			if (r != NSOrderedSame)
				return r;
		}
		return [a [@"name"] localizedCaseInsensitiveCompare: b [@"name"]];
	}];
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
	[self styleChrome];
	[_grid.collectionViewLayout invalidateLayout];
	[_grid reloadData];
	[_table reloadData];
}

- (void)tapAction
{
	if (_tab == 0)
		[self pickZip: NO];
	else
		[self refreshCatalog];
}

// ---- library grid: section 0 games, 1 zips waiting in Documents
- (NSInteger)numberOfSectionsInCollectionView: (UICollectionView *)cv { return 2; }
- (NSInteger)collectionView: (UICollectionView *)cv numberOfItemsInSection: (NSInteger)s { return s == 0 ? _games.count : _zips.count; }
- (UICollectionReusableView *)collectionView: (UICollectionView *)cv viewForSupplementaryElementOfKind: (NSString *)kind atIndexPath: (NSIndexPath *)ip
{
	RFHeader *h = [cv dequeueReusableSupplementaryViewOfKind: kind withReuseIdentifier: @"head" forIndexPath: ip];
	[h setTitle: ip.section == 0 ? @"Games" : @"Ready to import"];
	h.detail.text = ip.section == 0 ? @"" : @"Files → On My iPhone → ReForge";
	return h;
}
- (UICollectionViewCell *)collectionView: (UICollectionView *)cv cellForItemAtIndexPath: (NSIndexPath *)ip
{
	RFCard *c = [cv dequeueReusableCellWithReuseIdentifier: @"card" forIndexPath: ip];
	if (ip.section == 0) {
		NSDictionary *g = _games [ip.item];
		NSString *unity = [g [@"unity"] isKindOfClass: NSString.class] ? g [@"unity"] : nil;
		[c setName: g [@"name"] seed: g [@"origName"] zip: NO icon: GameIcon (g [@"dir"])];
		NSMutableString *sub = [NSMutableString stringWithFormat: @"Unity %@", unity ?: @"?"];
		if ([g [@"problems"] intValue] > 0)
			[sub appendFormat: @" · %d warnings", [g [@"problems"] intValue]];
		c.sub.text = sub;
		NSString *state = g [@"status"] ?: @"incomplete";
		if (unity && NeededLine (unity) && !EngineForUnity (unity))
			[c.chip setText: [NSString stringWithFormat: @"NEEDS %@", NeededLine (unity)] color: Warn ()];
		else if ([state isEqualToString: @"ready"])
			[c.chip setText: @"READY" color: Good ()];
		else
			[c.chip setText: state.uppercaseString color: Dim ()];
	} else {
		NSDictionary *z = _zips [ip.item];
		NSString *v = z [@"unity"];
		[c setName: [z [@"name"] stringByDeletingPathExtension] seed: z [@"name"] zip: YES icon: nil];
		c.sub.text = v.length ? [NSString stringWithFormat: @"Unity %@", v] : @"Unity version unknown";
		if (v.length && !EngineForUnity (v))
			[c.chip setText: [NSString stringWithFormat: @"NEEDS %@", NeededLine (v)] color: Warn ()];
		else
			[c.chip setText: @"IMPORT" color: Accent ()];
	}
	return c;
}
- (void)collectionView: (UICollectionView *)cv didSelectItemAtIndexPath: (NSIndexPath *)ip
{
	[cv deselectItemAtIndexPath: ip animated: YES];
	if (_busy)
		return;
	UIView *src = [cv cellForItemAtIndexPath: ip];
	if (ip.section == 1) {
		[self importZip: _zips [ip.item] [@"path"] deleteAfter: NO];
		return;
	}
	NSDictionary *g = _games [ip.item];
	NSMutableString *msg = [NSMutableString stringWithFormat: @"Unity %@", g [@"unity"] ?: @"?"];
	if (![g [@"name"] isEqualToString: g [@"origName"]])
		[msg appendFormat: @" · %@", g [@"origName"]];
	if ([g [@"note"] isKindOfClass: NSString.class] && [g [@"note"] length])
		[msg appendFormat: @"\n%@", g [@"note"]];
	UIAlertController *a = [UIAlertController alertControllerWithTitle: g [@"name"] message: msg preferredStyle: UIAlertControllerStyleActionSheet];
	for (NSArray *act in [self gameActions: g src: src])
		[a addAction: [UIAlertAction actionWithTitle: act [0] style: [act [2] boolValue] ? UIAlertActionStyleDestructive : UIAlertActionStyleDefault
		                                     handler: ^(UIAlertAction *x) { ((void (^) (void)) act [3]) (); }]];
	[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
	a.view.tintColor = Accent ();
	a.popoverPresentationController.sourceView = src;
	a.popoverPresentationController.sourceRect = src.bounds;
	[self presentViewController: a animated: YES completion: nil];
}

// what can be done with a game: @[ title, SF symbol, destructive, block ]
- (NSArray<NSArray *> *)gameActions: (NSDictionary *)g src: (UIView *)src
{
	NSMutableArray *r = [NSMutableArray new];
	__weak ForgeLauncherVC *me = self;
	if ([g [@"status"] isEqualToString: @"ready"])
		[r addObject: @[ @"Play", @"play.fill", @NO, [^{ [me.app play: g from: me]; } copy] ]];
	[r addObject: @[ @"Auto-generate controls", @"sparkles", @NO, [^{ [me autoGenerateControls: g]; } copy] ]];
	[r addObject: @[ @"Rename", @"pencil", @NO, [^{ [me renameGame: g]; } copy] ]];
	[r addObject: @[ @"Change icon", @"photo", @NO, [^{ [me chooseIcon: g src: src]; } copy] ]];
	[r addObject: @[ @"Re-convert", @"arrow.triangle.2.circlepath", @NO, [^{ [me reconvert: g]; } copy] ]];
	[r addObject: @[ @"Delete", @"trash", @YES, [^{ [me confirmDelete: g]; } copy] ]];
	return r;
}

// long press on a card
- (UIContextMenuConfiguration *)collectionView: (UICollectionView *)cv contextMenuConfigurationForItemAtIndexPath: (NSIndexPath *)ip point: (CGPoint)pt
{
	if (ip.section != 0 || _busy || ip.item >= (NSInteger) _games.count)
		return nil;
	NSDictionary *g = _games [ip.item];
	UIView *src = [cv cellForItemAtIndexPath: ip];
	__weak ForgeLauncherVC *me = self;
	return [UIContextMenuConfiguration configurationWithIdentifier: nil previewProvider: nil actionProvider: ^UIMenu *(NSArray<UIMenuElement *> *s) {
		NSMutableArray *items = [NSMutableArray new];
		for (NSArray *act in [me gameActions: g src: src]) {
			UIAction *x = [UIAction actionWithTitle: act [0] image: [UIImage systemImageNamed: act [1]] identifier: nil handler: ^(UIAction *y) {
				// let the menu finish dismissing before presenting anything
				dispatch_async (dispatch_get_main_queue (), ^{ ((void (^) (void)) act [3]) (); });
			}];
			if ([act [2] boolValue])
				x.attributes = UIMenuElementAttributesDestructive;
			[items addObject: x];
		}
		return [UIMenu menuWithTitle: g [@"name"] children: items];
	}];
}

- (void)renameGame: (NSDictionary *)g
{
	UIAlertController *a = [UIAlertController alertControllerWithTitle: @"Rename" message: [NSString stringWithFormat: @"Shown in your library only. Empty = “%@”.", g [@"origName"]]
	                                                    preferredStyle: UIAlertControllerStyleAlert];
	[a addTextFieldWithConfigurationHandler: ^(UITextField *f) {
		f.text = g [@"name"];
		f.placeholder = g [@"origName"];
		f.clearButtonMode = UITextFieldViewModeAlways;
		f.autocapitalizationType = UITextAutocapitalizationTypeWords;
	}];
	[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
	[a addAction: [UIAlertAction actionWithTitle: @"Save" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) {
		NSString *v = [a.textFields.firstObject.text stringByTrimmingCharactersInSet: NSCharacterSet.whitespaceAndNewlineCharacterSet];
		SetGameMeta (g [@"dir"], @"name", v.length && ![v isEqualToString: g [@"origName"]] ? v : nil);
		[self reload];
	}]];
	a.preferredAction = a.actions.lastObject;
	a.view.tintColor = Accent ();
	[self presentViewController: a animated: YES completion: nil];
}

- (void)chooseIcon: (NSDictionary *)g src: (UIView *)src
{
	UIAlertController *a = [UIAlertController alertControllerWithTitle: @"Icon" message: g [@"name"] preferredStyle: UIAlertControllerStyleActionSheet];
	[a addAction: [UIAlertAction actionWithTitle: @"Choose from Photos" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) {
		self.iconGame = g [@"dir"];
		PHPickerConfiguration *cfg = [PHPickerConfiguration new];
		cfg.filter = [PHPickerFilter imagesFilter];
		cfg.selectionLimit = 1;
		PHPickerViewController *p = [[PHPickerViewController alloc] initWithConfiguration: cfg];
		p.delegate = self;
		[self presentViewController: p animated: YES completion: nil];
	}]];
	[a addAction: [UIAlertAction actionWithTitle: @"Choose from Files" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) {
		self.iconGame = g [@"dir"];
		self.pickMode = 2;
		UIDocumentPickerViewController *p = [[UIDocumentPickerViewController alloc] initWithDocumentTypes: @[ @"public.image" ] inMode: UIDocumentPickerModeImport];
		p.delegate = self;
		[self presentViewController: p animated: YES completion: nil];
	}]];
	if (GameIcon (g [@"dir"]))
		[a addAction: [UIAlertAction actionWithTitle: @"Remove icon" style: UIAlertActionStyleDestructive handler: ^(UIAlertAction *x) {
			[NSFileManager.defaultManager removeItemAtPath: IconPath (g [@"dir"]) error: nil];
			[self reload];
		}]];
	[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
	a.view.tintColor = Accent ();
	a.popoverPresentationController.sourceView = src ?: self.view;
	a.popoverPresentationController.sourceRect = src ? src.bounds : CGRectMake (self.view.bounds.size.width / 2, self.view.bounds.size.height / 2, 1, 1);
	[self presentViewController: a animated: YES completion: nil];
}

- (void)setIcon: (UIImage *)img
{
	NSString *dir = _iconGame;
	_iconGame = nil;
	if (!dir)
		return;
	if (!SaveGameIcon (img, dir))
		Alert (self, @"Icon", @"That picture could not be used.");
	[self reload];
}

- (void)picker: (PHPickerViewController *)picker didFinishPicking: (NSArray<PHPickerResult *> *)results
{
	[picker dismissViewControllerAnimated: YES completion: nil];
	NSItemProvider *ip = results.firstObject.itemProvider;
	if (![ip canLoadObjectOfClass: UIImage.class]) {
		_iconGame = nil;
		return;
	}
	[ip loadObjectOfClass: UIImage.class completionHandler: ^(id<NSItemProviderReading> obj, NSError *err) {
		dispatch_async (dispatch_get_main_queue (), ^{ [self setIcon: [obj isKindOfClass: UIImage.class] ? (UIImage *) obj : nil]; });
	}];
}

- (void)confirmDelete: (NSDictionary *)g
{
	UIAlertController *a = [UIAlertController alertControllerWithTitle: [NSString stringWithFormat: @"Delete %@?", g [@"name"]]
	    message: @"The converted game is removed from this phone. Its saves (Forge/Saves) are kept."
	    preferredStyle: UIAlertControllerStyleAlert];
	[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
	[a addAction: [UIAlertAction actionWithTitle: @"Delete" style: UIAlertActionStyleDestructive handler: ^(UIAlertAction *x) {
		[NSFileManager.defaultManager removeItemAtPath: g [@"dir"] error: nil];
		ForgetGame (g [@"dir"]);
		[self reload];
	}]];
	[self presentViewController: a animated: YES completion: nil];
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
			    NSRegularExpression *re = [NSRegularExpression regularExpressionWithPattern: @"^engine-((?:godot-)?\\d+\\.\\d+(?:\\.\\d+[abfp]\\d+)?)\\.zip$" options: 0 error: nil];
			    NSMutableDictionary *comps = [NSMutableDictionary new];
			    for (NSDictionary *a in rel [@"assets"]) {
				    NSString *n = a [@"name"];
				    if ([n isEqual: @"forge-convert.zip"]) {
					    comps [@"Convert"] = a;
					    UpdateComponent (a, ForgeDownloads.shared.session, @"Convert", @"ForgeConvert.dll", NO, nil);
				    }
				    if ([n isEqual: @"forge-touch.zip"]) {
					    comps [@"Touch"] = a;
					    UpdateComponent (a, ForgeDownloads.shared.session, @"Touch", @"ForgeTouch-ns21.dll", NO, nil);
				    }
				    NSTextCheckingResult *m = [n isKindOfClass: NSString.class] ? [re firstMatchInString: n options: 0 range: NSMakeRange (0, n.length)] : nil;
				    if (m)
					    [cat addObject: @{ @"line": [n substringWithRange: [m rangeAtIndex: 1]], @"asset": a }];
			    }
			    [cat sortUsingComparator: ^NSComparisonResult (NSDictionary *a, NSDictionary *b) { return [a [@"line"] compare: b [@"line"] options: NSNumericSearch]; }];
			    note = cat.count ? nil : @"No engines published in the source yet.";
			    dispatch_async (dispatch_get_main_queue (), ^{ self.compAssets = comps; });
		    }
		    dispatch_async (dispatch_get_main_queue (), ^{
			    self.catalog = cat;
			    self.catalogNote = note;
			    NSMutableSet *ids = [NSMutableSet new];
			    for (NSDictionary *c in cat)
				    [ids addObject: c [@"line"]];
			    g_catalog_ids = ids;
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
		if ([e.ident isEqualToString: line])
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
// The download list grouped by Unity line: a line with one engine is a single row; a line with per-version engines is
// a header row (tap to open) followed, when open, by its engines (line engine first, then newest version first).
// Each row: @{ id, header: @YES/@NO, count }
- (NSArray<NSDictionary *> *)downloadRows
{
	NSMutableDictionary<NSString *, NSMutableArray *> *byLine = [NSMutableDictionary new];
	for (NSString *i in [self downloadLines]) {
		NSString *l = LineOf (i) ?: i;
		if (!byLine [l])
			byLine [l] = [NSMutableArray new];
		[byLine [l] addObject: i];
	}
	NSMutableArray *rows = [NSMutableArray new];
	for (NSString *l in [byLine.allKeys sortedArrayUsingComparator: ^NSComparisonResult (NSString *a, NSString *b) { return [b compare: a options: NSNumericSearch]; }]) {
		NSArray *ids = [byLine [l] sortedArrayUsingComparator: ^NSComparisonResult (NSString *a, NSString *b) {
			if ([a isEqualToString: l]) return NSOrderedAscending;
			if ([b isEqualToString: l]) return NSOrderedDescending;
			return [b compare: a options: NSNumericSearch];
		}];
		if (ids.count == 1 && [ids [0] isEqualToString: l]) {
			[rows addObject: @{ @"id": l, @"header": @NO }];
			continue;
		}
		[rows addObject: @{ @"id": l, @"header": @YES, @"count": @(ids.count) }];
		BOOL open = [_expanded containsObject: l] || (_highlightLine && [LineOf (_highlightLine) ?: _highlightLine isEqualToString: l]);
		if (open)
			for (NSString *i in ids)
				[rows addObject: @{ @"id": i, @"header": @NO, @"child": @YES }];
	}
	return rows;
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

// ---- engines / settings list. Logical sections: 0 installed, 1 download, 2 components (Engines tab), 3 appearance, 4 engine
// source + app (Settings tab)
- (NSInteger)sec: (NSInteger)s { return _tab == 2 ? s + 3 : s; }
- (NSInteger)numberOfSectionsInTableView: (UITableView *)t { return _tab == 0 ? 0 : (_tab == 1 ? 3 : 2); }
- (NSString *)tableView: (UITableView *)t titleForHeaderInSection: (NSInteger)s
{
	return @[ @"Installed", @"Available to download", @"Runtime components", @"Appearance", @"Engine source" ] [[self sec: s]];
}
static NSArray<NSString *> *OrientationNames (void) { return @[ @"Auto-rotate", @"Landscape", @"Portrait" ]; }
static NSArray<NSString *> *CardSizeNames (void) { return @[ @"Medium", @"Small", @"Large" ]; }   // index = cardSize pref
static NSArray<NSString *> *SortNames (void) { return @[ @"Recently played", @"Name" ]; }
static NSArray<NSString *> *MaxTexNames (void) { return @[ @"Original", @"2048 px", @"1024 px" ]; }
static int MaxTexPx (void) { static const int px [] = { 0, 2048, 1024 }; NSInteger i = Pref (@"maxTex"); return px [MIN (2, MAX (0, i))]; }
static UIView *
Swatch (UIColor *c, CGFloat d)
{
	UIView *v = [[UIView alloc] initWithFrame: CGRectMake (0, 0, d, d)];
	v.backgroundColor = c;
	v.layer.cornerRadius = d / 2;
	v.layer.borderWidth = 1;
	v.layer.borderColor = Stroke ().CGColor;
	return v;
}
- (NSString *)tableView: (UITableView *)t titleForFooterInSection: (NSInteger)s
{
	s = [self sec: s];
	if (s == 0)
		return @"A game runs on the engine built for its exact Unity version when you have it, otherwise on its line's engine (2022.3.x games on the 2022.3 engine). One engine runs per session: switching engines means reopening ReForge.";
	if (s == 1)
		return _catalogNote;
	if (s == 2)
		return @"Converter (ForgeConvert.dll) and Touch layer (ForgeTouch) update automatically, or tap here to force a fresh download right away.";
	if (s == 3)
		return @"In-game controls have their own menu: the ☰ button while playing (layout editor, presets, trackpad mode, orientation, FPS cap).";
	NSString *build = NSBundle.mainBundle.infoDictionary [@"CFBundleShortVersionString"] ?: @"";
	return [NSString stringWithFormat: @"Engines come from the release “engines” of %@.\n\nReForge %@ · %@", Source (), build,
	                                   g_engine ? [NSString stringWithFormat: @"Unity %@ engine running", g_engine.ident] : @"no engine loaded yet"];
}
- (void)tableView: (UITableView *)t willDisplayHeaderView: (UIView *)v forSection: (NSInteger)s
{
	if (![v isKindOfClass: UITableViewHeaderFooterView.class])
		return;
	UILabel *l = ((UITableViewHeaderFooterView *) v).textLabel;
	l.font = Font (13, UIFontWeightBold);
	l.textColor = Dim ();
}
- (void)tableView: (UITableView *)t willDisplayFooterView: (UIView *)v forSection: (NSInteger)s
{
	if (![v isKindOfClass: UITableViewHeaderFooterView.class])
		return;
	UILabel *l = ((UITableViewHeaderFooterView *) v).textLabel;
	l.font = Font (12, UIFontWeightMedium);
	l.textColor = [Dim () colorWithAlphaComponent: 0.8];
}
- (NSInteger)tableView: (UITableView *)t numberOfRowsInSection: (NSInteger)s
{
	s = [self sec: s];
	if (s == 0)
		return _engines.count;
	if (s == 1)
		return [self downloadRows].count;
	if (s == 2)
		return 3;   // components: converter, touch layer, redownload all
	if (s == 3)
		return 5;   // appearance: theme, orientation, cards, sort, maxTex
	return 6;   // source: source, github token, openrouter key, ai model, zip, close
}
- (UITableViewCell *)cellWithIcon: (NSString *)icon tint: (UIColor *)tint
{
	UITableViewCell *c = [[UITableViewCell alloc] initWithStyle: UITableViewCellStyleSubtitle reuseIdentifier: nil];
	c.backgroundColor = Surface ();
	UIView *sel = [UIView new];
	sel.backgroundColor = Surface2 ();
	c.selectedBackgroundView = sel;
	c.textLabel.textColor = Ink ();
	c.textLabel.font = Font (16, UIFontWeightSemibold);
	c.detailTextLabel.textColor = Dim ();
	c.detailTextLabel.font = Font (12, UIFontWeightMedium);
	c.detailTextLabel.numberOfLines = 3;
	c.imageView.image = Sym (icon, 17, UIFontWeightSemibold);
	c.imageView.tintColor = tint;
	return c;
}
static RFChip *
Chip (NSString *t, UIColor *c)
{
	RFChip *k = [RFChip new];
	[k setText: t color: c];
	return k;
}
static NSString *EngineLabel (NSString *ident)
{
	return [ident hasPrefix: @"godot-"] ? [ident stringByReplacingOccurrencesOfString: @"godot-" withString: @"Godot "]
	                                    : [NSString stringWithFormat: @"Unity %@", ident];
}
- (UITableViewCell *)tableView: (UITableView *)t cellForRowAtIndexPath: (NSIndexPath *)ip
{
	NSInteger s = [self sec: ip.section];
	if (s == 0) {
		ForgeEngine *e = _engines [ip.row];
		BOOL running = g_engine && [g_engine.root isEqualToString: e.root];
		UITableViewCell *c = [self cellWithIcon: @"cpu.fill" tint: running ? Good () : Accent ()];
		c.textLabel.text = EngineLabel (e.ident);
		NSMutableString *d = [NSMutableString stringWithFormat: @"%@ · %@", e.unity, e.builtIn ? @"built in" : @"downloaded"];
		if (![e.ident isEqualToString: e.line])
			[d appendString: @" · exact-version engine"];
		if (e.accepts.count > 1 || ![e.accepts.firstObject isEqualToString: e.line])
			[d appendFormat: @"\nRuns games made with %@", [e.accepts componentsJoinedByString: @", "]];
		c.detailTextLabel.text = d;
		c.accessoryView = running ? Chip (@"RUNNING", Good ()) : Chip (@"INSTALLED", Dim ());
		return c;
	}
	if (s == 1 && [[self downloadRows] [ip.row] [@"header"] boolValue]) {
		NSDictionary *row = [self downloadRows] [ip.row];
		NSString *l = row [@"id"];
		NSMutableArray *need = [NSMutableArray new];
		NSUInteger have = 0;
		for (NSString *i in [self downloadLines])
			if ([(LineOf (i) ?: i) isEqualToString: l]) {
				[need addObjectsFromArray: [self installed: i] ? @[] : [self neededBy: i]];
				have += [self installed: i] ? 1 : 0;
			}
		BOOL open = [_expanded containsObject: l];
		UITableViewCell *c = [self cellWithIcon: open ? @"chevron.down.circle.fill" : @"chevron.right.circle.fill" tint: need.count ? Warn () : Accent ()];
		c.textLabel.text = EngineLabel (l);
		NSMutableString *d = [NSMutableString stringWithFormat: @"%@ engine%@", row [@"count"], [row [@"count"] integerValue] == 1 ? @"" : @"s"];
		if (have)
			[d appendFormat: @" · %lu installed", (unsigned long) have];
		[d appendString: open ? @" · tap to close" : @" · tap to see versions"];
		if (need.count)
			[d appendFormat: @"\nNeeded by %@", [need componentsJoinedByString: @", "]];
		c.detailTextLabel.text = d;
		if (need.count)
			c.detailTextLabel.textColor = Warn ();
		c.accessoryView = Chip ([row [@"count"] description], Dim ());
		return c;
	}
	if (s == 1) {
		NSDictionary *row = [self downloadRows] [ip.row];
		NSString *line = row [@"id"];
		NSDictionary *cat = [self catalogEntry: line];
		ForgeEngine *have = [self installed: line];
		NSNumber *p = ForgeDownloads.shared.progress [line];
		NSArray *need = [self neededBy: line];
		BOOL wanted = need.count && !have;
		UITableViewCell *c = [self cellWithIcon: p ? @"arrow.down.circle.fill" : have ? @"checkmark.circle.fill" : @"arrow.down.circle"
		                                   tint: wanted ? Warn () : have ? Good () : cat ? Accent () : Dim ()];
		BOOL lineEngine = [line isEqualToString: LineOf (line) ?: line] || !LineOf (line);
		c.textLabel.text = [row [@"child"] boolValue] && lineEngine ? [NSString stringWithFormat: @"%@ · newest patch", EngineLabel (line)]
		                                                                : EngineLabel (line);
		if ([row [@"child"] boolValue])
			c.indentationLevel = 2;
		NSMutableString *d = [NSMutableString new];
		if (lineEngine && cat)
			[d appendString: @"Runs every version of the line · "];
		else if (cat)
			[d appendString: @"Built for exactly this version · "];
		if (cat)
			[d appendFormat: @"%.0f MB", [cat [@"asset"] [@"size"] doubleValue] / 1048576.0];
		else
			[d appendString: @"Not published in the engine source yet"];
		if (have)
			[d appendString: have.builtIn ? @" · downloading replaces the built-in copy" : @" · installed"];
		if (wanted)
			[d appendFormat: @"\nNeeded by %@", [need componentsJoinedByString: @", "]];
		c.detailTextLabel.text = d;
		if (wanted)
			c.detailTextLabel.textColor = Warn ();
		if (p)
			c.accessoryView = Chip (p.doubleValue >= 1 ? @"INSTALLING" : [NSString stringWithFormat: @"%d%%", (int) (p.doubleValue * 100)], Accent ());
		else if (cat)
			c.accessoryView = Chip (have ? @"REINSTALL" : @"GET", have ? Dim () : Accent ());
		else
			c.textLabel.textColor = Dim ();
		if ([line isEqualToString: _highlightLine])
			c.backgroundColor = [Warn () colorWithAlphaComponent: 0.12];
		return c;
	}
	if (s == 2) {
		static NSString *const names [] = { @"Convert", @"Touch" };
		static NSString *const titles [] = { @"Converter (ForgeConvert)", @"Touch layer (ForgeTouch)", @"Redownload all components" };
		static NSString *const icons [] = { @"wrench.and.screwdriver.fill", @"hand.tap.fill", @"arrow.clockwise.circle.fill" };
		UITableViewCell *c = [self cellWithIcon: icons [ip.row] tint: Accent ()];
		c.textLabel.text = titles [ip.row];
		if (ip.row < 2) {
			NSString *comp = names [ip.row];
			NSString *st = _compStatus [comp];
			NSString *stamp = [NSString stringWithContentsOfFile: [[ForgeDir () stringByAppendingPathComponent: comp] stringByAppendingPathComponent: @"stamp.txt"] encoding: NSUTF8StringEncoding error: nil];
			c.detailTextLabel.text = st ?: (stamp.length ? [@"Installed: " stringByAppendingString: stamp] : @"Not downloaded yet");
			c.accessoryView = Chip (st && [st isEqualToString: @"Downloading…"] ? @"WAIT" : @"GET", Accent ());
		} else {
			c.detailTextLabel.text = @"Refresh engine list and force-redownload Converter + Touch layer";
			c.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
		}
		return c;
	}
	if (s == 3) {
		NSArray *rows = @[
			@[ @"paintpalette.fill", @"Theme", [NSString stringWithUTF8String: T ().name] ],
			@[ @"rectangle.landscape.rotate", @"Orientation", OrientationNames () [MIN (2, MAX (0, Pref (@"orientation")))] ],
			@[ @"square.grid.3x2.fill", @"Card size", CardSizeNames () [MIN (2, MAX (0, Pref (@"cardSize")))] ],
			@[ @"arrow.up.arrow.down", @"Sort library", SortNames () [MIN (1, MAX (0, Pref (@"sort")))] ],
			@[ @"photo.fill", @"Max texture size", MaxTexNames () [MIN (2, MAX (0, Pref (@"maxTex")))] ],
		];
		NSArray *r = rows [ip.row];
		UITableViewCell *c = [self cellWithIcon: r [0] tint: Accent ()];
		c.textLabel.text = r [1];
		c.detailTextLabel.text = r [2];
		if (ip.row == 0) {
			UIStackView *sw = [UIStackView new];
			sw.spacing = 4;
			for (int i = 0; i < kThemeCount; i++)
				[sw addArrangedSubview: Swatch (RGB (kThemes [i].accent, 1), i == ThemeIndex () ? 16 : 10)];
			sw.alignment = UIStackViewAlignmentCenter;
			sw.frame = CGRectMake (0, 0, kThemeCount * 14 + 6, 20);
			c.accessoryView = sw;
		} else
			c.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
		return c;
	}
	NSArray *rows = @[
		@[ @"shippingbox.fill", @"Engine source", Source () ],
		@[ @"key.fill", @"GitHub token", Token () ? @"Set: tap to change or clear" : @"Not set: needed when the source repo is private" ],
		@[ @"sparkles", @"OpenRouter API key", OpenRouterKey () ? @"Set: used for AI control layouts" : @"Optional: free key for AI control layouts" ],
		@[ @"cpu", @"AI controls model", OpenRouterModel () ],
		@[ @"folder.fill", @"Add engine zip from Files…", @"An engine-<line>.zip you downloaded yourself" ],
		@[ @"power", @"Close ReForge", @"To switch engines: then open ReForge again from TrollStore with JIT" ],
	];
	NSArray *r = rows [ip.row];
	UITableViewCell *c = [self cellWithIcon: r [0] tint: ip.row == 5 ? Bad () : Accent ()];
	c.textLabel.text = r [1];
	c.detailTextLabel.text = r [2];
	if (ip.row == 5)
		c.textLabel.textColor = Bad ();
	else
		c.accessoryType = UITableViewCellAccessoryDisclosureIndicator;
	return c;
}

- (void)redownloadComponent: (NSString *)comp mustHave: (NSString *)mustHave
{
	NSDictionary *asset = _compAssets [comp];
	if (!asset) {
		[self refreshCatalog];
		return;
	}
	if (!_compStatus)
		_compStatus = [NSMutableDictionary new];
	_compStatus [comp] = @"Downloading…";
	[_table reloadData];
	__weak ForgeLauncherVC *weakSelf = self;
	UpdateComponent (asset, ForgeDownloads.shared.session, comp, mustHave, YES, ^(NSString *err) {
		ForgeLauncherVC *strongSelf = weakSelf;
		if (!strongSelf) return;
		strongSelf.compStatus [comp] = err ? [@"Failed: " stringByAppendingString: err] : @"Updated just now";
		[strongSelf.table reloadData];
	});
}

- (void)tableView: (UITableView *)t didSelectRowAtIndexPath: (NSIndexPath *)ip
{
	[t deselectRowAtIndexPath: ip animated: YES];
	UIView *src = [t cellForRowAtIndexPath: ip];
	NSInteger s = [self sec: ip.section];
	if (s == 0) {
		ForgeEngine *e = _engines [ip.row];
		if (e.builtIn)
			return;
		UIAlertController *a = [UIAlertController alertControllerWithTitle: [NSString stringWithFormat: @"Unity %@ engine", e.ident] message: e.unity preferredStyle: UIAlertControllerStyleActionSheet];
		[a addAction: [UIAlertAction actionWithTitle: @"Delete engine" style: UIAlertActionStyleDestructive handler: ^(UIAlertAction *x) {
			if (g_engine && [g_engine.root isEqualToString: e.root]) {
				Alert (self, @"Engine in use", @"This engine is running. Close ReForge and open it again, then delete it.");
				return;
			}
			[NSFileManager.defaultManager removeItemAtPath: e.root error: nil];
			[self reload];
		}]];
		[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
		a.popoverPresentationController.sourceView = src;
		a.popoverPresentationController.sourceRect = src.bounds;
		[self presentViewController: a animated: YES completion: nil];
		return;
	}
	if (s == 1) {
		NSDictionary *row = [self downloadRows] [ip.row];
		NSString *line = row [@"id"];
		if ([row [@"header"] boolValue]) {
			if (!_expanded)
				_expanded = [NSMutableSet new];
			if ([_expanded containsObject: line])
				[_expanded removeObject: line];
			else
				[_expanded addObject: line];
			if (_highlightLine && [(LineOf (_highlightLine) ?: _highlightLine) isEqualToString: line])
				_highlightLine = nil;
			[t reloadSections: [NSIndexSet indexSetWithIndex: ip.section] withRowAnimation: UITableViewRowAnimationAutomatic];
			return;
		}
		NSDictionary *cat = [self catalogEntry: line];
		if (ForgeDownloads.shared.progress [line])
			return;
		if (!cat) {
			Alert (self, [NSString stringWithFormat: @"Unity %@ engine", line],
			       [NSString stringWithFormat: @"No Unity %@ engine is published in %@ yet. Tap Refresh after it has been built, or add an engine zip from Files (Settings).", line, Source ()]);
			return;
		}
		[ForgeDownloads.shared download: cat [@"asset"] line: line];
		return;
	}
	if (s == 2) {
		if (ip.row == 0) [self redownloadComponent: @"Convert" mustHave: @"ForgeConvert.dll"];
		else if (ip.row == 1) [self redownloadComponent: @"Touch" mustHave: @"ForgeTouch-ns21.dll"];
		else {
			[self refreshCatalog];
			[self redownloadComponent: @"Convert" mustHave: @"ForgeConvert.dll"];
			[self redownloadComponent: @"Touch" mustHave: @"ForgeTouch-ns21.dll"];
		}
		return;
	}
	if (s == 3) {
		[self appearanceRow: ip.row from: src];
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
	case 2: {
		UIAlertController *a = [UIAlertController alertControllerWithTitle: @"OpenRouter API key"
		    message: @"Optional key for AI-generated touch controls (stored only on this phone). Empty = clear (uses local fallback)."
		    preferredStyle: UIAlertControllerStyleAlert];
		[a addTextFieldWithConfigurationHandler: ^(UITextField *f) { f.placeholder = @"sk-or-v1-…"; f.secureTextEntry = YES; }];
		[a addAction: [UIAlertAction actionWithTitle: @"Save" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) {
			SetOpenRouterKey (a.textFields.firstObject.text ?: @"");
			[_table reloadData];
		}]];
		[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
		[self presentViewController: a animated: YES completion: nil];
		break;
	}
	case 3: {
		UIAlertController *a = [UIAlertController alertControllerWithTitle: @"AI controls model"
		    message: @"OpenRouter model ID (default: openrouter/free)"
		    preferredStyle: UIAlertControllerStyleAlert];
		[a addTextFieldWithConfigurationHandler: ^(UITextField *f) { f.text = OpenRouterModel (); f.autocapitalizationType = UITextAutocapitalizationTypeNone; f.autocorrectionType = UITextAutocorrectionTypeNo; }];
		[a addAction: [UIAlertAction actionWithTitle: @"Default" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) {
			[NSUserDefaults.standardUserDefaults removeObjectForKey: @"openRouterModel"];
			[_table reloadData];
		}]];
		[a addAction: [UIAlertAction actionWithTitle: @"Save" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) {
			NSString *v = [a.textFields.firstObject.text stringByTrimmingCharactersInSet: NSCharacterSet.whitespaceAndNewlineCharacterSet];
			if (v.length)
				[NSUserDefaults.standardUserDefaults setObject: v forKey: @"openRouterModel"];
			[_table reloadData];
		}]];
		[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
		[self presentViewController: a animated: YES completion: nil];
		break;
	}
	case 4:
		[self pickZip: YES];
		break;
	default:
		exit (0);
	}
}

// ---- appearance
- (void)pick: (NSString *)title options: (NSArray<NSString *> *)opts current: (NSInteger)cur from: (UIView *)src done: (void (^) (NSInteger))done
{
	UIAlertController *a = [UIAlertController alertControllerWithTitle: title message: nil preferredStyle: UIAlertControllerStyleActionSheet];
	for (NSUInteger i = 0; i < opts.count; i++)
		[a addAction: [UIAlertAction actionWithTitle: i == (NSUInteger) cur ? [@"✓  " stringByAppendingString: opts [i]] : opts [i]
		                                       style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) { done ((NSInteger) i); }]];
	[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
	a.view.tintColor = Accent ();
	a.popoverPresentationController.sourceView = src;
	a.popoverPresentationController.sourceRect = src.bounds;
	[self presentViewController: a animated: YES completion: nil];
}
- (void)appearanceRow: (NSInteger)row from: (UIView *)src
{
	__weak ForgeLauncherVC *me = self;
	switch (row) {
	case 0: {
		NSMutableArray *names = [NSMutableArray new];
		for (int i = 0; i < kThemeCount; i++)
			[names addObject: [NSString stringWithFormat: @"%s%s", kThemes [i].name, kThemes [i].light ? " (light)" : ""]];
		[self pick: @"Theme" options: names current: ThemeIndex () from: src done: ^(NSInteger i) {
			if (i == ThemeIndex ())
				return;
			SetPref (@"theme", i);
			[me.app rebuildUI: 2];   // every view takes its colors when it is made
		}];
		break;
	}
	case 1: {
		[self pick: @"Orientation" options: OrientationNames () current: Pref (@"orientation") from: src done: ^(NSInteger i) {
			SetPref (@"orientation", i);
			[me orientationChanged];
			[me reload];
		}];
		break;
	}
	case 2: {
		[self pick: @"Card size" options: CardSizeNames () current: Pref (@"cardSize") from: src done: ^(NSInteger i) {
			SetPref (@"cardSize", i);
			[me reload];
		}];
		break;
	}
	case 3: {
		[self pick: @"Sort library" options: SortNames () current: Pref (@"sort") from: src done: ^(NSInteger i) {
			SetPref (@"sort", i);
			[me reload];
		}];
		break;
	}
	default: {
		[self pick: @"Max texture size (on import)" options: MaxTexNames () current: Pref (@"maxTex") from: src done: ^(NSInteger i) {
			SetPref (@"maxTex", i);
			[me reload];
		}];
		break;
	}
	}
}

// ---- zips
- (void)pickZip: (BOOL)engine
{
	if (_busy)
		return;
	_pickMode = engine ? 1 : 0;
	NSArray<NSString *> *types = engine ? @[ @"public.zip-archive" ] : @[ @"public.zip-archive", @"public.data" ];
	UIDocumentPickerViewController *p = [[UIDocumentPickerViewController alloc] initWithDocumentTypes: types inMode: UIDocumentPickerModeImport];
	p.delegate = self;
	[self presentViewController: p animated: YES completion: nil];
}
- (void)documentPickerWasCancelled: (UIDocumentPickerViewController *)c
{
	_pickMode = 0;
	_iconGame = nil;
}
- (void)documentPicker: (UIDocumentPickerViewController *)c didPickDocumentsAtURLs: (NSArray<NSURL *> *)urls
{
	if (!urls.count)
		return;
	if (_pickMode == 2) {
		_pickMode = 0;
		[self setIcon: [UIImage imageWithContentsOfFile: urls.firstObject.path]];
		return;
	}
	if (_pickMode == 1)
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
		BOOL isGodot = [unity hasPrefix: @"godot-"];
		NSString *label = isGodot ? [line stringByReplacingOccurrencesOfString: @"godot-" withString: @"Godot "] : [NSString stringWithFormat: @"Unity %@", line];
		BOOL avail = [self catalogEntry: line] != nil;
		UIAlertController *a = [UIAlertController alertControllerWithTitle: [NSString stringWithFormat: @"%@ engine needed", label]
		    message: [NSString stringWithFormat: @"%@ was made with %@, and the %@ engine isn't installed yet.\n\n%@",
		                                         name, isGodot ? label : [NSString stringWithFormat: @"Unity %@", unity], label,
		                                         avail ? @"Download it in Engines, then tap the game again."
		                                               : @"It isn't in the engine source yet either. Open Engines to check or add one from Files."]
		    preferredStyle: UIAlertControllerStyleAlert];
		if (avail)
			[a addAction: [UIAlertAction actionWithTitle: @"Download engine" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) {
				[ForgeDownloads.shared download: [self catalogEntry: line] [@"asset"] line: line];
				[self showEngines: line];
			}]];
		[a addAction: [UIAlertAction actionWithTitle: @"Open Engines" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) { [self showEngines: line]; }]];
		[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
		[self presentViewController: a animated: YES completion: nil];
		return nil;
	}
	if (ForgeDownloads.shared.progress [e.ident]) {
		Alert (self, @"Engine is being installed", [NSString stringWithFormat: @"Wait for the Unity %@ engine download to finish.", e.ident]);
		return nil;
	}
	NSString *err = LoadEngine (e);
	if ([err isEqualToString: @"switch"]) {
		UIAlertController *a = [UIAlertController alertControllerWithTitle: @"Different engine"
		    message: [NSString stringWithFormat: @"ReForge is running the Unity %@ engine in this session; %@ needs Unity %@. Close ReForge, open it again from TrollStore with JIT, then %@ it.",
		                                         g_engine.ident, name, e.ident, what]
		    preferredStyle: UIAlertControllerStyleAlert];
		[a addAction: [UIAlertAction actionWithTitle: @"Close ReForge" style: UIAlertActionStyleDestructive handler: ^(UIAlertAction *x) { exit (0); }]];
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

- (void)runImportSteps: (NSArray<NSString *> *)args unzip: (NSString *)zip dataOnly: (BOOL)dataOnly deleteAfter: (BOOL)del engine: (ForgeEngine *)engine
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
			if ([zip.pathExtension.lowercaseString isEqualToString: @"pck"]) {
				progress_cb ("Preparing pack", 0);
				NSError *cpErr = nil;
				NSString *dst = [raw stringByAppendingPathComponent: zip.lastPathComponent];
				BOOL ok = [NSFileManager.defaultManager copyItemAtPath: zip toPath: dst error: &cpErr];
				if (del)
					[NSFileManager.defaultManager removeItemAtPath: zip error: nil];
				if (!ok) {
					result = [NSString stringWithFormat: @"Copy failed: %@", cpErr.localizedDescription ?: @"?"];
					[NSFileManager.defaultManager removeItemAtPath: staging error: nil];
				} else
					[cargs addObjectsFromArray: @[ @"--raw", raw, @"--staging", staging ]];
			} else {
				progress_cb ("Unpacking", 0);
				forge_import_log ("unzip %s", zip.lastPathComponent.UTF8String);
				char msg [256] = "";
				int zr = forge_unzip_ex (zip.fileSystemRepresentation, raw.fileSystemRepresentation, dataOnly ? 1 : 0, msg, sizeof (msg));
				forge_import_log ("unzip: %s", msg);
				if (del)
					[NSFileManager.defaultManager removeItemAtPath: zip error: nil];
				if (zr != 0) {
					result = [NSString stringWithFormat: @"Unzip failed: %s", msg];
					[NSFileManager.defaultManager removeItemAtPath: staging error: nil];
				} else
					[cargs addObjectsFromArray: @[ @"--raw", raw, @"--staging", staging ]];
			}
		}
		if (!result) {
			[cargs addObjectsFromArray: @[ @"--games", GamesDir (), @"--bundle", root, @"--docs", docs ]];
			int maxTex = MaxTexPx ();
			if (maxTex > 0)
				[cargs addObjectsFromArray: @[ @"--max-tex", [NSString stringWithFormat: @"%d", maxTex] ]];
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
	BOOL isGodot = NO;
	if (!unity) {
		char gver [64] = "";
		if (forge_zip_peek_godot (zip.fileSystemRepresentation, gver, sizeof (gver))) {
			isGodot = YES;
			forge_import_log ("import %s: Godot %s", zip.lastPathComponent.UTF8String, gver [0] ? gver : "(embedded)");
		} else {
			forge_import_log ("import %s: Unity ? (version not found in the zip)", zip.lastPathComponent.UTF8String);
		}
	} else {
		forge_import_log ("import %s: Unity %s", zip.lastPathComponent.UTF8String, unity.UTF8String);
	}
	ForgeEngine *e = isGodot
		? [self engineFor: nil name: zip.lastPathComponent.stringByDeletingPathExtension what: @"import"]
		: [self engineFor: unity name: zip.lastPathComponent.stringByDeletingPathExtension what: @"import"];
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
	[self runImportSteps: @[ @"import" ] unzip: zip dataOnly: !isGodot deleteAfter: del engine: e];
}
- (void)reconvert: (NSDictionary *)g
{
	forge_import_log_open (Docs ().fileSystemRepresentation);
	ForgeEngine *e = [self engineFor: g [@"unity"] name: g [@"name"] what: @"re-convert"];
	if (e)
		[self runImportSteps: @[ @"reconvert", g [@"dir"] ] unzip: nil dataOnly: YES deleteAfter: NO engine: e];
}
- (void)autoGenerateControls: (NSDictionary *)g
{
	NSString *layoutPath = GameLayoutPath (g [@"dir"]);
	if ([NSFileManager.defaultManager fileExistsAtPath: layoutPath]) {
		UIAlertController *a = [UIAlertController alertControllerWithTitle: @"Replace controls?"
		    message: [NSString stringWithFormat: @"%@ already has a saved touch layout. Replace it with an auto-generated one?", g [@"name"]]
		    preferredStyle: UIAlertControllerStyleAlert];
		[a addAction: [UIAlertAction actionWithTitle: @"Cancel" style: UIAlertActionStyleCancel handler: nil]];
		[a addAction: [UIAlertAction actionWithTitle: @"Replace" style: UIAlertActionStyleDefault handler: ^(UIAlertAction *x) { [self runAutoGenerateControls: g]; }]];
		[self presentViewController: a animated: YES completion: nil];
		return;
	}
	[self runAutoGenerateControls: g];
}
- (void)runAutoGenerateControls: (NSDictionary *)g
{
	NSString *gameDir = g [@"dir"];
	NSString *inputsPath = [gameDir stringByAppendingPathComponent: @"forge-inputs.json"];
	NSString *layoutPath = GameLayoutPath (gameDir);
	NSString *gameName = g [@"name"] ?: @"Game";

	UIAlertController *wait = [UIAlertController alertControllerWithTitle: @"Generating controls…"
	    message: OpenRouterKey () ? [NSString stringWithFormat: @"Scanning game inputs and asking %@…", OpenRouterModel ()] : @"Scanning game inputs…"
	    preferredStyle: UIAlertControllerStyleAlert];
	[self presentViewController: wait animated: YES completion: nil];

	void (^finishWithInputs)(NSDictionary *) = ^(NSDictionary *inputs) {
		if (!inputs) {
			dispatch_async (dispatch_get_main_queue (), ^{
				[wait dismissViewControllerAnimated: YES completion: ^{
					Alert (self, @"Scan failed", @"Could not inspect this game's assemblies. Try Re-convert first.");
				}];
			});
			return;
		}
		GenerateLayoutWithAI (gameName, inputs, ^(NSDictionary *layout, NSString *note) {
			[NSFileManager.defaultManager createDirectoryAtPath: layoutPath.stringByDeletingLastPathComponent withIntermediateDirectories: YES attributes: nil error: nil];
			NSData *jd = [NSJSONSerialization dataWithJSONObject: layout options: NSJSONWritingPrettyPrinted error: nil];
			BOOL ok = jd && [jd writeToFile: layoutPath atomically: YES];
			NSArray *ctrls = [layout [@"controls"] isKindOfClass: NSArray.class] ? layout [@"controls"] : @[];
			dispatch_async (dispatch_get_main_queue (), ^{
				[wait dismissViewControllerAnimated: YES completion: ^{
					if (!ok) {
						Alert (self, @"Save failed", @"Could not write forge-layout.json.");
						return;
					}
					NSMutableArray *labels = [NSMutableArray new];
					for (NSDictionary *c in ctrls) {
						NSString *lb = [c [@"label"] isKindOfClass: NSString.class] && [c [@"label"] length] ? c [@"label"] : c [@"type"];
						if (lb) [labels addObject: lb];
					}
					NSString *msg = [NSString stringWithFormat: @"%@\n\nCreated %lu controls (%@).\nOpen the in-game ☰ menu to tweak.",
					                 note, (unsigned long) ctrls.count, [labels componentsJoinedByString: @", "]];
					Alert (self, @"Controls ready", msg);
				}];
			});
		});
	};

	if ([NSFileManager.defaultManager fileExistsAtPath: inputsPath]) {
		NSData *d = [NSData dataWithContentsOfFile: inputsPath];
		NSDictionary *inputs = d ? [NSJSONSerialization JSONObjectWithData: d options: 0 error: nil] : nil;
		finishWithInputs ([inputs isKindOfClass: NSDictionary.class] ? inputs : nil);
		return;
	}

	ForgeEngine *engine = [self engineFor: g [@"unity"] name: gameName what: @"scan controls"];
	if (!engine) {
		[wait dismissViewControllerAnimated: YES completion: nil];
		return;
	}
	if (!g_boot || !g_convert || !g_boot ()) {
		[wait dismissViewControllerAnimated: YES completion: ^{
			Alert (self, @"Mono failed", @"Could not start Mono to scan assemblies.");
		}];
		return;
	}
	NSString *root = engine.root, *docs = Docs (), *games = GamesDir ();
	convert_fn convert = g_convert;
	dispatch_async (dispatch_get_global_queue (QOS_CLASS_USER_INITIATED, 0), ^{
		NSArray<NSString *> *cargs = @[ @"scan-inputs", gameDir, @"--games", games, @"--bundle", root, @"--docs", docs ];
		std::vector<const char *> av;
		for (NSString *s in cargs) av.push_back (s.UTF8String);
		int rc = convert ((int) av.size (), av.data ());
		NSDictionary *inputs = nil;
		if (rc == 0) {
			NSData *d = [NSData dataWithContentsOfFile: inputsPath];
			id parsed = d ? [NSJSONSerialization JSONObjectWithData: d options: 0 error: nil] : nil;
			if ([parsed isKindOfClass: NSDictionary.class]) inputs = parsed;
		}
		finishWithInputs (inputs);
	});
}
@end

// ------------------------------------------------------------------ unified overlay + hardware input
static void ForgeApplyGodotDisplay (NSString *orientation, NSString *screenFill);

static os_unfair_lock g_input_lock = OS_UNFAIR_LOCK_INIT;
static uint8_t g_hw_keys [512];
static uint8_t g_virt_keys [512];
static uint16_t g_tap_frames [512];
static float g_hw_mouse_dx = 0, g_hw_mouse_dy = 0, g_hw_scroll_x = 0, g_hw_scroll_y = 0;
static uint8_t g_hw_mouse_btn [3];
static float g_virt_mouse_dx = 0, g_virt_mouse_dy = 0, g_virt_scroll_x = 0, g_virt_scroll_y = 0;
static uint8_t g_virt_mouse_btn [3];
static float g_virt_ax = 0, g_virt_ay = 0;
static NSMutableSet<NSString *> *g_virt_buttons = nil;
static NSMutableString *g_typed_text = nil;
static int g_cursor_locked = 0;
static int g_quit_requested = 0;
static int g_fps_cap = 60;
static int g_screen_fill = 0;
static int g_overlay_active = 0;
static float g_look_sens = 1.0f;
static BOOL g_invert_y = NO;
static BOOL g_hw_started = NO;

static int
ForgeGCKeyToUnityKey (GCKeyCode code)
{
	if (code >= GCKeyCodeKeyA && code <= GCKeyCodeKeyZ)
		return 97 + (int) (code - GCKeyCodeKeyA);
	if (code >= GCKeyCodeOne && code <= GCKeyCodeNine)
		return 49 + (int) (code - GCKeyCodeOne);
	if (code == GCKeyCodeZero) return 48;
	if (code >= GCKeyCodeF1 && code <= GCKeyCodeF12)
		return 282 + (int) (code - GCKeyCodeF1);
	switch (code) {
		case GCKeyCodeReturnOrEnter: return 13;
		case GCKeyCodeEscape: return 27;
		case GCKeyCodeDeleteOrBackspace: return 8;
		case GCKeyCodeTab: return 9;
		case GCKeyCodeSpacebar: return 32;
		case GCKeyCodeMinus: return 45;
		case GCKeyCodeEqualSign: return 61;
		case GCKeyCodeOpenBracket: return 91;
		case GCKeyCodeCloseBracket: return 93;
		case GCKeyCodeBackslash: return 92;
		case GCKeyCodeSemicolon: return 59;
		case GCKeyCodeQuote: return 39;
		case GCKeyCodeGraveAccentAndTilde: return 96;
		case GCKeyCodeComma: return 44;
		case GCKeyCodePeriod: return 46;
		case GCKeyCodeSlash: return 47;
		case GCKeyCodeCapsLock: return 301;
		case GCKeyCodeUpArrow: return 273;
		case GCKeyCodeDownArrow: return 274;
		case GCKeyCodeRightArrow: return 275;
		case GCKeyCodeLeftArrow: return 276;
		case GCKeyCodeRightShift: return 303;
		case GCKeyCodeLeftShift: return 304;
		case GCKeyCodeRightControl: return 305;
		case GCKeyCodeLeftControl: return 306;
		case GCKeyCodeRightAlt: return 307;
		case GCKeyCodeLeftAlt: return 308;
		case GCKeyCodeLeftGUI: return 310;
		case GCKeyCodeRightGUI: return 309;
		default: return 0;
	}
}

static int
ForgeKeyCodeFromString (NSString *s)
{
	if (!s || !s.length) return 0;
	NSString *l = s.lowercaseString;
	if (l.length == 1) {
		unichar ch = [l characterAtIndex: 0];
		if (ch >= 'a' && ch <= 'z') return (int) ch;
		if (ch >= '0' && ch <= '9') return (int) ch;
	}
	if ([l hasPrefix: @"alpha"] && l.length == 6) {
		unichar ch = [l characterAtIndex: 5];
		if (ch >= '0' && ch <= '9') return (int) ch;
	}
	if ([l hasPrefix: @"f"] && l.length <= 3) {
		int n = [l substringFromIndex: 1].intValue;
		if (n >= 1 && n <= 12) return 281 + n;
	}
	if ([l isEqualToString: @"space"]) return 32;
	if ([l isEqualToString: @"escape"] || [l isEqualToString: @"esc"]) return 27;
	if ([l isEqualToString: @"return"] || [l isEqualToString: @"enter"]) return 13;
	if ([l isEqualToString: @"tab"]) return 9;
	if ([l isEqualToString: @"backspace"]) return 8;
	if ([l isEqualToString: @"leftshift"] || [l isEqualToString: @"shift"]) return 304;
	if ([l isEqualToString: @"rightshift"]) return 303;
	if ([l isEqualToString: @"leftcontrol"] || [l isEqualToString: @"leftctrl"] || [l isEqualToString: @"ctrl"]) return 306;
	if ([l isEqualToString: @"rightcontrol"] || [l isEqualToString: @"rightctrl"]) return 305;
	if ([l isEqualToString: @"leftalt"] || [l isEqualToString: @"alt"]) return 308;
	if ([l isEqualToString: @"rightalt"]) return 307;
	if ([l isEqualToString: @"uparrow"] || [l isEqualToString: @"up"]) return 273;
	if ([l isEqualToString: @"downarrow"] || [l isEqualToString: @"down"]) return 274;
	if ([l isEqualToString: @"rightarrow"] || [l isEqualToString: @"right"]) return 275;
	if ([l isEqualToString: @"leftarrow"] || [l isEqualToString: @"left"]) return 276;
	if ([l isEqualToString: @"mouse0"]) return 323;
	if ([l isEqualToString: @"mouse1"]) return 324;
	if ([l isEqualToString: @"mouse2"]) return 325;
	return 0;
}

static void
ForgeAttachKeyboard (GCKeyboard *kb)
{
	if (!kb || !kb.keyboardInput) return;
	kb.keyboardInput.keyChangedHandler = ^(GCKeyboardInput *keyboard, GCControllerButtonInput *key, GCKeyCode keyCode, BOOL pressed) {
		int uk = ForgeGCKeyToUnityKey (keyCode);
		if (uk > 0 && uk < 512) {
			os_unfair_lock_lock (&g_input_lock);
			g_hw_keys [uk] = pressed ? 1 : 0;
			os_unfair_lock_unlock (&g_input_lock);
		}
	};
}

static void
ForgeAttachMouse (GCMouse *mouse)
{
	if (!mouse || !mouse.mouseInput) return;
	GCMouseInput *mi = mouse.mouseInput;
	mi.mouseMovedHandler = ^(GCMouseInput *m, float deltaX, float deltaY) {
		os_unfair_lock_lock (&g_input_lock);
		g_hw_mouse_dx += deltaX;
		g_hw_mouse_dy += deltaY;
		os_unfair_lock_unlock (&g_input_lock);
	};
	mi.leftButton.pressedChangedHandler = ^(GCControllerButtonInput *b, float value, BOOL pressed) {
		os_unfair_lock_lock (&g_input_lock);
		g_hw_mouse_btn [0] = pressed ? 1 : 0;
		os_unfair_lock_unlock (&g_input_lock);
	};
	if (mi.rightButton) {
		mi.rightButton.pressedChangedHandler = ^(GCControllerButtonInput *b, float value, BOOL pressed) {
			os_unfair_lock_lock (&g_input_lock);
			g_hw_mouse_btn [1] = pressed ? 1 : 0;
			os_unfair_lock_unlock (&g_input_lock);
		};
	}
	if (mi.middleButton) {
		mi.middleButton.pressedChangedHandler = ^(GCControllerButtonInput *b, float value, BOOL pressed) {
			os_unfair_lock_lock (&g_input_lock);
			g_hw_mouse_btn [2] = pressed ? 1 : 0;
			os_unfair_lock_unlock (&g_input_lock);
		};
	}
	if (mi.scroll) {
		mi.scroll.valueChangedHandler = ^(GCControllerDirectionPad *dpad, float xValue, float yValue) {
			os_unfair_lock_lock (&g_input_lock);
			g_hw_scroll_x += xValue;
			g_hw_scroll_y += yValue;
			os_unfair_lock_unlock (&g_input_lock);
		};
	}
}

static void
ForgeStartHardwareInput (void)
{
	if (g_hw_started) return;
	g_hw_started = YES;
	if (!g_virt_buttons) g_virt_buttons = [NSMutableSet new];
	if (!g_typed_text) g_typed_text = [NSMutableString new];

	if (GCKeyboard.coalescedKeyboard) ForgeAttachKeyboard (GCKeyboard.coalescedKeyboard);
	for (GCMouse *m in GCMouse.mice) ForgeAttachMouse (m);

	NSNotificationCenter *nc = NSNotificationCenter.defaultCenter;
	[nc addObserverForName: GCKeyboardDidConnectNotification object: nil queue: NSOperationQueue.mainQueue usingBlock: ^(NSNotification *n) {
		ForgeAttachKeyboard ((GCKeyboard *) n.object);
	}];
	[nc addObserverForName: GCMouseDidConnectNotification object: nil queue: NSOperationQueue.mainQueue usingBlock: ^(NSNotification *n) {
		ForgeAttachMouse ((GCMouse *) n.object);
	}];
	[GCController startWirelessControllerDiscoveryWithCompletionHandler: ^{}];
}

extern "C" __attribute__((visibility("default"))) int
forge_overlay_active (void)
{
	return g_overlay_active;
}

extern "C" __attribute__((visibility("default"))) void
forge_set_cursor_locked (int locked)
{
	g_cursor_locked = locked ? 1 : 0;
}

extern "C" __attribute__((visibility("default"))) void
forge_input_poll (uint8_t *keys512, float *axes4, uint8_t *mouseBtns3, float *mouseDelta2, float *scroll2,
                  int *outFpsCap, int *outScreenFill, char *outTextBuf, int textBufLen, int *outQuit)
{
	os_unfair_lock_lock (&g_input_lock);
	if (keys512) {
		for (int i = 0; i < 512; i++) {
			uint8_t tap = 0;
			if (g_tap_frames [i] > 0) {
				g_tap_frames [i]--;
				tap = 1;
			}
			keys512 [i] = (g_hw_keys [i] || g_virt_keys [i] || tap) ? 1 : 0;
		}
	}
	float ax = g_virt_ax, ay = g_virt_ay, rx = 0, ry = 0;
	uint8_t mb0 = g_hw_mouse_btn [0] || g_virt_mouse_btn [0];
	uint8_t mb1 = g_hw_mouse_btn [1] || g_virt_mouse_btn [1];
	uint8_t mb2 = g_hw_mouse_btn [2] || g_virt_mouse_btn [2];
	float mdx = g_hw_mouse_dx + g_virt_mouse_dx;
	float mdy = g_hw_mouse_dy + g_virt_mouse_dy;
	g_hw_mouse_dx = g_hw_mouse_dy = g_virt_mouse_dx = g_virt_mouse_dy = 0;
	float sx = g_hw_scroll_x + g_virt_scroll_x;
	float sy = g_hw_scroll_y + g_virt_scroll_y;
	g_hw_scroll_x = g_hw_scroll_y = g_virt_scroll_x = g_virt_scroll_y = 0;

	GCController *ctrl = GCController.current ?: GCController.controllers.firstObject;
	GCExtendedGamepad *gp = ctrl.extendedGamepad;
	if (gp) {
		float lx = gp.leftThumbstick.xAxis.value;
		float ly = gp.leftThumbstick.yAxis.value;
		if (fabsf (lx) > 0.15f && fabsf (ax) < 0.01f) ax = lx;
		if (fabsf (ly) > 0.15f && fabsf (ay) < 0.01f) ay = ly;
		if (keys512) {
			if (lx > 0.35f || gp.dpad.right.isPressed) keys512 ['d'] = keys512 [275] = 1;
			if (lx < -0.35f || gp.dpad.left.isPressed) keys512 ['a'] = keys512 [276] = 1;
			if (ly > 0.35f || gp.dpad.up.isPressed) keys512 ['w'] = keys512 [273] = 1;
			if (ly < -0.35f || gp.dpad.down.isPressed) keys512 ['s'] = keys512 [274] = 1;
			if (gp.buttonA.isPressed) keys512 [32] = 1;
			if (gp.buttonB.isPressed) keys512 [27] = 1;
			if (gp.buttonX.isPressed) keys512 ['e'] = 1;
			if (gp.buttonY.isPressed) keys512 ['f'] = 1;
			if (gp.leftShoulder.isPressed) keys512 ['q'] = 1;
			if (gp.leftThumbstickButton.isPressed) keys512 [304] = 1;
			if (gp.buttonMenu.isPressed) keys512 [27] = 1;
		}
		rx = gp.rightThumbstick.xAxis.value;
		ry = gp.rightThumbstick.yAxis.value;
		if (fabsf (rx) > 0.15f) mdx += rx * 14.0f * g_look_sens;
		if (fabsf (ry) > 0.15f) mdy += ry * 14.0f * g_look_sens * (g_invert_y ? -1.0f : 1.0f);
		if (gp.rightShoulder.isPressed || gp.rightTrigger.value > 0.35f) mb0 = 1;
		if (gp.leftTrigger.value > 0.35f) mb1 = 1;
	}
	if (keys512) {
		if (keys512 [323]) mb0 = 1;
		if (keys512 [324]) mb1 = 1;
		if (keys512 [325]) mb2 = 1;
	}
	if (axes4) { axes4 [0] = ax; axes4 [1] = ay; axes4 [2] = rx; axes4 [3] = ry; }
	if (mouseBtns3) { mouseBtns3 [0] = mb0; mouseBtns3 [1] = mb1; mouseBtns3 [2] = mb2; }
	if (mouseDelta2) { mouseDelta2 [0] = mdx; mouseDelta2 [1] = mdy; }
	if (scroll2) { scroll2 [0] = sx; scroll2 [1] = sy; }
	if (outFpsCap) *outFpsCap = g_fps_cap;
	if (outScreenFill) *outScreenFill = g_screen_fill;
	if (outTextBuf && textBufLen > 0) {
		if (g_typed_text.length > 0) {
			strlcpy (outTextBuf, g_typed_text.UTF8String, (size_t) textBufLen);
			[g_typed_text setString: @""];
		} else {
			outTextBuf [0] = 0;
		}
	}
	if (outQuit) { *outQuit = g_quit_requested; g_quit_requested = 0; }
	os_unfair_lock_unlock (&g_input_lock);
}

extern "C" __attribute__((visibility("default"))) int
forge_poll_button_names (char *buf, int bufLen)
{
	if (!buf || bufLen <= 0) return 0;
	buf [0] = 0;
	os_unfair_lock_lock (&g_input_lock);
	NSMutableArray<NSString *> *names = [NSMutableArray arrayWithArray: g_virt_buttons.allObjects ?: @[]];
	GCController *ctrl = GCController.current ?: GCController.controllers.firstObject;
	GCExtendedGamepad *gp = ctrl.extendedGamepad;
	if (gp) {
		if (gp.buttonA.isPressed) [names addObject: @"Jump"];
		if (gp.buttonB.isPressed) [names addObject: @"Cancel"];
		if (gp.buttonX.isPressed) [names addObject: @"Use"];
		if (gp.rightShoulder.isPressed || gp.rightTrigger.value > 0.35f) [names addObject: @"Attack"];
	}
	NSString *joined = [names componentsJoinedByString: @","];
	strlcpy (buf, joined.UTF8String, (size_t) bufLen);
	int n = (int) joined.length;
	os_unfair_lock_unlock (&g_input_lock);
	return n;
}

@interface ForgeOverlayWindow : UIWindow
@end

@interface ForgeControlsView : UIView
@property (nonatomic, copy) NSArray<NSMutableDictionary *> * (^activeControlsBlock)(void);
@property (nonatomic, copy) BOOL (^isEditingBlock)(void);
@property (nonatomic, copy) BOOL (^isHiddenBlock)(void);
@property (nonatomic, copy) BOOL (^isMenuOpenBlock)(void);
@property (nonatomic, copy) CGFloat (^opacityBlock)(void);
@property (nonatomic, copy) NSInteger (^selectedIndexBlock)(void);
@property (nonatomic, copy) void (^onSelectIndex)(NSInteger idx);
@property (nonatomic, copy) void (^onLayoutChanged)(void);
@property (nonatomic, weak) UIView *menuButtonView;
@property (nonatomic, weak) UIView *menuPanelView;
@property (nonatomic, weak) UIView *editorBarView;
@end

@interface ForgeOverlayVC : UIViewController <UITextFieldDelegate>
@property (nonatomic, copy) NSString *gameDir;
@property (nonatomic, assign) BOOL isGodot;
@end

@implementation ForgeOverlayWindow
- (UIView *)hitTest: (CGPoint)point withEvent: (UIEvent *)event
{
	UIView *hit = [super hitTest: point withEvent: event];
	if (!hit || hit == self || hit == self.rootViewController.view)
		return nil;
	return hit;
}
@end

@implementation ForgeControlsView {
	NSMapTable<UITouch *, NSMutableDictionary *> *_activeTouches;
	NSMutableSet<NSNumber *> *_toggledControls;
	NSInteger _dragIdx;
	BOOL _resizing;
	CGPoint _dragStart;
	CGRect _origNorm;
	BOOL _snap;
}

- (instancetype)initWithFrame: (CGRect)frame
{
	if ((self = [super initWithFrame: frame])) {
		self.backgroundColor = UIColor.clearColor;
		self.multipleTouchEnabled = YES;
		_activeTouches = [NSMapTable strongToStrongObjectsMapTable];
		_toggledControls = [NSMutableSet new];
		_dragIdx = -1;
		_snap = YES;
	}
	return self;
}

- (CGRect)rectForControl: (NSDictionary *)c
{
	CGSize sz = self.bounds.size;
	CGFloat s = MIN (sz.width, sz.height);
	if (s <= 0) return CGRectZero;
	NSString *type = c [@"type"] ?: @"button";
	CGFloat x = [c [@"x"] doubleValue];
	CGFloat y = [c [@"y"] doubleValue];
	if ([type isEqualToString: @"look"]) {
		CGFloat w = [c [@"w"] doubleValue] ?: 0.5;
		CGFloat h = [c [@"h"] doubleValue] ?: 0.8;
		return CGRectMake (x * sz.width, y * sz.height, w * sz.width, h * sz.height);
	}
	CGFloat side = ([c [@"size"] doubleValue] ?: 0.14) * s;
	if ([type isEqualToString: @"wheel"]) {
		return CGRectMake (x * sz.width - side * 0.28, y * sz.height - side * 0.5, side * 0.56, side);
	}
	return CGRectMake (x * sz.width - side * 0.5, y * sz.height - side * 0.5, side, side);
}

- (NSInteger)hitControlAt: (CGPoint)pt
{
	NSArray *list = self.activeControlsBlock ? self.activeControlsBlock () : @[];
	BOOL editing = self.isEditingBlock && self.isEditingBlock ();
	for (NSInteger i = (NSInteger) list.count - 1; i >= 0; i--) {
		NSDictionary *c = list [i];
		if (!editing) {
			NSString *mode = c [@"mode"] ?: @"all";
			if ([mode isEqualToString: @"play"] && !g_cursor_locked) continue;
			if ([mode isEqualToString: @"menu"] && g_cursor_locked) continue;
		}
		CGRect r = [self rectForControl: c];
		if (CGRectContainsPoint (CGRectInset (r, -6, -6), pt))
			return i;
	}
	return -1;
}

- (UIView *)hitTest: (CGPoint)point withEvent: (UIEvent *)event
{
	if (self.menuPanelView && !self.menuPanelView.hidden && CGRectContainsPoint (self.menuPanelView.frame, point))
		return [super hitTest: point withEvent: event];
	if (self.editorBarView && !self.editorBarView.hidden && CGRectContainsPoint (self.editorBarView.frame, point))
		return [super hitTest: point withEvent: event];
	if (self.menuButtonView && CGRectContainsPoint (CGRectInset (self.menuButtonView.frame, -8, -8), point))
		return self.menuButtonView;
	if (self.isMenuOpenBlock && self.isMenuOpenBlock ())
		return self;
	BOOL editing = self.isEditingBlock && self.isEditingBlock ();
	if (!editing && self.isHiddenBlock && self.isHiddenBlock ())
		return nil;
	if (editing)
		return self;
	if ([self hitControlAt: point] >= 0)
		return self;
	return nil;
}

- (void)applyKeyString: (NSString *)ks held: (BOOL)held
{
	if (!ks.length) return;
	for (NSString *part in [ks componentsSeparatedByString: @"+"]) {
		int uk = ForgeKeyCodeFromString (part);
		if (uk > 0 && uk < 512)
			g_virt_keys [uk] = held ? 1 : 0;
	}
}

- (void)syncControlsState
{
	os_unfair_lock_lock (&g_input_lock);
	memset (g_virt_keys, 0, sizeof (g_virt_keys));
	memset (g_virt_mouse_btn, 0, sizeof (g_virt_mouse_btn));
	g_virt_ax = 0;
	g_virt_ay = 0;
	[g_virt_buttons removeAllObjects];

	NSArray *list = self.activeControlsBlock ? self.activeControlsBlock () : @[];
	for (NSNumber *tIdx in _toggledControls) {
		NSInteger idx = tIdx.integerValue;
		if (idx >= 0 && idx < (NSInteger) list.count) {
			NSDictionary *c = list [idx];
			[self applyKeyString: c [@"key"] held: YES];
			NSString *lbl = c [@"label"];
			if (lbl.length) [g_virt_buttons addObject: lbl];
		}
	}

	for (UITouch *t in _activeTouches) {
		NSDictionary *info = [_activeTouches objectForKey: t];
		NSInteger idx = [info [@"idx"] integerValue];
		if (idx < 0 || idx >= (NSInteger) list.count) continue;
		NSDictionary *c = list [idx];
		NSString *type = c [@"type"] ?: @"button";
		if ([type isEqualToString: @"button"]) {
			[self applyKeyString: c [@"key"] held: YES];
			NSString *lbl = c [@"label"];
			if (lbl.length) [g_virt_buttons addObject: lbl];
		} else if ([type isEqualToString: @"stick"] || [type isEqualToString: @"dpad"]) {
			CGFloat vx = [info [@"vx"] doubleValue];
			CGFloat vy = [info [@"vy"] doubleValue];
			if ([type isEqualToString: @"stick"]) {
				g_virt_ax = (float) vx;
				g_virt_ay = (float) (-vy);
			}
			if (vy < -0.3) [self applyKeyString: (c [@"up"] ?: @"W") held: YES];
			if (vy > 0.3) [self applyKeyString: (c [@"down"] ?: @"S") held: YES];
			if (vx < -0.3) [self applyKeyString: (c [@"left"] ?: @"A") held: YES];
			if (vx > 0.3) [self applyKeyString: (c [@"right"] ?: @"D") held: YES];
			if ([type isEqualToString: @"stick"] && hypot (vx, vy) > 0.85)
				[self applyKeyString: c [@"edgeKey"] held: YES];
		}
	}
	os_unfair_lock_unlock (&g_input_lock);
	[self setNeedsDisplay];
}

- (void)touchesBegan: (NSSet<UITouch *> *)touches withEvent: (UIEvent *)event
{
	BOOL editing = self.isEditingBlock && self.isEditingBlock ();
	NSArray *list = self.activeControlsBlock ? self.activeControlsBlock () : @[];
	for (UITouch *t in touches) {
		CGPoint pt = [t locationInView: self];
		NSInteger idx = [self hitControlAt: pt];
		if (editing) {
			_dragIdx = idx;
			if (self.onSelectIndex) self.onSelectIndex (idx);
			if (idx >= 0) {
				NSDictionary *c = list [idx];
				CGRect r = [self rectForControl: c];
				CGPoint corner = CGPointMake (CGRectGetMaxX (r), CGRectGetMaxY (r));
				_resizing = hypot (pt.x - corner.x, pt.y - corner.y) < 26;
				_dragStart = pt;
				_origNorm = CGRectMake ([c [@"x"] doubleValue], [c [@"y"] doubleValue],
				                        [c [@"size"] doubleValue] ?: 0.14, 0);
			}
			[self setNeedsDisplay];
			return;
		}
		if (idx < 0) continue;
		NSDictionary *c = list [idx];
		NSString *type = c [@"type"] ?: @"button";
		if ([type isEqualToString: @"button"] && [c [@"toggle"] boolValue]) {
			NSNumber *key = @(idx);
			if ([_toggledControls containsObject: key]) [_toggledControls removeObject: key];
			else [_toggledControls addObject: key];
		}
		NSMutableDictionary *info = [@{ @"idx": @(idx), @"origin": [NSValue valueWithCGPoint: pt], @"last": [NSValue valueWithCGPoint: pt], @"vx": @0, @"vy": @0 } mutableCopy];
		[_activeTouches setObject: info forKey: t];
	}
	[self syncControlsState];
}

- (void)touchesMoved: (NSSet<UITouch *> *)touches withEvent: (UIEvent *)event
{
	BOOL editing = self.isEditingBlock && self.isEditingBlock ();
	NSArray<NSMutableDictionary *> *list = self.activeControlsBlock ? self.activeControlsBlock () : @[];
	if (editing && _dragIdx >= 0 && _dragIdx < (NSInteger) list.count) {
		UITouch *t = touches.anyObject;
		CGPoint pt = [t locationInView: self];
		CGSize sz = self.bounds.size;
		CGFloat s = MIN (sz.width, sz.height);
		NSMutableDictionary *c = list [_dragIdx];
		if (_resizing && s > 0) {
			CGFloat d = MAX (pt.x - _dragStart.x, pt.y - _dragStart.y) / s;
			CGFloat ns = MAX (0.07, MIN (0.45, _origNorm.size.width + d));
			c [@"size"] = @(ns);
		} else if (sz.width > 0 && sz.height > 0) {
			CGFloat nx = MAX (0.04, MIN (0.96, _origNorm.origin.x + (pt.x - _dragStart.x) / sz.width));
			CGFloat ny = MAX (0.04, MIN (0.96, _origNorm.origin.y + (pt.y - _dragStart.y) / sz.height));
			if (_snap) {
				nx = round (nx * 40.0) / 40.0;
				ny = round (ny * 40.0) / 40.0;
			}
			c [@"x"] = @(nx);
			c [@"y"] = @(ny);
		}
		if (self.onLayoutChanged) self.onLayoutChanged ();
		[self setNeedsDisplay];
		return;
	}

	for (UITouch *t in touches) {
		NSMutableDictionary *info = [_activeTouches objectForKey: t];
		if (!info) continue;
		NSInteger idx = [info [@"idx"] integerValue];
		if (idx < 0 || idx >= (NSInteger) list.count) continue;
		NSDictionary *c = list [idx];
		NSString *type = c [@"type"] ?: @"button";
		CGPoint pt = [t locationInView: self];
		CGPoint last = [info [@"last"] CGPointValue];
		info [@"last"] = [NSValue valueWithCGPoint: pt];
		if ([type isEqualToString: @"look"]) {
			os_unfair_lock_lock (&g_input_lock);
			g_virt_mouse_dx += (float) ((pt.x - last.x) * g_look_sens);
			g_virt_mouse_dy += (float) ((last.y - pt.y) * g_look_sens * (g_invert_y ? -1.0f : 1.0f));
			os_unfair_lock_unlock (&g_input_lock);
		} else if ([type isEqualToString: @"wheel"]) {
			os_unfair_lock_lock (&g_input_lock);
			g_virt_scroll_y += (float) ((last.y - pt.y) * 0.08f);
			os_unfair_lock_unlock (&g_input_lock);
		} else if ([type isEqualToString: @"stick"] || [type isEqualToString: @"dpad"]) {
			CGRect r = [self rectForControl: c];
			CGPoint center = [c [@"floating"] boolValue] && [type isEqualToString: @"stick"]
			               ? [info [@"origin"] CGPointValue]
			               : CGPointMake (CGRectGetMidX (r), CGRectGetMidY (r));
			CGFloat rad = MAX (20.0, r.size.width * 0.42);
			CGFloat dx = (pt.x - center.x) / rad;
			CGFloat dy = (pt.y - center.y) / rad;
			CGFloat mag = hypot (dx, dy);
			if (mag > 1.0) { dx /= mag; dy /= mag; }
			info [@"vx"] = @(dx);
			info [@"vy"] = @(dy);
		}
	}
	[self syncControlsState];
}

- (void)touchesEnded: (NSSet<UITouch *> *)touches withEvent: (UIEvent *)event
{
	_dragIdx = -1;
	for (UITouch *t in touches) [_activeTouches removeObjectForKey: t];
	[self syncControlsState];
}

- (void)touchesCancelled: (NSSet<UITouch *> *)touches withEvent: (UIEvent *)event
{
	_dragIdx = -1;
	for (UITouch *t in touches) [_activeTouches removeObjectForKey: t];
	[self syncControlsState];
}

- (void)drawRect: (CGRect)rect
{
	BOOL editing = self.isEditingBlock && self.isEditingBlock ();
	if (!editing && self.isHiddenBlock && self.isHiddenBlock ()) return;
	NSArray *list = self.activeControlsBlock ? self.activeControlsBlock () : @[];
	CGFloat op = self.opacityBlock ? self.opacityBlock () : 0.5;
	if (editing) op = MAX (op, 0.75);
	NSInteger sel = self.selectedIndexBlock ? self.selectedIndexBlock () : -1;
	CGContextRef ctx = UIGraphicsGetCurrentContext ();

	for (NSInteger i = 0; i < (NSInteger) list.count; i++) {
		NSDictionary *c = list [i];
		NSString *type = c [@"type"] ?: @"button";
		if (!editing) {
			NSString *mode = c [@"mode"] ?: @"all";
			if ([mode isEqualToString: @"play"] && !g_cursor_locked) continue;
			if ([mode isEqualToString: @"menu"] && g_cursor_locked) continue;
			if ([type isEqualToString: @"look"]) continue;
		}
		CGRect r = [self rectForControl: c];
		BOOL active = [_toggledControls containsObject: @(i)];
		for (UITouch *t in _activeTouches) {
			if ([[_activeTouches objectForKey: t] [@"idx"] integerValue] == i) { active = YES; break; }
		}
		UIColor *stroke = (editing && i == sel) ? Accent () : [UIColor colorWithWhite: 1 alpha: op * (active ? 0.95 : 0.6)];
		UIColor *fill = [UIColor colorWithWhite: active ? 0.95 : 0.08 alpha: op * (active ? 0.42 : 0.48)];
		CGContextSetStrokeColorWithColor (ctx, stroke.CGColor);
		CGContextSetFillColorWithColor (ctx, fill.CGColor);
		CGContextSetLineWidth (ctx, (editing && i == sel) ? 2.5 : 1.5);

		if ([type isEqualToString: @"look"]) {
			CGFloat dash [] = { 6, 4 };
			CGContextSetLineDash (ctx, 0, dash, 2);
			CGContextStrokeRect (ctx, r);
			CGContextSetLineDash (ctx, 0, NULL, 0);
		} else if ([type isEqualToString: @"wheel"]) {
			UIBezierPath *p = [UIBezierPath bezierPathWithRoundedRect: r cornerRadius: r.size.width * 0.4];
			[fill setFill]; [p fill];
			[stroke setStroke]; [p stroke];
		} else {
			CGContextFillEllipseInRect (ctx, r);
			CGContextStrokeEllipseInRect (ctx, r);
			if ([type isEqualToString: @"stick"]) {
				CGFloat vx = 0, vy = 0;
				for (UITouch *t in _activeTouches) {
					NSDictionary *info = [_activeTouches objectForKey: t];
					if ([info [@"idx"] integerValue] == i) { vx = [info [@"vx"] doubleValue]; vy = [info [@"vy"] doubleValue]; break; }
				}
				CGFloat kr = r.size.width * 0.22;
				CGRect knob = CGRectMake (CGRectGetMidX (r) + vx * r.size.width * 0.28 - kr,
				                          CGRectGetMidY (r) + vy * r.size.height * 0.28 - kr, kr * 2, kr * 2);
				[[UIColor colorWithWhite: 1 alpha: op * 0.85] setFill];
				CGContextFillEllipseInRect (ctx, knob);
			}
		}

		NSString *lbl = ([c [@"label"] length] ? c [@"label"] : ([type isEqualToString: @"button"] ? (c [@"key"] ?: @"") : type.uppercaseString));
		if (lbl.length && ![type isEqualToString: @"stick"]) {
			NSDictionary *attrs = @{ NSFontAttributeName: Font (MAX (11, MIN (16, r.size.height * 0.24)), UIFontWeightSemibold),
			                         NSForegroundColorAttributeName: [UIColor colorWithWhite: 1 alpha: MIN (1.0, op + 0.35)] };
			CGSize ts = [lbl sizeWithAttributes: attrs];
			[lbl drawAtPoint: CGPointMake (CGRectGetMidX (r) - ts.width * 0.5, CGRectGetMidY (r) - ts.height * 0.5) withAttributes: attrs];
		}
		if (editing && i == sel && ![type isEqualToString: @"look"]) {
			CGRect h = CGRectMake (CGRectGetMaxX (r) - 10, CGRectGetMaxY (r) - 10, 14, 14);
			[Accent () setFill];
			CGContextFillEllipseInRect (ctx, h);
		}
	}
}
@end

@implementation ForgeOverlayVC {
	NSMutableDictionary *_layout;
	NSMutableArray<NSMutableDictionary *> *_controls;
	NSMutableArray<NSMutableDictionary *> *_portraitControls;
	ForgeControlsView *_controlsView;
	UIButton *_menuBtn;
	UIView *_menuPanel;
	UIView *_editorBar;
	UILabel *_fpsLabel;
	UITextField *_kbField;
	CADisplayLink *_displayLink;
	CFTimeInterval _fpsLast;
	int _fpsFrames;
	BOOL _menuOpen;
	BOOL _editing;
	NSInteger _menuTab;
	NSInteger _selectedIdx;
	NSTimeInterval _quitArmedAt;
	UIStackView *_tabContent;
	NSArray<UIButton *> *_tabButtons;
}

- (NSString *)layoutPath
{
	NSString *saves = [[ForgeDir () stringByAppendingPathComponent: @"Saves"] stringByAppendingPathComponent: self.gameDir.lastPathComponent];
	[NSFileManager.defaultManager createDirectoryAtPath: saves withIntermediateDirectories: YES attributes: nil error: nil];
	return [saves stringByAppendingPathComponent: @"forge-layout.json"];
}

- (void)loadLayout
{
	NSData *d = [NSData dataWithContentsOfFile: [self layoutPath]];
	NSDictionary *j = d ? [NSJSONSerialization JSONObjectWithData: d options: 0 error: nil] : nil;
	_layout = [j isKindOfClass: NSDictionary.class] ? [j mutableCopy] : [NSMutableDictionary new];
	if (!_layout [@"opacity"]) _layout [@"opacity"] = @0.5;
	if (!_layout [@"lookSensitivity"]) _layout [@"lookSensitivity"] = @1.0;
	if (!_layout [@"fpsCap"]) _layout [@"fpsCap"] = @60;
	if (!_layout [@"pointer"]) _layout [@"pointer"] = @"direct";
	if (!_layout [@"pointerSpeed"]) _layout [@"pointerSpeed"] = @1.6;
	if (!_layout [@"orientation"]) _layout [@"orientation"] = @"landscape";
	if (!_layout [@"screenFill"]) _layout [@"screenFill"] = @"native";
	_controls = [NSMutableArray new];
	for (id item in (_layout [@"controls"] ?: @[]))
		if ([item isKindOfClass: NSDictionary.class]) [_controls addObject: [item mutableCopy]];
	_portraitControls = [NSMutableArray new];
	for (id item in (_layout [@"portraitControls"] ?: @[]))
		if ([item isKindOfClass: NSDictionary.class]) [_portraitControls addObject: [item mutableCopy]];

	g_look_sens = [_layout [@"lookSensitivity"] floatValue] ?: 1.0f;
	g_invert_y = [_layout [@"invertY"] boolValue];
	g_fps_cap = [_layout [@"fpsCap"] intValue];
	NSString *sf = _layout [@"screenFill"] ?: @"native";
	g_screen_fill = [sf isEqualToString: @"16:9"] ? 1 : [sf isEqualToString: @"fill"] ? 2 : [sf isEqualToString: @"fullrect"] ? 3 : 0;
}

- (void)saveLayout
{
	_layout [@"version"] = @2;
	_layout [@"controls"] = _controls;
	_layout [@"portraitControls"] = _portraitControls;
	NSData *d = [NSJSONSerialization dataWithJSONObject: _layout options: NSJSONWritingPrettyPrinted error: nil];
	if (d) [d writeToFile: [self layoutPath] atomically: YES];
}

- (NSMutableArray<NSMutableDictionary *> *)activeControls
{
	BOOL portrait = self.view.bounds.size.height > self.view.bounds.size.width;
	return (portrait && _portraitControls.count > 0) ? _portraitControls : _controls;
}

- (void)viewDidLoad
{
	[super viewDidLoad];
	[self loadLayout];
	self.view.backgroundColor = UIColor.clearColor;
	_selectedIdx = -1;

	__weak typeof(self) ws = self;
	_controlsView = [[ForgeControlsView alloc] initWithFrame: self.view.bounds];
	_controlsView.autoresizingMask = UIViewAutoresizingFlexibleWidth | UIViewAutoresizingFlexibleHeight;
	_controlsView.activeControlsBlock = ^{ return [ws activeControls]; };
	_controlsView.isEditingBlock = ^{ return ws ? ws->_editing : NO; };
	_controlsView.isHiddenBlock = ^{ return ws ? [ws->_layout [@"hidden"] boolValue] : NO; };
	_controlsView.isMenuOpenBlock = ^{ return ws ? ws->_menuOpen : NO; };
	_controlsView.opacityBlock = ^{ return ws ? (CGFloat) [ws->_layout [@"opacity"] doubleValue] : 0.5; };
	_controlsView.selectedIndexBlock = ^{ return ws ? ws->_selectedIdx : -1; };
	_controlsView.onSelectIndex = ^(NSInteger idx) { if (ws) ws->_selectedIdx = idx; };
	_controlsView.onLayoutChanged = ^{};
	[self.view addSubview: _controlsView];

	_menuBtn = [UIButton buttonWithType: UIButtonTypeSystem];
	_menuBtn.backgroundColor = [UIColor colorWithWhite: 0.08 alpha: 0.72];
	_menuBtn.tintColor = UIColor.whiteColor;
	_menuBtn.layer.cornerRadius = 12;
	_menuBtn.layer.borderWidth = 1;
	_menuBtn.layer.borderColor = [UIColor colorWithWhite: 1 alpha: 0.2].CGColor;
	[_menuBtn setImage: Sym (@"line.3.horizontal", 18, UIFontWeightSemibold) forState: UIControlStateNormal];
	[_menuBtn addTarget: self action: @selector(onMenuBtnTap) forControlEvents: UIControlEventTouchUpInside];
	[self.view addSubview: _menuBtn];
	_controlsView.menuButtonView = _menuBtn;

	_fpsLabel = [UILabel new];
	_fpsLabel.font = Font (12, UIFontWeightBold);
	_fpsLabel.textColor = Accent ();
	_fpsLabel.backgroundColor = [UIColor colorWithWhite: 0 alpha: 0.55];
	_fpsLabel.textAlignment = NSTextAlignmentCenter;
	_fpsLabel.layer.cornerRadius = 6;
	_fpsLabel.clipsToBounds = YES;
	_fpsLabel.hidden = ![_layout [@"showFps"] boolValue];
	[self.view addSubview: _fpsLabel];

	_kbField = [[UITextField alloc] initWithFrame: CGRectMake (-100, -100, 10, 10)];
	_kbField.delegate = self;
	_kbField.autocorrectionType = UITextAutocorrectionTypeNo;
	_kbField.autocapitalizationType = UITextAutocapitalizationTypeNone;
	[self.view addSubview: _kbField];

	[self buildMenuPanel];
	[self buildEditorBar];

	_displayLink = [CADisplayLink displayLinkWithTarget: self selector: @selector(onTick:)];
	[_displayLink addToRunLoop: NSRunLoop.mainRunLoop forMode: NSRunLoopCommonModes];
}

- (void)onTick: (CADisplayLink *)dl
{
	if (_fpsLast == 0) _fpsLast = dl.timestamp;
	_fpsFrames++;
	CFTimeInterval dt = dl.timestamp - _fpsLast;
	if (dt >= 0.5) {
		int fps = (int) round (_fpsFrames / dt);
		_fpsLabel.text = [NSString stringWithFormat: @"%d FPS", fps];
		_fpsFrames = 0;
		_fpsLast = dl.timestamp;
	}
}

- (void)viewDidLayoutSubviews
{
	[super viewDidLayoutSubviews];
	UIEdgeInsets sa = self.view.safeAreaInsets;
	CGSize sz = self.view.bounds.size;
	BOOL leftCorner = [_layout [@"menuCorner"] intValue] == 1;
	CGFloat bx = leftCorner ? MAX (12, sa.left + 8) : (sz.width - MAX (12, sa.right + 8) - 44);
	CGFloat by = MAX (12, sa.top + 8);
	_menuBtn.frame = CGRectMake (bx, by, 44, 44);
	_fpsLabel.frame = CGRectMake (leftCorner ? bx + 52 : bx - 72, by + 10, 64, 24);

	CGFloat pw = MIN (440, sz.width - 28);
	CGFloat ph = MIN (370, sz.height - 28);
	_menuPanel.frame = CGRectMake ((sz.width - pw) * 0.5, (sz.height - ph) * 0.5, pw, ph);
	_editorBar.frame = CGRectMake (12, by, sz.width - 72, 44);
}

- (void)buildMenuPanel
{
	_menuPanel = [UIView new];
	_menuPanel.hidden = YES;
	_menuPanel.backgroundColor = [UIColor colorWithWhite: 0.08 alpha: 0.92];
	_menuPanel.layer.cornerRadius = 18;
	_menuPanel.layer.borderWidth = 1;
	_menuPanel.layer.borderColor = [UIColor colorWithWhite: 1 alpha: 0.16].CGColor;
	[self.view addSubview: _menuPanel];
	_controlsView.menuPanelView = _menuPanel;

	UIStackView *root = [UIStackView new];
	root.axis = UILayoutConstraintAxisVertical;
	root.spacing = 10;
	root.translatesAutoresizingMaskIntoConstraints = NO;
	[_menuPanel addSubview: root];
	[NSLayoutConstraint activateConstraints: @[
		[root.topAnchor constraintEqualToAnchor: _menuPanel.topAnchor constant: 14],
		[root.bottomAnchor constraintEqualToAnchor: _menuPanel.bottomAnchor constant: -14],
		[root.leadingAnchor constraintEqualToAnchor: _menuPanel.leadingAnchor constant: 16],
		[root.trailingAnchor constraintEqualToAnchor: _menuPanel.trailingAnchor constant: -16],
	]];

	UIStackView *hdr = [UIStackView new];
	hdr.axis = UILayoutConstraintAxisHorizontal;
	hdr.spacing = 6;
	UILabel *title = [UILabel new];
	title.text = @"ReForge";
	title.font = Font (18, UIFontWeightBold);
	title.textColor = Accent ();
	[hdr addArrangedSubview: title];
	UIView *sp = [UIView new];
	[sp setContentHuggingPriority: UILayoutPriorityDefaultLow forAxis: UILayoutConstraintAxisHorizontal];
	[hdr addArrangedSubview: sp];

	NSMutableArray *tbtns = [NSMutableArray new];
	NSArray *tnames = @[ @"Controls", @"Display", @"Game" ];
	for (NSInteger i = 0; i < 3; i++) {
		UIButton *tb = [UIButton buttonWithType: UIButtonTypeSystem];
		tb.tag = i;
		[tb setTitle: tnames [i] forState: UIControlStateNormal];
		tb.titleLabel.font = Font (13, UIFontWeightSemibold);
		tb.layer.cornerRadius = 8;
		tb.contentEdgeInsets = UIEdgeInsetsMake (6, 10, 6, 10);
		[tb addTarget: self action: @selector(onTabTap:) forControlEvents: UIControlEventTouchUpInside];
		[hdr addArrangedSubview: tb];
		[tbtns addObject: tb];
	}
	_tabButtons = tbtns;

	UIButton *xb = [UIButton buttonWithType: UIButtonTypeSystem];
	[xb setTitle: @"✕" forState: UIControlStateNormal];
	xb.tintColor = UIColor.whiteColor;
	xb.titleLabel.font = Font (15, UIFontWeightBold);
	[xb addTarget: self action: @selector(onMenuBtnTap) forControlEvents: UIControlEventTouchUpInside];
	[hdr addArrangedSubview: xb];
	[root addArrangedSubview: hdr];

	UIScrollView *scroll = [UIScrollView new];
	[root addArrangedSubview: scroll];
	_tabContent = [UIStackView new];
	_tabContent.axis = UILayoutConstraintAxisVertical;
	_tabContent.spacing = 10;
	_tabContent.translatesAutoresizingMaskIntoConstraints = NO;
	[scroll addSubview: _tabContent];
	[NSLayoutConstraint activateConstraints: @[
		[_tabContent.topAnchor constraintEqualToAnchor: scroll.topAnchor],
		[_tabContent.bottomAnchor constraintEqualToAnchor: scroll.bottomAnchor],
		[_tabContent.leadingAnchor constraintEqualToAnchor: scroll.leadingAnchor],
		[_tabContent.trailingAnchor constraintEqualToAnchor: scroll.trailingAnchor],
		[_tabContent.widthAnchor constraintEqualToAnchor: scroll.widthAnchor],
	]];
	[self refreshMenu];
}

- (void)buildEditorBar
{
	_editorBar = [UIView new];
	_editorBar.hidden = YES;
	_editorBar.backgroundColor = [UIColor colorWithWhite: 0.08 alpha: 0.9];
	_editorBar.layer.cornerRadius = 12;
	[self.view addSubview: _editorBar];
	_controlsView.editorBarView = _editorBar;

	UIStackView *row = [UIStackView new];
	row.axis = UILayoutConstraintAxisHorizontal;
	row.spacing = 6;
	row.distribution = UIStackViewDistributionFillProportionally;
	row.translatesAutoresizingMaskIntoConstraints = NO;
	[_editorBar addSubview: row];
	[NSLayoutConstraint activateConstraints: @[
		[row.topAnchor constraintEqualToAnchor: _editorBar.topAnchor constant: 4],
		[row.bottomAnchor constraintEqualToAnchor: _editorBar.bottomAnchor constant: -4],
		[row.leadingAnchor constraintEqualToAnchor: _editorBar.leadingAnchor constant: 6],
		[row.trailingAnchor constraintEqualToAnchor: _editorBar.trailingAnchor constant: -6],
	]];

	NSArray *items = @[
		@[ @"+Btn", @"add_btn" ], @[ @"+Stick", @"add_stick" ], @[ @"+Dpad", @"add_dpad" ],
		@[ @"+Look", @"add_look" ], @[ @"Del", @"del" ], @[ @"Cancel", @"cancel" ], @[ @"Save", @"save" ]
	];
	for (NSArray *it in items) {
		UIButton *b = [UIButton buttonWithType: UIButtonTypeSystem];
		[b setTitle: it [0] forState: UIControlStateNormal];
		b.titleLabel.font = Font (12, UIFontWeightSemibold);
		b.tintColor = [it [1] isEqualToString: @"save"] ? Accent () : UIColor.whiteColor;
		b.accessibilityIdentifier = it [1];
		[b addTarget: self action: @selector(onEditorAction:) forControlEvents: UIControlEventTouchUpInside];
		[row addArrangedSubview: b];
	}
}

- (void)onEditorAction: (UIButton *)b
{
	NSString *act = b.accessibilityIdentifier;
	NSMutableArray *list = [self activeControls];
	if ([act isEqualToString: @"add_btn"]) {
		[list addObject: [@{ @"type": @"button", @"x": @0.5, @"y": @0.5, @"size": @0.13, @"key": @"E", @"mode": @"all" } mutableCopy]];
		_selectedIdx = (NSInteger) list.count - 1;
	} else if ([act isEqualToString: @"add_stick"]) {
		[list addObject: [@{ @"type": @"stick", @"x": @0.22, @"y": @0.65, @"size": @0.28, @"mode": @"play", @"floating": @YES } mutableCopy]];
		_selectedIdx = (NSInteger) list.count - 1;
	} else if ([act isEqualToString: @"add_dpad"]) {
		[list addObject: [@{ @"type": @"dpad", @"x": @0.22, @"y": @0.65, @"size": @0.28, @"mode": @"all" } mutableCopy]];
		_selectedIdx = (NSInteger) list.count - 1;
	} else if ([act isEqualToString: @"add_look"]) {
		[list addObject: [@{ @"type": @"look", @"x": @0.5, @"y": @0.15, @"w": @0.45, @"h": @0.7, @"mode": @"play" } mutableCopy]];
		_selectedIdx = (NSInteger) list.count - 1;
	} else if ([act isEqualToString: @"del"] && _selectedIdx >= 0 && _selectedIdx < (NSInteger) list.count) {
		[list removeObjectAtIndex: _selectedIdx];
		_selectedIdx = -1;
	} else if ([act isEqualToString: @"cancel"]) {
		_editing = NO;
		_editorBar.hidden = YES;
		[self loadLayout];
		[_menuBtn setImage: Sym (@"line.3.horizontal", 18, UIFontWeightSemibold) forState: UIControlStateNormal];
		[_menuBtn setTitle: nil forState: UIControlStateNormal];
	} else if ([act isEqualToString: @"save"]) {
		_editing = NO;
		_editorBar.hidden = YES;
		[self saveLayout];
		[_menuBtn setImage: Sym (@"line.3.horizontal", 18, UIFontWeightSemibold) forState: UIControlStateNormal];
		[_menuBtn setTitle: nil forState: UIControlStateNormal];
	}
	[_controlsView setNeedsDisplay];
}

- (void)onMenuBtnTap
{
	if (_editing) {
		_editing = NO;
		_editorBar.hidden = YES;
		[self saveLayout];
		[_menuBtn setImage: Sym (@"line.3.horizontal", 18, UIFontWeightSemibold) forState: UIControlStateNormal];
		[_menuBtn setTitle: nil forState: UIControlStateNormal];
		[_controlsView setNeedsDisplay];
		return;
	}
	_menuOpen = !_menuOpen;
	_menuPanel.hidden = !_menuOpen;
	_quitArmedAt = 0;
	if (_menuOpen) [self refreshMenu];
}

- (void)onTabTap: (UIButton *)b
{
	_menuTab = b.tag;
	_quitArmedAt = 0;
	[self refreshMenu];
}

- (UIView *)rowWithLabel: (NSString *)txt control: (UIView *)ctrl
{
	UIStackView *r = [UIStackView new];
	r.axis = UILayoutConstraintAxisHorizontal;
	r.alignment = UIStackViewAlignmentCenter;
	r.spacing = 10;
	UILabel *l = [UILabel new];
	l.text = txt;
	l.font = Font (14, UIFontWeightMedium);
	l.textColor = UIColor.whiteColor;
	[r addArrangedSubview: l];
	[r addArrangedSubview: ctrl];
	return r;
}

- (void)refreshMenu
{
	for (NSInteger i = 0; i < (NSInteger) _tabButtons.count; i++) {
		UIButton *b = _tabButtons [i];
		b.backgroundColor = (i == _menuTab) ? Accent () : [UIColor colorWithWhite: 1 alpha: 0.1];
		b.tintColor = (i == _menuTab) ? OnAccent () : UIColor.whiteColor;
	}
	for (UIView *v in [_tabContent.arrangedSubviews copy]) {
		[_tabContent removeArrangedSubview: v];
		[v removeFromSuperview];
	}

	if (_menuTab == 0) {
		UIStackView *top = [UIStackView new];
		top.axis = UILayoutConstraintAxisHorizontal;
		top.spacing = 8;
		top.distribution = UIStackViewDistributionFillEqually;
		UIButton *editB = PillButton (@"Edit layout", @"slider.horizontal.3", YES);
		[editB addTarget: self action: @selector(onStartEdit) forControlEvents: UIControlEventTouchUpInside];
		BOOL hid = [_layout [@"hidden"] boolValue];
		UIButton *hidB = PillButton (hid ? @"Show controls" : @"Hide controls", hid ? @"eye" : @"eye.slash", NO);
		[hidB addTarget: self action: @selector(onToggleHidden) forControlEvents: UIControlEventTouchUpInside];
		[top addArrangedSubview: editB];
		[top addArrangedSubview: hidB];
		[_tabContent addArrangedSubview: top];

		UISlider *opS = [UISlider new];
		opS.minimumValue = 0.05f; opS.maximumValue = 1.0f; opS.value = [_layout [@"opacity"] floatValue];
		opS.tintColor = Accent ();
		[opS addTarget: self action: @selector(onOpacityChanged:) forControlEvents: UIControlEventValueChanged];
		[_tabContent addArrangedSubview: [self rowWithLabel: @"Opacity" control: opS]];

		UISlider *lsS = [UISlider new];
		lsS.minimumValue = 0.1f; lsS.maximumValue = 4.0f; lsS.value = [_layout [@"lookSensitivity"] floatValue];
		lsS.tintColor = Accent ();
		[lsS addTarget: self action: @selector(onLookSensChanged:) forControlEvents: UIControlEventValueChanged];
		[_tabContent addArrangedSubview: [self rowWithLabel: @"Look sens" control: lsS]];

		UISwitch *inv = [UISwitch new];
		inv.on = [_layout [@"invertY"] boolValue];
		inv.onTintColor = Accent ();
		[inv addTarget: self action: @selector(onInvertYChanged:) forControlEvents: UIControlEventValueChanged];
		[_tabContent addArrangedSubview: [self rowWithLabel: @"Invert look Y" control: inv]];

		NSMutableArray *hw = [NSMutableArray new];
		if (GCController.controllers.count > 0) [hw addObject: [NSString stringWithFormat: @"%lu Controller", (unsigned long) GCController.controllers.count]];
		if (GCMouse.mice.count > 0) [hw addObject: @"Mouse"];
		if (GCKeyboard.coalescedKeyboard != nil) [hw addObject: @"Keyboard"];
		UILabel *hwL = [UILabel new];
		hwL.font = Font (12, UIFontWeightRegular);
		hwL.textColor = [UIColor colorWithWhite: 1 alpha: 0.6];
		hwL.text = hw.count ? [NSString stringWithFormat: @"Connected: %@", [hw componentsJoinedByString: @" · "]]
		                    : @"Bluetooth controller, mouse & keyboard ready.";
		[_tabContent addArrangedSubview: hwL];
	} else if (_menuTab == 1) {
		UISegmentedControl *fpsSeg = [[UISegmentedControl alloc] initWithItems: @[ @"30", @"60", @"120", @"Max" ]];
		int cap = [_layout [@"fpsCap"] intValue];
		fpsSeg.selectedSegmentIndex = cap == 30 ? 0 : cap == 120 ? 2 : cap == 0 ? 3 : 1;
		[fpsSeg addTarget: self action: @selector(onFpsChanged:) forControlEvents: UIControlEventValueChanged];
		[_tabContent addArrangedSubview: [self rowWithLabel: @"FPS cap" control: fpsSeg]];

		UISegmentedControl *orSeg = [[UISegmentedControl alloc] initWithItems: @[ @"Landscape", @"Portrait", @"Auto" ]];
		NSString *ori = _layout [@"orientation"] ?: @"landscape";
		orSeg.selectedSegmentIndex = [ori isEqualToString: @"portrait"] ? 1 : [ori isEqualToString: @"auto"] ? 2 : 0;
		[orSeg addTarget: self action: @selector(onOrientationChanged:) forControlEvents: UIControlEventValueChanged];
		[_tabContent addArrangedSubview: [self rowWithLabel: @"Orientation" control: orSeg]];

		UISegmentedControl *aspSeg = [[UISegmentedControl alloc] initWithItems: @[ @"Native", @"16:9", @"Fill", @"Full" ]];
		NSString *sf = _layout [@"screenFill"] ?: @"native";
		aspSeg.selectedSegmentIndex = [sf isEqualToString: @"16:9"] ? 1 : [sf isEqualToString: @"fill"] ? 2 : [sf isEqualToString: @"fullrect"] ? 3 : 0;
		[aspSeg addTarget: self action: @selector(onAspectChanged:) forControlEvents: UIControlEventValueChanged];
		[_tabContent addArrangedSubview: [self rowWithLabel: @"Aspect" control: aspSeg]];

		UISwitch *fpsSw = [UISwitch new];
		fpsSw.on = [_layout [@"showFps"] boolValue];
		fpsSw.onTintColor = Accent ();
		[fpsSw addTarget: self action: @selector(onShowFpsChanged:) forControlEvents: UIControlEventValueChanged];
		[_tabContent addArrangedSubview: [self rowWithLabel: @"Show FPS" control: fpsSw]];

		UISegmentedControl *mcSeg = [[UISegmentedControl alloc] initWithItems: @[ @"Top left", @"Top right" ]];
		mcSeg.selectedSegmentIndex = [_layout [@"menuCorner"] intValue] == 1 ? 0 : 1;
		[mcSeg addTarget: self action: @selector(onMenuCornerChanged:) forControlEvents: UIControlEventValueChanged];
		[_tabContent addArrangedSubview: [self rowWithLabel: @"Menu button" control: mcSeg]];
	} else {
		UIButton *kb = PillButton (@"Keyboard", @"keyboard", NO);
		[kb addTarget: self action: @selector(onOpenKeyboard) forControlEvents: UIControlEventTouchUpInside];
		[_tabContent addArrangedSubview: kb];

		UIStackView *qrow = [UIStackView new];
		qrow.axis = UILayoutConstraintAxisHorizontal;
		qrow.spacing = 6;
		qrow.distribution = UIStackViewDistributionFillEqually;
		NSArray *qk = @[ @[ @"Esc", @27 ], @[ @"Tab", @9 ], @[ @"Enter", @13 ], @[ @"F5", @286 ], @[ @"F9", @290 ] ];
		for (NSArray *it in qk) {
			UIButton *b = PillButton (it [0], nil, NO);
			b.tag = [it [1] integerValue];
			[b addTarget: self action: @selector(onQuickKey:) forControlEvents: UIControlEventTouchUpInside];
			[qrow addArrangedSubview: b];
		}
		[_tabContent addArrangedSubview: qrow];

		UIButton *quit = PillButton (NSDate.date.timeIntervalSince1970 - _quitArmedAt < 3.0 ? @"Tap again to quit" : @"Quit game", @"power", NO);
		quit.tintColor = UIColor.systemRedColor;
		[quit addTarget: self action: @selector(onQuitTap) forControlEvents: UIControlEventTouchUpInside];
		[_tabContent addArrangedSubview: quit];
	}
}

- (void)onStartEdit
{
	_menuOpen = NO;
	_menuPanel.hidden = YES;
	_editing = YES;
	_editorBar.hidden = NO;
	_selectedIdx = -1;
	[_menuBtn setImage: nil forState: UIControlStateNormal];
	[_menuBtn setTitle: @"OK" forState: UIControlStateNormal];
	[_controlsView setNeedsDisplay];
}

- (void)onToggleHidden
{
	_layout [@"hidden"] = @(![_layout [@"hidden"] boolValue]);
	[self saveLayout];
	[self refreshMenu];
	[_controlsView setNeedsDisplay];
}

- (void)onOpacityChanged: (UISlider *)s { _layout [@"opacity"] = @(s.value); [self saveLayout]; [_controlsView setNeedsDisplay]; }
- (void)onLookSensChanged: (UISlider *)s { _layout [@"lookSensitivity"] = @(s.value); g_look_sens = s.value; [self saveLayout]; }
- (void)onInvertYChanged: (UISwitch *)s { _layout [@"invertY"] = @(s.on); g_invert_y = s.on; [self saveLayout]; }

- (void)onFpsChanged: (UISegmentedControl *)s
{
	int caps [] = { 30, 60, 120, 0 };
	g_fps_cap = caps [s.selectedSegmentIndex];
	_layout [@"fpsCap"] = @(g_fps_cap);
	[self saveLayout];
}

- (void)onOrientationChanged: (UISegmentedControl *)s
{
	NSArray *ors = @[ @"landscape", @"portrait", @"auto" ];
	_layout [@"orientation"] = ors [s.selectedSegmentIndex];
	[self saveLayout];
	if (self.isGodot) ForgeApplyGodotDisplay (_layout [@"orientation"], _layout [@"screenFill"]);
}

- (void)onAspectChanged: (UISegmentedControl *)s
{
	NSArray *fills = @[ @"native", @"16:9", @"fill", @"fullrect" ];
	_layout [@"screenFill"] = fills [s.selectedSegmentIndex];
	g_screen_fill = (int) s.selectedSegmentIndex;
	[self saveLayout];
	if (self.isGodot) ForgeApplyGodotDisplay (_layout [@"orientation"], _layout [@"screenFill"]);
}

- (void)onShowFpsChanged: (UISwitch *)s
{
	_layout [@"showFps"] = @(s.on);
	_fpsLabel.hidden = !s.on;
	[self saveLayout];
}

- (void)onMenuCornerChanged: (UISegmentedControl *)s
{
	_layout [@"menuCorner"] = @(s.selectedSegmentIndex == 0 ? 1 : 0);
	[self saveLayout];
	[self.view setNeedsLayout];
}

- (void)onOpenKeyboard
{
	_menuOpen = NO;
	_menuPanel.hidden = YES;
	[_kbField becomeFirstResponder];
}

- (void)onQuickKey: (UIButton *)b
{
	int uk = (int) b.tag;
	if (uk > 0 && uk < 512) {
		os_unfair_lock_lock (&g_input_lock);
		g_tap_frames [uk] = 2;
		os_unfair_lock_unlock (&g_input_lock);
	}
	_menuOpen = NO;
	_menuPanel.hidden = YES;
}

- (void)onQuitTap
{
	NSTimeInterval now = NSDate.date.timeIntervalSince1970;
	if (now - _quitArmedAt < 3.0) {
		g_quit_requested = 1;
		if (self.isGodot) exit (0);
		return;
	}
	_quitArmedAt = now;
	[self refreshMenu];
}

- (BOOL)textField: (UITextField *)tf shouldChangeCharactersInRange: (NSRange)range replacementString: (NSString *)string
{
	os_unfair_lock_lock (&g_input_lock);
	if (string.length == 0) {
		[g_typed_text appendString: @"\b"];
		g_tap_frames [8] = 1;
	} else {
		[g_typed_text appendString: string];
	}
	os_unfair_lock_unlock (&g_input_lock);
	return NO;
}

- (BOOL)textFieldShouldReturn: (UITextField *)tf
{
	os_unfair_lock_lock (&g_input_lock);
	[g_typed_text appendString: @"\n"];
	g_tap_frames [13] = 2;
	os_unfair_lock_unlock (&g_input_lock);
	[tf resignFirstResponder];
	return NO;
}
@end

static ForgeOverlayWindow *g_overlay_window = nil;

static void
ForgeAttachOverlay (NSString *gameDir, BOOL isGodot)
{
	ForgeStartHardwareInput ();
	g_overlay_active = 1;
	dispatch_async (dispatch_get_main_queue (), ^{
		UIWindowScene *scene = nil;
		for (UIScene *s in UIApplication.sharedApplication.connectedScenes) {
			if ([s isKindOfClass: UIWindowScene.class]) { scene = (UIWindowScene *) s; break; }
		}
		ForgeOverlayWindow *w = scene ? [[ForgeOverlayWindow alloc] initWithWindowScene: scene]
		                              : [[ForgeOverlayWindow alloc] initWithFrame: UIScreen.mainScreen.bounds];
		w.windowLevel = UIWindowLevelAlert - 1;
		w.backgroundColor = UIColor.clearColor;
		ForgeOverlayVC *ovc = [ForgeOverlayVC new];
		ovc.gameDir = gameDir;
		ovc.isGodot = isGodot;
		w.rootViewController = ovc;
		w.hidden = NO;
		g_overlay_window = w;
	});
}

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
	_window.overrideUserInterfaceStyle = T ().light ? UIUserInterfaceStyleLight : UIUserInterfaceStyleDark;
	_vc = [ForgeLauncherVC new];
	_vc.app = self;
	_window.rootViewController = _vc;
	[_window makeKeyAndVisible];
	return YES;
}

// theme changed: a fresh launcher screen picks up the new colors
- (void)rebuildUI: (NSInteger)tab
{
	if (g_unity_running)
		return;
	ForgeLauncherVC *vc = [ForgeLauncherVC new];
	vc.app = self;
	vc.tab = tab;
	_window.overrideUserInterfaceStyle = T ().light ? UIUserInterfaceStyleLight : UIUserInterfaceStyleDark;
	[UIView transitionWithView: _window duration: 0.3 options: UIViewAnimationOptionTransitionCrossDissolve animations: ^{
		self->_window.rootViewController = vc;
	} completion: nil];
	_vc = vc;
}

- (void)play: (NSDictionary *)g from: (ForgeLauncherVC *)vc
{
	if (g_unity_running)
		return;
	NSString *gameDir = g [@"dir"];
	NSString *data = [gameDir stringByAppendingPathComponent: @"Data"];
	NSFileManager *fm = NSFileManager.defaultManager;
	BOOL isGodot = [g [@"engine"] isEqualToString: @"godot"] || [fm fileExistsAtPath: [data stringByAppendingPathComponent: @"game.pck"]];
	if (isGodot) {
		if (![fm fileExistsAtPath: [data stringByAppendingPathComponent: @"game.pck"]]) {
			Alert (vc, @"Not converted", @"This Godot game has no game.pck. Re-import it.");
			return;
		}
	} else if (![fm fileExistsAtPath: [data stringByAppendingPathComponent: @"globalgamemanagers"]]) {
		Alert (vc, @"Not converted", @"This game has no converted data. Re-convert it.");
		return;
	}
	ForgeEngine *e = [vc engineFor: g [@"unity"] name: g [@"name"] what: @"play"];
	if (!e)
		return;
	// Unity/Godot takes the screen in the orientation the phone is in: turn the launcher to the game's first
	BOOL portraitNow = vc.view.bounds.size.width < vc.view.bounds.size.height;
	BOOL wantPortrait = [GameOrientation (gameDir) isEqualToString: @"portrait"];
	if (@available (iOS 16.0, *)) {
		if (portraitNow != wantPortrait && ![GameOrientation (gameDir) isEqualToString: @"auto"]) {
			g_force_mask = wantPortrait ? UIInterfaceOrientationMaskPortrait : UIInterfaceOrientationMaskLandscape;
			[vc orientationChanged];
			dispatch_after (dispatch_time (DISPATCH_TIME_NOW, (int64_t) (0.45 * NSEC_PER_SEC)), dispatch_get_main_queue (), ^{
				[self launch: g engine: e from: vc];
			});
			return;
		}
	}
	[self launch: g engine: e from: vc];
}

static UIInterfaceOrientationMask g_godot_mask = UIInterfaceOrientationMaskLandscape;
static CGSize g_godot_aspect = CGSizeZero;
static CGSize g_godot_native_aspect = CGSizeZero;

static void
ReadGodotViewportSize (const char *pckPath, int *outW, int *outH)
{
	*outW = 0;
	*outH = 0;
	FILE *fp = fopen (pckPath, "rb");
	if (!fp)
		return;
	uint8_t hdr [24];
	if (fread (hdr, 1, 24, fp) != 24 || memcmp (hdr, "GDPC", 4) != 0) {
		fclose (fp);
		return;
	}
	uint32_t ver, flags;
	memcpy (&ver, hdr + 4, 4);
	memcpy (&flags, hdr + 20, 4);
	uint64_t fbase = 0, dirOff = 0;
	if (ver >= 2 && fread (&fbase, 8, 1, fp) != 1) { fclose (fp); return; }
	if ((flags & 2) && fread (&dirOff, 8, 1, fp) != 1) { fclose (fp); return; }
	if (fseek (fp, 16 * 4, SEEK_CUR) != 0) { fclose (fp); return; }
	if (ver >= 2 && (flags & 2) && fseeko (fp, (off_t) dirOff, SEEK_SET) != 0) { fclose (fp); return; }

	uint32_t count = 0;
	if (fread (&count, 4, 1, fp) != 1 || count > 200000) { fclose (fp); return; }
	uint64_t projOff = 0, projSize = 0;
	for (uint32_t i = 0; i < count; i++) {
		uint32_t plen = 0;
		if (fread (&plen, 4, 1, fp) != 1 || plen > 4096) break;
		char pbuf [4097];
		if (fread (pbuf, 1, plen, fp) != plen) break;
		pbuf [plen] = 0;
		uint64_t off = 0, sz = 0;
		if (fread (&off, 8, 1, fp) != 1 || fread (&sz, 8, 1, fp) != 1) break;
		if (fseek (fp, 16 + (ver >= 2 ? 4 : 0), SEEK_CUR) != 0) break;
		if (strcmp (pbuf, "res://project.binary") == 0) {
			projOff = fbase + off;
			projSize = sz;
			break;
		}
	}
	if (!projSize || projSize > 1024 * 1024 || fseeko (fp, (off_t) projOff, SEEK_SET) != 0) {
		fclose (fp);
		return;
	}
	std::vector<uint8_t> buf ((size_t) projSize);
	if (fread (buf.data (), 1, (size_t) projSize, fp) != (size_t) projSize) {
		fclose (fp);
		return;
	}
	fclose (fp);
	if (buf.size () < 8 || memcmp (buf.data (), "ECFG", 4) != 0)
		return;
	uint32_t n = 0;
	memcpy (&n, buf.data () + 4, 4);
	size_t pos = 8;
	for (uint32_t i = 0; i < n && pos + 8 <= buf.size (); i++) {
		uint32_t klen = 0;
		memcpy (&klen, buf.data () + pos, 4); pos += 4;
		if (pos + klen + 4 > buf.size ()) break;
		const char *key = (const char *) (buf.data () + pos); pos += klen;
		uint32_t vlen = 0;
		memcpy (&vlen, buf.data () + pos, 4); pos += 4;
		if (pos + vlen > buf.size ()) break;
		if (vlen >= 8) {
			uint32_t vtype = 0;
			int32_t val = 0;
			memcpy (&vtype, buf.data () + pos, 4);
			memcpy (&val, buf.data () + pos + 4, 4);
			if (vtype == 2) {
				if (klen == 34 && memcmp (key, "display/window/size/viewport_width", 34) == 0)
					*outW = val;
				else if (klen == 35 && memcmp (key, "display/window/size/viewport_height", 35) == 0)
					*outH = val;
			}
		}
		pos += vlen;
	}
}

static void
FitGodotView (UIViewController *rvc)
{
	if (!rvc)
		return;
	UIWindow *win = rvc.view.window;
	if (!win)
		return;
	win.backgroundColor = UIColor.blackColor;
	CGRect wb = win.bounds;
	if (wb.size.width <= 0 || wb.size.height <= 0)
		return;
	if (g_godot_aspect.width <= 0 || g_godot_aspect.height <= 0) {
		if (!CGRectEqualToRect (rvc.view.frame, wb))
			rvc.view.frame = wb;
		return;
	}
	CGFloat winAspect = wb.size.width / wb.size.height;
	CGFloat gameAspect = g_godot_aspect.width / g_godot_aspect.height;
	if (fabs (winAspect - gameAspect) < 0.15)
		return;
	CGRect fit = wb;
	if (winAspect > gameAspect) {
		fit.size.width = floor (wb.size.height * gameAspect);
		fit.origin.x = floor ((wb.size.width - fit.size.width) * 0.5);
	} else {
		fit.size.height = floor (wb.size.width / gameAspect);
		fit.origin.y = floor ((wb.size.height - fit.size.height) * 0.5);
	}
	if (!CGRectEqualToRect (rvc.view.frame, fit))
		rvc.view.frame = fit;
}

static void
ForceGodotOrientation (id<UIApplicationDelegate> del, UIInterfaceOrientationMask mask, int gw, int gh)
{
	g_godot_mask = mask;
	g_godot_aspect = (gw > 0 && gh > 0) ? CGSizeMake ((CGFloat) gw, (CGFloat) gh) : CGSizeZero;
	UIViewController *rvc = [del respondsToSelector: @selector(window)] ? del.window.rootViewController : nil;
	Class cls = rvc ? [rvc class] : (NSClassFromString (@"GDTViewController") ?: NSClassFromString (@"ViewController"));
	if (cls) {
		Method m = class_getInstanceMethod (cls, @selector(supportedInterfaceOrientations));
		IMP imp = imp_implementationWithBlock (^UIInterfaceOrientationMask(id _self) { return g_godot_mask; });
		if (m) method_setImplementation (m, imp);
		else class_addMethod (cls, @selector(supportedInterfaceOrientations), imp, "Q@:");

		SEL laySel = @selector(viewDidLayoutSubviews);
		Method lm = class_getInstanceMethod (cls, laySel);
		IMP origLay = lm ? method_getImplementation (lm) : NULL;
		IMP newLay = imp_implementationWithBlock (^(id _self) {
			if (origLay) ((void (*)(id, SEL)) origLay) (_self, laySel);
			FitGodotView ((UIViewController *) _self);
		});
		if (lm) method_setImplementation (lm, newLay);
		else class_addMethod (cls, laySel, newLay, "v@:");
	}
	if (rvc) {
		if (@available (iOS 16.0, *)) {
			[rvc setNeedsUpdateOfSupportedInterfaceOrientations];
			UIWindowScene *scene = rvc.view.window.windowScene;
			if (scene)
				[scene requestGeometryUpdateWithPreferences: [[UIWindowSceneGeometryPreferencesIOS alloc] initWithInterfaceOrientations: mask]
				                               errorHandler: ^(NSError *e) {}];
		}
		[UIViewController attemptRotationToDeviceOrientation];
		FitGodotView (rvc);
	}
}

static void
ForgeApplyGodotDisplay (NSString *orientation, NSString *screenFill)
{
	UIInterfaceOrientationMask mask = [orientation isEqualToString: @"portrait"] ? UIInterfaceOrientationMaskPortrait
	                                : [orientation isEqualToString: @"auto"]     ? UIInterfaceOrientationMaskAllButUpsideDown
	                                                                            : UIInterfaceOrientationMaskLandscape;
	CGSize asp = CGSizeZero;
	if ([screenFill isEqualToString: @"16:9"])
		asp = [orientation isEqualToString: @"portrait"] ? CGSizeMake (9, 16) : CGSizeMake (16, 9);
	else if (![screenFill isEqualToString: @"fill"] && ![screenFill isEqualToString: @"fullrect"])
		asp = g_godot_native_aspect;
	ForceGodotOrientation (g_godot_delegate, mask, (int) asp.width, (int) asp.height);
}

- (void)launch: (NSDictionary *)g engine: (ForgeEngine *)e from: (ForgeLauncherVC *)vc
{
	if (g_unity_running)
		return;
	NSString *gameDir = g [@"dir"];
	NSString *data = [gameDir stringByAppendingPathComponent: @"Data"];
	NSFileManager *fm = NSFileManager.defaultManager;
	SetGameMeta (gameDir, @"played", @((long long) time (NULL)));
	setenv ("FORGE_ACCENT", AccentHex ().UTF8String, 1);   // the in-game menu uses the launcher theme's accent
	setenv ("FORGE_DATA_ROOT", gameDir.fileSystemRepresentation, 1);
	// PC games write next to the .exe (config.json, Logs/): relative paths go to the game's save folder
	NSString *saves = [[ForgeDir () stringByAppendingPathComponent: @"Saves"] stringByAppendingPathComponent: gameDir.lastPathComponent];
	[fm createDirectoryAtPath: saves withIntermediateDirectories: YES attributes: nil error: nil];
	chdir (saves.fileSystemRepresentation);
	[gameDir writeToFile: [ForgeDir () stringByAppendingPathComponent: @"last-game.txt"] atomically: YES encoding: NSUTF8StringEncoding error: nil];

	if ([e.kind isEqualToString: @"godot"]) {
		if (!g_godot_run) {
			Alert (vc, @"Engine failed to load", @"forge_godot_run symbol not found in GodotFramework.");
			return;
		}
		NSString *pck = [data stringByAppendingPathComponent: @"game.pck"];
		forge_import_log ("play %s on the Godot %s engine", gameDir.lastPathComponent.UTF8String, e.unity.UTF8String);
		const char *gargv_buf [] = {
			g_argc > 0 && g_argv ? g_argv [0] : "godot",
			"--main-pack", pck.fileSystemRepresentation,
			"--user-data-dir", saves.fileSystemRepresentation,
			NULL
		};
		int gw = 0, gh = 0;
		ReadGodotViewportSize (pck.fileSystemRepresentation, &gw, &gh);
		g_godot_native_aspect = (gw > 0 && gh > 0) ? CGSizeMake ((CGFloat) gw, (CGFloat) gh) : CGSizeZero;
		g_unity_running = YES;
		g_force_mask = 0;
		g_godot_delegate = g_godot_run (5, (char **) gargv_buf, _launchOptions);
		NSString *go = GameOrientation (gameDir);
		UIInterfaceOrientationMask gmask = [go isEqualToString: @"portrait"] ? UIInterfaceOrientationMaskPortrait
		                                 : [go isEqualToString: @"auto"]     ? UIInterfaceOrientationMaskAllButUpsideDown
		                                                                    : UIInterfaceOrientationMaskLandscape;
		ForceGodotOrientation (g_godot_delegate, gmask, gw, gh);
		ForgeAttachOverlay (gameDir, YES);
		_window.hidden = YES;
		_window.rootViewController = nil;
		_vc = nil;
		return;
	}

	// the engine's runtime pieces (touch layer, shim) always come from the engine that runs the game
	NSString *forge = [e.root stringByAppendingPathComponent: @"MonoRuntime/Forge"];
	NSString *managed = [data stringByAppendingPathComponent: @"Managed"];
	for (NSString *f in @[ @"ForgeShim.dll", @"ForgeTouch.dll" ]) {
		NSString *dst = [managed stringByAppendingPathComponent: f];
		[fm removeItemAtPath: dst error: nil];
		[fm copyItemAtPath: [forge stringByAppendingPathComponent: f] toPath: dst error: nil];
	}
	// ...unless a newer touch layer was published on its own (forge-touch.zip): netstandard 2.1 for 2022+ engines
	NSString *tf = [e.line integerValue] >= 2022 ? @"ns21" : @"ns20";
	NSString *touch = [[ForgeDir () stringByAppendingPathComponent: @"Touch"] stringByAppendingPathComponent: [NSString stringWithFormat: @"ForgeTouch-%@.dll", tf]];
	if ([fm fileExistsAtPath: touch]) {
		NSString *dst = [managed stringByAppendingPathComponent: @"ForgeTouch.dll"];
		[fm removeItemAtPath: dst error: nil];
		if ([fm copyItemAtPath: touch toPath: dst error: nil])
			forge_import_log ("touch layer: %s (updated)", touch.lastPathComponent.UTF8String);
		else
			[fm copyItemAtPath: [forge stringByAppendingPathComponent: @"ForgeTouch.dll"] toPath: dst error: nil];
	}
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
	g_force_mask = 0;
	[g_ufw runEmbeddedWithArgc: g_argc argv: g_argv appLaunchOpts: _launchOptions];
	ForgeAttachOverlay (gameDir, NO);
	// Unity has its own window now
	_window.hidden = YES;
	_window.rootViewController = nil;
	_vc = nil;
}

- (UIInterfaceOrientationMask)application: (UIApplication *)a supportedInterfaceOrientationsForWindow: (UIWindow *)w
{
	id ac = g_unity_running ? (g_godot_delegate ?: [g_ufw appController]) : nil;
	if (ac && [ac respondsToSelector: @selector (application:supportedInterfaceOrientationsForWindow:)])
		return [ac application: a supportedInterfaceOrientationsForWindow: w];
	return LauncherMask ();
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
