#!/usr/bin/env python3
"""Source fixups so Unity's 2020.3 mono fork builds with a current Xcode/iOS SDK. Usage: fix_build.py <root>"""
import sys, pathlib
root = pathlib.Path(sys.argv[1])

def sub(rel, old, new):
    p = root / rel; s = p.read_text()
    if new in s: return
    if old not in s: sys.exit(f"fix_build: anchor not found in {rel}: {old!r}")
    p.write_text(s.replace(old, new)); print(f"fixed {rel}")

# objc2 runtime: struct objc_super member is super_class
sub('mono/utils/mono-threads-mach-helper.c', 'super.class = nsobject;', 'super.super_class = nsobject; /* forge: objc2 */')
