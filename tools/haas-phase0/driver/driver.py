"""フェーズ0 ドライバー（親の模擬）。標準ライブラリのみ。Windows ではランタイム資産に含まれない
ブートストラップ用の素の組み込み CPython（アプリ専用、レジストリ・システム Python 不使用）で実行する。

手順（設計 §2 の検証手順・§3 の起動手順の模擬）:
  1. 資産 zip を検証（サイズ・SHA-256）し、マニフェストの全ファイルを検査しながら兄弟一時ディレクトリへ展開
     （絶対パス・親参照・重複名・一覧外・シンボリックリンク・展開量超過を拒否）
  2. 展開物の全ファイルを読み直して照合（起動前検証。キャッシュ検証時間として別計測）
  3. 完了マーカーを付けて原子的に公開
  4. ワーカー（<runtime>/python.exe -I -B app/haas_worker.py）を起動 → hello → init → ready
  5. part1/part2 を上流 segments() 相当で区間に分け、各区間を begin/audio*/decode で送り result を受ける
  6. RTF（条件別）・CER・ピークメモリを JSON で出力
"""
import argparse
import array
import hashlib
import json
import math
import os
import shutil
import statistics
import struct
import subprocess
import sys
import time
import unicodedata
import wave
import zipfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import cer  # noqa: E402

HEADER = struct.Struct("<IBBHIQ")
IPC_VERSION = 1
T_HELLO, T_INIT, T_READY, T_BEGIN, T_AUDIO, T_DECODE, T_RESULT, T_ERROR, T_ABORT = range(1, 10)
MARKER = ".haas-runtime-ok"
AUDIO_CHUNK = 16_000  # 64,000 バイト + 8 ≤ 64 KiB
GENERATION = 1


def sha256_file(path, bufsize=1 << 20):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        while chunk := f.read(bufsize):
            h.update(chunk)
    return h.hexdigest()


def now():
    return time.perf_counter()


# ------------------------------------------------------------------ 展開と検証
class RuntimeInvalid(Exception):
    pass


def safe_rel(path):
    if not path or path.startswith("/") or "\\" in path or ":" in path or "\x00" in path:
        raise RuntimeInvalid("unsafe path: " + path)
    parts = path.split("/")
    if any(p in ("", ".", "..") or p.endswith((" ", ".")) for p in parts):
        raise RuntimeInvalid("unsafe path: " + path)
    return path


def check_manifest(manifest, rid):
    if manifest.get("format") != 1 or manifest.get("rid") != rid:
        raise RuntimeInvalid("manifest format/rid")
    seen, total = set(), 0
    for f in manifest["files"]:
        safe_rel(f["path"])
        key = f["path"].lower()
        if key in seen:
            raise RuntimeInvalid("duplicate path (case-insensitive): " + f["path"])
        seen.add(key)
        if not isinstance(f["size"], int) or f["size"] < 0:
            raise RuntimeInvalid("bad size")
        total += f["size"]
    if total != manifest["totalBytes"]:
        raise RuntimeInvalid("totalBytes mismatch")
    return total


def extract_verified(asset, manifest, dest):
    """検証しながら dest（存在しない）へ原子的に展開する。分解時間を返す。"""
    t_all = now()
    t = now()
    arc = manifest["archive"]
    if os.path.getsize(asset) != arc["bytes"] or sha256_file(asset) != arc["sha256"]:
        raise RuntimeInvalid("archive size/hash mismatch")
    t_archive_hash = now() - t
    total = check_manifest(manifest, manifest["rid"])
    expected = {f["path"]: f for f in manifest["files"]}
    parent = os.path.dirname(dest)
    os.makedirs(parent, exist_ok=True)
    tmp = dest + ".tmp-%d" % os.getpid()
    if os.path.exists(tmp):
        shutil.rmtree(tmp)
    os.makedirs(tmp)
    t = now()
    written = 0
    with zipfile.ZipFile(asset) as z:
        infos = z.infolist()
        names = [i.filename for i in infos]
        if len(set(n.lower() for n in names)) != len(names) or set(names) != set(expected):
            raise RuntimeInvalid("zip entries differ from manifest")
        for i in infos:
            if i.is_dir() or (i.external_attr >> 16) & 0o170000 == 0o120000:
                raise RuntimeInvalid("directory/symlink entry")
            e = expected[i.filename]
            if i.file_size != e["size"]:
                raise RuntimeInvalid("size mismatch: " + i.filename)
            out = os.path.join(tmp, *i.filename.split("/"))
            os.makedirs(os.path.dirname(out), exist_ok=True)
            h = hashlib.sha256()
            n = 0
            with z.open(i) as src, open(out, "xb") as dst:
                while chunk := src.read(1 << 20):
                    n += len(chunk)
                    written += len(chunk)
                    if n > e["size"] or written > total:
                        raise RuntimeInvalid("extraction exceeds manifest")
                    h.update(chunk)
                    dst.write(chunk)
            if n != e["size"] or h.hexdigest() != e["sha256"]:
                raise RuntimeInvalid("file hash mismatch: " + i.filename)
    t_extract = now() - t
    t = now()
    verify_tree(tmp, manifest)
    t_verify = now() - t
    with open(os.path.join(tmp, MARKER), "w") as f:
        f.write(manifest["manifestDigest"])
    os.replace(tmp, dest) if not os.path.exists(dest) else shutil.rmtree(tmp)
    return {"archiveHashMs": int(t_archive_hash * 1000), "extractMs": int(t_extract * 1000),
            "verifyMs": int(t_verify * 1000), "totalMs": int((now() - t_all) * 1000)}


def verify_tree(root, manifest):
    """展開後の全ファイルを読んで照合し、一覧外のファイル・reparse point を拒否する（起動前検証）。"""
    expected = {f["path"]: f for f in manifest["files"]}
    found = set()
    for dp, dns, fns in os.walk(root, followlinks=False):
        for d in dns:
            p = os.path.join(dp, d)
            if os.path.islink(p) or _is_reparse(p):
                raise RuntimeInvalid("reparse point: " + d)
        for fn in fns:
            p = os.path.join(dp, fn)
            rel = os.path.relpath(p, root).replace(os.sep, "/")
            if rel == MARKER:
                continue
            if rel not in expected or os.path.islink(p) or _is_reparse(p):
                raise RuntimeInvalid("unexpected file: " + rel)
            e = expected[rel]
            if os.path.getsize(p) != e["size"] or sha256_file(p) != e["sha256"]:
                raise RuntimeInvalid("verify mismatch: " + rel)
            found.add(rel)
    if found != set(expected):
        raise RuntimeInvalid("missing files")


def _is_reparse(path):
    if os.name != "nt":
        return False
    try:
        return bool(os.lstat(path).st_file_attributes & 0x400)
    except OSError:
        return True


# ------------------------------------------------------------------ メモリ・Job
def child_memory(proc):
    """親側から子の (peak working set, peak commit, ws, private) を取る。取れなければ None。"""
    if os.name != "nt":
        return None
    import ctypes
    from ctypes import wintypes

    class PMC(ctypes.Structure):
        _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD),
                    ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                    ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                    ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                    ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t),
                    ("PrivateUsage", ctypes.c_size_t)]
    psapi = ctypes.WinDLL("psapi")
    psapi.GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.POINTER(PMC), wintypes.DWORD]
    pmc = PMC()
    pmc.cb = ctypes.sizeof(PMC)
    if psapi.GetProcessMemoryInfo(int(proc._handle), ctypes.byref(pmc), pmc.cb):
        return {"peakWs": pmc.PeakWorkingSetSize, "peakCommit": pmc.PeakPagefileUsage, "ws": pmc.WorkingSetSize, "commit": pmc.PrivateUsage}
    return None


def make_kill_on_close_job(proc):
    """子を Job Object（親終了時 kill）に所属させる。失敗しても計測は続行（None）。"""
    if os.name != "nt":
        return None
    try:
        import ctypes
        from ctypes import wintypes
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        k32.CreateJobObjectW.restype = wintypes.HANDLE
        job = k32.CreateJobObjectW(None, None)

        class BASIC(ctypes.Structure):
            _fields_ = [("PerProcessUserTimeLimit", ctypes.c_int64), ("PerJobUserTimeLimit", ctypes.c_int64),
                        ("LimitFlags", wintypes.DWORD), ("MinimumWorkingSetSize", ctypes.c_size_t),
                        ("MaximumWorkingSetSize", ctypes.c_size_t), ("ActiveProcessLimit", wintypes.DWORD),
                        ("Affinity", ctypes.c_size_t), ("PriorityClass", wintypes.DWORD), ("SchedulingClass", wintypes.DWORD)]

        class IOC(ctypes.Structure):
            _fields_ = [(n, ctypes.c_uint64) for n in ("a", "b", "c", "d", "e", "f")]

        class EXT(ctypes.Structure):
            _fields_ = [("Basic", BASIC), ("Io", IOC), ("ProcessMemoryLimit", ctypes.c_size_t),
                        ("JobMemoryLimit", ctypes.c_size_t), ("PeakProcessMemoryUsed", ctypes.c_size_t),
                        ("PeakJobMemoryUsed", ctypes.c_size_t)]
        info = EXT()
        info.Basic.LimitFlags = 0x2000  # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        ok = k32.SetInformationJobObject(wintypes.HANDLE(job), 9, ctypes.byref(info), ctypes.sizeof(info))
        ok = ok and k32.AssignProcessToJobObject(wintypes.HANDLE(job), wintypes.HANDLE(int(proc._handle)))
        return job if ok else None
    except Exception:
        return None


# ------------------------------------------------------------------ ワーカー IPC
class Worker:
    def __init__(self, runtime, model, threads, stderr_path, precision="fp32"):
        self.runtime = runtime
        env = {"PYTHONDONTWRITEBYTECODE": "1", "PYTHONNOUSERSITE": "1", "PYTHONUTF8": "1"}
        for k in ("SystemRoot", "windir", "TEMP", "TMP", "PATHEXT", "COMSPEC"):  # 最小限（認証情報・Python 設定・PATH は渡さない）
            if k in os.environ:
                env[k] = os.environ[k]
        exe = os.path.join(runtime, "python.exe" if os.name == "nt" else "python")
        flags = 0x08000000 if os.name == "nt" else 0  # CREATE_NO_WINDOW
        self.stderr_f = open(stderr_path, "wb")
        t0 = now()
        self.proc = subprocess.Popen([exe, "-I", "-B", os.path.join(runtime, "app", "haas_worker.py")], stdin=subprocess.PIPE,
                                     stdout=subprocess.PIPE, stderr=self.stderr_f, env=env, cwd=runtime, creationflags=flags, close_fds=True)
        self.job = make_kill_on_close_job(self.proc)
        self.rec = 0
        self.send_json(T_HELLO, 0, 0, {"protocol": IPC_VERSION})
        ftype, _, _, _, payload = self.recv()
        if ftype != T_HELLO:
            raise RuntimeError("hello: " + repr(ftype) + " " + payload.decode("utf-8", "replace"))
        self.hello = json.loads(payload)
        self.t_hello = now() - t0
        t1 = now()
        self.send_json(T_INIT, 0, 0, {"modelPath": model, "precision": precision, "threads": threads})
        ftype, _, _, _, payload = self.recv()
        self.t_ready = now() - t1
        if ftype != T_READY:
            raise RuntimeError("ready: " + repr(ftype) + " " + payload.decode("utf-8", "replace"))
        self.ready = json.loads(payload)
        self.t_spawn_to_ready = now() - t0

    def send(self, ftype, seg, rec, payload=b""):
        self.proc.stdin.write(HEADER.pack(len(payload), ftype, IPC_VERSION, seg, GENERATION, rec) + payload)
        self.proc.stdin.flush()

    def send_json(self, ftype, seg, rec, obj):
        self.send(ftype, seg, rec, json.dumps(obj).encode("utf-8"))

    def recv(self):
        head = self._read(HEADER.size)
        length, ftype, ver, seg, gen, rec = HEADER.unpack(head)
        if ver != IPC_VERSION or length > 128 * 1024:
            raise RuntimeError("bad frame from worker")
        return ftype, seg, gen, rec, self._read(length) if length else b""

    def _read(self, n):
        buf = b""
        while len(buf) < n:
            c = self.proc.stdout.read(n - len(buf))
            if not c:
                raise RuntimeError("worker closed stdout (exit=%s)" % self.proc.poll())
            buf += c
        return buf

    def decode(self, seg, rec, pcm_f32le):
        """1 区間を送って result を受ける。(text, worker_decode_us, round_trip_s, result_json)。"""
        n = len(pcm_f32le) // 4
        t0 = now()
        self.send_json(T_BEGIN, seg, rec, {"samples": n})
        for off in range(0, n, AUDIO_CHUNK):
            chunk = pcm_f32le[off * 4:(off + AUDIO_CHUNK) * 4]
            self.send(T_AUDIO, seg, rec, struct.pack("<Q", off) + chunk)
        self.send(T_DECODE, seg, rec)
        ftype, rseg, gen, rrec, payload = self.recv()
        rt = now() - t0
        if ftype == T_ERROR:
            raise RuntimeError("worker error " + payload.decode("utf-8"))
        if ftype != T_RESULT or (rseg, gen, rrec) != (seg, GENERATION, rec):
            raise RuntimeError("unexpected frame %r" % ftype)
        r = json.loads(payload)
        return r["text"], r["decodeUs"], rt, r

    def close(self):
        mem = child_memory(self.proc)
        try:
            self.proc.stdin.close()  # EOF で終了
            code = self.proc.wait(timeout=30)
        except Exception:
            self.proc.kill()
            code = "killed"
        self.stderr_f.close()
        return code, mem


# ------------------------------------------------------------------ 音声
def load_wav(path):
    with wave.open(path, "rb") as w:
        assert w.getframerate() == 16000 and w.getnchannels() == 1 and w.getsampwidth() == 2, "16 kHz mono 16-bit 前提"
        raw = w.readframes(w.getnframes())
    a = array.array("h")
    a.frombytes(raw)
    if sys.byteorder != "little":
        a.byteswap()
    return array.array("f", (x / 32768.0 for x in a))


def segments(wave_f):
    """上流 haas.py segments() と同じ: 30 秒超なら 22〜29 秒の 40 ms 窓で平均二乗エネルギー最小の窓の中心で切る。"""
    out = []
    w = wave_f
    while len(w) > 30 * 16000:
        stop = min(30 * 16000, len(w) - 16000)
        end = stop - stop % 640
        best, best_i = None, 0
        for i, s in enumerate(range(22 * 16000, end, 640)):
            seg = w[s:s + 640]
            if len(seg) < 640:
                break
            e = sum(x * x for x in seg) / 640
            if best is None or e < best:
                best, best_i = e, i
        cut = 22 * 16000 + best_i * 640 + 320
        out.append(w[:cut])
        w = w[cut:]
    out.append(w)
    return out


def pcm_bytes(seg):
    a = array.array("f", seg)
    if sys.byteorder != "little":
        a.byteswap()
    return a.tobytes()


# ------------------------------------------------------------------ メイン
def pct(vals, p):
    s = sorted(vals)
    k = (len(s) - 1) * p
    lo, hi = math.floor(k), math.ceil(k)
    return s[lo] + (s[hi] - s[lo]) * (k - lo)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--asset", required=True)
    ap.add_argument("--manifest", required=True)
    ap.add_argument("--work", required=True, help="展開先の親ディレクトリ")
    ap.add_argument("--audio-dir", required=True)
    ap.add_argument("--refs-dir", required=True)
    ap.add_argument("--model", required=True)
    ap.add_argument("--threads", type=int, default=2)
    ap.add_argument("--runs", type=int, default=6, help="各 part のデコード回数（初回を含む）")
    ap.add_argument("--out", required=True)
    ap.add_argument("--ready-only", action="store_true", help="ready まで（cold ready 計測）で終了")
    ap.add_argument("--keep", action="store_true", help="展開物を残す（既定は再利用せず都度展開）")
    ap.add_argument("--reuse", action="store_true", help="展開済みを再利用し展開時間は 0 とする（検証は実施）")
    a = ap.parse_args()

    manifest = json.load(open(a.manifest, encoding="utf-8"))
    manifest["manifestDigest"] = sha256_file(a.manifest)
    dest = os.path.join(a.work, "haas-" + manifest["manifestDigest"][:16])
    result = {"rid": manifest["rid"], "threads": a.threads, "runs": a.runs, "python": sys.version.split()[0], "platform": sys.platform}
    cold = {}
    if os.path.isdir(dest) and a.reuse:
        t = now()
        verify_tree(dest, manifest)
        cold["cacheVerifyMs"] = int((now() - t) * 1000)
        cold["extract"] = None
    else:
        if os.path.isdir(dest):
            shutil.rmtree(dest)
        cold["extract"] = extract_verified(a.asset, manifest, dest)
        t = now()
        verify_tree(dest, manifest)  # 展開済みキャッシュを起動前に再照合する場合の時間（キャッシュ検証時間）
        cold["cacheVerifyMs"] = int((now() - t) * 1000)
    result["cold"] = cold

    parts = {}
    for p in () if a.ready_only else ("part1", "part2"):
        wv = load_wav(os.path.join(a.audio_dir, p + ".wav"))
        parts[p] = {"wave": wv, "segs": segments(wv), "ref": open(os.path.join(a.refs_dir, "ref-" + p + ".txt"), encoding="utf-8").read(),
                    "wavSha256": sha256_file(os.path.join(a.audio_dir, p + ".wav"))}
    result["segments"] = {p: [len(s) for s in v["segs"]] for p, v in parts.items()}

    stderr_path = os.path.join(a.work, "worker-stderr.log")
    w = Worker(dest, a.model, a.threads, stderr_path)
    result["cold"]["spawnToHelloMs"] = int(w.t_hello * 1000)
    result["cold"]["initToReadyMs"] = int(w.t_ready * 1000)
    result["cold"]["spawnToReadyMs"] = int(w.t_spawn_to_ready * 1000)
    result["ready"] = w.ready
    result["hello"] = w.hello
    if a.ready_only:
        result["workerExit"], result["childMemoryFromParent"] = w.close()
        json.dump(result, open(a.out, "w", encoding="utf-8"), ensure_ascii=False, indent=2)
        print(json.dumps({k: result[k] for k in ("rid", "threads", "cold", "ready", "workerExit", "childMemoryFromParent")}, ensure_ascii=False))
        return

    result["runsDetail"] = {}
    rec = 0
    for p, v in parts.items():
        dur = len(v["wave"]) / 16000
        runs = []
        texts = []
        for r in range(a.runs):
            rec += 1
            t0 = now()
            txt, dec_us, rts, last = "", 0, 0.0, None
            for si, sg in enumerate(v["segs"], 1):
                t, us, rt, last = w.decode(si, rec, pcm_bytes(sg))
                txt += t
                dec_us += us
                rts += rt
            wall = now() - t0
            runs.append({"run": r + 1, "audioSec": round(dur, 3), "decodeSec": dec_us / 1e6, "roundTripSec": rts, "wallSec": wall,
                         "rtf": dec_us / 1e6 / dur, "rtfRoundTrip": rts / dur, "peakWs": last["peakWs"], "peakCommit": last["peakCommit"]})
            texts.append(txt)
        rtfs = [x["rtf"] for x in runs]
        warm = rtfs[1:]
        cr, d, n = cer.compute(v["ref"], texts[-1], True)
        cr2, d2, n2 = cer.compute(v["ref"], texts[-1], False)
        result["runsDetail"][p] = {
            "runs": runs, "wavSha256": v["wavSha256"], "textSha256": hashlib.sha256(texts[-1].encode("utf-8")).hexdigest(),
            "textsIdentical": len(set(texts)) == 1, "text": texts[-1],
            "rtfFirst": rtfs[0], "rtfP50All": statistics.median(rtfs), "rtfP50Warm": statistics.median(warm) if warm else None,
            "rtfWarmMin": min(warm) if warm else None, "rtfWarmMax": max(warm) if warm else None,
            "cerStripPunct": cr, "cerStripPunctDist": d, "cerRefLen": n, "cerSpaceOnly": cr2, "cerSpaceOnlyDist": d2, "cerSpaceOnlyRefLen": n2,
        }
    code, mem = w.close()
    result["workerExit"] = code
    result["childMemoryFromParent"] = mem
    result["workerStderr"] = open(stderr_path, "rb").read().decode("utf-8", "replace")[-2000:]
    json.dump(result, open(a.out, "w", encoding="utf-8"), ensure_ascii=False, indent=2)
    print(json.dumps({k: result[k] for k in ("rid", "threads", "cold", "workerExit", "childMemoryFromParent")}, ensure_ascii=False))
    for p, d in result["runsDetail"].items():
        print(p, "rtf first %.3f p50warm %.3f p50all %.3f cer %.4f%% identical=%s" % (d["rtfFirst"], d["rtfP50Warm"] or 0, d["rtfP50All"], d["cerStripPunct"] * 100, d["textsIdentical"]))
    if not a.keep and not a.reuse:
        pass


if __name__ == "__main__":
    main()
