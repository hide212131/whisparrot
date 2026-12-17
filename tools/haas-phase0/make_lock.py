#!/usr/bin/env python3
"""RID 別ロック一覧 (lock/<rid>.lock.json) を生成する。

固定入力は PINS（版）と CPYTHON のみ。URL・バイト数・SHA-256 は配布元の応答から取得して記録し、
組み立て (assemble.py) は取得物をこのロックと照合する。再実行してもロックが変わらないことで固定を確認する。

  python3 make_lock.py            # lock/*.lock.json を再生成
"""
import hashlib
import json
import re
import sys
import urllib.parse
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent

CPYTHON = "3.13.17"
RIDS = {
    "arm64": {"plat": "win_arm64", "embed": "arm64"},
    "x64": {"plat": "win_amd64", "embed": "amd64"},
}
TORCH = "2.15.0"
# uv pip compile (--python-platform *-pc-windows-msvc, python 3.13, torch==2.15.0+cpu) の解決結果
PINS = {
    "numpy": "2.5.5",
    "safetensors": "0.8.0",
    "sentencepiece": "0.2.3",
    "cffi": "2.1.1",
    "pycparser": "3.12",
    "typing_extensions": "4.16.0",
    "filelock": "4.6.1",
    "fsspec": "2026.9.0",
    "sympy": "1.14.0",
    "mpmath": "1.3.0",
    "networkx": "3.7",
    "jinja2": "3.1.6",
    "markupsafe": "3.0.4",
    "setuptools": "84.2.1",
}
UPSTREAM_REV = "ca524571ffb88d048abf3fba3211e2e2d1fad9e4"
UPSTREAM = {
    "haas.py": "5733df2da5ab9d17ba96c24b6e0ab60792af1ff45ae40d6231712cbc4d01b4ef",
    "packing.py": "df43988f09d8e2f092c3a9b2cce4a05914744e0753bc2861e7ec15ca56b77b63",
    "LICENSE": None,
}


def get(url):
    req = urllib.request.Request(url, headers={"User-Agent": "haas-phase0-lock"})
    return urllib.request.urlopen(req, timeout=120)


def head_len(url):
    req = urllib.request.Request(url, method="HEAD", headers={"User-Agent": "haas-phase0-lock"})
    return int(urllib.request.urlopen(req, timeout=120).headers["Content-Length"])


def sha_of(url):
    h = hashlib.sha256()
    n = 0
    with get(url) as r:
        while chunk := r.read(1 << 20):
            h.update(chunk)
            n += len(chunk)
    return h.hexdigest(), n


def pypi_wheel(name, ver, plat):
    d = json.load(get(f"https://pypi.org/pypi/{name}/{ver}/json"))
    cands = []
    for f in d["urls"]:
        fn = f["filename"]
        if not fn.endswith(".whl"):
            continue
        if fn.endswith("-py3-none-any.whl") or fn.endswith("-py2.py3-none-any.whl"):
            cands.append((0, f))
        elif fn.endswith(f"-{plat}.whl") and ("-cp313-cp313-" in fn or "-cp310-abi3-" in fn or "-py2.py3-none-" in fn or "-py3-none-" in fn):
            cands.append((1, f))
    # 厳密に 1 つへ絞る: プラットフォーム固有があればそれ、無ければ any
    spec = [f for k, f in cands if k == 1]
    pick = spec or [f for k, f in cands if k == 0]
    if len(pick) != 1:
        raise SystemExit(f"{name} {ver} {plat}: wheel が一意に決まらない {[f['filename'] for f in pick]}")
    f = pick[0]
    return {"name": name, "version": ver, "kind": "wheel", "filename": f["filename"], "url": f["url"],
            "bytes": f["size"], "sha256": f["digests"]["sha256"], "index": "pypi.org"}


def torch_wheel(plat):
    fn = f"torch-{TORCH}+cpu-cp313-cp313-{plat}.whl"
    page = get("https://download.pytorch.org/whl/cpu/torch/").read().decode()
    m = re.search(r'href="([^"]*' + re.escape(urllib.parse.quote(fn, safe="-.")) + r'|[^"]*' + re.escape(fn.replace("+", "%2B")) + r')#sha256=([0-9a-f]{64})"', page)
    if not m:
        raise SystemExit(f"{fn} が CPU インデックスに無い")
    url = m.group(1)
    return {"name": "torch", "version": f"{TORCH}+cpu", "kind": "wheel", "filename": fn, "url": url,
            "bytes": head_len(url), "sha256": m.group(2), "index": "download.pytorch.org/whl/cpu"}


def embed(arch):
    fn = f"python-{CPYTHON}-embed-{arch}.zip"
    url = f"https://www.python.org/ftp/python/{CPYTHON}/{fn}"
    sha, n = sha_of(url)
    return {"name": "cpython-embeddable", "version": CPYTHON, "kind": "embeddable-zip", "filename": fn, "url": url,
            "bytes": n, "sha256": sha, "index": "python.org (SHA-256 は初回取得時に計算して固定。公式 GPG/Sigstore 署名との照合は別途)"}


def vc_redist(arch):
    """Microsoft の VC++ 再頒布可能パッケージ（aka.ms の最新を、版固定 URL に解決して記録）。torch が msvcp140 等を必要とするため。"""
    req = urllib.request.Request(f"https://aka.ms/vs/17/release/vc_redist.{arch}.exe", method="HEAD", headers={"User-Agent": "haas-phase0-lock"})
    final = urllib.request.urlopen(req, timeout=120).geturl()
    sha, n = sha_of(final)
    return {"name": "vc-redist", "version": "14.x (VC_redist." + arch + ".exe from aka.ms/vs/17/release; 取得日の最新)", "kind": "vc-redist",
            "filename": f"vc_redist.{arch}.exe", "url": final, "bytes": n, "sha256": sha, "index": "download.visualstudio.microsoft.com"}


ARMPL_EULA_URL = "https://documentation-service.arm.com/static/665ef1a9b726882bc0c930b0"


def extras(rid):
    """wheel にライセンス全文が含まれない部品の全文（版の git タグ固定）。ARM64 は torch 同梱の ArmPL の EULA も加える。"""
    url = f"https://raw.githubusercontent.com/google/sentencepiece/v{PINS['sentencepiece']}/LICENSE"
    sha, n = sha_of(url)
    out = [{"name": "sentencepiece-license", "version": PINS["sentencepiece"], "kind": "license-file", "filename": "sentencepiece-LICENSE",
            "url": url, "bytes": n, "sha256": sha, "index": "github.com/google/sentencepiece (tag v%s)" % PINS["sentencepiece"]}]
    if rid == "arm64":
        # Arm 公式。Arm Performance Libraries EULA v23.10（Document ID 109686_23.10_en、support.arm.com/documentation/109686/23-10/）。
        # 第三者ミラーは使わない。同内容の Simplified EULA（developer.arm.com/GetEula?Id=7af4b10f-2d30-45c6-a97b-048c222ec0ef）と
        # §1.1(c)(ii)・§2.1 の本文が一致することを確認済み。
        sha, n = sha_of(ARMPL_EULA_URL)
        out.append({"name": "armpl-eula", "version": "23.10", "kind": "license-file", "filename": "Arm-Performance-Libraries-EULA-23.10.pdf",
                    "url": ARMPL_EULA_URL, "bytes": n, "sha256": sha, "index": "documentation-service.arm.com (Arm Performance Libraries EULA 23.10)"})
    return out


def upstream():
    out = []
    for fn, expect in UPSTREAM.items():
        url = f"https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/resolve/{UPSTREAM_REV}/{fn}"
        sha, n = sha_of(url)
        if expect and sha != expect:
            raise SystemExit(f"{fn} の SHA-256 が設計書と不一致: {sha}")
        out.append({"name": f"haas-upstream/{fn}", "version": UPSTREAM_REV, "kind": "file", "filename": fn, "url": url,
                    "bytes": n, "sha256": sha, "index": "huggingface.co (固定リビジョン)"})
    return out


def main():
    up = upstream()
    for rid, c in RIDS.items():
        arts = [embed(c["embed"]), torch_wheel(c["plat"]), vc_redist(rid)] + extras(rid)
        arts += [pypi_wheel(n, v, c["plat"]) for n, v in PINS.items()]
        lock = {
            "lockFormat": 1,
            "rid": rid,
            "python": {"version": CPYTHON, "abi": "cp313", "tag": f"cp313-cp313-{c['plat']}"},
            "artifacts": arts,
            "upstream": up,
            "model": {"filename": "haas-ja-ternary.safetensors", "bytes": 174627045,
                      "sha256": "d213d05ce39b86a345ed165eec036d3620b040c0945ca66508297b98d3b5d84f",
                      "url": f"https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/resolve/{UPSTREAM_REV}/haas-ja-ternary.safetensors"},
        }
        (HERE / "lock").mkdir(exist_ok=True)
        (HERE / "lock" / f"{rid}.lock.json").write_text(json.dumps(lock, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        print(rid, sum(a["bytes"] for a in arts), "bytes (取得物合計)")


if __name__ == "__main__":
    main()
