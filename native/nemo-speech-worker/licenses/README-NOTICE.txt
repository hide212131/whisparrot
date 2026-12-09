whisparrot - Nemotron speech worker: third-party notices
=========================================================

This folder is extracted next to nemo-speech-worker.exe (under
%LOCALAPPDATA%\whisparrot\runtime\<version>\<rid>\nemo-worker-<hash>\licenses\).
It lists what the bundled worker (nemo-speech-worker.exe and the DLLs beside it)
contains and the license texts that apply.

What is bundled
---------------
* nemo-speech-worker.exe  - whisparrot's own small IPC front end (native/nemo-speech-worker/worker.cpp in the
  whisparrot repository), linked against the NeMo-Speech.cpp ASR library.
* nemo_speech_asr.dll, nemo_speech_asr_c.dll  - NeMo-Speech.cpp (NVIDIA), ASR-only CPU build, v0.3.1,
  pinned upstream commit abb0523 (https://github.com/NVIDIA/NeMo-Speech.cpp). Apache License 2.0.
  See NeMo-Speech.cpp-LICENSE.txt and NeMo-Speech.cpp-NOTICE.txt.
* ggml.dll, ggml-base.dll, ggml-cpu.dll  - ggml (ggml-org/llama.cpp, "The ggml authors"). MIT License.
  See ggml-llama.cpp-LICENSE.txt. The ggml tree was built from the pinned llama.cpp checkout with the patch series
  in the upstream repository's patches\ directory applied (changes to ggml/llama.cpp are those patches, which
  are part of NeMo-Speech.cpp and licensed under its Apache-2.0 terms; the CPU build uses the ggml-cpu patch(es)).
* SentencePiece (statically linked into the ASR library, from vcpkg). Apache License 2.0.
  Its dependencies Protocol Buffers (BSD-3-Clause), Abseil (Apache-2.0) and utf8_range (MIT) are included
  as the vcpkg package copyright files. See vcpkg-*-copyright.txt.
* Microsoft Visual C++ runtime (msvcp140.dll, vcruntime140.dll, vcruntime140_1.dll), redistributed unmodified under
  Microsoft's Visual Studio redistribution terms.

What is NOT in this build
-------------------------
KenLM and Flashlight Text (the LM decoder; LGPL-2.1-or-later / MIT) are NOT compiled or linked
(upstream option NEMO_SPEECH_WITH_FLASHLIGHT=OFF; the sources were not even present in the build tree).
CUDA / Vulkan runtimes, OpenSSL, cpp-httplib, miniaudio, Open JTalk and the other components named in
NeMo-Speech.cpp-THIRD_PARTY_NOTICES.md are not part of the binaries either. That file is shipped unabridged because
it is the upstream's own statement about its source tree.

Model
-----
The speech model (nemotron-3.5-asr-streaming-0.6b GGUF, NVIDIA, OpenMDW-1.1) is NOT bundled. whisparrot downloads it
from NVIDIA's Hugging Face repository when the user asks for it in Settings. Model card and license:
https://huggingface.co/nvidia/nemotron-3.5-asr-streaming-0.6b

Replacing the worker
--------------------
The DLLs are ordinary files, not merged into whisparrot.exe. For development, the environment variable
WHISPARROT_NEMO_WORKER (absolute path to a nemo-speech-worker.exe) or a nemo-speech-worker\ folder next to
whisparrot.exe takes precedence over the bundled copy.
