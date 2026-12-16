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
| **Arm Performance Libraries（ARM64: torch/lib/armpl_lp64.dll）** | torch 同梱（バイナリに "Copyright ARM,NAG 2024"） | Arm 独自 EULA（標準版は無償） | **未確認**。torch の wheel に Arm のライセンス文書が含まれない。再配布条項は EULA 次第 | なし（wheel に無い） | **要確認（ARM64 のブロッカー候補）** |
| NumPy | 2.5.5 | BSD-3-Clause 他（0BSD、MIT、Zlib、CC0-1.0） | 表示の保持 | `licenses/numpy-2.5.5/**`（17 件） | OK |
| OpenBLAS / LAPACK（numpy.libs の scipy_openblas DLL） | numpy 同梱 | BSD-3-Clause、BSD-3-Clause-Open-MPI | 表示の保持 | numpy の LICENSE.txt 内 | OK |
| GCC ランタイム（同 DLL に静的リンク） | numpy 同梱 | GPL-3.0-or-later WITH GCC-exception-3.1 | ランタイム例外により非 GPL 部分に影響せず。表示の保持 | numpy の LICENSE.txt 内 | OK（例外の適用を前提） |
| safetensors | 0.8.0 | Apache-2.0 | ライセンス全文の保持 | `licenses/safetensors-0.8.0/LICENSE` | OK |
| SentencePiece | 0.2.3 | Apache-2.0 | 全文の保持 | wheel の METADATA は License-Expression のみで LICENSE ファイルを含まない。**全文を上流から追加取得して同梱する必要あり** | **要対応（文書の追加）** |
| SoundFile | 0.14.0 | BSD-3-Clause | 表示の保持 | `licenses/soundfile-0.14.0/` | OK |
| libsndfile（_soundfile_data/libsndfile_*.dll） | SoundFile 同梱 | **LGPL-2.1** | 下記参照 | `licenses/soundfile-libsndfile-0.14.0/COPYING`・`license_notes.md` | **要確認（LGPL 条件）** |
| 〃 内包: libFLAC / libogg / libopus / libvorbis | | BSD-3-Clause | 表示の保持 | license_notes.md | OK |
| 〃 内包: libmp3lame / libmpg123 | | **LGPL-2+ / LGPL-2.1** | 同上 | license_notes.md | **要確認** |
| cffi（+ libffi） | 2.1.1 | MIT-0（libffi は MIT） | 条件なし／表示 | `licenses/cffi-2.1.1/LICENSE` | OK |
| typing_extensions | 4.16.0 | PSF-2.0 | 表示の保持 | `licenses/typing_extensions-4.16.0/` | OK |
| VC++ ランタイム（msvcp140、vcomp140、vcruntime140_threads、vcruntime140、vcruntime140_1 ほか） | VC_redist 14.x（取得日の最新） | Microsoft ソフトウェア ライセンス条項（再頒布可能パッケージ） | Visual Studio の再頒布可能コード条項の範囲（アプリ同梱で可、単独再配布や改変は不可） | `licenses/vc-redist-14/EULA-en.rtf`（インストーラー同梱の条項） | 要確認（条項の適用範囲を法務で確認） |
| numpy / sentencepiece の `*.libs/msvcp140-<hash>.dll`・`vcomp140-<hash>.dll` | wheel 同梱（delvewheel） | 同上 | 同上 | wheel 経由 | 要確認（同上） |
| Haas 上流コード（haas.py、packing.py） | リビジョン ca524571… | Apache-2.0 | 全文の保持、改変時は明記（初版は無改変） | `licenses/haas-upstream-ca524571ffb8/LICENSE`（NOTICE は上流リポジトリに存在しない） | OK |
| Haas-ja-v1.0-Ternary 重み（資産外・別取得） | ca524571… | Apache-2.0（派生モデルカードの表記） | 設定画面にモデルカードと Apache-2.0 へのリンク | 資産外 | 対象外 |

## 要確認事項の詳細

1. **Arm Performance Libraries（ARM64 のみ）**: PyTorch 公式 wheel が同梱しているが、wheel にライセンス文書が無く、Arm の
   EULA の再配布条項を取得できなかった（無償で入手できることは確認、再配布権は未確認）。PyTorch 公式配布の構成部品であることは
   根拠にならないため、ARM64 の出荷前に EULA 全文の取得と再配布可否の確認が必要。**再配布できないと確定した場合の代替**
   （ARM64 の torch を ArmPL 非依存のビルドに替える、または (d) 方式で利用者が公式 wheel を取得）は未検証。この判断は黙って置換せず報告に残す。
2. **libsndfile（LGPL-2.1、libmp3lame・libmpg123 を内包）**: 動的リンク（別 DLL）なのでアプリ本体への波及は避けられるが、
   (a) LGPL 全文・著作権表示・ソース入手先の提示（COPYING・license_notes.md は同梱済み、設定画面から参照できる通知への組み込みは未実装）、
   (b) 利用者がライブラリを差し替えられること（起動前の全ファイル照合はこの差し替えを拒否するため、LGPL §6 の趣旨と衝突し得る）。
   Haas の製品経路は音声ファイルを読まないが、上流 `haas.py` が起動時に `import soundfile` する（ライブラリは dlopen される）。
   選択肢: 条件を満たして同梱を続ける／`soundfile` を最小の互換モジュールに置き換える（先行スパイクで実績あり。設計の「SoundFile を初期構成に含める」を変更する判断）。
   フェーズ0では前者の構成で成立を確認し、置き換えは行っていない。
3. **SentencePiece の LICENSE 全文**: wheel に含まれない。組み立て時に上流（Apache-2.0）から取得してロックに加える作業が残っている。
4. **VC++ ランタイム**: 再頒布の根拠は Microsoft の再頒布可能パッケージの条項。同梱するのは REDIST で再頒布可とされる DLL（msvcp140、vcomp140、vcruntime140*）のみ。
   CPython 公式の組み込み版も vcruntime140 を同梱しているが、条項の適用は法務確認を要する。
