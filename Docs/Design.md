# 構成と書き込み承認

`ImapMcp.Desktop` がWindows画面、資格情報、書き込み許可、MailKitによるIMAP操作を管理します。`ImapMcp.Server` は公式C# MCP SDKで標準入出力のMCPを提供し、Windowsユーザーとログオンセッションごとの名前付きパイプでデスクトップアプリに依頼を転送します。Codexと `tunnel-client` は同じMCP実行ファイルを別々に起動できます。どちらの経路でも許可の判定は同じデスクトップアプリが行います。

| ツール | 操作 |
| --- | --- |
| `list_accounts` | 表示名とアカウントIDを取得 |
| `list_mailboxes` | アカウントのフォルダー名を取得 |
| `search_messages` | フォルダー内を件名・差出人・本文やフラグで検索。UID、UIDVALIDITY、既読・スターの状態を取得 |
| `get_message` | UIDを指定して本文、プレーンテキスト、HTML、既読・スターの状態を取得 |
| `move_message` | アカウント内の2つのフォルダー間でメールを1件移動 |
| `set_message_read` | `isRead: true` で既読、`isRead: false` で未読にする |
| `set_message_flagged` | `isFlagged: true` でスターを付け、`isFlagged: false` で外す |
| `get_write_request` | 書き込み要求の状態を確認 |

## メールのヘッダーと本文

`search_messages` と `get_message` は元のSubject・Fromヘッダーを取得し、RFC 2047のencoded-word、折り返し、ISO-2022-JPやUTF-8を処理します。元の値を取得できない場合はIMAPのENVELOPEを使います。

どちらも `isRead`（IMAPの `\Seen`）と `isFlagged`（`\Flagged`）を真偽値で返します。`search_messages` では、たとえば `isRead: false` を渡すと、件数上限を適用する前に未読メールだけを検索します。両方のフラグを指定した場合は両方に一致するメールを検索します。

`search_messages` の `matched` は上限適用前の一致件数です。上限は既定で20件で、指定値は1〜50件に収めます。一致したUIDの大きい方から取得対象を選び、`messages` はUID降順で返します。IMAPサーバーにはUID昇順で取得を依頼します。降順のUID範囲を渡すと、一部のサーバーでその範囲のメールが欠落するためです。

| `get_message` の項目 | 内容 |
| --- | --- |
| `body` | 既存のテキスト項目。HTMLから読みやすいテキストを抽出できる場合はそれを優先し、取得できなければプレーンテキストを返す |
| `bodyText` | MIMEの `text/plain` パート。なければ `null` |
| `bodyHtml` | 転送エンコードとcharsetを復号した `text/html` のマークアップ。なければ `null` |
| `bodyType` | メール全体のMIMEタイプ。例は `multipart/alternative` |
| `truncated` | 本文を出力上限で切り詰めた、サイズ上限で取得を見送った、またはHTMLのテキスト変換が上限に達した場合に `true` |

本文は対応するMIMEパートのみを `BODY.PEEK` で取得します。添付やHTML内の外部画像は取得しません。各パートの取得上限は512,000バイト、出力上限は `body` と `bodyText` が各16,000 UTF-16コード単位、`bodyHtml` が96,000 UTF-16コード単位です。

HTMLからのテキスト抽出は、取得したHTMLパート全体を使って行います。`bodyHtml` だけが出力上限に達した場合も `truncated` は `true` になります。その場合は、要約用の `body` が上限内で全文を含むことがあります。

## 書き込み要求

- 許可がないときは要求を保留し、Windowsに通知します。トレイやメイン画面からも保留中の要求を確認できます。通知の表示設定やWindowsのフォーカス制御により、通知や承認ダイアログが前面に表示されないことがあります。
- 「今回だけ許可」は画面に表示された操作を実行します。既読・スターの変更は要求ごとに承認します。「このアカウントで移動を1時間許可」は同じアカウント内の後続の移動にも適用します。許可はメモリに保持し、期限切れ、手動解除、アプリの終了、対象アカウントの設定変更で失効します。
- MCPクライアントは `pending`、`queued`、`executing` の間、返された `requestId` を `get_write_request` に渡して状態を確認します。成功時は移動が `moved`、フラグ変更が `updated` になります。その他の処理結果は `denied`、`expired`、`failed` です。承認待ち要求は5分で失効します。
- 移動では両方のフォルダーを一つのIMAP接続で解決し、UIDVALIDITYを再確認します。サーバーに `MOVE` または `UIDPLUS` が必要です。通信が移動の途中で切れた場合は、再試行の前に両方のフォルダーを確認してください。
- フラグ変更には、`list_accounts` で得た `accountId` と、`search_messages` が返す `folder`、`uid`、`uidValidity` を指定します。実行時にUIDVALIDITYを検証し、指定されたフラグだけを追加または削除します。変更後にIMAPから再取得した両フラグは、成功した要求の `data.result.isRead` と `data.result.isFlagged` で確認できます。

## 保存先

接続先、ユーザー名、トンネルID、実行ファイルのパスは `%LOCALAPPDATA%\ImapMcp\settings.json` に保存します。IMAPパスワードとトンネル実行用APIキーは、Windows資格情報マネージャーの汎用資格情報 `ImapMcp/imap/<ID>` と `ImapMcp/tunnel/runtime-key` に保存します。IMAPパスワードはMCPツールの結果に含めません。MCPツールが返した件名や本文は利用するモデルに渡ります。

名前付きパイプと資格情報のアクセス制御には、Windowsのユーザー権限を使います。書き込み承認の対象はこのアプリを経由したIMAP操作です。メールサーバー側のアカウント権限はメール管理者が設定します。
