# Wave Link 機器の識別

ボイス通訳は機器を ID で明示選択し、入力から Wave Link の録音ミックスを除外、出力を Wave Link 3 の仮想再生チャンネルに限定する。判定は `WaveLinkDeviceIdentity` に集約し、列挙時と開始時で同じ判定を使う。

- 利用者が変更できる endpoint 表示名や adapter の表示文字列を識別の正本にしない。endpoint の `DeviceTopology.GetConnector(0).ConnectedToDeviceId` で接続先音声アダプターを解決し、その `PKEY_Device_InstanceId` から Windows Configuration Manager で PnP 親を root まで辿る。
- hardware ID `USB\VID_0FD9&PID_0096` または `TUSBAUDIO_ENUM\VID_0FD9&PID_0096&KS` の完全一致（Audio Driver 3.0.0.466 の `ElgatoUsbAudio.inf` / `ElgatoUsbAudioks.inf` に基づく）と、元の endpoint の方向・`PKEY_Device_DeviceDesc` によるチャンネル用途を組み合わせる。表示名の変更や同名の別機器で制約を緩めない。
- render は `System` / `Music` / `Browser` / `Voice Chat` / `SFX` / `Game` / `Aux 1` / `Aux 2` だけを許可し、`Wave Mic 1`〜`4` と録音ミックスを送信先にしない。同じ仮想機器の capture は入力候補から一括で除外する。
- 接続先・親・属性を確認できない機器は許可しない。1台の照会失敗はその機器だけを候補から外し、一覧全体や選択を失わせない。
- 以前の出力 ID が候補にない場合は未選択とし、保存済み ID を保持したまま再選択を求める。既定機器への fallback や Windows 全体の既定変更は行わない。

試聴先は利用可能な再生機器を対象とし、hardware ID で確認できた Wave Link 関連機器と送話先と同じ ID を除外する。RDP や仮想ヘッドホンを物理 bus がないことだけで拒否せず、試聴先の列挙失敗も送話用の一覧と独立させる。
