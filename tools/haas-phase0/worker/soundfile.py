"""`soundfile` 互換の最小モジュール（純 Python + NumPy）。

これは libsndfile / python-soundfile（LGPL-2.1 の libsndfile を同梱する配布物）ではなく、
上流 Haas の `haas.py` が使う範囲だけを再実装した互換実装である。LGPL のコードは一切含まない。
ランタイム資産は本物の SoundFile ホイール・libsndfile 一式（libmp3lame・libmpg123・FLAC 等）を同梱せず、
このファイルを `app/soundfile.py` として置く（`python313._pth` の並びで他の `soundfile` より先に解決される。
資産内に本物の SoundFile は存在しない）。

上流の利用箇所は `haas.py: load_audio()` の
    sf.read(src, dtype="float32", always_2d=True)
の 1 か所のみ。製品のワーカー経路では PCM を IPC で受け取り `transcribe()` を直接呼ぶため `load_audio()` は通らず、
このモジュールは `import soundfile` が成立することと、開発・検証時の WAV 読みのためにある。

対応範囲（これ以外は SoundFileError を送出する。黙って別の解釈をしない）:
  - コンテナ: RIFF/WAVE（リトルエンディアン）。fmt が PCM(1)・IEEE float(3)・WAVE_FORMAT_EXTENSIBLE（サブ形式が 1 か 3）
  - サンプル形式: PCM 16/24/32 bit、float 32/64 bit。チャンネル数は 1 以上
  - read(file, frames=-1, start=0, stop=None, dtype="float64", always_2d=False)
      file はパス（str / os.PathLike）またはバイナリのファイルオブジェクト（read・seek が使えるもの）
      dtype は "float32" / "float64"。整数 PCM は libsndfile の正規化（16bit: /32768、24bit: /2^23、32bit: /2^31）と同じ
      start/stop は負数も可（slice と同じ解釈）。frames を与えると stop より優先
  - 非対応: MP3・FLAC・OGG などの WAV 以外、8bit PCM、A-law/μ-law/ADPCM、RF64/RIFX、整数 dtype、fill_value・out・
    format/subtype などの追加引数、書き込み（SoundFile クラス・write）
"""
import os
import struct

import numpy as np

__version__ = "0.0-haas-compat"
__compat__ = True  # 本物の soundfile ではないことの目印（検証用）

__all__ = ["read", "SoundFileError", "__version__", "__compat__"]


class SoundFileError(RuntimeError):
    """非対応の形式・壊れた WAV・非対応の引数。"""


_WAVE_PCM = 1
_WAVE_FLOAT = 3
_WAVE_EXTENSIBLE = 0xFFFE
_MAX_HEADER_SCAN = 64 * 1024 * 1024  # data チャンクを探す際に読み飛ばす上限（異常入力の打ち切り）


def _read_exact(f, n):
    b = f.read(n)
    if b is None or len(b) != n:
        raise SoundFileError("truncated or invalid WAV file")
    return b


def _parse_header(f):
    """(format_tag, channels, samplerate, bits, data_offset, data_bytes) を返す。f は先頭から読める状態。"""
    riff = _read_exact(f, 12)
    if riff[:4] in (b"RF64", b"RIFX", b"BW64"):
        raise SoundFileError("unsupported container: " + riff[:4].decode("ascii"))
    if riff[:4] != b"RIFF" or riff[8:12] != b"WAVE":
        raise SoundFileError("not a RIFF/WAVE file (only WAV is supported)")
    pos = 12
    fmt = None
    while True:
        if pos > _MAX_HEADER_SCAN:
            raise SoundFileError("WAV header too large")
        f.seek(pos)
        hdr = f.read(8)
        if hdr is None or len(hdr) < 8:
            raise SoundFileError("no data chunk found")
        cid, size = hdr[:4], struct.unpack("<I", hdr[4:])[0]
        body = pos + 8
        if cid == b"fmt ":
            if size < 16 or size > 4096:
                raise SoundFileError("bad fmt chunk")
            raw = _read_exact(f, size)
            tag, ch, rate, _brate, align, bits = struct.unpack("<HHIIHH", raw[:16])
            if tag == _WAVE_EXTENSIBLE:
                if size < 40:
                    raise SoundFileError("bad WAVE_FORMAT_EXTENSIBLE fmt chunk")
                tag = struct.unpack("<H", raw[24:26])[0]  # サブ形式 GUID の先頭 2 バイト
            fmt = (tag, ch, rate, bits, align)
        elif cid == b"data":
            if fmt is None:
                raise SoundFileError("data chunk before fmt chunk")
            f.seek(0, os.SEEK_END)
            end = f.tell()
            avail = max(0, end - body)
            # ストリーム書き出しの 0 / 0xFFFFFFFF や実体より大きい宣言は、実際に読める範囲へ切り詰める
            nbytes = avail if size in (0, 0xFFFFFFFF) or size > avail else size
            return fmt + (body, nbytes)
        pos = body + size + (size & 1)


def _sample_layout(tag, bits):
    """(numpy の読み取り dtype 名, バイト幅, 24bit か, 整数のスケール) を返す。非対応は例外。"""
    if tag == _WAVE_PCM:
        if bits == 16:
            return "<i2", 2, False, 1.0 / 32768.0
        if bits == 24:
            return None, 3, True, 1.0 / 8388608.0
        if bits == 32:
            return "<i4", 4, False, 1.0 / 2147483648.0
        raise SoundFileError(f"unsupported PCM bit depth: {bits} (only 16/24/32)")
    if tag == _WAVE_FLOAT:
        if bits == 32:
            return "<f4", 4, False, None
        if bits == 64:
            return "<f8", 8, False, None
        raise SoundFileError(f"unsupported float bit depth: {bits} (only 32/64)")
    raise SoundFileError(f"unsupported WAV format tag: {tag:#06x} (only PCM and IEEE float)")


def _decode(raw, tag, bits, channels, dtype):
    npdt, width, is24, scale = _sample_layout(tag, bits)
    n = len(raw) // (width * channels)
    raw = raw[: n * width * channels]
    if is24:
        b = np.frombuffer(raw, dtype=np.uint8).reshape(-1, 3).astype(np.int32)
        v = (b[:, 0] << 8) | (b[:, 1] << 16) | (b[:, 2] << 24)  # 上位 24bit に置き、算術シフトで符号拡張
        out = (v >> 8).astype(dtype) * dtype(scale)
    elif scale is not None:
        out = np.frombuffer(raw, dtype=npdt).astype(dtype) * dtype(scale)
    else:
        out = np.frombuffer(raw, dtype=npdt).astype(dtype)
    return out.reshape(n, channels)


def read(file, frames=-1, start=0, stop=None, dtype="float64", always_2d=False, **kwargs):
    """python-soundfile の `soundfile.read` の WAV 限定サブセット。(data, samplerate) を返す。"""
    if kwargs:
        raise SoundFileError("unsupported argument(s): " + ", ".join(sorted(kwargs)))
    if dtype not in ("float32", "float64"):
        raise SoundFileError(f"unsupported dtype: {dtype!r} (only float32/float64)")
    dt = np.dtype(dtype).type

    opened = None
    if isinstance(file, (str, bytes, os.PathLike)):
        opened = open(file, "rb")
        f = opened
    elif hasattr(file, "read") and hasattr(file, "seek"):
        f = file
    else:
        raise SoundFileError("file must be a path or a binary file object")
    try:
        f.seek(0)
        tag, channels, rate, bits, align, data_off, data_bytes = _parse_header(f)
        _npdt, width, _is24, _scale = _sample_layout(tag, bits)
        if channels < 1 or rate < 1 or align != width * channels:
            raise SoundFileError("inconsistent fmt chunk")
        total = data_bytes // align
        lo, hi, _ = slice(start, stop).indices(total)
        if hi < lo:
            hi = lo
        n = (hi - lo) if frames is None or frames < 0 else frames
        n = max(0, min(n, total - lo))
        f.seek(data_off + lo * align)
        raw = _read_exact(f, n * align) if n else b""
    finally:
        if opened is not None:
            opened.close()
    data = _decode(raw, tag, bits, channels, dt)
    if channels == 1 and not always_2d:
        data = data[:, 0]
    return data, rate
