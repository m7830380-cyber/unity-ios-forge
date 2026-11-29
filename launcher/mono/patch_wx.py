#!/usr/bin/env python3
"""Make Mono's JIT work under iOS "Open with JIT" (CS_DEBUGGED) on iOS 16.

Probe results on the target device: RWX pages get the app killed even with JIT enabled, but RW->RX
mprotect flips work, and so does flipping pages lazily from a SIGSEGV/SIGBUS handler while other
threads keep executing the page (probe S6).

So: every executable allocation Mono makes (code manager chunks via mono_valloc, dlmalloc segments for
dynamic methods) comes from one RW arena. A write to an RX arena page faults -> page becomes RW; executing
an RW arena page faults -> page becomes RX (+ icache flush). The check runs first thing in Mono's own
SIGSEGV/SIGBUS handler; faults outside the arena go on to Mono's normal handling (NullReferenceException etc).

Usage: patch_wx.py <mono source root>
"""
import sys, pathlib

root = pathlib.Path(sys.argv[1])

def patch(rel, old, new, count=1):
    p = root / rel
    s = p.read_text()
    if 'FORGE_WX' in s and new in s:
        return
    n = s.count(old)
    if n < count:
        sys.exit(f"patch_wx: anchor not found in {rel}: {old[:60]!r}")
    p.write_text(s.replace(old, new, count))
    print(f"patched {rel}")

GUARD = '#if defined(TARGET_IOS) && defined(__arm64__) && !defined(DISABLE_JIT)'

ARENA = GUARD + r'''
#define FORGE_WX 1
#include <pthread.h>
#include <libkern/OSCacheControl.h>

static char *forge_arena;
static size_t forge_arena_size, forge_arena_pos, forge_pg;
static pthread_mutex_t forge_lock = PTHREAD_MUTEX_INITIALIZER;
#define FORGE_MAX_FREE 1024
static struct { char *p; size_t n; } forge_free_list [FORGE_MAX_FREE];
static int forge_nfree;

void *
mono_forge_code_alloc (size_t length)
{
	char *res = NULL;
	pthread_mutex_lock (&forge_lock);
	if (!forge_arena) {
		forge_pg = (size_t) getpagesize ();
		for (size_t sz = (size_t) 1 << 30; sz >= ((size_t) 64 << 20) && !forge_arena; sz >>= 1) {
			void *p = mmap (NULL, sz, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANON, -1, 0);
			if (p != MAP_FAILED) {
				forge_arena = (char *) p;
				forge_arena_size = sz;
			}
		}
	}
	length = (length + forge_pg - 1) & ~(forge_pg - 1);
	if (forge_arena) {
		for (int i = 0; i < forge_nfree; i++) {
			if (forge_free_list [i].n == length) {
				res = forge_free_list [i].p;
				forge_free_list [i] = forge_free_list [--forge_nfree];
				mprotect (res, length, PROT_READ | PROT_WRITE);
				memset (res, 0, length);
				break;
			}
		}
		if (!res && forge_arena_pos + length <= forge_arena_size) {
			res = forge_arena + forge_arena_pos;
			forge_arena_pos += length;
		}
	}
	pthread_mutex_unlock (&forge_lock);
	return res;
}

int
mono_forge_code_free (void *addr, size_t length)
{
	char *a = (char *) addr;
	if (!forge_arena || a < forge_arena || a >= forge_arena + forge_arena_size)
		return 0;
	pthread_mutex_lock (&forge_lock);
	if (forge_nfree < FORGE_MAX_FREE) {
		forge_free_list [forge_nfree].p = a;
		forge_free_list [forge_nfree].n = (length + forge_pg - 1) & ~(forge_pg - 1);
		forge_nfree++;
	}
	pthread_mutex_unlock (&forge_lock);
	return 1;
}

/* Called first thing from the SIGSEGV/SIGBUS handler. Returns 1 if the fault was a W^X flip. */
int
mono_forge_wx_fault (void *addr, void *pc)
{
	char *a = (char *) addr;
	if (!forge_arena || a < forge_arena || a >= forge_arena + forge_arena_size)
		return 0;
	char *page = (char *) ((uintptr_t) a & ~(uintptr_t) (forge_pg - 1));
	if (a == (char *) pc) {
		if (mprotect (page, forge_pg, PROT_READ | PROT_EXEC) != 0)
			return 0;
		sys_icache_invalidate (page, forge_pg);
	} else {
		if (mprotect (page, forge_pg, PROT_READ | PROT_WRITE) != 0)
			return 0;
	}
	return 1;
}

/* For the embedder: arena bounds and usage. */
void
mono_forge_code_arena_info (void **start, size_t *size, size_t *used)
{
	*start = forge_arena; *size = forge_arena_size; *used = forge_arena_pos;
}
#endif

'''

# --- mono-mmap.c: arena + route RWX valloc/vfree through it (posix implementation only) ---
mm = 'mono/utils/mono-mmap.c'
s = (root / mm).read_text()
if 'FORGE_WX' not in s:
    anchor = 'void*\nmono_valloc (void *addr, size_t length, int flags, MonoMemAccountType type)\n{'
    i = s.find(anchor)
    if i < 0:
        sys.exit('patch_wx: mono_valloc not found')
    s = s[:i] + ARENA + s[i:]
    # first mono_valloc after the arena = the posix one
    j = s.find(anchor, i + len(ARENA))
    body_start = j + len(anchor)
    k = s.find('if (!mono_valloc_can_alloc (length))', body_start)
    s = s[:k] + ('#ifdef FORGE_WX\n\tif ((flags & MONO_MMAP_EXEC) && (flags & MONO_MMAP_WRITE))\n'
                 '\t\treturn mono_forge_code_alloc (length);\n#endif\n\t') + s[k:]
    vf = 'int\nmono_vfree (void *addr, size_t length, MonoMemAccountType type)\n{'
    j = s.find(vf, i + len(ARENA))
    if j < 0:
        sys.exit('patch_wx: mono_vfree not found')
    j += len(vf)
    s = s[:j] + '\n#ifdef FORGE_WX\n\tif (mono_forge_code_free (addr, length))\n\t\treturn 0;\n#endif' + s[j:]
    (root / mm).write_text(s)
    print(f'patched {mm}')

# --- dlmalloc.c (dynamic-method code): its own mmap(RWX) -> arena ---
patch('mono/utils/dlmalloc.c',
      '#define DIRECT_MMAP(s)       CALL_MMAP(s)\n#else /* WIN32 */',
      '''#define DIRECT_MMAP(s)       CALL_MMAP(s)
#if defined(__APPLE__) && defined(__arm64__)
#include <TargetConditionals.h>
#if TARGET_OS_IPHONE
/* FORGE_WX: code memory must come from the W^X arena (see mono-mmap.c) */
extern void *mono_forge_code_alloc (size_t);
extern int mono_forge_code_free (void *, size_t);
static void *forge_dl_mmap (size_t s) { void *p = mono_forge_code_alloc (s); return p ? p : MFAIL; }
#undef CALL_MMAP
#undef CALL_MUNMAP
#undef DIRECT_MMAP
#define CALL_MMAP(s)         forge_dl_mmap (s)
#define CALL_MUNMAP(a, s)    (mono_forge_code_free ((a), (s)) ? 0 : -1)
#define DIRECT_MMAP(s)       CALL_MMAP(s)
#endif
#endif
#else /* WIN32 */''')

# --- mini-runtime.c: flip check at the very top of the SIGSEGV/SIGBUS handler ---
rt = 'mono/mini/mini-runtime.c'
s = (root / rt).read_text()
if 'FORGE_WX' not in s:
    h = s.find('MONO_SIG_HANDLER_FUNC (, mono_sigsegv_signal_handler)')
    if h < 0:
        sys.exit('patch_wx: sigsegv handler not found')
    g = s.find('MONO_SIG_HANDLER_GET_CONTEXT;', h)
    g += len('MONO_SIG_HANDLER_GET_CONTEXT;')
    hook = '\n' + GUARD + '''
	/* FORGE_WX */
	{
		extern int mono_forge_wx_fault (void *, void *);
		if (mono_forge_wx_fault (MONO_SIG_HANDLER_GET_INFO ()->si_addr, (void *) ((ucontext_t *) ctx)->uc_mcontext->__ss.__pc))
			return;
	}
#endif
'''
    s = s[:g] + hook + s[g:]
    s = s.replace('#include <config.h>', '#include <config.h>\n' + GUARD + '\n#include <sys/ucontext.h>\n#endif', 1) \
        if '#include <config.h>' in s else s.replace('#include "config.h"', '#include "config.h"\n' + GUARD + '\n#include <sys/ucontext.h>\n#endif', 1)
    (root / rt).write_text(s)
    print(f'patched {rt}')
