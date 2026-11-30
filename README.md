# ImapMcp

Windows PC上で動くIMAP用MCPサーバーです。C#のWinFormsアプリでアカウント、稼働状態、書き込み承認を管理します。CodexなどのローカルMCPクライアントから標準入出力で使えます。OpenAI Platformから接続する場合は Secure MCP Tunnel を利用できます。

- 複数のIMAPアカウントで、フォルダー一覧、既読・スターでの絞り込みを含むメール検索、本文取得ができます。
- 同一アカウント内でのメール移動と、既読・スターの変更はWindows側で承認します。移動は対象アカウントに限って1時間の許可も設定できます。
- IMAPは接続開始時からTLSを使用します。IMAPパスワードとトンネル実行用APIキーはWindows資格情報マネージャーに保存します。

## 起動

Windows x64と.NET 10 SDKが必要です。PowerShellでリポジトリのルートから実行します。

```powershell
dotnet build ImapMcp.slnx
dotnet run --project src/ImapMcp.Desktop --no-build
```

設定画面でIMAPアカウントを登録し、接続テストを実行してください。メイン画面を閉じるとタスクトレイに戻ります。終了するときはトレイメニューの「終了」を選びます。

配布版の起動、Secure MCP Tunnelの自動開始、更新手順は[セットアップ](Docs/Setup.md#windowsサインイン後の起動と更新)を参照してください。

## ドキュメント

- [セットアップと接続確認](Docs/Setup.md)
- [構成と書き込み承認](Docs/Design.md)
