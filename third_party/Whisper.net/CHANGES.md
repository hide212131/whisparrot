# 上流 Whisper.net からの変更

固定コミット `98278acc` を基準とする。アプリ（whisparrot）のエンジンモードのローカル認識のためだけの、既定動作を変えない opt-in 変更。

## 1. 推論状態を Processor が所有する（opt-in）

- `WhisperProcessorBuilder.WithReusableState()` を指定した Processor だけが、ネイティブ推論状態（`whisper_state`）を 1 つ所有する。
- `WhisperProcessor.InitializeState()` が状態を作る（失敗は例外）。`ProcessAsync` は要求ごとの `whisper_init_state` / `whisper_free_state` をせず、所有する状態を使う。`Dispose` で解放する。
- `WhisperProcessor.ResetState()` が状態を解放して作り直す（初回相当。decoder 0 の乱数 seed も初期化される）。
- `WithReusableState()` を使わない限り、従来と同じ（要求ごとに状態を作り、終了時に解放する）。

要求境界で whisper.cpp が自ら初期化するもの（`whisper_full_with_state` 冒頭・各窓の開始）: 結果（`result_all`）、デコーダー 1 以降の乱数 seed、デコーダーの系列・フラグ、KV キャッシュ、`no_context=true` のときのプロンプト履歴、言語指定時の言語 ID。
初期化されないもの: decoder 0 の乱数（`whisper_init_state` でだけ seed される）。アプリ側が、温度フォールバックの発生した要求の後に `ResetState()` を呼んで扱う。

## 2. 計測と観測

- `WhisperProcessor.LastTimings`（`WhisperProcessingTimings`）: 直近の `ProcessAsync` の状態初期化・開始から最初の encoder-begin まで・`whisper_full_with_state` 全体の所要時間。音声・本文・トークンは含まない。
- 同じ構造体の `DecodeSteps` / `RandomSamplingPossible`（`WithReusableState()` の Processor だけ）: `logits_filter_callback`（デコード 1 ステップ・生きているデコーダーごとに 1 回）を数え、
  encoder-begin（窓の開始）を挟まずにデコードの先頭（トークン列が空の呼び出し）が 2 回以上現れたとき（＝温度フォールバック）を「乱数を使った可能性あり」として返す。
  whisper.cpp の debug ログはリリースビルドで無効のため、ログでは観測できない。観測できなかった（`DecodeSteps == 0`）場合も、アプリ側が安全側（状態の作り直し）に倒す。
