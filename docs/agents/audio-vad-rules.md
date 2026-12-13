# 音声・字幕プロバイダーと VAD の規則

## 音声と字幕プロバイダー

- 字幕の翻訳プロバイダーは OpenAI と Gemini Live から `AppSettings.SubtitleProvider` で選ぶ。ボイス通訳は OpenAI 専用のままで、Gemini を選べない。Soniox・Speechmatics・Azure は戻さない。
- `AudioCaptureService` はプロセス loopback を 48 kHz / stereo で取得し、mono float へ変換する。リサンプルは `TranslationPipelineService` に集約する。
- 入力ゲイン後の同じ 48 kHz 信号から、FireRed VAD 用16 kHzと送信用を並列生成する。送信レートはプロバイダー別（OpenAI 24 kHz、Gemini 16 kHz）で、VAD 用16 kHzを経由して送信用を作らない。
- `IRealtimeTranscriber.InputSampleRate` は接続先の送信レート（mono / PCM16）を表す。pipeline は `StartAsync` で確定した client の値をセッション値（`_activeSendSampleRate` / `_activeSendFrameSamples`）にし、VAD 無効経路・フレームのペア化・無音 padding・デバッグ WAV で共有する。コストは client が24 kHz に換算したサンプル数で集計する。
- プロバイダーと設定は次の `StartAsync` から有効にし、実行中セッションの client と設定スナップショットを途中で差し替えない。非アクティブ client のイベントは無視する。

## VAD と字幕確定

- FireRed VAD のストリーミング用 ONNX と CMVN を同梱する。外部フレームは 16 kHz / 512 samples を維持し、内部では 25 ms 窓 / 10 ms 刻みの 80 bin Fbank と推論 cache を使う。`StartAsync` ごとに detector の特徴量履歴・cache と両リサンプラをリセットする。前処理は公式 Kaldi の窓・振幅・CMVN と照合する。
- 無音 PCM の padding 送信中も実音を pre-roll へ保持し、次の発話検出時に現在フレームと一つの PCM バッチで復元する。ゼロ PCM 送信と実音保存を両立させ、OpenAI client の bounded queue への連続 enqueue で復元した冒頭を押し出さない。
- VAD の threshold / pre-roll / hangover は独立して選択・保存し、sanitize で別項目へ連動させない。旧 `VadPreset` は一度限りの読込移行専用とし、非 Custom は閾値を保って保持時間を新既定 50 / 200 ms へ移行、Custom は3値を保持する。移行後は旧キーを保存せず、一覧外の有効な既存値も選択肢として保持する。
- VAD の pre-roll は発話冒頭、hangover は発話末尾、silence padding はOpenAI に保留出力を押し出させる役割を持つ。値を単独で削る前に `VadGate.test.cs` と文分割テストで相互作用を確認する。
- delta の確定順は句読点、`MaxPartialChars`、OpenAI の完了通知、idle finalize。`ResolveIdleFinalizeMs` の不変条件 `idle <= 0` または `idle >= SilencePaddingMs + 1000` を維持する。
- 字幕更新は `SegmentId` ごとに partial を置換し、final で確定する。通知は生成順にキューへ積み、ロック外で購読者へ渡す。停止時の通知完了待ちと、同期 callback からの Stop / Dispose 再入時に自身を待たない経路を維持する。
