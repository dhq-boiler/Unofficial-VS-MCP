# 別デスクトップで VS 2026 Community の Exp を使う

対話型 Windows セッションの PowerShell 7 で実行する。VS 2026 Community が `C:\Program Files\Microsoft Visual Studio\18\Community\Common7\IDE\devenv.exe` にあり、実験用プロファイル `Exp` の初回セットアップと VS-MCP のインストールが完了していることを前提とする。

```powershell
$vs = ./scripts/Start-IsolatedVs.ps1 -SolutionPath 'C:\Git\Sample\Sample.sln'
$vs | Format-List
```

このスクリプトが作成する `VsMcp-<32桁のGUID>` デスクトップと `/RootSuffix Exp` の両方を確認した場合だけ、拡張が XAML Live Preview ペインを非表示にする。VS が非表示状態を Exp のウィンドウレイアウトに保存する場合がある。通常デスクトップや XAML Hot Reload の設定には手を加えない。通常デスクトップの Exp で再表示したい場合は、デバッグ中に XAML Live Preview を開く。

`get_status` の `isolatedLivePreview` は対象外が `inactive`、監視中が `watching`、非表示に成功すると `hidden`。イベントを利用できない場合は `unavailable`、非表示に失敗した場合は `hideFailed`。ペインが存在しない場合は新規作成しない。

`Start-IsolatedVs.ps1` は `VsMcp-<GUID>` という Win32 デスクトップを作り、`/RootSuffix Exp /NoSplash` でそこに VS を起動する。現在の入力デスクトップを表示したまま処理する。起動前に実行中の `devenv.exe` を調べ、`Exp` を使用中のインスタンスがあれば中止する。同じスクリプトの同一セッション内での同時起動も拒否する。この確認と起動の間に外部から `Exp` を起動する場合は競合しうる。

起動後、`%LOCALAPPDATA%\VsMcp\server.<PID>.port` が対象ソリューションを報告すると、`ProcessId`、`StartTimeUtc`（UTC）、`DesktopName`、`McpUrl`、`StatePath` を返す。待機の既定値は120秒で、`-TimeoutSeconds` で変更できる。タイムアウト時はエラーに出る PID と状態ファイルのパスを使って終了を試せる。

```powershell
./scripts/Stop-IsolatedVs.ps1 -StatePath $vs.StatePath
```

終了スクリプトは起動時と同じ Windows セッションで実行する。PID、プロセスの開始時刻、セッション、実行ファイルパスを照合し、記録されたデスクトップ上でそのプロセスのメインウィンドウを1件に特定できた場合に `WM_CLOSE` を送る。終了を既定で15秒待機する。ウィンドウが準備中の場合、複数の候補がある場合、ダイアログが終了を妨げる場合は、エラーを返して状態ファイルを保持する。VS の通常の終了処理に従うため、未保存の変更があると確認ダイアログが出て待機がタイムアウトすることがある。

状態ファイルは `%LOCALAPPDATA%\VsMcp\isolated-vs` に保存される。終了後は不要になった JSON ファイルを削除できる。

## Debug Watchdog サンプルを操作する

1. リポジトリのルートで `$vs = ./scripts/Start-IsolatedVs.ps1 -SolutionPath (Resolve-Path ./samples/DebugWatchdog/DebugWatchdog.sln).Path` を実行する。
2. 接続先を `$vs.McpUrl` に固定する。stdio 接続ではプロキシに `--pid` と `$vs.ProcessId` を渡す。`get_status` でソリューションを照合し、`debug_start` を呼ぶ。
3. `computer_open` に `{"mode":"isolated"}` を渡し、`isolated` が true であることを確認する。以降の `computer_*` には返された `sessionId` を含める。
4. `computer_observe` に `screenshot: true` を指定する。画像種別が UIA layout の場合は要素配置の参考図であり、色や描画の検証には使えない。
5. `computer_act` に `action: "click"` と `automationId: "CheckResponse"` を渡す。`computer_wait` で変化を待ち、`computer_diff` の `changed` で `ResponseCount` の増加を確認する。
6. `computer_close`、`debug_stop` の順に呼び、上記の終了スクリプトで実験用 VS を閉じる。

2026年12月17日に VS 2026 Community で開始から終了まで確認した。対象は前面に出ず、応答回数が0回から1回に変化した。隔離環境での物理入力と対話モードの要求、セッション中の従来の入力ツール、失効したセッションへの要求は拒否された。別の試行で `TaskResult` を操作し、Watchdog の検知と復帰も確認した。通常デスクトップでの許可後の物理入力は未検証。
