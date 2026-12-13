# 検証の選び方

## 検証の選び方

- 文書のみ: 記載したパス・コマンド・設定名を `rg` と現行コードで照合し、対象文書の diff と ignore 状態を確認する。
- Core / UI の通常変更: Release/x64 build と非 Integration テストを実行する。
- 音声形式・VAD・OpenAI client・字幕分割: 対応する個別テストに加え、`TranslationPipelineService.Happy.test.cs` と `.Adversarial.test.cs` を確認する。
- Gemini 字幕・プロバイダー切替: `GeminiLiveClient.adversarial.test.cs`（endpoint 検証、setup 構造、goAway、keepalive、キーの伏せ字）、`TranslationPipelineService.Provider.test.cs`（開始時のプロバイダー確定、送信レート別の VAD / padding / デバッグ録音）、`SettingsServiceClone.test.cs`（`SubtitleProvider` / `Gemini` の Clone と DPAPI 暗号化・復号）、`SubtitleProviderSettings.test.cs`（文字列 enum の設定読込往復）、`CostEstimator.test.cs` を確認する。
- WASAPI の構築・停止・実音取得: `ProcessLoopbackCaptureTests.cs` を確認し、実機検証が可能な場合だけ Integration テストを実行する。
- 設定・API キー・更新・ログ: clone / round-trip / URI 防御 / 並行順序の該当テストを実行する。
- ボイス通訳の予定更新: 更新後の送話・試聴の継続、旧音声の破棄、更新中の停止・モード切替、更新失敗時の停止範囲を確認する。実機で確認できない項目は未検証として報告する。
- ボイス通訳の障害・終了処理: `VoiceTranslationService.Faults.test.cs` で音声停止と client 破棄の単独・同時失敗、元の障害通知、終端状態、再開始を確認する。終了処理の一部失敗で残りの解放を省略しない。
- アプリログの保存先・移行: `LoggerService` と UI の「ログフォルダを開く」を整合させ、`LegacyLogMigration.test.cs` で同名ログの保持、使用中ファイルの再試行、リンクの拒否、翻訳履歴の保護を確認する。保存先と移行範囲は [DESIGN.md](../../docs/design/settings-security.md#設定データセキュリティ) を参照する。
- 変更終了時は `git diff -- <対象>` と `git status --short -- <対象>` で、意図したファイルだけが変わったことを確認する。
