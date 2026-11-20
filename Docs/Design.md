# 構成と書き込み承認

`ImapMcp.Desktop` がWindows画面、資格情報、書き込み許可、MailKitによるIMAP操作を管理します。`ImapMcp.Server` は公式C# MCP SDKで標準入出力のMCPを提供し、Windowsユーザーとログオンセッションごとの名前付きパイプでデスクトップアプリに依頼を転送します。Codexと `tunnel-client` は同じMCP実行ファイルを別々に起動できます。どちらの経路でも許可の判定は同じデスクトップアプリが行います。

| ツール | 操作 |
| --- | --- |
| `list_accounts` | 表示名とアカウントIDを取得 |
| `list_mailboxes` | アカウントのフォルダー名を取得 |
| `search_messages` | フォルダー内を件名・差出人・本文で検索。UIDとUIDVALIDITYを取得 |
| `get_message` | UIDを指定して本文、プレーンテキスト、HTMLを取得。読み取り専用でフォルダーを開く |
| `move_message` | アカウント内の2つのフォルダー間でメールを1件移動 |
| `get_write_request` | 移動要求の状態を確認 |

## メールのヘッダーと本文

`search_messages` と `get_message` は元のSubject・Fromヘッダーを取得し、RFC 2047のencoded-word、折り返し、ISO-2022-JPやUTF-8を処理します。元の値を取得できない場合はIMAPのENVELOPEを使います。

| `get_message` の項目 | 内容 |
| --- | --- |
| `body` | 既存のテキスト項目。HTMLから読みやすいテキストを抽出できる場合はそれを優先し、取得できなければプレーンテキストを返す |
| `bodyText` | MIMEの `text/plain` パート。なければ `null` |
| `bodyHtml` | 転送エンコードとcharsetを復号した `text/html` のマークアップ。なければ `null` |
| `bodyType` | メール全体のMIMEタイプ。例は `multipart/alternative` |
| `truncated` | 本文を出力上限で切り詰めた、サイズ上限で取得を見送った、またはHTMLのテキスト変換が上限に達した場合に `true` |

本文は対応するMIMEパートのみを `BODY.PEEK` で取得します。添付やHTML内の外部画像は取得しません。各パートの取得上限は512,000バイト、出力上限は `body` と `bodyText` が各16,000 UTF-16コード単位、`bodyHtml` が96,000 UTF-16コード単位です。

HTMLからのテキスト抽出は、取得したHTMLパート全体を使って行います。`bodyHtml` だけが出力上限に達した場合も `truncated` は `true` になります。その場合は、要約用の `body` が上限内で全文を含むことがあります。

## 移動要求

- 許可がないときは要求を保留し、Windowsに通知します。トレイやメイン画面からも保留中の要求を確認できます。通知の表示設定やWindowsのフォーカス制御により、通知や承認ダイアログが前面に表示されないことがあります。
- 「今回だけ許可」は画面に表示された移動を実行します。「このアカウントで移動を1時間許可」はその移動を実行し、同じアカウント内の後続の移動にも適用します。許可はメモリに保持し、期限切れ、手動解除、アプリの終了、対象アカウントの設定変更で失効します。
- MCPクライアントは `pending` や `queued` を受け取った場合、要求を再送せず、返された `requestId` で状態を確認します。処理結果の状態には `moved`、`denied`、`expired`、`failed` があります。承認待ち要求は5分で失効します。
- 移動では両方のフォルダーを一つのIMAP接続で解決し、UIDVALIDITYを再確認します。サーバーに `MOVE` または `UIDPLUS` が必要です。通信が移動の途中で切れた場合は、再試行の前に両方のフォルダーを確認してください。

## 保存先

接続先、ユーザー名、トンネルID、実行ファイルのパスは `%LOCALAPPDATA%\ImapMcp\settings.json` に保存します。IMAPパスワードとトンネル実行用APIキーは、Windows資格情報マネージャーの汎用資格情報 `ImapMcp/imap/<ID>` と `ImapMcp/tunnel/runtime-key` に保存します。IMAPパスワードはMCPツールの結果に含めません。MCPツールが返した件名や本文は利用するモデルに渡ります。

名前付きパイプと資格情報のアクセス制御には、Windowsのユーザー権限を使います。書き込み承認の対象はこのアプリを経由したIMAP操作です。メールサーバー側のアカウント権限はメール管理者が設定します。
