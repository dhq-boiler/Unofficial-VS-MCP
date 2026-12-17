# 注文データで試すデバッガーイベント

1. .NET 8 SDK を用意し、Visual Studio 2026 で `DebuggerEvents.sln` を開きます。構成は `Debug` を選びます。
2. `Program.cs` の `// ブレークポイント` が付いた行に F9 でブレークポイントを設定し、F5 で開始します。例外設定は既定の状態を想定しています。
3. 1 件目は正常に処理され、2 件目でブレークポイントに到達します。［ローカル］で `orderNumber` が `ORD-1002`、`quantityText` が `three` であることを確認します。［出力］の［デバッグ］には両方の注文番号が表示されます。
4. F5 で続行すると未処理の `InvalidOperationException` で停止します。例外メッセージの注文番号は `ORD-1002`、`InnerException` は数量を整数に変換できなかったことを示す `FormatException` です。
5. Shift+F5 で終了し、注文データの `Quantity: "three"` を `Quantity: "3"` に変更します。もう一度 F5 で実行すると、コンソールに「全注文の処理が完了しました」と表示され、正常終了します。

## AI エージェントで実演する

VS-MCP の `debug` グループを有効にして、ソリューションを開いた状態で次のように依頼します。

> Program.cs の「ブレークポイント」の行で止めて、注文番号と数量を確認してください。続行後は例外を待ち、外側の例外と内部例外、発生位置から原因を説明してください。ソースはまだ変更しないでください。

| 順番 | ツール | 引数 |
|---|---|---|
| 1 | `breakpoint_set` | `file` に Program.cs の絶対パス、`line` に 23 を指定 |
| 2 | `debug_start` | `{}` |
| 3 | `debug_wait_for_event` | `{"events":["breakpoint"],"includeLocals":true}` |
| 4 | `debug_continue` | `{}` |
| 5 | `debug_wait_for_event` | `{"events":["exception"],"includeLocals":false,"includeSource":false,"includeDebugOutput":false}` |

手順 3 の `locals` で入力を確認し、手順 5 の `snapshot.exception.inner` と `snapshot.callstack` で原因と場所を特定します。さらに前後のソースやログを見たいときだけ、停止したまま `debug_exception_snapshot` を `{}` で呼びます。最初から詳細が必要なら手順 5 の引数を `{"events":["exception"]}` にします。

待機は実行を再開しません。`timedOut` が `true` なら `debug_get_mode` で状態を確認してください。例外設定でスロー時に停止する場合は、処理済みの `FormatException` で先に止まることがあります。停止理由を確認し、必要に応じて続行します。

調査後は `debug_stop`、手順 1 と同じ引数で `breakpoint_remove` を呼び、上記の数量を直して再実行します。`debug_wait_for_event` に `{"events":["process_exit","session_end"]}` を渡すとセッションの終了を確認できます。終了通知だけでは成功かどうかを判定できないため、出力も確認してください。

## 注文番号から関連ログを探す

手順 3 で注文番号を確認したら、手順 5 に次の引数を使うと、例外と一緒に関連ログを受け取れます。

```json
{
  "events": ["exception"],
  "includeLocals": false,
  "includeSource": false,
  "debugOutputPattern": "ORD-1002",
  "contextLines": 1
}
```

`debug_exception_snapshot` で同じ検索をする場合は `events` と `includeLocals` を省きます。両ツールの検索対象はデバッグ出力の末尾 8,192 文字です。古いログを探す場合は `output_read` を使います。

1. `{"pane":"Debug","pattern":"数量エラー"}` で該当する注文番号を探します。
2. `{"pane":"Debug","pattern":"ORD-1002","contextLines":1}` で前後の行をまとめて取得します。

検索は大文字と小文字を区別しない正規表現です。前後の行数は 0～20 で、重なる範囲は一度だけ表示します。離れた範囲は前後行を指定した場合に `--` で区切ります。

例外停止の通知がデバッグ出力の更新より先に届くことがあります。注文番号が一致しても「数量エラー」の行まで届いたとは限りません。必要な行がない場合は、停止したまま少し待って `output_read` で再検索してください。計測スクリプトは 150 ミリ秒間隔で最大 3 回まで再検索し、追加回数を `ExtraLogReads` に記録します。再検索も計測に含みます。

## 3 方式を比較する

修正前のサンプルを Debug 構成で開き、23 行目のブレークポイントだけを有効にしてデバッグを終了します。PowerShell 7 でこのフォルダーから実行してください。下の PID は対象の Visual Studio のものに置き換えます。

```powershell
./Measure-DebuggerEvents.ps1 -VsPid 12345
```

既存の停止確認、イベント待機の既定設定、関連ログ付きのイベント待機を順序を入れ替えて各 3 回実行します。注文番号・数量・例外型・内部例外型・発生位置が一致するか確認し、起動から診断結果取得までの時間、ツール呼び出し数、JSON-RPC 応答本文の合計バイト数を返します。ビルドと初回起動の影響があるため、同じ構成で一度実行してから比較してください。
