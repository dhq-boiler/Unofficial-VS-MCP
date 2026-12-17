# VS-MCP リファクタリング候補のレビュー

2026年12月17日、起動中の Kata のローカル MCP で `list_projects`、`list_types`、`list_smells` を実行。対象は [ソリューション](../Unoffcial-VS-MCP.sln) の `src` 配下の C# 4プロジェクト。未コミットの Computer Use を含む。Kata の集計では Shared の netstandard2.0 が20型、Extension が93型、StdioProxy が1型。Shared の net8.0 と VS2019 側は追加型0件であり、構成別の差異までは検証していない。テスト、生成物、スクリプト、文書は評価対象外。

**Kata の検出結果**　114型に対し Warning 268件、Info 719件。警告のうち173件が例外の握りつぶし、41件が長い関数。警告数の上位は UiTools 26件、BuildTools 23件、DebuggerTools・TestTools・FirefoxRdpConnection が各22件。指摘件数は不具合数とは異なる。

**コード精査の結果**　優先度高2件、中3件。以下は検出箇所と周辺の実装を読んで判断した候補。コード例は変更案の概略。Kata の変更セット作成、適用、実行時の不具合再現は行っていない。

## 🔴 高　通信の待機終了処理をまとめる（SRP）

[FirefoxRdpConnection.cs の送信](../src/VsMcp.Extension/Services/FirefoxRdpConnection.cs#L706)・[応答の照合](../src/VsMcp.Extension/Services/FirefoxRdpConnection.cs#L823)・[CdpConnection.cs](../src/VsMcp.Extension/Services/CdpConnection.cs#L145)

Firefox は1要求につき2キーを登録する。送信失敗やタイムアウトで待機が終わっても登録が残りうる。受信側は同じ actor の候補を辞書から列挙して先に取れたものへ応答を渡すため、次の応答を完了済みの要求が消費するおそれがある。CDP は ID で照合するが、タイムアウト後の登録が応答か切断まで残る。

**変更案**　登録から解除までをプロトコルごとに閉じ込める。Firefox は同じ actor への要求の直列化と、時間切れ後の遅延応答を次の要求に渡さない再同期も必要。解除だけでは解決しない。

```csharp
// 現状
return await tcs.Task;
// 案
try { return await SendAndAwaitAsync(request); }
finally { RemovePending(request); }
```

**検証**　書き込み失敗、応答なし、遅延応答、同一 actor への連続要求、切断で誤配信がなく、待機件数が元に戻ること。登録の残留は確度高、誤配信は静的分析上のリスク。

**2026年12月17日 対応済み**　[BrowserCommands](../src/VsMcp.Extension/Services/BrowserCommands.cs) に接続単位の登録・送信・解除を集約した。CDP は要求 ID で照合し、応答期限を過ぎても接続を維持する。Firefox は同一 actor の要求を順番に送信し、評価結果は resultID も照合する。通常の応答に要求 ID がないため、応答タイムアウト時にはその接続全体を閉じる。他の待機も失敗し、再接続には web_connect が必要。送信後の応答期限は30秒で、キュー待ちや書き込みを含む総時間の上限ではない。

[回帰試験](../tests/BrowserCommands.Tests/Program.cs) は net48 と net8.0 で各7件成功。Firefox はループバックの模擬サーバー、CDP は待機管理単体で検証。実ブラウザーと VS 内の応答時間は未測定。両 Release VSIX の DLL と対象バージョンを照合した。VS 2019 用は dotnet build で SDK 16.11 のタスクが動かず、検証時だけ環境変数を設定して GenerateFileManifest と VsixUtil に SDK 17.13.2126 を使用した。

## 🔴 高　入力された正規表現の時間制限と失敗通知を統一する（DRY）

[EditorTools.cs](../src/VsMcp.Extension/Tools/EditorTools.cs#L326)・[UiTools.cs](../src/VsMcp.Extension/Tools/UiTools.cs#L1018)・[OutputLineSearch.cs](../src/VsMcp.Shared/OutputLineSearch.cs#L17)

Kata の制限未指定7件のうち、検索語を直接受けるファイル検索1件と UI 検索3件を優先する。UI 探索全体のキャンセルでは、進行中の正規表現照合を中断できない。さらに現状の広い catch では時間切れを読み取り失敗や不一致に見せてしまう。

```csharp
// 現状
new Regex(query, options)
// 案　既存の出力検索と同じ照合上限を起点にする
new Regex(query, options, TimeSpan.FromMilliseconds(250))
```

**検証**　大小文字の既存仕様を維持し、無一致、不正な式、照合タイムアウトを区別する。ファイル走査と UI ツリーの各 catch を通過して呼び出し元に時間切れが伝わること。確度高。

## 🟡 中　ツール分類の参照元を一本化する（DRY）

[ToolCategoryMap.cs](../src/VsMcp.Shared/ToolCategoryMap.cs#L13)・[GeneralTools.cs](../src/VsMcp.Extension/Tools/GeneralTools.cs#L17)・[get_help](../src/VsMcp.Extension/Tools/GeneralTools.cs#L212)

辞書の直接比較で共有側134件、ヘルプ側131件。登録済みの `build_configuration`、`debug_start_without_debugging`、`output_clear` がヘルプ側で欠落し、Other に分類される。Kata の件数からは分からない、照合で見つけた差異。

```csharp
// 現状
ToolCategories.TryGetValue(tool.Name, out var cat)
// 案
ToolCategoryMap.ToolToCategory.TryGetValue(tool.Name, out var cat)
```

**検証**　3件が Build、Debugger、Output に入ることと、登録済みの全ツールがヘルプに1回ずつ出ること。確度高。変更が小さく、最初に着手しやすい。

## 🟡 中　ビルド構成の選択と有効化を分ける（SRP）

[BuildProjectAsync](../src/VsMcp.Extension/Tools/BuildTools.cs#L373)・[BuildConfigurationAsync](../src/VsMcp.Extension/Tools/BuildTools.cs#L562)

2か所で構成とプラットフォームを比較し、見つかった構成を有効化する。どちらも有効化の例外を捨てるため、構成が存在しても「見つからない」と報告しうる。

```csharp
// 現状
try { sc.Activate(); } catch { }
// 案　探索結果と有効化失敗を別々に扱う
var match = FindConfiguration(configurations, name, platform);
return ActivateConfiguration(match);
```

**検証**　片方の指定省略、構成なし、切り替え失敗、成功を区別する。`BuildProject` に構成名だけを渡す既存仕様を維持する。確度高。

## 🟡 中　Computer Use と従来の入力処理で UIA 実行部分を共有する（責務の分離）

[ComputerActAsync](../src/VsMcp.Extension/Tools/UiTools.Computer.cs#L252)・[ApplyInput](../src/VsMcp.Extension/Tools/UiTools.Input.cs#L109)

**2026年12月17日 対応済み**　[UiTools.Actions.cs](../src/VsMcp.Extension/Tools/UiTools.Actions.cs) に InvokePattern と ValuePattern の取得、操作直前の対象確認、実行を集約した。操作を試みた後の例外は呼び出し元に伝える。未対応と誤認して同じ操作を再送しないため、実行後に false を返さない。

従来の入力は読み取り専用の事前確認を維持し、Computer Use は追加の UIA 問い合わせを行わない。対象選択と物理入力の許可は各入口に残した。Computer Use の ID 重複・無効・パスワード欄の拒否、前面保護、物理入力への自動移行がないことはコードで確認した。

[テストダブルによる6件](../tests/BackgroundProtection.Tests/UiActionChecks.cs) で、非対応、確認の順序、対象切替、読み取り専用と空文字、問い合わせ回数、実行後の例外を検証した。BackgroundProtection と ComputerPolicy は net48 と net8.0 で成功。実際の UIA プロバイダー、物理操作、VS 上での応答時間は未検証。

## 今回は見送る項目

終了処理での例外吸収の一括置換、UI スレッドへの復帰が必要な箇所を含む `ConfigureAwait(false)` の一括追加、メンバー数だけに基づくクラス分割は見送る。上記の修正でエラー応答や分類が変わる場合、内部整理と振る舞いの修正を別コミットに分ける。
