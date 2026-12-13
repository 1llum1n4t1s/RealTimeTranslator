# 設定、データ、セキュリティ

## 設定、データ、セキュリティ

設定と翻訳履歴などの生成データは Velopack のインストール先から分離します。アプリログは Local AppData、それ以外は Roaming AppData に保存します。

| データ | 保存先 | 方針 |
| --- | --- | --- |
| 設定 | `%APPDATA%/RealTimeTranslator/settings.json` | temp file を書いて原子的に置換。旧配置から初回移行 |
| API キー | 上記 settings 内（OpenAI と Gemini） | DPAPI CurrentUser で暗号化。実行中 object のみ平文 |
| アプリログ | `%LOCALAPPDATA%/RealTimeTranslator/logs/` | 日別ローテーション。診断用の字幕断片を含み得る |
| 翻訳ログ | `%APPDATA%/RealTimeTranslator/logs/translations/` | 確定字幕だけを日別 TSV として保存 |
| デバッグ音声 | `%APPDATA%/RealTimeTranslator/debug/` | 明示的に有効化したセッションだけ、実送信レートの WAV を保存 |

既定のアプリログ初期化時には、旧 `%APPDATA%/RealTimeTranslator/logs/` と `%LOCALAPPDATA%/Kagayoi/RealTimeTranslator/logs/` の直下にある `RealTimeTranslator_*.log` だけを移動します。同名は別名で保持し、使用中などで移動できないファイルは次回起動時に再試行します。祖先を含むリンク経由の移行とリンクファイルを拒否し、翻訳履歴などのサブディレクトリは移しません。UI の「ログフォルダを開く」は `LoggerService.GetLogFilePath()` を使い、診断ログの実際の出力先を開きます。

設定保存では API キーを暗号化した clone を作り、DI と実行中 client が参照する元 object を変更しません。OpenAI設定のコピーは保存と接続で `OpenAIRealtimeSettings.Clone` を共用し、両経路のコピー項目のずれを防ぎます。ボイス通訳設定は文字列と値型のみで構成し、`MemberwiseClone` で開始時の独立スナップショットを作ります。字幕のプロバイダー選択（`SubtitleProvider`）と Gemini 設定（`Gemini`）も保存対象で、`GeminiLiveSettings.Clone` と `CloneWithEncryptedSecrets` で API キーを暗号化した独立コピーを作り、読込時は `DpapiHelper.DecryptInPlace` で復号します。保存対象は `AppSettings` のフィールドに限定され、Soniox・Speechmatics・Azure など復活していない翻訳プロバイダの選択値や固有設定は保存しません。フィールド追加時の作業規則は [AGENTS.md](../../docs/agents/settings-persistence-rules.md#設定シークレット永続化) を参照してください。配布物は `settings.default.json` のみを含み、利用者の `settings.json` を含めません。

overlay 背景色は `BackgroundColorBase` (`#RRGGBB`) と `BackgroundOpacityPercent` を編集用の正本とし、表示で使う `BackgroundColor` (`#AARRGGBB`) を派生させます。旧設定の `BackgroundColor` だけがある場合は sanitize 時に分解し、以後は setter と保存前 sanitize で3フィールドを同期します。

翻訳ログの append、保持期限 cleanup、全削除は単一の channel worker で直列化します。これにより、確定字幕の順序と clear 後に到着した append の意味を維持します。
