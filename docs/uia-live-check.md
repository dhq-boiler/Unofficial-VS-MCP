# UI Automation の実機確認（2026年12月17日）

VS 2026 Community 18.0 Exp の別 Win32 デスクトップで、共通化後の Release DLL と DebugWatchdog の Debug ビルドを使用。サンプルの一時コピーに TextBox と入力値を表示する TextBlock、PasswordBox、同一 AutomationId のボタン2個を追加。通常の VS には接続せず、物理入力は送らなかった。

**中断理由**　操作中に利用者からマウスカーソルの遅れの申告があり、デバッグと隔離 VS を停止した。終了時の computer_close はセッション失効を返した。途中の操作は集計していない。Exp の DLL 2個とツール定義キャッシュは退避時のハッシュと一致。前後比較や追加負荷試験は行っていない。

## 確認した動作

- ui_invoke と ui_click 各2回、computer_act の click 4回で、毎回カウンターが1ずつ増えた。
- ui_set_value と automationId 付き ui_send_keys 各2回、computer_act の setValue 3回で、それぞれ異なる日本語文字列が結果表示に反映された。
- Computer Use は重複 ID、パスワード欄、Invoke 非対応要素、隔離モードの物理クリックを拒否。セッション中の ui_invoke も拒否され、カウンターは0のままだった。

## 取得できた区間

22時25分08秒から約42秒間（日本時間）。通常の入力デスクトップには切り替え操作を行わず、対象 PID に固定したローカル HTTP MCP で逐次実行した。最初の動作確認でカウンターの時刻部分を含めて比較していたため、時刻を除外し現在値から計測を開始。予定した反復を中断したので、準備運転12件を含む完了15件の参考値。各操作の直後に ui_find_elements で表示内容を照合した。応答時間はクライアントの HTTP 呼び出し開始から応答の取得までで、描画完了時刻ではない。

| 観測項目 | 件数 | 中央値 | 最大 |
| --- | ---: | ---: | ---: |
| 操作要求 | 15 | 2,092.90 ms | 2,139.77 ms |
| 照合用の読み取り要求 | 15 | 194.67 ms | 268.88 ms |
| 操作開始から照合用の応答取得まで | 15 | 2,300.62 ms | 2,365.10 ms |
| VS メインウィンドウの WM_NULL | 2,452 | 0.14 ms | 14.69 ms |
| 独立スレッドの Sleep(16) | 2,496 | 16.49 ms | 19.07 ms |

操作要求の最短は2,076.19 ms。waitMs は指定していない。VS の応答計測は開始時の待機約4秒も含み、エラー0件。計測には [既存の測定コード](../scripts/Measure-VsResponsiveness.ps1) の WindowTiming を使用した。

**判断の限界**　操作要求に共通する約2秒の内訳は不明。VS のメッセージ応答だけでは、カーソル遅延や CPU の割り込み処理（ISR・DPC）の有無を判定できない。入力イベント、割り込み、GPU、描画のトレースは未取得。再検証する場合は利用者の作業を妨げない時間帯に単発操作で区間を切り分ける。

## 約2秒の待ちの静的調査（2026年12月17日）

**結論**　一部のクリックでは約2秒の大半がアプリのイベント処理開始までに経過している。UIA 操作の共通化前にも発生した。どの呼び出しで待ったかは未特定。再起動、実機操作、追加の負荷試験は行っていない。

### 時刻から分かること

- 計測開始の 22:25:08.3187 に CSV の StartMs 32,730.1163 ms を加えると、computer.click の開始は 22:25:41.0488。画面に出た時刻は 22:25:43。[クリックハンドラー](../samples/DebugWatchdog/MainWindow.xaml.cs#L106) は DateTime.Now を秒単位で表示するため、時計のずれが無視できる前提でハンドラー内の時刻取得は開始から少なくとも約 1,951 ms 後。要求時間 2,093.66 ms の大半に相当する。全8クリックでこの下限が 1,113 ms 以上。値変更には同様の時刻がない。
- 共通化前のローカル debug.log では、21:32:47.076 から 21:32:49.171 まで computer_act のハンドラーを待ち、HTTP 書き込み完了は 21:32:49.173。別の成功例もハンドラー待ち 2,065 ms。過去の別試行であり、今回の区間別の実測値ではない。

### 待機箇所の候補

1. [従来の入力](../src/VsMcp.Extension/Tools/UiTools.Input.cs#L126) と [Computer Use](../src/VsMcp.Extension/Tools/UiTools.Computer.cs#L310) は FromHandle の後に対象ウィンドウ配下を FindFirst / FindAll で照合する。[読み取り](../src/VsMcp.Extension/Tools/UiTools.cs#L1053) は RootElement から対象プロセスのトップレベルを絞り、配下を別の方法でたどる。読み取り時間を引いても操作自体の時間にはならない。
2. [共通の実行処理](../src/VsMcp.Extension/Tools/UiTools.Actions.cs) は TryGetCurrentPattern、対象再確認、Invoke / SetValue の順。ローカルの .NET Framework UIAutomationClient ではパターン取得と実行はそれぞれネイティブ UIA に入る。SetValue は内部でも有効状態と読み取り専用を検査する。クリックにはこの検査がない。
3. WPF 8.0.34 の参照実装では両プロバイダーが ElementUtil.Invoke を介してアプリの Dispatcher に処理を渡す。上限は3分。ボタンはさらに Input 優先度でクリックをキューに積む。待ちが UIA 内かアプリの処理待ちかは分からない。
4. [Windows UIA の ConnectionTimeout](https://learn.microsoft.com/en-us/windows/win32/api/uiautomationclient/nf-uiautomationclient-iuiautomation2-get_connectiontimeout) は既定2秒。要素取得の応答上限であり、今回の .NET Framework 経路でこの上限に達した記録はない。時間の一致だけで原因と判断しない。

従来入力の waitMs は省略時0。Computer Use の 2,000 ms 条件は画像取得の頻度制限。入力ゲートは即時判定。UIA の30秒と通常のルーターの60秒は処理完了で先に抜ける。いずれも成功時の固定2秒待ちを説明しない。

**次の切り分け**　実機での再調査時には単発の要求に限り、対象解決、STA 開始、FromHandle、要素検索、パターン取得、対象再確認、実行、応答の各境界を単調時計で記録する。入力値は記録しない。常駐計測、タイムアウト短縮、安全確認の省略、自動再送は行わない。カーソル遅延との因果関係は別途検証が必要。

## 単発の区間計測（2026年12月17日）

**約2秒を費やしたのは [InvokePattern.Invoke()](../src/VsMcp.Extension/Tools/UiTools.Actions.cs#L14) の呼び出しだった。** 要素検索は 130.51 ms、操作直前の対象確認は 0.008 ms。実行呼び出しがハンドラー時間の 92.33% を占めた。

VS 2026 Community Exp の隔離デスクトップで前回の WPF 一時コピーを使用。拡張の一時コピーと WPF のイベントハンドラーに Stopwatch.GetTimestamp() を追加し、同じ PC の単調時計で照合した（10,000,000 ticks/s）。ボタンの有効化を確認後、CheckResponse に ui_invoke を1回だけ送信。ui_find_elements でカウンター1回を確認した。連続操作・物理入力・常時監視は行っていない。終了後に Exp の DLL 2個とツール定義キャッシュを復元し、ハッシュを確認した。

| 区間 | 所要時間 (ms) |
| --- | ---: |
| クライアントの HTTP 呼び出し開始からハンドラー入口 | 80.5603 |
| ハンドラー入口から VS の UI スレッド到着 | 4.9729 |
| 対象 PID と HWND の解決 | 1.4727 |
| 解決後の確認から STA 到着 | 6.7481 |
| STA 到着から FromHandle 直前 | 8.5427 |
| FromHandle | 9.5512 |
| 検索条件の準備 | 0.0151 |
| FindFirst | 130.5106 |
| パターン取得前の処理 | 0.9424 |
| TryGetCurrentPattern | 1.8304 |
| target.Check | 0.0077 |
| InvokePattern.Invoke | 2,018.4698 |
| Invoke 復帰からハンドラーの最終記録 | 3.0331 |
| 最終記録からクライアントの応答取得 | 86.9046 |

ハンドラー区間 2,186.0967 ms、HTTP 呼び出し全体 2,353.5616 ms。WPF のクリック処理内の時刻は Invoke 復帰の 3.6778 ms 後。クリック後の表示更新を待って約2秒経過したという説明には合わない。

この結果は ui_invoke 1件に限る。UIA 内部の通信と WPF 側の処理待ちの内訳、タイムアウトの発生、SetValue や Computer Use でも同一原因か、カーソル遅延との関連は未確定。次に切り分けるなら WPF の IInvokeProvider.Invoke 到達・復帰時刻を取得する。

## WPF プロバイダー側の単発計測（2026年12月17日）

**今回の Invoke の 99.35% は、WPF の該当 Dispatcher 操作の投稿通知までに経過した。** キューに入った後の実行待ちとボタン処理の合計では、約2秒を説明できない。

前回の計測用拡張と、実演アプリの一時コピーを VS 2026 Community Exp の隔離デスクトップで使用。CheckResponse だけを Button 派生型に差し替えた。ButtonAutomationPeer.GetPattern が返した標準 IInvokeProvider をラップし、標準実装を1回呼び出した。DispatcherHooks でプロバイダー入口時に実行中だった Send 優先度の DispatcherOperation と同一のオブジェクトを照合した。拡張とアプリは同じ PC の Stopwatch.GetTimestamp() を使い、両方の周波数は 10,000,000 ticks/s。ui_invoke は1回。ui_find_elements でプロバイダー呼び出しとクリックが各1回だったことを確認した。

| 区間 | 所要時間 (ms) |
| --- | ---: |
| 拡張の Invoke 直前 → WPF の該当操作の OperationPosted 通知 | 2,008.7508 |
| OperationPosted → OperationStarted | 11.6388 |
| OperationStarted → IInvokeProvider.Invoke 入口 | 0.5079 |
| IInvokeProvider.Invoke 入口 → 標準実装から復帰 | 0.6994 |
| 標準実装から復帰 → 拡張の Invoke 復帰 | 0.2110 |
| **拡張の Invoke 全体** | **2,021.8079** |

クリックハンドラー入口の記録は拡張の Invoke 復帰から 0.3666 ms 後。HTTP 全体は 2,358.3741 ms。物理入力を送らず、終了後に Exp の DLL 2個とツール定義キャッシュのハッシュ一致を確認した。計測コードは一時コピーのみ。

OperationPosted は Dispatcher の通知であり、プロセス境界を越えた瞬間ではない。投稿通知前の約2秒には、クライアント側の UIA、プロセス間通信、WPF 側の投稿前処理も含まれうる。タイムアウトや CPU 割り込みを示す証拠はない。次に調べる場合は、UIA の要求送信と対象プロセスでの受信を識別できるトレースが利用可能かを先に確認する。値変更と Computer Use は今回の測定対象外。

## ETW による UIA 通信の追跡可否（2026年12月17日）

**この PC では追跡可能。** 非昇格の現在のユーザー（Performance Log Users 所属）で Microsoft-Windows-UIAutomationCore（820A42D8-38C4-465D-B64E-D7D56EA1D612）を有効にした。VS は起動せず、検証用のクライアントと非表示の WPF ウィンドウだけを [PID フィルター](https://learn.microsoft.com/en-us/windows/win32/desktop/api/evntprov/ns-evntprov-event_filter_descriptor) に指定。レベルは Informational、キーワードは PerfInstrumentation と UiaConnectionTimeout の論理和 0x11000。診断チャネルの常時有効化や物理入力は行っていない。検証セッションは停止済み。

HWND を作っただけではクライアント側のイベント 517/518 しか得られなかった。HwndSource.RootVisual に WPF ボタンを設定し、対象側の AutomationPeer が返す名前、FrameworkId=WPF、InvokePattern 対応を読み取った。クリックは実行していない。後者の UIA イベントは230件で対象外 PID は0件。13要求で以下の10イベントがすべて揃った。オブジェクト解放など、同じ対応関係にならない要求もある。

| ID | 区間・意味 |
| --- | --- |
| 509 / 510 | クライアント呼び出しの開始・終了。MethodName と RequestId を照合 |
| 521 / 522 | プロバイダーへのディスパッチ開始・終了 |
| 544 → 545 | クライアントの要求書き込み → 対象側の受信 |
| 523 / 524 | 対象側の要求処理開始・終了 |
| 546 → 547 | 対象側の応答書き込み → クライアントの受信 |

例として RequestId 113 は UiaNode_GetPatternProvider。PID 12484 と 60724 の組で 509 → 521 → 544 → 545 → 523 → 524 → 546 → 547 → 522 → 510 を確認。544 の RequestTimeout は 60000。701（ClientConnectionTimeout）の記録はなかった。これはパターン取得であり、Invoke 実行のタイムアウト値や待ち時間は判断できない。

併せて 517/518（プロバイダー呼び出し）、525/526（コンテキスト変更）、531/534/535（接続状態など）、701 を選択した。517/518 と 701 には RequestId がない。並行処理がある場合は PID、スレッド、時刻、メソッド名も確認する。異なる要求やプロセス間で ID 単独の照合をしない。

**次の切り分け**　隔離した Exp と WPF の2 PID に限り、既存の単発計測と ETW を同時に取る。Invoke の前後で、509 より前、509〜544、544〜545、545〜523、523〜WPF 投稿通知のどこに約2秒が現れるか確認する。時計は QPC で揃え、イベント欠落・別経路の場合は断定しない。今回の検証は .NET 8 の読み取りであり、VS 内の .NET Framework クライアントによる Invoke やカーソル遅延は未検証。

## 単発クリックと UIA 通信の同時計測（2026年12月17日）

**今回の待ちは、VS 側の同じ呼び出しスレッドで1回目の UiaNode_SetFocus が完了してから、2回目が始まるまでの 2,001.9003 ms に集中した。** InvokePattern.Invoke 全体の 98.87% に相当し、クリックの要求自体はまだ送られていなかった。

前回の計測用拡張と WPF のコピーを使用。VS 2026 Exp（PID 13100）と DebugWatchdog（PID 65252）のみに絞り、ui_invoke で CheckResponse を1回実行した。操作開始前に ETW を有効化し、HTTP 応答後に停止。別途 ui_find_elements でプロバイダーとクリックが各1回であることを確認した。全5,176件の UIA イベントの PID は指定2件のみで、ETW の報告した欠落は0。拡張・アプリの Stopwatch と ETW の生 QPC を同じ時間軸（10 MHz）で照合した。HTTP 全体は 2,270.3725 ms。隔離 VS を終了し、Exp の DLL 2個とツール定義キャッシュの復元をハッシュで確認した。

| VS の呼び出しスレッド 73712 で観測した区間 | 開始 (ms) | 終了 (ms) | 長さ (ms) |
| --- | ---: | ---: | ---: |
| 拡張の InvokePattern.Invoke | 0 | 2024.8135 | 2024.8135 |
| UiaNode_SetFocus（要求217、509→510） | 0.0716 | 0.9073 | 0.8357 |
| 同スレッドの次の SetFocus まで | 0.9073 | 2002.8076 | 2001.9003 |
| UiaNode_SetFocus（要求228、509→510） | 2002.8076 | 2009.7448 | 6.9372 |
| Invoke_Invoke（要求229、509→510） | 2009.7884 | 2024.7935 | 15.0051 |

空白区間には別スレッドの通信がある。VS 全体が停止したことを示さない。要求229の書き込み（544）から受信（545）まで 0.0424 ms。WPF の投稿通知は 2010.0451 ms、実行開始は 2023.4861 ms、標準プロバイダー呼び出しは 0.5967 ms。今回の 701（接続タイムアウト）は0件だった。

### 原因の推定と限界

[Microsoft の AutoSetFocus の説明](https://learn.microsoft.com/en-us/windows/win32/api/uiautomationclient/nf-uiautomationclient-iuiautomation2-put_autosetfocus) と整合する。拡張は明示的に SetFocus を呼んでいないが、UIA は操作に先立ちフォーカスを要求した。対象側でも2回目に IRawElementProviderFragment::SetFocus を観測した。ユーザーの入力デスクトップでの実際のフォーカス移動を示す証拠ではない。

この PC の UIAutomationCore.dll 7.2.26100.9949 と対応する公開シンボルを照合すると、BasicHwndUtils::HwndSetFocus に [MsgWaitForMultipleObjects](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-msgwaitformultipleobjects) の待機時間に 2,000 ms を指定する分岐がある。今回の空白時間と一致するが、スタックは採取していないため当該分岐の実行は未確定。通常デスクトップ、SetValue、Computer Use、カーソル遅延への一般化はできない。

次の検証候補は、専用の UIA クライアントで AutoSetFocus を無効化し、同一対象へのクリック結果、SetFocus 要求の有無、所要時間を比較すること。従来の .NET Framework の静的 API に別の COM インスタンスの設定が反映されるとは仮定しない。

## AutoSetFocus のオン・オフ比較（2026年12月18日）

**この試験実装では約2秒の待ちもボタンへのフォーカス移動も残った。製品への採用は見送り。**

隔離 VS 2026 Exp 内の一時コピーで、ui_invoke の CheckResponse 操作に専用の CUIAutomation8 を作成。Interop.UIAutomationClient 10.19041.0 を埋め込み、[IUIAutomation2.AutoSetFocus](https://learn.microsoft.com/en-us/windows/win32/api/uiautomationclient/nf-uiautomationclient-iuiautomation2-put_autosetfocus) を対象の検索前に設定して読み戻した。同じインスタンスからウィンドウ、ボタン、Invoke パターンを取得。どちらの条件でも対象 PID、一意性、有効状態、パスワード欄、実行直前の対象を確認した。設定以外のクライアント実装は共通。従来の .NET Framework の静的 API との比較ではない。

WPF を毎回起動し直し、ボタン有効化の確認後、前半は1.5秒、後半は9秒置いて各1回クリックした。この待機は HTTP 計測外。前後半で条件の順序を逆転。ETW は各回の VS と WPF に絞り、報告されたイベント欠落は0件。

| 順番 | 設定の読み戻し | Invoke (ms) | SetFocus 2要求間 (ms) | VS UI スレッドへの切替 (ms) | HTTP 全体 (ms) |
| --- | --- | ---: | ---: | ---: | ---: |
| 1 | false | 2024.79 | 2000.73 | 3920.04 | 6145.71 |
| 2 | true | 2029.48 | 2000.99 | 3013.05 | 5206.75 |
| 3 | true | 2028.34 | 2001.10 | 0.46 | 2206.47 |
| 4 | false | 2031.43 | 2002.91 | 0.28 | 2156.85 |

Invoke の平均は false で 2028.11 ms、true で 2028.91 ms。各2回で差は約0.81 ms、前後半で差の方向も逆転した。HTTP 全体には Invoke 前の VS UI スレッドへの切替待ちが含まれる。

全4回で UiaNode_SetFocus の開始が2件、WPF ボタンの GotKeyboardFocus が1回、プロバイダー呼び出しとクリックが各1回。観測は隔離環境内に限る。通常デスクトップのフォーカス、カーソルの遅れ、SetValue への効果は未検証。false の読み戻しと実際のフォーカス要求が食い違う理由は未特定。試験後に隔離 VS と ETW を終了し、退避した DLL とキャッシュのハッシュ一致を確認した。

## AutoSetFocus の読み戻しと実際の参照先（2026年12月18日）

**最有力の説明は、同じ対象への先行アクセスで作られた UIA 接続の再利用。** 前回はボタンが有効になるまで [ui_wait_for_element](../src/VsMcp.Extension/Tools/UiTools.cs#L803) で待ち、[従来の .NET UIA による要素検索](../src/VsMcp.Extension/Tools/UiTools.cs#L936) を先に行っていた。その後で専用 CUIAutomation8 を作って AutoSetFocus を無効化した。設定の読み戻しだけでは、取得したパターンの実行時にどのクライアントが参照されるかを確認できなかった。

### 確認方法

この PC の x64 UIAutomationCore.dll 7.2.26100.9949 と公開シンボルを照合。CInvokePattern::Invoke はプロバイダー呼び出し前に自動フォーカス処理を通る。CAutomationElement::AutoSetFocus は、今回のローカルプロキシ経路では LocalUiaNodeProxy から ChannelBasedClientConnection のクライアント状態を取得する。状態がある場合、そこから参照されるクライアントの get_AutoSetFocus が false を返すと SetFocus を省略する。状態がない場合は SetFocus に進む別経路もある。今回の4条件ではすべて状態が存在した。

非表示の .NET 8 WPF ボタンと、VS と同じ .NET Framework 4.8 の STA 検証プログラムを使用。各条件で新しいプロセスを使用し、設定を false にした専用クライアントから対象の HWND、子要素、Invoke パターンを取得した。先行読み取りは検証用 HWND に限定した .NET UIA の FromHandle と FindFirst で行い、読み取り用 STA を終了後に比較した。自作の検証プロセス内に限り、当該 DLL の版とメソッドを照合してパターンから参照される設定を読み取った。VS 本体のメモリは調査していない。操作の実行、実入力、VS 起動は行っていない。

| 先行読み取りの条件 | 専用クライアントの読み戻し | パターンが参照する設定 | 同じクライアントか |
| --- | --- | --- | --- |
| なし | false | false | はい |
| 同一プロセスで同じ対象を先に読む | false | true | いいえ |
| 同一プロセスで別の対象プロセスを先に読む | false | false | はい |
| 同じ対象を読んだ後、専用クライアントを別プロセスで作る | false | false | はい |

FindAll と FindFirst は同じ結果。先行読み取りなしの条件で、先に作ったクライアント A を false、後から作った B を true として同じ対象を取得すると、B のパターンが参照する値は false だった。B の読み戻しは true のまま、A だけを true、false と変更すると B から取得した要素のパターンが参照する値も追随した。[条件別の記録](uia-focus-state.csv) の first-now-on と first-off-again がこの確認に対応する。

**限界と次の検証**　これは当該 Windows ビルドの内部実装に依存する観測であり、公開 API の保証ではない。前回の VS 内の参照先は直接記録していない。前回の手順と同じ順序で設定の不一致を再現したが、別プロセスでクリックした場合の遅延とフォーカス取得はまだ未測定。次回は読み取りから実行まで同じ専用クライアントを使い、対象ごとに新しい補助プロセスで比較する。UIA の内部構造に依存した処理は製品に組み込まない。

## 別プロセスで AutoSetFocus を固定した単発クリック（2026年12月18日）

**隔離 WPF では約2秒の待ちを解消できた。** VS を起動せず、前回の計測用 DebugWatchdog と .NET Framework 4.8 x64 STA の専用クライアントを毎回新しい Win32 デスクトップで起動した。クライアント生成直後に設定し、同じインスタンスで CheckResponse の有効化待ち、再検索、Invoke、ResponseCount の確認を行った。物理入力・デスクトップ切替は行っていない。

| 順番 | AutoSetFocus | Invoke (ms) | 再検索開始から WPF Click まで (ms) | SetFocus 要求数 | GotKeyboardFocus 回数 |
| --- | --- | ---: | ---: | ---: | ---: |
| 1 | false | 5.88 | 78.69 | 0 | 0 |
| 2 | true | 2025.24 | 2102.35 | 2 | 1 |
| 3 | true | 2021.37 | 2080.94 | 2 | 1 |
| 4 | false | 6.96 | 87.66 | 0 | 0 |

前半は有効化後1.5秒、後半は9秒待って順序を反転。起動・初回探索・指定待機は計測外。各回の ETW は2 PID のみ、欠落0、イベント701なし。true の UiaNode_SetFocus 開始（509）間隔は 2001.45 / 2002.37 ms。全4回でプロバイダーと WPF Click は各1回。[集計CSV](uia-focus-worker.csv) の autoFocus は 0 が false、1 が true。

この条件では専用プロセス方式が有効。前回の VS 内での接続再利用は有力な説明だが直接確認していない。VS-MCP 経由の往復、補助プロセスの起動コスト、通常画面のカーソル遅延、他のコントロールへの効果は未検証。製品には未適用。
## VS-MCP と常駐補助プロセスの試験統合（2026年12月18日）

**再利用時の HTTP 中央値は従来の 2096.59 ms から 104.02 ms に短縮。** 隔離 VS 2026 Exp の試験用 ui_invoke で DebugWatchdog の CheckResponse に限定。試験版は対象 PID と HWND ごとに標準入出力で接続した .NET Framework 4.8 STA を再利用。検索と Invoke は同じ AutoSetFocus=false のクライアントで行い、毎回ボタンを再取得する。VS 側では従来どおり UI スレッドでデバッグ対象を確認する。各回の前に VS 側の従来 UIA で有効化を確認済み。操作後の ui_find_elements による照合と次の要求までの待機は HTTP 時間外。

| 経路 | 件数 | HTTP 中央値 (範囲) ms | WPF Click 到達中央値 ms | Invoke 中央値 ms | VS CPU時間中央値 ms |
| --- | ---: | ---: | ---: | ---: | ---: |
| 従来 | 3 | 2096.59 (2080.31–2103.75) | 2092.27 | 2013.26 | 218.75 |
| 補助プロセス初回 | 3 | 366.47 (248.08–563.22) | 356.28 | 5.16 | 78.13 |
| 再利用 | 15 | 104.02 (86.95–433.51) | 100.34 | 4.09 | 15.63 |

[全21件の記録](uia-resident.csv)。1回目は初回→再利用6件→従来2件、対象を再起動した2回目は従来→初回→再利用5件。3回目は Exp も再起動し、対象終了時に補助プロセスを終了する修正後に初回→再利用4件。全操作でプロバイダーとクリックカウンターが各1増加。補助プロセス経由でボタンの GotKeyboardFocus の増加なし。2回目は従来操作ですでにフォーカスあり。物理入力や通常デスクトップのカーソル遅延は未検証。

### VS の応答と負荷

別スレッドから隔離 VS のメインウィンドウに WM_NULL を送信し、応答後16 ms休止。全1693件で200 msのタイムアウトなし。送信開始が該当区間内のサンプルを集計した。

| 区間 | 件数 | 中央値 ms | 95パーセンタイル ms | 最大 ms |
| --- | ---: | ---: | ---: | ---: |
| 操作前 | 267 | 0.19 | 1.09 | 11.00 |
| 従来 | 375 | 0.18 | 0.83 | 8.26 |
| 初回 | 67 | 0.22 | 1.97 | 29.76 |
| 再利用 | 112 | 0.26 | 1.14 | 2.06 |

初回の29.76 msは1件で、原因は未確定。再利用の14件は115 ms未満。残る433.51 msの1件はVSのUIスレッドへの切替に304.17 msを要した。この間の WM_NULL は18件、最大0.3615 ms。補助プロセス呼び出し前の待ちであり、ウィンドウ応答停止は観測していない。再利用時の検索・パターン取得等の中央値は86.42 ms。VSの対象解決は中央値1.47 ms。WM_NULL だけでは描画・編集の滑らかさを保証できない。CPU時間は要求区間中のVSプロセス全体の差分で、15.625 ms刻み。区間長も異なるため、拡張単独のCPU負荷や使用率を示さない。

補助プロセスのワーキングセットは約25〜26 MiB。旧試験版はデバッグ停止後も次の対象への切替かVS終了まで残った。修正版は対象プロセス終了を監視し、debug_stop 開始から966 ms以内に終了を確認。隔離VS終了後、ExpのDLL 2個とツールキャッシュの復元をハッシュで確認。

試験範囲は専用ボタンのみ。実装は一時コピーで、物理操作や汎用APIへの適用なし。製品化前に初回の負荷、UIスレッド切替待ち、IPCの非同期化と障害時の後始末、他のUIA操作を確認する。

## 製品実装の統合確認（2026年12月18日）

Release VSIX から拡張本体、共有 DLL、UiaWorker を取り出し、VS 2026 Community Exp の隔離デスクトップで確認。対象は上記の計測用 DebugWatchdog。VS 2019 用もビルドし、どちらも VSIX 内の実行ファイルとビルド成果物の SHA-256 が一致した。2019 上での実行は未確認。

[最終版の正常操作13件](uia-worker-integration.csv)は同じ補助プロセスで実行。WPF のプロバイダーとクリックは各10回、ボタンの GotKeyboardFocus は0回。AutomationId と Name によるクリック、日本語・絵文字入力、空文字による消去、computer_act の click と setValue を表示値と照合した。Name 指定では WPF のボタンと同名の子 TextBlock が存在するため、複数候補時に Invoke 対応要素が1件だけなら選択する。AutomationId 重複、パスワードへの書き込み、非対応パターン、Computer Use セッション中の通常入力の計6件は拒否した。

初回 ui_invoke は450.56 ms。最後に再利用した ui_invoke 6件の中央値は100.86 ms（95.43〜277.80 ms）。PowerShell でのローカル HTTP 要求組み立てから結果の変換までを計測。後続の表示確認と200 msの間隔は操作時間外。最後の6件の観測中は表示確認と間隔も含めて VS に WM_NULL を211回送り、最大3.03 ms、失敗0件。測定時の他の作業やクライアント初期化の影響を除外していない。

名前検索を修正する前の実機試験では待機中の補助プロセスを強制終了し、次の明示的な要求で別 PID が起動してクリックが1回だけ増えることを確認。応答消失時の再送防止は通信の単体テストで確認した。最終版でも debug_stop 後に補助プロセスが終了した。試験後に Exp の構成とキャッシュを復元し、通常の VS には配備していない。通常画面上のカーソル遅延、すべての UIA プロバイダーのフォーカス動作、先の試験で発生した UI スレッド切替待ちの原因は未確認。
