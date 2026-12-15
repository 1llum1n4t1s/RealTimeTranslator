# 設定・シークレット・永続化の規則

## 設定・シークレット・永続化

- 設定の正本は `%APPDATA%/RealTimeTranslator/settings.json`。API キーは保存用 clone だけを DPAPI CurrentUser で暗号化する。
- `SettingsService.CloneWithEncryptedSecrets` は `AppSettings.ShallowClone`（`MemberwiseClone`）を土台にするため、`AppSettings` 直下のプロパティを追加しても保存時のコピー漏れは起きない。API キーを持つ入れ子の設定（`OpenAIRealtime`・`Gemini`）や、独立したコピーが要る可変参照型を追加するときだけ、`CloneWithEncryptedSecrets` で差し替える。`SettingsServiceClone.test.cs` で保存時の欠落と secret 暗号化を検証する。
- `OpenAIRealtimeSettings` のフィールド追加時は、保存と接続が共用する `OpenAIRealtimeSettings.Clone` を更新する。`VoiceTranslationSettings.Clone` は `MemberwiseClone` のため、可変参照型を追加するときは独立したコピーになるよう所有関係を見直す。
- overlay 背景の編集用正本は `BackgroundColorBase` + `BackgroundOpacityPercent`、`BackgroundColor` は表示・旧設定互換用の派生 `#AARRGGBB`。sanitize と各 setter の compose / split 同期を維持し、`BackgroundColorRoundTrip.test.cs` で検証する。
- 配布物には `settings.default.json` だけを含める。`settings.json` を publish へ含めない。
- OpenAI と Gemini の endpoint は、credential を送る前に `wss`、userinfo なし、許可 host を検証する。endpoint の既定値や接続処理を変えるときは allowlist と adversarial テストも更新する。
- 翻訳ログの書き込み・保持期限処理は `TranslationLogService` の単一 channel worker を通す。並行 append / clear の順序を崩さない。
- デバッグ WAV のヘッダーは、セッション開始時に確定した送信レート（OpenAI 24 kHz、Gemini 16 kHz）の mono / PCM16 と一致させる。
