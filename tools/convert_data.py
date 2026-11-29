"""Convert a Windows Unity game's player data so the iOS (IL2CPP, Metal) shell player can load it.

  python tools/convert_data.py --data "<Game>_Data" --out <work> --unity <shell version>
                               [--era auto|u2020|u2022|u6000] [--ref metal_ref.json] [--jobs N] [--only substr]

Produces <out>/Data/ (merged into the app's Data folder by package_ipa.py). For every serialized player file
(globalgamemanagers*, level*, sharedassets*, resources.assets, Resources/unity_builtin_extra, and the nodes
of a data.unity3d player bundle):
  * the target-platform tag changes from StandaloneWindows64 (19) to iOS (9), the Unity version string to the
    shell's;
  * every Shader gets its DX11 programs translated to Metal by the converter of the game's Unity era
    (tools/eras/<era>/convert_shader.py, HLSLcc); u6000 also translates ComputeShaders;
  * every BCn/DXT (and crunched) texture is re-encoded as ASTC (transcode_tex.py); streamed textures go into a
    rebuilt <file>.resS together with the unchanged streamed meshes (mesh offsets re-pointed).
Addressables / AssetBundles under StreamingAssets get the same treatment and go to Data/Raw.
Audio (.resource) and video stay as they are.

Built from the per-game converters of the PPG (2020.3), R.E.P.O. (2022.3) and PEAK (6000.x) ports.
Everything produced here is derived from the game: it may only ever go to the PRIVATE repo.
"""
import argparse, hashlib, importlib, json, os, pickle, re, shutil, struct, sys, time, traceback
from concurrent.futures import ProcessPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import UnityPy
import transcode_tex as tex

IOS_PLATFORM = 9
TARGET_UNITY = None          # shell version, set by main()
CONVERTER_VERSION = 'forge-1'   # bump to invalidate the shader cache
STREAMED = ('Texture2D', 'Cubemap', 'Texture2DArray', 'Texture3D', 'Mesh')
CHUNK = 160               # textures in flight at once (memory bound)
PLAYER_FILE_RE = re.compile(r'^(globalgamemanagers(\.assets)?|level\d+|sharedassets\d+\.assets|resources\.assets)$')

convert_shader = None     # era module function, set by load_era()
convert_compute = None


def log(*a):
    print(time.strftime('%H:%M:%S'), *a, flush=True)


def era_for(version):
    major = int(version.split('.')[0])
    if major >= 6000:
        return 'u6000'
    if major >= 2021:
        return 'u2022'
    if major >= 2019:
        return 'u2020'
    raise SystemExit(f'Unity {version}: no shader converter for this era yet (2019.x and newer are supported)')


def load_era(era, ref=None):
    """Imports the era's converter (its modules share names with the other eras', so one era per process)."""
    global convert_shader, convert_compute
    sys.path.insert(0, os.path.join(HERE, 'eras', era))
    cs = importlib.import_module('convert_shader')
    convert_shader = cs.convert_shader
    if era == 'u6000':
        convert_compute = importlib.import_module('convert_compute').convert_compute
    if era == 'u2020' and ref and os.path.exists(ref):
        # tiers + Metal code header measured from the shell's own Unity-compiled Metal shaders
        r = json.load(open(ref))
        cs.METAL_TIERS = r.get('tiers', cs.METAL_TIERS)
        h = r.get('code_header')
        if h and h.get('kind') == 'prefix':
            prefix = bytes.fromhex(h['hex'])
            cs.METAL_CODE_HEADER = lambda msl: prefix + (msl.encode() if isinstance(msl, str) else msl)
    return cs


# ------------------------------------------------------------------------------------------------- shaders
def convert_shaders(objects, cache_dir, work_dir, report):
    n = 0
    for obj in objects:
        if obj.type.name != 'Shader':
            continue
        tt = obj.read_typetree()
        blob = bytes(tt['compressedBlob'])
        name = tt['m_ParsedForm']['m_Name']
        h = hashlib.sha1((CONVERTER_VERSION + name).encode())
        h.update(blob)
        cp = os.path.join(cache_dir, h.hexdigest() + '.pkl')
        if os.path.exists(cp):
            nt, stats = pickle.load(open(cp, 'rb'))
        else:
            tt['compressedBlob'] = b''
            msgs = []
            wd = os.path.join(work_dir, 'hlslcc', h.hexdigest())
            res = convert_shader(tt, blob, wd, log=msgs.append)
            shutil.rmtree(wd, ignore_errors=True)
            if res is None:
                report.setdefault('shader_no_dx11', []).append(name)
                continue
            nt, stats = res
            stats = dict(stats, msgs=msgs[:20])
            pickle.dump((nt, stats), open(cp, 'wb'))
        if stats.get('fail'):
            report.setdefault('shader_failures', {})[name] = stats.get('msgs', [])
        obj.save_typetree(nt)
        n += 1
    return n


# ------------------------------------------------------------------------------------------------ textures
def _tex_job(args):
    key, fmt, w, h, mips, images, data = args
    try:
        return key, tex.transcode(fmt, w, h, mips, images, data), None
    except Exception as e:
        return key, None, repr(e)


def _apply_texture(obj, tt, res, stream=None):
    tfmt, data, mips = res
    images = max(1, tt.get('m_ImageCount', 1))
    tt['m_TextureFormat'] = tfmt
    tt['m_MipCount'] = mips
    tt['m_CompleteImageSize'] = len(data) // images
    if 'm_PlatformBlob' in tt:
        tt['m_PlatformBlob'] = []
    if stream is not None:
        tt['image data'] = b''
        tt['m_StreamData'] = stream
    else:
        tt['image data'] = data
        if 'm_StreamData' in tt:
            tt['m_StreamData'] = {'offset': 0, 'size': 0, 'path': ''}
    obj.save_typetree(tt)


def _mesh_repoint(obj, path, old_off, size, new_off):
    """Mesh m_StreamData (offset u64, size u32, path string) is the last field: patch the offset in place."""
    raw = obj.get_raw_data()
    p = path.encode()
    tail_body = struct.pack('<QIi', old_off, size, len(p)) + p
    pad = (-len(tail_body)) % 4
    for tail in (tail_body + b'\0' * pad, tail_body):
        i = raw.rfind(tail)
        if i >= 0 and len(raw) - i - len(tail) <= 4:
            new = raw[:i] + struct.pack('<Q', new_off) + raw[i + 8:]
            obj.set_raw_data(new)
            return True
    return False


def rebuild_streamed(sf, src_path, dst_path, pool, report):
    """Textures (transcoded) + other streamed objects (copied) into a new <file>.resS."""
    name = os.path.basename(src_path) + '.resS'
    src_ress = src_path + '.resS'
    items = []          # (obj, tt or None, offset, size)
    inline = []
    for obj in sf.objects.values():
        if obj.type.name not in STREAMED:
            continue
        tt = obj.read_typetree()
        sd = tt.get('m_StreamData') or {}
        if sd.get('size') and sd.get('path') == name:
            items.append((obj, tt, sd['offset'], sd['size']))
        elif obj.type.name in tex.TEXTURE_CLASSES and tt.get('m_TextureFormat') in tex.CONVERTIBLE and tt.get('image data'):
            inline.append((obj, tt))
        elif sd.get('size'):
            report.setdefault('foreign_stream', []).append((obj.type.name, sd.get('path')))
    n_tex = 0
    # inline textures (small): transcode in the pool too
    jobs = [(i, tt['m_TextureFormat'], tt['m_Width'], tt['m_Height'], tt.get('m_MipCount', 1),
             tt.get('m_ImageCount', 1), bytes(tt['image data'])) for i, (obj, tt) in enumerate(inline)]
    for key, res, err in pool.map(_tex_job, jobs):
        obj, tt = inline[key]
        if err:
            report.setdefault('texture_errors', []).append(f"{tt.get('m_Name')}: {err}")
            continue
        _apply_texture(obj, tt, res)
        n_tex += 1
    if not items:
        return n_tex, False
    items.sort(key=lambda it: it[2])
    out = open(dst_path + '.resS', 'wb')
    src = open(src_ress, 'rb')
    pos = 0
    for c0 in range(0, len(items), CHUNK):
        chunk = items[c0:c0 + CHUNK]
        jobs = []
        raws = {}
        for k, (obj, tt, off, size) in enumerate(chunk):
            src.seek(off)
            raw = src.read(size)
            if obj.type.name in tex.TEXTURE_CLASSES and tt.get('m_TextureFormat') in tex.CONVERTIBLE:
                jobs.append((k, tt['m_TextureFormat'], tt['m_Width'], tt['m_Height'], tt.get('m_MipCount', 1),
                             tt.get('m_ImageCount', 1), raw))
            else:
                raws[k] = raw
        results = {}
        for key, res, err in pool.map(_tex_job, jobs):
            if err:
                obj, tt = chunk[key][0], chunk[key][1]
                report.setdefault('texture_errors', []).append(f"{tt.get('m_Name')}: {err}")
                src.seek(chunk[key][2])
                raws[key] = src.read(chunk[key][3])
            else:
                results[key] = res
        for k, (obj, tt, off, size) in enumerate(chunk):
            pad = (-pos) % 16
            out.write(b'\0' * pad)
            pos += pad
            if k in results:
                res = results[k]
                out.write(res[1])
                _apply_texture(obj, tt, res, {'offset': pos, 'size': len(res[1]), 'path': name})
                pos += len(res[1])
                n_tex += 1
            else:
                out.write(raws[k])
                if obj.type.name == 'Mesh':
                    if not _mesh_repoint(obj, name, off, size, pos):
                        report.setdefault('mesh_repoint_failed', []).append(tt.get('m_Name'))
                else:
                    tt['m_StreamData'] = {'offset': pos, 'size': size, 'path': name}
                    obj.save_typetree(tt)
                pos += size
        log(f'  streamed {min(c0 + CHUNK, len(items))}/{len(items)}')
    out.close()
    src.close()
    report['resS_bytes'] = pos
    return n_tex, True


def process_bundle(src, dst, cache_dir, work_dir, pool):
    report = {}
    env = UnityPy.load(src)
    bf = list(env.files.values())[0]
    for name, sf in bf.files.items():
        if not hasattr(sf, 'objects'):
            continue
        report['shaders'] = report.get('shaders', 0) + convert_shaders(sf.objects.values(), cache_dir, work_dir, report)
        inline = [o for o in sf.objects.values() if o.type.name in tex.TEXTURE_CLASSES]
        for obj in inline:
            tt = obj.read_typetree()
            if tt.get('m_TextureFormat') not in tex.CONVERTIBLE:
                continue
            data = bytes(obj.read().get_image_data())
            key, res, err = _tex_job((0, tt['m_TextureFormat'], tt['m_Width'], tt['m_Height'], tt.get('m_MipCount', 1), tt.get('m_ImageCount', 1), data))
            if err:
                report.setdefault('texture_errors', []).append(err)
            else:
                _apply_texture(obj, tt, res)
        stamp(sf)
    if hasattr(bf, 'version_engine'):
        bf.version_engine = TARGET_UNITY
    data = bf.save(packer='lz4')
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    with open(dst, 'wb') as f:
        f.write(data)
    return report


def clear_bundle_crcs(extra_b64):
    """Converted bundles no longer match the CRCs the catalog stores (Unity then refuses to load them).
    The extra data holds UTF-16 JSON per bundle that entries address by byte offset, so "m_Crc":<n> is
    rewritten in place as "m_Crc":0 padded with JSON whitespace to keep every offset intact."""
    import base64
    b = base64.b64decode(extra_b64)

    def blank(m):
        digits = m.group(1)
        return '"m_Crc":0'.encode('utf-16-le') + b' \x00' * (len(digits) // 2 - 1)

    b, n = re.subn(rb'"\x00m\x00_\x00C\x00r\x00c\x00"\x00:\x00((?:[0-9]\x00)+)', blank, b)
    log(f'catalog: cleared {n} bundle CRCs')
    return base64.b64encode(b).decode('ascii')


def convert_streaming_assets(game_data, out_raw, cache_dir, work_dir, pool, full_report):
    sa = os.path.join(game_data, 'StreamingAssets')
    for root, _, files in os.walk(sa):
        for f in files:
            src = os.path.join(root, f)
            rel = os.path.relpath(src, sa)
            dst = os.path.join(out_raw, rel)
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            if f.endswith('.bundle'):
                full_report[rel] = process_bundle(src, dst, cache_dir, work_dir, pool)
                log('bundle %d converted' % sum(1 for k in full_report if k.endswith('.bundle')))
            else:
                shutil.copyfile(src, dst)
    # Windows-built catalog uses backslash separators (a plain filename character on iOS)
    cat = os.path.join(out_raw, 'aa', 'catalog.json')
    if os.path.exists(cat):
        c = json.load(open(cat, encoding='utf8'))
        c['m_InternalIds'] = [i.replace('\\', '/') for i in c['m_InternalIds']]
        c['m_ExtraDataString'] = clear_bundle_crcs(c['m_ExtraDataString'])
        json.dump(c, open(cat, 'w', encoding='utf8'), separators=(',', ':'))
    st = os.path.join(out_raw, 'aa', 'settings.json')
    if os.path.exists(st):
        s = json.load(open(st, encoding='utf8'))
        s['m_buildTarget'] = 'iOS'
        json.dump(s, open(st, 'w', encoding='utf8'), separators=(',', ':'))


def stamp(sf):
    sf._m_target_platform = IOS_PLATFORM
    if TARGET_UNITY:
        sf.unity_version = TARGET_UNITY


def convert_computes(objects, cache_dir, work_dir, report):
    if convert_compute is None:
        return 0
    n = 0
    for obj in objects:
        if obj.type.name != 'ComputeShader':
            continue
        tt = obj.read_typetree()
        name = tt.get('m_Name', '?')
        h = hashlib.sha1((CONVERTER_VERSION + 'cs' + name).encode())
        h.update(pickle.dumps(tt.get('variants')))
        cp = os.path.join(cache_dir, h.hexdigest() + '.pkl')
        if os.path.exists(cp):
            res = pickle.load(open(cp, 'rb'))
        else:
            wd = os.path.join(work_dir, 'hlslcc', h.hexdigest())
            try:
                res = convert_compute(tt, wd, log=lambda *a: None)
            except Exception as e:
                res = None
                report.setdefault('compute_errors', []).append(f'{name}: {e!r}'[:300])
            shutil.rmtree(wd, ignore_errors=True)
            pickle.dump(res, open(cp, 'wb'))
        if res is None:
            continue
        nt, stats = res
        obj.save_typetree(nt)
        n += 1
    return n


def process_player_file(src, dst, cache_dir, work_dir, pool):
    report = {}
    env = UnityPy.load(src)
    sf = list(env.files.values())[0]
    report['shaders'] = convert_shaders(sf.objects.values(), cache_dir, work_dir, report)
    report['compute_shaders'] = convert_computes(sf.objects.values(), cache_dir, work_dir, report)
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    report['textures'], rebuilt = rebuild_streamed(sf, src, dst, pool, report)
    stamp(sf)
    with open(dst, 'wb') as f:
        f.write(sf.save())
    if not rebuilt and os.path.exists(src + '.resS'):
        shutil.copyfile(src + '.resS', dst + '.resS')
    # audio / video: "x.assets" -> "x.resource", and "x.resource" next to level files
    for res in {os.path.splitext(src)[0] + '.resource', src + '.resource'}:
        if os.path.exists(res):
            shutil.copyfile(res, os.path.join(os.path.dirname(dst), os.path.basename(res)))
    return report


def unpack_player_bundle(data, tmp):
    """data.unity3d (compressed player data): extract every node so the loose-file path can handle them."""
    from unityfs import UnityFS
    b = UnityFS(os.path.join(data, 'data.unity3d'))
    for n in b.order:
        b.extract(n, os.path.join(tmp, n))
    ver = b.unity_version
    b.close()
    return ver


def player_files(data):
    out = []
    for f in sorted(os.listdir(data)):
        if PLAYER_FILE_RE.match(f):
            out.append(f)
    if os.path.exists(os.path.join(data, 'Resources', 'unity_builtin_extra')):
        out.append('Resources/unity_builtin_extra')
    return out


def game_unity_version(data):
    with open(os.path.join(data, 'globalgamemanagers'), 'rb') as f:
        head = f.read(64)
    m = re.search(rb'(\d{4}\.\d+\.\d+[abfpx]\d+)', head)
    return m.group(1).decode() if m else None


def main():
    global TARGET_UNITY
    ap = argparse.ArgumentParser()
    ap.add_argument('--data', required=True, help='the game\'s <Name>_Data folder')
    ap.add_argument('--out', required=True)
    ap.add_argument('--unity', default=None, help='shell Unity version (default: the game\'s)')
    ap.add_argument('--era', default='auto')
    ap.add_argument('--ref', default=None, help='metal_ref.json (u2020: measured from the shell)')
    ap.add_argument('--only', default=None, help='substring filter on file names (testing)')
    ap.add_argument('--jobs', type=int, default=max(1, (os.cpu_count() or 4) - 1))
    a = ap.parse_args()

    data = os.path.abspath(a.data)
    out_data = os.path.join(a.out, 'Data')
    cache_dir = os.path.join(a.out, 'cache', 'shaders')
    work_dir = os.path.join(a.out, 'tmp')
    os.makedirs(cache_dir, exist_ok=True)
    os.makedirs(out_data, exist_ok=True)

    src_dir = data
    if os.path.exists(os.path.join(data, 'data.unity3d')):
        src_dir = os.path.join(work_dir, 'unpacked')
        ver = unpack_player_bundle(data, src_dir)
        log('player bundle unpacked (Unity %s)' % ver)
        # the audio streams sit next to data.unity3d
        for f in os.listdir(data):
            if f.endswith('.resource'):
                shutil.copyfile(os.path.join(data, f), os.path.join(out_data, f))
    game_ver = game_unity_version(src_dir) or a.unity
    TARGET_UNITY = a.unity or game_ver
    era = era_for(game_ver) if a.era == 'auto' else a.era
    load_era(era, a.ref)
    log(f'game Unity {game_ver}, shell {TARGET_UNITY}, shader era {era}')

    files = [f for f in player_files(src_dir) if not a.only or a.only in f]
    files.sort(key=lambda f: -os.path.getsize(os.path.join(src_dir, f)))
    full_report = {}
    t0 = time.time()
    with ProcessPoolExecutor(max_workers=a.jobs) as pool:
        for i, f in enumerate(files):
            src = os.path.join(src_dir, f)
            try:
                full_report[f] = process_player_file(src, os.path.join(out_data, f), cache_dir, work_dir, pool)
            except Exception:
                full_report[f] = {'error': traceback.format_exc()}
            r = full_report[f]
            # terse on purpose: CI logs of the public repo are public
            log('file %d/%d: shaders %s, textures %s%s' % (i + 1, len(files), r.get('shaders', '-'), r.get('textures', '-'),
                                                          ', ERROR' if 'error' in r else ''))
        if not a.only and os.path.isdir(os.path.join(data, 'StreamingAssets')):
            convert_streaming_assets(data, os.path.join(out_data, 'Raw'), cache_dir, work_dir, pool, full_report)
    for f in ('RuntimeInitializeOnLoads.json', 'ScriptingAssemblies.json', 'boot.config'):
        p = os.path.join(src_dir if os.path.exists(os.path.join(src_dir, f)) else data, f)
        if os.path.exists(p):
            shutil.copyfile(p, os.path.join(a.out, 'retail-' + f))
    shutil.rmtree(work_dir, ignore_errors=True)
    json.dump(full_report, open(os.path.join(a.out, 'convert_report.json'), 'w'), indent=1, default=str)
    fails = sum(len(r.get('shader_failures', {})) for r in full_report.values())
    errors = sum(len(r.get('texture_errors', [])) + ('error' in r) + len(r.get('mesh_repoint_failed', [])) for r in full_report.values())
    log('finished in %.0fs: %d files, %d shaders with failed programs, %d problems' % (time.time() - t0, len(files), fails, errors))
    json.dump({'game_unity': game_ver, 'shell_unity': TARGET_UNITY, 'era': era, 'problems': errors, 'shader_failures': fails},
              open(os.path.join(a.out, 'convert_summary.json'), 'w'))
    sys.exit(1 if any('error' in r for r in full_report.values()) else 0)


if __name__ == '__main__':
    main()
