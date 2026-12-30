# MuseWorkgate

Windows 11 x64向けの、本人の確認を挟むJSONレビューアです。設定ファイルの構文を調べたり、変更案と見比べたりできます。選んだファイルには書き込みません。

> **0.1.0-alpha.1 はソース版です。** 一般向けインストーラーは未配信です。以前の常駐版とは互換性がありません。サービスや自動起動を登録せず、コマンド実行、ファイル書き込み、マイコン操作には対応しません。

![サンプルの初期画面](docs/review_preview/desktop.png)

## 手元で試す

Windows 11 x64と [公式 .NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) を用意します。SDKは `global.json` で指定しています。ソースを展開し、リポジトリ直下で実行してください。

```powershell
dotnet restore MuseWorkgate.slnx --locked-mode
dotnet run --project Desktop -c Release --no-restore
```

1. 起動時は「外部受付・停止中」です。Tailscaleなしで試せます。
2. 「構文を検査」で「拒否」を選び、結果に拒否と表示されることを確認します。
3. 「変更をプレビュー」で内容を確認し、「今回だけ許可」を選びます。サンプルでは追加・変更・削除が各1件です。
4. 自分のファイルは「ファイルを選ぶ」で登録します。編集した場合は選び直してください。

比較は最上位のキー単位です。入れ子の変更は親の変更1件に数えます。配列の順序を区別します。対象は固定ドライブ上のUTF-8（BOMなし）、最大1 MiB、深さ64のJSONです。重複キーは拒否します。位置は1始まりの行とUTF-8バイト単位です。

## 任意の接続

[外部受付と停止の手順](docs/review_preview/usage.md) を参照してください。依頼側が選べるのは構文検査と変更プレビューだけです。対象を決めるのは所有者です。受付を開始した場合も毎回ローカルでの承認が必要です。

## ビルドと検証

```powershell
dotnet build MuseWorkgate.slnx -c Release --no-restore
dotnet run --project Tests -c Release --no-build
```

Windows SDK（MakeAppx）とPowerShell 7.2以上がある場合、`./eng/package.ps1` で検証用MSIXを作成し、再展開したファイルを照合できます。出力先は `.artifacts` です。テスト用の未署名パッケージを配布または信頼登録しないでください。

- [セキュリティと既知の制約](SECURITY.md)
- [開発への参加](CONTRIBUTING.md) ／ [変更履歴](CHANGELOG.md)
- [MIT License](LICENSE) ／ [第三者の権利表記](THIRD_PARTY_NOTICES.md)

初期構築は2026年12月30日 15時56分（日本時間）。Codexとmake_projectスキルを利用しました。生成AIを用いた変更も同じレビューとテストを経て取り込みます。
