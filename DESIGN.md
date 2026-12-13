# RealTimeTranslator 設計

## 目的と範囲

RealTimeTranslator は、Windows 上で指定したプロセスの再生音声をクラウド翻訳し、字幕をオーバーレイと翻訳ログに表示するデスクトップアプリです。字幕の翻訳プロバイダーは OpenAI と Gemini Live から選びます。独立したボイス通訳では、マイク音声を OpenAI で翻訳し、Wave Link 3 の仮想チャンネルと送話用ミックスを経由してゲームなどのマイク入力へ送ります。ボイス通訳は OpenAI 専用で、Gemini には対応しません。両セッションは同時に利用できます。


## 構成の要点

`RealTimeTranslator.Core` は音声取得・DSP・VAD・翻訳クライアント・永続化を担い UI に依存しません。`RealTimeTranslator.UI` は Avalonia の表示と composition root、`RealTimeTranslator.Tests` は両者の契約検証を担当します。字幕経路は `AudioCaptureService`（48 kHz プロセス loopback）→ `TranslationPipelineService`（DSP・リサンプル・FireRed VAD・送信・字幕分割）→ OpenAI / Gemini client → オーバーレイと翻訳ログ、の順に流れます。ボイス通訳は字幕と状態を共有しない独立セッションです。

## 詳細

- [コンポーネントと境界](docs/design/components.md): 各サービスの責務と依存の境界。
- [ボイス通訳の独立セッション](docs/design/voice-translation.md): マイク翻訳・送話・試聴・PTT・ゲーム送信用PTTの構造と停止方針。
- [Wave Link 機器の識別](docs/design/wave-link-devices.md) / [ゲーム送信用PTT](docs/design/game-push-to-talk.md): 送話先・試聴先の機器判定と、ゲームへのキー注入の構造。
- [実行時のデータフロー](docs/design/runtime-data-flow.md): capture から字幕表示までの流れ。
- [OpenAI 翻訳クライアント](docs/design/openai-client.md) / [Gemini Live 翻訳クライアント](docs/design/gemini-live-client.md): プロトコル差の吸収、endpoint 検証、再接続。
- [音声処理と VAD](docs/design/audio-vad.md): リサンプル、FireRed VAD、pre-roll / hangover / padding。
- [字幕の状態モデル](docs/design/subtitle-state.md): `SegmentId` 単位の partial / final と確定順。
- [状態、並行性、ライフサイクル](docs/design/concurrency-lifecycle.md): 開始停止の直列化、キュー、破棄。
- [設定、データ、セキュリティ](docs/design/settings-security.md): 設定の保存・DPAPI 暗号化・ログ保存先。
- [更新と配布](docs/design/update-distribution.md): Velopack 更新と配布物の検証・公開。
- [開発出力の境界](docs/design/development-output.md) / [依存関係更新の境界](docs/design/dependency-updates.md)。
- [採用した判断とトレードオフ](docs/design/design-decisions.md)。
