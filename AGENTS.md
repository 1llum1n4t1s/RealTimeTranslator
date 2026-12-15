# RealTimeTranslator 作業ガイド

このリポジトリを変更するエージェント向けの実行規則です。システム構成と設計上の理由は [DESIGN.md](DESIGN.md)、利用者向けの導入・操作は [README.md](README.md) を参照してください。

## 前提

- UI、コメント、テスト名、ドキュメント、コミットメッセージは日本語を基本とする。
- 対象は Windows x64、`.NET 11`、`net11.0-windows10.0.20348.0`。x86 や他 OS を暗黙に追加しない。
- `TreatWarningsAsErrors` とビルド時コードスタイル検査が有効。警告を残さない。
- 通常の修正では `Directory.Build.props` の `Version` を変更しない。バージョン更新はリリース作業として扱う。
- API キーを含む `settings.json`、ログ、デバッグ WAV、ビルド・リリース成果物をコミットしない。

## リポジトリ構成

| パス | 責務 |
| --- | --- |
| `src/RealTimeTranslator.Core` | 音声キャプチャ、DSP、VAD、OpenAI / Gemini 翻訳クライアント、設定・ログの永続化。UI へ依存しない |
| `src/RealTimeTranslator.UI` | Avalonia の View / ViewModel、DI、更新 UI、アプリの起動・終了制御 |
| `src/RealTimeTranslator.Tests` | Core と UI の MSTest。実機依存テストは `Integration` カテゴリ |
| `tests/R2Transfer` | R2 転送実装（`scripts/R2Distribution.Common.ps1`）の検証。`Run.ps1` で実行する。solution の MSTest には含まれない |
| `scripts/Dev.ps1` | ローカルの restore・build・test・MSBuild 評価を作業別 run へ閉じ込めるラッパー |
| `scripts/release-local.ps1` | win-x64 の publish、署名、Velopack パッケージ作成・配信 |
| `.github/workflows/ci.yml` | Release/x64 の restore、build、非 Integration テスト（`release.yml` の `test` job からも `workflow_call` で呼ばれる） |

## restore・build・test

ローカル検証は `scripts/Dev.ps1` 経由で、`Directory.Build.local.props` の `RttWorkRoot` 配下の作業別 run に出力を閉じ込める（設定欠落・作業ルート外出力・祖先 reparse は拒否される）。CI と他利用者は直接 `dotnet` でよい。solution の build / test に `-r win-x64` を付けると `NETSDK1134` になる。3つの `packages.lock.json` は `net11.0-windows10.0.20348/win-x64` ターゲットを保持し、RID なしの restore で失われると CI が `NU1004` で失敗する。コマンド、lockfile 更新と確認方法は [docs/agents/build-and-test.md](docs/agents/build-and-test.md) を読む。

## 変更時に守る境界

領域ごとの不変条件は次のファイルにある。該当領域を変更する前に読む。

- 音声取得・リサンプル・プロバイダー別送信レート・VAD・字幕確定を変える前に [docs/agents/audio-vad-rules.md](docs/agents/audio-vad-rules.md) を読む。
- Gemini Live 字幕（endpoint 検証、API キーの伏せ字、setup、keepalive、再接続）を変える前に [docs/agents/gemini-live-rules.md](docs/agents/gemini-live-rules.md) を読む。
- OpenAI Translation endpoint の event 契約を変える前に [docs/agents/openai-endpoint-rules.md](docs/agents/openai-endpoint-rules.md) を読む。
- ボイス通訳（PTT、マイク VAD、ゲーム送信用PTT、試聴、予定更新、停止処理）を変える前に [docs/agents/voice-translation-rules.md](docs/agents/voice-translation-rules.md) を読む。
- 設定項目・シークレット・翻訳ログ・デバッグ WAV を変える前に [docs/agents/settings-persistence-rules.md](docs/agents/settings-persistence-rules.md) を読む。
- AXAML、UI thread、capture callback、開始停止・破棄の競合を変える前に [docs/agents/ui-async-rules.md](docs/agents/ui-async-rules.md) を読む。
- 更新元・Velopack・リリースを扱う前に [docs/agents/release-rules.md](docs/agents/release-rules.md) を読む。
- Dependabot の更新対象・頻度は `.github/dependabot.yml` を正本とする。

## 検証

変更の種類ごとに実行するテストと実機確認の範囲は [docs/agents/verification-guide.md](docs/agents/verification-guide.md) にある。Core / UI の通常変更では Release/x64 build と非 Integration テストを通し、実機で確認できない項目は未検証として報告する。
