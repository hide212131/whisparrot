"""Haas ワーカーアダプター（フェーズ0スパイク）。

検証済みランタイムの python.exe から起動し、stdin/stdout の長さ付きフレームだけで親と通信する。
上流 haas.py / packing.py は無改変で import し、このファイルが IPC・状態遷移・入力検査を受け持つ。

フレーム（20 バイトヘッダ + ペイロード、すべてリトルエンディアン）:
    [u32 ペイロード長][u8 型][u8 版][u16 区間番号][u32 世代][u64 録音 ID][ペイロード]
区間番号は u16（1 録音の上限 512 区間に収まる）。制御・結果は UTF-8 JSON、音声は
    [u64 区間内の開始サンプル][float32 LE PCM（16 kHz mono）]

状態: hello → init → (import・ロード・合成 PCM ウォームアップ) → ready →
      { begin(区間宣言) → audio* → decode → result | error } を直列に繰り返す。stdin EOF で終了。

子はマイク・ネットワーク・音声ファイルを開かない。stdout はフレーム専用（fd 1 は起動直後に
退避して /dev/null に差し替える）。stderr には固定コードのみを書き、本文・パス・例外文字列は書かない。
"""
import json
import math
import os
import struct
import sys
import time

_T_PROCESS_START = time.perf_counter()

IPC_VERSION = 1
WORKER_VERSION = "haas-phase0-1"
HEADER = struct.Struct("<IBBHIQ")
MAX_PAYLOAD = 128 * 1024
MAX_AUDIO_FRAME_BYTES = 64 * 1024
MAX_SEGMENT_SAMPLES = 480_000
MAX_TEXT_BYTES = 32 * 1024
SAMPLE_RATE = 16_000

T_HELLO, T_INIT, T_READY, T_BEGIN, T_AUDIO, T_DECODE, T_RESULT, T_ERROR, T_ABORT = range(1, 10)
VALID_TYPES = set(range(1, 10))


def diag(code):
    """固定コードのみ。例外文字列・パス・本文は書かない。"""
    try:
        sys.stderr.write("haas-worker: " + code + "\n")
        sys.stderr.flush()
    except Exception:
        pass


class ProtocolError(Exception):
    def __init__(self, code, fatal=True):
        super().__init__(code)
        self.code = code
        self.fatal = fatal


class Io:
    def __init__(self):
        # fd 0/1 を退避し、以降の標準入出力を使う処理（ライブラリの print 等）から切り離す。
        self.rfd = os.dup(0)
        self.wfd = os.dup(1)
        if os.name == "nt":
            import msvcrt
            msvcrt.setmode(self.rfd, os.O_BINARY)
            msvcrt.setmode(self.wfd, os.O_BINARY)
        null = os.open(os.devnull, os.O_RDWR)
        os.dup2(null, 0)
        os.dup2(null, 1)
        os.close(null)
        self.r = os.fdopen(self.rfd, "rb", buffering=0)
        self.w = os.fdopen(self.wfd, "wb", buffering=0)

    def read_exact(self, n):
        buf = bytearray()
        while len(buf) < n:
            chunk = self.r.read(n - len(buf))
            if not chunk:
                if not buf:
                    return None
                raise ProtocolError("bad_frame")
            buf += chunk
        return bytes(buf)

    def read_frame(self):
        head = self.read_exact(HEADER.size)
        if head is None:
            return None
        length, ftype, ver, seg, gen, rec = HEADER.unpack(head)
        if ver != IPC_VERSION or ftype not in VALID_TYPES or length > MAX_PAYLOAD:
            raise ProtocolError("bad_frame")
        payload = self.read_exact(length) if length else b""
        if payload is None:
            raise ProtocolError("bad_frame")
        return ftype, seg, gen, rec, payload

    def write_frame(self, ftype, seg, gen, rec, payload=b""):
        if len(payload) > MAX_PAYLOAD:
            raise ProtocolError("internal")
        self.w.write(HEADER.pack(len(payload), ftype, IPC_VERSION, seg, gen, rec) + payload)

    def write_json(self, ftype, seg, gen, rec, obj):
        self.write_frame(ftype, seg, gen, rec, json.dumps(obj, ensure_ascii=False, separators=(",", ":")).encode("utf-8"))


# ---- メモリ計測（数値のみ） ----
def memory_counters():
    """(peak working set, peak commit, current working set, current private) バイト。取れなければ 0。"""
    try:
        if os.name == "nt":
            import ctypes
            from ctypes import wintypes

            class PMC(ctypes.Structure):
                _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD),
                            ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                            ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                            ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                            ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t),
                            ("PrivateUsage", ctypes.c_size_t)]

            k32 = ctypes.WinDLL("kernel32", use_last_error=True)
            k32.GetCurrentProcess.restype = wintypes.HANDLE
            psapi = ctypes.WinDLL("psapi", use_last_error=True)
            psapi.GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.POINTER(PMC), wintypes.DWORD]
            pmc = PMC()
            pmc.cb = ctypes.sizeof(PMC)
            if psapi.GetProcessMemoryInfo(k32.GetCurrentProcess(), ctypes.byref(pmc), pmc.cb):
                return pmc.PeakWorkingSetSize, pmc.PeakPagefileUsage, pmc.WorkingSetSize, pmc.PrivateUsage
            return 0, 0, 0, 0
        import resource
        peak = resource.getrusage(resource.RUSAGE_SELF).ru_maxrss
        peak = peak if sys.platform == "darwin" else peak * 1024
        return peak, peak, 0, 0
    except Exception:
        return 0, 0, 0, 0


def mem_json():
    pw, pc, cw, cc = memory_counters()
    return {"peakWs": pw, "peakCommit": pc, "ws": cw, "commit": cc}


def ms_since(t):
    return int((time.perf_counter() - t) * 1000)


class Engine:
    """init で import・ロード・ウォームアップを行い、以後 decode だけを直列に処理する。"""

    def __init__(self):
        self.model = None
        self.np = None
        self.torch = None
        self.haas = None

    def init(self, params):
        model_path = params.get("modelPath")
        precision = params.get("precision", "fp32")
        threads = params.get("threads")
        if not isinstance(model_path, str) or not os.path.isabs(model_path) or not os.path.isfile(model_path):
            raise ProtocolError("model_invalid")
        if precision not in ("fp32", "bf16"):
            raise ProtocolError("bad_param")
        if not isinstance(threads, int) or isinstance(threads, bool) or not 1 <= threads <= 64:
            raise ProtocolError("bad_param")
        stages = {}
        t = time.perf_counter()
        os.environ["OMP_NUM_THREADS"] = str(threads)
        import numpy as np
        import torch
        torch.set_num_threads(threads)
        torch.set_num_interop_threads(1)
        # 上流 haas.py（無改変）。モジュール先頭で soundfile を import する。
        import haas
        import packing  # noqa: F401  上流のまま。Haas.load が内部で import する。
        stages["importMs"] = ms_since(t)
        self.np, self.torch, self.haas = np, torch, haas
        t = time.perf_counter()
        dtype = torch.bfloat16 if precision == "bf16" else haas.inference_dtype("cpu", force_fp32=True)
        try:
            self.model = haas.Haas.load(model_path, device="cpu", dtype=dtype)
        except MemoryError:
            # 確保失敗（コミット上限・物理メモリ不足）。モデルが壊れているのではないので model_invalid とは区別する。
            raise ProtocolError("worker_out_of_memory")
        except Exception:
            raise ProtocolError("model_invalid")
        stages["loadMs"] = ms_since(t)
        stages["peakAfterLoad"] = mem_json()
        # 合成 PCM（決定的な疑似音声）で 1 回流して初回推論の遅延を ready 前に払う
        t = time.perf_counter()
        n = SAMPLE_RATE * 3
        wave = torch.from_numpy(np.array([0.1 * math.sin(2 * math.pi * 220 * i / SAMPLE_RATE) * (1 + math.sin(2 * math.pi * 3 * i / SAMPLE_RATE)) for i in range(n)], dtype=np.float32))
        try:
            self.model.transcribe([wave])
        except MemoryError:
            raise ProtocolError("worker_out_of_memory")
        except Exception:
            raise ProtocolError("init_failed")
        stages["warmupMs"] = ms_since(t)
        stages["threads"] = torch.get_num_threads()
        stages["torch"] = torch.__version__
        stages["dtype"] = str(self.model.dtype).replace("torch.", "")
        stages["python"] = sys.version.split()[0]
        return stages

    def decode(self, pcm_bytes):
        np, torch = self.np, self.torch
        arr = np.frombuffer(pcm_bytes, dtype="<f4")
        if not np.isfinite(arr).all():
            raise ProtocolError("bad_audio", fatal=False)
        wave = torch.from_numpy(np.array(arr, dtype=np.float32))
        t = time.perf_counter()
        try:
            text = self.model.transcribe([wave])[0]
        except Exception:
            raise ProtocolError("decode_failed", fatal=False)
        us = int((time.perf_counter() - t) * 1_000_000)
        return text, us


def serve():
    io = Io()
    engine = Engine()
    state = "start"
    pending = None  # {"seg","gen","rec","samples","got","chunks"}
    gen_rec = (0, 0)
    try:
        while True:
            frame = io.read_frame()
            if frame is None:  # stdin EOF
                return 0
            ftype, seg, gen, rec, payload = frame

            if ftype == T_HELLO:
                if state != "start":
                    raise ProtocolError("bad_state")
                try:
                    hello = json.loads(payload.decode("utf-8"))
                except Exception:
                    raise ProtocolError("bad_frame")
                if not isinstance(hello, dict) or hello.get("protocol") != IPC_VERSION:
                    raise ProtocolError("version_mismatch")
                io.write_json(T_HELLO, 0, gen, rec, {"protocol": IPC_VERSION, "worker": WORKER_VERSION})
                state = "hello"

            elif ftype == T_INIT:
                if state != "hello":
                    raise ProtocolError("bad_state")
                try:
                    params = json.loads(payload.decode("utf-8"))
                except Exception:
                    raise ProtocolError("bad_frame")
                if not isinstance(params, dict):
                    raise ProtocolError("bad_frame")
                t = time.perf_counter()
                stages = engine.init(params)
                stages["startToInitMs"] = int((t - _T_PROCESS_START) * 1000)
                stages["totalInitMs"] = ms_since(t)
                stages.update(mem_json())
                io.write_json(T_READY, 0, gen, rec, stages)
                state = "ready"
                gen_rec = (gen, 0)

            elif ftype == T_BEGIN:
                if state != "ready" or pending is not None or gen != gen_rec[0]:
                    raise ProtocolError("bad_state")
                try:
                    decl = json.loads(payload.decode("utf-8"))
                    samples = decl["samples"]
                except Exception:
                    raise ProtocolError("bad_frame")
                if not isinstance(samples, int) or isinstance(samples, bool) or not 1 <= samples <= MAX_SEGMENT_SAMPLES:
                    raise ProtocolError("bad_param", fatal=False)
                pending = {"seg": seg, "gen": gen, "rec": rec, "samples": samples, "got": 0, "chunks": []}

            elif ftype == T_AUDIO:
                if state != "ready" or pending is None or (seg, gen, rec) != (pending["seg"], pending["gen"], pending["rec"]):
                    raise ProtocolError("bad_state")
                body = len(payload) - 8
                if body <= 0 or body % 4 or len(payload) > MAX_AUDIO_FRAME_BYTES:
                    raise ProtocolError("bad_audio")
                (start,) = struct.unpack_from("<Q", payload)
                if start != pending["got"] or pending["got"] + body // 4 > pending["samples"]:
                    raise ProtocolError("bad_audio")
                pending["chunks"].append(payload[8:])
                pending["got"] += body // 4

            elif ftype == T_DECODE:
                if state != "ready" or pending is None or (seg, gen, rec) != (pending["seg"], pending["gen"], pending["rec"]):
                    raise ProtocolError("bad_state")
                p, pending = pending, None
                if p["got"] != p["samples"]:
                    raise ProtocolError("bad_audio")
                try:
                    text, us = engine.decode(b"".join(p["chunks"]))
                    raw = text.encode("utf-8")
                    if len(raw) > MAX_TEXT_BYTES:
                        raise ProtocolError("decode_failed", fatal=False)
                except ProtocolError as e:
                    if e.fatal:
                        raise
                    io.write_json(T_ERROR, seg, gen, rec, {"code": e.code, "fatal": False})
                    continue
                res = {"text": text, "decodeUs": us, "samples": p["samples"]}
                res.update(mem_json())
                io.write_json(T_RESULT, seg, gen, rec, res)

            elif ftype == T_ABORT:
                pending = None

            else:  # 子が受け取ってはならない型（READY/RESULT/ERROR）
                raise ProtocolError("bad_state")
    except ProtocolError as e:
        diag(e.code)
        try:
            io.write_json(T_ERROR, 0, 0, 0, {"code": e.code, "fatal": True})
        except Exception:
            pass
        return 2
    except Exception as e:  # 想定外。型名のみ（本文・パスを含み得るメッセージは出さない）
        diag("internal:" + type(e).__name__)
        try:
            io.write_json(T_ERROR, 0, 0, 0, {"code": "internal", "fatal": True})
        except Exception:
            pass
        return 3


if __name__ == "__main__":
    sys.exit(serve())
