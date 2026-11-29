# SOW：敵対的レビューで見つかった無駄の削減（メモリ・描画・重複コード）

- 作成日：2026-11-29
- 対象：FolderDeck v0.8.1（`feat/preview-info-group-close` 7419219。`main` は 0b3075b）
- 状態：実装済み（§10）。§5 の差分は**提案差分**で、実装との違いは §10。対象が大きいものは変更対象と方針だけを書く
- 作業ブランチ（案）：段階ごとに切る（§8）。`chore/remove-dead-code`、`perf/auto-refresh-alloc`、`perf/card-grid-row-reuse`、`perf/hidden-screen-memory`、`refactor/reorder-drag`、`refactor/shell-fileop-helpers`
- 元：2026-11-28 の敵対的レビュー。不具合 4 件は [SOW_20261129_review_defect_fixes.md](SOW_20261129_review_defect_fixes.md)（以下「不具合の SOW」）で扱い、本 SOW はその §3.2 の対象外にしたものを扱う

## 1. 目的

誤った動作ではないが、メモリ・UI スレッドの時間・保守の手間を無駄にしている箇所を減らす。段階は互いに独立で、効果と危険の小さい順に並べる。どの段階も単独で入れられ、途中でやめられる。

## 2. 背景（レビューで確認した事実）

「確認」は該当コードを読んだもの、「推定」は量や体感。実測はどれも未実施（§6 で段階の前後に測る）。

### 2.1 メモリ

| # | 内容 | 根拠 | 影響（推定） |
|---|---|---|---|
| M1 | 自動更新で変化がなくても全パスの集合を作る | `ListingChanges.Compare` の同一の経路が `HashSet<string>` を全件ぶん作る。`PaneViewModel.ApplyPolledListing` は `delta.IsEmpty` で戻り、`Reusable` を読まない。変化なしでも `_shownListing = fresh` に替えるので、カードが古い `FullPath` を持ったまま新しい一覧も残る | 5 万件のフォルダで 5 秒ごとに数 MB の確保（Large Object Heap＝85 KB 以上のオブジェクト用ヒープ）。分割表示はペイン数ぶん |
| M2 | 隠した画面がサムネイルと子フォルダの一覧を上限の外で持つ | `MainWindow.HideScreen` は `Collapsed` にするだけで `Unloaded` にならず、`CardViewModel.Unrealize` が呼ばれない。`KeptViewBudget = 12` は画面の数だけを見る。`ThumbnailService` の上限（512 件 / 192 MB）はこの分を数えない。overview §7 にも「サムネイルも持ち続ける」とある（意図した設計） | 画像フォルダのタブを多数順に開くと 150〜600 MB |
| M3 | 常駐で隠れている間、何も手放さない | `MainWindow.HideToTray` → `MainViewModel.OnWindowHidden` は保存とタイマーの停止だけ | サムネイル最大 192 MB と M2 の分が、隠れている間ずっと残る |
| M4 | シェルのサムネイル 1 枚ごとに画素の配列を新しく確保 | `ShellInterop.ReadTopDown32` の `new byte[width * 4 * height]`、`OfficeCover` も同じ。`ImageDecoder.ToMemory` は `ArrayPool` を使っている | 動画・Office の多いフォルダのスクロールで、1 枚 2〜4 MB の確保が続く |
| M5 | 拡張子共通のアイコンがサムネイルの枠を使う | `ThumbnailService` が、拡張子共通のアイコン（同じインスタンス）をファイルごとのキーで `LruCache` に入れる | テキスト 600 個のフォルダを 1 回スクロールすると、ほかのタブのサムネイルが全部追い出される |
| M6 | `FolderListingCache` の期限切れが次の列挙の完了まで残る | `Trim` は `Complete` からだけ。重さは `min(件数, 予算/4) + 1` で頭打ち | 100 万件級のフォルダを見たあと、常駐中は無期限に残る。頻度は低い |
| M7 | カードごとの文字列の重複 | `CardViewModel` が `Path.GetFileName` で名前を作り直し（`FsEntry.Name` と重複）、拡張子もカードごとに新しい文字列 | 10 万件で 10 MB 前後 |

### 2.2 描画

| # | 内容 | 根拠 | 影響（推定） |
|---|---|---|---|
| R1 | 1 件の変化でも表示中のカードのビューを全部作り直す | `CardGrid.Rebuild(force: true)` が毎回 `CardRow` を全行 new して `ItemsSource` を替える。捨てられた `CardView` の `Unloaded` → `Unrealize` がサムネイルと一覧を手放し、新しい `CardView` の `Loaded` → `Realize` で取り直す。`ApplyPolledListing` のコメント「thumbnails, counts and covers stay」は表示中のカードについて実装と違う | ダウンロード中のファイルがあるフォルダで、自動更新のたびに 60 枚前後の作り直し。同じ経路：サブフォルダの検索のバッチ、ピンの変更、`RemoveCard` |
| R2 | サブフォルダの検索のバッチごとに全件を並べ直し・絞り直す | `PaneViewModel.AddDeepCards` が `_deepCards` 全体（最大 5,000 件）を `OrderBy`、`Show` が直下の全カードを `NameSearch.Apply` で絞り直す。そのあと R1 | 直下 5 万件のフォルダの検索中、毎秒 UI スレッドで全件処理 |
| R3 | 矢印キー 1 回で全カードの走査が約 7 回 | `MainViewModel.MoveCursor` → `PaneViewModel.SelectableKeys`（N 件のリスト）→ `SelectionModel.MoveCursor` の `IndexOf` → `ApplyCursorFlag` → `ApplyItemFlags` → もう一度 `ApplyCursorFlag` → `CardGrid.BringItemIntoView` の線形検索 | 10 万件でのキーリピートで効く。1 万件以下は体感なしの見込み |
| R4 | 詳細表示の行が、出していない追加の列 10 個分を常に作る | `DetailsRowView` が行ごとに `ColumnDefinition` 10、バインド 20、`TextBlock` 10、`Style` 10 を作る | 行の生成の時間と、保持中の画面のメモリ |
| R5 | 自動更新の比較と並べ替えが UI スレッド | `ApplyPolledListing` の中で `Compare`、辞書の構築、並べ替えモードなら全件 `OrderBy` | 数万件のフォルダで変化があるたびに引っかかる |

### 2.3 重複・未使用のコード

| # | 内容 | 場所 |
|---|---|---|
| C1 | 未使用のメンバー（参照 0 を `rg -w` で確認） | `ShellClipboard.ClearIfOwned`、`ShellInterop.IidShellItemImageFactory`、`ThumbnailService.TryGetCached`、`CardView.ThumbAreaElement` / `RefreshHot`、`RenameEditor.Commit()`、`CardViewModel.HasChildren` / `SetKind`、`PreviewKinds.IsText`、`CoverFinder.OrderNatural`、`NativeMethods.txt` の `DeleteObject` / `CoInitializeEx` / `CLIPBOARD_FORMAT` / `SHParseDisplayName`、`Styles.xaml` の `Size.Font` |
| C2 | 自動スクロールの計算が Core の再実装 | `CardGrid.AutoScrollStepSize` と `DetailsListView` の同名メンバーは、`EdgeScroll.OutsideStep(y, height, inset: zone, ramp: zone, max)` と同じ式（`MarqueeSelector` は Core の方を使っている） |
| C3 | 並べ替えドラッグ一式の複製 | `CardGrid.xaml.cs` と `DetailsListView.xaml.cs` の `RunReorderDrag`、`OnReorder*`、`UpdateDropTarget`、`UpdateAutoScroll`、`AutoScrollStep`、`FindDescendant`、アドーナー、`ScrollTo`、`AttachScroll`、`BeginMarquee`、`CancelMarquee`（約 280 行 × 2）。違いは `HitTestInsertion` とアドーナーの角丸だけ。不具合の SOW の B2 はこの複製のずれ |
| C4 | Shell 層の小物の複製 | `IsCancel` と HRESULT の定数（`RecycleBin`、`FileTransfer`）、`Release(object?)`（`RecycleBin`、`FileTransfer`、`ShellContextMenu`、`ExplorerTabs`）、`Exists(path)`（`RecycleBin`、`FileTransfer` に 2 つ、`ShellFileOps`、`MainViewModel` に 2 か所、`ShellLinks`） |
| C5 | `IFileOperation` の準備と後始末の定型が 7 メソッド | `RecycleBin.Move` / `Restore`、`FileTransfer.RunGroup` / `MoveBack`、`ShellFileOps.Rename` / `RunRenames` / `NewFolder`。`RecycleBin.Move` は `ShellFileOps.Perform` と同じ処理を手書き |
| C6 | `IFileOperationProgressSink` の空の実装が 5 クラス | `RecycleBin.Sink`、`FileTransfer.MoveBackSink` / `Sink`、`ShellFileOps.Sink` / `ManySink`。16 メソッド中 13〜15 個が空（合計約 280 行） |
| C7 | `_fileOpBusy` のガードが 11 か所 | `MainViewModel.cs`（10 か所）、`MainViewModel.FileHistory.cs`。解除を忘れると全ファイル操作が止まるフラグ |
| C8 | `MainViewModel` の重複と肥大 | `DropAsync` と `LinkDropAsync` の前半が同文、`OnActivatedAsync` が `RemainingAsync` を再実装。自動更新（約 265 行）と名前の変わったフォルダへの追従（約 200 行）は専用のフィールドを持つまとまり |
| C9 | テストが出荷されない方を検証 | `SelectionModel.InOrder` / `TargetsOf` はテストからだけ使われ、アプリは同じ規則を `MainViewModel.SelectionTargets` と `PaneViewModel.SelectedCards` に別に書いている |

## 3. 範囲

### 3.1 対象

| 段階 | # | 内容 | 危険 |
|---|---|---|---|
| 1 | C1 | 未使用のメンバーを消す | なし |
| 1 | C2 | 自動スクロールの計算を `EdgeScroll.OutsideStep` に替える | 小 |
| 2 | M1 | 変化なしの比較で集合を作らない、一覧を替えない | 小 |
| 2 | M5 | 拡張子共通のアイコンをサムネイルのキャッシュに入れない | 小 |
| 2 | M4 | シェルの画素の配列を `ArrayPool` から借りる | 小 |
| 2 | M7 | カードの名前と拡張子の文字列を共有する | 小 |
| 3 | R1 | `CardGrid.Rebuild` で中身の同じ行を使い回す | 中 |
| 3 | R2 | 検索のバッチは新しい分だけ並べてマージする | 中 |
| 4 | M2 | 隠した画面のカードを、時間または合計の大きさで手放す | 中 |
| 4 | M3・M6 | 常駐で隠れて数分後にキャッシュを手放す | 中 |
| 5 | C3 | 並べ替えドラッグを 1 つのクラスへ | 中（手動確認が多い） |
| 6 | C4・C5 | Shell 層の小物と `IFileOperation` の定型をまとめる | 中（COM） |
| 6 | C7 | `_fileOpBusy` を `using` のスコープへ | 小 |
| 6 | C8 | `MainViewModel` の重複を消し、2 つのまとまりを partial へ移す | 小（移動だけ） |

### 3.2 対象外（見送り。理由つき）

| # | 理由 |
|---|---|
| R3（矢印キーの走査） | 1 万件以下で体感がない見込み。パス → 位置の辞書は `Cards` の差し替えのたびに作る費用がかかる。実測（§6）で 10 万件のフォルダが重いと分かってから決める |
| R4（詳細表示の非表示列） | 列の表示の切り替えで行を作り直す仕組みが要る。overview §7「隠した列はバインドしない」「見出しと行の列の並び」の不変条件に触れる。効果が未計測 |
| R5（比較をワーカーへ） | M1 と R1 を入れると、変化なしは確保なし、変化ありは作り直しが減る。残りの費用を測ってから |
| C6（空のシンクの基底クラス） | CsWin32 の生成したインターフェイスが、基底クラス経由の COM 呼び出しで通るかが未確認。通らないと実行時にしか分からない。段階 6 で 1 クラスだけ試し、通れば別の SOW にする |
| C9（テスト専用の `SelectionModel` のメンバー） | アプリを Core に寄せるか、Core とテストを消すかの判断が要る（§9 の未決事項） |
| `MainWindow.xaml.cs` の長い関数（`HandleSelectionKey`、`OnPreviewKeyDown`、コンストラクター） | 挙動を変えない分割でも、キーの分岐は overview §7「ショートカットの表と分岐は手で揃える」に触れる。自動テストがなく、得るものは読みやすさだけ |
| 再利用待ちの行コンテナーで `Unrealize` が呼ばれない可能性 | 根拠不足。§6 の計測で `Realize` / `Unrealize` の数を数え、漏れていたら不具合として別に扱う |

## 4. 方針

- **測ってから直す**：段階 2〜4 は、直す前と後に同じ手順で測る（§6）。効果が出ない項目は入れない。
- **挙動を変えない**：利用者から見える違いは、M2・M3 の「隠していた画面・常駐から戻った直後にサムネイルが一瞬抜ける」だけ。
- **既存の仕組みを使う**：`LruCache`、`ArrayPool`、`EdgeScroll`、`ShellFileOps.Perform`、`FileTransfer.IsCancel`。新しい抽象は C3 のコントローラー 1 つと C7 のスコープ 1 つだけ。
- **重複の統合は「片方だけ直す事故」が実際に起きたものを優先**：C3（不具合の SOW の B2 の原因）。C4〜C8 は機械的な置き換えにとどめる。
- 段階 5・6 は不具合の SOW の B2 より後に行う（B2 の 1 行を先に入れ、C3 でその 1 行ごと 1 か所にまとめる）。

## 5. 変更対象と提案差分

以下はすべて提案差分。実装時に周囲のコードと合わなければ、各節の方針を優先する。

### 5.1 段階 1：C1 未使用のメンバーの削除

§2.3 の C1 の表のものを消す。消す前に 1 つずつ `rg -w <名前> src tests` で参照 0 を確かめ直す（`[ObservableProperty]` の生成名と XAML のバインドも見る）。

- `ShellClipboard.ClearIfOwned` を消したら、それだけが使う `GetClipboardOwner` を `NativeMethods.txt` から外す（ほかに使う箇所がないことを確かめてから）。
- `ClearIfOwned` はコメントから参照されている。コメントも直す。
- テストからだけ使われる `TransferRules.CopyCount`、`RockerGesture.IsArmed`、`OfficeText.TextAt`、`FolderListingCache.TryGetFresh` は残す（観測用）。

### 5.2 段階 1：C2 自動スクロール（`CardGrid.xaml.cs`、`DetailsListView.xaml.cs`）

```diff
         double y = TranslatePoint(drag.Pointer, _scroll).Y;
         double height = _scroll.ActualHeight;
         double zone = Math.Min(AutoScrollZone, height / 4);
-        if (zone <= 0)
-        {
-            return 0;
-        }
-
-        if (y < zone)
-        {
-            return -AutoScrollMaxStep * Math.Clamp((zone - y) / zone, 0.15, 1);
-        }
-
-        if (y > height - zone)
-        {
-            return AutoScrollMaxStep * Math.Clamp((y - (height - zone)) / zone, 0.15, 1);
-        }
-
-        return 0;
+        return EdgeScroll.OutsideStep(y, height, inset: zone, ramp: zone, AutoScrollMaxStep);
```

`OutsideStep` は `ramp <= 0` と `height <= 0` で 0 を返すので、消した `zone <= 0` の分岐と同じ。段階 5（C3）を行うなら、この 2 か所は 1 か所になる。

### 5.3 段階 2：M1 変化なしの比較（`ListingChanges.cs`、`PaneViewModel.cs`、`ListingTests.cs`）

```diff
             if (same)
             {
-                var all = new HashSet<string>(StringComparer.Ordinal);
-                foreach (var entry in fresh)
-                {
-                    all.Add(entry.FullPath);
-                }
-
-                return new ListingDelta(all, [], 0, 0, 0);
+                return ListingDelta.Unchanged; // nothing to rebuild: the caller keeps what it shows
             }
```

```diff
     public bool IsEmpty => Added == 0 && Removed == 0 && Changed == 0;
+
+    /// <summary>The two listings are the same: <see cref="Reusable"/> is not filled (nothing is rebuilt from it).</summary>
+    public static ListingDelta Unchanged { get; } = new(new HashSet<string>(), [], 0, 0, 0);
```

`ListingDelta` の `Reusable` の説明に「`IsEmpty` のときは空」と足す。

`PaneViewModel.ApplyPolledListing`：

```diff
         var delta = ListingChanges.Compare(shown.Entries, fresh.Entries);
-        _shownListing = fresh;
         LastListedAt = listedAt;
         if (delta.IsEmpty)
         {
-            return false;
+            return false; // the shown listing stays: the cards hold its strings, the fresh copy is dropped
         }
+
+        _shownListing = fresh;
```

- 実装時に確認：`_shownListing` を替えないことで困る読み手がないか（`SameEntry` は属性を比べないので、`fresh` だけが持つ新しい属性を後で読む箇所があれば替える方を残す）。`rg -n "_shownListing" src/FolderDeck.App/ViewModels/PaneViewModel.cs` で全部見る。
- テスト：`ListingTests.cs` の `Assert.Equal(3, same.Reusable.Count)` は、変化なしで `Reusable` が全件を持つことを確かめている。`Assert.True(same.IsEmpty)` と `Assert.Empty(same.Reusable)` に替える（追加 0 件、変更 1 件）。

### 5.4 段階 2：M5 拡張子共通のアイコン（`ThumbnailService.cs`）

方針：結果が「拡張子共通のアイコン」（`_extensionIcons` から来たもの。`IconCache.HasOwnIcon(ext)` が false で `Mode == ThumbMode.Icon`）のときは `_cache.Set` を呼ばない。次に同じファイルを出すときは `_extensionIcons` が答えるので、シェルへの問い合わせは増えない見込み（実装時に、`_extensionIcons` を引くより前にシェルを呼んでいないかを確かめる。呼んでいるなら順序を入れ替える）。

```diff
-        if (result.Image is not null && (remember || !IsCloudOnlyIcon(path, source, result)))
+        if (result.Image is not null && !IsSharedIcon(path, result) && (remember || !IsCloudOnlyIcon(path, source, result)))
         {
             _cache.Set(key, result);
         }
```

`IsSharedIcon` は新しい private の 3 行（`result.Mode == ThumbMode.Icon && !IconCache.HasOwnIcon(PathTools.ExtensionOf(path))`）。フォルダのアイコンの扱いは実装時に決める（フォルダは `source` で分かる）。

### 5.5 段階 2：M4 シェルの画素の配列（`ShellInterop.cs`、`OfficeCover.cs`）

方針：`ReadTopDown32` の `new byte[width * 4 * height]` を `ArrayPool<byte>.Shared.Rent` に替え、`BitmapSource.Create` へ渡したあと `finally` で `Return` する。形は `ImageDecoder.ToMemory` に合わせる。`BitmapSource.Create(…, Array pixels, …)` は中でコピーするので、返したあとの配列を参照しない（`ToMemory` と同じ前提。実装時に `ToMemory` の呼び方をそのまま写す）。借りた配列は要求より長いので、`stride * height` の長さを明示して渡す。

### 5.6 段階 2：M7 カードの文字列（`CardViewModel.cs`、`PaneViewModel.cs`）

方針：`PaneViewModel.NewEntryCard` から `FsEntry.Name` をそのまま渡し、`CardViewModel` で `Path.GetFileName` をやめる。拡張子は `PathTools.ExtensionOf` の結果を小さな辞書（`ConcurrentDictionary<string, string>`、大文字小文字を区別しない）で共有する。同じ `NewEntryCard` で、ファイルのカードにも `Location with { Rel = JoinRel(...) }` を作って捨てているのをやめる（フォルダのときだけ作る）。

効果が小さい（10 万件で 10 MB 前後の推定）ので、§6 の計測で差が出なければ入れない。

### 5.7 段階 3：R1 行の使い回し（`CardGrid.xaml.cs`、`CardRow`）

方針：`Rebuild` で、新しい行の中身（`CardViewModel` の並び）が同じ位置の古い行と同じなら、古い `CardRow` のインスタンスをそのまま使う。全行が同じなら `ItemsSource` を替えない。違う行があるときは、`ItemsSource` を配列から `ObservableCollection<CardRow>` に替え、違う位置だけ置き換える（`VirtualizingStackPanel` は置き換えた行のコンテナーだけ作り直す）。

```diff
-        var rows = new CardRow[(items.Count + columns - 1) / columns];
-        for (int r = 0; r < rows.Length; r++)
+        int rowCount = (items.Count + columns - 1) / columns;
+        for (int r = 0; r < rowCount; r++)
         {
             int start = r * columns;
             int count = Math.Min(columns, items.Count - start);
-            var cards = new CardViewModel[count];
-            for (int i = 0; i < count; i++)
+            if (r < _rows.Count && _rows[r].Holds(items, start, count))
             {
-                cards[i] = items[start + i];
+                continue; // the same cards in the same places: the row and its views stay
             }
-
-            rows[r] = new CardRow(cards);
+
+            var row = new CardRow(Slice(items, start, count));
+            if (r < _rows.Count)
+            {
+                _rows[r] = row;
+            }
+            else
+            {
+                _rows.Add(row);
+            }
         }
-
-        RowsHost.ItemsSource = rows;
+
+        while (_rows.Count > rowCount)
+        {
+            _rows.RemoveAt(_rows.Count - 1);
+        }
```

- `_rows` は `ObservableCollection<CardRow>` のフィールドで、`RowsHost.ItemsSource` に 1 度だけ入れる。列の数が変わったとき（`_columns` が変わる）は全行が違うので、`_rows` を作り直して `ItemsSource` を替える（今と同じ費用）。
- `CardRow.Holds(items, start, count)` は、数が同じで各位置が `ReferenceEquals` のとき true。
- 先頭に 1 件増えたときは全行がずれるので、全部作り直しになる（今と同じ）。末尾の追加・途中の 1 件の入れ替え・サイズや日時だけの変化（カードが同じインスタンス）は、変わった行だけで済む。
- **前提の確認**：変化のないカードが同じ `CardViewModel` のインスタンスで残ること。`ApplyPolledListing` は `delta.Reusable` のカードを使い回しているので成り立つ見込み。検索の絞り込み（`Show`）とピンの変更でも同じかを実装時に見る。
- **守ること**：`Rebuild` の先頭の `_marquee?.End()` は、行が 1 つでも変わるときだけ呼ぶ。`MarqueeSelector`、スクロール位置の復元（`ScrollTo`）、`BringItemIntoView` が行の位置から計算していないかを見る。overview §7「カードの初回の計測」（`CardView.MeasureOverride` で `CardGrid.Metrics` を入れる）に触れない。
- `ApplyPolledListing` のコメント「thumbnails, counts and covers stay」は、この変更で実装と合う。

### 5.8 段階 3：R2 検索のバッチ（`PaneViewModel.cs`）

方針：
1. `AddDeepCards` は新しいバッチだけを `NaturalComparer` で並べ、並び済みの `_deepCards` とマージする（全体の `OrderBy` をやめる）。
2. `Show` が直下のカードを `NameSearch.Apply` で絞った結果を、検索語と `_orderedCards` が同じ間は覚えておき、バッチのたびに絞り直さない。
3. 表示は R1 が入っていれば、増えた行だけが作られる。

`Show` は `Selection.Prune`、`ApplyItemFlags`、`SelectableKeys` も呼ぶ。選択もカーソルもないときは `SelectableKeys()` と `Cards.Select(c => c.Path).ToList()` を作らない早い戻りを足す。

対象のメンバーが多いので、差分は実装時に書く。先に R1 を入れ、検索中の重さを測ってから 1・2 の要否を決める。

### 5.9 段階 4：M2 隠した画面（`MainWindow.xaml.cs`、`PaneView`、`CardGrid`、`DetailsListView`）

方針（ADR-1）：ビュー（視覚ツリー）は今のとおり残し、カードの持ち物だけを手放す。

- `HideScreen` で隠した時刻を覚える。`TrimKeptScreens` と同じ場所（と、1 分ごとの軽いタイマー。新しく作らず、既存の定期処理に相乗りできるかを実装時に見る）で、隠して 60 秒を過ぎた画面に「カードを手放す」を呼ぶ。
- 「カードを手放す」：その画面の各 `PaneView` のカードの一覧に `Items = null` を入れる（隠れている側のビューに `Items = null` を入れる既存の経路と同じ。行コンテナーが外れて `CardView.Unloaded` → `Unrealize` が走る）。再表示のとき `Items` を入れ直す。スクロール位置は既存の `ScrollWhenReady` で戻す。
- 60 秒以内に戻れば今と同じ速さ（PR #22「keep tab views, press to show」の狙いを保つ）。

実装時に確認：
- `Collapsed` の `ItemsControl` に `Items = null` を入れたとき、`Unloaded` がすぐ来るか、次に表示されるまで来ないか。来ないなら、カードの `Unrealize` をビューを通さずに呼ぶ経路が要る（`_realized` の数え方と合わなくなるので、この場合は方針を見直す）。
- overview §7「ペインのビュー（配置ごとに作ったまま保持 `_keptScreens`・捨てる条件）」を更新する。

### 5.10 段階 4：M3・M6 常駐中の解放（`MainViewModel.OnWindowHidden`、`MainWindow.HideToTray`）

方針：隠れて 5 分後に 1 度だけ、`_services.Thumbnails.Clear()`、`_services.Listings.Clear()`、保持中の画面の `TakeApart`（表示していた画面は残す）を行う。5 分以内に出し直したら取り消す。出し直したときの読み込みは既存の経路に任せる。

- overview §7「常駐モード（止める定期処理）」に、この 1 回の遅延の処理を足す。隠れている間に動くタイマーが 1 つ増える（1 回で止まる）。
- 常駐の狙いは「次の表示がすぐ」。5 分後に手放すと、長く隠したあとの表示は遅くなる。設定にはしない（§9 の未決事項）。
- M6 の「期限切れが残る」は、ここで `Listings.Clear()` を呼ぶことで常駐中の分が消える。表示中の残り（次の列挙まで）は対象外。

### 5.11 段階 5：C3 並べ替えドラッグ（新規 `Views/ReorderDragController.cs`、`CardGrid.xaml.cs`、`DetailsListView.xaml.cs`）

方針：2 つのビューに同文である部分を 1 つのクラスへ移す。

```csharp
// 提案（新規）。名前と引数は実装時に既存のメンバーに合わせる。
internal sealed class ReorderDragController(
    FrameworkElement owner,
    Func<ScrollViewer?> scroll,
    Func<Point, (int Index, Rect Mark)?> hitTestInsertion,
    double markCornerRadius)
{
    public void Run(/* 今の RunReorderDrag の引数 */);
    // OnDragOver / OnDragLeave / OnDrop / OnGiveFeedback、UpdateDropTarget、
    // UpdateAutoScroll、AutoScrollStep、アドーナー（1 つ。角丸は引数）
}
```

- ビューに残すもの：`HitTestInsertion`（行と列の違い）、公開のメンバー（`ScrollTo` など。呼び出し元を変えない）。
- `ScrollTo` / `AttachScroll` / `BeginMarquee` / `CancelMarquee` も同文。同じクラスに入れるか、別の小さなヘルパーにするかは実装時に決める（並べ替えと関係のない責務なので、分ける方を推す）。
- `SidebarView` の並べ替え（アドーナーなし・自動スクロールなし）は対象外。
- overview §2.2 のファイルマップと §3.6（`MoveCard`）に新しいクラスを足す。

### 5.12 段階 6：C4・C5 Shell 層（`RecycleBin.cs`、`FileTransfer.cs`、`ShellFileOps.cs`、`ShellContextMenu.cs`、`ExplorerTabs.cs`、`ShellLinks.cs`）

方針：
- `IsCancel` は `FileTransfer.IsCancel`（internal で、既に `ShellFileOps` が使っている）に寄せ、`RecycleBin` の同名と定数を消す。
- `Release(object?)` と `Exists(path)` は `ShellInterop` に 1 つずつ置き、各クラスの private を消す。
- `RecycleBin.Move` の手書きの実行部分を `ShellFileOps.Perform` の呼び出しに替える。
- `new FileOperation()` → `SetOperationFlags` → `SetOwnerWindow` と、`SHCreateItemFromParsingName` の失敗判定を、小さな static のヘルパー 2 つ（操作を作る、パスから項目を作る）にする。例外フィルター（`COMException or InvalidCastException or …`）は各メソッドに残す（後始末がメソッドごとに違う）。

overview §7「削除はごみ箱へだけ」「コピー・移動は `FileTransfer` だけ」「名前の変更・新しいフォルダーは `ShellFileOps` だけ」の不変条件は変えない（呼び出しの入口は今のまま）。

### 5.13 段階 6：C7 `_fileOpBusy`（`MainViewModel.cs`、`MainViewModel.FileHistory.cs`）

```csharp
// 提案（新規の private メンバー）
private FileOpScope? TryBeginFileOp()   // 忙しければ既存の文言を出して null
// 使い方
using var op = TryBeginFileOp();
if (op is null) { return; }
```

- 11 か所の「`if (_fileOpBusy) { 文言; return; }` → `_fileOpBusy = true` → `try/finally`」を置き換える。
- `await` をまたぐので、`using var` のスコープがメソッドの終わりまで続くことを各箇所で確かめる（途中で解除している箇所があれば、そこは `op.Dispose()` を明示する）。
- 文言が箇所ごとに違う場合は引数で渡す。

### 5.14 段階 6：C8 `MainViewModel`

- `DropAsync` と `LinkDropAsync` の前半（ガード、`CloseCascade`、`ClearPersistent`、長いパスへの変換とエラー文）を private の 1 メソッドへ。
- `OnActivatedAsync` の該当部分を `RemainingAsync` の呼び出しに替える。
- 自動更新のまとまりを `MainViewModel.AutoRefresh.cs` へ、名前の変わったフォルダへの追従を `MainViewModel.Follow.cs` へ、partial のまま移す（中身は 1 文字も変えない）。overview §2.2 の「`MainViewModel` の partial」を更新する。
- 移動だけのコミットと、中身を変えるコミットを分ける（差分を読めるようにするため）。

### 5.15 文書

| 段階 | 文書 | 変更 |
|---|---|---|
| 1 | なし | 未使用のメンバーは overview に載っていない見込み（`rg` で確かめ、載っていたら消す） |
| 2 | overview §3.1 | 変化なしの自動更新は一覧を替えない、を 1 文 |
| 2 | overview §3.2 | 拡張子共通のアイコンはサムネイルのキャッシュに入れない、を 1 文 |
| 3 | overview §3.1・§3.2・§7 | `CardGrid` は行を使い回す（同じカードの行はビューを残す）、行が変わるときだけ範囲選択を終える |
| 4 | overview §7、`docs/specification.md`（常駐モード） | 隠した画面は 60 秒後にカードを手放す、常駐は 5 分後にキャッシュを手放す |
| 5 | overview §2.2・§3.6 | `ReorderDragController` |
| 6 | overview §2.2 | `MainViewModel` の partial の一覧 |

README は変更なし（機能の追加・削除なし）。

## 6. テストと計測

### 6.1 自動テスト

| 段階 | 追加・変更 | 実行 |
|---|---|---|
| 1 | 0 件 | `dotnet build`（警告 0 件）、`--filter Marquee`（`EdgeScroll` のテストがあるクラス。名前は overview §6 で引く） |
| 2 | 変更 1 件（`ListingTests` の変化なしの検証） | `--filter Listing` |
| 3〜6 | 0 件（App 層） | `dotnet build`（警告 0 件） |

Core に入る変更は M1 だけ。ほかは App 層で、自動テストがない。

### 6.2 計測（段階 2〜4 の前後で同じ手順）

`run.bat --data-dir E:\tmp\folderdeck-data` で起動し、ログの `memory:` の行（overview §8）とタスク マネージャーのワーキング セットを記録する。

| 対象 | 手順 | 見る値 |
|---|---|---|
| M1 | 5 万件のフォルダ（`tools` の検証用フォルダの作り方は `docs/development.md`）を表示して 2 分放置 | `memory:` の GC の回数と確保量の増え方 |
| M2 | 画像 200 枚のフォルダのタブを 13 個、順に表示して 2 分待つ | ワーキング セット |
| M3 | 上の状態で閉じて（常駐）6 分待つ | ワーキング セット |
| M4・M5 | 動画・Office・テキストが混ざったフォルダを上から下までスクロール → 別のタブへ → 戻る | 確保量、戻ったときにサムネイルがすぐ出るか |
| R1 | 自動更新 2 秒で、1 秒ごとに追記されるファイルのあるフォルダ（カード 60 枚）を表示 | サムネイルのちらつきの有無、ログの読み込みの行の数 |
| R2 | 直下 5 万件のフォルダでサブフォルダの検索 | 検索中のスクロールと入力の引っかかり、`UiWatchdog` の行 |

効果が出なかった項目は入れず、§10 に理由を書く。

### 6.3 手動確認（段階 3・5・6 は挙動が変わっていないことの確認）

| 段階 | 確認すること |
|---|---|
| 3 | 列の数が変わる幅の変更、カードの大きさの変更、並べ替え、絞り込み、ピン留め、検索、ごみ箱への削除、名前の変更、自動更新での追加・削除、範囲選択中の自動更新、スクロール位置の復元（タブの切り替え・戻る） |
| 4 | 隠して 60 秒以内・以降の再表示（位置、選択、サムネイル）、分割表示の画面、常駐からの出し直し（5 分以内・以降） |
| 5 | カードと詳細表示の両方で：並べ替えドラッグ、端での自動スクロール、挿入の印、ドラッグの中止（Esc・外へ出す）、範囲選択、`ScrollTo` |
| 6 | ごみ箱への削除（1 つ・複数）と元に戻す、コピー・移動・同名の確認の中止、名前の変更（1 つ・複数）、新しいフォルダー、貼り付け、ドロップ、ショートカットの作成。操作中に別の操作を始めて「前の操作が終わってから」の文言が出て、終わったあと次の操作ができること |

## 7. リスクと懸念

| # | 懸念 | 対処 |
|---|---|---|
| 全体 | 14 項目のうち 13 が App 層で、自動テストがない。確認は手動だけ | 段階ごとにブランチとコミットを分け、問題が出たら段階ごと戻せるようにする |
| 全体 | 効果がすべて推定 | §6.2 で先に測る。効果のない項目は入れない |
| M1 | `_shownListing` を替えないことで、属性だけ変わった項目（OneDrive の状態など）の新しい属性が使われなくなる可能性 | 実装時に `_shownListing` の読み手を全部見る。困る読み手があれば、一覧は替えて集合だけ作らない |
| M5 | フォルダや雲のアイコンなど、拡張子共通でないアイコンを誤って外すと、毎回シェルへ問い合わせる | 条件を `_extensionIcons` から来たものだけに限る |
| R1 | 行を使い回すと、行の位置に頼る処理（範囲選択、スクロールの復元、`BringItemIntoView`、ドロップの印）がずれる可能性 | §6.3 の段階 3 を全部行う。ずれたら、その処理の前だけ全部作り直す分岐を残す |
| R1 | 先頭への追加・並べ替えは今と同じ全作り直し。効果は「末尾の追加」「同じ位置の変化」に限る | 仕様として受け入れる。差分の計算（挿入・削除の検出）は本 SOW では行わない |
| M2 | 60 秒を過ぎた画面は、戻ったときサムネイルが一瞬抜ける。PR #22 の「すぐ出る」が弱まる | 60 秒は定数。体感が悪ければ延ばすか、合計の大きさでだけ手放す |
| M2 | `Collapsed` のままでは `Unloaded` が来ず、方針が成り立たない可能性 | §5.9 の確認を最初に行う。成り立たなければ M2 は見送り、`KeptViewBudget` を減らす案（12 → 6）に替える |
| M3 | 長く隠したあとの表示が遅くなる。常駐の狙いと逆 | 5 分は定数。prewarm（既存）で戻せるかを見る |
| C3 | 2 つのビューの細かい違い（座標の基準、アドーナーの層）を見落とすと、片方の並べ替えが壊れる | 移す前に 2 つのファイルを機械的に比べ（`diff`）、違う行を全部書き出してから始める |
| C5 | COM の後始末の順序を変えると、解放漏れや二重解放 | ヘルパーは「作る」だけにし、解放は今の場所に残す |
| C7 | `using var` のスコープが今の解除の位置より長くなり、続けて行う操作（元に戻すの記録など）が「忙しい」で断られる | 各箇所で、解除のあとに別のファイル操作を呼んでいないかを見る |
| C8 | partial への移動で差分が大きくなり、同時に進むほかのブランチと衝突する | ほかの作業のない時期に、移動だけのコミットで入れる |

## 8. 段階と完了条件

| 段階 | 内容 | ブランチ（案） | コミット（案） | 完了条件 |
|---|---|---|---|---|
| 1 | C1・C2 | `chore/remove-dead-code` | `chore: remove unused members` / `refactor: reuse EdgeScroll step` | ビルドの警告 0 件、関連テスト、並べ替えドラッグの自動スクロールの手動確認 |
| 2 | M1・M5・M4・M7 | `perf/auto-refresh-alloc` | `perf: skip set on unchanged poll` ほか項目ごと | §6.2 の前後の値、`--filter Listing`、overview §3.1・§3.2 |
| 3 | R1・R2 | `perf/card-grid-row-reuse` | `perf: reuse unchanged card rows` | §6.2 の R1・R2、§6.3 の段階 3 を全部、overview |
| 4 | M2・M3・M6 | `perf/hidden-screen-memory` | `perf: release hidden screen cards` | §5.9 の確認、§6.2 の M2・M3、§6.3 の段階 4、overview §7、`docs/specification.md` |
| 5 | C3 | `refactor/reorder-drag` | `refactor: share reorder drag` | §6.3 の段階 5 を全部、overview §2.2・§3.6 |
| 6 | C4・C5・C7・C8 | `refactor/shell-fileop-helpers` | `refactor: share shell op helpers` ほか | §6.3 の段階 6 を全部、overview §2.2 |

- 段階 1・2 は不具合の SOW と並行できる（触るファイルが重ならない。`CardGrid.xaml.cs` の C2 と B2 だけ同じファイルの別の箇所）。
- 段階 3 は段階 2 の M1 のあと（変化なしの経路が先に消えていると、R1 の計測が読みやすい）。
- 段階 5 は不具合の SOW の B2 のあと。
- コミットの前に利用者へ確認する。

## 9. 未決事項（利用者の決定が要るもの）

1. 段階 4 の時間（隠した画面 60 秒、常駐 5 分）と、設定にするかどうか。本 SOW の案は定数で、設定にしない。
2. C9：`SelectionModel.InOrder` / `TargetsOf` を、アプリが使うように寄せるか、Core とテストごと消すか。
3. 段階 5・6（重複の統合）を行うかどうか。利用者から見える効果はなく、手動確認の項目が多い。得るものは「片方だけ直す事故」の予防。
4. 対象外にした R3・R4・R5 を、§6.2 の計測に含めて要否を見るかどうか。

## 10. 実装結果

2026-11-29 に段階 1〜6 をすべて実装（`fix/review-defects` 上。段階ごとに実装 → 敵対的レビュー → 指摘の検証・修正）。

**全体**：§6.2 の計測と §6.3 の手動確認は未実施。M7 など「計測で差が出なければ入れない」項目も計測なしで入れた（戻すかは計測後に判断）。`dotnet build` 警告 0・エラー 0、`--filter Listing|Marquee` 16 件合格、`--data-dir` の別データで起動して 10 秒後のログにエラーなし。テストは変更 1 件（`ListingTests` の変化なしの検証。属性だけ違う場合の `Reusable` も空に）、追加 0 件。

| 段階 | 項目 | 提案差分との違い・確認の結果 |
|---|---|---|
| 1 | C1 | 提案どおり。`rg -w` で参照 0 を再確認。`DeleteObject` を外しても CsWin32 が `DeleteObjectHBITMAPSafeHandle` を生成するのでビルドは通る（実行時は未確認） |
| 1 | C2 | 提案どおり |
| 2 | M1 | `_shownListing` の読み手は `Path` と `Entries` の比較だけで、新しい属性を読む箇所はない → 一覧を替えない方を採用 |
| 2 | M5 | `Produce` は `_extensionIcons` より先にシェル（THUMBNAILONLY）を呼ぶ。順序を替えると動画などのサムネイルを失うので、`_cache.Set` を省く代わりに、バイトを数えない別の LRU `_sharedIcons`（4096 件）へ入れる。判定は `_extensionIcons` の保持するインスタンスとの参照の一致（時間切れの代わりのアイコンは従来の LRU へ）。`_extensionIcons` は `GetOrAdd` に替え、競合で別のインスタンスができないようにした |
| 2 | M4 | `ImageDecoder.ToMemory` と同じ形（`fixed` + 長さ指定の `BitmapSource.Create`）。走査の境界を `pixels.Length` から `stride * height` に変更 |
| 2 | M7 | 辞書は `Ordinal`（`ExtensionOf` が小文字化済み）、上限 1024 種類 |
| 3 | R1 | 変わる行が 64 行を超えるとき・列の数が変わったときは、新しいコレクションで `ItemsSource` を 1 回で替える（今と同じ費用）。`Items` が null・0 件も同じ経路 |
| 3 | R2 | 計測なしで 1〜3 を実装。絞り込みの結果の再利用は検索のバッチの経路だけ。早い戻りは `Prune` を飛ばすだけ（`ApplyItemFlags` は切り取りの印と `SelectionText` に要る） |
| 4 | M2 | `Items` にローカル値の null を入れて行を外す方式（推定：`Collapsed` でも子は同期で外れ、`Unloaded` は次の描画で届く。実機未確認）。フォールバック（12 → 6）は使っていない。`TakeApart` はビューを外したあとに `GiveCardsBack` を呼ぶ。**のちに案 4 へ替えた**（下の「範囲外の追加」と ADR-1）：60 秒の `KeptCardsFor` と `_keptCardsTimer` は削除。隠した画面のカードが LRU の外で持つ画像の合計が `hidden_tabs_memory_mb` を超えたときだけ、古く隠した画面から `ReleaseCards` する。`GiveCardsBack` の先に `ScrollTo(0)` する復元（1 行ずれる不具合の対処）はそのまま |
| 4 | M3・M6 | 提案どおり。出し直したとき表示中なら何もしない防御を追加。`--background` の起動（`PrewarmHidden`）でも 5 分のタイマーを掛ける |
| 5 | C3 | `Views/ReorderDragController.cs` と、スクロール・範囲選択の補助 `Views/ItemsViewScroll.cs` に分けた。違い（自動スクロールの帯 56 / 40、印の太さ、`HitTestInsertion`、`MeasureMarquee`）は引数とビュー側に残した |
| 6 | C4 | `ExplorerTabs.Release`（握りつぶす例外が違う）、`ShellContextMenu` のキャンセル判定（意味が違う）、`RecycleBin.ErrorCancelled`（シンクが使う）は残した |
| 6 | C5 | `NewOperation` は設定に失敗したときだけ自分で解放して再送出。`RecycleBin.Move` を `Perform` に替えたので、キャンセル例外が出たのに全件がごみ箱に入った場合は `Canceled` になる（起こりにくい端の場合） |
| 6 | C7 | 途中で解除していた 5 か所は `op.Dispose()` を同じ位置に置いた。ダイアログより前の事前チェックは `if (_fileOpBusy)` のまま |
| 6 | C8 | `MainViewModel.AutoRefresh.cs`、`MainViewModel.Follow.cs` へ移動。カードの大きさ・形・列・サイドバーの幅のメンバーは `MainViewModel.cs` に残した。移動だけのコミットは分けていない |

見送り：C6（§3.2 どおり。1 クラスでの試行もしていない）。

**範囲外の追加（2026-11-29、本 SOW の提案差分にない変更）**：60 秒を過ぎた画面に戻るたびに、行の作り直し・サムネイルの取り直し・スクロール位置の復元が重なって表示が一瞬遅れた（メモリに余裕があっても）。そこで設定を 2 つ足し、M2 の手放す条件を時間から大きさに替えた。

- `thumb_memory_mb`（既定 192＝それまでの定数、32〜4096）：`ThumbnailService` のメモリ上の LRU の上限。OK ですぐ効く（`LruCache.Resize` を追加。下げたら古いものからすぐ追い出す）。件数の上限は `ThumbnailService.CountFor`：192 MB で 512 件に比例し、512 件より下にはしない（下の ADR-2）。
- `hidden_tabs_memory_mb`（既定 128、0〜4096）：隠した画面のカードが LRU の外で持つ画像の合計の上限。OK ですぐ効く（OK のあとに 1 回判定）。
- 前提の確認：`CardViewModel.Thumbnail` は `ThumbnailService.GetAsync` が返し LRU に入れた `ThumbResult.Image` と同じインスタンス（コピーしない。`ShrinkPicture` は LRU に入れる前）。拡張子共通のアイコンは `_extensionIcons` の 1 枚を全カードで共有するので、`HeldImages` に `_extensionIcons` の値も入れて数えない。
- 数え方：`MainWindow.OutsideCacheBytes`。画面のペインの `Cards` を走査し、`Thumbnail` が `ThumbnailService.HeldImages()`（LRU の値と拡張子共通のアイコンを参照で集めた集合）にない画像を、LRU と同じ重さ（`EstimateBytes`：幅 × 高さ × 4）で足す。同じ画面の中の同じ画像は 1 回。画面をまたぐ重複は二重に数える（多めに数え、早めに手放す側に倒れる）。子フォルダの一覧（件数・カバー）は数えない：画像に比べて小さく、`FolderListingCache` に自分の上限がある。
- 判定：`MainWindow.CheckHiddenBudget` → Core の `HiddenScreenBudget.ToRelease`（古く隠した順に、合計が上限に収まるまで選ぶ。手放し済みと、キャッシュの外に何も持たない画面は選ばない。表示中の画面は渡さない）。走査は隠した画面のカードの数に比例し、実体化したカードだけが画像を持つ。
- 判定のタイミング：`HideScreen`、`TrimKeptScreens`、設定の OK（`ApplyHiddenTabsMemory`）、LRU が追い出したとき（`LruCache` の `evicted` → `ThumbnailService.Evicted`。ワーカーのスレッドから来るので `Interlocked` で 1 回だけ `Dispatcher` の `Background` に投げてまとめる）。常駐 5 分後の解放（M3）はそのまま。
- 解放のたびに `AppLog.Info` に `hidden tabs: released [タブ名] holding x MB outside the thumbnail cache; y MB left, limit z MB` を出す。
- テスト：`HiddenScreenBudgetTests` 2 件を追加、`StoreTests` の既定値と範囲外の 2 件に新しいキーを追加。
- 実機の測定（タブ 1 つで private 436 MB のうち GC の外が約 280 MB、`thumb_memory_mb` を 32 に下げてもワーキング セットは約 30 MB しか減らない）を受けて、診断を追加：F5 と `thumb_memory_mb` を下げた OK の 5 秒後に、UI が暇なときに完全な GC を 1 回強制し、前後の `memory:` を `memory gc:` として出す（`AppServices.CollectWhenIdle`）。サムネイルの画素はネイティブのメモリで、GC のファイナライザでしか戻らず、アプリは GC を起こさないため。結果で、追い出し後に GC を促す修正（回収待ちが主因のとき）か、固定費の内訳の調査（VMMap）かを決める。
- 診断の結果（2026-11-29 11:32、Debug 版、タブ 1 つ、F5 のあと）：強制 GC に 187 ms、それまでの gen2 GC は 250 回。前後で ws 443 → 437 MB、private 337 → 332 MB、gc committed 85 → 80 MB と、戻ったのは約 5 MB だけ。**回収待ちの仮説は棄却**（GC は普段から走り、追い出した画像はその場で回収されている）。キャッシュを 32 MB に下げて約 30 MB しか減らなかったのも回収待ちではない。GC の外（private − gc committed）は起動直後（10:54、86 − 28 ≈ 58 MB）から使ったあと約 230 MB（310 − 80）へ約 170 MB 増えたまま残り、サムネイル（29 MB）でも GC でも説明できない。残る候補（推定）：デコード・シェルのサムネイル取得で膨らんだネイティブのヒープが OS に返らない、WPF の描画と GPU ドライバーの確保、シェル拡張・コーデックのキャッシュ。コードからは絞れず、VMMap の内訳（Heap か Private Data か）が要る（未実施。導入は利用者の判断）。
- 診断は外した（F5 のたびに 187 ms 止まり、役目を終えたため）。`AppServices.CollectWhenIdle` と呼び出し 2 か所を削除。GC を促す修正は入れない。
- VMMap の比較（2026-11-29 11:40 起動直後 → 11:43 使ったあと、タブ 1 つ・サムネイル 17 MB）：private の増加は Heap（NT ヒープ）+73 MB（15.8 MB のセグメント 10 個がそれぞれ 1.6〜13.6 MB だけ使用＝断片化）、Private Data +63 MB（32 MB の予約 7 個を一部コミット。出どころは不明）、Managed Heap +51 MB。サムネイルを手放した分（171 → 17 MB）は約 185 MB が返っている。
- 実験：`app.manifest` に `heapType`＝`SegmentHeap`（Windows 10 2004 以降）を追加。同じ手順で測り直し、Heap の増加が減れば採用、減らなければ戻す（未測定）。懸念：確保の速さの変化、プロセス内のシェル拡張・コーデックとの相性。Private Data の 32 MB の分には効かない見込み。
- 実験の結果（2026-11-29 12:21〜12:24、`thumb_memory_mb` 32 のまま）：Heap +118 MB、Managed Heap +97 MB、Private Data +75 MB で、減らなかった（一覧が多く条件は揃っていない）。Heap の 16 MB の塊はコミットとワーキング セットがほぼ同じで、断片化ではなく使われている量。サムネイルは 31 MB に抑えられていたので、Heap の増加はサムネイルの画素ではない。使ったあとに新しく読み込まれた DLL にシェル拡張（`msoshext.dll`、`vsfilehandler_64.dll` など）と描画（`d3d11.dll`、`d2d1.dll`）があり、シェルのサムネイル・アイコンの取得がプロセス内で確保している分と推定（未確認）。**SegmentHeap は戻した**。次の切り分け：JPEG だけのフォルダ（アプリが自分でデコードし、シェルを通らない）と、動画・Office が混ざるフォルダでの Heap の増え方の比較。

**残る確認**：§6.2 の計測、§6.3 の手動確認（段階 3〜6）。とくに M2 の `Unloaded` が届くか、M4 のサムネイルの色・向き、C5 のごみ箱への削除と元に戻す。

## ADR-1：隠した画面はビューを残し、カードの持ち物だけを手放す

- 状況：PR #22 で、タブの切り替えを速くするために画面（ペインのビューの組）を作ったまま隠して持つようにした（`_keptScreens`、最大 12）。隠した画面のカードはサムネイルと子フォルダの一覧を持ち続け、サムネイルのキャッシュの上限（192 MB）の外になる。
- 選択肢：
  1. 今のまま（速いが、メモリは画面の数に比例）。
  2. 画面の上限を減らす（12 → 6）。単純だが、7 つ目以降の切り替えが遅くなる。
  3. 隠して一定時間後に、ビューは残してカードの持ち物（サムネイル・一覧）だけを手放す。
  4. 画面ごとの大きさを数え、合計の予算を超えたら古い画面から手放す。
- 決定：4（キャッシュの外の分だけを数える。上限は設定 `hidden_tabs_memory_mb`、既定 128 MB）。はじめは 3（60 秒）で実装したが、60 秒を過ぎた画面に戻るたびに表示が一瞬遅れ、メモリに余裕があるときにも遅れた。重さの本体はサムネイルで、LRU に残っている画像は画面を手放しても減らないので、LRU から追い出された分だけを数えれば、手放して実際に減る量で判定できる。
- 影響：上限内なら何分隠しても戻ったときに遅れない。上限を超えたときだけ古く隠した画面が手放し、その画面は戻った直後にサムネイルが一瞬抜ける。0 にすると、追い出された画像を持つ画面はすぐ手放す（3 より手放しやすい）。

## ADR-2：メモリ上のサムネイルの件数の上限は、バイトの上限に比例させる（512 件を下限）

- 状況：`thumb_memory_mb` を設定にしたが、LRU には件数の上限 512 もあり、MB を大きくしても 512 件で先に止まる。
- 選択肢：1. 512 件のまま。2. 件数の上限をなくし MB だけにする。3. MB に比例させる。
- 決定：3（`CountFor`：192 MB で 512 件の比、512 件を下限）。192 MB ÷ 512 件 ≈ 0.375 MB は 256 px のサムネイル 1 枚ほどで、既定では今と同じ。`LruCache` は辞書と連結リストで 1 件あたり O(1)・数百バイトなので、件数を増やす費用は小さい。2 にしなかったのは、重さを 1 KB と見積もるアイコン（`BitmapSource` でない画像）が MB に届かず際限なく溜まるのを件数で止めるため。512 件を下限にしたのは、上限を小さくしたときにアイコンや小さい画像が件数で先に追い出されないため。
