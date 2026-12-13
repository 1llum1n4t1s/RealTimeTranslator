# OpenAI Translation endpoint の規則

## OpenAI Translation endpoint

- `wss://api.openai.com/v1/realtime/translations` は標準 Realtime endpoint と契約が異なる。`session.update` に `turn_detection` を追加せず、音声 append の type は `session.input_audio_buffer.append` を維持する。
- transcript の event 名には現行・translation 専用・legacy の互換経路があり、同じ response 内の text / audio-transcript 二重通知を client で抑制する。event 対応を変えるときは `OpenAIRealtimeClient.adversarial.test.cs` を更新する。
- completed transcript は累積全文になり得る一方、delta だけで completed が来ないセッションもある。pipeline の既確定 prefix 差分化、長さ分割、idle finalize を外さない。
