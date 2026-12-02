// Native helpers for the on-device game importer (ForgeConvert.dll runs on Mono and calls these as internal
// calls of Forge.Native): zip extraction, LZ4, HLSLcc (DX11 bytecode -> Metal source), BCn / crunch decoding
// and ASTC encoding. Everything runs on the phone; nothing here knows about any particular game.
//
// Third-party code compiled next to this file (fetched by the launcher CI): HLSLcc (Unity, MIT), lz4 (BSD),
// bcdec.h (MIT/Unlicense), astc-encoder (Arm, Apache-2.0), crn_decomp.h (Unity's crunch fork, zlib).

// FORGE_HOST_ONLY: the launcher app itself (no Mono, no converters): zip extraction, version peek and the log.
#ifndef FORGE_HOST_ONLY
#include "hlslcc.h"
#include "lz4.h"
#include "lz4hc.h"
#include "astcenc.h"
#define BCDEC_IMPLEMENTATION
#include "bcdec.h"
#include "crn_decomp.h"
#endif

#include <zlib.h>

#include <errno.h>
#include <pthread.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

#include <sstream>
#include <string>
#include <vector>

#define API extern "C" __attribute__((visibility("default"), used))

#if !defined (FORGE_HOSTTEST) && !defined (FORGE_HOST_ONLY)
extern "C" void mono_add_internal_call (const char *name, const void *method);
#endif

// ------------------------------------------------------------------ progress / log sink (set by the host UI)
typedef void (*forge_progress_fn) (const char *msg, float frac);
static forge_progress_fn g_progress;
static FILE *g_ilog;
static pthread_mutex_t g_ilog_lock = PTHREAD_MUTEX_INITIALIZER;

typedef void (*forge_log_fn) (const char *line);
static forge_log_fn g_log_sink;

API void forge_set_progress_cb (forge_progress_fn fn) { g_progress = fn; }
// An engine loaded by the launcher app writes its import log lines through the app's log (one forge-import.log)
API void forge_set_log_sink (forge_log_fn fn) { g_log_sink = fn; }

// Import log: Documents/forge-import.log (the previous import's is kept as -prev)
API void forge_import_log_open (const char *docs)
{
	pthread_mutex_lock (&g_ilog_lock);
	if (g_ilog)
		fclose (g_ilog);
	std::string cur = std::string (docs) + "/forge-import.log", prev = std::string (docs) + "/forge-import-prev.log";
	unlink (prev.c_str ());
	rename (cur.c_str (), prev.c_str ());
	g_ilog = fopen (cur.c_str (), "w");
	pthread_mutex_unlock (&g_ilog_lock);
}

API void forge_import_log (const char *fmt, ...)
{
	char buf [4096];
	va_list ap;
	va_start (ap, fmt);
	vsnprintf (buf, sizeof (buf), fmt, ap);
	va_end (ap);
	if (g_log_sink) {
		g_log_sink (buf);
		return;
	}
	pthread_mutex_lock (&g_ilog_lock);
	fprintf (stderr, "[import] %s\n", buf);
	if (g_ilog) {
		fprintf (g_ilog, "%s\n", buf);
		fflush (g_ilog);
	}
	pthread_mutex_unlock (&g_ilog_lock);
}

static void
ic_log (const uint8_t *s, int32_t n)
{
	std::string m ((const char *) s, (size_t) (n < 0 ? 0 : n));
	forge_import_log ("%s", m.c_str ());
	if (g_progress)
		g_progress (m.c_str (), -1.0f);   // log line in the import screen
}

static void
ic_progress (const uint8_t *s, int32_t n, float frac)
{
	std::string m ((const char *) s, (size_t) (n < 0 ? 0 : n));
	if (g_progress)
		g_progress (m.c_str (), frac);
}

static void ic_free (void *p) { free (p); }

// ------------------------------------------------------------------ zip
// Plain PKZIP reader (stored + deflate, zip64). Entry names are sanitised: no absolute paths, no "..".
static bool
mkdirs (const std::string &path)
{
	std::string cur;
	size_t i = 0;
	while (i <= path.size ()) {
		size_t j = path.find ('/', i);
		if (j == std::string::npos)
			j = path.size ();
		cur = path.substr (0, j);
		if (!cur.empty () && mkdir (cur.c_str (), 0755) != 0 && errno != EEXIST)
			return false;
		i = j + 1;
	}
	return true;
}

static uint16_t rd16 (const uint8_t *p) { return (uint16_t) (p [0] | (p [1] << 8)); }
static uint32_t rd32 (const uint8_t *p) { return (uint32_t) p [0] | ((uint32_t) p [1] << 8) | ((uint32_t) p [2] << 16) | ((uint32_t) p [3] << 24); }
static uint64_t rd64 (const uint8_t *p) { return (uint64_t) rd32 (p) | ((uint64_t) rd32 (p + 4) << 32); }

struct ZipEntry {
	std::string name;
	uint64_t csize, usize, local_off;
	uint16_t method;
};

static bool
safe_name (std::string &n)
{
	for (char &c : n)
		if (c == '\\')
			c = '/';
	while (!n.empty () && n [0] == '/')
		n.erase (0, 1);
	if (n.empty ())
		return false;
	std::stringstream ss (n);
	std::string part;
	while (std::getline (ss, part, '/'))
		if (part == "..")
			return false;
	return true;
}

// Reads the central directory: every entry with a safe name. Returns NULL on success, else the reason.
static const char *
zip_list (FILE *f, std::vector<ZipEntry> &entries)
{
	fseeko (f, 0, SEEK_END);
	off_t size = ftello (f);
	// end of central directory: last 64 KB + 22
	off_t tail = size < 65557 ? size : 65557;
	std::vector<uint8_t> t ((size_t) tail);
	fseeko (f, size - tail, SEEK_SET);
	if (fread (t.data (), 1, t.size (), f) != t.size ())
		return "read error";
	long eocd = -1;
	for (long i = (long) t.size () - 22; i >= 0; i--)
		if (rd32 (&t [(size_t) i]) == 0x06054b50) {
			eocd = i;
			break;
		}
	if (eocd < 0)
		return "not a zip file (no end record)";
	uint64_t count = rd16 (&t [(size_t) eocd + 10]);
	uint64_t cd_size = rd32 (&t [(size_t) eocd + 12]);
	uint64_t cd_off = rd32 (&t [(size_t) eocd + 16]);
	// zip64 locator just before the EOCD
	if (eocd >= 20 && rd32 (&t [(size_t) eocd - 20]) == 0x07064b50) {
		uint64_t z64 = rd64 (&t [(size_t) eocd - 20 + 8]);
		uint8_t r [56];
		fseeko (f, (off_t) z64, SEEK_SET);
		if (fread (r, 1, 56, f) == 56 && rd32 (r) == 0x06064b50) {
			count = rd64 (r + 32);
			cd_size = rd64 (r + 40);
			cd_off = rd64 (r + 48);
		}
	}
	std::vector<uint8_t> cd ((size_t) cd_size);
	fseeko (f, (off_t) cd_off, SEEK_SET);
	if (fread (cd.data (), 1, cd.size (), f) != cd.size ())
		return "central directory unreadable";
	size_t p = 0;
	for (uint64_t k = 0; k < count && p + 46 <= cd.size (); k++) {
		const uint8_t *h = &cd [p];
		if (rd32 (h) != 0x02014b50)
			break;
		ZipEntry e;
		e.method = rd16 (h + 10);
		e.csize = rd32 (h + 20);
		e.usize = rd32 (h + 24);
		uint16_t nl = rd16 (h + 28), xl = rd16 (h + 30), cl = rd16 (h + 32);
		e.local_off = rd32 (h + 42);
		e.name.assign ((const char *) h + 46, nl);
		// zip64 extra field
		const uint8_t *x = h + 46 + nl, *xe = x + xl;
		while (x + 4 <= xe) {
			uint16_t id = rd16 (x), sz = rd16 (x + 2);
			if (id == 1) {
				const uint8_t *v = x + 4;
				if (e.usize == 0xffffffff) { e.usize = rd64 (v); v += 8; }
				if (e.csize == 0xffffffff) { e.csize = rd64 (v); v += 8; }
				if (e.local_off == 0xffffffff) { e.local_off = rd64 (v); v += 8; }
			}
			x += 4 + sz;
		}
		p += 46 + nl + xl + cl;
		if (safe_name (e.name))
			entries.push_back (e);
	}
	return NULL;
}

// Seeks f to the entry's data
static bool
zip_seek_data (FILE *f, const ZipEntry &e)
{
	uint8_t lh [30];
	fseeko (f, (off_t) e.local_off, SEEK_SET);
	if (fread (lh, 1, 30, f) != 30 || rd32 (lh) != 0x04034b50)
		return false;
	fseeko (f, (off_t) (e.local_off + 30 + rd16 (lh + 26) + rd16 (lh + 28)), SEEK_SET);
	return true;
}

// First bytes (up to cap) of the first entry whose name ends with one of the '|'-separated suffixes.
// Returns the byte count, or -1 if there is no such entry / it can't be read.
API int forge_zip_peek (const char *zip_path, const char *suffixes, uint8_t *buf, int cap)
{
	FILE *f = fopen (zip_path, "rb");
	if (!f)
		return -1;
	std::vector<ZipEntry> entries;
	if (zip_list (f, entries)) {
		fclose (f);
		return -1;
	}
	std::vector<std::string> suf;
	std::stringstream ss (suffixes);
	std::string part;
	while (std::getline (ss, part, '|'))
		if (!part.empty ())
			suf.push_back (part);
	int got = -1;
	for (auto &sfx : suf) {
		for (auto &e : entries) {
			if (e.name.size () < sfx.size () || e.name.compare (e.name.size () - sfx.size (), sfx.size (), sfx) != 0)
				continue;
			if (!zip_seek_data (f, e))
				break;
			size_t want = (size_t) cap;
			if (e.method == 0) {
				size_t n = (size_t) (e.csize < want ? e.csize : want);
				got = (int) fread (buf, 1, n, f);
			} else if (e.method == 8) {
				std::vector<uint8_t> in (64 * 1024);
				z_stream zs;
				memset (&zs, 0, sizeof (zs));
				inflateInit2 (&zs, -MAX_WBITS);
				zs.next_out = buf;
				zs.avail_out = (uInt) want;
				uint64_t left = e.csize;
				int zr = Z_OK;
				while (zs.avail_out > 0 && zr == Z_OK && left > 0) {
					size_t n = (size_t) (left < in.size () ? left : in.size ());
					if (fread (in.data (), 1, n, f) != n)
						break;
					left -= n;
					zs.next_in = in.data ();
					zs.avail_in = (uInt) n;
					while (zs.avail_in > 0 && zs.avail_out > 0 && zr == Z_OK)
						zr = inflate (&zs, Z_NO_FLUSH);
				}
				got = (int) (want - zs.avail_out);
				inflateEnd (&zs);
			}
			break;
		}
		if (got >= 0)
			break;
	}
	fclose (f);
	return got;
}

// Returns 0 on success; msg gets a short reason otherwise. progress: bytes done / total (uncompressed).
// data_only: just <Name>_Data/ (game zips: skip redistributables, UnityPlayer.dll, MonoBleedingEdge); else everything.
API int forge_unzip_ex (const char *zip_path, const char *dest, int data_only, char *msg, int msg_cap)
{
	auto fail = [&] (const char *why) { snprintf (msg, (size_t) msg_cap, "%s", why); return 1; };
	FILE *f = fopen (zip_path, "rb");
	if (!f)
		return fail ("cannot open the zip");
	std::vector<ZipEntry> all, entries;
	if (const char *why = zip_list (f, all)) {
		fclose (f);
		return fail (why);
	}
	uint64_t total = 0;
	for (auto &e : all) {
		if (data_only && e.name.find ("_Data/") == std::string::npos)
			continue;
		total += e.usize;
		entries.push_back (e);
	}
	forge_import_log ("zip: %zu entries, %.1f MB unpacked", entries.size (), total / 1048576.0);

	std::vector<uint8_t> in (1 << 20), out (1 << 20);
	uint64_t done = 0;
	int files = 0;
	for (auto &e : entries) {
		std::string path = std::string (dest) + "/" + e.name;
		if (e.name.back () == '/') {
			mkdirs (path);
			continue;
		}
		mkdirs (path.substr (0, path.rfind ('/')));
		if (!zip_seek_data (f, e)) {
			fclose (f);
			return fail ("bad local header");
		}
		FILE *o = fopen (path.c_str (), "wb");
		if (!o) {
			fclose (f);
			return fail ("cannot write (storage full?)");
		}
		uint64_t left = e.csize;
		bool ok = true;
		if (e.method == 0) {
			while (left > 0 && ok) {
				size_t n = (size_t) (left < in.size () ? left : in.size ());
				ok = fread (in.data (), 1, n, f) == n && fwrite (in.data (), 1, n, o) == n;
				left -= n;
			}
		} else if (e.method == 8) {
			z_stream zs;
			memset (&zs, 0, sizeof (zs));
			inflateInit2 (&zs, -MAX_WBITS);
			int zr = Z_OK;
			while (ok && zr != Z_STREAM_END) {
				if (zs.avail_in == 0) {
					size_t n = (size_t) (left < in.size () ? left : in.size ());
					if (n == 0) { ok = false; break; }
					ok = fread (in.data (), 1, n, f) == n;
					left -= n;
					zs.next_in = in.data ();
					zs.avail_in = (uInt) n;
				}
				zs.next_out = out.data ();
				zs.avail_out = (uInt) out.size ();
				zr = inflate (&zs, Z_NO_FLUSH);
				if (zr != Z_OK && zr != Z_STREAM_END) { ok = false; break; }
				size_t got = out.size () - zs.avail_out;
				if (got && fwrite (out.data (), 1, got, o) != got)
					ok = false;
			}
			inflateEnd (&zs);
		} else {
			fclose (o);
			fclose (f);
			return fail ("unsupported compression in the zip (only stored/deflate)");
		}
		if (fclose (o) != 0)
			ok = false;
		if (!ok) {
			fclose (f);
			return fail ("extraction failed (corrupt zip or storage full)");
		}
		done += e.usize;
		if (++files % 16 == 0 && g_progress && total)
			g_progress ("Unpacking", (float) ((double) done / (double) total));
	}
	fclose (f);
	snprintf (msg, (size_t) msg_cap, "%d files", files);
	return 0;
}

API int forge_unzip (const char *zip_path, const char *dest, char *msg, int msg_cap)
{
	return forge_unzip_ex (zip_path, dest, 1, msg, msg_cap);
}

static int parse_gdpc_head (const uint8_t *b, int n, char *ver, int cap)
{
	if (n < 20)
		return 0;
	uint32_t magic = (uint32_t) b [0] | ((uint32_t) b [1] << 8) | ((uint32_t) b [2] << 16) | ((uint32_t) b [3] << 24);
	if (magic != 0x43504447u)
		return 0;
	uint32_t maj = (uint32_t) b [8] | ((uint32_t) b [9] << 8) | ((uint32_t) b [10] << 16) | ((uint32_t) b [11] << 24);
	uint32_t min = (uint32_t) b [12] | ((uint32_t) b [13] << 8) | ((uint32_t) b [14] << 16) | ((uint32_t) b [15] << 24);
	uint32_t pat = (uint32_t) b [16] | ((uint32_t) b [17] << 8) | ((uint32_t) b [18] << 16) | ((uint32_t) b [19] << 24);
	if (ver && cap > 0)
		snprintf (ver, (size_t) cap, "%u.%u.%u", maj, min, pat);
	return 1;
}

static bool ends_with_ci (const std::string &s, const char *suf)
{
	size_t n = strlen (suf);
	if (s.size () < n)
		return false;
	for (size_t i = 0; i < n; i++)
		if (tolower ((unsigned char) s [s.size () - n + i]) != tolower ((unsigned char) suf [i]))
			return false;
	return true;
}

// Returns 1 if path (.pck or .zip containing .pck/.exe) looks like a Godot game, 0 otherwise.
// When GDPC header is readable without full unpack, writes "major.minor.patch" into ver; else "".
API int forge_zip_peek_godot (const char *path, char *ver, int cap)
{
	if (ver && cap > 0)
		ver [0] = 0;
	std::string p (path ? path : "");
	if (ends_with_ci (p, ".pck")) {
		FILE *f = fopen (path, "rb");
		if (!f)
			return 0;
		uint8_t buf [20];
		int n = (int) fread (buf, 1, sizeof (buf), f);
		fclose (f);
		return parse_gdpc_head (buf, n, ver, cap);
	}
	uint8_t pbuf [20];
	int pn = forge_zip_peek (path, ".pck|.PCK", pbuf, sizeof (pbuf));
	if (pn >= 20 && parse_gdpc_head (pbuf, pn, ver, cap))
		return 1;
	FILE *f = fopen (path, "rb");
	if (!f)
		return 0;
	std::vector<ZipEntry> entries;
	if (zip_list (f, entries)) {
		fclose (f);
		return 0;
	}
	bool has_unity = false, has_exe = false;
	for (auto &e : entries) {
		if (e.name.find ("_Data/globalgamemanagers") != std::string::npos || e.name.find ("_Data/data.unity3d") != std::string::npos)
			has_unity = true;
		if ((ends_with_ci (e.name, ".exe") || ends_with_ci (e.name, ".x86_64")) && e.usize > (1 << 20))
			has_exe = true;
	}
	fclose (f);
	return (!has_unity && has_exe) ? 1 : 0;
}

#ifndef FORGE_HOST_ONLY

// ------------------------------------------------------------------ LZ4 (shader blobs)
static int32_t ic_lz4_decompress (const uint8_t *src, int32_t n, uint8_t *dst, int32_t cap)
{
	return LZ4_decompress_safe ((const char *) src, (char *) dst, n, cap);
}
static int32_t ic_lz4_bound (int32_t n) { return LZ4_compressBound (n); }
static int32_t ic_lz4_compress (const uint8_t *src, int32_t n, uint8_t *dst, int32_t cap)
{
	return LZ4_compress_HC ((const char *) src, (char *) dst, n, cap, LZ4HC_CLEVEL_DEFAULT);
}

// ------------------------------------------------------------------ HLSLcc
static std::string
esc (const std::string &s)
{
	std::string o;
	for (char c : s) {
		if (c == '"' || c == '\\') { o += '\\'; o += c; }
		else if (c == '\n') o += "\\n";
		else if ((unsigned char) c < 32) {}
		else o += c;
	}
	return o;
}

struct Refl : HLSLccReflection {
	std::ostringstream j;
	bool first = true;
	void item (const std::string &s) { j << (first ? "" : ",") << s; first = false; }
	void OnDiagnostics (const std::string &e, int, bool isError) override { std::ostringstream o; o << "{\"k\":\"diag\",\"msg\":\"" << esc (e) << "\",\"err\":" << isError << "}"; item (o.str ()); }
	void OnInputBinding (const std::string &name, int bindIndex) override { std::ostringstream o; o << "{\"k\":\"input\",\"name\":\"" << esc (name) << "\",\"index\":" << bindIndex << "}"; item (o.str ()); }
	bool OnConstantBuffer (const std::string &name, size_t size, size_t count) override { std::ostringstream o; o << "{\"k\":\"cb\",\"name\":\"" << esc (name) << "\",\"size\":" << size << ",\"count\":" << count << "}"; item (o.str ()); return true; }
	bool OnConstant (const std::string &name, int bindIndex, SHADER_VARIABLE_TYPE t, int rows, int cols, bool isMatrix, int arraySize, bool isUsed) override
	{
		std::ostringstream o;
		o << "{\"k\":\"const\",\"name\":\"" << esc (name) << "\",\"index\":" << bindIndex << ",\"type\":" << (int) t << ",\"rows\":" << rows << ",\"cols\":" << cols
		  << ",\"isMatrix\":" << isMatrix << ",\"arraySize\":" << arraySize << ",\"used\":" << isUsed << "}";
		item (o.str ());
		return true;
	}
	void OnConstantBufferBinding (const std::string &name, int bindIndex) override { std::ostringstream o; o << "{\"k\":\"cbbind\",\"name\":\"" << esc (name) << "\",\"index\":" << bindIndex << "}"; item (o.str ()); }
	void OnTextureBinding (const std::string &name, int bindIndex, int samplerIndex, bool ms, HLSLCC_TEX_DIMENSION dim, bool isUAV) override
	{
		std::ostringstream o;
		o << "{\"k\":\"tex\",\"name\":\"" << esc (name) << "\",\"index\":" << bindIndex << ",\"sampler\":" << samplerIndex << ",\"ms\":" << ms << ",\"dim\":" << (int) dim << ",\"uav\":" << isUAV << "}";
		item (o.str ());
	}
	void OnBufferBinding (const std::string &name, int bindIndex, bool isUAV) override { std::ostringstream o; o << "{\"k\":\"buf\",\"name\":\"" << esc (name) << "\",\"index\":" << bindIndex << ",\"uav\":" << isUAV << "}"; item (o.str ()); }
	void OnThreadGroupSize (unsigned x, unsigned y, unsigned z) override { std::ostringstream o; o << "{\"k\":\"tgs\",\"x\":" << x << ",\"y\":" << y << ",\"z\":" << z << "}"; item (o.str ()); }
	void OnVertexProgramOutput (const std::string &name, const std::string &sem, int semIdx) override { std::ostringstream o; o << "{\"k\":\"vsout\",\"name\":\"" << esc (name) << "\",\"sem\":\"" << esc (sem) << "\",\"idx\":" << semIdx << "}"; item (o.str ()); }
	void OnBuiltinOutput (SPECIAL_NAME n) override { std::ostringstream o; o << "{\"k\":\"builtin\",\"name\":" << (int) n << "}"; item (o.str ()); }
	void OnFragmentOutputDeclaration (int n, int idx) override { std::ostringstream o; o << "{\"k\":\"fsout\",\"comps\":" << n << ",\"idx\":" << idx << "}"; item (o.str ()); }
};

static uint8_t *
dup_buf (const std::string &s, int32_t *len)
{
	uint8_t *p = (uint8_t *) malloc (s.size () + 1);
	memcpy (p, s.data (), s.size ());
	p [s.size ()] = 0;
	*len = (int32_t) s.size ();
	return p;
}

// Returns 1 when translated. *msl / *json are malloc'd (free with Native.Free); json is always set.
static int32_t
ic_hlslcc (const uint8_t *dxbc, int32_t n, uint32_t flags, uint8_t **msl, int32_t *msl_len, uint8_t **json, int32_t *json_len)
{
	(void) n;
	Refl r;
	GLSLShader res;
	HLSLccSamplerPrecisionInfo sp;
	GlExtensions ext {};
	int ok = 0;
	try {
		ok = TranslateHLSLFromMem ((const char *) dxbc, flags, LANG_METAL, &ext, nullptr, sp, r, &res);
	} catch (...) {
		ok = 0;
	}
	std::ostringstream o;
	o << "{\"ok\":" << ok << ",\"shaderType\":" << res.shaderType << ",\"refl\":[" << r.j.str () << "]}";
	*json = dup_buf (o.str (), json_len);
	*msl = NULL;
	*msl_len = 0;
	if (ok)
		*msl = dup_buf (res.sourceCode, msl_len);
	return ok ? 1 : 0;
}

// ------------------------------------------------------------------ textures
enum { TF_DXT1 = 10, TF_DXT5 = 12, TF_BC6H = 24, TF_BC7 = 25, TF_BC4 = 26, TF_BC5 = 27 };

// Decodes one mip level of a BCn texture into RGBA8. w, h: the mip's size rounded up to whole 4x4 blocks.
static int32_t
ic_decode_bc (int32_t fmt, const uint8_t *src, int32_t src_len, int32_t w, int32_t h, uint8_t *dst)
{
	int bw = w / 4, bh = h / 4;
	int bs = (fmt == TF_DXT1 || fmt == TF_BC4) ? 8 : 16;
	if ((int64_t) bw * bh * bs > src_len)
		return -1;
	uint8_t tmp [4 * 4 * 4];
	for (int by = 0; by < bh; by++)
		for (int bx = 0; bx < bw; bx++) {
			const uint8_t *b = src + (size_t) (by * bw + bx) * bs;
			uint8_t *o = dst + ((size_t) by * 4 * w + bx * 4) * 4;
			switch (fmt) {
			case TF_DXT1: bcdec_bc1 (b, o, w * 4); break;
			case TF_DXT5: bcdec_bc3 (b, o, w * 4); break;
			case TF_BC7: bcdec_bc7 (b, o, w * 4); break;
			case TF_BC4:
				bcdec_bc4 (b, tmp, 4);
				for (int y = 0; y < 4; y++)
					for (int x = 0; x < 4; x++) {
						uint8_t *px = o + ((size_t) y * w + x) * 4;
						px [0] = tmp [y * 4 + x]; px [1] = 0; px [2] = 0; px [3] = 255;
					}
				break;
			case TF_BC5:
				bcdec_bc5 (b, tmp, 8);
				for (int y = 0; y < 4; y++)
					for (int x = 0; x < 4; x++) {
						uint8_t *px = o + ((size_t) y * w + x) * 4;
						px [0] = tmp [y * 8 + x * 2]; px [1] = tmp [y * 8 + x * 2 + 1]; px [2] = 0; px [3] = 255;
					}
				break;
			default:
				return -2;
			}
		}
	return 0;
}

// BC6H -> RGBA half floats (HDR kept; A = 1.0). w, h multiples of 4.
static int32_t
ic_decode_bc6h (const uint8_t *src, int32_t src_len, int32_t w, int32_t h, int32_t is_signed, uint16_t *dst)
{
	int bw = w / 4, bh = h / 4;
	if ((int64_t) bw * bh * 16 > src_len)
		return -1;
	uint16_t block [4 * 4 * 3];
	for (int by = 0; by < bh; by++)
		for (int bx = 0; bx < bw; bx++) {
			bcdec_bc6h_half (src + (size_t) (by * bw + bx) * 16, block, 4 * 3, is_signed);
			for (int y = 0; y < 4; y++)
				for (int x = 0; x < 4; x++) {
					uint16_t *o = dst + ((size_t) (by * 4 + y) * w + (bx * 4 + x)) * 4;
					const uint16_t *i = block + (y * 4 + x) * 3;
					o [0] = i [0]; o [1] = i [1]; o [2] = i [2]; o [3] = 0x3C00;
				}
		}
	return 0;
}

// One astcenc context per (thread, block size): contexts are not thread-safe, and building one costs a few ms.
struct AstcCtx {
	int block = 0;
	float quality = -1;
	astcenc_context *ctx = nullptr;
};
static thread_local AstcCtx t_astc [3];

static astcenc_context *
astc_ctx (int block, float quality)
{
	int slot = block == 4 ? 0 : block == 6 ? 1 : 2;
	AstcCtx &c = t_astc [slot];
	if (c.ctx && c.block == block && c.quality == quality)
		return c.ctx;
	if (c.ctx)
		astcenc_context_free (c.ctx);
	c.ctx = nullptr;
	astcenc_config cfg;
	if (astcenc_config_init (ASTCENC_PRF_LDR, (unsigned) block, (unsigned) block, 1, quality, 0, &cfg) != ASTCENC_SUCCESS)
		return nullptr;
	if (astcenc_context_alloc (&cfg, 1, &c.ctx) != ASTCENC_SUCCESS) {
		c.ctx = nullptr;
		return nullptr;
	}
	c.block = block;
	c.quality = quality;
	return c.ctx;
}

// RGBA8 (w x h) -> ASTC blocks. Returns bytes written or < 0.
static int32_t
ic_astc_encode (int32_t block, const uint8_t *rgba, int32_t w, int32_t h, uint8_t *dst, int32_t cap, float quality)
{
	astcenc_context *ctx = astc_ctx (block, quality);
	if (!ctx)
		return -1;
	size_t need = (size_t) ((w + block - 1) / block) * (size_t) ((h + block - 1) / block) * 16;
	if ((size_t) cap < need)
		return -2;
	astcenc_image img;
	void *slices [1] = { (void *) rgba };
	img.dim_x = (unsigned) w;
	img.dim_y = (unsigned) h;
	img.dim_z = 1;
	img.data_type = ASTCENC_TYPE_U8;
	img.data = slices;
	astcenc_swizzle swz { ASTCENC_SWZ_R, ASTCENC_SWZ_G, ASTCENC_SWZ_B, ASTCENC_SWZ_A };
	astcenc_error e = astcenc_compress_image (ctx, &img, &swz, dst, need, 0);
	astcenc_compress_reset (ctx);
	return e == ASTCENC_SUCCESS ? (int32_t) need : -3;
}

// Unity crunch -> plain DXT1/DXT5 blocks of every level the file has. *out malloc'd. Returns the level count.
static int32_t
ic_crunch_unpack (const uint8_t *src, int32_t n, uint8_t **out, int32_t *out_len, int32_t *out_fmt)
{
	crnd::crn_texture_info ti;
	*out = NULL;
	*out_len = 0;
	if (!crnd::crnd_get_texture_info (src, (crnd::uint32) n, &ti))
		return -1;
	crnd::crnd_unpack_context ctx = crnd::crnd_unpack_begin (src, (crnd::uint32) n);
	if (!ctx)
		return -2;
	unsigned bpb = crnd::crnd_get_bytes_per_dxt_block (ti.m_format);
	std::vector<uint8_t> all;
	unsigned levels = ti.m_levels ? ti.m_levels : 1;
	for (unsigned lv = 0; lv < levels; lv++) {
		unsigned w = ti.m_width >> lv, h = ti.m_height >> lv;
		if (!w) w = 1;
		if (!h) h = 1;
		unsigned bx = (w + 3) / 4, by = (h + 3) / 4;
		unsigned pitch = bx * bpb, face = pitch * by;
		std::vector<uint8_t> buf (face);
		void *faces [1] = { buf.data () };
		if (!crnd::crnd_unpack_level (ctx, faces, face, pitch, lv)) {
			if (lv == 0) {
				crnd::crnd_unpack_end (ctx);
				return -3;
			}
			levels = lv;
			break;
		}
		all.insert (all.end (), buf.begin (), buf.end ());
	}
	crnd::crnd_unpack_end (ctx);
	*out_fmt = (ti.m_format == cCRNFmtDXT1) ? TF_DXT1 : TF_DXT5;
	*out = (uint8_t *) malloc (all.size ());
	memcpy (*out, all.data (), all.size ());
	*out_len = (int32_t) all.size ();
	return (int32_t) levels;
}

static int32_t ic_cpu_count (void) { return (int32_t) sysconf (_SC_NPROCESSORS_ONLN); }

// ------------------------------------------------------------------ registration (called by the shim after mono init)
#ifdef FORGE_HOSTTEST
// desktop test harness: the same functions, exported for P/Invoke
API void forge_ic_log (const uint8_t *s, int32_t n) { ic_log (s, n); }
API void forge_ic_progress (const uint8_t *s, int32_t n, float f) { ic_progress (s, n, f); }
API void forge_ic_free (void *p) { ic_free (p); }
API int32_t forge_ic_lz4_decompress (const uint8_t *a, int32_t n, uint8_t *d, int32_t c) { return ic_lz4_decompress (a, n, d, c); }
API int32_t forge_ic_lz4_bound (int32_t n) { return ic_lz4_bound (n); }
API int32_t forge_ic_lz4_compress (const uint8_t *a, int32_t n, uint8_t *d, int32_t c) { return ic_lz4_compress (a, n, d, c); }
API int32_t forge_ic_hlslcc (const uint8_t *d, int32_t n, uint32_t f, uint8_t **m, int32_t *ml, uint8_t **j, int32_t *jl) { return ic_hlslcc (d, n, f, m, ml, j, jl); }
API int32_t forge_ic_decode_bc (int32_t f, const uint8_t *s, int32_t n, int32_t w, int32_t h, uint8_t *d) { return ic_decode_bc (f, s, n, w, h, d); }
API int32_t forge_ic_decode_bc6h (const uint8_t *s, int32_t n, int32_t w, int32_t h, int32_t sg, uint16_t *d) { return ic_decode_bc6h (s, n, w, h, sg, d); }
API int32_t forge_ic_astc_encode (int32_t b, const uint8_t *r, int32_t w, int32_t h, uint8_t *d, int32_t c, float q) { return ic_astc_encode (b, r, w, h, d, c, q); }
API int32_t forge_ic_crunch_unpack (const uint8_t *s, int32_t n, uint8_t **o, int32_t *ol, int32_t *of) { return ic_crunch_unpack (s, n, o, ol, of); }
API int32_t forge_ic_cpu_count (void) { return ic_cpu_count (); }
#else
API void forge_native_register (void)
{
	mono_add_internal_call ("Forge.Native::LogRaw", (const void *) ic_log);
	mono_add_internal_call ("Forge.Native::ProgressRaw", (const void *) ic_progress);
	mono_add_internal_call ("Forge.Native::Free", (const void *) ic_free);
	mono_add_internal_call ("Forge.Native::Lz4Decompress", (const void *) ic_lz4_decompress);
	mono_add_internal_call ("Forge.Native::Lz4Bound", (const void *) ic_lz4_bound);
	mono_add_internal_call ("Forge.Native::Lz4Compress", (const void *) ic_lz4_compress);
	mono_add_internal_call ("Forge.Native::Hlslcc", (const void *) ic_hlslcc);
	mono_add_internal_call ("Forge.Native::DecodeBC", (const void *) ic_decode_bc);
	mono_add_internal_call ("Forge.Native::DecodeBC6H", (const void *) ic_decode_bc6h);
	mono_add_internal_call ("Forge.Native::AstcEncode", (const void *) ic_astc_encode);
	mono_add_internal_call ("Forge.Native::CrunchUnpack", (const void *) ic_crunch_unpack);
	mono_add_internal_call ("Forge.Native::CpuCount", (const void *) ic_cpu_count);
}
#endif
#endif // FORGE_HOST_ONLY
