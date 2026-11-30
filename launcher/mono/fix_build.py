#!/usr/bin/env python3
"""Source fixups so Unity's 2020.3 mono fork builds with a current Xcode/iOS SDK. Usage: fix_build.py <root>"""
import sys, pathlib
root = pathlib.Path(sys.argv[1])

def sub(rel, old, new):
    p = root / rel; s = p.read_text()
    if new in s: return
    if old not in s: print(f"fix_build: {rel}: not needed on this branch"); return
    p.write_text(s.replace(old, new)); print(f"fixed {rel}")

# objc2 runtime: struct objc_super member is super_class
# (newer branches test __OBJC2__, which plain C on iOS doesn't define: same fix)
sub('mono/utils/mono-threads-mach-helper.c', 'super.class = nsobject;', 'super.super_class = nsobject; /* forge: objc2 */')

# Unity's Apple-silicon JIT write-protect state is declared only for TARGET_OSX in mini-arm64.h
sub('mono/mini/mini-arm64.c',
    '#if defined(__APPLE__)\n__thread jit_protect_mode',
    '#if defined(TARGET_OSX) /* forge */\n__thread jit_protect_mode')

# 2021+ branches: configure adds -Werror (and -Werror=...) flags; current SDKs deprecate APIs these branches use
# (asl_log, ...). Keep warnings as warnings: -Wno-error last on the command line wins.
import os
if os.environ.get('MONO_LINE', '2020.3') != '2020.3':
    p = root / 'configure.ac'; s = p.read_text()
    if 'forge: no -Werror' not in s:
        i = s.index('\nAC_SUBST(CFLAGS)\n')
        s = s[:i] + '\n# forge: no -Werror\nCFLAGS="$CFLAGS -Wno-error"\nCXXFLAGS="$CXXFLAGS -Wno-error"\n' + s[i:]
        p.write_text(s); print("fixed configure.ac (-Wno-error)")
    # asl(3) is deprecated on iOS (an error with these branches' flags): use the os_log path watchOS uses
    sub('mono/utils/mono-log-darwin.c', '|| defined(HOST_MACCAT)\n', '|| defined(HOST_MACCAT) || defined(HOST_IOS) /* forge */\n')
    # stdbool turns 'bool' into '_Bool' before the token paste in ICALL_SIG_TYPE_ ## t
    sub('mono/metadata/icall.c', '\tICALL_SIG_TYPE_boolean  = ICALL_SIG_TYPE_bool,\n', '\tICALL_SIG_TYPE_boolean  = ICALL_SIG_TYPE_bool,\n\tICALL_SIG_TYPE__Bool    = ICALL_SIG_TYPE_bool, /* forge */\n')
    # bdwgc: a thread that ends hands its thread-local free lists back by walking them, and on iOS that walk hits a
    # bad link and crashes (GC_destroy_thread_local, any Mono-attached thread: Unity workers, the importer). Drop the
    # lists instead: their objects are unmarked, so the next collection's sweep reclaims them.
    sub('external/bdwgc/thread_local_alloc.c',
        '        return_freelists(p -> _freelists[k], GC_obj_kinds[k].ok_freelist);',
        '        forge_drop_freelists(p -> _freelists[k]); /* forge */')
    sub('external/bdwgc/thread_local_alloc.c',
        '        return_freelists(p -> gcj_freelists, (void **)GC_gcjobjfreelist);',
        '        forge_drop_freelists(p -> gcj_freelists); /* forge */')
    sub('external/bdwgc/thread_local_alloc.c',
        '/* We hold the allocator lock.  */\nGC_INNER void GC_destroy_thread_local(GC_tlfs p)',
        'static void forge_drop_freelists(void **fl) /* forge */\n{\n    int i;\n    for (i = 0; i < TINY_FREELISTS; ++i) fl[i] = (ptr_t)HBLKSIZE;\n}\n\n/* We hold the allocator lock.  */\nGC_INNER void GC_destroy_thread_local(GC_tlfs p)')
