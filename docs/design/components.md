# コンポーネントと境界

## コンポーネントと境界

| コンポーネント | 主な責務 | 境界 |
| --- | --- | --- |
| `AudioCaptureService` | NAudio の WASAPI Process Loopback で対象 PID の48 kHz / stereo PCMを取得し、mono float のチャンクを通知 | OpenAI、VAD、字幕を知らない |
| `AudioLevelMonitor` | 翻訳開始前のプロセス音量プレビューと入力ゲイン後ピークの通知 | API へ接続・送信しない。本番 capture と同時実行しない |
| `TranslationPipelineService` | 開始停止、DSP、リサンプル、VAD、送信、字幕分割、統計、デバッグ録音を統括 | View や Avalonia 型に依存しない |
| `IRealtimeTranscriber` / `OpenAIRealtimeClient` | 音声ストリームを OpenAI Translation プロトコルへ変換し、delta / completed / error / state をイベントに正規化 | UI と音声 capture を知らない |
| `IGeminiLiveTranscriber` / `GeminiLiveClient` | 音声ストリームを Gemini Live プロトコルへ変換し、同じイベントへ正規化。Gemini 専用の接続スナップショット `GeminiLiveConnectionOptions` で接続 | UI と音声 capture を知らない。ボイス通訳は使わない |
| `FireRedVadDetector` | 16 kHz / 512 samples の波形から 10 ms 刻みの特徴量と発話確率を計算し、セッション状態を保持 | OpenAI 課金や表示を判断しない |
| `SettingsService` | 設定の初期化・移行・原子的保存、API secret の DPAPI 暗号化 | 実行時 object では復号値、ディスクでは暗号化値を扱う |
| `TranslationLogService` | 確定字幕を日別 TSV に順序どおり保存し、保持期限・全削除を直列化 | partial 字幕を保存しない |
| `MainViewModel` | ユーザー操作、capture preview、本番 pipeline、設定、更新、翻訳ログを調停 | UI thread への反映を担当 |
| `OverlayViewModel` / `OverlayWindow` | `SegmentId` 単位の partial 更新と final 表示、位置・色・フォントの反映 | 翻訳処理や永続化を担当しない |
| `VoiceTranslationService` | ボイス通訳の開始停止・モード切替・予定更新を直列化し、マイク入力（ゲイン・PTT・マイク VAD）から専用 OpenAI client への送信と、訳音声の出力を統括 | 字幕の client・キュー・VAD・設定と共有しない。OpenAI 専用 |
| `VoiceAudioService` / `VoicePlaybackService` | マイク取得と送話先（Wave Link の翻訳専用チャンネル）への出力、試聴の独立出力。ゲーム送信用PTTの出力ゲートを持つ | 翻訳 API を知らない。試聴は送話と別バッファ |
| `WindowsGamePushToTalkController` | ゲーム送信用PTTの低レベルフックとキー注入・解放 | 送話セッションだけが所有し、字幕と試聴は使わない |
| `WaveLinkDeviceIdentity` | 機器列挙と開始で共通の Wave Link 機器判定 | 既定機器へ fallback しない |
| `UpdateService` | 固定 R2 feed の確認、Velopack の download / apply、更新ダイアログ | 任意の外部 feed を設定から受け付けない |

`RealTimeTranslator.Core` は UI 非依存、`RealTimeTranslator.UI` は composition root と表示、`RealTimeTranslator.Tests` は両者の契約検証を担当します。
