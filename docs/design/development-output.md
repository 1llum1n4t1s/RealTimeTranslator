# 開発出力の境界

## 開発出力の境界

ローカル専用の `Directory.Build.local.props` が作業ルートを指定し、`Directory.Build.props` が作業別ディレクトリへビルド・中間生成物・テスト結果・パッケージキャッシュを振り分けます。製品利用者の AppData 保存先と OS 全体の一時ディレクトリは変更しません。CI と他の checkout ではローカル専用設定なしで従来の出力先を利用できます。

MSBuild の初期 target より前に logger や response file が扱われるため、`scripts/Dev.ps1` が子プロセスの環境と引数を先に検査し、`Directory.Build.targets` が評価後の実効出力先を検査します。両者は `scripts/DevelopmentOutput.ps1` のパス検証を使い、リンク経由の逸脱を拒否します。この checkout では専用設定がなくても既定出力へ戻さず失敗させます。実行コマンドとこの PC の保存先は [AGENTS.md](../../docs/agents/build-and-test.md#正規の-restorebuildtest) を参照してください。
