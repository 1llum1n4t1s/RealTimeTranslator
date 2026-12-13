# OpenAI 翻訳クライアント

## OpenAI 翻訳クライアント

`OpenAIRealtimeClient` は Realtime Translation WebSocket へ24 kHz / mono / PCM16 を送信します。`IRealtimeTranscriber` は字幕クライアントと検証用実装の境界として、状態、字幕イベント、送信サンプル数、drop 数を公開します。

pipeline は開始時に OpenAI 設定をスナップショットし、実行中接続へ設定変更を混在させません。変更は次の翻訳開始から反映します。プロバイダー（`AppSettings.SubtitleProvider`）も `StartCoreAsync` で確定し、実行中は差し替えません。client のイベントは client ごとに購読し、確定した client と一致するものだけを処理します。

API key を送る前に endpoint の `wss` scheme、userinfo が空であること、許可 host を検証します。

接続テストと接続・送受信の失敗表示は、内部例外の HTTP status、Socket error、名前解決失敗、タイムアウトから通信原因を説明します。接続・送受信では元例外を内部例外と詳細ログに保持し、認証などの API エラー分類も維持します。接続テストのキャンセルは10秒の応答タイムアウトと区別します。

OpenAI の `/v1/realtime/translations` は標準 Realtime endpoint と wire contract が異なります。session update では server 既定の VAD を使い、音声は `session.input_audio_buffer.append` として送ります。複数世代の transcript event を受理しつつ、同一 response の text / audio-transcript 二重通知は client で抑制します。

字幕用接続は約55分でセッションを更新し、60分の上限による切断を避けます。予定更新の初回は待機せず、失敗後は通常の backoff を使います。
