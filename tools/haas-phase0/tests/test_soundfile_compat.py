"""worker/soundfile.py（互換モジュール）を本物の python-soundfile と突き合わせる試験。

  uv run --with soundfile --with numpy python -I tests/test_soundfile_compat.py [互換モジュールのパス]
本物の soundfile は比較用にのみ使い、資産には入らない。一時 WAV は /tmp に作る。
"""
import sys, io, struct, wave, importlib.util, numpy as np
spec = importlib.util.spec_from_file_location("compat_sf", sys.argv[1] if len(sys.argv) > 1 else str(__import__("pathlib").Path(__file__).resolve().parents[1] / "worker" / "soundfile.py")); c = importlib.util.module_from_spec(spec); spec.loader.exec_module(c)
import soundfile as real
assert not getattr(real, "__compat__", False)
rng = np.random.default_rng(0)
def mk(path, fmt, bits, ch, n=1000, extensible=False):
    x = rng.uniform(-1, 1, (n, ch))
    if fmt == 1:
        if bits == 16: raw = (x*32767).astype("<i2").tobytes()
        elif bits == 32: raw = (x*2147483647).astype("<i4").tobytes()
        else:
            v = (x*8388607).astype(np.int32).reshape(-1); raw = b"".join(struct.pack("<i", int(a))[:3] for a in v)
    else:
        raw = x.astype("<f4" if bits == 32 else "<f8").tobytes()
    w = bits//8*ch
    if extensible:
        guid = struct.pack("<H", fmt) + bytes.fromhex("000000001000800000AA00389B71")
        f = struct.pack("<HHIIHH", 0xFFFE, ch, 16000, 16000*w, w, bits) + struct.pack("<HHI", 22, bits, 3) + guid
    else:
        f = struct.pack("<HHIIHH", fmt, ch, 16000, 16000*w, w, bits)
    body = b"WAVE" + b"fmt " + struct.pack("<I", len(f)) + f + b"LIST" + struct.pack("<I", 3) + b"abc\0" + b"data" + struct.pack("<I", len(raw)) + raw
    open(path, "wb").write(b"RIFF" + struct.pack("<I", len(body)) + body)
n = 0
for fmt, bits in [(1,16),(1,24),(1,32),(3,32),(3,64)]:
    for ch in (1, 2):
        for ext in (False, True):
            p = f"/tmp/t_{fmt}_{bits}_{ch}_{ext}.wav"; mk(p, fmt, bits, ch, extensible=ext)
            for kw in [dict(dtype="float32", always_2d=True), dict(dtype="float64"), dict(dtype="float32", start=100, stop=500), dict(dtype="float32", start=-300), dict(frames=77, start=10, dtype="float32", always_2d=True), dict(stop=-5), dict(frames=5000), dict(start=2000)]:
                a, ra = real.read(p, **kw); b, rb = c.read(p, **kw)
                assert ra == rb and a.dtype == b.dtype and a.shape == b.shape and np.array_equal(a, b), (p, kw, a.shape, b.shape)
                n += 1
            with open(p, "rb") as fh:
                assert np.array_equal(real.read(p)[0], c.read(fh)[0])
print("match real soundfile:", n, "cases")
# errors
def bad(b, **kw):
    try: c.read(io.BytesIO(b), **kw)
    except c.SoundFileError as e: return str(e)
    raise AssertionError("no error")
print(bad(b"ID3\x04"+b"\0"*100))
w8 = io.BytesIO(); ww = wave.open(w8, "wb"); ww.setnchannels(1); ww.setsampwidth(1); ww.setframerate(8000); ww.writeframes(b"\x80"*10); ww.close()
print(bad(w8.getvalue()))
print(bad(open("/tmp/t_1_16_1_False.wav","rb").read(), dtype="int16"))
print(bad(open("/tmp/t_1_16_1_False.wav","rb").read(), fill_value=0))
print(bad(open("/tmp/t_1_16_1_False.wav","rb").read()[:30]))
print(bad(b"RF64"+b"\0"*100))
