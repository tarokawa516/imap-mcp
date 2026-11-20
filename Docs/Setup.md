# セットアップ

## Windowsアプリ

Windows 11 x64と.NET 10 SDKでビルドします。配布用のフォルダーは次のコマンドで作成できます。

```powershell
dotnet publish src/ImapMcp.Desktop -c Release --no-self-contained
```

出力は `src/ImapMcp.Desktop/bin/Release/net10.0-windows10.0.19041.0/win-x64/publish` です。配布先には.NET 10 Desktop Runtime x64が必要です。出力フォルダーを `mcp` サブフォルダーごと配置し、`ImapMcp.Desktop.exe` を起動します。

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

例のパスは実際のパスに置き換えてください。デスクトップ版ではMCPサーバーの設定からSTDIOを選び、同じ実行ファイルを指定できます。[CodexのMCP設定](https://learn.chatgpt.com/docs/extend/mcp?surface=cli)

アプリとMCPプロセスは、同じWindowsユーザーの同じ対話セッションで起動してください。通常のユーザー権限で両方を起動すれば、C#アプリの名前付きパイプを利用できます。

## Secure MCP Tunnel

1. [OpenAI公式リリース](https://github.com/openai/tunnel-client/releases/latest)からWindows用の `tunnel-client.exe` を入手します。
2. OpenAI Platformでトンネルを作成し、Responses APIを呼ぶPlatform組織に関連付けます。トンネルIDと、トンネルを利用できる実行用APIキーを用意します。[OpenAIの設定ガイド](https://developers.openai.com/api/docs/guides/secure-mcp-tunnels)
3. アプリの「設定…」から「Secure MCP Tunnel」を開き、バイナリの絶対パス、トンネルID、実行用APIキーを登録します。
4. メイン画面で「トンネル開始」を押します。「接続準備完了」はトンネルクライアントのローカル `/readyz` が成功した状態です。実際にMCPを呼び出し、APIから開通を確認します。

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

Responses APIから `mcp_approval_request` が返った場合はAPI側の承認を返すと呼び出しが進みます。Windowsでの移動承認は、呼び出しがPCに届いてから行われます。[Responses APIのMCP承認](https://developers.openai.com/api/docs/guides/tools-connectors-mcp)

トンネルの設定を変更した場合は、実行中のトンネルを停止して再度開始します。PCとアプリは利用中に起動しておく必要があります。同じトンネルIDから実行するクライアントは一つにしてください。

## 確認手順

1. `list_accounts` でアカウントIDを取得します。`list_mailboxes` でフォルダーを表示し、`search_messages` と `get_message` でメールを読み取ります。
2. テスト用メールを使い、検索結果のUIDとUIDVALIDITYを指定して `move_message` を呼び出します。承認までは要求が `pending` で、元のフォルダーにメールが残っていることを確認します。
3. Windows側で承認し、`get_write_request` で結果を確認します。次に1時間の移動許可を試し、メイン画面から許可を解除したあと、新しい移動要求が再び承認待ちになることを確認します。

## MIMEの回帰テスト

合成メールで、折り返した日本語ヘッダー、複数の本文形式、添付の除外、読み取り専用アクセスを検証します。

```powershell
dotnet run --project tests/ImapMcp.Tests
```

実メールで確認する場合は、登録済みの資格情報を使えるWindowsユーザーとして次を実行します。末尾には、プレーンテキストに含まれずHTMLにだけ現れる確認用の短い語句を指定できます。取得前後の既読フラグ、HTMLと抽出テキスト、一覧のSubjectとFromを確認します。資格情報とメール本文は出力しません。

```powershell
dotnet run --project tests/ImapMcp.Tests -- --live '<アカウントの表示名>' '<フォルダー>' <UID> <UIDVALIDITY> '<確認用の語句>'
```
