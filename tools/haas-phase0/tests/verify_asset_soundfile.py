"""組み立て済み資産の soundfile 置換の実機検証（標準ライブラリのみ。ブートストラップ CPython で実行する）。

  python verify_asset_soundfile.py --asset haas-runtime-<rid>.zip --work <展開先の新規ディレクトリ> --wav part1.wav [--wav part2.wav]

1. 資産 zip を展開（検証は driver が別途行う。ここでは構成の確認用）し、libsndfile / 本物の SoundFile が無いことを確認する
2. 資産の python.exe（-I -B）で `import soundfile` が app/soundfile.py（互換モジュール）を指すことを確認する
3. 上流 haas.load_audio() が各 WAV を読み、標準ライブラリ wave の直読み（int16/32768）と全サンプル一致することを確認する
結果は JSON を標準出力へ出す。1 つでも不一致なら終了コード 1。
"""
import argparse
import json
import os
import subprocess
import sys
import wave
import zipfile

INNER = r'''
import json, os, sys, wave
import numpy as np
import soundfile
import haas
res = {"soundfileFile": soundfile.__file__, "compat": getattr(soundfile, "__compat__", False), "haasSoundfileIsCompat": haas.sf is soundfile, "wavs": []}
for p in sys.argv[1:]:
    w = haas.load_audio(p).numpy()
    with wave.open(p, "rb") as f:
        assert f.getsampwidth() == 2
        ch = f.getnchannels()
        raw = np.frombuffer(f.readframes(f.getnframes()), dtype="<i2").reshape(-1, ch)
        sr = f.getframerate()
    ref = (raw.astype(np.float32) / np.float32(32768.0)).mean(1)
    res["wavs"].append({"name": os.path.basename(p), "samples": int(len(w)), "sr": sr, "channels": ch,
                        "identical": bool(w.dtype == ref.dtype and w.shape == ref.shape and np.array_equal(w, ref)),
                        "maxAbsDiff": float(np.max(np.abs(w - ref))) if len(w) else 0.0})
print(json.dumps(res))
'''


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--asset", required=True)
    ap.add_argument("--work", required=True)
    ap.add_argument("--wav", action="append", required=True)
    a = ap.parse_args()
    if os.path.exists(a.work):
        sys.exit("work は新規ディレクトリを指定する")
    with zipfile.ZipFile(a.asset) as z:
        names = z.namelist()
        z.extractall(a.work)
    bad = [n for n in names if "sndfile" in n.lower() or "_soundfile_data" in n.lower() or "libmp3lame" in n.lower() or "libmpg123" in n.lower()
           or n.lower().startswith("lib/site-packages/soundfile")]
    inner = os.path.join(a.work, "_inner_check.py")
    with open(inner, "w", encoding="utf-8") as f:
        f.write(INNER)
    py = os.path.join(a.work, "python.exe")
    p = subprocess.run([py, "-I", "-B", inner] + [os.path.abspath(w) for w in a.wav], capture_output=True, text=True, cwd=a.work)
    if p.returncode != 0:
        print(json.dumps({"ok": False, "stderrTail": p.stderr[-600:]}))
        sys.exit(1)
    res = json.loads(p.stdout.strip().splitlines()[-1])
    res["forbiddenFilesInAsset"] = bad
    res["usesAppModule"] = res["soundfileFile"].replace("\\", "/").endswith("/app/soundfile.py") or res["soundfileFile"].replace("\\", "/").endswith("/app/soundfile.pyc")
    res["ok"] = (not bad and res["compat"] and res["haasSoundfileIsCompat"] and res["usesAppModule"] and all(w["identical"] for w in res["wavs"]))
    print(json.dumps(res, ensure_ascii=False, indent=1))
    sys.exit(0 if res["ok"] else 1)


if __name__ == "__main__":
    main()
