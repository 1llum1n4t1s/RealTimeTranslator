# RealTimeTranslator 作業ガイド

このリポジトリを変更するエージェント向けの実行規則です。システム構成と設計上の理由は [DESIGN.md](DESIGN.md)、利用者向けの導入・操作は [README.md](README.md) を参照してください。

## 前提

- UI、コメント、テスト名、ドキュメント、コミットメッセージは日本語を基本とする。
- 対象は Windows x64、`.NET 11`、`net11.0-windows10.0.20348.0`。x86 や他 OS を暗黙に追加しない。
- `TreatWarningsAsErrors` とビルド時コードスタイル検査が有効。警告を残さない。
- 通常の修正では `Directory.Build.props` の `Version` を変更しない。バージョン更新はリリース作業として扱う。
- API キーを含む `settings.json`、ログ、デバッグ WAV、ビルド・リリース成果物をコミットしない。

## リポジトリ構成

| パス | 責務 |
| --- | --- |
| `src/RealTimeTranslator.Core` | 音声キャプチャ、DSP、VAD、OpenAI / Gemini 翻訳クライアント、設定・ログの永続化。UI へ依存しない |
| `src/RealTimeTranslator.UI` | Avalonia の View / ViewModel、DI、更新 UI、アプリの起動・終了制御 |
| `src/RealTimeTranslator.Tests` | Core と UI の MSTest。実機依存テストは `Integration` カテゴリ |
| `scripts/release-local.ps1` | win-x64 の publish、署名、Velopack パッケージ作成・配信 |
| `.github/workflows/ci.yml` | Release/x64 の restore、build、非 Integration テスト（`release.yml` の `test` job からも `workflow_call` で呼ばれる） |

## 正規の restore・build・test

このPCのローカル検証の作業ルートは、OSの一時フォルダー（`[IO.Path]::GetTempPath()`）配下の `Codex\RealTimeTranslator` とし、`Directory.Build.local.props` の `RttWorkRoot` に絶対パスで記録する（Cドライブでもよい）。`Directory.Build.local.props` はこのcheckoutだけの設定でGit対象外。設定の欠落、作業ルート外への出力、祖先reparseは開始前に拒否する。CI/他利用者にはローカル設定を強制しない。OS全体TEMPと製品利用者の保存先は変更しない。

PowerShellでrepo rootから同じ作業別runを指定する。bin/obj、results、fixtures、TEMP/TMP、CLI/NuGet作業cacheは同run配下。ログの出力pathも同runへ明示する。初期targetより前に開くlogger/responseを検査するため正規wrapperを使う。外部props/targets/runsettings差替えは拒否する。

```powershell
$work = Join-Path ([IO.Path]::GetTempPath()) 'Codex\RealTimeTranslator\run-<一意な作業名>'
# 初回/依存更新時。lockfileのRIDを保つ。
& .\scripts\Dev.ps1 -WorkDirectory $work -Tool dotnet -ToolArguments @('restore', 'RealTimeTranslator.slnx', '-r', 'win-x64', '-p:Configuration=Release', '-p:Platform=x64', '--locked-mode')
& .\scripts\Dev.ps1 -WorkDirectory $work -Tool dotnet -ToolArguments @('build', 'RealTimeTranslator.slnx', '-c', 'Release', '-p:Platform=x64', '--no-restore')
& .\scripts\Dev.ps1 -WorkDirectory $work -Tool dotnet -ToolArguments @('test', 'src/RealTimeTranslator.Tests/RealTimeTranslator.Tests.csproj', '-c', 'Release', '-p:Platform=x64', '--no-restore', '--no-build', '--filter', 'TestCategory!=Integration')
# 実機/音声/モデル検証は変更に必要な場合だけ判断する。
& .\scripts\Dev.ps1 -WorkDirectory $work -Tool dotnet -ToolArguments @('run', '--project', 'src/RealTimeTranslator.UI', '-c', 'Release', '-p:Platform=x64', '--no-restore')
& .\scripts\Dev.ps1 -WorkDirectory $work -Tool dotnet -ToolArguments @('publish', 'src/RealTimeTranslator.UI/RealTimeTranslator.UI.csproj', '-c', 'Release', '-r', 'win-x64', '--self-contained', '--no-restore')
```

CI/他利用者では従来の直接 `dotnet` が使用できる。依存更新時の `--force-evaluate` はlockfile変更を意図した場合だけ使用する。

solution の build / test に `-r win-x64` を付けると `NETSDK1134` になるため、RID は restore とプロジェクト単位の publish にだけ指定する。

### lockfile の不変条件

3つの `packages.lock.json` は `net11.0-windows10.0.20348/win-x64` ターゲットを保持する。RID なしの暗黙 restore はこのセクションを除去し、CI の locked restore / publish を `NU1004` で失敗させる。

- NuGet 参照を変更したら、上記の `restore -r win-x64 --force-evaluate` で3つの lockfile を同時に更新する。
- 以後の build / test / run / publish は `--no-restore` を使う。
- lockfile を含む変更の終了前に、次を実行して3ファイルすべてに RID があることを確認する。

```powershell
rg -n --fixed-strings '"net11.0-windows10.0.20348/win-x64"' src -g packages.lock.json
```

## 変更時に守る境界

### 音声と字幕プロバイダー

- 字幕の翻訳プロバイダーは OpenAI と Gemini Live から `AppSettings.SubtitleProvider` で選ぶ。ボイス通訳は OpenAI 専用のままで、Gemini を選べない。Soniox・Speechmatics・Azure は戻さない。
- `AudioCaptureService` はプロセス loopback を 48 kHz / stereo で取得し、mono float へ変換する。リサンプルは `TranslationPipelineService` に集約する。
- 入力ゲイン後の同じ 48 kHz 信号から、FireRed VAD 用16 kHzと送信用を並列生成する。送信レートはプロバイダー別（OpenAI 24 kHz、Gemini 16 kHz）で、VAD 用16 kHzを経由して送信用を作らない。
- `IRealtimeTranscriber.InputSampleRate` は接続先の送信レート（mono / PCM16）を表す。pipeline は `StartAsync` で確定した client の値をセッション値（`_activeSendSampleRate` / `_activeSendFrameSamples`）にし、VAD 無効経路・フレームのペア化・無音 padding・デバッグ WAV で共有する。コストは client が24 kHz に換算したサンプル数で集計する。
- プロバイダーと設定は次の `StartAsync` から有効にし、実行中セッションの client と設定スナップショットを途中で差し替えない。非アクティブ client のイベントは無視する。

### Gemini Live 字幕

- endpoint とモデル（`models/gemini-4-live-translate`）は `GeminiLiveClient` のコード定数で、利用者設定にしない。資格情報を送る前に `ValidateEndpoint`（`wss`、userinfo なし、許可 host `generativelanguage.googleapis.com`）で検証する。テストは `BuildValidatedUri` を使う。
- API キーは URL の `?key=` で渡すため、URI をログに出さず、ログ・例外・`ErrorReceived`・接続テストの文言・UI には `RedactApiKey` を通す。
- setup は `outputAudioTranscription` を setup 直下、`translationConfig` を `generationConfig` 内に置く（`BuildSetupMessage`）。入力は16 kHz / PCM16 / mono、字幕は `outputTranscription.text` を delta、`turnComplete` を空の completed として扱い、出力音声は捨てて秒数だけ集計する。
- 無通信120秒の切断を避けるため、最後の送信から約60秒で100 msのゼロ PCM（keepalive）を送る。keepalive はデバッグ録音へ書かない。
- 約55分の予定更新と `goAway` 受信での即時更新は `MaxReconnectAttempts > 0` のときだけ行う。`0` ではネットワーク復帰でも再接続しない。setupComplete の10秒タイムアウトは接続失敗として扱う。
- 設定は `AppSettings.SubtitleProvider` と `AppSettings.Gemini`。フィールドを足したら `AppSettings` の Clone、`SettingsService.CloneWithEncryptedSecrets`、`DpapiHelper.DecryptInPlace` を更新する。言語・再接続・`SilencePaddingMs`・`MaxPartialChars`・`DeltaIdleFinalizeMs` の字幕共通値は `OpenAIRealtime` の値を Gemini でも使う。
- Gemini のコスト見積もりは `CostEstimator.EstimateGeminiLiveTranslateUsd` を使い、"mini" 部分一致で料金を引く `ResolveRatePerMillion` を通さない。

### ボイス通訳

- ボイス通訳は字幕用 client・キュー・リサンプラ・開始停止状態と共有しない。DI の専用 client / VAD factory と `AppSettings.VoiceTranslation` の clone を維持する。マイク VAD の設定追加時は `VoiceTranslationSettings.Clone` と独立した正規化も確認する。構造と機器判定は [DESIGN.md の独立セッション](DESIGN.md#ボイス通訳の独立セッション) を参照する。
- マイク VAD は翻訳モード専用とし、字幕側の detector・cache・設定を共有しない。PTT 許可とルーティング世代を優先し、閉鎖前の pre-roll・DSP 残留音を再押下へ持ち越さない。有効時の初期化・推論失敗を全音声送信へ fallback させず、現世代のボイス通訳だけを停止する。padding・append 休止・リセット条件は DESIGN.md の同節を参照する。
- PTT の許可とルーティング世代はマイク取得時に記録する。キー閉鎖中はリサンプラの残留音も含めて送信 PCM を無音にし、訳音声の末尾は受信・出力できるようにする。
- PTT の通常キーと修飾キーは UI の登録・設定の検証・実行時の押下判定で一致させる。入力・出力ゲインは字幕設定と独立させ、同じ出力ゲイン適用済み PCM を送話と試聴へ渡す。
- ゲーム送信用PTTは送話セッションだけが所有し、マイクPTTと独立させる。同一主キーの二重PTT設定を開始時に拒否し、注入キーでマイクPTTを開かない。原音モードのマイクPTT閉鎖では `ClearPendingOutput` で未再生音声だけを消去し、再生済み末尾のキー保持を残す。停止・モード切替・異常時は保持も解放する。タイミングとキー所有権は [DESIGN.md](DESIGN.md#ゲーム送信用ptt) を参照する。
- 試聴は `IVoicePlaybackService` の独立した再生経路を使う。列挙・開始で Wave Link 関連機器と送話先を除外し、既定機器へ fallback しない。試聴の失敗は試聴だけを停止し、旧世代のエラーを新しい試聴へ適用しない。試聴のオン状態を永続化せず、停止・モード変更で保留音声を消去する。
- 機器の列挙と開始で同じ Wave Link 判定を使い、表示名や既定機器への fallback で選択制約を緩めない。録音側のミックスを入力マイクとして再取り込みせず、翻訳専用の再生チャンネルだけを送話用ミックスへ含める案内を維持する。停止・モード変更時のキュー消去と旧セッション通知の排除を維持する。
- 字幕側の `DropOldest` をボイス通訳へ一律に適用しない。入力キュー超過・送信 drop・出力バッファ超過は停止させ、`MaxReconnectAttempts = 0` を維持する。原音への自動切替や障害時の自動再接続を追加しない。約55分ごとの予定更新はボイス通訳サービスが所有し、旧音声・VAD/DSP履歴・ゲームPTT保持を消去して接続を作り直す。試聴のオン状態と機器を保ち、停止・モード切替との直列化、旧セッション通知の排除、更新失敗時のボイス通訳だけの停止を維持する。
- `VoiceTranslationService.StopAsync` は `_lifecycle` を待たずに先にミュート・取消を行う。開始・モード切替・予定更新の確定点は `_routing` ロック内で `_stopPending` を照合し、停止中は routing を開き直さない。`MaxReconnectAttempts = 0` ではネットワーク復帰検知でも再接続しない。機器列挙は1台の失敗でその機器だけを外し、一覧全体を失敗させない。モード切替の失敗時は一時的な「ミュート」を保存しない。変更時は `VoiceTranslationService.Faults.test.cs` と `VoiceTranslationViewModel.test.cs` で確認する。
- 送話・試聴の無音蓄積抑制は、出力変換後の受信音声と待機音声に実音がない場合だけ適用する。無音も先にリサンプルし、フィルタ末尾・待機キュー・実音の間隔を保持する。単一チャンクと待機バッファの2秒上限を緩めない。
- 変更時は字幕との同時実行、PTT の修飾キー登録・解放後の末尾、ゲームPTTの初回待機中の取消・物理キーとの同時保持・左右修飾キーの解放・停止時のキー解放、マイク VAD の冒頭・末尾保持と無音送信休止・再開、実行中のゲイン変更、送話と試聴の同時出力、無入力の継続、停止・モード切替時の残留音、接続待ち中の停止、送話・試聴それぞれの機器消失・過負荷時の停止範囲を必要範囲で実機確認する。実機確認ができない項目は未検証として報告する。

### VAD と字幕確定

- FireRed VAD のストリーミング用 ONNX と CMVN を同梱する。外部フレームは 16 kHz / 512 samples を維持し、内部では 25 ms 窓 / 10 ms 刻みの 80 bin Fbank と推論 cache を使う。`StartAsync` ごとに detector の特徴量履歴・cache と両リサンプラをリセットする。前処理は公式 Kaldi の窓・振幅・CMVN と照合する。
- 無音 PCM の padding 送信中も実音を pre-roll へ保持し、次の発話検出時に現在フレームと一つの PCM バッチで復元する。ゼロ PCM 送信と実音保存を両立させ、OpenAI client の bounded queue への連続 enqueue で復元した冒頭を押し出さない。
- VAD の threshold / pre-roll / hangover は独立して選択・保存し、sanitize で別項目へ連動させない。旧 `VadPreset` は一度限りの読込移行専用とし、非 Custom は閾値を保って保持時間を新既定 50 / 200 ms へ移行、Custom は3値を保持する。移行後は旧キーを保存せず、一覧外の有効な既存値も選択肢として保持する。
- VAD の pre-roll は発話冒頭、hangover は発話末尾、silence padding はOpenAI に保留出力を押し出させる役割を持つ。値を単独で削る前に `VadGate.test.cs` と文分割テストで相互作用を確認する。
- delta の確定順は句読点、`MaxPartialChars`、OpenAI の完了通知、idle finalize。`ResolveIdleFinalizeMs` の不変条件 `idle <= 0` または `idle >= SilencePaddingMs + 1000` を維持する。
- 字幕更新は `SegmentId` ごとに partial を置換し、final で確定する。通知は生成順にキューへ積み、ロック外で購読者へ渡す。停止時の通知完了待ちと、同期 callback からの Stop / Dispose 再入時に自身を待たない経路を維持する。

### OpenAI Translation endpoint

- `wss://api.openai.com/v1/realtime/translations` は標準 Realtime endpoint と契約が異なる。`session.update` に `turn_detection` を追加せず、音声 append の type は `session.input_audio_buffer.append` を維持する。
- transcript の event 名には現行・translation 専用・legacy の互換経路があり、同じ response 内の text / audio-transcript 二重通知を client で抑制する。event 対応を変えるときは `OpenAIRealtimeClient.adversarial.test.cs` を更新する。
- completed transcript は累積全文になり得る一方、delta だけで completed が来ないセッションもある。pipeline の既確定 prefix 差分化、長さ分割、idle finalize を外さない。

### 設定・シークレット・永続化

- 設定の正本は `%APPDATA%/RealTimeTranslator/settings.json`。API キーは保存用 clone だけを DPAPI CurrentUser で暗号化する。
- `AppSettings` に永続化フィールドを追加したら `SettingsService.CloneWithEncryptedSecrets` にも追加し、`SettingsServiceClone.test.cs` で保存時の欠落と secret 暗号化を検証する。
- `OpenAIRealtimeSettings` のフィールド追加時は、保存と接続が共用する `OpenAIRealtimeSettings.Clone` を更新する。`VoiceTranslationSettings.Clone` は `MemberwiseClone` のため、可変参照型を追加するときは独立したコピーになるよう所有関係を見直す。
- overlay 背景の編集用正本は `BackgroundColorBase` + `BackgroundOpacityPercent`、`BackgroundColor` は表示・旧設定互換用の派生 `#AARRGGBB`。sanitize と各 setter の compose / split 同期を維持し、`BackgroundColorRoundTrip.test.cs` で検証する。
- 配布物には `settings.default.json` だけを含める。`settings.json` を publish へ含めない。
- OpenAI と Gemini の endpoint は、credential を送る前に `wss`、userinfo なし、許可 host を検証する。endpoint の既定値や接続処理を変えるときは allowlist と adversarial テストも更新する。
- 翻訳ログの書き込み・保持期限処理は `TranslationLogService` の単一 channel worker を通す。並行 append / clear の順序を崩さない。
- デバッグ WAV のヘッダーは、セッション開始時に確定した送信レート（OpenAI 24 kHz、Gemini 16 kHz）の mono / PCM16 と一致させる。

### UI、非同期、終了処理

- Avalonia の compiled binding が有効。新規・変更する AXAML には正しい `x:DataType` を設定する。
- UI collection / property の変更は Avalonia UI thread へ dispatch する。
- `AudioCaptureService` の WASAPI callback は native buffer のコピー、float / mono 変換、診断、100 ms chunk 化、イベント通知までを担当し、pipeline のイベントハンドラは bounded channel への enqueue だけを行う。DSP、VAD、ネットワーク送信は processing task で行う境界を維持する。
- 字幕経路の bounded channel の `DropOldest`、開始停止の直列化、CancellationToken、`IAsyncDisposable` の所有関係を維持する。Start / Stop / Dispose の競合を変更した場合は adversarial テストを追加する。
- プレビュー用 `IAudioLevelMonitor` と本番キャプチャを同時に動かさない。翻訳開始前はプレビュー、開始中は本番メーターを使う。

### 更新と配布

- 更新元は `UpdateSettings.CanonicalUpdateBaseUrl` の `https://rtt.kagayoi.com`、channel は `win-x64`。利用者設定から任意 URL を受け取る設計へ変えない。
- Velopack 操作は `UpdateService` の単一直列化境界を通す。
- リリースを依頼された場合は `scripts/release-local.ps1` と [リリース手順](docs/release_guide.md) を確認する。最初の upload 前に行う最終パッケージ検証を省略せず、通常の build / publish を配信完了と見なさない。検証と公開の境界は [DESIGN.md](DESIGN.md#配布物の検証と公開) を参照する。

### 依存関係

- Dependabot の更新対象・頻度は `.github/dependabot.yml` を正本とする。

## 検証の選び方

- 文書のみ: 記載したパス・コマンド・設定名を `rg` と現行コードで照合し、対象文書の diff と ignore 状態を確認する。
- Core / UI の通常変更: Release/x64 build と非 Integration テストを実行する。
- 音声形式・VAD・OpenAI client・字幕分割: 対応する個別テストに加え、`TranslationPipelineService.Happy.test.cs` と `.Adversarial.test.cs` を確認する。
- Gemini 字幕・プロバイダー切替: `GeminiLiveClient.adversarial.test.cs`（endpoint 検証、setup 構造、goAway、keepalive、キーの伏せ字）、`TranslationPipelineService.Provider.test.cs`（開始時のプロバイダー確定、送信レート別の VAD / padding / デバッグ録音）、`SettingsServiceClone.test.cs`（`SubtitleProvider` / `Gemini` の Clone と DPAPI 暗号化・復号）、`SubtitleProviderSettings.test.cs`（文字列 enum の設定読込往復）、`CostEstimator.test.cs` を確認する。
- WASAPI の構築・停止・実音取得: `ProcessLoopbackCaptureTests.cs` を確認し、実機検証が可能な場合だけ Integration テストを実行する。
- 設定・API キー・更新・ログ: clone / round-trip / URI 防御 / 並行順序の該当テストを実行する。
- ボイス通訳の予定更新: 更新後の送話・試聴の継続、旧音声の破棄、更新中の停止・モード切替、更新失敗時の停止範囲を確認する。実機で確認できない項目は未検証として報告する。
- ボイス通訳の障害・終了処理: `VoiceTranslationService.Faults.test.cs` で音声停止と client 破棄の単独・同時失敗、元の障害通知、終端状態、再開始を確認する。終了処理の一部失敗で残りの解放を省略しない。
- アプリログの保存先・移行: `LoggerService` と UI の「ログフォルダを開く」を整合させ、`LegacyLogMigration.test.cs` で同名ログの保持、使用中ファイルの再試行、リンクの拒否、翻訳履歴の保護を確認する。保存先と移行範囲は [DESIGN.md](DESIGN.md#設定データセキュリティ) を参照する。
- 変更終了時は `git diff -- <対象>` と `git status --short -- <対象>` で、意図したファイルだけが変わったことを確認する。

### リリースの実行

通常は GitHub Actions の `.github/workflows/release.yml`（Environment `release`）で公開する。main の commit に付けた軽量タグ `v<version>` の push で起動し（/vava がタグを push すると始まる。GitHub Release は作らず、Environment は版タグだけを許可し、`guard` job がタグ・commit・版を検査する）、`vigilia watch HEAD` で完了を確認する（REST枠を使わずGraphQLで取得し、同じ対象は全セッションでキャッシュ共有されるため複数セッションが同時に見てよい）。手動起動（`gh workflow run release.yml --ref v<version>`）は同じタグの再実行にだけ使い、`-f skip_upload=true` は配信せず署名済み成果物だけを Actions に残す。配信前に `test` job が `ci.yml` を呼んでビルドと非 Integration テストを通し、失敗したら `release` job（署名・配信）は動かない（`needs: test`）。Sigilune Action は `1llum1n4t1s/Sigilune@v1`（移動タグ）で使う。ワークフローは `scripts/release-local.ps1 -SkipCleanup` をランナーの一時領域を作業先にして実行するため、ビルド・公開前検証・配信の契約はローカル実行と同じ。署名は [Sigilune](https://github.com/1llum1n4t1s/Sigilune)（Certum SimplySign のクラウド鍵を signtool `/dlib` で使う CLI。SimplySign Desktop・手入力コード不要）が `scripts/Sigilune.Common.ps1` 経由で行い、Velopack には `--signTemplate "<sigilune> sign {{file}}"` を渡す。CI の資格情報は Environment `release` の Secrets（`SIGILUNE_EMAIL` / `SIGILUNE_TOTP_URI` / `CLOUDFLARE_API_TOKEN`）だけに置き、終了時に `sigilune logout` する。ci.yml は検証専用で Secrets を読まない。

ローカルで実行・再開する場合は、リポジトリルートで Sigilune のクラウドログインを事前確認し、成功した場合だけ実行する（`release-local.ps1` もビルド前に同じ確認を行う）。失敗時は `sigilune status` で登録を確認するよう案内し、ログインを自動再試行せず、署名を省略して続行しない。

```powershell
$sigilune = if ($env:SIGILUNE_EXE) { $env:SIGILUNE_EXE } else { Join-Path $env:USERPROFILE '.local\Sigilune\bin\sigilune.exe' }
& $sigilune login
if ($LASTEXITCODE -eq 0) { pwsh -NoProfile -File scripts/release-local.ps1 -SkipCleanup } else { throw 'Sigilune でクラウドにログインできなかったよ。sigilune status で登録を確認してから /vava を再実行してね' }
```
