# SOW：敵対的レビューで見つかった不具合の修正

- 作成日：2026-11-29
- 対象：FolderDeck v0.8.1（`feat/preview-info-group-close` 7419219。`main` は 0b3075b）
- 状態：実装済み（未コミット・手動確認は未実施）。§5 は提案差分のまま残し、実装との違いは §9.2
- 作業ブランチ（案）：`fix/review-defects`（`feat/preview-info-group-close` が `main` に入ってから `main` より切る。先に進めるなら同ブランチから切る）
- 元：2026-11-28 の敵対的レビュー（メモリ管理・状態描画・無駄な関数の 3 観点）

## 1. 目的

レビューで見つかった「利用者から見て誤った動作になる欠陥」4 件を、挙動を広げずに直す。無駄の削減（重複コードの統合、描画の作り直しの削減、メモリの上限外保持）は本 SOW に含めない（§3.2）。

## 2. 背景（レビューで確認した事実）

どれも該当コードを読んで確認した。実機での再現は未実施（§6 の手動確認で行う）。

| # | 欠陥 | 根拠 | 利用者への影響 |
|---|---|---|---|
| B1 | フォルダのタブを閉じても、サブフォルダの検索が止まらない | `MainViewModel.RemoveFromStrip` は `pane.CancelLoad()` を呼ぶが、`CancelLoad` は `_loadCts` だけを止める。`_deepCts` を止める `CancelDeepSearch` は `OnLocationChanged` と `UpdateDeepSearch` からしか呼ばれない。フォルダのタブは閉じても `Location` が変わらないので、`AddDeepCards` のガード（`ReferenceEquals(cts, _deepCts) && Location == location`）を通り続ける | 大きなツリーの検索中にタブを閉じると、検索が最後まで走る。その間、閉じたペインにカードを作り、UI スレッドで全件の並べ替えと `Show` を繰り返す（操作が重くなる、ペインとカードが回収されない） |
| B2 | カード表示で、先頭へ戻したスクロールが古い位置へ戻ることがある | `CardGrid.ScrollTo` の `offset <= 0` の分岐が `_pendingOffset` を消さない。`DetailsListView.ScrollTo` の同じ分岐は消している。`ScrollTo(正の値)` が `BeginInvoke(Loaded)` で保留中に `ScrollTo(0)` が来ると、保留分が後から実行される | 先頭に出るはずの一覧が途中の位置で出る。到達する操作の手順は未確認（推定：スクロール位置の復元の直後に別の場所へ移動したとき） |
| B3 | exe・lnk などのアイコンが、ファイルを差し替えても古いまま。見たパスの数だけ増え続ける | `IconCache` は `.exe .lnk .ico .url .cur .ani .scr .msc .appref-ms` を `"path:" + path` をキーに `ConcurrentDictionary` へ入れる。追い出しも消去もなく、F5（`MainViewModel` の `_services.Thumbnails.Clear()` の箇所）でも消えない | 更新した exe やショートカットのアイコンが、アプリを終了するまで古い。Program Files などを見て回るとメモリが増え続ける |
| B4 | 空のペインの上へのドラッグで、UI スレッドが `Directory.Exists` を待つ | `MainWindow.PaneDrag.cs` の `FirstFolder` が、最初のフォルダが見つかるまで全項目に同期で `Directory.Exists` を呼ぶ（ドラッグ 1 回につき 1 度。`_emptyPaneFolder` と `_externalDrop` が同じ並びを覚える）。ほかの箇所は `SourceProbe` でタイムアウトを付けている | 応答の遅いネットワーク共有・切断されたドライブの項目（とくにファイルだけを多数）をドラッグすると、ウィンドウとドラッグ元のアプリが固まる |

## 3. 範囲

### 3.1 対象

| 段階 | # | 内容 |
|---|---|---|
| 1 | B1 | タブを閉じたときにサブフォルダの検索も止める |
| 1 | B2 | `CardGrid.ScrollTo` の先頭へ戻す分岐で保留中のオフセットを消す |
| 2 | B3 | `IconCache` のパス単位のアイコンに上限を付け、F5 で消す |
| 2 | B4 | 空のペインのドラッグの判定を UI スレッドの外へ出し、時間切れを付ける |

段階 1 は 1〜数行の修正で、段階 2 と独立している。段階 1 だけ先に入れられる。

### 3.2 対象外（[SOW_20261129_review_waste_reduction.md](SOW_20261129_review_waste_reduction.md) で扱う）

- 描画：`CardGrid.Rebuild` の全行作り直し、`AddDeepCards` のバッチごとの全件並べ替え、矢印キーごとの全カード走査、詳細表示の行の非表示列
- メモリ：隠した画面（`_keptScreens`）のサムネイル保持、`ListingChanges.Compare` の変化なしの経路での確保、常駐中の解放、シェル画像の画素配列、拡張子共通のアイコンがサムネイルの枠を使う件
- 無駄な関数：並べ替えドラッグの複製（`CardGrid` / `DetailsListView`）、`IFileOperationProgressSink` の空実装、`_fileOpBusy` のガード、未使用メンバーの削除、`MainViewModel` の分割
- B2 の根（`CardGrid` と `DetailsListView` に同じコードが 2 つある）は直さない。本 SOW は片方の欠けを埋めるだけ

## 4. 方針

- 既存の流儀に合わせる：検索の停止は既存の `CancelDeepSearch`、キャッシュは既存の `LruCache`、パスの確認は既存の `SourceProbe` を使う。新しい仕組みは作らない。
- 利用者から見える挙動を増やさない。変わるのは B3 の「F5 でアイコンも取り直す」と B4 の「遅い場所の項目は、確認が済むまで空のペインに印が出ない」だけ。
- B3 は更新日時をキーに入れない。呼び出し元（`CardViewModel`、`EntryRowViewModel`、`DriveListViewModel`、`CardAnchor`）すべてに日時を通す必要があり、欠陥の大きさに見合わない。F5 で消せれば足りる。

## 5. 変更対象と提案差分

以下はすべて提案差分。実装時に周囲のコードと合わなければ、方針（各節の冒頭）を優先する。

### 5.1 B1：`PaneViewModel.CancelLoad`（`src/FolderDeck.App/ViewModels/PaneViewModel.cs`）

`CancelLoad` の呼び出し元は `MainViewModel.RemoveFromStrip` だけ（`rg "\.CancelLoad\(\)" src` で確認）。ここで検索も止めれば、ほかの経路に影響しない。

```diff
     public void CancelLoad()
     {
         _loadCts?.Cancel();
+        CancelDeepSearch(); // a closed tab keeps its Location: nothing else would stop the search of its subfolders
     }
```

`CancelDeepSearch` は `_deepCts` を null にするので、走っている `DeepSearch.RunAsync` はトークンで止まり、届いたバッチは `AddDeepCards` の `ReferenceEquals(cts, _deepCts)` で捨てられる。固定タブは続く `ResetToTop` で `Location` が変わるが、2 度呼んでも害はない（2 度目は何もしない）。

### 5.2 B2：`CardGrid.ScrollTo`（`src/FolderDeck.App/Views/CardGrid.xaml.cs`）

```diff
         if (offset <= 0)
         {
+            _pendingOffset = null;
             _scroll.ScrollToTop();
             return;
         }
```

`DetailsListView.ScrollTo` と同じ形にする。

### 5.3 B3：`IconCache`（`src/FolderDeck.App/Shell/IconCache.cs`）と F5

方針：拡張子ごと・フォルダのアイコンは今の辞書のまま（数が拡張子の種類で頭打ち）。パス単位のものだけ `LruCache`（`ThumbnailService.cs` にある既存のクラス）へ分け、F5 で消す。

```diff
     private readonly ConcurrentDictionary<string, ImageSource?> _cache = new(StringComparer.OrdinalIgnoreCase);
+
+    /// <summary>Icons of files that carry their own (.exe, .lnk…): one per path, so bounded, and dropped on F5.</summary>
+    private readonly LruCache<string, ImageSource?> _ownIcons = new(MaxOwnIcons, long.MaxValue, _ => 0);
+    private const int MaxOwnIcons = 4000;
     private readonly ConcurrentDictionary<string, Task<ImageSource?>> _pending = new(StringComparer.OrdinalIgnoreCase);
```

```diff
-    public bool TryGet(string path, bool isFolder, out ImageSource? icon) =>
-        _cache.TryGetValue(KeyOf(path, isFolder), out icon);
+    public bool TryGet(string path, bool isFolder, out ImageSource? icon) => TryGetByKey(KeyOf(path, isFolder), out icon);
+
+    /// <summary>The files' own icons are read again when shown next (F5: an exe or a shortcut may have changed).</summary>
+    public void ForgetOwnIcons() => _ownIcons.Clear();
+
+    private static bool IsOwn(string key) => key.StartsWith("path:", StringComparison.Ordinal);
+
+    private bool TryGetByKey(string key, out ImageSource? icon) =>
+        IsOwn(key) ? _ownIcons.TryGet(key, out icon) : _cache.TryGetValue(key, out icon);
+
+    private void Remember(string key, ImageSource? icon)
+    {
+        if (IsOwn(key))
+        {
+            _ownIcons.Set(key, icon);
+        }
+        else
+        {
+            _cache[key] = icon;
+        }
+    }
```

`GetAsync` の `_cache.TryGetValue(key, out var icon)` を `TryGetByKey(key, out var icon)` に、`LoadAsync` の `_cache[key] = icon;` と `_cache[key] = null;` を `Remember(key, icon)` / `Remember(key, null)` に、`key.StartsWith("path:", …)` を `IsOwn(key)` に替える。

F5（`src/FolderDeck.App/ViewModels/MainViewModel.cs` の `_services.Thumbnails.Clear();` の箇所）：

```diff
         _services.Thumbnails.Clear();
+        _services.Icons.ForgetOwnIcons();
```

実装時に確認すること：
- `LruCache` のキーの比較。今の辞書は `OrdinalIgnoreCase`。`LruCache` が比較子を受け取らないなら、比較子の引数を足すか、キーを小文字にそろえる（`KeyOf` は `ThumbnailService` からは使われていない。`rg "IconCache\.KeyOf" src` で 0 件）。
- `LruCache` の `sizeOf` が null の値で呼ばれても落ちないこと（上の案は値を見ない）。
- `Thumbnails.Clear()` の箇所が F5 の経路だけであること（別の経路からも呼ばれるなら、アイコンを消してよいかを見る）。

### 5.4 B4：空のペインのドラッグ（`src/FolderDeck.App/Views/MainWindow.PaneDrag.cs`）

方針：`FirstFolder` は UI スレッドで待たない。同じ並びの確認が済んでいれば結果を返し、済んでいなければワーカーで確認を始めて null（印なし）を返す。DragOver はポインターが動くたびに来るので、確認が済んだ次の DragOver で印が出る。

```diff
-    private (IReadOnlyList<string> Sources, string? Folder)? _emptyPaneFolder;
+    /// <summary>… Done false: the check runs off the UI thread and the drag shows no mark yet.</summary>
+    private (IReadOnlyList<string> Sources, string? Folder, bool Done)? _emptyPaneFolder;
```

```diff
         if (_emptyPaneFolder is { } known && ReferenceEquals(known.Sources, sources))
         {
             return known.Folder;
         }

-        string? folder = sources.FirstOrDefault(IsFolder);
-        _emptyPaneFolder = (sources, folder);
-        return folder;
-
-        static bool IsFolder(string path)
-        {
-            try
-            {
-                return Directory.Exists(path);
-            }
-            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
-            {
-                return false;
-            }
-        }
+        _emptyPaneFolder = (sources, null, false);
+        _ = FindFirstFolderAsync(sources);
+        return null;
     }
+
+    /// <summary>The first folder of a drag's items, looked for off the UI thread (a share that does not answer must not hold the drag).</summary>
+    private async Task FindFirstFolderAsync(IReadOnlyList<string> sources)
+    {
+        string? folder = null;
+        long until = Environment.TickCount64 + EmptyPaneProbeMs;
+        foreach (string path in sources.Take(EmptyPaneProbeItems))
+        {
+            long left = until - Environment.TickCount64;
+            if (left <= 0)
+            {
+                break;
+            }
+
+            if (await SourceProbe.FolderExistsAsync(path, TimeSpan.FromMilliseconds(left)))
+            {
+                folder = path;
+                break;
+            }
+        }
+
+        if (_emptyPaneFolder is { } current && ReferenceEquals(current.Sources, sources))
+        {
+            _emptyPaneFolder = (sources, folder, true);
+        }
+    }
+
+    private const int EmptyPaneProbeItems = 64;
+    private const int EmptyPaneProbeMs = 2000;
```

- `await` に `ConfigureAwait(false)` を付けない（結果の書き込みを UI スレッドに戻すため）。`SourceProbe.FolderExistsAsync` の中の `ConfigureAwait(false)` は呼び出し側の継続には効かない。
- `DropOnEmptyPane` は `EmptyPaneDropOf` → `FirstFolder` を通る。確認が済む前に離すと「フォルダなし」として扱われ、空のペインでは開かない（ふつうのドロップの判定へ進む）。
- 上限：先頭 64 個、合計 2 秒。それより後ろにしかフォルダがないドラッグは、空のペインで開けなくなる（今は何個目でも見つける）。
- 自アプリのドラッグ（`FileDragOut.Current`）も同じ経路を通す。項目の種別を `OutgoingDrag` に持たせれば確認が要らなくなるが、変更が広がるので本 SOW では行わない。

### 5.5 文書

| 文書 | 変更 |
|---|---|
| `dev/docs/codebase_overview.md` §3.10（タブを閉じる） | 閉じるときに一覧の読み込みとサブフォルダの検索の両方を止める、と 1 文 |
| `dev/docs/codebase_overview.md` §7 | 「UI スレッドで待たない」の例に空のペインのドラッグ（`FindFirstFolderAsync`、上限 64 個・2 秒）を追加。`IconCache` のパス単位のアイコンは `LruCache`、F5 で消える、を追加 |
| `docs/specification.md` | F5 の説明にアイコンの取り直しを追加（該当の節がある場合）。空のペインへのドラッグの説明に上限を追加 |
| README.md | 変更なし（機能の追加・削除なし） |

## 6. テスト

- 自動テストの追加：0 件。4 件とも App 層（`PaneViewModel`、`CardGrid`、`IconCache`、`MainWindow`）で、App 層には自動テストがない。Core の変更はない。
- 実行：`dotnet build FolderDeck.sln -c Debug`（警告 0 件を保つ）。Core のテストは変更がないので流さない。
- 手動確認（`run.bat --data-dir E:\tmp\folderdeck-data`）：

| # | 手順 | 期待 |
|---|---|---|
| B1 | 設定でサブフォルダの検索を有効にする。大きなツリー（例 `C:\Windows`）のタブで Ctrl + F に語を入れ、検索中にタブを閉じる | ログに、閉じたあとの `Deep search: … matches` の行が出ない。閉じたあとも操作が重くならない |
| B1 | 同じタブを Ctrl + Shift + T で開き直す | 一覧が出る。検索語を入れ直すと検索が始まる |
| B2 | カード表示で下までスクロール → 別のタブへ → 戻ってすぐフォルダへ入る、を数回 | 入ったフォルダは必ず先頭から出る |
| B3 | exe かショートカットのあるフォルダを詳細表示で出す → そのショートカットのアイコンをエクスプローラーで変える → F5 | 新しいアイコンになる |
| B3 | Program Files をカスケードで見て回る | ログの `memory:` の行が増え続けない（4,000 個を超える確認は任意） |
| B4 | エクスプローラーからフォルダを空のペインへドラッグ | 印と「…をこのペインで開く」が出て、離すと開く（今と同じ） |
| B4 | 切断したネットワーク ドライブのファイルを多数、空のペインの上へドラッグ | ウィンドウが固まらない。印は出ない |
| B4 | 別のペインのフォルダのカードを空のペインへドラッグ | 開く（今と同じ） |

## 7. リスクと懸念

| # | 懸念 | 対処 |
|---|---|---|
| B1 | `CancelLoad` に検索の停止を足すと、将来 `CancelLoad` を「読み込みだけ止めたい」箇所から呼んだときに検索も止まる | 呼び出し元は今 1 か所。名前と中身のずれが気になるなら、実装時に `StopWork` などへ改名する（改名は overview の更新が要る） |
| B2 | なし（詳細表示と同じ 1 行） | — |
| B3 | 4,000 個を超えると古いものから取り直しになり、巨大なフォルダの往復でアイコンの読み込みが増える | 上限は定数。問題が出たら増やす（16 px のアイコン 1 つは 1 KB 程度の推定） |
| B3 | F5 以外では古いアイコンが残る（自動更新では消えない） | 本 SOW の範囲外。更新日時をキーに入れる案は §4 のとおり見送り |
| B4 | 確認が済む前に離すと空のペインで開かない。速い場所では 1 回の DragOver ぶんの遅れで、体感しない見込み（未計測） | 手動確認の 1 行目で確かめる。気になるなら、ローカル ドライブのパスだけ同期で確かめる分岐を足す |
| B4 | 65 個目以降にしかフォルダがないドラッグが開けなくなる | 仕様として文書に書く（§5.5） |
| 全体 | 自動テストがなく、確認は手動だけ | §6 の表を全部行い、結果を §9 に書く |

## 8. 段階と完了条件

| 段階 | 内容 | 完了条件 |
|---|---|---|
| 1 | B1・B2 | ビルドの警告 0 件、§6 の B1・B2 の手動確認、overview §3.10 の更新 |
| 2 | B3・B4 | ビルドの警告 0 件、§6 の B3・B4 の手動確認、overview §7 と `docs/specification.md` の更新 |

コミットは段階ごと（案：`fix: stop deep search on tab close`、`fix: bound icon cache, async drop probe`）。コミットの前に利用者へ確認する。

## 9. 実装結果

2026-11-29 実装（ブランチ `fix/review-defects`、未コミット）。§5 の差分は実装済み差分になった（違いは下記）。

### 9.1 実装したもの

| # | 変更 |
|---|---|
| B1 | `PaneViewModel.CancelLoad` に `CancelDeepSearch()`（§5.1 のとおり） |
| B2 | `CardGrid.ScrollTo` の `offset <= 0` で `_pendingOffset = null`（§5.2 のとおり） |
| B3 | `IconCache`：パス単位のアイコンを `LruCache`（4,000 個）へ分け、`ForgetOwnIcons` を `MainViewModel.Refresh` の `Thumbnails.Clear()` の後で呼ぶ |
| B4 | `MainWindow.PaneDrag.cs`：確認を `Task<FolderProbe>`（`FindFirstFolderAsync` → `SourceProbe.FirstFolderAsync`、全部の項目を 1 本のスレッドで、合計 2 秒）にして `_emptyPaneFolder` に持つ。確認中も空のペインのドロップとして受け、離したら `OpenWhenFoundAsync` が確認を待ってから開く |

### 9.2 提案差分との違い

- B3：`LruCache` のコンストラクターに比較子の引数（省略時は既定の比較子）を足し、`OrdinalIgnoreCase` を渡した。`AppServices.DescribeMemory` の `memory:` の行に `own icons N` を足した（§6 の B3 の確認用）。
- B4：§5.4 の案（確認中は `null` を返し、ふつうのドロップの判定へ流す）は、敵対的レビューで不具合が見つかったので変えた。確認中に離すと `OnDrop` が `FolderDropOf` へ進み、エクスプローラーのフォルダが登録フォルダに入る（空のペインはフォルダの的にならず、外からのドラッグは `RegisterDroppedAsync` へ行くため）。アプリのドラッグでは何も起きない。そこで、確認中も空のペインのドロップとして受けるようにした。確認中の案内は「フォルダを確かめています…」。確認が済んでフォルダが無いと分かった後は、今までどおりふつうのドロップの判定へ進む。確認中に離してフォルダが見つからなかったときは何もしない（app.log に INFO、メッセージ行に案内）。
- B4：再検証で、時間切れの後（と、確認中の表示の直後に確認が終わる競合）にも同じ登録へ落ちると分かった。確認の答えを `FolderProbe(Folder, Unsure)` にし、時間切れのときは `Unsure`：空のペインは効果 None で受けず（「フォルダを確かめられませんでした」）、登録へ流さない。結果は `IsCompletedSuccessfully` で読む（失敗した確認はフォルダなし扱い）。
- B4：§5.4 の「先頭 64 個」の上限はやめた（65 個目以降にしかフォルダが無いドラッグが開けなくなるため）。項目ごとに `FolderExistsAsync`（1 回に 1 スレッド）を呼ぶ代わりに、`SourceProbe.FirstFolderAsync` を足し、1 本のスレッドで全部の項目を順に見る（時間切れのあとは次の項目で止まる）。
- B4：`using System.IO` を外し、`FolderDeck.Core.Infrastructure`（`AppLog`）を足した。

### 9.3 見送ったもの

- 項目の種別を `OutgoingDrag` に持たせる案（§5.4。変更が広がる）。
- B3：F5 の時点で読み込み中のアイコンは、`Clear` の後に古いまま書き戻されることがある（レビューの指摘。推定でまれ。世代番号で直せる）。
- B2 の周辺：`PaneView.ScrollWhenReady` が `BeginInvoke(Loaded)` で待たせたスクロールは、同じ同期処理の中で後から来た `ScrollTo(0)` を上書きしうる（レビューの指摘。到達する手順は未確認。`DetailsListView` も同じ）。本 SOW の範囲外。

### 9.4 検証

- ビルド：`dotnet build src/FolderDeck.App -c Debug -o <scratch>` で警告 0・エラー 0。実行中の FolderDeck（Debug）が `binDebug` を掴んでいたため、出力先を変えた。`FolderDeck.sln` のビルドはアプリを終了してから行う。
- 自動テスト：追加 0 件（§6）。Core は変更なしのため実行していない。
- 敵対的レビュー：B1〜B4 を 1 件ずつ独立に検証した。B1・B2・B3 は不具合なし。B4 は上記の 1 件（修正済み）。直した B4 の再検証で時間切れの経路の 1 件（修正済み）と、軽いもの 2 件（下記）。
- 手動確認（§6 の表）：**未実施**。
- 残るリスク：B4 の「確認中…」の印は、ポインターを動かさないと次の DragOver が来ず、更新されない可能性がある（OLE は止まっていても DragOver を定期的に呼ぶ想定。未確認）。応答の遅い共有で、ファイルだけのドラッグにも最長 2 秒「確かめています…」が出る。確認を待つ間（最長 2 秒）に別のペインを選ぶ・カスケードを開くなどすると、確認が済んで開くときに操作中のペインが替わり、カスケードが閉じる（`OpenInEmptyPaneAsync` の既存の動き。ペインが閉じた・グループを替えたときは開かない）。項目がとても多いドラッグ（ローカルでも 2 秒で見終わらない数）は、フォルダが後ろにあると空のペインに落とせない（推定で数万個以上。未計測）。
