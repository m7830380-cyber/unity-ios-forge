"""Inspect an unpacked Windows Unity game folder.

  python tools/detect.py <game dir>    -> JSON on stdout (and KEY=VALUE lines to $GITHUB_OUTPUT if set)

Finds the <Name>_Data folder, the Unity version (globalgamemanagers or data.unity3d header), the scripting
backend (only Mono games can be ported: their IL is what IL2CPP compiles), and which input systems the
game uses. Prints no file listings: CI logs of the public repo are public.
"""
import json, os, re, sys

VER_RE = re.compile(rb'(\d{4}\.\d+\.\d+[abfpx]\d+)')


def find_data_dir(game):
    cands = []
    for root, dirs, files in os.walk(game):
        if root[len(game):].count(os.sep) > 2:
            dirs[:] = []
            continue
        if os.path.basename(root).endswith('_Data') and ('globalgamemanagers' in files or 'data.unity3d' in files):
            cands.append(root)
    if not cands:
        raise SystemExit('no <Name>_Data folder with globalgamemanagers or data.unity3d found')
    return min(cands, key=len)


def unity_version(data):
    for f in ('globalgamemanagers', 'data.unity3d'):
        p = os.path.join(data, f)
        if os.path.exists(p):
            with open(p, 'rb') as fh:
                m = VER_RE.search(fh.read(256))
            if m:
                return m.group(1).decode()
    return None


def main():
    game = os.path.abspath(sys.argv[1])
    data = find_data_dir(game)
    managed = os.path.join(data, 'Managed')
    root = os.path.dirname(data)
    il2cpp = os.path.exists(os.path.join(root, 'GameAssembly.dll')) or os.path.isdir(os.path.join(data, 'il2cpp_data'))
    mono = os.path.exists(os.path.join(managed, 'Assembly-CSharp.dll')) or (
        os.path.isdir(managed) and any(f.endswith('.dll') for f in os.listdir(managed)))
    dlls = set(os.listdir(managed)) if os.path.isdir(managed) else set()
    info = {
        'game_dir': game,
        'data_dir': data,
        'managed_dir': managed,
        'product': os.path.basename(data)[:-len('_Data')],
        'game_unity': unity_version(data),
        'backend': 'mono' if mono and not il2cpp else ('il2cpp' if il2cpp else 'unknown'),
        'input_system': 'Unity.InputSystem.dll' in dlls,
        'bundled_data': os.path.exists(os.path.join(data, 'data.unity3d')),
        'urp': 'Unity.RenderPipelines.Universal.Runtime.dll' in dlls,
        'hdrp': 'Unity.RenderPipelines.HighDefinition.Runtime.dll' in dlls,
    }
    print(json.dumps(info, indent=1))
    out = os.environ.get('GITHUB_OUTPUT')
    if out:
        with open(out, 'a') as f:
            for k, v in info.items():
                f.write(f'{k}={str(v).lower() if isinstance(v, bool) else v}\n')
    if info['backend'] != 'mono':
        sys.exit(f"backend is {info['backend']}: only Mono builds (with <Name>_Data/Managed/*.dll) can be ported")


if __name__ == '__main__':
    main()
