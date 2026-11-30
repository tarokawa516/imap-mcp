# セットアップ

## Windowsアプリ

Windows 11 x64と.NET 10 SDKでビルドします。配布用のフォルダーは次のコマンドで作成できます。

```powershell
dotnet publish src/ImapMcp.Desktop -c Release --no-self-contained
```

出力は `src/ImapMcp.Desktop/bin/Release/net10.0-windows10.0.19041.0/win-x64/publish` です。配布先には.NET 10 Desktop Runtime x64が必要です。出力フォルダーを `mcp` サブフォルダーごと配置し、`ImapMcp.Desktop.exe` を起動します。

### Windowsサインイン後の起動と更新

Windowsにサインインしたら、普段のユーザー権限でワークスペースの共通スクリプト `start-services.ps1` を実行します。このスクリプトはリポジトリの一つ上のフォルダーにあり、`bin\installed\ImapMcp.Desktop.exe` を `--startup` 付きで起動します。アプリは通知領域に常駐し、設定済みのSecure MCP Tunnelを開始します。メイン画面は通知領域のアイコンから開けます。

ImapMcpだけ起動する場合は、リポジトリのルートで `& ..\start-services.ps1 -ImapMcpOnly` を実行します。共通スクリプトを使わない環境では、配布先の `ImapMcp.Desktop.exe` に `--startup` を渡すと同じ起動方式になります。

更新時は、リポジトリのルートで新しい配布物を別フォルダーにビルドします。

```powershell
$stamp = Get-Date -Format 'yyyyMMdd-HHmmssfff'
$installed = Join-Path $PWD 'bin\installed'
$staged = Join-Path $PWD "bin\staged-$stamp"
$previous = Join-Path $PWD "bin\previous-$stamp"
dotnet publish src/ImapMcp.Desktop -c Release --no-self-contained --output $staged -m:1 -nr:false
if ($LASTEXITCODE -ne 0) { throw 'ImapMcpのビルドに失敗しました。' }
foreach ($file in 'ImapMcp.Desktop.exe', 'mcp\ImapMcp.Server.exe') {
    if (-not (Test-Path -LiteralPath (Join-Path $staged $file) -PathType Leaf)) {
        throw "配布ファイルが見つかりません ($file)"
    }
}
```

通知領域のImapMcpメニューで「終了」を選び、アプリとトンネルを停止します。配布先のMCPサーバーをローカルクライアントから使っている場合は、その接続も終了します。同じPowerShellで配布フォルダーを切り替え、ImapMcpだけを起動します。

```powershell
if (Test-Path -LiteralPath $installed) {
    Move-Item -LiteralPath $installed -Destination $previous -ErrorAction Stop
}
try {
    Move-Item -LiteralPath $staged -Destination $installed -ErrorAction Stop
} catch {
    if (Test-Path -LiteralPath $previous) {
        Move-Item -LiteralPath $previous -Destination $installed -ErrorAction Stop
    }
    throw
}
& ..\start-services.ps1 -ImapMcpOnly
```

メイン画面で「ローカルMCP  受付中」と「トンネル  接続準備完了」を確認し、Chatなど実際に使うクライアントから下記の[読み取り確認](#確認手順)を行います。アカウント設定は `%LOCALAPPDATA%\ImapMcp` にあり、パスワードとトンネル用APIキーはWindows資格情報マネージャーにあります。

前の版に戻す場合は、アプリとローカルMCP接続を終了し、`bin\installed` を別名に移します。退避した `bin\previous-…` を `bin\installed` に戻し、`-ImapMcpOnly` で起動して同じ手順で確認します。

## IMAPアカウント

1. 「設定…」の「IMAPアカウント」で「新規」を選びます。
2. 表示名、IMAPサーバーのホスト名、ポート、ユーザー名、パスワードを入力します。ポートの既定値は993です。認証方式はTLS内でのユーザー名・パスワード認証です。プロバイダーがアプリパスワードを指定している場合はそれを入力します。
3. 「接続テスト」でTLS接続、認証、受信トレイの読み取り専用オープンを確認します。「アカウントを保存」で登録します。
4. 別のアカウントも同じ手順で登録できます。既存アカウントの編集でパスワード欄を空欄にすると保存済みの値を使います。

## ローカルのCodex

アプリを起動し、ビルドまたは配布フォルダー内の `mcp\ImapMcp.Server.exe` をCodexのMCPサーバーに追加します。たとえば、CLIの場合は次のように登録します。

```powershell
codex mcp add imap -- 'C:\Apps\ImapMcp\mcp\ImapMcp.Server.exe'
```

例のパスは実際のパスに置き換えてください。共通スクリプトを使う構成では、リポジトリ内の `bin\installed\mcp\ImapMcp.Server.exe` の絶対パスを指定します。デスクトップ版ではMCPサーバーの設定からSTDIOを選び、同じ実行ファイルを指定できます。 [CodexのMCP設定](https://learn.chatgpt.com/docs/extend/mcp?surface=cli)

アプリとMCPプロセスは、同じWindowsユーザーの同じ対話セッションで起動してください。通常のユーザー権限で両方を起動すれば、C#アプリの名前付きパイプを利用できます。

## Secure MCP Tunnel

1. [OpenAI公式リリース](https://github.com/openai/tunnel-client/releases/latest)からWindows用の `tunnel-client.exe` を入手します。
2. OpenAI Platformでトンネルを作成し、Responses APIを呼ぶPlatform組織に関連付けます。トンネルIDと、トンネルを利用できる実行用APIキーを用意します。[OpenAIの設定ガイド](https://developers.openai.com/api/docs/guides/secure-mcp-tunnels)
3. アプリの「設定…」から「Secure MCP Tunnel」を開き、バイナリの絶対パス、トンネルID、実行用APIキーを登録します。
4. 通常起動した場合はメイン画面で「トンネル開始」を押します。`--startup` を付けた場合はアプリが起動時に開始します。「接続準備完了」を確認したら、実際に使うクライアントからMCPツールを呼び出します。

`POST /v1/responses` に次の例を送信します。トンネルIDは実際の値に置き換え、AuthorizationヘッダーにはResponses APIを呼ぶクライアント側のAPIキーを使います。

```json
{
  "model": "gpt-6.2-sol",
  "input": "list_accounts を呼び出してアカウント一覧を取得してください。",
  "tools": [
    {
      "type": "mcp",
      "server_label": "imap",
      "tunnel_id": "tunnel_0123456789abcdef0123456789abcdef",
      "allowed_tools": ["list_accounts"]
    }
  ]
}
```

Responses APIから `mcp_approval_request` が返った場合はAPI側の承認を返すと呼び出しが進みます。Windowsでの書き込み承認は、呼び出しがPCに届いてから行われます。 [Responses APIのMCP承認](https://developers.openai.com/api/docs/guides/tools-connectors-mcp)

トンネルの設定を変更した場合は、実行中のトンネルを停止して再度開始します。PCとアプリは利用中に起動しておく必要があります。同じトンネルIDから実行するクライアントは一つにしてください。

## 確認手順

1. `list_accounts` でアカウントIDを取得します。`list_mailboxes` でフォルダー名を確認します。
2. 未読があるフォルダーで `search_messages` に `isRead: false` と複数件の上限を指定します。検索条件に合う件数が `data.matched` に入り、上限までのメールが `data.messages` に返ることを確認します。
3. 一覧からメールを一つ選び、`folder`、`uid`、`uidValidity` を使って `get_message` で本文を読み取ります。未読検索を再実行し、同じメールが引き続き未読で表示されることを確認します。

書き込み承認も確認する場合は、テスト用メールで `move_message`、`set_message_read` または `set_message_flagged` を呼び出します。Windowsでの承認までは要求が `pending` になり、承認後は `get_write_request` で移動なら `moved`、既読・スターの変更なら `updated` を確認できます。1時間の移動許可を確認する場合は、許可を解除した後の移動要求が再び `pending` になることも確認します。

## 回帰テスト

合成メールで日本語ヘッダーと本文の復号、添付の除外、読み取り専用アクセス、検索結果の件数とUID順、既読・スターの変更と書き込み承認を検証します。

```powershell
dotnet run --project tests/ImapMcp.Tests
```

実メールで確認する場合は、登録済みの資格情報を使えるWindowsユーザーとして次を実行します。フォルダー名、UID、UIDVALIDITYは検索結果で置き換えます。末尾には、プレーンテキストに含まれずHTMLにだけ現れる確認用の短い語句を指定できます。取得前後の既読フラグ、HTMLと抽出テキスト、一覧のSubjectとFromを確認します。資格情報とメール本文は出力しません。

```powershell
dotnet run --project tests/ImapMcp.Tests -- --live '<アカウントの表示名>' 'INBOX' 1234 42 '<確認用の語句>'
```
