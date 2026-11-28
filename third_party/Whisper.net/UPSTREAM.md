# Whisper.net（固定版ソース）

- 上流: https://github.com/sandrohanea/whisper.net
- 固定コミット: `98278acc38ae23590cdfa9859f78f089abae52a7`（NuGet 1.9.1 が参照する whisper.cpp `f24588a272ae8e23280d9c220536437164e6ed28` を含む版）
- ライセンス: MIT（`LICENSE`）
- 取り込み範囲: `Whisper.net/` ディレクトリ（マネージド部分）のみ。native は従来どおり `Whisper.Net.Runtime*` パッケージを使う。

このディレクトリの変更は「上流そのままの取り込み」と「アプリのための変更」を別コミットに分けて記録する。
上流との差分は `git log -- third_party/Whisper.net` で、各変更の内容は `CHANGES.md` で追える。
