"""Resolve a Unity editor version to macOS download URLs (editor + iOS Build Support).

  python ci/resolve_unity.py <version>      -> prints KEY=VALUE lines (append to $GITHUB_OUTPUT)

Uses Unity's public release API. A version that is not public (Enterprise/LTS-extended patches such as
2022.3.67f2) falls back to the newest public patch of the same minor line, which plays the same data
(the R.E.P.O. port ran 2022.3.67f2 data on a 2022.3.62f3 player). Apple-silicon editors are preferred;
older versions (before 2021.2) only exist for Intel and run under Rosetta.
"""
import json, os, sys, urllib.parse, urllib.request

API = 'https://services.api.unity.com/unity/editor/release/v1/releases'


def query(**params):
    url = API + '?' + urllib.parse.urlencode(params)
    with urllib.request.urlopen(urllib.request.Request(url, headers={'User-Agent': 'unity-ios-forge'}), timeout=60) as r:
        return json.load(r)


def resolve(version):
    # "2022.3" (a whole line): its newest public final release
    d = query(version=version, limit=1) if version.count('.') >= 2 else {'results': []}
    exact = True
    if not d['results']:
        exact = False
        line = '.'.join(version.split('.')[:2])
        d = query(version=line, limit=25, order='RELEASE_DATE_DESC')
        finals = [r for r in d['results'] if 'f' in r['version'].split('.')[2]]
        if not finals:
            raise SystemExit(f'no public Unity release found for {version} or the {line} line')
        d = {'results': [finals[0]]}
    r = d['results'][0]
    mac = {dl['architecture']: dl for dl in r['downloads'] if dl['platform'] == 'MAC_OS'}
    want = os.environ.get('UNITY_PREFER_ARCH')
    arch = want if want in mac else 'ARM64' if 'ARM64' in mac else 'X86_64'
    dl = mac[arch]
    ios = next((m['url'] for m in dl.get('modules', []) if m['id'] == 'ios'), None)
    if not ios:
        raise SystemExit(f'Unity {r["version"]}: no iOS Build Support module')
    return {
        'unity_version': r['version'],
        'unity_changeset': r['shortRevision'],
        'unity_exact': 'true' if exact else 'false',
        'unity_arch': 'arm64' if arch == 'ARM64' else 'x64',
        'unity_editor_url': dl['url'],
        'unity_ios_url': ios,
        'unity_win_url': next((m['url'] for m in dl.get('modules', []) if m['id'] == 'windows-mono'), ''),
    }


if __name__ == '__main__':
    for k, v in resolve(sys.argv[1]).items():
        print(f'{k}={v}')
