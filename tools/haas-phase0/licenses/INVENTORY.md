# ライセンス棚卸し（フェーズ0）

対象: `assemble.py` が RID 別に組み立てるランタイム資産（ARM64 / x64）。ライセンス全文・NOTICE は資産内の
`licenses/<部品>-<版>/` に同梱される（`licenses/THIRD-PARTY-INDEX.md` が部品の出自一覧）。
ここに書く判断は技術的な棚卸しであり、法務確認の代わりではない。「要確認」は未確定項目。

| 部品 | 版 | ライセンス | 再配布条件（要点） | 同梱した文書（資産内パス） | 状態 |
| --- | --- | --- | --- | --- | --- |
| CPython（組み込み版） | 3.13.17 | PSF License 2.0（+ 0BSD） | 著作権表示と PSF ライセンスの保持 | `licenses/cpython-3.13.17/LICENSE.txt` | OK |
| 〃 同梱 libffi・bzip2・mpdecimal・liblzma 等 | 組み込み ZIP 同梱版 | MIT / bzip2 / BSD / PD | 表示の保持 | 上の LICENSE.txt に各部品の条項あり | OK |
| PyTorch（CPU） | 2.15.0+cpu | BSD-3-Clause（第三者部分は Apache-2.0、MIT、BSD、BSL-1.0、ISC、Zlib） | 著作権表示・条件・免責の保持 | `licenses/torch-2.15.0+cpu/licenses/**`（LICENSE と third_party 61 件） | OK |
| libuv（torch/lib/uv.dll） | torch 同梱 | MIT | 表示の保持 | torch の third_party/…/libuv/LICENSE | OK |
| LLVM OpenMP（x64: libiomp5md.dll） | torch 同梱 | Apache-2.0 WITH LLVM-exception | 表示の保持 | torch の third_party/llvm-openmp/LICENSE.txt | OK |
| Arm Performance Libraries（ARM64: torch/lib/armpl_lp64.dll） | torch 同梱（バイナリに "Copyright ARM,NAG 2024"） | Arm 独自 EULA（Arm Performance Libraries EULA v23.10、無償再配布物向け Simplified EULA と同文） | **再配布可（条件付き）**。§1.1(c)(ii): 実質的な追加機能を持つ自ソフトウェアの一部として、オブジェクトコード形式のみ、顧客による再配布を含めて可。§2.1: (a) 流通先が EULA に拘束されるよう確保、(b) Arm の名称・ロゴ・商標を宣伝に使う場合は書面許可、(c) Arm を代表する表明・保証をしない、(d) 著作権表示を保持。§2.3: 著作権表示・EULA の除去禁止。§2.2: リバースエンジニアリング・改変の禁止 | `licenses/armpl-23.10/Arm-Performance-Libraries-EULA-23.10.pdf`（Arm 公式の PDF 全文。ARM64 資産のみ） | **OK（条件付き）** |
| NumPy | 2.5.5 | BSD-3-Clause 他（0BSD、MIT、Zlib、CC0-1.0） | 表示の保持 | `licenses/numpy-2.5.5/**`（17 件） | OK |
| OpenBLAS / LAPACK（numpy.libs の scipy_openblas DLL） | numpy 同梱 | BSD-3-Clause、BSD-3-Clause-Open-MPI | 表示の保持 | numpy の LICENSE.txt 内 | OK |
| GCC ランタイム（同 DLL に静的リンク） | numpy 同梱 | GPL-3.0-or-later WITH GCC-exception-3.1 | ランタイム例外により非 GPL 部分に影響せず。表示の保持 | numpy の LICENSE.txt 内 | OK（例外の適用を前提） |
| safetensors | 0.8.0 | Apache-2.0 | ライセンス全文の保持 | `licenses/safetensors-0.8.0/LICENSE` | OK |
| SentencePiece | 0.2.3 | Apache-2.0 | 全文の保持 | wheel は LICENSE を含まないため上流（タグ v0.2.3）から取得して同梱（ロックで固定） | OK |
| SoundFile / libsndfile（LGPL-2.1。libFLAC・libogg・libopus・libvorbis・libmp3lame・libmpg123 を内包） | （0.14.0 を従前の構成で使用） | — | **置換により排除済み**。資産に SoundFile ホイールも libsndfile 系 DLL も含めない。代わりに自作の最小互換モジュール `app/soundfile.py`（純 Python + NumPy、LGPL コードなし、`worker/soundfile.py`）を置く | なし（互換モジュール冒頭に LGPL ライブラリではない旨と対応範囲を記載） | **OK（排除済み）** |
| cffi（+ libffi） | 2.1.1 | MIT-0（libffi は MIT） | 条件なし／表示 | `licenses/cffi-2.1.1/LICENSE` | OK |
| typing_extensions | 4.16.0 | PSF-2.0 | 表示の保持 | `licenses/typing_extensions-4.16.0/` | OK |
| VC++ ランタイム（msvcp140、vcomp140、vcruntime140_threads、vcruntime140、vcruntime140_1 ほか。資産直下の DLL） | VC_redist 14.x（取得日の最新） | Microsoft ソフトウェア ライセンス条項（Visual Studio の Distributable Code 条項） | 公開の Distributable List（`VC\Redist\MSVC\<版>\` 配下を無改変で同梱可）の範囲。条件は下の「確認済みの根拠」 | `licenses/vc-redist-14/EULA-en.rtf`（インストーラー同梱の条項） | **確認済み（根拠明記）**。公開条項との照合であり法務判断ではない |
| numpy / sentencepiece の `*.libs/msvcp140-<hash>.dll`・`vcomp140-<hash>.dll` | wheel 同梱（delvewheel） | 同上 | 同上 | wheel 経由 | 要確認（ファイル名がハッシュ付きに変更されたコピー。「無改変」の適用は公開条項だけでは判断できない。下の 4 を参照） |
| Haas 上流コード（haas.py、packing.py） | リビジョン ca524571… | Apache-2.0 | 全文の保持、改変時は明記（初版は無改変） | `licenses/haas-upstream-ca524571ffb8/LICENSE`（NOTICE は上流リポジトリに存在しない） | OK |
| Haas-ja-v1.0-Ternary 重み（資産外・別取得） | ca524571… | Apache-2.0（派生モデルカードの表記） | 設定画面にモデルカードと Apache-2.0 へのリンク | 資産外 | 対象外 |

## 要確認事項の詳細

1. **Arm Performance Libraries（ARM64 のみ）— 確定（条件付きで再配布可）**: PyTorch 公式 wheel が同梱する `armpl_lp64.dll` は Arm の EULA の対象。
   原典（Arm 公式、第三者ミラーは不使用）:
   - Arm Performance Libraries EULA v23.10（Document ID 109686_23.10_en、28 ページ）: https://documentation-service.arm.com/static/665ef1a9b726882bc0c930b0
     取得物 209,475 バイト、SHA-256 `9876ee4e9c987163069e388ccda9735bdf41294a96a8f4138eff091848338178`（`lock/arm64.lock.json` の `armpl-eula`、資産に同梱）
   - 無償再配布物向け Simplified EULA（本文を確認し §1.1(c)(ii)・§2.1・§2.3 が上記 PDF と同文）: https://developer.arm.com/GetEula?Id=7af4b10f-2d30-45c6-a97b-048c222ec0ef
   遵守事項:
   - EULA 全文を ARM64 資産の `licenses/armpl-23.10/` に同梱する（実装済み。`assemble.py` が取得物をロックのバイト数・SHA-256 と照合して格納）
   - 著作権表示を保持する（DLL は無改変で同梱。§2.1(d)・§2.3）
   - Arm の名称・ロゴ・商標を宣伝・マーケティングに使わない（使う場合は Arm の書面許可）。Arm を代表する表明・保証をしない
   - **利用者が同梱 EULA の条件に拘束されること（§2.1(a)）を、アプリ側の第三者通知に載せる**（フェーズ3で実施。フェーズ0では未実装）
   - 自ソフトウェアが「実質的な追加機能」を持つこと（Whisparrot は文字起こしアプリで満たす）、オブジェクトコードのみの再配布であること、DLL の改変・リバースエンジニアリングをしないこと（§2.2）
   なお、この EULA の対象に torch 同梱の `armpl_lp64.dll` が含まれるかは、DLL 内の著作権表示（"Copyright ARM,NAG 2024"）と配布形態からの判断で、PyTorch 側の文書による明示は無い。
2. **libsndfile（LGPL-2.1）— 排除済み**: 上流 `haas.py` の soundfile 利用は `load_audio()` 内の `sf.read(src, dtype="float32", always_2d=True)` の 1 か所のみで、
   製品のワーカー経路では PCM を IPC で受け `transcribe()` を直接呼ぶため `load_audio()` は通らない。SoundFile ホイールと libsndfile 一式
   （libmp3lame・libmpg123・FLAC 等を含む）を資産から除き、`import soundfile` が成立し WAV を読める最小の互換モジュールに置換した（`worker/soundfile.py`。
   WAV の PCM 16/24/32bit と float32/64、`read` の dtype・always_2d・frames/start/stop のみ。非対応形式は例外）。LGPL の再配布条件（ソース提示・差し替え可能性）は発生しない。
   `cffi`（SoundFile の依存として入っていた）は資産に残っている。soundfile 以外の用途が無いため除去は可能だが、今回の確定範囲外として据え置いた。
3. **SentencePiece の LICENSE 全文**: wheel に含まれないため、上流（Apache-2.0、タグ v0.2.3）から取得してロックに加え、資産に同梱済み（解決済み）。
4. **VC++ ランタイム — 確認済み（根拠明記。フェーズ3、確認日 2026-12-18）**。**これは公開されている Microsoft の条項と、同梱している DLL の照合であり、法務判断ではない。**
   確認した公開文書:
   - Distributable List: Visual Studio 2022 Redistribution（https://learn.microsoft.com/en-us/visualstudio/releases/2022/redistribution 、ページ更新日 2025-09-11）。
     「Visual C++ Runtime Files」節の文言: 「Subject to the License Terms for the software, you may copy and distribute with your program any of the files within the following folder and its subfolders except as noted below. You may not modify these files.」
     対象フォルダは `[VisualStudioFolder]\VC\redist`（実体は `VC\Redist\MSVC\<版>\`）。例外は `debug_nonredist` と `onecore\debug_nonredist` の中身のみ。
     この一覧は DLL 名を個別には列挙せず、**フォルダ配下を一括で許可**する形である。msvcp140.dll・vcruntime140.dll・vcruntime140_1.dll・vcruntime140_threads.dll・vcomp140.dll は、いずれも
     そのフォルダの `<arch>\Microsoft.VC14x.CRT\` と `Microsoft.VC14x.OpenMP\` に含まれる再頒布用のランタイム DLL であり（本リポジトリの `build/publish.ps1` と `Whisparrot.App.csproj` が Whisper 側で同じフォルダから取る DLL と同じ名前。ただし vcruntime140_threads.dll は、この確認では Visual Studio の実フォルダで所在を見ていない）、`debug_nonredist` の対象ではない。
     つまり「一覧に含まれる」根拠は、個別列挙ではなくフォルダ単位の許可である。
   - ライセンス条項側（Microsoft Software License Terms for Microsoft Visual Studio Community 2022 の「DISTRIBUTABLE CODE」節。条項の文書は https://visualstudio.microsoft.com/vs2022-ga-community/ からの .docx）:
     「Distributable List. You may copy and distribute the object code form of code listed on the Distributable List located at https://aka.ms/vs/17/redistribution.」
     配布要件: 「add significant primary functionality to it in your applications」「require distributors and external end users to agree to terms that protect the Distributable Code at least as much as this agreement」。
     制限: Preview・Pre-release・Beta の部品を配らない、Microsoft の商標をアプリ名等に使わない、Excluded License の対象にしない。
   - 再頒布の方式: Determine which DLLs to redistribute（https://learn.microsoft.com/en-us/cpp/windows/determining-which-dlls-to-redistribute 、更新日 2023-10-26）は
     「You may use these libraries for local deployment, by installing them in the same directory as your application.」としてアプリローカル配置を認める（中央配置を推奨）。Redist.txt／REDIST リストにあるファイルのみ再頒布できる、とも述べる。
   本件との照合（資産の DLL の出所は 2 つ）:
   - `msvcp140.dll`・`vcomp140.dll`（ARM64）、`msvcp140.dll`・`vcruntime140_threads.dll`（x64）: Microsoft の VC_redist インストーラー（`vc_redist.<arch>.exe`、ロックでサイズ・SHA-256 固定）から取り出した無改変の DLL。
   - `vcruntime140.dll`（両 RID）・`vcruntime140_1.dll`（x64）: python.org の組み込み版 CPython 配布物に含まれる DLL（無改変で採用。名前は上記フォルダの DLL と同じで、同一ファイルかどうかは、この確認では Visual Studio の実フォルダと突き合わせていない）。
   - 本アプリの配布形態の確認: 無改変のオブジェクトコード、アプリの一部（文字起こしアプリ）として同梱、Preview 版ではない、Microsoft の名称は使っていない。条項上の運用条件（**Visual Studio の有効なライセンスの保有**、配布先が条項と同等以上の保護に同意すること）は配布者側の事項で、このリポジトリからは確認できない。
     Visual C++ Runtime の再頒布パッケージについて、同ページは「Distribution of the Visual C++ Runtime Redistributable package, merge modules, and individual binaries obtained from those pages is limited to licensed Visual Studio users and is subject to its license terms.」とも述べる。
   **未解消（要確認のまま残す）**: numpy / sentencepiece の wheel 内 `*.libs/msvcp140-<hash>.dll`・`vcomp140-<hash>.dll` は、delvewheel がファイル名をハッシュ付きに変えたコピーである。
   条項の要件は「無改変（unmodified）」で、ファイル名の変更がこれに当たるかは公開条項だけでは判断できない。実害の少ない回避策（資産直下の無改変 DLL に統一し、wheel 側のコピーを外す）は、依存解決の変更を伴うため今回は行っていない。
   なお、本確認は 2022 版の公開ページに基づく。VC_redist 14.x は VS 2022 と 2026 で共通の系列で、Distributable List の後継ページ（2026 版）の文言との差は未確認。
