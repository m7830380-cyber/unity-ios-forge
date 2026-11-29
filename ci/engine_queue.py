"""Build order for per-version engines: every public final Unity release since 2020 that has
macOS iOS Build Support, ordered from the versions most games ship on to the least used.

  python ci/engine_queue.py > ci/engine_queue.txt

Unity publishes no per-version game counts, so the order is a heuristic:
  wave 1  LTS lines (2022.3, 2021.3, 2020.3, 6000.0), mid/late patches, lines interleaved
  wave 2  Unity 6 update lines (6000.1+) and 2023.2, mid/late patches
  wave 3  tech-stream lines (2020.1/2, 2021.1/2, 2022.1/2, 2023.1), mid/late patches
  wave 4  the early patches (first ~20%) of every line
Within a line, patches near the 60% point of its release history come first (where shipped games cluster).
"""
import json, re, urllib.parse, urllib.request

API = 'https://services.api.unity.com/unity/editor/release/v1/releases'
LTS = ['2022.3', '2021.3', '2020.3', '6000.0']


def fetch():
    out, off = [], 0
    while True:
        q = urllib.parse.urlencode({'limit': 25, 'offset': off, 'order': 'RELEASE_DATE_ASC'})
        with urllib.request.urlopen(urllib.request.Request(f'{API}?{q}', headers={'User-Agent': 'unity-ios-forge'}), timeout=60) as r:
            d = json.load(r)
        out += d['results']; off += 25
        if off >= d['total']:
            return out


def has_ios(r):
    return any(m['id'] == 'ios' for dl in r['downloads'] if dl['platform'] == 'MAC_OS' for m in dl.get('modules', []))


def key(v):
    a, b, c = v.split('.')
    p, s = re.match(r'(\d+)f(\d+)', c).groups()
    return (int(a), int(b), int(p), int(s))


lines = {}
for r in fetch():
    v = r['version']
    if int(v.split('.')[0]) < 2020 or not re.fullmatch(r'\d+\.\d+\.\d+f\d+', v) or not has_ios(r):
        continue
    lines.setdefault('.'.join(v.split('.')[:2]), set()).add(v)


def ranked(vs):
    vs = sorted(vs, key=key)
    n = len(vs); early = max(1, n // 5) if n > 4 else 0
    main = sorted(vs[early:], key=lambda v: abs(vs.index(v) - 0.6 * (n - 1)))
    return main, vs[:early]


def interleave(groups):
    out = []
    while any(groups):
        for g in groups:
            if g: out.append(g.pop(0))
    return out


u6 = sorted([l for l in lines if l.startswith('6000.') and l != '6000.0'] + (['2023.2'] if '2023.2' in lines else []), key=lambda l: key(l + '.0f0'), reverse=True)
tech = [l for l in sorted(lines, key=lambda l: key(l + '.0f0'), reverse=True) if l not in LTS and l not in u6]
r = {l: ranked(lines[l]) for l in lines}
waves = [
    interleave([list(r[l][0]) for l in LTS if l in r]),
    interleave([list(r[l][0]) for l in u6]),
    interleave([list(r[l][0]) for l in tech]),
    interleave([list(r[l][1]) for l in LTS + u6 + tech if l in r]),
]
for i, w in enumerate(waves, 1):
    for v in w:
        print(f'{i} {v}')
