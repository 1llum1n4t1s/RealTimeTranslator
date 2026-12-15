# 📦 ARCHIVED — 下記の旧設計書は旧アーキ時代のものです

このディレクトリ (`docs/`) のうち、以下のファイルだけが、**OpenAI Realtime API 移行（コミット 5de5297）以前**の旧アーキテクチャ（Silero VAD + Whisper.net + LlamaSharp によるローカル完結型）を前提に書かれています。**現在の実装とは整合しません**。

## 対象ファイル

- `design_verification.md`
- `implementation_details.md`
- `missing_implementation_details.md`
- `project_structure.md`
- `setup_guide.md`

同じディレクトリの `release_guide.md`（Velopack + Cloudflare R2 の公開手順）、`naudio_replacement_candidates.md`（NAudio 4.x の利用状況）、`process_loopback_thread_investigation.md`（Process Loopback のスレッド要件）、`rollback_runbook.md`（配信の巻き戻し手順）は現行実装に合わせた文書のため、この一覧の対象外です。

## 参照時の注意

- 「IASRService」「WhisperASRService」「LocalTranslationService」「Silero VAD」「LlamaSharp」「RealTimeTranslator.ASR」「RealTimeTranslator.Translation」など、**現存しないシンボル / プロジェクト** への言及が大量に含まれます。
- 設定項目（`Translation.ModelPath`、ASR 言語、VAD 感度、ホットワード、辞書、`InitialPrompt`）も多くが現実装で適用されません。

## 最新のドキュメントは

- アプリ全体の動作: ルートの [`README.md`](../README.md)
- 開発者向け規約: ルートの [`AGENTS.md`](../AGENTS.md)
- ビルド・公開手順: [`AGENTS.md`](../AGENTS.md) と [`scripts/release-local.ps1`](../scripts/release-local.ps1)

## このアーカイブを残している理由

過去の設計議論・調査ログを履歴として保持するため。将来、ローカル ASR / 自前翻訳パイプラインを再導入する場合の参考資料として利用できます。
