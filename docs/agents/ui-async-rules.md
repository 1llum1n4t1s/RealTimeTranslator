# UI、非同期、終了処理の規則

## UI、非同期、終了処理

- Avalonia の compiled binding が有効。新規・変更する AXAML には正しい `x:DataType` を設定する。
- UI collection / property の変更は Avalonia UI thread へ dispatch する。
- `AudioCaptureService` の WASAPI callback は native buffer のコピー、float / mono 変換、診断、100 ms chunk 化、イベント通知までを担当し、pipeline のイベントハンドラは bounded channel への enqueue だけを行う。DSP、VAD、ネットワーク送信は processing task で行う境界を維持する。
- 字幕経路の bounded channel の `DropOldest`、開始停止の直列化、CancellationToken、`IAsyncDisposable` の所有関係を維持する。Start / Stop / Dispose の競合を変更した場合は adversarial テストを追加する。
- プレビュー用 `IAudioLevelMonitor` と本番キャプチャを同時に動かさない。翻訳開始前はプレビュー、開始中は本番メーターを使う。
