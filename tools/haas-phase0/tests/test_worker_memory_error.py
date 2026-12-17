"""haas_worker.Engine.init が MemoryError を専用コード worker_out_of_memory で返す試験（モデル破損 model_invalid とは別）。

  python3 -I tests/test_worker_memory_error.py
numpy / torch / haas は差し替え（実物は不要）。一時ファイルは /tmp に作る。
"""
import importlib.util
import math
import os
import sys
import tempfile
import types
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("haas_worker", HERE / "worker" / "haas_worker.py")
hw = importlib.util.module_from_spec(spec)
spec.loader.exec_module(hw)


class FakeArray(list):
    pass


def install_fakes(load_exc=None, transcribe_exc=None):
    np = types.ModuleType("numpy")
    np.float32 = "float32"
    np.array = lambda a, dtype=None: FakeArray(a)
    torch = types.ModuleType("torch")
    torch.bfloat16 = "bf16"
    torch.set_num_threads = lambda n: None
    torch.set_num_interop_threads = lambda n: None
    torch.from_numpy = lambda a: a
    torch.get_num_threads = lambda: 1
    torch.__version__ = "0"

    class Model:
        dtype = "torch.float32"

        def transcribe(self, waves):
            if transcribe_exc:
                raise transcribe_exc
            return [""]

    haas = types.ModuleType("haas")
    haas.inference_dtype = lambda device, force_fp32=True: "float32"

    class Haas:
        @staticmethod
        def load(path, device, dtype):
            if load_exc:
                raise load_exc
            return Model()

    haas.Haas = Haas
    packing = types.ModuleType("packing")
    for n, m in (("numpy", np), ("torch", torch), ("haas", haas), ("packing", packing)):
        sys.modules[n] = m


def code_of(load_exc=None, transcribe_exc=None):
    install_fakes(load_exc, transcribe_exc)
    with tempfile.NamedTemporaryFile(suffix=".safetensors", delete=False) as f:
        path = f.name
    try:
        hw.Engine().init({"modelPath": path, "precision": "fp32", "threads": 2})
        return None
    except hw.ProtocolError as e:
        return e.code
    finally:
        os.unlink(path)


assert code_of() is None
assert code_of(load_exc=MemoryError()) == "worker_out_of_memory"
assert code_of(load_exc=ValueError("corrupt")) == "model_invalid"
assert code_of(transcribe_exc=MemoryError()) == "worker_out_of_memory"
assert code_of(transcribe_exc=RuntimeError("x")) == "init_failed"
print("ok: MemoryError -> worker_out_of_memory (load / warmup); other errors keep their codes")
