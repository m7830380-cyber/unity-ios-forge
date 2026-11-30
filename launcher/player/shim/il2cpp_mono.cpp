// il2cpp -> Mono shim.
//
// The Unity 2020.3 iOS player (libiPhone-lib.a) is built for IL2CPP and talks to its scripting runtime only
// through the il2cpp_* C API (146 functions, all wrapped by the engine's ScriptingBackend_Il2Cpp layer).
// This file implements that API on top of Unity's own Mono fork (unity-2020.3-mbe) with the JIT, so the
// stock iOS player runs ordinary Mono assemblies (the game's Managed folder) natively.
//
// Type mapping: Il2CppClass=MonoClass, MethodInfo=MonoMethod, FieldInfo=MonoClassField, Il2CppType=MonoType,
// Il2CppImage=MonoImage, Il2CppAssembly=MonoAssembly, Il2CppObject=MonoObject (same 16-byte header, same
// array/string layouts), Il2CppDomain=MonoDomain, Il2CppThread=MonoThread.

#include <mono/jit/jit.h>
#include <mono/metadata/appdomain.h>
#include <mono/metadata/assembly.h>
#include <mono/metadata/class.h>
#include <mono/metadata/debug-helpers.h>
#include <mono/metadata/exception.h>
#include <mono/metadata/image.h>
#include <mono/metadata/loader.h>
#include <mono/metadata/metadata.h>
#include <mono/metadata/mono-config.h>
#include <mono/metadata/mono-gc.h>
#include <mono/metadata/object.h>
#include <mono/metadata/reflection.h>
#include <mono/metadata/threads.h>
#include <mono/metadata/tokentype.h>
#include <mono/utils/mono-logger.h>

#include <mach-o/dyld.h>
#include <pthread.h>
#include <signal.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

#include <string>
#include <vector>

#define API extern "C" __attribute__((visibility("default"), used))

// ------------------------------------------------------------------ Unity-mono exports not in public headers
typedef int32_t gboolean;
typedef unsigned int guint;
extern "C" {
void mono_class_set_userdata (MonoClass *klass, void *userdata);
int mono_class_get_userdata_offset (void);
gboolean mono_class_is_generic (MonoClass *klass);
gboolean mono_class_is_blittable (MonoClass *klass);
gboolean mono_class_is_inflated (MonoClass *klass);
gboolean unity_mono_method_is_generic (MonoMethod *method);
gboolean unity_mono_method_is_inflated (MonoMethod *method);
void mono_unity_class_for_each (void (*cb) (MonoClass *, void *), void *user_data);
void mono_unity_gc_heap_foreach (void (*cb) (void *, void *), void *user_data);
void mono_unity_gc_handles_foreach_get_target (void (*cb) (void *, void *), void *user_data);
void mono_unity_gc_set_mode (int mode);
void mono_unity_install_unitytls_interface (void *callbacks);
uint32_t mono_unity_allocation_granularity (void);
#if !FORGE_MONO_NEW
void *mono_unity_liveness_calculation_begin (MonoClass *filter, guint max_count, void (*cb) (void **, int, void *),
                                             void *ud, void (*on_start) (void), void (*on_stop) (void));
void mono_unity_liveness_calculation_end (void *state);
#else
// 2021+ Mono splits begin/end into allocate/stop-world/finalize/start-world/free
void *mono_unity_liveness_allocate_struct (MonoClass *filter, guint max_count, void (*cb) (void **, int, void *), void *ud, void *(*realloc_cb) (void *, uint32_t, void *));
void mono_unity_liveness_stop_gc_world (void);
void mono_unity_liveness_start_gc_world (void);
void mono_unity_liveness_finalize (void *state);
void mono_unity_liveness_free_struct (void *state);
#endif
void mono_unity_liveness_calculation_from_root (MonoObject *root, void *state);
void mono_unity_liveness_calculation_from_statics (void *state);
void mono_gc_wbarrier_set_field (MonoObject *obj, void *field_ptr, MonoObject *value);
void GC_stop_world_external (void);
void GC_start_world_external (void);
uint32_t mono_type_get_attrs (MonoType *type);
// declared with an enum in newer headers: bind by symbol name to stay type-agnostic
char *forge_type_name_full (MonoType *type, int format) __asm__("_mono_type_get_name_full");
void *mono_thread_internal_current (void);
int mono_runtime_set_main_args (int argc, char *argv[]);
void mono_runtime_unhandled_exception_policy_set (int policy);
MonoArray *mono_custom_attrs_construct (MonoCustomAttrInfo *cinfo);
// Forge W^X arena (launcher/mono/patch_wx.py)
void mono_forge_code_arena_info (void **start, size_t *size, size_t *used);
static inline void forge_setref (MonoArray *a, uintptr_t i, void *v)
{
	mono_gc_wbarrier_set_arrayref (a, mono_array_addr_with_size (a, sizeof (void *), i), (MonoObject *) v);
}
// Unity trampoline
const char *UnityDataBundleDir (void);
}

// ------------------------------------------------------------------ logging
static FILE *g_log;
static pthread_mutex_t g_log_lock = PTHREAD_MUTEX_INITIALIZER;

static void
flog (const char *fmt, ...)
{
	pthread_mutex_lock (&g_log_lock);
	if (!g_log) {
		const char *home = getenv ("HOME");
		if (home) {
			std::string p = std::string (home) + "/Documents/launcher.log";
			g_log = fopen (p.c_str (), "w");
		}
	}
	va_list ap;
	va_start (ap, fmt);
	char buf [2048];
	vsnprintf (buf, sizeof (buf), fmt, ap);
	va_end (ap);
	fprintf (stderr, "[forge] %s\n", buf);
	if (g_log) {
		fprintf (g_log, "%s\n", buf);
		fflush (g_log);
	}
	pthread_mutex_unlock (&g_log_lock);
}

static void
mono_log_cb (const char *domain, const char *level, const char *message, mono_bool fatal, void *)
{
	flog ("mono[%s] %s%s", level ? level : "", message ? message : "", fatal ? " (FATAL)" : "");
}

static void
mono_print_cb (const char *s, mono_bool)
{
	flog ("mono: %s", s);
}

// ------------------------------------------------------------------ state
static MonoDomain *g_domain;
static bool g_inited;
static std::vector<std::pair<std::string, const void *>> g_pending_icalls;
static pthread_mutex_t g_icall_lock = PTHREAD_MUTEX_INITIALIZER;
static int g_argc;
static char **g_argv;
static std::string g_runtime_dir, g_game_managed, g_etc_dir, g_forge_dir;

static inline MonoDomain *
D ()
{
	return g_domain ? g_domain : mono_get_root_domain ();
}

// The engine should only hand us classes it got from this API, but be tolerant of a vtable pointer
// (what a MonoObject header points to): a MonoVTable has the domain in its third word, a MonoClass
// has its supertypes array there.
static inline MonoClass *
K (const void *p)
{
	if (!p)
		return NULL;
	void *const *w = (void *const *) p;
	if (g_domain && w [2] == (void *) g_domain)
		return (MonoClass *) w [0];
	return (MonoClass *) p;
}

static bool
file_exists (const std::string &p)
{
	struct stat st;
	return stat (p.c_str (), &st) == 0 && S_ISREG (st.st_mode);
}

static std::string
dir_of (const std::string &p)
{
	size_t i = p.rfind ('/');
	return i == std::string::npos ? std::string (".") : p.substr (0, i);
}

// ------------------------------------------------------------------ signal guard
// Mono's SIGSEGV/SIGBUS handler does the W^X page flips (and NullReferenceExceptions). If anything installs
// its own handler after Mono (crash reporters), put Mono's back in front.
static struct sigaction g_mono_segv, g_mono_bus;

static void
guard_signals (void)
{
	struct sigaction cur;
	if (sigaction (SIGSEGV, NULL, &cur) == 0 && cur.sa_sigaction != g_mono_segv.sa_sigaction) {
		flog ("SIGSEGV handler was replaced; restoring Mono's");
		sigaction (SIGSEGV, &g_mono_segv, NULL);
	}
	if (sigaction (SIGBUS, NULL, &cur) == 0 && cur.sa_sigaction != g_mono_bus.sa_sigaction) {
		flog ("SIGBUS handler was replaced; restoring Mono's");
		sigaction (SIGBUS, &g_mono_bus, NULL);
	}
}

static void *
guard_thread (void *)
{
	for (;;) {
		guard_signals ();
		usleep (200 * 1000);
	}
	return NULL;
}

// ------------------------------------------------------------------ init
API void il2cpp_set_commandline_arguments (int argc, const char *const argv [], const char *basedir)
{
	g_argc = argc;
	g_argv = (char **) argv;
}
API void il2cpp_set_commandline_arguments_utf16 (int argc, const uint16_t *const argv [], const char *basedir) {}
API void il2cpp_set_config (const char *executablePath) { flog ("il2cpp_set_config %s", executablePath ? executablePath : "-"); }
API void il2cpp_set_config_dir (const char *p) { flog ("il2cpp_set_config_dir %s", p ? p : "-"); }
static std::string g_data_dir_arg;
API void il2cpp_set_data_dir (const char *p) { flog ("il2cpp_set_data_dir %s", p ? p : "-"); if (p) g_data_dir_arg = p; }
API void il2cpp_set_default_thread_affinity (int64_t) {}
API void il2cpp_debugger_set_agent_options (const char *) {}
API bool il2cpp_is_debugger_attached () { return false; }

API void il2cpp_add_internal_call (const char *name, const void *method)
{
	pthread_mutex_lock (&g_icall_lock);
	if (g_inited)
		mono_add_internal_call (name, method);
	else
		g_pending_icalls.emplace_back (name, method);
	pthread_mutex_unlock (&g_icall_lock);
}

// Mono comes up once per process: either for the importer (forge_convert_run, before Unity starts) or for the
// game (il2cpp_init). The second caller reuses the domain; the assembly search path is updated for the game.
extern "C" void forge_native_register (void);

// The engine's root: the folder with MonoRuntime/ and Data/ next to UnityFramework.framework. The launcher app sets
// FORGE_ENGINE_ROOT before loading an engine (built in: the .app; downloaded: Documents/Forge/Engines/<line>).
static std::string
bundle_dir (void)
{
	if (const char *e = getenv ("FORGE_ENGINE_ROOT"))
		if (*e)
			return e;
	char exe [2048];
	uint32_t n = sizeof (exe);
	_NSGetExecutablePath (exe, &n);
	return dir_of (exe);
}

// FORGE_CONVERT_DIR: a separately updated importer (ForgeConvert.dll + deps); used when it has ForgeConvert.dll
static std::string g_convert_dir;

static void
pick_convert_dir (void)
{
	g_convert_dir.clear ();
	const char *c = getenv ("FORGE_CONVERT_DIR");
	if (c && *c && access ((std::string (c) + "/ForgeConvert.dll").c_str (), R_OK) == 0)
		g_convert_dir = c;
}

static void
set_search_path (void)
{
	std::string forge = g_convert_dir.empty () ? g_forge_dir : g_convert_dir + ":" + g_forge_dir;
	std::string path = g_runtime_dir + ":" + forge;
	if (!g_game_managed.empty ())
		path = g_runtime_dir + ":" + g_game_managed + ":" + forge;
	mono_set_assemblies_path (path.c_str ());
}

static bool
mono_ensure (const char *domain_name)
{
	if (g_inited)
		return true;
	std::string bundle = bundle_dir ();
	// launcher-provided runtime: Mono class libraries + iOS UnityEngine modules; Forge's own managed code
	// (importer, touch layer); game assemblies from the data dir
	g_runtime_dir = bundle + "/MonoRuntime/Managed";
	g_etc_dir = bundle + "/MonoRuntime/etc";
	g_forge_dir = bundle + "/MonoRuntime/Forge";

	mono_trace_set_log_handler (mono_log_cb, NULL);
	mono_trace_set_print_handler (mono_print_cb);
	mono_trace_set_printerr_handler (mono_print_cb);
	if (getenv ("FORGE_MONO_TRACE"))
		mono_trace_set_level_string ("debug");

	mono_set_dirs (g_runtime_dir.c_str (), g_etc_dir.c_str ());
	set_search_path ();
	mono_config_parse (NULL);
#if FORGE_MONO_NEW
	// etc/mono/config maps System.Native to $mono_libdir/libmono-native.dylib; on iOS it is linked into this image.
	// Global dllmap entries are prepended, so these win over the config's.
	mono_dllmap_insert (NULL, "libmono-native", NULL, "__Internal", NULL);
	mono_dllmap_insert (NULL, "System.Native", NULL, "__Internal", NULL);
	mono_dllmap_insert (NULL, "libSystem.Native", NULL, "__Internal", NULL);
#endif

	struct timespec t0, t1;
	clock_gettime (CLOCK_MONOTONIC, &t0);
	g_domain = mono_jit_init_version (domain_name ? domain_name : "Unity", "v4.0.30319");
	clock_gettime (CLOCK_MONOTONIC, &t1);
	if (!g_domain) {
		flog ("mono_jit_init failed");
		return false;
	}
	if (g_argc > 0)
		mono_runtime_set_main_args (g_argc, g_argv);
	forge_native_register ();

	pthread_mutex_lock (&g_icall_lock);
	g_inited = true;
	for (auto &ic : g_pending_icalls)
		mono_add_internal_call (ic.first.c_str (), ic.second);
	flog ("mono up in %ld ms, %zu internal calls registered so far", (long) ((t1.tv_sec - t0.tv_sec) * 1000 + (t1.tv_nsec - t0.tv_nsec) / 1000000),
	      g_pending_icalls.size ());
	g_pending_icalls.clear ();
	pthread_mutex_unlock (&g_icall_lock);

	sigaction (SIGSEGV, NULL, &g_mono_segv);
	sigaction (SIGBUS, NULL, &g_mono_bus);
	pthread_t th;
	pthread_create (&th, NULL, guard_thread, NULL);
	pthread_detach (th);
	return true;
}

static bool g_unity_inited;

API int il2cpp_init (const char *domain_name)
{
	if (g_unity_inited)
		return 1;
	std::string bundle = bundle_dir ();
	// Unity passes <data>/Managed to il2cpp_set_data_dir; UnityDataBundleDir() is the folder that CONTAINS Data/
	if (const char *env = getenv ("FORGE_GAME_MANAGED"))
		g_game_managed = env;
	else if (!g_data_dir_arg.empty ())
		g_game_managed = g_data_dir_arg;
	else {
		const char *root = UnityDataBundleDir ();
		g_game_managed = std::string (root ? root : bundle.c_str ()) + "/Data/Managed";
	}
	bool reuse = g_inited;
	if (!mono_ensure (domain_name))
		return 0;
	set_search_path ();
	if (reuse)
		mono_thread_attach (g_domain);
	flog ("il2cpp_init(%s) runtime=%s game=%s%s", domain_name ? domain_name : "-", g_runtime_dir.c_str (), g_game_managed.c_str (),
	      reuse ? " (mono already up: importer ran first)" : "");
	g_unity_inited = true;
	return 1;
}

// ------------------------------------------------------------------ importer entry (called by the launcher UI)
// Boots Mono on the calling thread if needed; must first be called on the main thread (forge_mono_boot).
API int forge_mono_boot (void)
{
	return mono_ensure ("Forge") ? 1 : 0;
}

// Runs ForgeConvert.dll: Forge.Convert.Entry.Run(string[] args) -> int, in its own AppDomain that is unloaded
// afterwards, so the importer's assemblies (Cecil, AssetsTools) never meet the game's. Any thread (attached here).
static pthread_mutex_t g_convert_lock = PTHREAD_MUTEX_INITIALIZER;

static int
convert_in (MonoDomain *dom, int argc, const char **argv)
{
	std::string dll = (g_convert_dir.empty () ? g_forge_dir : g_convert_dir) + "/ForgeConvert.dll";
	flog ("importer: %s", dll.c_str ());
	MonoAssembly *a = mono_domain_assembly_open (dom, dll.c_str ());
	if (!a) {
		flog ("cannot load %s", dll.c_str ());
		return -101;
	}
	MonoImage *img = mono_assembly_get_image (a);
	MonoClass *k = mono_class_from_name (img, "Forge.Convert", "Entry");
	MonoMethod *m = k ? mono_class_get_method_from_name (k, "Run", 1) : NULL;
	if (!m) {
		flog ("Forge.Convert.Entry.Run missing");
		return -102;
	}
	MonoArray *arr = mono_array_new (dom, mono_get_string_class (), (uintptr_t) argc);
	for (int i = 0; i < argc; i++)
		forge_setref (arr, i, mono_string_new (dom, argv [i]));
	void *args [1] = { arr };
	MonoObject *exc = NULL;
	MonoObject *ret = mono_runtime_invoke (m, NULL, args, &exc);
	if (exc) {
		MonoString *s = mono_object_to_string (exc, NULL);
		char *u = s ? mono_string_to_utf8 (s) : NULL;
		flog ("importer exception: %s", u ? u : "?");
		if (u)
			mono_free (u);
		return -103;
	}
	return ret ? *(int *) mono_object_unbox (ret) : -104;
}

static int
convert_body (int argc, const char **argv)
{
	pthread_mutex_lock (&g_convert_lock);
	pick_convert_dir ();
	set_search_path ();
	mono_thread_attach (g_domain);
	MonoDomain *child = mono_domain_create_appdomain ((char *) "ForgeImport", NULL);
	int rc;
	if (!child) {
		flog ("importer: no AppDomain, running in the root domain");
		rc = convert_in (g_domain, argc, argv);
	} else {
		mono_domain_set (child, 0);
#if FORGE_MONO_NEW
		// The 2021+ Mono (Boehm) crashes in its thread-exit path (return_freelists) when a thread that converted
		// ends, and unloading the domain aborts the importer's worker threads. So the import domain is kept: its
		// workers stay parked in it for the life of the process, and the importer may use several of them.
		setenv ("FORGE_IMPORT_DOMAIN_KEPT", "1", 1);
#endif
		rc = convert_in (child, argc, argv);
		mono_domain_set (g_domain, 0);
#if !FORGE_MONO_NEW
		mono_domain_unload (child);
#endif
		mono_gc_collect (mono_gc_max_generation ());
	}
	pthread_mutex_unlock (&g_convert_lock);
	flog ("importer finished: %d", rc);
	return rc;
}

#if FORGE_MONO_NEW
// The launcher calls in on a GCD worker thread, which GCD ends a few seconds after it goes idle. On the 2021+ Mono
// (Boehm) a thread that was attached and then ends crashes in GC_destroy_thread_local, typically while the game
// started after the import is booting. So the importer runs on one thread of its own that never ends (64 MB stack
// for the deep typetrees of big shaders); callers hand it the job and wait.
static pthread_mutex_t g_job_m = PTHREAD_MUTEX_INITIALIZER, g_job_caller = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t g_job_c = PTHREAD_COND_INITIALIZER;
static int g_job_state, g_job_argc, g_job_rc;   // state: 0 idle, 1 posted, 2 done
static const char **g_job_argv;

static void *
convert_thread (void *)
{
#ifdef __APPLE__
	pthread_setname_np ("forge-import");
#endif
	pthread_mutex_lock (&g_job_m);
	for (;;) {
		while (g_job_state != 1)
			pthread_cond_wait (&g_job_c, &g_job_m);
		int argc = g_job_argc;
		const char **argv = g_job_argv;
		pthread_mutex_unlock (&g_job_m);
		int rc = convert_body (argc, argv);
		pthread_mutex_lock (&g_job_m);
		g_job_rc = rc;
		g_job_state = 2;
		pthread_cond_broadcast (&g_job_c);
	}
	return NULL;
}

static bool
convert_thread_start (void)
{
	static bool started;
	if (started)
		return true;
	pthread_attr_t at;
	pthread_attr_init (&at);
	pthread_attr_setstacksize (&at, 64 << 20);
	pthread_attr_setdetachstate (&at, PTHREAD_CREATE_DETACHED);
	pthread_t t;
	started = pthread_create (&t, &at, convert_thread, NULL) == 0;
	pthread_attr_destroy (&at);
	if (!started)
		flog ("importer thread: pthread_create failed");
	return started;
}
#endif

API int forge_convert_run (int argc, const char **argv)
{
	if (!mono_ensure ("Forge"))
		return -100;
#if FORGE_MONO_NEW
	pthread_mutex_lock (&g_job_caller);
	if (!convert_thread_start ()) {
		pthread_mutex_unlock (&g_job_caller);
		return -105;
	}
	pthread_mutex_lock (&g_job_m);
	g_job_argc = argc;
	g_job_argv = argv;
	g_job_state = 1;
	pthread_cond_broadcast (&g_job_c);
	while (g_job_state != 2)
		pthread_cond_wait (&g_job_c, &g_job_m);
	int rc = g_job_rc;
	g_job_state = 0;
	pthread_mutex_unlock (&g_job_m);
	pthread_mutex_unlock (&g_job_caller);
	return rc;
#else
	return convert_body (argc, argv);
#endif
}

API void il2cpp_shutdown () { flog ("il2cpp_shutdown"); }

API MonoDomain *il2cpp_domain_get () { return D (); }

API const MonoAssembly *il2cpp_domain_assembly_open (MonoDomain *domain, const char *name)
{
	if (!name)
		return NULL;
	guard_signals ();
	std::string n = name;
	std::string base = n.substr (n.rfind ('/') == std::string::npos ? 0 : n.rfind ('/') + 1);
	std::vector<std::string> cands;
	if (n [0] == '/')
		cands.push_back (n);
	bool has_ext = base.size () > 4 && (base.compare (base.size () - 4, 4, ".dll") == 0 || base.compare (base.size () - 4, 4, ".exe") == 0);
	for (const std::string &dir : { g_runtime_dir, g_game_managed }) {
		cands.push_back (dir + "/" + base);
		if (!has_ext)
			cands.push_back (dir + "/" + base + ".dll");
	}
	for (auto &c : cands) {
		if (!file_exists (c))
			continue;
		MonoAssembly *a = mono_domain_assembly_open (domain ? domain : D (), c.c_str ());
		if (a)
			return a;
		flog ("assembly open failed: %s", c.c_str ());
	}
	// already loaded / resolvable by name (BCL)
	std::string an = has_ext ? base.substr (0, base.size () - 4) : base;
	MonoImageOpenStatus st;
	MonoAssemblyName *aname = mono_assembly_name_new (an.c_str ());
	MonoAssembly *a = aname ? mono_assembly_load (aname, NULL, &st) : NULL;
	if (aname)
		mono_assembly_name_free (aname);
	if (!a)
		flog ("assembly not found: %s", name);
	return a;
}

API const MonoImage *il2cpp_assembly_get_image (const MonoAssembly *a) { return a ? mono_assembly_get_image ((MonoAssembly *) a) : NULL; }
API const MonoImage *il2cpp_get_corlib () { return mono_get_corlib (); }

API const char *il2cpp_image_get_name (const MonoImage *image)
{
	// IL2CPP image names carry the file extension ("UnityEngine.CoreModule.dll")
	const char *f = mono_image_get_filename ((MonoImage *) image);
	if (f && *f) {
		const char *s = strrchr (f, '/');
		return s ? s + 1 : f;
	}
	return mono_image_get_name ((MonoImage *) image);
}

API size_t il2cpp_image_get_class_count (const MonoImage *image)
{
	return (size_t) mono_image_get_table_rows ((MonoImage *) image, MONO_TABLE_TYPEDEF);
}

API const MonoClass *il2cpp_image_get_class (const MonoImage *image, size_t index)
{
	return mono_class_get ((MonoImage *) image, MONO_TOKEN_TYPE_DEF | (uint32_t) (index + 1));
}

// ------------------------------------------------------------------ classes
API MonoClass *il2cpp_class_from_name (const MonoImage *image, const char *ns, const char *name)
{
	return mono_class_from_name ((MonoImage *) image, ns, name);
}
API MonoClass *il2cpp_class_from_type (const MonoType *t) { return t ? mono_class_from_mono_type ((MonoType *) t) : NULL; }
API MonoClass *il2cpp_class_from_system_type (MonoReflectionType *t)
{
	return t ? mono_class_from_mono_type (mono_reflection_type_get_type (t)) : NULL;
}
API void il2cpp_class_for_each (void (*cb) (MonoClass *, void *), void *ud) { mono_unity_class_for_each (cb, ud); }
API const char *il2cpp_class_get_name (MonoClass *k) { return mono_class_get_name (K (k)); }
API const char *il2cpp_class_get_namespace (MonoClass *k) { return mono_class_get_namespace (K (k)); }
API const char *il2cpp_class_get_assemblyname (const MonoClass *k) { return mono_image_get_name (mono_class_get_image (K (k))); }
API const MonoImage *il2cpp_class_get_image (MonoClass *k) { return mono_class_get_image (K (k)); }
API MonoClass *il2cpp_class_get_parent (MonoClass *k) { return mono_class_get_parent (K (k)); }
API MonoClass *il2cpp_class_get_declaring_type (MonoClass *k) { return mono_class_get_nesting_type (K (k)); }
API MonoClass *il2cpp_class_get_element_class (MonoClass *k) { return mono_class_get_element_class (K (k)); }
API const MonoType *il2cpp_class_get_type (MonoClass *k) { return mono_class_get_type (K (k)); }
API const MonoType *il2cpp_class_enum_basetype (MonoClass *k) { return mono_class_enum_basetype (K (k)); }
API int il2cpp_class_get_flags (const MonoClass *k) { return (int) mono_class_get_flags (K (k)); }
API int il2cpp_class_get_rank (const MonoClass *k) { return mono_class_get_rank (K (k)); }
API int32_t il2cpp_class_instance_size (MonoClass *k) { return mono_class_instance_size (K (k)); }
API uint32_t il2cpp_class_get_data_size (const MonoClass *k) { return (uint32_t) mono_class_data_size (K (k)); }
API int il2cpp_class_array_element_size (const MonoClass *k) { return mono_class_array_element_size (K (k)); }
API int il2cpp_array_element_size (const MonoClass *ac) { return mono_array_element_size (K (ac)); }
API bool il2cpp_class_is_abstract (const MonoClass *k) { return (mono_class_get_flags (K (k)) & 0x80) != 0; }
API bool il2cpp_class_is_interface (const MonoClass *k) { return (mono_class_get_flags (K (k)) & 0x20) != 0; }
API bool il2cpp_class_is_valuetype (const MonoClass *k) { return mono_class_is_valuetype (K (k)); }
API bool il2cpp_class_is_enum (const MonoClass *k) { return mono_class_is_enum (K (k)); }
API bool il2cpp_class_is_blittable (const MonoClass *k) { return mono_class_is_blittable (K (k)); }
API bool il2cpp_class_is_generic (const MonoClass *k) { return mono_class_is_generic (K (k)); }
API bool il2cpp_class_is_inflated (const MonoClass *k) { return mono_class_is_inflated (K (k)); }
API bool il2cpp_class_is_subclass_of (MonoClass *k, MonoClass *c, bool ifaces) { return mono_class_is_subclass_of (K (k), K (c), ifaces); }
API bool il2cpp_class_has_parent (MonoClass *k, MonoClass *c) { return mono_class_is_subclass_of (K (k), K (c), false); }
API int il2cpp_class_get_userdata_offset () { return mono_class_get_userdata_offset (); }
API void il2cpp_class_set_userdata (MonoClass *k, void *ud) { mono_class_set_userdata (K (k), ud); }
API MonoClassField *il2cpp_class_get_field_from_name (MonoClass *k, const char *name) { return mono_class_get_field_from_name (K (k), name); }
API MonoClassField *il2cpp_class_get_fields (MonoClass *k, void **iter) { return mono_class_get_fields (K (k), iter); }
API const MonoMethod *il2cpp_class_get_methods (MonoClass *k, void **iter) { return mono_class_get_methods (K (k), iter); }
API MonoClass *il2cpp_class_get_interfaces (MonoClass *k, void **iter) { return mono_class_get_interfaces (K (k), iter); }
API MonoClass *il2cpp_class_get_nested_types (MonoClass *k, void **iter) { return mono_class_get_nested_types (K (k), iter); }
API MonoClass *il2cpp_array_class_get (MonoClass *elem, uint32_t rank) { return mono_array_class_get (K (elem), rank); }

API bool il2cpp_class_has_attribute (MonoClass *k, MonoClass *attr)
{
	MonoCustomAttrInfo *ci = mono_custom_attrs_from_class (K (k));
	if (!ci)
		return false;
	bool r = mono_custom_attrs_has_attr (ci, K (attr));
	mono_custom_attrs_free (ci);
	return r;
}

// ------------------------------------------------------------------ custom attributes
API MonoCustomAttrInfo *il2cpp_custom_attrs_from_class (MonoClass *k) { return mono_custom_attrs_from_class (K (k)); }
API MonoCustomAttrInfo *il2cpp_custom_attrs_from_method (const MonoMethod *m) { return mono_custom_attrs_from_method ((MonoMethod *) m); }
API bool il2cpp_custom_attrs_has_attr (MonoCustomAttrInfo *ci, MonoClass *k) { return ci && mono_custom_attrs_has_attr (ci, K (k)); }
API MonoObject *il2cpp_custom_attrs_get_attr (MonoCustomAttrInfo *ci, MonoClass *k) { return ci ? mono_custom_attrs_get_attr (ci, K (k)) : NULL; }
API MonoArray *il2cpp_custom_attrs_construct (MonoCustomAttrInfo *ci) { return ci ? mono_custom_attrs_construct (ci) : NULL; }
API void il2cpp_custom_attrs_free (MonoCustomAttrInfo *ci)
{
	if (ci)
		mono_custom_attrs_free (ci);
}

// ------------------------------------------------------------------ fields
API const char *il2cpp_field_get_name (MonoClassField *f) { return mono_field_get_name (f); }
API int il2cpp_field_get_flags (MonoClassField *f) { return (int) mono_field_get_flags (f); }
API size_t il2cpp_field_get_offset (MonoClassField *f) { return mono_field_get_offset (f); }
API MonoClass *il2cpp_field_get_parent (MonoClassField *f) { return mono_field_get_parent (f); }
API const MonoType *il2cpp_field_get_type (MonoClassField *f) { return mono_field_get_type (f); }
API bool il2cpp_field_is_literal (MonoClassField *f) { return (mono_field_get_flags (f) & 0x40) != 0; }
API bool il2cpp_field_has_attribute (MonoClassField *f, MonoClass *attr)
{
	MonoCustomAttrInfo *ci = mono_custom_attrs_from_field (mono_field_get_parent (f), f);
	if (!ci)
		return false;
	bool r = mono_custom_attrs_has_attr (ci, K (attr));
	mono_custom_attrs_free (ci);
	return r;
}
API void il2cpp_field_set_value (MonoObject *obj, MonoClassField *f, void *value) { mono_field_set_value (obj, f, value); }
API void il2cpp_field_set_value_object (MonoObject *obj, MonoClassField *f, MonoObject *value)
{
	MonoType *t = mono_field_get_type (f);
	MonoClass *fk = mono_class_from_mono_type (t);
	if (value && !mono_type_is_byref (t) && mono_class_is_valuetype (fk))
		mono_field_set_value (obj, f, mono_object_unbox (value));
	else
		mono_field_set_value (obj, f, &value);
}

// ------------------------------------------------------------------ methods
static MonoMethodSignature *
sig_of (const MonoMethod *m)
{
	return mono_method_signature ((MonoMethod *) m);
}

API MonoClass *il2cpp_method_get_class (const MonoMethod *m) { return mono_method_get_class ((MonoMethod *) m); }
API const char *il2cpp_method_get_name (const MonoMethod *m) { return mono_method_get_name ((MonoMethod *) m); }
API uint32_t il2cpp_method_get_param_count (const MonoMethod *m)
{
	MonoMethodSignature *s = sig_of (m);
	return s ? mono_signature_get_param_count (s) : 0;
}
API const MonoType *il2cpp_method_get_param (const MonoMethod *m, uint32_t index)
{
	MonoMethodSignature *s = sig_of (m);
	if (!s)
		return NULL;
	void *it = NULL;
	MonoType *t;
	uint32_t i = 0;
	while ((t = mono_signature_get_params (s, &it))) {
		if (i++ == index)
			return t;
	}
	return NULL;
}
API const MonoType *il2cpp_method_get_return_type (const MonoMethod *m)
{
	MonoMethodSignature *s = sig_of (m);
	return s ? mono_signature_get_return_type (s) : NULL;
}
API bool il2cpp_method_is_instance (const MonoMethod *m)
{
	uint32_t iflags;
	return (mono_method_get_flags ((MonoMethod *) m, &iflags) & 0x10) == 0;
}
API bool il2cpp_method_is_generic (const MonoMethod *m) { return unity_mono_method_is_generic ((MonoMethod *) m); }
API bool il2cpp_method_is_inflated (const MonoMethod *m) { return unity_mono_method_is_inflated ((MonoMethod *) m); }
API bool il2cpp_method_has_attribute (const MonoMethod *m, MonoClass *attr)
{
	MonoCustomAttrInfo *ci = mono_custom_attrs_from_method ((MonoMethod *) m);
	if (!ci)
		return false;
	bool r = mono_custom_attrs_has_attr (ci, K (attr));
	mono_custom_attrs_free (ci);
	return r;
}
API const MonoMethod *il2cpp_method_get_from_reflection (const MonoReflectionMethod *rm)
{
	// MonoReflectionMethod = { MonoObject object; MonoMethod *method; ... } (not exported by Unity's mono)
	return rm ? *(MonoMethod * const *) ((const char *) rm + sizeof (MonoObject)) : NULL;
}
API MonoReflectionMethod *il2cpp_method_get_object (const MonoMethod *m, MonoClass *refclass)
{
	return mono_method_get_object (D (), (MonoMethod *) m, K (refclass));
}

// ------------------------------------------------------------------ objects
API MonoClass *il2cpp_object_get_class (MonoObject *o) { return mono_object_get_class (o); }
API uint32_t il2cpp_object_get_size (MonoObject *o) { return mono_object_get_size (o); }
API const MonoMethod *il2cpp_object_get_virtual_method (MonoObject *o, const MonoMethod *m)
{
	return mono_object_get_virtual_method (o, (MonoMethod *) m);
}
API uint32_t il2cpp_object_header_size () { return 2 * sizeof (void *); }
API uint32_t il2cpp_array_object_header_size () { return 4 * sizeof (void *); }
API uint32_t il2cpp_offset_of_array_length_in_array_object_header () { return 3 * sizeof (void *); }
API uint32_t il2cpp_offset_of_array_bounds_in_array_object_header () { return 2 * sizeof (void *); }
API uint32_t il2cpp_allocation_granularity () { return mono_unity_allocation_granularity (); }
API MonoObject *il2cpp_object_new (const MonoClass *k) { return mono_object_new (D (), K (k)); }
API void *il2cpp_object_unbox (MonoObject *o) { return mono_object_unbox (o); }
API MonoObject *il2cpp_value_box (MonoClass *k, void *data) { return mono_value_box (D (), K (k), data); }

API MonoArray *il2cpp_array_new (MonoClass *elem, uintptr_t n) { return mono_array_new (D (), K (elem), n); }
API MonoArray *il2cpp_array_new_full (MonoClass *ac, uintptr_t *lengths, intptr_t *lower_bounds)
{
	return mono_array_new_full (D (), K (ac), lengths, lower_bounds);
}
API uint32_t il2cpp_array_length (MonoArray *a) { return (uint32_t) mono_array_length (a); }

API MonoString *il2cpp_string_new_len (const char *s, uint32_t len) { return mono_string_new_len (D (), s, len); }
API MonoString *il2cpp_string_new_utf16 (const mono_unichar2 *s, int32_t len) { return mono_string_new_utf16 (D (), s, len); }
API MonoString *il2cpp_string_new_wrapper (const char *s) { return mono_string_new_wrapper (s); }
API mono_unichar2 *il2cpp_string_chars (MonoString *s) { return mono_string_chars (s); }
API int32_t il2cpp_string_length (MonoString *s) { return mono_string_length (s); }

// ------------------------------------------------------------------ invocation / exceptions
static void *
this_arg (const MonoMethod *m, void *obj)
{
	// IL2CPP takes boxed value types as `this`; Mono wants a pointer to the value itself.
	if (obj && mono_class_is_valuetype (mono_method_get_class ((MonoMethod *) m)))
		return mono_object_unbox ((MonoObject *) obj);
	return obj;
}

API MonoObject *il2cpp_runtime_invoke (const MonoMethod *m, void *obj, void **params, MonoObject **exc)
{
	if (exc)
		*exc = NULL;
	return mono_runtime_invoke ((MonoMethod *) m, this_arg (m, obj), params, exc);
}

API MonoObject *il2cpp_runtime_invoke_convert_args (const MonoMethod *m, void *obj, MonoObject **params, int n, MonoObject **exc)
{
	if (exc)
		*exc = NULL;
	MonoArray *arr = mono_array_new (D (), mono_get_object_class (), n);
	for (int i = 0; i < n; i++)
		forge_setref (arr, i, params [i]);
	return mono_runtime_invoke_array ((MonoMethod *) m, this_arg (m, obj), arr, exc);
}

API void il2cpp_runtime_object_init (MonoObject *o) { mono_runtime_object_init (o); }
API void il2cpp_runtime_object_init_exception (MonoObject *o, MonoObject **exc)
{
	if (exc)
		*exc = NULL;
	MonoMethod *ctor = mono_class_get_method_from_name (mono_object_get_class (o), ".ctor", 0);
	if (ctor)
		mono_runtime_invoke (ctor, o, NULL, exc);
}
API void il2cpp_runtime_unhandled_exception_policy_set (int policy) { mono_runtime_unhandled_exception_policy_set (policy); }

API MonoException *il2cpp_exception_from_name_msg (const MonoImage *image, const char *ns, const char *name, const char *msg)
{
	return mono_exception_from_name_msg ((MonoImage *) image, ns, name, msg);
}
API MonoException *il2cpp_get_exception_argument_null (const char *arg) { return mono_get_exception_argument_null (arg); }
API __attribute__((noreturn)) void il2cpp_raise_exception (MonoException *ex)
{
	mono_raise_exception (ex);
	abort ();
}
API void il2cpp_unhandled_exception (MonoObject *ex) { mono_unhandled_exception (ex); }

// ------------------------------------------------------------------ types
API int il2cpp_type_get_type (const MonoType *t) { return mono_type_get_type ((MonoType *) t); }
API bool il2cpp_type_is_byref (const MonoType *t) { return mono_type_is_byref ((MonoType *) t); }
API uint32_t il2cpp_type_get_attrs (const MonoType *t) { return mono_type_get_attrs ((MonoType *) t); }
API bool il2cpp_type_is_static (const MonoType *t) { return (mono_type_get_attrs ((MonoType *) t) & 0x10) != 0; }
API bool il2cpp_type_is_pointer_type (const MonoType *t) { return mono_type_get_type ((MonoType *) t) == MONO_TYPE_PTR; }
API bool il2cpp_type_equals (const MonoType *a, const MonoType *b) { return mono_metadata_type_equal ((MonoType *) a, (MonoType *) b); }
API char *il2cpp_type_get_name (const MonoType *t) { return forge_type_name_full ((MonoType *) t, 0 /* IL */); }
API char *il2cpp_type_get_assembly_qualified_name (const MonoType *t) { return forge_type_name_full ((MonoType *) t, 3); }
API void il2cpp_type_get_name_chunked (const MonoType *t, void (*cb) (void *, void *), void *ud)
{
	char *n = forge_type_name_full ((MonoType *) t, 0);
	if (n) {
		cb (n, ud);
		mono_free (n);
	}
}
API MonoObject *il2cpp_type_get_object (const MonoType *t) { return (MonoObject *) mono_type_get_object (D (), (MonoType *) t); }
API MonoClass *il2cpp_type_get_class_or_element_class (const MonoType *t)
{
	MonoClass *k = mono_class_from_mono_type ((MonoType *) t);
	int tt = mono_type_get_type ((MonoType *) t);
	if (k && (tt == MONO_TYPE_ARRAY || tt == MONO_TYPE_SZARRAY))
		return mono_class_get_element_class (k);
	return k;
}

// ------------------------------------------------------------------ GC
API void il2cpp_free (void *p) { mono_free (p); }
API void il2cpp_gc_collect (int maxgen) { mono_gc_collect (maxgen); }
API int32_t il2cpp_gc_collect_a_little () { return mono_gc_collect_a_little (); }
API void il2cpp_gc_start_incremental_collection () { mono_gc_start_incremental_collection (); }
API int64_t il2cpp_gc_get_heap_size () { return mono_gc_get_heap_size (); }
API int64_t il2cpp_gc_get_used_size () { return mono_gc_get_used_size (); }
API int64_t il2cpp_gc_get_max_time_slice_ns () { return mono_gc_get_max_time_slice_ns (); }
API void il2cpp_gc_set_max_time_slice_ns (int64_t ns) { mono_gc_set_max_time_slice_ns (ns); }
API bool il2cpp_gc_is_incremental () { return mono_gc_is_incremental (); }
API void il2cpp_gc_set_mode (int mode) { mono_unity_gc_set_mode (mode); }
API void il2cpp_gc_foreach_heap (void (*cb) (void *, void *), void *ud) { mono_unity_gc_heap_foreach (cb, ud); }
API void il2cpp_gc_wbarrier_set_field (MonoObject *obj, void **target, void *value)
{
	mono_gc_wbarrier_set_field (obj, target, (MonoObject *) value);
}
API void il2cpp_stop_gc_world () { GC_stop_world_external (); }
API void il2cpp_start_gc_world () { GC_start_world_external (); }

#if FORGE_MONO_NEW
// 2021.2+ engines: Il2CppGCHandle is a pointer (bit 0 tags weak handles) and the newer Mono's handles are pointers
// too. The legacy uint32 mono_gchandle_* calls truncate them, and Unity's first gchandle_free then crashes.
extern "C" void *forge_gch_new (MonoObject *, mono_bool) __asm__ ("_mono_gchandle_new_v2");
extern "C" void *forge_gch_new_weak (MonoObject *, mono_bool) __asm__ ("_mono_gchandle_new_weakref_v2");
extern "C" MonoObject *forge_gch_target (void *) __asm__ ("_mono_gchandle_get_target_v2");
extern "C" void forge_gch_free (void *) __asm__ ("_mono_gchandle_free_v2");
API void *il2cpp_gchandle_new (MonoObject *o, bool pinned) { return forge_gch_new (o, pinned); }
API void *il2cpp_gchandle_new_weakref (MonoObject *o, bool track) { return forge_gch_new_weak (o, track); }
API MonoObject *il2cpp_gchandle_get_target (void *h) { return h ? forge_gch_target (h) : nullptr; }
API void il2cpp_gchandle_free (void *h) { if (h) forge_gch_free (h); }
#else
API uint32_t il2cpp_gchandle_new (MonoObject *o, bool pinned) { return mono_gchandle_new (o, pinned); }
API uint32_t il2cpp_gchandle_new_weakref (MonoObject *o, bool track) { return mono_gchandle_new_weakref (o, track); }
API MonoObject *il2cpp_gchandle_get_target (uint32_t h) { return mono_gchandle_get_target (h); }
API void il2cpp_gchandle_free (uint32_t h) { mono_gchandle_free (h); }
#endif
API void il2cpp_gchandle_foreach_get_target (void (*cb) (void *, void *), void *ud) { mono_unity_gc_handles_foreach_get_target (cb, ud); }

#if !FORGE_MONO_NEW
API void *il2cpp_unity_liveness_calculation_begin (MonoClass *filter, int max, void (*cb) (void **, int, void *), void *ud,
                                                  void (*on_start) (void), void (*on_stop) (void))
{
	return mono_unity_liveness_calculation_begin (K (filter), (guint) max, cb, ud, on_start, on_stop);
}
API void il2cpp_unity_liveness_calculation_end (void *s) { mono_unity_liveness_calculation_end (s); }
#else
API void *il2cpp_unity_liveness_allocate_struct (MonoClass *filter, int max, void (*cb) (void **, int, void *), void *ud,
                                                void *(*realloc_cb) (void *, uint32_t, void *))
{
	return mono_unity_liveness_allocate_struct (K (filter), (guint) max, cb, ud, realloc_cb);
}
API void il2cpp_unity_liveness_finalize (void *s) { mono_unity_liveness_finalize (s); }
API void il2cpp_unity_liveness_free_struct (void *s) { mono_unity_liveness_free_struct (s); }
// the player calls the generated codegen registration; under Mono there is nothing to register
static void forge_no_codegen () {}
extern "C" void (*g_CodegenRegistration) () = forge_no_codegen;
#endif
#if FORGE_MONO_NEW
// Unity 6 player API additions
extern "C" void GC_disable (void);
extern "C" void GC_enable (void);
API void il2cpp_gc_disable () { GC_disable (); }
API void il2cpp_gc_enable () { GC_enable (); }
API size_t il2cpp_memory_pool_get_region_size () { return 0; }
API void il2cpp_memory_pool_set_region_size (size_t) {}
API void il2cpp_set_memory_callbacks (void *) {}
API void il2cpp_native_stack_trace (const MonoObject *, uintptr_t **addrs, int *n, char **uuid, char **name)
{
	if (addrs) *addrs = NULL;
	if (n) *n = 0;
	if (uuid) *uuid = NULL;
	if (name) *name = NULL;
}
API char *il2cpp_type_get_reflection_name (const MonoType *t) { return forge_type_name_full ((MonoType *) t, 1 /* reflection */); }
API void il2cpp_field_get_value (MonoObject *obj, MonoClassField *f, void *value) { mono_field_get_value (obj, f, value); }
API MonoClassField *il2cpp_field_get_from_reflection (const MonoObject *rf)
{
	// MonoReflectionField = { MonoObject object; MonoClass *klass; MonoClassField *field; ... }
	return rf ? *(MonoClassField * const *) ((const char *) rf + sizeof (MonoObject) + sizeof (void *)) : NULL;
}
API MonoObject *il2cpp_field_get_object (MonoClassField *f, MonoClass *refclass)
{
	return (MonoObject *) mono_field_get_object (D (), refclass ? refclass : mono_field_get_parent (f), f);
}
#endif
API void il2cpp_unity_liveness_calculation_from_root (MonoObject *root, void *s) { mono_unity_liveness_calculation_from_root (root, s); }
API void il2cpp_unity_liveness_calculation_from_statics (void *s) { mono_unity_liveness_calculation_from_statics (s); }

// ------------------------------------------------------------------ threads / misc
API MonoThread *il2cpp_thread_attach (MonoDomain *d) { return mono_thread_attach (d ? d : D ()); }
API MonoThread *il2cpp_thread_current ()
{
	if (!g_inited || !mono_thread_internal_current ())
		return NULL;
	return mono_thread_current ();
}
API void il2cpp_thread_detach (MonoThread *t)
{
	if (t)
		mono_thread_detach (t);
}

API void il2cpp_unity_install_unitytls_interface (const void *iface) { mono_unity_install_unitytls_interface ((void *) iface); }

// For the launcher UI / diagnostics.
API void forge_runtime_info (char *buf, size_t n)
{
	void *start = NULL;
	size_t size = 0, used = 0;
	mono_forge_code_arena_info (&start, &size, &used);
	snprintf (buf, n, "Mono JIT (unity-2020.3-mbe), code arena %zu MB reserved, %zu KB used", size >> 20, used >> 10);
}
