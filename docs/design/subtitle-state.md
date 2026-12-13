# 字幕の状態モデル

## 字幕の状態モデル

OpenAI / Gemini の partial と completed の出力を、pipeline で以下へ正規化します。Gemini の `turnComplete` は空の completed として届き、手順4の hard finalize 境界になります。

1. delta を現在の `SegmentId` の partial として蓄積し、短い間隔で表示更新する。
2. `。！？.!?` などの文境界を検出したら、文ごとに final を通知して新しい `SegmentId` へ進む。
3. 句点が来ない長文は `MaxPartialChars` で読点、空白、固定位置の順に分割する。
4. OpenAI の completed 通知では、累積 transcript から既確定 prefix を除き、文境界までを確定する。未完の末尾は同じ `SegmentId` の partial として保持し、後続 delta・idle・停止時の確定へ引き継ぐ。hard finalize 境界なら現在の未確定部分を確定する。
5. 文境界や hard finalize 境界が来ない場合は、出力が途絶えた後の idle finalize で残りを確定する。

idle finalize は無音 padding の処理中に発火させません。実効値は、無効値を除き `max(設定値, SilencePaddingMs + 1000 ms)` とします。padding 中に確定すると、その後に押し出された続きが別 `SegmentId` へ分断されるためです。

字幕は内部 lock で生成順にキューへ積み、単一の配信担当が lock の外で購読者へ通知します。通知ごとの購読者 snapshot と配信位置を保持するため、同期 callback から停止が再入しても、残りの購読者を後続字幕より先に処理できます。通常の停止は未確定字幕の確定と通知完了を待ちます。callback 内の停止が開始停止の lock を取得できない場合は後続へ引き継ぎ、callback 内の Dispose も破棄完了を待たずに戻ることで、自身の終了待ちによる deadlock を避けます。callback 外からの Dispose は通知終了と破棄完了を待ちます。

類似する再送は直近履歴で抑制し、OpenAI の再送や累積応答で字幕が重複するのを防ぎます。
