# SOW：フォルダのタブの「手動」でのドラッグ並べ替え

- 作成日：2026-11-29
- 対象：FolderDeck（`fix/review-defects`。前の作業はインデックスに入ったまま、未コミット）
- 状態：**実装済み（未コミット・実機確認は未実施）**。§5 の差分は**提案差分**（実装前に書いたもの）のまま残す。実装済みの内容と提案との違い（レビューの指摘の反映を含む）は §9
- 作業ブランチ（案）：`feat/folder-manual-order`（`fix/review-defects` のコミット後に切る）
- 元：利用者の報告「並べ替え手動の時の D&D で移動操作はできなかった（以前のリリース版でも）。よく使う項目ではちゃんと動いているので、こちらの実装に合わせる」

## 1. 目的

フォルダのタブで並び方が「手動」のとき、最近の履歴・よく使う項目の一覧と同じ操作（カードをドラッグして入る位置に落とす）で順番を入れ替えられるようにする。並べた順は表示中のフォルダごとに保存し、開き直し・再読み込み・自動更新のあとも残す。

## 2. 背景（確認した事実）

「確認」はコードを読んだもの。実機での再現は未実施（利用者の報告による）。

| # | 事実 | 根拠 |
|---|---|---|
| F1 | 並べ替えのドラッグは固定タブの最上位だけ | `PaneViewModel.CanReorder => IsFixedTab && IsTop && _baseIsTop && !IsLoading`。`MainViewModel.CanReorder(card)` は `card.IsTopLevel`（`ItemContext.TopCard`）も要る。フォルダの中のカードは `ItemContext.InnerCard` |
| F2 | 並べ替えの形式を付けるのは 1 枚のドラッグで `CanReorder` のときだけ | `MainWindow.ItemDrag`：`reorder = targets.Count == 1 && _vm.CanReorder(vm)` → `FileDragOut.CreateData(paths, reorder)` → `ActiveList.RunReorderDrag` → `MainViewModel.MoveCard` |
| F3 | ドロップ後の流れ | `MoveCard` → `ItemFilters.MergeShownOrder(tab.OrderedCards, cards, tab.IsShown)`（隠れた項目の位置を保つ）→ 「手動」以外なら `SaveSortMode(Manual)` と「並び順を「手動」に切り替えました。」→ `PaneViewModel.SetBaseOrder` → `SaveManualOrder`（`CardOrderStore.Set`：表示中のパス + 以前保存して今は無いパス） |
| F4 | 保存先は `card_order.json` の `recent` / `frequent`（パス、各 1000 件） | `CardOrderStore`（`CardOrderDocument { Version, Recent, Frequent }`）。読み込みの検証は `d.Recent is not null && d.Frequent is not null` |
| F5 | 読み込み時の適用は `ManualOrder.Apply`（新しい項目は既定の順で直前の項目のすぐ後ろ、前が無ければ先頭。比較は `PathTools.Comparer` = `OrdinalIgnoreCase`） | `PaneViewModel.LoadRecentAsync` / `LoadFrequentAsync` |
| F6 | フォルダの中の基準の順は `FolderListing` の順（フォルダ→ファイル、名前順）そのまま | `LoadFolderAsync` と `ApplyPolledListing` が `ShowCards(cards, isTop: false)` |
| F7 | 「手動」は比較子なし（`CardOrdering.ComparerFor` が null）なので `Ordered` は基準の順を返す。`InsideFolder`（フォルダを先・後ろに固める）は比較子があるときだけ | `PaneViewModel.Ordered` |
| F8 | ピン留め：並び方があるときは `SortKeepingPinned` で基準の順の位置に固定。「手動」以外でピン留めすると `KeepInPlace` → `PlaceInBase` で表示中の位置へ移し、保存済みの並びがあるときだけ保存 | `MainViewModel.KeepInPlace`（`!tab.CanReorder` で何もしない → 今のフォルダのタブでは、ピン留めしたカードは既定の順の位置へ跳ぶ） |
| F9 | 「手動の並びをリセット」は固定タブだけ（どの階層でも）。フォルダのタブには出ない | `MainViewModel.ShowResetManualOrder` / `CanResetManualOrder` / `ResetManualOrderAsync`、`MainWindow.OnSortClick`、`ContextMenuFactory.SortEntry`、`SortModeLabels.ResetManualTip` |
| F10 | 並べ替えのドラッグ中は、一覧（`CardGrid` / `DetailsListView`）の上の DragOver / Drop を `ReorderDragController` がすべて処理済みにする。フォルダのカードの上でも並べ替えになり、ウィンドウの `FolderDropOf`（フォルダへの移動・コピー、Ctrl での複製）には来ない | `ReorderDragController.OnDragOver` / `OnDrop`。今のフォルダのタブでは並べ替えの形式が無いので、フォルダのカードへの移動・空きへの Ctrl 複製はウィンドウが受けている |
| F11 | 検索：`IsShown` に検索が入っている。サブフォルダの検索の結果（`_deepCards`）は `Cards` の後ろに足される | `PaneViewModel.Show`、`IsShown` |
| F12 | 名前の変わったフォルダへの追従・フォルダの名前の変更では、ピン・履歴・手動の並びは古いパスのまま残る | `docs/specification.md` の該当の注記（「古いパスのまま残ります」） |
| F13 | 古い exe は `card_order.json` の知らないキーを読み飛ばす（`System.Text.Json` の既定）が、保存するとき書かない | `CardOrderStore.Serialize` は `Version` / `Recent` / `Frequent` だけを書く |

## 3. 範囲

### 3.1 対象

| # | 内容 |
|---|---|
| S1 | フォルダのタブの、表示中のフォルダ（タブの今の場所）での並べ替えのドラッグ。カード表示・詳細表示とも |
| S2 | 並びをフォルダごとに `card_order.json` へ保存し、読み込み・再読み込み・自動更新・戻る/進む・起動時の復元で当てる |
| S3 | 検索中（サブフォルダの検索でないとき）の並べ替えで隠れた項目の位置を保つ（固定タブと同じ `MergeShownOrder`） |
| S4 | 「手動」以外でのドラッグは「手動」に切り替えて同じメッセージ |
| S5 | ピン留め：並び方があるときの固定と、`KeepInPlace`（表示中の位置のまま固定）をフォルダのタブにも効かせる |
| S6 | 「手動の並びをリセット」をフォルダのタブにも出す（保存した並びがあるときに選べる） |
| S7 | 並べ替えのドラッグ中でも、フォルダのカード・行の中ほどに落とせばそのフォルダへ移動・コピー（Ctrl / Shift / Alt を押していれば、従来どおりウィンドウのドロップ） |
| S8 | アプリの中での名前の変更（1 件）で、そのフォルダの保存した並びの名前も替え、位置を保つ |

### 3.2 対象外（理由つき）

| 内容 | 理由 |
|---|---|
| 固定タブで開いたフォルダの中（最近の履歴 › フォルダ） | 依頼はフォルダのタブ。固定タブの「リセット」はどの階層でも最上位の並びを消す仕様で、同じメニューに 2 つの意味が混ざる。§8 の 1 |
| カスケードの一覧、サブフォルダの検索の結果のカード | カスケードはタブの並び方を使わない（常に `FolderListing` の順）。検索の結果は別のフォルダの項目で、並びの持ち主が無い |
| 複数選択のドラッグでの並べ替え | 固定タブも 1 枚だけ（F2）。合わせる |
| フォルダの名前の変更・追従での保存した並びの付け替え | ほかのストア（ピン・履歴）と同じく古いパスのまま残す（F12）。上限で自然に消える |
| まとめての名前の変更（`RenameManyAsync`）の位置の保持 | 1 件の変更で足りるか見てから。§8 の 3 |
| 固定タブの最上位に S7（フォルダのカードの中ほどへの移動）を入れること | 参照している実装（固定タブ）の挙動を変えない。§8 の 2 |

## 4. 方針

1. **固定タブの流れをそのまま使う**。`ItemDrag` → `RunReorderDrag` → `MoveCard` → `SetBaseOrder` → `SaveManualOrder` は変えず、分岐の条件（`CanReorder`）と保存先（`OrderListOf` の代わりの「並びの持ち主」）だけをフォルダのタブへ広げる。
2. **規則は Core に置く**（overview §3.6「App 側で再実装しない」）。保存の形と上限は `CardOrderStore`、新しい項目の入る位置は既存の `ManualOrder.Apply`（キーを名前にするだけ）。
3. **フォルダの基準の順** = `ManualOrder.Apply(一覧の順, 保存した名前, カードの名前)`。保存が無ければ今と同じ（フォルダ→ファイル、名前順）。「手動」では比較子が無いので `InsideFolder` は通らず、フォルダとファイルを混ぜて並べられる。ほかの並び方は今までどおり基準の順の上に掛ける（同順は手動の順）。
4. **ドラッグで消えるもの（フォルダへのドロップ、Ctrl の複製）を残す**：並べ替えのドラッグ中、フォルダのタブではフォルダのカード・行の中ほどと、修飾キーを押している間は `ReorderDragController` が処理せずウィンドウへ渡す。
5. 前回のレビューで `ReorderDragController` に一本化したので、印・自動スクロール・イベントの変更は 1 か所で済む。

## 5. 変更対象と提案差分

以下はすべて**提案差分**（実装前）。名前・細部は実装時に変わりうる。

### 5.1 `CardOrderStore`（`src/FolderDeck.Core/Stores/CardOrderStore.cs`）

保存の形（ADR-1）：

```json
{
  "version": 1,
  "recent": ["C:\\…"],
  "frequent": ["C:\\…"],
  "folders": [
    { "path": "E:\\仕事\\案件", "names": ["b.txt", "資料", "a.txt"] }
  ]
}
```

- `folders` は最後に並べたフォルダが先頭（最近の順）。`path` は `PathTools.NormalizeOrSelf`、比較は `PathTools.Comparer`（大文字小文字を区別しない）。`names` はそのフォルダの項目の名前（`FsEntry.Name`）。重複なし（大文字小文字を区別しない）、空・`\` を含むものは捨てる。
- 上限：`MaxFolders = 100`（超えたら最も古く並べたフォルダから捨てる）、`MaxFolderEntries = 3000`（先頭から。超えた分は §5.3 の規則で既定の順の直前の項目の後ろへ入る）。
- `version` は 1 のまま。読み込みの検証に `Folders` を**入れない**（キーの無い古いファイルを壊れたと見なさない）。

```diff
+public sealed class FolderCardOrder
+{
+    public string? Path { get; set; }
+    public List<string?>? Names { get; set; } = [];
+}

 public sealed class CardOrderDocument
 {
     public int Version { get; set; } = 1;
     public List<string?>? Recent { get; set; } = [];
     public List<string?>? Frequent { get; set; } = [];
+    /// <summary>Per-folder drag orders of folder tabs, most recently set first (absent in files of earlier versions).</summary>
+    public List<FolderCardOrder?>? Folders { get; set; } = [];
 }
```

```diff
 public sealed class CardOrderStore : StoreBase
 {
     public const int MaxEntries = 1000;
+    public const int MaxFolders = 100;
+    public const int MaxFolderEntries = 3000;
+
+    // Most recently set first; keys normalized, compared with PathTools.Comparer.
+    private List<(string Path, List<string> Names)> _folders = [];
+
+    /// <summary>The saved entry names of <paramref name="folder"/> in order (empty when none).</summary>
+    public IReadOnlyList<string> GetFolder(string folder) { … }
+
+    public bool HasFolderOrder(string folder) { … }
+
+    /// <summary>
+    /// Replaces the order of one folder (cleaned, capped) and makes it the most recent one; drops the
+    /// oldest folders over <see cref="MaxFolders"/>. An empty list removes the folder. False when nothing changed.
+    /// </summary>
+    public bool SetFolder(string folder, IEnumerable<string> names) { … }
+
+    public bool ClearFolder(string folder) => SetFolder(folder, []);
+
+    /// <summary>An entry of <paramref name="folder"/> was renamed in the app: it keeps its place. False when not saved.</summary>
+    public bool RenameFolderEntry(string folder, string oldName, string newName) { … }

     public override void Load()
     {
         …
+        var folders = CleanFolders(result.Data.Folders); // null → empty; duplicates: the first (most recent) wins
         lock (Gate)
         {
             _recent = recent;
             _frequent = frequent;
+            _folders = folders;
         }
     }

     protected override byte[] Serialize()
     {
         var doc = new CardOrderDocument
         {
             Version = 1,
             Recent = [.. _recent],
             Frequent = [.. _frequent],
+            Folders = [.. _folders.Select(f => new FolderCardOrder { Path = f.Path, Names = [.. f.Names] })],
         };
```

- 変化が無い `SetFolder` は保存しない（最近の順も動かさない）。

### 5.2 `PaneViewModel`（`src/FolderDeck.App/ViewModels/PaneViewModel.cs`）

```diff
-    /// <summary>Cards can be dragged to a new position: top level only, not while loading.</summary>
-    public bool CanReorder => IsFixedTab && IsTop && _baseIsTop && !IsLoading;
+    /// <summary>
+    /// Cards can be dragged to a new position: the top level of a fixed tab, or the folder a folder tab
+    /// shows (listed, not while the subfolders are searched); never while loading.
+    /// </summary>
+    public bool CanReorder => !IsLoading && (IsFixedTab
+        ? IsTop && _baseIsTop
+        : OrderFolder is not null && _deepRoot is null && _deepCards.Count == 0);
+
+    /// <summary>The folder whose manual order this pane shows and saves: a folder tab's listed folder, else null.</summary>
+    public string? OrderFolder => IsFolderTab && !_baseIsTop && _shownListing is { } shown ? shown.Path : null;
```

基準の順（`LoadFolderAsync` と `ApplyPolledListing` の 2 か所の `ShowCards(cards, isTop: false)`）：

```diff
-        ShowCards(cards, isTop: false);
+        ShowCards(WithSavedOrder(cards, listing.Path), isTop: false);

+    /// <summary>A folder tab's listed cards in the folder's saved drag order (new entries: <see cref="ManualOrder.Apply"/>).</summary>
+    private IReadOnlyList<CardViewModel> WithSavedOrder(List<CardViewModel> cards, string folder) =>
+        IsFolderTab && _services.Stores.CardOrders.GetFolder(folder) is { Count: > 0 } saved
+            ? ManualOrder.Apply(cards, saved, c => c.Name)
+            : cards;
```

- `ApplyPolledListing` は `_shownListing = fresh` より後で呼ぶので `fresh.Path` を渡す。`LoadFolderAsync` は `_shownListing = listing` が `ShowCards` の後なので、`OrderFolder` ではなく引数で渡す（`CanReorder` の判定は読み込みの後なので `_shownListing` が入っている）。
- リセット用（ディスクを読まない）：

```diff
+    /// <summary>The folder's default order again (the listing's), after its saved order was forgotten.</summary>
+    public void ResetToListingOrder()
+    {
+        if (IsLoading || _shownListing is not { } shown) return;
+        var byPath = _baseCards.ToDictionary(c => c.Path, StringComparer.Ordinal);
+        var order = shown.Entries.Select(e => byPath.GetValueOrDefault(e.FullPath)).OfType<CardViewModel>().ToList();
+        SetBaseOrder(order);
+    }
```

- `IsFixedTab` のコメント（「a manual order」）を直す。`CanReorder` の true が増えるので、`KeepInPlace` はフォルダのタブにも効く（S5）。

### 5.3 `MainViewModel`（`src/FolderDeck.App/ViewModels/MainViewModel.cs`）

```diff
-    public bool CanReorder(CardViewModel card) =>
-        card.IsTopLevel && ActivePane.CanReorder && ActivePane.Cards.Count > 1 && ActivePane.Cards.Contains(card);
+    public bool CanReorder(CardViewModel card) =>
+        card.Context is ItemContext.TopCard or ItemContext.InnerCard
+        && ActivePane.CanReorder && ActivePane.Cards.Count > 1 && ActivePane.Cards.Contains(card);
```

（固定タブの中のフォルダは `PaneViewModel.CanReorder` が false。サブフォルダの検索の結果も `InnerCard` だが、検索中は false。）

保存先を「タブの種類」から「ペイン」へ：

```diff
     private void SaveManualOrder(PaneViewModel tab, IReadOnlyList<CardViewModel> shown)
     {
-        if (OrderListOf(tab.Kind) is not { } list)
-        {
-            return;
-        }
-
-        var paths = shown.Select(c => c.Path).ToList();
-        var showing = new HashSet<string>(paths, PathTools.Comparer);
-        var hidden = _services.Stores.CardOrders.Get(list).Where(p => !showing.Contains(p));
-        _services.Stores.CardOrders.Set(list, paths.Concat(hidden));
+        var orders = _services.Stores.CardOrders;
+        if (OrderListOf(tab.Kind) is { } list)
+        {
+            orders.Set(list, WithMissing(shown.Select(c => c.Path).ToList(), orders.Get(list)));
+        }
+        else if (tab.OrderFolder is { } folder)
+        {
+            // names, so the order stays valid for the folder's entries whatever the path spelling
+            orders.SetFolder(folder, WithMissing(shown.Select(c => c.Name).ToList(), orders.GetFolder(folder)));
+        }
     }
+
+    /// <summary>The listed keys, then the saved ones not listed now (moved away, deleted: back in place if they return).</summary>
+    private static IEnumerable<string> WithMissing(List<string> listed, IReadOnlyList<string> saved) { … }

-    private bool HasSavedOrder(TabKind kind) => OrderListOf(kind) is { } list && _services.Stores.CardOrders.HasOrder(list);
+    private bool HasSavedOrder(PaneViewModel tab) => OrderListOf(tab.Kind) is { } list
+        ? _services.Stores.CardOrders.HasOrder(list)
+        : tab.OrderFolder is { } folder && _services.Stores.CardOrders.HasFolderOrder(folder);

-    public bool ShowResetManualOrder => OrderListOf(ActivePane.Kind) is not null;
-    public bool CanResetManualOrder => HasSavedOrder(ActivePane.Kind);
+    public bool ShowResetManualOrder => OrderListOf(ActivePane.Kind) is not null || ActivePane.IsFolderTab;
+    public bool CanResetManualOrder => HasSavedOrder(ActivePane);
```

`ResetManualOrderAsync`：フォルダのタブは `ClearFolder(tab.OrderFolder)` → `Message.Info("手動の並びをリセットしました。")` → `tab.ResetToListingOrder()` → `View?.ScrollTo(0)`。固定タブの経路は今のまま。`KeepInPlace` の `HasSavedOrder(tab.Kind)` を `HasSavedOrder(tab)` に替える。

名前の変更（S8）：`RenameAsync` の成功後、カードが `InnerCard` なら `CardOrders.RenameFolderEntry(PathTools.ParentOf(古いパス), 古い名前, 新しい名前)`。読み直しはその後の既存の `ReloadAfterFileChangeAsync` が行い、新しい名前で同じ位置に入る。

### 5.4 リセットの文言（`SortModeLabels.cs`、`MainWindow.OnSortClick`、`ContextMenuFactory.SortEntry`）

- `ResetManualTip` をタブの種類で選ぶ：フォルダのタブは「このフォルダでドラッグで並べた順を破棄して、既定の順（フォルダ→ファイル、名前順）に戻します。」。2 か所のメニューは `SortModeLabels.ResetManualTipFor(kind)` を使う（`ContextMenuFactory` は今ツールチップを出していないなら文言だけ）。

### 5.5 並べ替えのドラッグとフォルダへのドロップ（`ReorderDragController.cs`、`IItemsView.cs`、`CardGrid.xaml.cs`、`DetailsListView.xaml.cs`、`MainWindow.ItemDrag`）

- `IItemsView.RunReorderDrag(card, doDragDrop, bool intoFolders)`。`MainWindow.ItemDrag` が `intoFolders: _vm.ActivePane.IsFolderTab` を渡す（固定タブは今のまま false）。
- 各ビューに `HitTestIntoFolder(Point p, CardViewModel dragged)`：ポインターの下が、ドラッグ中のカード以外の、使えるフォルダ（`IsFolderLike`、`!IsDisabled`、`!IsBusy`）のカード・行で、**中ほど**にあるとき true。中ほど＝カードは左右それぞれ幅の 1/4 を除いた部分、行は上下それぞれ高さの 1/4 を除いた部分。端の帯は今までどおり前・後ろへの挿入。
- `ReorderDragController.OnDragOver` / `OnDrop`：

```diff
     private void OnDragOver(object sender, DragEventArgs e)
     {
         if (_drag is not { } drag || !e.Data.GetDataPresent(FileDrag.ReorderFormat))
         {
             return;
         }

+        drag.Pointer = e.GetPosition(_owner);
+        // Into a folder, or a modifier (Ctrl: duplicate in place, Shift / Alt): the window's folder drop takes it.
+        drag.Yielded = drag.IntoFolders && (HasModifier(e.KeyStates) || _hitTestIntoFolder(drag.Pointer, drag.Card));
+        if (drag.Yielded)
+        {
+            drag.Inside = true; // the auto-scroll keeps running
+            drag.Marker.Show(null);
+            UpdateAutoScroll();
+            return; // not handled: MainWindow.OnDragOver → FolderDropOf
+        }
+
         e.Effects = ReorderEffect & e.AllowedEffects;
         e.Handled = true;
-        drag.Pointer = e.GetPosition(_owner);
         drag.Inside = true;
```

  - `OnDrop` も同じ判定で処理せずに戻る（`DropIndex` は null のまま → `MoveCard` は呼ばれず、ウィンドウが `own.Dropped` を記録 → `FinishDrag` が移動・コピー）。
  - `OnGiveFeedback` は `drag.Yielded` の間はシステムのカーソル（移動・コピーの形）に任せる。
  - `UpdateDropTarget` は `Yielded` の間は印を出さない（`Refresh` で自動スクロール中に戻らないように）。
- overview §3.7 の「並べ替えのドラッグは自分の上の DragOver / Drop を処理済みにするので、ウィンドウには来ない」はフォルダのタブでは成り立たなくなるので書き直す。

### 5.6 文書

| 文書 | 直す所 |
|---|---|
| `docs/specification.md` | §3 の表 2 か所（`card_order.json` の説明と形：`folders`、上限、古い版の exe で保存すると消えること）、§11（「手動」のフォルダの中、ピン留めの固定とその保存、ドラッグで並べ替え、新しい項目の入る位置、リセット）、§13（並べ替えのドラッグ中のフォルダのカードの中ほど・修飾キー）、名前の変わったフォルダの注記（手動の並びも古いパスのまま） |
| `README.md` | 「主な機能」の並べ替えの行に「フォルダの中でもドラッグで並べ替え」 |
| `dev/docs/codebase_overview.md` | §3.6（ドラッグで並べ替えの対象、`OrderFolder`、`WithSavedOrder`、リセット）、§3.7（§5.5 の譲り渡し）、§3.8（`card_order.json` の `folders`）、§5 のレシピ（並べ替えの行があれば）、§6 の対応表（`CardOrderStoreTests` の内容）、§7（古い exe が `folders` を消す、`LoadFolderAsync` で `_shownListing` が後に入る順序） |

## 6. テスト

### 6.1 自動テスト（Core。`--filter CardOrderStore` と `--filter ManualOrder`）

既存：`CardOrderStoreTests`（`recent` / `frequent` の往復・上限）、`ManualOrderTests`（新しい項目の位置、大文字小文字）。並べ方の規則は既存のテストで足りるので `ManualOrder` には足さない。

| # | 追加するテスト（`CardOrderStoreTests`） | 確かめること |
|---|---|---|
| T1 | フォルダの並びの往復 | `SetFolder` → 保存 → 別インスタンスで `Load` → `GetFolder` が同じ。キーの大文字小文字・末尾の `\` の違いで同じフォルダ。`recent` / `frequent` に影響しない |
| T2 | `folders` の無い古いファイル | 今の形（`version` / `recent` / `frequent` だけ）を読んで `LoadStatus` が正常、`GetFolder` が空、`recent` は読める |
| T3 | 上限と最近の順 | `MaxFolders + 1` 個目を入れると最も古いものが消え、既存のフォルダを入れ直すと先頭に来る。名前は `MaxFolderEntries` で切る |
| T4 | `RenameFolderEntry` と `ClearFolder` | 名前が同じ位置で替わる。無い名前は false。`ClearFolder` で `HasFolderOrder` が false |

計 4 件（通常変更の目安 2〜5 件の範囲）。

### 6.2 手動確認（App 層。`run.bat --data-dir E:\tmp\folderdeck-data`、`tools/make-fixture.ps1` のフォルダ）

1. フォルダのタブ・「手動」でカード表示・詳細表示それぞれドラッグ → 位置が替わる。F5、タブを閉じて開き直す、アプリの再起動で残る。
2. 名前順でドラッグ → 「手動」に切り替わりメッセージ。名前順に戻す → 名前順、「手動」に戻す → ドラッグした順。
3. 検索中（`search_scope` が既定）にドラッグ → 検索を消すと隠れていた項目の位置がそのまま。サブフォルダの検索中はドラッグしても並べ替えにならない（他アプリ・フォルダへのドロップは可）。
4. 別のアプリからファイルを足す → 自動更新で、既定の順の直前の項目の後ろに入り、ほかは動かない。ごみ箱へ削除 → 元に戻す → 元の位置。
5. アプリで名前を変更 → 同じ位置。
6. フォルダのカード・行の中ほどへ落とす → そのフォルダへ移動（Ctrl でコピー）。端の帯では並べ替え。空きで Ctrl を押して落とす → その場に複製。エクスプローラーへ落とす → 渡る。
7. ピン留め：「手動」でピン留めしても動かない。名前順でピン留め → その場に固定（並べたことのあるフォルダは F5 後も同じ）。
8. 「手動の並びをリセット」：並べたフォルダで選べ、既定の順に戻る。並べていないフォルダでは無効。固定タブのリセットは今まで通り。
9. 戻る・進むで別のフォルダへ → そのフォルダの並び（または既定の順）。
10. 固定タブの最上位：今まで通り（フォルダのカードの上でも並べ替え）。

## 7. リスク

| # | 懸念 | 対処 |
|---|---|---|
| 全体 | App 層の変更が多く、自動テストは Core のみ | §6.2 を全部行う |
| R1 | 古い exe（以前のリリース版）が `card_order.json` を保存すると `folders` が消える（固定タブで並べた・リセットした・保存済みの並びでピン留めしたとき） | 仕様に書く。版を上げて古い exe に読ませない案は、古い exe が固定タブの並びまで失うので採らない（ADR-1） |
| R2 | 大きいフォルダ（数万件）で、ドラッグのたびに全件の名前を保存。`ManualOrder.Apply` も読み込み・自動更新のたびに全件 | 名前は 3000 件で切る。`Apply` は O(n log n) で、自動更新の比較（`ListingChanges.Compare`）と同じ程度。ファイルの最大は 100 × 3000 名（数 MB）で、保存は既存の遅延保存 |
| R3 | 3000 件を超えるフォルダでは、後ろの項目の位置が保てない | 仕様に書く。超えた項目は既定の順の直前の項目の後ろ（規則は 1 つ） |
| R4 | フォルダのカードの中ほどへの譲り渡しで、並べ替えのつもりが移動になる | 中ほどは幅・高さの半分だけ。ウィンドウの案内（「「…」へ移動」）と移動の印が出る。移動は「元に戻す」が効く（既存） |
| R5 | 保存の無いフォルダで「手動」以外のときにピン留め → その場に固定はメモリだけ。自動更新（項目の増減）で基準の順から作り直すと、そのカードが既定の位置へ跳ぶ | 実装では採らず、フォルダのタブでは保存する（§9.4 の E2） |
| R6 | 分割表示で同じフォルダを 2 つのペインに出しているとき、片方で並べても他方は次の読み込み・自動更新（変化のあるとき）まで古い順。そのまま他方で並べると古い順で上書きする | 実装では保存のたびに他方へも当てる（§9.4 の E3） |
| R7 | `LoadFolderAsync` で `_shownListing` は `ShowCards` の後に入る。`WithSavedOrder` が `OrderFolder` を読むと null | 引数でフォルダのパスを渡す（§5.2）。overview §7 に書く |
| R8 | 名前をキーにしたので、外部での名前の変更（エクスプローラーなど）は新しい項目扱い | 仕様に書く。パスでも同じ |

## 8. 未決事項（利用者の決定が要るもの）

1. 固定タブで開いたフォルダの中（最近の履歴 › フォルダ）にも同じ並べ替えを入れるか。入れるなら、キーは同じフォルダのパスで共有し、リセットの対象（最上位かそのフォルダか）を階層で分ける。本 SOW の案は入れない。
2. 固定タブの最上位にも S7（フォルダのカードの中ほどへ落とすと移動・コピー）を入れるか。案は入れない（参照している実装を変えない）。
3. まとめての名前の変更（複数選択の F2）でも位置を保つか。
4. 分割表示の他のペインで同じフォルダを表示しているとき、並べた直後に他方へも当てるか（`VisiblePanes` のうち `OrderFolder` が同じものを `ResetToListingOrder` と同じ要領で並べ直す。数行）。
5. 上限（100 フォルダ・1 フォルダ 3000 名）の値。

## 9. 実装結果

実装済み差分（未コミット）。ビルドは警告 0。自動テストは Core の `CardOrderStoreTests` / `ManualOrderTests`（20 件）が通過。§6.2 の手動確認は未実施（App 層）。

### 9.1 変えたファイル

| ファイル | 内容 |
|---|---|
| `src/FolderDeck.Core/Stores/CardOrderStore.cs` | `folders`（`FolderCardOrder`）、`GetFolder`（コピーを返す）、`HasFolderOrder`、`SetFolder`、`ClearFolder`、`Repath`、上限 `MaxFolders` 100 / `MaxFolderEntries` 3000 / `MaxTotalFolderEntries` 30000。中のリストは差し替えだけ（`Serialize` は保存のスレッドで `Gate` の中） |
| `src/FolderDeck.App/ViewModels/PaneViewModel.cs` | `CanReorder`、`OrderFolder`（= `DeepSearchRoot`）、`WithSavedOrder`（`LoadFolderAsync` / `ApplyPolledListing`） |
| `src/FolderDeck.App/ViewModels/MainViewModel.cs` | `CanReorder(card)`、`SaveManualOrder` + `WithMissing`、`HasSavedOrder(PaneViewModel)`、リセット 3 つ、`KeepInPlace`、`FinishDrag(drag, reordered)`、`RenameAsync` / `RenameManyAsync` のファイルの `Repath` |
| `src/FolderDeck.App/ViewModels/MainViewModel.Follow.cs` / `.FileHistory.cs` | `ApplyRename` の先頭で `CardOrderStore.Repath`（フォルダの名前の変更・元に戻す / やり直し・追従） |
| `src/FolderDeck.App/ViewModels/SortModeLabels.cs` | `ResetManualFolderTip`、`ResetManualTipFor(kind)` |
| `src/FolderDeck.App/Views/ReorderDragController.cs` | `itemInMiddleAt`（コンストラクター）、`Run(..., intoFolders, yieldEnded)`、`Yielded` / `Modifier`、`ItemInMiddle`、`ReorderEffect` のコメント |
| `src/FolderDeck.App/Views/IItemsView.cs`、`CardGrid.xaml.cs`、`DetailsListView.xaml.cs` | `RunReorderDrag(card, doDragDrop, intoFolders, yieldEnded)`、節の見出し |
| `src/FolderDeck.App/Views/MainWindow.xaml.cs` | `ItemDrag`（`intoFolders` の判定・`yieldEnded`・`FinishDrag(reordered:)`）、`OnSortClick` のツールチップ |
| `src/FolderDeck.App/Views/ContextMenuFactory.cs` | `SortEntry` のコメントだけ（ツールチップは出していない） |
| `tests/FolderDeck.Core.Tests/OrderStoreTests.cs` | `CardOrderStoreTests` に 4 件 |
| `docs/specification.md`、`README.md`、`dev/docs/codebase_overview.md` | §5.6 とレビュー 12 の箇所 |

### 9.2 提案との違い（レビューの指摘を反映）

| # | 提案 | 実装 |
|---|---|---|
| D1 | 譲り渡しの判定は `IsFolderLike && !IsDisabled && !IsBusy` | `MainWindow.ItemDrag` が `intoFolders` を渡す：`!IsBusy && !IsFileOperationRunning && !IsNameBusy && PasteFolderOf(card) is not null`（`FolderTargetAt` / `FolderDropOf` と同じ。ファイル操作中・名前の入力中は並べ替え） |
| D2 | 譲り渡しの終わりの扱いなし | `yieldEnded` で `SetDropMark(null)` / `HideDropHint()`（ウィンドウの印・案内が残らない）。一覧の外にいる間（`Inside` が false）は譲り渡しの状態を変えない（要素間の DragLeave → DragEnter でのちらつき防止） |
| D3 | `HitTestIntoFolder(Point, CardViewModel)` を各ビューに | 中ほどの判定は共通の `ReorderDragController.ItemInMiddle`（`InputHitTest` → カード / 行の要素）。ビューは項目の取り出しと向き（カード：左右、行：上下）を渡すだけ。フォルダかどうかは `intoFolders` |
| D4 | 並べ替えのドロップのあとも `FinishDrag(drag)` | `FinishDrag(drag, reordered: true)`：`WatchDraggedOut` を始めない（フォルダのタブは Move を許すので、他アプリへの移動と誤認していた） |
| D5 | 名前の変更は `RenameAsync` の後に `RenameFolderEntry(親, 古い名前, 新しい名前)` だけ | `CardOrderStore.Repath(古いパス, 新しいパス)`：新しい名前はシェルの返した `NewPath`。`ApplyRename` の先頭で呼ぶので、元に戻す / やり直し（`FileHistory`）・追従でも付いていく。ファイルは `RenameAsync` / `RenameManyAsync` から（§8 の 3 は「保つ」で実装） |
| D6 | フォルダの名前の変更では並びを付け替えない（§3.2 の対象外） | `Repath` がそのフォルダと下のフォルダの `folders` のキーを付け替える（このアプリでの名前の変更・追従）。ほかのアプリでの名前の変更（追従しないとき）は古いまま |
| D7 | 上限 100 フォルダ × 3000 名（「数 MB」） | 合計 30,000 名の上限を追加（インデントつき JSON で 100 × 3000 は 10〜20 MB 程度、しかも `Gate` の中で符号化するため）。最も前に並べたフォルダから捨て、最新の 1 つは必ず残す |
| D8 | `ResetToListingOrder()`（ディスクを読まない並べ直し） | 作らず、フォルダのタブも `tab.LoadAsync()`（固定タブと同じ経路）。`OrderFolder` が null（読み込み中・失敗・プレースホルダー）なら何もしない |
| D9 | `OrderFolder = IsFolderTab && !_baseIsTop && _shownListing?.Path` | `OrderFolder => IsFolderTab ? DeepSearchRoot : null`（今の場所と一覧のパスが同じときだけ） |
| D10 | — | 仕様に追記：ピン留め + 並べたフォルダでは名前・サイズ・種類の順でもピン留めのファイルがフォルダの間に残りうる、固定タブで開いた同じフォルダ・一覧は既定の順、大文字・小文字だけ違う名前は 1 つの位置（R8 の追記） |
| D11 | テスト 4 件（T1〜T4） | 4 件のまま中身を広げた：T1 に名前の整理（大文字小文字の重複・空・`\` 入り）、T2 に保存して読み直したときの `recent` / `frequent` の保持、T3 に合計の上限、T4 は `Repath`（名前の位置・フォルダのキーの付け替え）と `ClearFolder` |
| D12 | ログのラベル | 変えていない（`ItemDrag` の `"top card"`） |

### 9.3 残り・未確認

- §6.2 の手動確認（App 層は自動テストなし）は未実施。特に譲り渡し（中ほど・修飾キー）、`yieldEnded` で印が消えること、自動スクロール中の `Refresh` での譲り渡しの再判定。
- §8 の 1・2・5 は案のまま（固定タブの中のフォルダは対象外、固定タブの最上位に譲り渡しなし、上限は 100 / 3000 / 合計 30000）。§8 の 4 は「当てる」で実装（§9.4 の E3）。
- まとめての名前の変更で、新しい名前が別の項目の古い保存名と同じとき、その古い保存名は消える（`Repath` は新しい名前の古い項目を譲らせる）。

### 9.4 2 回目のレビューの反映（実装済み差分・未コミット）

| # | 指摘 | 実装 |
|---|---|---|
| E1 | `WithMissing` が今は無い名前を末尾に足すので、無い間に並べ替えると、戻した項目が末尾に入る（仕様の「元の位置に入る」と食い違う。固定タブも以前から同じ） | `ManualOrder.WithMissing`（Core へ移した）：無い名前は、保存済みの順ですぐ前にあった一覧中の名前の後ろに残す（前に無ければ先頭）。上限（固定タブ 1000、フォルダ 3000）を超える分は無い名前の後ろから捨て、一覧中の名前は捨てない（末尾で切ると一覧中の名前が落ちるため）。`ManualOrderTests` に 2 件 |
| E2 | 保存の無いフォルダで「手動」以外のときにピン留めすると、その場の固定がメモリだけで、自動更新のたびに既定の位置へ跳ぶ（R5） | `KeepInPlace`：フォルダのタブは保存の有無にかかわらず保存する（既定の順は名前順で時間に依存しないので、固定タブの「新しい順を固定しない」理由が当たらない）。表示中の位置が基準の順と同じとき（名前順など）は保存しない。保存すると「手動の並びをリセット」が選べる |
| E3 | 同じフォルダを出しているほかのフォルダのタブが古い基準の順のまま並べる・ピン留めすると、新しい並びを上書きする（R6） | `SaveManualOrder`（`SetFolder` が変えたとき）とリセットのあとに `ApplySavedOrderElsewhere` → `PaneViewModel.ApplySavedOrder`（一覧の既定の順に戻して `WithSavedOrder`。スクロール位置は自動更新と同じく戻す） |

- 残り：`ApplySavedOrderElsewhere` はほかのタブのカードを差し替える（選択は残る項目のまま）。App 層の手動確認は未実施。

## ADR-1（提案）：フォルダごとの並びを `card_order.json` の `folders` に名前で持つ

- 状況：固定タブの並びは `card_order.json` の `recent` / `frequent`（パスのリスト）。フォルダのタブは表示中のフォルダが替わるので、フォルダごとの並びが要る。
- 選択肢：
  1. `card_order.json` に `folders`（フォルダのパスと項目の名前のリスト、最近の順の配列）を足す。
  2. 同じく足すが、項目をフルパスで持つ。
  3. 別のファイル（`folder_order.json`）にする。
  4. フォルダの中に隠しファイル（エクスプローラーの `desktop.ini` のような）を書く。
- 決定（案）：1。
  - 名前：フルパスより短く、フォルダのパスを 2 度持たない。比較は既存の `PathTools.Comparer`（大文字小文字を区別しない）で `ManualOrder.Apply` をそのまま使える。
  - 配列（辞書でなく）：最近の順を持て、上限で古い順に捨てられる。JSON のキーにパスを使うと大文字小文字の違うキーが並びうる。
  - 同じファイル：ストア・保存・退避の仕組みが 1 つで済む。古い exe は知らないキーを読み飛ばす（F13）ので起動はでき、固定タブの並びも残る。代わりに古い exe が保存すると `folders` が消える（R1）。版を 2 に上げても古い exe は版を見ないので防げず、上げない。
  - 4 は他人のフォルダ・読み取り専用のメディア・ネットワークに書くことになるので採らない。3 は利点（古い exe で消えない）があるが、ストアと `DataStores.All`・退避・エラー表示が 1 組増える。R1 が問題になれば 3 へ移す（形は同じなので移行は読み替えだけ）。
- 上限：100 フォルダ（最も古く並べたものから捨てる）、1 フォルダ 3000 名。
- 名前の変わったフォルダ：付け替えない（ピン・履歴と同じく古いパスのまま、上限で消える）。

## ADR-2（提案）：保存に無い項目の位置と、並べ替えのドラッグ中のフォルダへのドロップ

- 新しい項目の位置：既存の `ManualOrder.Apply`（既定の順＝フォルダ→ファイル・名前順で直前にある項目のすぐ後ろ、前に無ければ先頭）を使う。固定タブと同じ規則で、名前順に近い所に入るので予想しやすい。「末尾にまとめる」案は、新しく作ったフォルダが一覧の最後に飛び、名前の入力（新しいフォルダ）の位置が見えなくなるので採らない。
- 保存の中身：表示中の全項目の名前に、以前保存して今は無い名前を、保存済みの順ですぐ前にあった名前の後ろに挟んで残す（固定タブも同じ。§9.4 の E1。当初案は末尾に残す）。ごみ箱から戻した・移動して戻した項目が元の位置に戻る。
- ピン留め：固定タブと同じ。「手動」では保存した順の位置にとどまり、並び方があるときは基準の順（手動の順）の位置に固定、「手動」以外でのピン留めは `KeepInPlace`（保存済みのフォルダだけ保存）。
- ドラッグを許す条件：フォルダのタブで、表示中のフォルダの一覧が出ている（`_shownListing`）、読み込み中でない、サブフォルダの検索中でない。名前だけの検索中は可（`MergeShownOrder`）。カスケードは対象外。
- フォルダへのドロップ：並べ替えの形式を付けると一覧の上のドロップが全部並べ替えになり、フォルダのタブで今できる「フォルダのカードへ移動」「Ctrl でその場に複製」が消える（F10）。カードの中ほど・修飾キーの間は並べ替えを譲る。エクスプローラーのアイコン表示（自動整列なし）と同じく「アイコンの上＝中へ、間＝位置」。固定タブはこの譲り渡しを入れず、今の挙動のまま。
- `InsideFolder`：「手動」では使わない（比較子が無い）。並べた順でフォルダとファイルを混ぜられる。ほかの並び方は今まで通り。
