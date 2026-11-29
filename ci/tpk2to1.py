# tpk v2 (uncompressed, AssetRipper.Tpk 2.x) -> v1 (AssetsTools.NET 3.0.x). Only the common-string section differs.
import struct, sys
d = open(sys.argv[1], 'rb').read()
magic, ver, comp, dtype = struct.unpack_from('<IBBB', d, 0)
assert magic == 0x2A4B5054 and ver == 2 and comp == 0, (hex(magic), ver, comp)
csz, dsz = struct.unpack_from('<ii', d, 12)
b = d[20:20 + csz]
p = 8
nv, = struct.unpack_from('<i', b, p); p += 4
vers = struct.unpack_from('<%dQ' % nv, b, p); p += 8 * nv
nc, = struct.unpack_from('<i', b, p); p += 4
for _ in range(nc):
    _id, cnt = struct.unpack_from('<ii', b, p); p += 8
    for _ in range(cnt):
        p += 8; has = b[p]; p += 1
        if has:
            fl = b[p + 4]; p += 5
            if fl & 64: p += 2
            if fl & 128: p += 2
cs_start = p
n, = struct.unpack_from('<i', b, p); p += 4
master, counts, broken = [], [], 0
for _ in range(n):
    v, ne = struct.unpack_from('<Qi', b, p); p += 12
    ents = sorted(struct.unpack_from('<HH', b, p + 4 * i) for i in range(ne)); p += 4 * ne
    s = [e[1] for e in ents]
    k = 0
    while k < len(s) and k < len(master) and s[k] == master[k]: k += 1
    if k == len(master): master += s[k:]; k = len(s)
    elif k < len(s): broken += 1
    counts.append((v, min(k, 255)))
cs = struct.pack('<i', len(counts)) + b''.join(struct.pack('<QB', v, c) for v, c in counts)
cs += struct.pack('<i', len(master)) + struct.pack('<%dH' % len(master), *master)
nb = b[:cs_start] + cs + b[p:]
def vs(x): return '%d.%d.%d' % (x >> 48, (x >> 32) & 0xFFFF, (x >> 16) & 0xFFFF)
print('versions', nv, 'last', vs(vers[-1]), 'common', len(master), 'non-prefix', broken, 'tail', [(vs(v), c) for v, c in counts[-3:]])
open(sys.argv[2], 'wb').write(struct.pack('<IBBBBIii', magic, 1, 0, dtype, 0, 0, len(nb), len(nb)) + nb)
