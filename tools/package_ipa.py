"""Build the final IPA from the CI shell IPA plus the converted game data.

  python tools/package_ipa.py --shell shell.ipa --work <convert_data --out dir> [--layout layout.json] --out Game.ipa

The IPA is written entry by entry: the shell's files are copied as they are (compressed bytes, no recompression)
except the game files it only has as placeholders (its own globalgamemanagers / level* / sharedassets* /
resources.* / unity_builtin_extra), then every converted file of <work>/Data goes into the app's Data folder.
RuntimeInitializeOnLoads.json is the union of the shell's (forge touch layer) and the retail game's, minus
assemblies that are not in the build. An optional default touch layout goes to Data/Raw/forge-layout.json.
From the PEAK port's packager.

The IPA contains the game: it may only ever be published to the PRIVATE repo.
"""
import argparse, json, os, re, struct, sys, time, zipfile

# shell Data files replaced by the game's (converted) ones
SHELL_GAME_FILE = re.compile(r'^(level\d+|sharedassets\d+\.(assets|resource)|resources\.(assets|resource)|globalgamemanagers(\.assets)?|Resources/unity_builtin_extra)(\.resS)?$')


def copy_raw(src, info, dst, name):
    """Copies one entry's stored bytes from zip `src` into zip `dst` under `name` (no recompression)."""
    src.fp.seek(info.header_offset)
    h = src.fp.read(30)
    if h[:4] != b'PK\x03\x04':
        raise ValueError('bad local header for ' + info.filename)
    n, e = struct.unpack('<HH', h[26:30])
    src.fp.seek(info.header_offset + 30 + n + e)
    zi = zipfile.ZipInfo(name, date_time=info.date_time)
    zi.compress_type = info.compress_type
    zi.CRC, zi.compress_size, zi.file_size = info.CRC, info.compress_size, info.file_size
    zi.external_attr, zi.create_system = info.external_attr, info.create_system
    zi.flag_bits = info.flag_bits & ~0x08            # sizes are in the header, no data descriptor
    zi.header_offset = dst.fp.tell()
    zip64 = zi.file_size > zipfile.ZIP64_LIMIT or zi.compress_size > zipfile.ZIP64_LIMIT
    dst.fp.write(zi.FileHeader(zip64))
    left = info.compress_size
    while left:
        chunk = src.fp.read(min(left, 1 << 22))
        if not chunk:
            raise IOError('truncated entry ' + info.filename)
        dst.fp.write(chunk)
        left -= len(chunk)
    dst.filelist.append(zi)
    dst.NameToInfo[zi.filename] = zi
    dst.start_dir = dst.fp.tell()
    dst._didModify = True


def merge_rtiol(shell_json, scripting_json, retail_path):
    shell = json.loads(shell_json) if shell_json else {'root': []}
    names = set(json.loads(scripting_json)['names']) if scripting_json else None
    retail = json.load(open(retail_path)) if retail_path and os.path.exists(retail_path) else {'root': []}
    key = lambda e: (e['assemblyName'], e['nameSpace'], e['className'], e['methodName'])
    seen = {key(e) for e in shell['root']}
    added = skipped = 0
    for e in retail['root']:
        if key(e) in seen:
            continue
        if names is not None and e['assemblyName'] + '.dll' not in names:
            skipped += 1
            continue
        shell['root'].append(e)
        seen.add(key(e))
        added += 1
    forge = [e['assemblyName'] for e in shell['root'] if e['assemblyName'].startswith('Forge')]
    print(f'RuntimeInitializeOnLoads: +{added} game entries ({skipped} for assemblies not in the build), forge hooks: {len(forge)}')
    if not forge:
        raise SystemExit('the shell has no ForgeTouch init hook - plugins missing from the shell build?')
    return json.dumps(shell)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--shell', required=True)
    ap.add_argument('--work', required=True)
    ap.add_argument('--layout', default=None)
    ap.add_argument('--out', required=True)
    a = ap.parse_args()

    conv = os.path.join(a.work, 'Data')
    if not os.path.exists(os.path.join(conv, 'globalgamemanagers')):
        sys.exit('no converted data in %s - run tools/convert_data.py first' % conv)
    provided = []
    for root, _, files in os.walk(conv):
        for f in files:
            p = os.path.join(root, f)
            provided.append((p, os.path.relpath(p, conv).replace(os.sep, '/')))
    provided_names = {r for _, r in provided}

    t0 = time.time()
    with zipfile.ZipFile(a.shell) as sz, zipfile.ZipFile(a.out + '.tmp', 'w', zipfile.ZIP_DEFLATED, allowZip64=True) as oz:
        apps = sorted({i.filename.split('/')[1] for i in sz.infolist() if i.filename.startswith('Payload/') and i.filename.count('/') >= 2 and i.filename.split('/')[1].endswith('.app')})
        if len(apps) != 1:
            sys.exit('expected one .app in the shell, found %d' % len(apps))
        data = 'Payload/%s/Data/' % apps[0]
        rtiol = sz.read(data + 'RuntimeInitializeOnLoads.json').decode() if data + 'RuntimeInitializeOnLoads.json' in sz.NameToInfo else None
        scripting = sz.read(data + 'ScriptingAssemblies.json').decode() if data + 'ScriptingAssemblies.json' in sz.NameToInfo else None
        dropped = 0
        for info in sz.infolist():
            rel = info.filename[len(data):] if info.filename.startswith(data) else None
            if rel is not None and (SHELL_GAME_FILE.match(rel) or rel == 'RuntimeInitializeOnLoads.json' or rel in provided_names):
                dropped += 1
                continue
            copy_raw(sz, info, oz, info.filename)
        oz.writestr(zipfile.ZipInfo(data + 'RuntimeInitializeOnLoads.json', date_time=time.localtime()[:6]),
                    merge_rtiol(rtiol, scripting, os.path.join(a.work, 'retail-RuntimeInitializeOnLoads.json')))
        print(f'shell: {len(sz.infolist()) - dropped} files kept, {dropped} placeholders replaced')
        for p, rel in provided:
            oz.write(p, data + rel)
        if a.layout and os.path.exists(a.layout):
            json.load(open(a.layout))   # must be valid JSON
            oz.write(a.layout, data + 'Raw/forge-layout.json')
            print('default touch layout included')
        print(f'{len(provided)} converted data files')
    os.replace(a.out + '.tmp', a.out)
    print('wrote IPA: %.2f GB in %.0fs' % (os.path.getsize(a.out) / 2 ** 30, time.time() - t0))


if __name__ == '__main__':
    main()
