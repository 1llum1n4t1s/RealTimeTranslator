# 状態、並行性、ライフサイクル

## 状態、並行性、ライフサイクル

- Start / Stop は semaphore で直列化し、開始中の停止や素早い再開で capture と client が競合しないようにする。
- セッション開始時に字幕累積、VAD hidden state、pre-roll、両リサンプラ、統計、無音 buffer を初期化する。
- 字幕の raw audio と OpenAI への送信は bounded channel を使い、遅延上限を優先して `DropOldest` とする。ボイス通訳の過負荷時停止は独立セッションの節を参照。
- pipeline からのイベントは UI thread とは限らない。ViewModel が Avalonia dispatcher を使って表示状態へ反映する。
- preview capture は翻訳開始時に停止し、停止後に再開する。1つの対象プロセスへ preview と本番を重ねない。
- `Program` のユーザーセッション単位 mutex により単一インスタンスだけを動かし、二重起動時は既存ウィンドウを復元して前面化してから新しいプロセスを終了する。
- shutdown は capture 停止と DI singleton の非同期破棄を先に試み、native handle が残る場合にもプロセス終了を保証する。
