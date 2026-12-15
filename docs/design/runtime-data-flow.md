# 実行時のデータフロー

## 実行時のデータフロー

```text
選択プロセス
  → WASAPI Process Loopback (48 kHz / stereo)
  → mono float
  → bounded raw-audio channel
  → InputGainStage
       ├─→ peak dBFS → メイン画面のレベルメーター
       ├─→ StreamingResampler 48 kHz → 16 kHz → FireRed VAD
       └─→ StreamingResampler 48 kHz → 送信レート（OpenAI 24 kHz / Gemini 16 kHz）
  → VAD の pre-roll / speech / hangover / silence-padding 制御
  → 送信レートの mono / PCM16 化
  → IRealtimeTranscriber.SendAudio（開始時に確定した OpenAI または Gemini の client）
  → TranscriptDeltaReceived / TranscriptCompleted
  → 文境界・長さ・idle による字幕確定
       ├─ OverlayViewModel → OverlayWindow
       ├─ TranslationLogViewModel → TranslationLogService → TSV
       └─ MainViewModel → 状態・統計表示
```

`AudioCaptureService` の WASAPI callback は native buffer を `ArrayPool` へコピーし、source format から float / mono へ変換して診断と100 ms chunk 化を行い、イベントで通知します。`TranslationPipelineService` のイベントハンドラは受け取ったチャンクを bounded raw-audio channel へ enqueue するだけにし、DSP、VAD、ネットワーク送信は専用 processing task で行います。

処理が追いつかない場合は raw-audio channel と client の送信 channel が古いチャンクを捨て、無制限な遅延とメモリ増加を防ぎます。`DroppedAudioChunkCount` が数えるのは client の送信 channel 側の drop です。raw-audio channel 側の drop は pipeline が `itemDropped` コールバックで `Interlocked` により件数だけ数え、セッション終了時の統計ログ（`DroppedRawAudioChunks`）に出します。
