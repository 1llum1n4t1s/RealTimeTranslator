# 正規の restore・build・test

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

## lockfile の不変条件

3つの `packages.lock.json` は `net11.0-windows10.0.20348/win-x64` ターゲットを保持する。RID なしの暗黙 restore はこのセクションを除去し、CI の locked restore / publish を `NU1004` で失敗させる。

- NuGet 参照を変更したら、上記の `restore -r win-x64 --force-evaluate` で3つの lockfile を同時に更新する。
- 以後の build / test / run / publish は `--no-restore` を使う。
- lockfile を含む変更の終了前に、次を実行して3ファイルすべてに RID があることを確認する。

```powershell
rg -n --fixed-strings '"net11.0-windows10.0.20348/win-x64"' src -g packages.lock.json
```
