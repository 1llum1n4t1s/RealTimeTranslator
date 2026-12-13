# 音声処理と VAD

## 音声処理と VAD

以下は字幕経路の設計です。マイク側の保持時間の計数・失敗時の停止方針は [ボイス通訳の独立セッション](voice-translation.md#ボイス通訳の独立セッション) を参照してください。

入力ゲインはリサンプル前の mono float に一度だけ適用し、VAD と送信の双方が同じ信号を見るようにします。自動 limiter は置かず、ゲイン後ピークと clip 表示を見てユーザーが調整します。

字幕セッションでは VAD 用（16 kHz）と送信用のリサンプラを、同じゲイン後の48 kHz入力から並列に処理します。送信レートは接続先で決まり、OpenAI は24 kHz、Gemini は16 kHz です。pipeline は開始時に client の `InputSampleRate` から送信用リサンプラとフレーム長（`rate × 32 / 1000` サンプル。Gemini は512）を作り直し、VAD 無効経路・フレームのペア化・無音 padding・デバッグ WAV が同じセッション値を使い、コストは client が24 kHz に換算したサンプル数で集計します。16 kHz を経由して24 kHzを作ると8 kHzより上の帯域を復元できず、OpenAIへ送る情報量を減らすため、VAD 用の16 kHz から送信用を作りません。

VADの閾値・pre-roll・hangoverは独立したドロップダウンで編集し、一括プリセットによる上書きを廃止する。既定は0.8 / 50 ms / 200 ms。時間は[FireRed VAD公式ストリーミング設定](https://github.com/FireRedTeam/FireRedVAD/blob/c30ec49e8cc69642b0ee65362eba11b9d11c6e54/fireredvad/stream_vad.py#L20-L29)の pad_start_frame=5 / min_silence_frame=20（10 ms単位）に合わせるが、本アプリの最大確率判定・32 msゲートは公式の平滑化・最短発話判定とは異なる。pre-rollは不足しないようフレーム数を切り上げ、50 msで2フレーム=64 msを保持する。hangoverは既存の最初の無音フレーム＋追加フレームの計数を維持し、200 ms設定では合計224 ms相当となる。旧 `VadPreset` は読込時の移行専用nullableフィールドとし、Custom以外では閾値を維持して時間を新既定値へ一度だけ移行する。Customは3値を維持し、移行後はnullを保存から省略して個別選択を尊重する。既存の独自値も選択肢へ含める。

VAD gate は次の情報を組み合わせます。

- pre-roll: speech 判定直前の音声を保持し、発話冒頭を復元する。
- hangover: speech 確率低下後もしばらく送信し、語尾と発話末尾の間を残す。
- silence padding: silence 遷移後も有限時間の無音 PCM を送り、OpenAI 側に保留された出力を押し出す。
- auto pause: 設定時間以上 speech がなければ capture を停止し、無人時の送信継続を防ぐ。

FireRed VAD はストリーミング用 ONNX と CMVN を同梱します。16 kHz の連続波形を int16 相当の振幅へ戻し、25 ms の Povey 窓、10 ms 刻み、80 bin の log Fbank と CMVN でモデルへ渡します。モデルの 8 層分の cache と特徴量用の波形履歴は `StartAsync` ごとにリセットします。既存ゲートの 32 ms フレームと 送信レートの 32 ms フレームの対応を保ち、そのフレームで生成できた 10 ms の発話確率の最大値を判定に使います。モデル側の最短発話や平滑化は重ねません。

silence padding 中も実音を pre-roll に保持します。送信する padding はゼロ PCM のまま、次の発話を検出したときだけ保持した実音と現在フレームを一つの PCM バッチで送るため、閾値未満の冒頭を補えます。復元するフレームを連続 enqueue して client の bounded queue から冒頭を押し出すことも避けます。発話全体が閾値未満の場合は検出できないため、モデルの切り替えだけで全音源の取りこぼしがなくなるとは限りません。

FireRed VAD を初期化できない場合は `NullVoiceActivityDetector` にフォールバックし、翻訳機能を継続します。この場合は全音声を speech として扱うため、UI で送信量増加を警告します。
