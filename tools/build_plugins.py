"""Build everything that goes into the shell's Assets/Plugins/Game folder.

  python tools/build_plugins.py --managed "<Game>_Data/Managed" --out <dir> [--bcl "<unityaot dir>;<...>"]

1. builds ForgeShim.dll (shim/) and the patcher (tools/patcher) against the game's own UnityEngine DLLs
2. patches the game's assemblies into --out
3. builds ForgeTouch.dll (mod/) and, if the game ships the Input System, ForgeInputSystem.dll (mod-inputsystem/)
4. writes Unity .meta files (iOS only, never loaded by the Editor, so the editor never runs game code)

--out holds patched GAME CODE: it must never be inside this public repo or uploaded anywhere public.
"""
import argparse, hashlib, os, shutil, subprocess, sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

META = """fileFormatVersion: 2
guid: {guid}
PluginImporter:
  externalObjects: {{}}
  serializedVersion: 2
  iconMap: {{}}
  executionOrder: {{}}
  defineConstraints: []
  isPreloaded: 0
  isOverridable: 1
  isExplicitlyReferenced: 0
  validateReferences: 0
  platformData:
  - first:
      Any:
    second:
      enabled: 0
      settings: {{}}
  - first:
      Editor: Editor
    second:
      enabled: 0
      settings:
        DefaultValueInitialized: true
  - first:
      iPhone: iOS
    second:
      enabled: 1
      settings:
        AddToEmbeddedBinaries: false
        CPU: AnyCPU
        CompileFlags:
        FrameworkDependencies:
  userData:
  assetBundleName:
  assetBundleVariant:
"""


def run(*cmd):
    print('>', ' '.join(os.path.basename(c) if os.path.isabs(c) else c for c in cmd), flush=True)
    subprocess.check_call(cmd)


def dotnet_build(proj, *props):
    run('dotnet', 'build', os.path.join(ROOT, proj), '-c', 'Release', '-nologo', '-v', 'q', *props)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--managed', required=True)
    ap.add_argument('--out', required=True)
    ap.add_argument('--bcl', default='', help="Unity's AOT class library dirs (;-separated)")
    a = ap.parse_args()
    managed = os.path.abspath(a.managed)
    out = os.path.abspath(a.out)
    if os.path.commonpath([out, ROOT]) == ROOT:
        sys.exit('refusing to write patched game assemblies inside the public repo checkout: ' + out)
    os.makedirs(out, exist_ok=True)
    for f in os.listdir(out):
        if f.endswith('.dll') or f.endswith('.dll.meta'):
            os.remove(os.path.join(out, f))

    dotnet_build('shim', f'-p:ManagedDir={managed}')
    shim = os.path.join(ROOT, 'shim', 'bin', 'Release', 'netstandard2.0', 'ForgeShim.dll')
    dotnet_build('tools/patcher')
    patcher = os.path.join(ROOT, 'tools', 'patcher', 'bin', 'Release', 'net8.0', 'ForgePatcher.dll')
    run('dotnet', patcher, 'patch', managed, shim, out, a.bcl)

    dotnet_build('mod', f'-p:ManagedDir={managed}', f'-p:ShimDll={shim}')
    shutil.copyfile(os.path.join(ROOT, 'mod', 'bin', 'Release', 'netstandard2.0', 'ForgeTouch.dll'), os.path.join(out, 'ForgeTouch.dll'))
    if os.path.exists(os.path.join(managed, 'Unity.InputSystem.dll')):
        dotnet_build('mod-inputsystem', f'-p:ManagedDir={managed}', f'-p:ShimDll={shim}')
        shutil.copyfile(os.path.join(ROOT, 'mod-inputsystem', 'bin', 'Release', 'netstandard2.0', 'ForgeInputSystem.dll'),
                        os.path.join(out, 'ForgeInputSystem.dll'))
        print('Input System bridge built')

    n = 0
    for f in sorted(os.listdir(out)):
        if not f.endswith('.dll'):
            continue
        guid = hashlib.md5(('unity-ios-forge-plugin:' + f).encode()).hexdigest()
        with open(os.path.join(out, f + '.meta'), 'w', newline='\n') as fh:
            fh.write(META.format(guid=guid))
        n += 1
    print(f'{n} plugins ready')


if __name__ == '__main__':
    main()
