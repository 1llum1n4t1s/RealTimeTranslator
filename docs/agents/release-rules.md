# 更新・配布・リリースの規則

## 更新と配布

- 更新元は `UpdateSettings.CanonicalUpdateBaseUrl` の `https://rtt.kagayoi.com`、channel は `win-x64`。利用者設定から任意 URL を受け取る設計へ変えない。
- Velopack 操作は `UpdateService` の単一直列化境界を通す。
- リリースを依頼された場合は `scripts/release-local.ps1` と [リリース手順](../../docs/release_guide.md) を確認する。最初の upload 前に行う最終パッケージ検証を省略せず、通常の build / publish を配信完了と見なさない。検証と公開の境界は [DESIGN.md](../../docs/design/update-distribution.md#配布物の検証と公開) を参照する。
- `release-local.ps1` は vpk の最新安定版をグローバルツールとして導入する（ローカル実行ではそのPCのグローバル版も更新される）。導入は `DOTNET_CLI_HOME` などを作業先へ切り替える前に置く。切り替え後では `--global` の導入先が作業先に変わるため。

## リリースの実行

通常は GitHub Actions の `.github/workflows/release.yml`（Environment `release`）で公開する。main の commit に付けた軽量タグ `v<version>` の push で起動し（/vava がタグを push すると始まる。GitHub Release は作らず、Environment は版タグだけを許可し、`guard` job がタグ・commit・版を検査する）、`vigilia watch HEAD` で完了を確認する（REST枠を使わずGraphQLで取得し、同じ対象は全セッションでキャッシュ共有されるため複数セッションが同時に見てよい）。手動起動（`gh workflow run release.yml --ref v<version>`）は同じタグの再実行にだけ使い、`-f skip_upload=true` は配信せず署名済み成果物だけを Actions に残す。配信前に `test` job が `ci.yml` を呼んでビルドと非 Integration テストを通し、失敗したら `release` job（署名・配信）は動かない（`needs: test`）。Sigilune Action は `1llum1n4t1s/Sigilune@v1`（移動タグ）で使う。ワークフローは `scripts/release-local.ps1 -SkipCleanup` をランナーの一時領域を作業先にして実行するため、ビルド・公開前検証・配信の契約はローカル実行と同じ。署名は [Sigilune](https://github.com/1llum1n4t1s/Sigilune)（Certum SimplySign のクラウド鍵を signtool `/dlib` で使う CLI。SimplySign Desktop・手入力コード不要）が `scripts/Sigilune.Common.ps1` 経由で行い、Velopack には `--signTemplate "<sigilune> sign {{file}}"` を渡す。CI の資格情報は Environment `release` の Secrets（`SIGILUNE_EMAIL` / `SIGILUNE_TOTP_URI` / `CLOUDFLARE_API_TOKEN`）だけに置き、終了時に `sigilune logout` する。ci.yml は検証専用で Secrets を読まない。

ローカルで実行・再開する場合は、リポジトリルートで Sigilune のクラウドログインを事前確認し、成功した場合だけ実行する（`release-local.ps1` もビルド前に同じ確認を行う）。失敗時は `sigilune status` で登録を確認するよう案内し、ログインを自動再試行せず、署名を省略して続行しない。

```powershell
$sigilune = if ($env:SIGILUNE_EXE) { $env:SIGILUNE_EXE } else { Join-Path $env:USERPROFILE '.local\Sigilune\bin\sigilune.exe' }
& $sigilune login
if ($LASTEXITCODE -eq 0) { pwsh -NoProfile -File scripts/release-local.ps1 -SkipCleanup } else { throw 'Sigilune でクラウドにログインできなかったよ。sigilune status で登録を確認してから /vava を再実行してね' }
```
