#!/usr/bin/env python3
"""RID 別ランタイム資産（zip + マニフェスト）の組み立て。macOS から実行できる。

  python3 assemble.py --rid arm64 --out OUT_DIR [--cache CACHE_DIR] [--pyc-python /path/to/python3.13]

入力は lock/<rid>.lock.json のみ。取得物はロックのバイト数・SHA-256 と照合する。
出力: OUT_DIR/haas-runtime-<rid>.zip と haas-runtime-<rid>.manifest.json（設計 §2）。
 - マニフェスト: 形式版・RID・アーカイブのサイズと SHA-256・全ファイルの相対パス/サイズ/SHA-256・構成部品の出自
 - zip は決定的（エントリ順・時刻・属性固定、deflate 9）。zip にはマニフェストを含めない（信頼元は別）
 - 絶対パス・親参照・バックスラッシュ・大文字小文字違いの重複・ディレクトリ/シンボリックリンクの混入を組み立て時にも拒否
 - 全 PE（.dll/.pyd/.exe）の Machine を RID と照合し、インポートが同梱物または Windows 標準 DLL で閉じることを検査
"""
import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import urllib.request
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
MACHINE = {"arm64": 0xAA64, "x64": 0x8664}
RUNTIME_FORMAT = 1
ZIP_DATE = (1980, 1, 1, 0, 0, 0)

# 同梱しない既定の解決済み依存（torch の宣言依存だが Haas の経路で import されないもの）。
# 根拠: Haas の実デコードを当該モジュールの import を遮断して成立させた（verify_pruned_imports.py / 報告書参照）。
NOT_SHIPPED = ["sympy", "mpmath", "networkx", "jinja2", "markupsafe", "fsspec", "setuptools", "filelock", "pycparser"]

# 組み込み CPython から外すファイル（Haas 経路で不要。_ssl/_hashlib/sqlite3 は子がネットワーク・DB を使わないため）
EMBED_DROP = {"pythonw.exe", "python.cat", "_sqlite3.pyd", "sqlite3.dll", "_ssl.pyd", "libssl-3-arm64.dll", "libssl-3-x64.dll",
              "libcrypto-3-arm64.dll", "libcrypto-3-x64.dll", "_hashlib.pyd", "winsound.pyd", "_wmi.pyd", "_elementtree.pyd",
              "pyexpat.pyd"}  # libffi-8.dll は _ctypes（torch が import）に必要なので残す

# RID 別に外す組み込み版のファイル。ARM64 の組み込み ZIP の vcruntime140_1.dll は ARM64X（ヘッダ Machine が x64）で、
# 同梱の PE のどれもインポートしない（ARM64 に vcruntime140_1 は不要）。PE アーキテクチャ検査を厳格にするため外す。
EMBED_DROP_RID = {"arm64": {"vcruntime140_1.dll"}, "x64": set()}


# ホイール内の不要物（実行に不要: ヘッダ・インポートライブラリ・テスト・型スタブ・dist-info の RECORD 等）
def wheel_drop(name, rel):
    r = rel
    if r.endswith(".pyi") or r.endswith(".lib") or "/__pycache__/" in r:
        return True
    if name == "torch":
        if r.startswith(("torch/include/", "torch/lib/libshm/", "torch/lib/libshm_windows/", "torch/lib/mimalloc-")):
            return True
        if r.startswith(("torch/_inductor/", "torch/_dynamo/", "torch/test/")):
            return True
    if name == "numpy":
        if "/tests/" in r or r.startswith("numpy/_core/include/") or r.startswith("numpy/f2py/") or r.startswith("numpy/typing/tests"):
            return True
    return False


# VC++ 再頒布可能パッケージから取り出す DLL（torch が必要とするが wheel にも組み込み版にも無いもの）
REDIST = {
    "arm64": {"msvcp140.dll": "msvcp140.dll_arm64", "vcomp140.dll": "vcomp140.dll_system_arm64"},
    "x64": {"msvcp140.dll": "msvcp140.dll_amd64", "vcruntime140_threads.dll": "vcruntime140_threads.dll_amd64"},
}

# 同梱ファイル群の外（Windows 標準）として許す DLL。クリーンな Windows 11 に存在することを前提にする最小集合。
SYSTEM_DLLS = {
    "kernel32.dll", "user32.dll", "advapi32.dll", "shell32.dll", "ole32.dll", "oleaut32.dll", "rpcrt4.dll", "ws2_32.dll", "ntdll.dll",
    "bcrypt.dll", "crypt32.dll", "dbghelp.dll", "iphlpapi.dll", "userenv.dll", "psapi.dll", "version.dll", "shlwapi.dll", "imagehlp.dll",
    "wintrust.dll", "gdi32.dll", "secur32.dll", "mswsock.dll", "ucrtbase.dll", "setupapi.dll", "cfgmgr32.dll", "winmm.dll", "msvcrt.dll",
    "comctl32.dll", "comdlg32.dll", "netapi32.dll", "sechost.dll", "imm32.dll", "mpr.dll", "normaliz.dll", "wldap32.dll", "dnsapi.dll",
    "ncrypt.dll", "bcryptprimitives.dll", "shcore.dll", "powrprof.dll", "dwmapi.dll", "uxtheme.dll", "wsock32.dll", "cabinet.dll",
}


def sha256_bytes(b):
    return hashlib.sha256(b).hexdigest()


def sha256_file(p):
    h = hashlib.sha256()
    with open(p, "rb") as f:
        while c := f.read(1 << 20):
            h.update(c)
    return h.hexdigest()


def fetch(art, cache):
    cache.mkdir(parents=True, exist_ok=True)
    p = cache / (art["sha256"] + "-" + art["filename"])
    if not (p.exists() and p.stat().st_size == art["bytes"] and sha256_file(p) == art["sha256"]):
        req = urllib.request.Request(art["url"], headers={"User-Agent": "haas-phase0-assemble"})
        data = urllib.request.urlopen(req, timeout=300).read()
        if len(data) != art["bytes"] or sha256_bytes(data) != art["sha256"]:
            raise SystemExit("ロックと不一致: " + art["filename"])
        p.write_bytes(data)
    return p


def safe_member(name):
    if not name or name.startswith("/") or "\\" in name or ":" in name or "\x00" in name:
        raise SystemExit("不正なパス: " + name)
    parts = name.split("/")
    if any(x in ("", ".", "..") for x in parts):
        raise SystemExit("不正なパス: " + name)
    return name


class Stage:
    def __init__(self, root):
        self.root = Path(root)
        self.files = {}  # rel -> (bytes_source, component)
        self.lower = {}

    def put(self, rel, data, component):
        safe_member(rel)
        if rel.lower() in self.lower:
            raise SystemExit("重複（大文字小文字無視）: " + rel + " <- " + component + " / " + self.lower[rel.lower()])
        self.lower[rel.lower()] = component
        self.files[rel] = (data, component)


def read_zip_files(path):
    z = zipfile.ZipFile(path)
    for i in z.infolist():
        if i.is_dir():
            continue
        if (i.external_attr >> 16) & 0o170000 == 0o120000:
            raise SystemExit("シンボリックリンク: " + i.filename)
        safe_member(i.filename)
        yield i.filename, z.read(i)


def license_files(names_data):
    """ライセンス・NOTICE 類を (相対名, bytes) で返す。"""
    pat = re.compile(r"(^|/)(LICEN[CS]E[^/]*|COPYING[^/]*|NOTICE[^/]*|AUTHORS[^/]*|license_notes\.md)$", re.I)
    for n, d in names_data:
        if pat.search(n) or "/licenses/" in n or "/licensing/" in n or n.startswith("licensing/"):
            yield n, d


def build(rid, out, cache, pyc_python):
    lock = json.loads((HERE / "lock" / f"{rid}.lock.json").read_text(encoding="utf-8"))
    st = Stage(out / f"stage-{rid}")
    components = []
    arts = {a["name"]: a for a in lock["artifacts"]}
    lic_collect = {}  # component dir -> list of (name, data)

    def add_lic(comp, ver, items):
        base = f"licenses/{comp}-{ver}/"
        for n, d in items:
            lic_collect.setdefault(base, []).append((n, d))

    # --- CPython 組み込み版
    emb = arts["cpython-embeddable"]
    embed_files = list(read_zip_files(fetch(emb, cache)))
    pyname = "python313"
    for n, d in embed_files:
        if n in EMBED_DROP or n in EMBED_DROP_RID[rid]:
            continue
        if n == pyname + "._pth":
            continue
        if n == "LICENSE.txt":
            add_lic("cpython", emb["version"], [("LICENSE.txt", d)])
            continue
        st.put(n, d, "cpython")
    pth = "python313.zip\r\n.\r\nLib\\site-packages\r\napp\r\n"
    st.put("python313._pth", pth.encode(), "assembly")
    components.append({"name": "cpython-embeddable", "version": emb["version"], "source": emb["filename"], "sha256": emb["sha256"]})

    # --- ホイール
    shipped = []
    for name, a in arts.items():
        if a["kind"] != "wheel":
            continue
        if name in NOT_SHIPPED:
            continue
        files = list(read_zip_files(fetch(a, cache)))
        add_lic(name, a["version"], [(n.split("/", 1)[1] if "/" in n else n, d) for n, d in license_files(files) if ".dist-info/" in n or n.startswith("licensing/")])
        for n, d in files:
            if ".dist-info/" in n:
                continue  # METADATA 等は同梱せず、ライセンスだけ licenses/ に集約
            if wheel_drop(name, n):
                continue
            st.put("Lib/site-packages/" + n, d, name)
        shipped.append(name)
        components.append({"name": name, "version": a["version"], "source": a["filename"], "sha256": a["sha256"]})
    # --- wheel に全文が無い部品のライセンス
    spl = arts["sentencepiece-license"]
    add_lic("sentencepiece", spl["version"], [("LICENSE", fetch(spl, cache).read_bytes())])
    if "armpl-eula" in arts:
        # ARM64 の torch が同梱する armpl_lp64.dll（Arm Performance Libraries）の EULA 全文（Arm 公式の取得物。ロックでサイズ・SHA-256 を固定）。
        # EULA §2.1(a) 利用者が同条件に拘束されること・§2.1(d)/§2.3 著作権表示と EULA の保持のため、資産に同梱する。
        ae = arts["armpl-eula"]
        add_lic("armpl", ae["version"], [(ae["filename"], fetch(ae, cache).read_bytes())])
        components.append({"name": "armpl-eula", "version": ae["version"], "source": ae["url"], "sha256": ae["sha256"]})

    # --- VC++ 再頒布可能 DLL
    vc = arts["vc-redist"]
    vc_exe = fetch(vc, cache)
    tmp = out / f"vc-{rid}"
    if tmp.exists():
        shutil.rmtree(tmp)
    tmp.mkdir(parents=True)
    sevenz = shutil.which("7zz") or shutil.which("7z")
    if not sevenz:
        raise SystemExit("7zz が必要（VC++ 再頒布可能パッケージの展開）")
    subprocess.run([sevenz, "x", "-y", "-t#", f"-o{tmp}/c", str(vc_exe)], check=True, stdout=subprocess.DEVNULL)
    wanted = REDIST[rid]
    got = {}
    # 外側 cab → 内側 cab（a*）を探索して必要な DLL を取り出す
    for outer in (tmp / "c").glob("*.cab"):
        subprocess.run([sevenz, "x", "-y", f"-o{tmp}/m", str(outer)], check=True, stdout=subprocess.DEVNULL)
    for inner in sorted((tmp / "m").glob("a*"), key=lambda p: p.name):
        lst = subprocess.run([sevenz, "l", "-slt", str(inner)], capture_output=True, text=True).stdout
        names = set(re.findall(r"^Path = (.+)$", lst, re.M))
        for dst, src in wanted.items():
            if src in names and dst not in got:
                d = tmp / "x" / inner.name
                subprocess.run([sevenz, "x", "-y", f"-o{d}", str(inner), src], check=True, stdout=subprocess.DEVNULL)
                got[dst] = (d / src).read_bytes()
    missing = set(wanted) - set(got)
    if missing:
        raise SystemExit("VC++ 再頒布可能パッケージに無い: " + str(missing))
    for dst, data in got.items():
        st.put(dst, data, "vc-redist")
    # 再頒布の根拠文書（インストーラーに同梱された英語ライセンス RTF 等）
    subprocess.run([sevenz, "x", "-y", f"-o{tmp}/u", str(vc_exe)], check=True, stdout=subprocess.DEVNULL)
    rtfs = [p for p in (tmp / "u").glob("u*") if p.read_bytes()[:5] == b"{\\rtf"]
    eng = None
    for p in rtfs:
        b = p.read_bytes()
        if b"MICROSOFT SOFTWARE LICENSE TERMS" in b.upper() and b"REDISTRIBUTABLE" in b.upper() and b"\\lang1033" in b:
            eng = b
            break
    if eng is None and rtfs:
        eng = rtfs[0].read_bytes()
    if eng:
        add_lic("vc-redist", "14", [("EULA-en.rtf", eng)])
    components.append({"name": "vc-redist", "version": vc["version"], "source": vc["filename"], "sha256": vc["sha256"], "extracted": sorted(got)})

    # --- 上流 Haas コード（無改変）とアダプター
    for u in lock["upstream"]:
        p = fetch(u, cache)
        data = p.read_bytes()
        if u["filename"] == "LICENSE":
            add_lic("haas-upstream", u["version"][:12], [("LICENSE", data)])
        else:
            st.put("app/" + u["filename"], data, "haas-upstream")
        components.append({"name": u["name"], "version": u["version"], "source": u["url"], "sha256": u["sha256"]})
    st.put("app/haas_worker.py", (HERE / "worker" / "haas_worker.py").read_bytes(), "haas-adapter")
    # soundfile 互換の最小モジュール（libsndfile を同梱しないための置換。冒頭コメント参照）。本物の SoundFile ホイールは資産に無い。
    sfc = (HERE / "worker" / "soundfile.py").read_bytes()
    st.put("app/soundfile.py", sfc, "haas-adapter")
    components.append({"name": "soundfile-compat", "version": "haas-compat (自作・LGPL コードなし)", "source": "tools/haas-phase0/worker/soundfile.py", "sha256": sha256_bytes(sfc)})

    # --- ライセンス文書の集約
    for base, items in sorted(lic_collect.items()):
        seen = set()
        for n, d in sorted(items):
            key = (n, sha256_bytes(d))
            if key in seen:
                continue
            seen.add(key)
            st.put(base + n.replace("\\", "/"), d, "license:" + base.rstrip("/"))
    st.put("licenses/THIRD-PARTY-INDEX.md", third_party_index(rid, lock, components).encode("utf-8"), "assembly")

    # --- PE 検査（Machine と依存閉包）
    pe_report = check_pe(rid, st)

    # --- pyc（unchecked-hash、相対パスで決定的）
    pyc = precompile(rid, st, pyc_python, out)
    for rel, data in pyc.items():
        st.put(rel, data, "pyc")

    return lock, st, components, pe_report, shipped


def third_party_index(rid, lock, components):
    lines = [f"# 同梱構成部品 ({rid})", "", "このランタイム資産に含まれる部品の出自。各部品のライセンス全文は同じ licenses/ 配下。", ""]
    for c in components:
        lines.append(f"- {c['name']} {c['version']}  (取得物 SHA-256 {c['sha256']})")
    lines += ["", "解決済みだが同梱しない torch の宣言依存: " + ", ".join(NOT_SHIPPED), ""]
    return "\n".join(lines)


def check_pe(rid, st):
    import pefile
    want = MACHINE[rid]
    present = {Path(r).name.lower() for r in st.files}
    bad, missing, count = [], {}, 0
    for rel, (data, comp) in st.files.items():
        if not rel.lower().endswith((".dll", ".pyd", ".exe")):
            continue
        count += 1
        pe = pefile.PE(data=data, fast_load=True)
        pe.parse_data_directories([pefile.DIRECTORY_ENTRY["IMAGE_DIRECTORY_ENTRY_IMPORT"], pefile.DIRECTORY_ENTRY["IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT"]])
        if pe.FILE_HEADER.Machine != want:
            bad.append((rel, hex(pe.FILE_HEADER.Machine)))
        for ent in list(getattr(pe, "DIRECTORY_ENTRY_IMPORT", [])) + list(getattr(pe, "DIRECTORY_ENTRY_DELAY_IMPORT", [])):
            d = ent.dll.decode().lower()
            if d.startswith(("api-ms-win-", "ext-ms-win-")) or d in SYSTEM_DLLS or d in present:
                continue
            if re.match(r"python3\d*\.dll", d):
                continue
            missing.setdefault(d, []).append(rel)
    return {"peFiles": count, "wrongMachine": bad, "unresolvedImports": {k: sorted(v)[:3] for k, v in missing.items()}}


def precompile(rid, st, pyc_python, out):
    """py ファイルを unchecked-hash の pyc にして返す（相対パスで compileall するため決定的）。"""
    if not pyc_python:
        return {}
    root = out / f"pyc-{rid}"
    if root.exists():
        shutil.rmtree(root)
    for rel, (data, comp) in st.files.items():
        if rel.endswith(".py") and (rel.startswith("Lib/site-packages/") or rel.startswith("app/")):
            p = root / rel
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_bytes(data)
    subprocess.run([pyc_python, "-c", "import sys; assert sys.version_info[:2]==(3,13), sys.version"], check=True)
    env = dict(os.environ, PYTHONHASHSEED="0")
    subprocess.run([pyc_python, "-m", "compileall", "-q", "-f", "--invalidation-mode", "unchecked-hash", "Lib", "app"], cwd=root, check=True, env=env)
    res = {}
    for p in sorted(root.rglob("*.pyc")):
        res[p.relative_to(root).as_posix()] = p.read_bytes()
    return res


def write_outputs(rid, lock, st, components, pe_report, out):
    out.mkdir(parents=True, exist_ok=True)
    zpath = out / f"haas-runtime-{rid}.zip"
    entries = sorted(st.files.items())
    with zipfile.ZipFile(zpath, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for rel, (data, comp) in entries:
            zi = zipfile.ZipInfo(rel, ZIP_DATE)
            zi.compress_type = zipfile.ZIP_DEFLATED
            zi.external_attr = 0o100644 << 16
            zi.create_system = 3
            z.writestr(zi, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
    manifest = {
        "format": RUNTIME_FORMAT,
        "rid": rid,
        "python": lock["python"],
        "archive": {"name": zpath.name, "bytes": zpath.stat().st_size, "sha256": sha256_file(zpath)},
        "totalBytes": sum(len(d) for _, (d, _) in entries),
        "fileCount": len(entries),
        "components": components,
        "notShipped": NOT_SHIPPED,
        "files": [{"path": rel, "size": len(d), "sha256": sha256_bytes(d), "component": comp} for rel, (d, comp) in entries],
    }
    mpath = out / f"haas-runtime-{rid}.manifest.json"
    mpath.write_text(json.dumps(manifest, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"[{rid}] zip {manifest['archive']['bytes']:,} bytes  展開後 {manifest['totalBytes']:,} bytes  {len(entries)} files")
    print(f"[{rid}] PE: {pe_report}")
    return manifest


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--rid", required=True, choices=["arm64", "x64"])
    ap.add_argument("--out", required=True)
    ap.add_argument("--cache", default=str(HERE / ".cache"))
    ap.add_argument("--pyc-python", help="Python 3.13 の実行ファイル（pyc 事前生成用。省略時は pyc なし）")
    a = ap.parse_args()
    out = Path(a.out)
    lock, st, components, pe_report, shipped = build(a.rid, out, Path(a.cache), a.pyc_python)
    write_outputs(a.rid, lock, st, components, pe_report, out)
    shutil.rmtree(out / f"pyc-{a.rid}", ignore_errors=True)
    shutil.rmtree(out / f"vc-{a.rid}", ignore_errors=True)
    shutil.rmtree(out / f"stage-{a.rid}", ignore_errors=True)


if __name__ == "__main__":
    main()
