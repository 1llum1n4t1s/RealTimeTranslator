# Gemini Live 翻訳クライアント

## Gemini Live 翻訳クライアント

`GeminiLiveClient` は Gemini Live の `BidiGenerateContent` WebSocket へ16 kHz / mono / PCM16（`audio/pcm;rate=16000`）を `realtimeInput.audio`（base64）で送信します。字幕だけが対象で、ボイス通訳は使いません。endpoint とモデル（`models/gemini-4-live-translate`）はコード定数で、利用者設定から変更できません。API キーは URL の `?key=` で渡すため、資格情報を送る前に `wss`、userinfo なし、許可 host（`generativelanguage.googleapis.com`）を検証し、URI をログに出しません。ログ・例外・エラー通知・接続テストの文言は `RedactApiKey` で `key=` の値を伏せます。

setup は `generationConfig` に `responseModalities: ["AUDIO"]` と `translationConfig`（`targetLanguageCode`、`echoTargetLanguage`）を置き、`outputAudioTranscription` は setup 直下に置きます。入力側の書き起こしは要求しません。翻訳先言語は UI の言語コードを Gemini のコードへ写像します（`zh` は `zh-Hans`、`pt` は `pt-BR`）。setupComplete を10秒待ち、受信できなければ接続失敗として扱います。

字幕は `serverContent.outputTranscription.text` を delta として流し、`turnComplete` を空の completed（現在の未確定部分を確定する hard finalize 境界）として通知します。句点分割・`MaxPartialChars`・idle finalize は OpenAI 経路と同じ pipeline の仕組みを使います。モデルが返す出力音声は字幕では使わず、コスト見積もり用に base64 長から秒数だけを集計して捨てます。

Gemini は無通信120秒で接続を切るため、最後の送信から約60秒たつと100 msのゼロ PCM（3,200 バイト）を送って維持します。keepalive はデバッグ録音へ書かず、送信サンプル数にも含めません。セッションは上限60分のため、OpenAI と同様に約55分で予定更新し、`goAway`（切断の予告）を受けたときも即座に更新します。どちらも `MaxReconnectAttempts > 0` のときだけで、`0` ではネットワーク復帰でも再接続しません。

言語・再接続・`SilencePaddingMs`・`MaxPartialChars`・`DeltaIdleFinalizeMs` は字幕パイプラインの共通値として `OpenAIRealtime` の値を使い、Gemini 固有の保存設定は API キーと `EchoTargetLanguage` です。コストは入力・出力の音声秒数から1秒25 tokens で概算し（入力 $3.50 / 1M tokens、出力 $21.00 / 1M tokens）、「有料枠での目安」として表示します。Gemini の送信サンプル数は16 kHz のサンプル数を24 kHz 換算（×3/2）して集計します。

ボイス通訳は `VoiceTranslationService` が専用接続の成功から約55分後に予定更新します。開始停止・モード切替と同じ直列化境界で一時的に送受信を閉じ、旧接続・保留音声・VAD/DSP履歴・ゲームPTTの保持を破棄して、新しい専用clientへ接続します。試聴のオン状態と入出力機器は保持し、更新中のマイク音声と旧clientの通知は持ち越しません。停止操作は更新中の接続待ちもキャンセルし、モード切替は更新と直列に実行します。接続設定は開始時のスナップショットを使い、新接続の成功から次の55分を数えます。障害時の自動再接続は `MaxReconnectAttempts = 0` のまま維持し、予定更新に失敗した場合はボイス通訳だけを停止します。
