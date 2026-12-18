# Haas-ja-v1.0-Ternary のローカル認識エンジン設計

2026-12-17。設計の起点は whisparrot の `5b2e024`。C#／.NET 10・WPF の Windows 11 版（x64／ARM64）に、日本語専用の Haas をローカル認識の選択肢として追加する。既定は Whisper。Haas は第三者が Third Intelligence の Haas-ja-v1.0 を独自に三値化した非公式派生で、配布元は StudioYebisu-ship-it、ライセンスは Apache-2.0。初版は CPU で動かす。[仕様 v1.0](spec-v1.0.md)・[設計 v1.0](design-v1.0.md)・[派生モデルカード](https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/tree/ca524571ffb88d048abf3fba3211e2e2d1fad9e4)

## 1. 実測と採用方針

| 2026-12-16 の測定 | 生 CER part1／part2 | 速度 |
| --- | --- | --- |
| Haas、macOS、CPU FP32、8 スレッド | 27.5%／22.0% | モデル読み込み込み約 4.2 秒、RTF 約 0.065 |
| Haas、Windows ARM64 検証機（VM、2 vCPU）、CPU FP32、2 スレッド | macOS と完全一致 | デコード RTF 約 0.23（65 秒→約 15 秒）、モデル読み込み 6.52 秒 |
| Nemotron | 36.8%／24.1% | 同検証機 RTF 0.32 |
| Whisper small | 34.7%／23.6% | 同検証機 RTF 約 0.83 |
| Whisper medium | 28.5%／19.3% | — |

part1 は約 65 秒の専門用語の説明文、part2 は約 66 秒の口語の会議文。Haas は数値・版番号を「3559件」「0.52.0」のように表記でき、固有名詞と同音異義語の誤り傾向は Nemotron と同程度だった。許可済み文脈を使う既存の整文を引き続き利用する。x64 の実行性能は未測定。

Haas は Conformer 系 24 層エンコーダと RNNT 系デコーダを PyTorch 演算で実行する一括認識器。独自形式の safetensors を `packing.py` で展開し、`haas.py` が推論する。Nemotron のように音響状態を持ったまま 320 ms ごとに進めることはできない。whisparrot が音声を区切り、区間が閉じるたびに区間全体を一度だけ推論する。録音中にも確定原文を出せるが、発話内の暫定文は表示しない。

## 2. 実行形態と配布

**主方式は (a)。代替は (d)。** Nemotron フェーズ4と同じく RID ごとのアプリ exe にランタイムを同梱し、選択時に検証付きで展開する。(a) がサイズまたは更新・展開の予算を超える場合は、同じランタイムを (d) に切り替える。両 RID のネイティブ実行、精度、メモリの条件は両方式に共通する。

| 候補 | サイズ | ビルド・両 RID | 自動更新と診断 |
| --- | --- | --- | --- |
| **(a) 組み込み CPython とホイールの内容を同梱** | 圧縮資産で exe 増分は ARM64 約 100〜125 MB、x64 約 150〜185 MB を暫定見積もり | 組み込み版 CPython 3.13 系と torch 2.15.0+cpu の通常の cp313 ABI を起点に、同一 ABI のホイールを RID 別に固定。RID 別の資産組み立てを自動化し、ネイティブ Windows の x64／ARM64 実行試験をリリースの必須ジョブにする | 現行の exe 差し替えで更新。展開・Python 起動・import/DLL 解決・モデルロード・デコードを別々に診断できる |
| **(b) PyInstaller などの onefile ワーカー** | 同じ Python とネイティブ DLL が必要。不要ファイル除外で変動し、(a) より小さい保証はない | Windows 各 RID で bootloader、torch のフック、DLL 自動収集を検証。ARM64 の採用版と完全な依存解決を追加検証する | アプリからワーカー exe を展開し、さらに起動時に一時展開。強制終了時に一時ファイルが残り得る。起動失敗時の import・欠けた DLL の切り分けも増える |
| **(c) ONNX Runtime（.NET）** | ORT 本体は Python 一式より軽量化の余地がある一方、FP32 の展開重みを外部データに出すだけなら約 2.3 GB 規模。174.6 MB の配布重みを維持できる変換方式は未検証 | ORT CPU の Windows x64／ARM64 資産を使える。前処理、可変長エンコーダ、予測器・結合器の分割 export と、動的なデコードループ・状態更新・SentencePiece の C# 移植が必要 | 本体差し替えと変換済みモデルの互換管理が要る。採る場合も .NET の子で隔離し、テンソル・トークン・CER の順に同等性を検証する。初版は PyTorch 版で基準を作り、軽量化が必要なときに再評価 |
| **(d) 利用者操作によるランタイム取得** | exe はワーカー制御・カタログ分のみ。初回に (a) と同じ圧縮資産を別途取得 | (a) と同じ RID 別資産・テストを再利用し、Releases に資産を追加する | exe 更新は現行どおり。同一 digest は再利用し、変更分は設定から明示取得。取得・検証・展開・実行を別々に診断できる。対応ランタイム未取得の回には既存のローカルフォールバックが効く |

見積もりは十進 MB。torch の公式 CPU インデックスの cp313 ホイールは ARM64 77,769,817 bytes、x64 126,626,022 bytes（配布応答の Content-Length）。ARM64 の torch は PyPI に無いため公式 CPU インデックスを使う。x64 のホイールも存在し、クリーン環境での推論はフェーズ0で確認する。CPython は約 10〜11 MB、NumPy・SentencePiece などの依存、VC++ ランタイム、通知文書に ARM64 約 12〜35 MB、x64 約 13〜47 MB を仮置きした。圧縮済みホイールの実体と再圧縮率で変動するため、比較対象は同じ版・RID・設定の Haas 同梱あり／なし exe の実バイト差分とする。重みの 174.6 MB は別取得。更新は差分配信を前提にせず、各更新で同梱分も転送する。初期採用枠は **ARM64 +150 MB、x64 +200 MB**。展開後の資産サイズは RID ごとに 750 MB 以下を目安にし、新旧キャッシュと更新時の exe 複製も含めて両ボリュームのピーク空き容量を見積もる。[CPython Windows 配布](https://www.python.org/downloads/release/python-31317/)・[組み込み版の仕様](https://docs.python.org/3.13/using/windows.html#the-embeddable-package)・[PyTorch CPU ホイール](https://download.pytorch.org/whl/cpu/torch/)・[PyInstaller の onefile](https://pyinstaller.org/en/stable/operating-mode.html#how-the-one-file-program-works)・[ONNX Runtime の C# 配布](https://onnxruntime.ai/docs/get-started/with-csharp.html#builds)

**実装値（フェーズ3）**: 資産は exe のリソース `haas/haas-runtime-<rid>.zip` と `haas/haas-runtime-<rid>.manifest.json` として同梱し、`HaasRuntime` が版・RID 別のキャッシュ（`%LOCALAPPDATA%\whisparrot\runtime\<版>\<rid>\haas-<digest>`）へ、マニフェストと照合しながら検証付きで展開する。供給元の優先順は 環境変数 `WHISPARROT_HAAS_ASSETS`（フォルダ）→ exe の隣の zip → 同梱リソースで、前二者は開発用オーバーライド（製品の主経路は末尾）。`build\publish.ps1` は `-HaasAssetRoot`（組み立て済みの資産。マニフェストの RID・サイズ・SHA-256 を発行前に照合）または `-AssembleHaas`（`tools/haas-phase0/assemble.py` を呼ぶ）で同梱し、どちらも無ければ警告して同梱なしで発行する。第三者通知は、資産の `licenses/` 一式を展開の有無によらず zip から読み、マニフェストと照合して設定画面から開ける（PDF・RTF は検証済みの内容を書き出して既定のビューアで開く）。ARM64 では ArmPL EULA §2.1(a) のため、利用は同梱の Arm EULA に従う旨を設定画面と通知画面に常に示す。実測の exe サイズは報告書に記録する。

### 資産の固定、展開、更新

- リリース入力を RID 別のロック一覧にする。CPython のパッチ版と配布 ZIP、torch の CPU ホイール、NumPy、safetensors、SentencePiece、SoundFile と実際に解決した推移依存、必要な DLL の取得 URL・正確な版・バイト数・SHA-256 を記録する。各 RID の ABI・PE アーキテクチャ・依存閉包を検証し、Windows のビルド工程で固定ホイールからアプリ専用の配置を組み立てる。配布先では pip、システムの Python、管理者権限を要求しない。録音側が 16 kHz に変換済みなので SciPy は不要。上流コードは SoundFile をモジュール先頭で import するため初期構成には含める。`sounddevice` と `live.py` は製品経路に含めない。
- 上流コードと重みは Hugging Face のリビジョン `ca524571ffb88d048abf3fba3211e2e2d1fad9e4` を組として固定する。`haas.py` の SHA-256 は `5733df2da5ab9d17ba96c24b6e0ab60792af1ff45ae40d6231712cbc4d01b4ef`、`packing.py` は `df43988f09d8e2f092c3a9b2cce4a05914744e0753bc2861e7ec15ca56b77b63`。初版は両ファイルをそのまま使い、IPC アダプターを別ファイルにする。上流更新はアプリのリリースで取り込み、重みとの互換性とベンチを再確認する。[haas.py](https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/blob/ca524571ffb88d048abf3fba3211e2e2d1fad9e4/haas.py)・[packing.py](https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/blob/ca524571ffb88d048abf3fba3211e2e2d1fad9e4/packing.py)
- [publish.ps1](../build/publish.ps1) に Haas の RID 別ステージを接続し、圧縮資産と信頼元となるマニフェストを同じ RID の exe リソースに収める。マニフェストにはランタイム形式版・RID・アーカイブサイズと SHA-256・全ファイルの相対パス／サイズ／SHA-256 を持つ。圧縮資産のハッシュを照合し、ユーザー専用の `%LOCALAPPDATA%\whisparrot\runtime\<app-version>\<rid>\haas-<manifest-digest>\` の兄弟一時ディレクトリへストリーム展開する。絶対パス・親参照・重複名・reparse point・一覧外のファイルを拒否し、展開量をマニフェストで制限する。全ファイルを読んで照合し、完了マーカーを付けてディレクトリを原子的に公開する。先着の展開に合流する場合も内容を検証する。破損キャッシュは検証済み資産から再生成し、起動前には新しい子の世代ごとに全ファイルを照合する。キャッシュは使用中の子を参照から外してから掃除する。[NativeRuntime](../src/Whisparrot.Infrastructure/Recognition/NativeRuntime.cs)・[NemotronWorkerRuntime](../src/Whisparrot.Infrastructure/Nemotron/NemotronWorkerRuntime.cs)
- (d) では資産の URL・サイズ・ハッシュを exe のカタログに固定し、アプリが設定画面の操作で取得する。モデル取得と同じプロキシ、進捗、取消、`.part`、原子的公開を使い、資産 digest 単位で検証済みダウンロードを保持する。アプリ版が変わっても同じ digest のダウンロードを使える。新 digest が必要なら「ランタイム更新が必要」と表示し、利用者が取得するまでその回の既存フォールバックを適用する。
- 自動更新の RID、exe のハッシュ検証、差し替えとロールバックは既存契約を使う。Haas の検証・展開とモデル準備は背景で実行する。Haas 固有の準備失敗は認識器の利用不能として扱い、アプリの起動・更新の正常判定をブロックしない。旧版が認識できる設定とキャッシュでのロールバックを検証し、Haas 追加前の版へ手動で戻す場合は、利用者が先に Whisper または Nemotron を選択して保存するか、旧設定のバックアップを復元する手順を明示する。
- 設定画面にモデルカードと Apache-2.0 へのリンクを置く。上流コードの著作権、Apache-2.0 本文、付属 NOTICE があればその全文を保持し、将来の改変はファイルに明記する。実際に配る RID 別ファイル一覧から CPython、PyTorch と同梱するサードパーティライブラリ、各 wheel と DLL（SoundFile の libsndfile、VC++ ランタイム等）のライセンス・帰属・再配布条件を棚卸しする。該当する NOTICE や再リンク・ソース提供条件を満たせることをフェーズ0で確認し、通知一式をランタイム資産に含め、取得前にも設定画面から参照できるようにする。[派生版 LICENSE](https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/blob/ca524571ffb88d048abf3fba3211e2e2d1fad9e4/LICENSE)・[PyTorch LICENSE](https://github.com/pytorch/pytorch/blob/v2.15.0/LICENSE)

## 3. ワーカーの境界と寿命

Haas は専用 Python 子プロセスを使う。Nemotron の子プロセス管理、IPC フレームの構造と検証、準備状態、世代管理を踏襲し、ストリーミング用メッセージの意味は共有しない。親側の区間分割とワーカー側の一括推論を分ける。区間ジョブを既存の有界区間台帳に接続し、3 秒の整文期限は認識済み区間の経路と共有する。`IContinuousSession` の音声 ACK や partial を模倣する必要はない。[NemotronEngine](../src/Whisparrot.Infrastructure/Nemotron/NemotronEngine.cs)・[NemotronProtocol](../src/Whisparrot.Infrastructure/Nemotron/NemotronProtocol.cs)・[ネイティブワーカー](../native/nemo-speech-worker/worker.cpp)

- 検証済みの `python.exe` とアダプターを絶対パス・シェルなし・ウィンドウなしで起動する。専用 `._pth` と制限した環境でモジュールと DLL の探索先を固定する。利用者の Python 設定、アプリの認証情報、プロキシ資格情報を子に渡さない。起動後は標準入出力の匿名パイプだけで通信し、子はマイク、ネットワーク、音声ファイルを開かない。初期化前に親の Job Object に所属させ、親消失時も子孫を回収する。
- `hello` で内部 IPC 版とワーカー版を照合し、`init` で検証済みのモデル絶対パス、CPU 精度、スレッド数を固定する。import、モデルロード、テスト用合成 PCM のウォームアップを完了して `ready` を返す。ロードと初回推論を別計測する。準備はトレイ起動、Haas への変更、取得完了、エンジン接続の `hello.ok` 後に背景で開始し、先行準備と録音からの要求は一つに合流する。
- 長さ付きフレームに型、世代、録音 ID、区間番号を持たせる。区間の範囲とサンプル数を宣言し、16 kHz mono float32 LE PCM を 64 KiB 以下のフレームで順に渡し、区間末尾で `decode`、子から `result` または固定コードの `error`。子 1 個でモデル 1 個、推論は直列。区間は最大 480,000 サンプル、原文は UTF-8 32 KiB、全フレームのペイロードは最大 128 KiB。長さ、範囲、ID、フレーム順、有限値、UTF-8 を検査し、取消・旧世代の遅延結果を捨てる。
- 起動から ready まで 30 秒、個別デコードの実行監視は `max(3 秒, 音声秒数 × 0.5 + 2 秒)`、区間の待ち行列から完了までは 24 秒を初期上限とする。停止時は §5 の残予算を優先する。正常停止は末尾まで処理して区間状態を解放しモデルを再利用する。子は stdin の EOF で終了し、通常終了を待っても戻らない場合は Job Object で回収する。取消は先に録音 ID を無効にし、最大 2 秒で中止・回収を確認できなければ子を終了する。EOF・異常終了・不正応答・タイムアウトは世代を無効にして回収し、背景で一度再準備する。連続失敗時は利用不能として設定からの再試行へ誘導する。
- 常駐中または認証済みエンジン接続中は親ごとに Haas を最大 1 個保持する。非選択への変更で録音完了後に解放し、エンジン切断、アプリ終了、更新適用時には即時に回収する。設定の世代が変わった後に完了した準備は採用しない。stdout はフレーム専用とし、stderr は並行して吸い出して破棄する。通常診断は §7 の許可済み項目に限定する。

## 4. 単体モードの音声区間と出力

録音を継続しながら親で PCM を区切り、閉じた区間を録音順に一括デコードする。音声境界の決定と認識原文の確定は別の時刻として扱う。通常のホットキー録音では `streaming.enabled` にかかわらずこの経路を使う。voice/1 と同様、原文確定から 3 秒の整文期限を使う。

- 30 ms フレームの標準偏差 0.012（約 −38 dBFS）を発話判定の初期値とし、音声フレームを累計 120 ms 検出した区間を採用する。開始前に最大 210 ms を付け、発話の後に閾値未満が 600 ms 続けば閉じる。停止時は録音 API の末尾まで排出して有効な残区間を一度だけ閉じる。冒頭・区間間の無音はリングに留め、全体が無音なら区間 0 件。実際にデコードした区間で空の結果は無音扱いとする。小声、雑音、短い相づち、語尾で閾値と開始条件をフェーズ1に検証する。[上流 live.py](https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/blob/ca524571ffb88d048abf3fba3211e2e2d1fad9e4/live.py)
- 連続発話の上限は 30 秒。そこまで無音が来なければ、上流 `segments()` の考え方を使い、親が 22〜29 秒の 40 ms 窓から平均二乗エネルギーが最小の窓を選び、その中心で切る。切断以降の PCM は次区間に繰り越す。分割点で同じサンプルを重複投入しない。各区間は上流 `transcribe()` に直接渡し、ワーカーで再分割しない。上流 CLI の 30 秒超分割と、製品の無音・長さによる分割はベンチで個別に評価する。
- 暫定文は初版では出さない。上流の 480 ms 間隔で蓄積分を再デコードすると、10 秒の連続発話で暫定 20 回の累積入力は 100.8 音声秒、確定込みで 110.8 音声秒。ARM64 の RTF 0.23 を一定と仮定すると約 25.5 秒分の CPU 推論時間に相当し、単発の約 2.3 秒に対して約 11 倍。10 秒付近では 1 回だけでも次の表示間隔を超える。この概算は短区間の固定オーバーヘッドを含まない。ピルは録音・認識の状態を示す。
- PCM は進行中・処理待ち・子への転送中を合わせて親側最大 64 音声秒の原本（4,096,000 bytes）とし、録音リングは既存の約 2 秒、追加の転送コピーは最大 1 区間に制限する。未終端区間は 8、1 録音は既存の 20 分／512 区間を使い、末尾用に 1 枠を確保する。認識遅延で上限に近づいたらまず録音を止めて末尾を回収する。保持しきれない音声、連続性の欠落、期限で切り捨てた音声を失敗として数える。
- `SessionCoordinator` は原文を採用した時点で信頼性フェーズ1の回収台帳へ登録する。同じ確定区間を既存の整文に渡し、直前の確定原文 1 区間（最大 200 字）を文脈に使える。整文 OFF・失敗・期限切れ時は原文を使う。投入先は録音開始時に固定し、`SegmentJoin` を使って区間順に一度ずつ投入する。途中障害でもすでに確定した区間は回収対象に残し、未認識分は件数を表示する。送出効果・コピー・再投入確認・破棄は既存規則に従う。単体 Hane 文書連携とファイル入力は現行の `PrepareBatch` の適用範囲を維持し、この設計で Haas を選択する対象は通常録音と voice/1 の録音とする。[既存区間処理](../src/Whisparrot.Core/SessionCoordinator.Streaming.cs)・[回収台帳](../src/Whisparrot.Core/SessionCoordinator.Recovery.cs)

## 5. エンジンモード（voice/1）

[VoiceEngineCommand](../src/Whisparrot.App/VoiceEngineCommand.cs) は `hello.ok` 後に準備を起動し、`capture.begin` ごとに設定を読み直して固定する。接続・認証、エンジン登録、イベント型・フィールド、Hane 側の置換と取消の契約は継続する。同一接続の次の録音で準備済みモデルを再利用する。録音開始は準備完了を待たずに `session.start` で通知する。原文・整文は既存の `ISegmentSink` に渡す。[SessionCoordinator.Engine](../src/Whisparrot.Core/SessionCoordinator.Engine.cs)・[VoiceEngineHost](../src/Whisparrot.Infrastructure/Voice/VoiceEngineHost.cs)

| 事象 | voice/1 への出力 |
| --- | --- |
| 音声区間を閉じて一括デコードが完了 | 区間単位で `segment.raw` を順に 1 件。非空は `ok` と `polish: pending/off`、空結果は `silent`。Nemotron はストリームの発話確定で原文を出すが、Haas は無音／強制境界／停止で閉じた後に区間全体の推論時間が加わる |
| 整文 ON | 原文を先に送信キューに積み、対応する `segment.polished` を同じ `seq` で 1 回。期限はワーカー応答を検証して原文を区間台帳に確定登録した単調時刻から 3 秒（待ち行列含む）・プロバイダー期限・停止予算の最短。音声を閉じてからのデコード時間はこの 3 秒より前に経過する。期限または失敗は `segment.polished failed` とし、原文を残す |
| 停止・取消 | 通常停止は全確定原文と対応する整文の後に `session.end completed`。全無音の正常停止は `lastSeq=0`。取消は既存の `cancelled` とし遅延結果を破棄する |
| 認識不能・欠落 | 開始前に Haas と Whisper がともに不可なら `session.start` なしで `session.end failed`（`recognition_failed`、`lastSeq=0`）。開始後に準備失敗、子の異常、PCM 欠落、過負荷、停止期限で未認識音声が残れば `session.end failed`。欠落範囲を閉じた区間に特定できるときは、送出可能な順序でその `segment.raw failed` を返す。接続喪失時はローカルで失敗終端し、再送しない |

`seq` は無音・失敗を含め 1 から連続し、`eventNo` はセッション内で連続する。`lastSeq` は送出済み原文の最終連番。終端後はイベントを出さない。停止の時間は既存 Hane の 35 秒を前提に、`capture.stop` 受理から通常 25 秒、コールド・滞留時 30 秒以内にマイク解放・認識・整文を打ち切り、原文と終端フレームの書き込みを 33 秒以内に完了させる。残予算が短ければ整文を原文へ落とし、認識未完は失敗として先に終端処理へ進む。正常経路の整文失敗だけでセッションは失敗にしない。送信が詰まった場合は期限で接続を回収し、確定済み区間を再送しない。Whisper の `streaming.local_interval_seconds` は Haas に適用しない。

## 6. 設定とモデル取得

- `recognition.engine = local` のとき、`recognition.local_engine = whisper | nemotron | haas` を既存 schema 1 の選択値とする。省略は Whisper のまま。設定画面の Nemotron チェックボックスを排他的なローカル認識器の選択に置き換え、Haas に「日本語専用・CPU」と適用する録音経路を表示する。Whisper のモデル・言語設定を保持し、Haas の言語は日本語固定。設定保存は利用者の操作でのみ行い、録音中の選択は固定する。実装時には単体専用と残っている Nemotron の UI 説明を実際の対象経路に合わせる。クラウド選択時は既存のクラウド経路を使う。
- 重みの配置は `<exe のディレクトリ>\models\haas-ja-ternary.safetensors`、**174,627,045 bytes**（約 166.5 MiB）、**SHA-256 `d213d05ce39b86a345ed165eec036d3620b040c0945ca66508297b98d3b5d84f`**。リビジョン入りの Hugging Face 直接 URL をカタログに持つ。アプリ更新時は同じ重みを再利用し、将来非互換の変更をする場合は新しいカタログ ID とファイル名にする。[固定リビジョンの重み](https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/blob/ca524571ffb88d048abf3fba3211e2e2d1fad9e4/haas-ja-ternary.safetensors)・[上流チェックサム](https://huggingface.co/StudioYebisu-ship-it/Haas-ja-v1.0-Ternary/blob/ca524571ffb88d048abf3fba3211e2e2d1fad9e4/SHA256SUMS.txt)
- 別カタログの `ModelManager`、Nemotron の設定 UI の進捗・取消・再取得操作を共用する。利用者の「取得」でのみ通信し、同じディレクトリの `.part` に保存、空き容量・サイズ・SHA-256 を確認して原子的に公開する。手動配置品も同じ検証を通す。使用中の重みはヘッドレス起動分も含めて置換を防止し、取得との競合を制御する。設定には未取得・取得中・破損・確認済みと、別途ランタイムの準備状態を表示する。ヘッドレス側は読み取りと背景検証のみを担当する。[ModelManager](../src/Whisparrot.Infrastructure/Models/ModelManager.cs)・[設定画面](../src/Whisparrot.App/Views/SettingsWindow.cs)

## 7. フォールバックと表示

| 判断時点 | 動作 |
| --- | --- |
| 開始前に既知の利用不能 | モデル未取得・取得中・検証失敗、資産の欠落・展開または検証失敗、起動失敗、メモリ不足で準備できない場合は、設定済み Whisper が既存の準備可否チェックを通るときだけその回を Whisper に固定する。両方不可ならマイクを開かない |
| 開始時に準備中 | 同梱資産が未展開というだけなら背景展開を開始し、準備待ちとして PCM を有界保持する。(d) の資産未取得は利用不能とする。録音開始後に準備が失敗しても、セッション内で音声を別エンジンへ再送しない |
| 録音開始後のデコード異常 | 異常区間と残りの未認識分を失敗扱いにし、確定済み分は既存の出力・回収規則に従う。同一録音で Whisper に切り替えると境界の再解釈や重複が起きるため、ワーカーの再準備は次の録音用とする。次の開始時にも利用不能なら Whisper に切り替える |

単体のピルには「Haas の認識を準備中」「Haas で認識中」または「今回は Whisper で認識」を表示する。利用不能で開始拒否または途中終了したときは、設定での取得・再取得・診断確認につながる短い通知を出す。エンジンモードは既存のイベントだけで結果を伝え、フォールバックの有無と詳細理由は診断で確認できる。

診断には `standalone/engine`、選択した認識器と使用した認識器、セッション ID、世代、区間番号、経過時間、待ち数、サイズ／メモリの集計、終了コード、固定理由コードを記録する。理由の例は `haas_runtime_missing`、`haas_runtime_invalid`、`haas_runtime_extract_failed`、`haas_model_invalid`、`haas_worker_start_failed`、`haas_decode_timeout`、`haas_worker_exit`。音声・原文・整文・ファイルパス・例外文字列・stderr は記録しない。Haas からの自動振替先はローカル Whisper のみ。クラウド整文は既存どおり、利用者が設定した認識済みテキストと許可した文脈の範囲で動く。

## 8. 性能目標と実装フェーズ

Windows ARM64 検証機のモデル読み込み 6.52 秒は先行準備で隠す。アプリの起動、録音開始、Hane の接続ハンドシェイクに同期ロードを置かない。先行準備が間に合わない場合の体感は別に測る。初期は FP32 を両 RID で使い、intra-op は `min(8, max(1, 利用可能な論理 CPU 数 − 1))`、inter-op は 1。2 vCPU 検証機は再現用の 2 スレッドと既定候補の 1 スレッドを測り、x64 基準実機では 1／2／4／8 の使用可能な候補を比べる。UI 応答と同時動作を含めて RTF を満たす最小の設定に決める。BF16 は AVX-512 BF16／AMX 対応機で速度・原文精度を別に検証し、初版の成立条件は FP32 とする。

展開後の重みは FP32 約 2.3 GB、対応 CPU の BF16 約 1.16 GB。ロード中の一時テンソルと推論の作業領域を含むピークを測る。初期予算は片方のモードの親子合算で private commit・peak working set とも **6 GiB 以下**、常駐＋エンジンの同時運用合算で **10 GiB 以下**。16 GB の基準機でロード前の利用可能物理メモリとコミット余裕をチェックし、ワーカー 1 個の実測ピークと OS 用の余裕を確保できない場合は準備を保留する。子にはフェーズ0で測ったピークを基に Job Object のコミット上限を設定し、到達や OOM はワーカー障害として処理する。二重ロードで基準を超える場合はアイドル中の子の解放と再準備を試し、それでも超える場合は出荷を止める。

実装値（フェーズ2）: 子のコミット上限は 1 プロセス 6 GiB（専用 Job Object のプロセスメモリ上限。診断用に環境変数 `WHISPARROT_HAAS_COMMIT_MB` で下げられる）。起動前の確認は利用可能な物理メモリ 2 GiB 以上かつコミット残り 5 GiB 以上（実測ピークはワーキングセット約 2.7 GiB・コミット約 4.4 GiB）。足りないときは `haas_memory_insufficient` で使用不能とし、失敗には数えず、次の録音で空きを見直す。エンジンモードの停止予算は、準備中・滞留時に 30 秒（`EngineColdDrain`）、通常 25 秒。

同じ part1／part2 の WAV と人手原稿を SHA-256 で固定する。正規化は両テキストに NFKC、小文字化、空白・記号除去（比較用に Unicode の文字・数字のみ保持）の順で適用し、Unicode コードポイントの編集距離を正規化後の原稿長で割る。既存の [CER 実装](../src/Whisparrot.Infrastructure/Nemotron/Cer.cs) と基準試行で照合し、丸め前の値と正規化手順を保存する。上流 CLI 相当と製品の区間分割後の原文を同じ物差しで評価し、整文後 CER は別に取る。数字・版番号・固有名詞・語尾と分割境界は別途確認する。

各 RID のネイティブ Windows で、コールドと準備済みを分けて各条件 5 回以上、受け入れ指標の p95 を取る条件は各 20 回以上測る。準備を展開・検証・import・ロード・ウォームアップに分解し、デコード RTF、区間閉鎖から原文、発話終了から原文と投入、停止から終端、送信キュー深さ、メモリ、CPU、失敗数を記録する。音声長は短い相づち、10 秒、30 秒、part1／part2 を含め、小声と静音・雑音、無音なしの 30 秒超、短い発話の連続も試す。以下は設計上の合否基準で、実測値とは区別する。

| フェーズ | 完了条件 | 止める判断 |
| --- | --- | --- |
| **0 配布・ワーカースパイク** | RID 別ロック資産を作り、Python 未導入の x64 実機／ARM64 検証機でオフライン import・ロード・デコードを実行する。FP32 の CLI 相当 CER は各 part が Haas 基準から +1 ポイント以内、暖機後デコード RTF p50 は両 RID で 0.30 以下。パッケージ差分、展開サイズ、キャッシュ検証時間、cold ready、ピークメモリ、ライセンス閉包を記録する | サイズ・更新負担で (a) が枠外なら (d) を同じ条件で評価。x64 RTF 未達がスレッド・依存調整後も残る、いずれかの RID の ABI・再配布・メモリ基準を満たせない場合は統合を止める |
| **1 単体** | 取得・先行準備・無音分割・投入・回収を実際のマイクと入力先で通す。製品分割の生 CER は各 part が Haas 基準から +2 ポイント以内。ウォーム、整文 OFF で 10 秒発話の終端から初回原文／投入は p95 4 秒以内、連続 30 秒の停止から末尾原文／投入は p95 11 秒以内。無音で誤投入 0、二重投入 0 | 小声・語尾の欠落や CER 悪化が閾値と分割の調整後も残る、終了・取消・回収で本文が誤って混ざる、始動や投入の期限を安定して満たせない場合は止める |
| **2 エンジンモード** | 実際の Hane でコールド開始・同じ接続での 2 回目・録音中の原文・整文逆順・停止末尾・取消・切断を検証する。整文キュー滞留、子の強制終了、PCM 欠落、上限、送信詰まりも注入し、3 秒期限、33 秒終端目標、`lastSeq`、二重送出 0、契約違反 0 を確認する | 35 秒の Hane 監視内で失敗を含む終端を安定して返せない、確定済み原文が再送される、同時ロードの予算を超える場合は止める |
| **3 配布統合** | 実配布 exe の両 RID で、クリーン環境、空き不足、破損・中断・同時展開、利用者操作での取得、旧版からの更新とロールバック、通知一式、子の回収を検証する。現行 Whisper／Nemotron／明示選択クラウドの回帰を確認する | 実 exe のサイズや更新・展開が (a) の枠外なら (d) を配布試験し直す。更新またはロールバック失敗、検証前の起動、暗黙の通信、音声や本文の診断出力が一つでもあれば出荷を止める |
