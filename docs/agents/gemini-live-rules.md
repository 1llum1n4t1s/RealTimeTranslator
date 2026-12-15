# Gemini Live 字幕の規則

## Gemini Live 字幕

- endpoint とモデル（`models/gemini-4-live-translate`）は `GeminiLiveClient` のコード定数で、利用者設定にしない。資格情報を送る前に `ValidateEndpoint`（`wss`、userinfo なし、許可 host `generativelanguage.googleapis.com`）で検証する。テストは `BuildValidatedUri` を使う。
- API キーは URL の `?key=` で渡すため、URI をログに出さず、ログ・例外・`ErrorReceived`・接続テストの文言・UI には `RedactApiKey` を通す。
- setup は `outputAudioTranscription` を setup 直下、`translationConfig` を `generationConfig` 内に置く（`BuildSetupMessage`）。入力は16 kHz / PCM16 / mono、字幕は `outputTranscription.text` を delta、`turnComplete` を空の completed として扱い、出力音声は捨てて秒数だけ集計する。
- 無通信120秒の切断を避けるため、最後の送信から約60秒で100 msのゼロ PCM（keepalive）を送る。keepalive はデバッグ録音へ書かない。
- 約55分の予定更新と `goAway` 受信での即時更新は `MaxReconnectAttempts > 0` のときだけ行う。`0` ではネットワーク復帰でも再接続しない。setupComplete の10秒タイムアウトは接続失敗として扱う。
- 設定は `AppSettings.SubtitleProvider` と `AppSettings.Gemini`。`GeminiLiveSettings` にフィールドを足したら `GeminiLiveSettings.Clone`（個別コピー）と `DpapiHelper.DecryptInPlace` を更新する。`SettingsService.CloneWithEncryptedSecrets` は `AppSettings.ShallowClone` が土台で、Gemini の設定は `Clone` した後に API キーだけ暗号化するため、`AppSettings` 直下の追加では更新不要。言語・再接続・`SilencePaddingMs`・`MaxPartialChars`・`DeltaIdleFinalizeMs` の字幕共通値は `OpenAIRealtime` の値を Gemini でも使う。
- Gemini のコスト見積もりは `CostEstimator.EstimateGeminiLiveTranslateUsd` を使い、"mini" 部分一致で料金を引く `ResolveRatePerMillion` を通さない。
