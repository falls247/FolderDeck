# SOW：OneDrive の同期状態のマークが出ない不具合の修正

- 作成日：2026-12-03
- 対象：FolderDeck v0.8.8（`main` 08e97ad）
- 状態：実装済み（ブランチ `fix/onedrive-sync-state`、未コミット）。§5 の差分は**提案差分**で、実装との違いは §10
- 作業ブランチ（案）：`fix/onedrive-sync-state`
- 関連：詳細仕様 [12.1 クラウドの同期状態のマーク](../../docs/specification.md#121-クラウドの同期状態のマーク)、overview §2.2 `SyncOverlayCache.cs`

## 目次

| 節 | 見出し | 内容 |
|---|---|---|
| 1 | 目的 | 何を直すか |
| 2 | 調査結果 | この PC で確認した事実と原因 |
| 3 | 範囲 | 対象・対象外 |
| 4 | 方針 | 状態の求め方とマークの描き方 |
| 5 | 変更対象と提案差分 | ファイルごとの差分 |
| 6 | テスト | 自動テストと手動確認 |
| 7 | 危険と懸念 | デメリット・未確定事項 |
| 8 | 作業手順 | 段階と完了条件 |
| 9 | ADR | 設計判断の記録 |
| 10 | 実装結果 | 段階 0 の確認結果、提案との違い、検証、残存リスク |

## 1. 目的

この PC（OneDrive for Business「OneDrive - Honda」、ファイル オンデマンド有効）で、カードの左下・詳細表示のアイコン・「状態」列に OneDrive の同期状態（オンラインのみ／この PC で使用可能／常に保持／同期中／エラー）が出ない。エクスプローラーと同じ意味の状態を表示できるようにする。Google Drive・Dropbox など、オーバーレイ ハンドラーで状態を出すアプリの表示は変えない。

## 2. 調査結果

「確認」は実測・ログ・コードで確かめたもの、「推定」は根拠が間接的なもの。

### 2.1 確認した事実

| # | 内容 | 根拠 |
|---|---|---|
| F1 | 設定はオン | `%LOCALAPPDATA%\FolderDeck\settings.json` の `"show_sync_overlays": true` |
| F2 | オーバーレイ ハンドラーは 9 個で、Windows の上限 15 個に収まる。OneDrive の 7 個（` OneDrive1`〜` OneDrive7`、先頭に空白）は名前順の先頭。仕様 12.1 の「15 個の上限」は原因ではない | `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\ShellIconOverlayIdentifiers`（ほかは `EnhancedStorageShell`、`Offline Files`） |
| F3 | OneDrive のシェル拡張 `FileSyncShell64.dll`（26.212.1029.0006）はプロセスに読み込まれている | `app.log` の `modules:` の行 |
| F4 | クラウドの属性を持つファイルでも、オーバーレイが返らない | `app.log`：`overlays: no overlay for a cloud file (attributes 0x400020)` と `(attributes 0x80020)`（`SyncOverlayCache.NoteCloudFileWithoutOverlay` の記録） |
| F5 | FolderDeck と同じ呼び方（STA、`SHGetFileInfo` + `SHGFI_ICON \| SHGFI_SMALLICON \| SHGFI_OVERLAYINDEX`）で、OneDrive 配下の全項目（オンラインのみ・使用可能・常に保持、ファイル・フォルダとも）が 0 を返す。返ったのはショートカット（.lnk）の矢印 2 だけ | 検証用スクリプトで 3 フォルダ・計 24 項目を測定 |
| F6 | 同じ項目で、シェルのプロパティ `System.StorageProviderState` は値を返す（`Shell.Application` の `ExtendedProperty`）。`System.StorageProviderUIStatus` も値がある | 同上。表 2.2 |
| F7 | Microsoft の文書（cloud files API の「Build a cloud file sync engine」、Shell integration の節）は、ハイドレーション状態のアイコンをプラットフォームが標準で出すこと、それが「従来のアイコン オーバーレイのシェル拡張を置き換える」ことを述べている | learn.microsoft.com（2025-11-18 更新版） |

### 2.2 測定値（`System.StorageProviderState`）

| 項目の例 | 属性 | オーバーレイ | StorageProviderState | エクスプローラーでの意味（推定） |
|---|---|---|---|---|
| オンラインのみのファイル（.xlsx） | `0x401620`（RECALL_ON_DATA_ACCESS・OFFLINE・SPARSE・REPARSE） | 0 | 1 | オンラインのみ（青い雲） |
| ダウンロード済みのファイル | `0x420`（REPARSE・ARCHIVE） | 0 | 2 | この PC で使用可能（緑の枠のチェック） |
| 常に保持するファイル | `0x80020`（PINNED） | 0 | （ログのみ。未測定） | 常に保持（緑の塗りのチェック） |
| フォルダ（中にオンラインのみあり） | `0x410` | 0 | 1 | オンラインのみ |
| フォルダ（全部ローカル） | `0x430` | 0 | 2 | 使用可能 |
| フォルダ `_temp`（読み取り専用属性つき） | `0x411` | 0 | 10 | **不明（要調査）** |
| ショートカット（.lnk） | `0x180020` | 2（矢印） | 9 | **不明**（FolderDeck はショートカットを問い合わせないので影響なし） |

### 2.3 原因

- FolderDeck は同期状態を**アイコン オーバーレイ ハンドラーだけ**から得ている（`ShellInterop.GetOverlayIndex`）。
- この PC の OneDrive はファイル オンデマンド（cloud files API の同期ルート）で動いており、状態のアイコンは Windows（cloud files API）が出す。OneDrive のオーバーレイ ハンドラーは登録・読み込みされているが、同期ルート配下の項目には「該当なし」を返す（F3〜F5、F7）。
- その結果、`SyncOverlayCache.GetAsync` が 0 を返し、`CardViewModel.SyncOverlaySmall` / `SyncOverlayLarge` / `SyncMark` が null になり、何も描かれない。
- 推定：開発に使った PC ではオーバーレイが出ていた（OneDrive の版・個人用か法人用か・ファイル オンデマンドの有無の違い）。この差の特定は本 SOW の範囲外（直し方は同じ）。
- `SyncOverlayCache` のコメントと `NoteCloudFileWithoutOverlay` は「エクスプローラーは OneDrive の状態を cloud files API から出す」ことを既に想定しているが、表示の代わりの経路は実装されていない。

## 3. 範囲

### 3.1 対象

1. cloud files API の同期ルート配下の項目（OneDrive のファイル オンデマンドなど）で、オーバーレイが 0 のとき、ファイル属性と `System.StorageProviderState` から状態を求めて、アプリが描くマークを出す。
2. 対象の表示：カードの左下、詳細表示のアイコン、詳細表示の「状態」列（いまオーバーレイを描いている 3 か所すべて）。
3. 状態の判定の規則を Core に置き、単体テストする。
4. 仕様 12.1、overview（ファイルマップ・改修レシピ・落とし穴・テスト対応表）の更新。

### 3.2 対象外

| 内容 | 理由 |
|---|---|
| Google Drive・Dropbox などオーバーレイで状態を出すアプリ | 今の経路で出ている。オーバーレイが 1 以上ならそれを優先し、挙動を変えない |
| `System.StorageProviderUIStatus` の中身（同期アプリ独自のアイコン・文言）の表示 | 中身の形式（直列化されたプロパティ ストア）と公開の手順を確認できていない（文書のページが 404）。必要なら別の SOW |
| 同期アプリ独自の「カスタム状態」（共有中・ロック中など） | 同上 |
| 状態の文字列での表示（ツールチップ・列の文字） | 今もマークだけ。要望が出たら追加 |
| 状態の変化の通知（`ReadDirectoryChangesW` やcloud files のコールバック） | 今の「自動更新ごとに読み直す（20 秒キャッシュ）」の仕組みをそのまま使う |
| 開発 PC との差の原因（§2.3 の推定）の特定 | 直し方が変わらない |

## 4. 方針

### 4.1 状態の求め方（優先順）

1. **オーバーレイ**：今と同じく `ShellInterop.GetOverlayIndex`。1 以上ならそれを表示（Google Drive など）。
2. **属性（ファイルだけ、問い合わせなし）**：オーバーレイが 0 のとき、一覧で読んだ属性で決まるものは決める。
   - `FILE_ATTRIBUTE_PINNED`（`0x80000`）→ 常に保持
   - `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS`（`0x400000`）・`RECALL_ON_OPEN`（`0x40000`）・`OFFLINE`（`0x1000`）のどれか → オンラインのみ（`FileContent.IsCloudOnly` と同じ判定）
3. **`System.StorageProviderState`（ファイルで 2 で決まらないもの、フォルダ全部）**：オーバーレイと同じワーカー（`StaWorkerPool`、3 秒の時間切れ）で、`SHCreateItemFromParsingName` → `IShellItem2.GetUInt32` で読む。値が取れない（同期ルートの外）なら「なし」。
   - 1 → オンラインのみ、2 → 使用可能、3 → 常に保持、同期中・エラーなどは §8 段階 0 で確かめた値だけ対応させる。**分からない値はマークなし**（誤った状態を出すより、出さないほうが安全）。
4. 同期ルートの外（ローカルのフォルダ）では 3 の問い合わせを省く：属性に REPARSE_POINT（`0x400`）も 2 のクラウドの属性もない項目は問い合わせない。ローカルの普通のファイルに余計な COM 呼び出しを足さないため。

### 4.2 マークの描き方

- オーバーレイの絵（システム イメージ リスト）は使えないので、アプリが描く。Segoe Fluent Icons（Windows 11 標準。なければ Segoe MDL2 Assets）の字形を `DrawingImage` にし、エクスプローラーに近い色で塗る。

| 状態 | 字形（案） | 色（案） |
|---|---|---|
| オンラインのみ | Cloud（`E753`） | 青 `#0078D4` の線 |
| 使用可能 | 円のチェック（`E930` の枠） | 緑 `#107C10` の線 |
| 常に保持 | 塗りの円 + チェック（`EC61` 相当） | 緑 `#107C10` の塗り・白のチェック |
| 同期中 | Sync（`E895`） | 青 `#0078D4` |
| エラー | 円の × | 赤 `#C42B1C` |

- 色はテーマで変えない（エクスプローラーも同じ色で、背景はアイコンの上）。ダーク テーマで見えにくければ白の縁取りを足す（§6.2 で確認）。
- 大きさ：オーバーレイと同じ 16 / 32 / 48 px の枠の左下に置く絵と、「状態」列用の切り出しなしの絵（`MarkOf` と同じ役）。状態 × 大きさで 1 回だけ作ってキャッシュ（UI スレッド、Freeze）。

### 4.3 データの持ち方

- `SyncOverlayCache` の結果を `int` から `SyncMark`（オーバーレイの番号か、クラウドの状態か）に替える。キャッシュの期限（20 秒）、取り消し、`Forget`（F5）、`-1`（分からない＝表示を変えない）の規約はそのまま。
- `CardViewModel` は `SyncMark` を持ち、`SyncOverlaySmall` / `SyncOverlayLarge` / `SyncMark`（プロパティ名は `SyncMarkImage` に改名）を、オーバーレイなら今の `ImageOf` / `MarkOf`、クラウドの状態なら新しい `CloudStateIcons` から返す。XAML のバインドは変えない（改名する 1 つを除く）。

## 5. 変更対象と提案差分

### 5.1 新規 `src/FolderDeck.Core/Listing/CloudSyncState.cs`

文字列・数値だけの規則（テスト可能）。

```diff
+namespace FolderDeck.Core.Listing;
+
+/// <summary>The sync state of an item under a cloud files sync root (OneDrive's Files On-Demand…),
+/// drawn by the app when no overlay handler answers (Windows draws these states itself, the sync
+/// app's overlay handlers answer "none" there).</summary>
+public enum CloudSyncState
+{
+    None = 0,
+    OnlineOnly,
+    Available,
+    AlwaysKept,
+    Syncing,
+    Error,
+}
+
+public static class CloudSyncRules
+{
+    private const int Offline = 0x1000;
+    private const int ReparsePoint = 0x400;
+    private const int Pinned = 0x80000;
+    private const int RecallOnOpen = 0x40000;
+    private const int RecallOnDataAccess = 0x400000;
+
+    /// <summary>The state the attributes alone decide (files only), or null when the provider must be asked.</summary>
+    public static CloudSyncState? FromAttributes(int attributes, bool isDirectory)
+    {
+        if (isDirectory)
+        {
+            return null;
+        }
+
+        if ((attributes & Pinned) != 0)
+        {
+            return CloudSyncState.AlwaysKept;
+        }
+
+        if ((attributes & (RecallOnDataAccess | RecallOnOpen | Offline)) != 0)
+        {
+            return CloudSyncState.OnlineOnly;
+        }
+
+        return null;
+    }
+
+    /// <summary>Whether the provider is worth asking: items outside a sync root have none of these bits.</summary>
+    public static bool MayBeCloudItem(int attributes) =>
+        (attributes & (ReparsePoint | Pinned | RecallOnOpen | RecallOnDataAccess | Offline | 0x100000)) != 0;
+
+    /// <summary>System.StorageProviderState → state. Values not confirmed (§8 段階 0) give None.</summary>
+    public static CloudSyncState FromProviderState(uint? value) => value switch
+    {
+        1 => CloudSyncState.OnlineOnly,
+        2 => CloudSyncState.Available,
+        3 => CloudSyncState.AlwaysKept,
+        // 同期中・エラーの値は段階 0 で確かめてから足す
+        _ => CloudSyncState.None,
+    };
+}
```

### 5.2 `src/FolderDeck.App/Shell/ShellInterop.cs`：`GetStorageProviderState` を追加

```diff
+    /// <summary>PKEY_StorageProviderState（{E77E90DF-6271-4F5B-834F-2DD1F245DDA4}, 3。段階 0 で確認）.</summary>
+    private static readonly PROPERTYKEY StorageProviderState = new() { fmtid = new Guid("E77E90DF-6271-4F5B-834F-2DD1F245DDA4"), pid = 3 };
+
+    /// <summary>
+    /// System.StorageProviderState of <paramref name="path"/>, null when the item has none (not under a
+    /// cloud files sync root) or cannot be read. Asks the shell's property system: a worker only.
+    /// </summary>
+    public static uint? GetStorageProviderState(string path)
+    {
+        HRESULT hr = PInvoke.SHCreateItemFromParsingName(path, null, typeof(IShellItem2).GUID, out object obj);
+        if (hr.Failed || obj is not IShellItem2 item)
+        {
+            return null;
+        }
+
+        try
+        {
+            return item.GetUInt32(StorageProviderState, out uint value).Succeeded ? value : null;
+        }
+        finally
+        {
+            Marshal.ReleaseComObject(item);
+        }
+    }
```

- CsWin32 の `NativeMethods.txt` に `SHCreateItemFromParsingName`・`IShellItem2` が無ければ足す（既存の `PdfThumbnail` などで使っていればそのまま）。

### 5.3 `src/FolderDeck.App/Shell/SyncOverlayCache.cs`

```diff
-    private readonly TtlCache<string, int> _indexes = new(TimeSpan.FromSeconds(20), 8000, StringComparer.OrdinalIgnoreCase);
-    private readonly ConcurrentDictionary<string, Task<int>> _pending = new(StringComparer.OrdinalIgnoreCase);
+    private readonly TtlCache<string, SyncMark> _marks = new(TimeSpan.FromSeconds(20), 8000, StringComparer.OrdinalIgnoreCase);
+    private readonly ConcurrentDictionary<string, Task<SyncMark>> _pending = new(StringComparer.OrdinalIgnoreCase);
...
-    public Task<int> GetAsync(string path, CancellationToken cancellationToken)
+    /// <param name="attributes">The attributes the listing read (no extra I/O here).</param>
+    public Task<SyncMark> GetAsync(string path, int attributes, bool isDirectory, CancellationToken cancellationToken)
...
-    private async Task<int> LoadAsync(string path, CancellationToken cancellationToken)
+    private async Task<SyncMark> LoadAsync(string path, int attributes, bool isDirectory, CancellationToken cancellationToken)
     {
         try
         {
-            int overlay = await _pool.RunAsync(() => ShellInterop.GetOverlayIndex(ShellActions.ShellPath(path)), cancellationToken, CallTimeout)
-                .ConfigureAwait(false);
-            _indexes.Set(path, overlay);
-            if (overlay == 0)
-            {
-                NoteCloudFileWithoutOverlay(path);
-            }
-
-            return overlay;
+            var mark = await _pool.RunAsync(() => Read(path, attributes, isDirectory), cancellationToken, CallTimeout)
+                .ConfigureAwait(false);
+            _marks.Set(path, mark);
+            return mark;
         }
...
+    /// <summary>On a worker: the overlay first (Google Drive, Dropbox…), then the cloud files state
+    /// (OneDrive's Files On-Demand: its overlay handlers answer "none" under a sync root).</summary>
+    private static SyncMark Read(string path, int attributes, bool isDirectory)
+    {
+        string shellPath = ShellActions.ShellPath(path);
+        int overlay = ShellInterop.GetOverlayIndex(shellPath);
+        if (overlay > 0)
+        {
+            return SyncMark.Overlay(overlay);
+        }
+
+        if (CloudSyncRules.FromAttributes(attributes, isDirectory) is { } byAttributes)
+        {
+            return SyncMark.Cloud(byAttributes);
+        }
+
+        return CloudSyncRules.MayBeCloudItem(attributes)
+            ? SyncMark.Cloud(CloudSyncRules.FromProviderState(ShellInterop.GetStorageProviderState(shellPath)))
+            : SyncMark.None;
+    }
```

- `SyncMark`：`readonly record struct SyncMark(int OverlayIndex, CloudSyncState State)`。`None`、`Unknown`（今の `-1`）を static で持つ。
- `ImageOf` / `MarkOf` は `SyncMark` を受け、クラウドの状態なら `CloudStateIcons` に回す。
- `NoteCloudFileWithoutOverlay`：属性でも状態でも「なし」になったクラウドの項目だけを記録するように変え、`StorageProviderState` の値も書く（未対応の値を見つけるため）。文言の「Windows loads the first 15」は残す。

### 5.4 新規 `src/FolderDeck.App/Shell/CloudStateIcons.cs`

- §4.2 の表の字形と色で、状態 × 大きさ（16 / 32 / 48、左下に置く枠つき）と切り出し版を `DrawingImage` で作り、`ConcurrentDictionary` にキャッシュ（UI スレッドで作って Freeze）。
- フォントは `Segoe Fluent Icons` → `Segoe MDL2 Assets` の順に探す。どちらも無ければ null（マークなし）。

### 5.5 `src/FolderDeck.App/ViewModels/CardViewModel.cs`

```diff
-    private int _overlay;
+    private SyncMark _syncMark;
...
-    public ImageSource? SyncOverlaySmall => _services.Overlays.ImageOf(_overlay, 16);
-    public ImageSource? SyncOverlayLarge => _services.Overlays.ImageOf(_overlay, 32);
-    public ImageSource? SyncMark => _services.Overlays.MarkOf(_overlay);
+    public ImageSource? SyncOverlaySmall => _services.Overlays.ImageOf(_syncMark, 16);
+    public ImageSource? SyncOverlayLarge => _services.Overlays.ImageOf(_syncMark, 32);
+    public ImageSource? SyncMarkImage => _services.Overlays.MarkOf(_syncMark);
...
-        int overlay = await _services.Overlays.GetAsync(Path, ct);
-        if (overlay >= 0 && !ct.IsCancellationRequested && ShowsSyncOverlay)
+        var mark = await _services.Overlays.GetAsync(Path, (int)Entry.Attributes, IsDirectory, ct);
+        if (!mark.IsUnknown && !ct.IsCancellationRequested && ShowsSyncOverlay)
         {
-            SetOverlay(overlay);
+            SetSyncMark(mark);
         }
```

- 属性は一覧の `FsEntry` が持つもの（実装時に名前を確認）。自動更新は属性だけの変化で一覧を更新しない（overview §7「`Attributes` を比べない」）ので、ダウンロード・解放で属性が変わったあとは、キャッシュの期限切れ（20 秒）か F5 までは古い属性で判定する。**属性で決めた状態は古くなりうる**ため、属性での判定の前に `File.GetAttributes` で読み直すか（ワーカーの中、1 回の `GetFileAttributesEx`）を段階 1 で決める。推奨は読み直し（ネットワークのない属性の読み取りでダウンロードは起きない）。

### 5.6 `src/FolderDeck.App/Views/DetailsRowView.xaml.cs`

```diff
-        shown.Setters.Add(new Setter(Image.SourceProperty, new Binding(nameof(CardViewModel.SyncMark))));
+        shown.Setters.Add(new Setter(Image.SourceProperty, new Binding(nameof(CardViewModel.SyncMarkImage))));
```

（`SyncMark` の名前を型名に譲るための改名。ほかに参照があれば同じく直す。）

### 5.7 文書

- `docs/specification.md` §12.1：OneDrive のファイル オンデマンドなど cloud files API の同期ルートでは、同期アプリのオーバーレイが出ないので Windows のプロパティとファイル属性から状態を求めてアプリのマークを出すこと、マークの種類（オンラインのみ・使用可能・常に保持・〔同期中・エラー〕）、絵はエクスプローラーと同じではないこと、オーバーレイが出るアプリ（Google Drive など）はそちらを優先すること。「15 個の上限」の項は残す。
- `dev/docs/codebase_overview.md`：§2.1 に `CloudSyncState.cs`、§2.2 に `CloudStateIcons.cs` と `SyncOverlayCache.cs` の説明の更新、§5 改修レシピに「同期状態のマーク」の行、§6 のテスト対応表に `CloudSyncRulesTests`、§7 に「OneDrive のオーバーレイ ハンドラーは同期ルートで何も返さない」の落とし穴。
- README「主な機能」は変更なし（機能の追加ではなく不具合の修正）。

## 6. テスト

### 6.1 自動テスト（`tests/FolderDeck.Core.Tests`、新規 `CloudSyncRulesTests`、4 件）

既存に同期状態のテストは無い（App 層のため）。規則だけを Core に出して検証する。

1. `FromAttributes`：`0x401620` → OnlineOnly、`0x80020` → AlwaysKept、`0x420` → null（問い合わせ）、フォルダ → null。
2. `MayBeCloudItem`：`0x20`（普通のファイル）→ false、`0x420` → true。
3. `FromProviderState`：1 / 2 / 3 の対応、null と未対応の値（10）→ None。
4. （段階 0 で同期中・エラーの値が確定したら）その値の対応。

実行：`dotnet test tests/FolderDeck.Core.Tests -c Debug --filter CloudSyncRules`

### 6.2 手動確認（App 層。`run.bat --data-dir E:\tmp\folderdeck-data`）

| # | 操作 | 期待 |
|---|---|---|
| 1 | OneDrive のオンラインのみのファイルのあるフォルダを開く | カード左下・詳細表示のアイコン・「状態」列に青い雲 |
| 2 | ファイルを開いてダウンロードさせ、自動更新（または F5）を待つ | 緑の枠のチェックに変わる（20 秒以内か F5） |
| 3 | エクスプローラーで「常にこのデバイス上に保持する」 | 緑の塗りのチェック |
| 4 | 「空き領域を増やす」 | 青い雲に戻る |
| 5 | 大きいファイルをアップロード中に表示 | 同期中のマーク（段階 0 で値が取れた場合） |
| 6 | ローカルのフォルダ（`C:\temp_project` など） | マークなし。表示の速さが今と変わらない |
| 7 | Google Drive のフォルダ（入っている PC で） | 今と同じオーバーレイ |
| 8 | 設定「クラウドの同期状態を表示する」をオフ | どのマークも消え、問い合わせもしない |
| 9 | ライト・ダーク両方のテーマ | マークが背景に埋もれない |
| 10 | 5,000 件超の OneDrive のフォルダをスクロール | 引っかかりが今と同程度（`app.log` に時間切れの WARN が増えない） |

## 7. 危険と懸念

| # | 内容 | 影響 | 対策 |
|---|---|---|---|
| R1 | `System.StorageProviderState` の値の一覧を公式文書で確認できていない（Microsoft Learn のプロパティのページが 404）。1・2 は実測からの推定、3 以降は未確認 | 誤った状態を出す | 段階 0 で Windows SDK の `propkey.h` か Win32 メタデータで確認。確認できない値はマークなし。ログに未対応の値を書く |
| R2 | マークの絵がエクスプローラーと違う | 見た目の違和感。同期アプリの独自アイコン（共有など）は出ない | 色・形を寄せる。完全一致は狙わない（仕様に明記） |
| R3 | プロパティの読み取りがクラウドのプロパティ ハンドラーを呼び、遅い・止まる可能性 | 表示の遅れ、ワーカーの占有 | 既存のワーカー（2 本、3 秒の時間切れ、取り消し）の中で読む。ローカルの項目は問い合わせない（§4.1 の 4） |
| R4 | `SHCreateItemFromParsingName` / プロパティの読み取りがファイルのダウンロード（ハイドレーション）を起こさないこと | 意図しない通信・「FolderDeck がダウンロードしています」の通知 | 状態のプロパティはプレースホルダーのメタデータで、内容は読まない（推定）。段階 1 で、オンラインのみのファイルの属性が変わらないことを手動で確認（§6.2 の 1 のあと属性を確認） |
| R5 | 1 項目あたりの COM 呼び出しが 1 回増える（OneDrive 配下のフォルダと、属性で決まらないファイル） | CPU・時間 | 20 秒のキャッシュ、表示中の項目だけ（今と同じ） |
| R6 | 属性での判定が古くなる（§5.5） | ダウンロード直後に雲のまま | ワーカーで属性を読み直す（推奨案） |
| R7 | フォルダの状態 10、ショートカットの 9 など、意味の分からない値がある | フォルダにマークが出ない場合が残る | マークなしにする（今と同じ見た目で悪化はしない）。ログで値を集める |
| R8 | Segoe Fluent Icons の無い環境（Windows 10） | 字形の違い | MDL2 Assets に落とす。どちらも無ければマークなし |

## 8. 作業手順

| 段階 | 内容 | 完了条件 |
|---|---|---|
| 0 | 値の確認：`PKEY_StorageProviderState` の format ID・PID と値の一覧を SDK で確認。この PC で「常に保持」「同期中」「エラー」の項目を作って実測（§2.2 の表を埋める）。プロパティの読み取りでハイドレーションしないことの確認（R4） | §5.1 の `FromProviderState` の対応表が確定 |
| 1 | Core の規則とテスト（§5.1、§6.1） | `CloudSyncRulesTests` が通る |
| 2 | Shell・ViewModel・ビュー（§5.2〜5.6） | `dotnet build FolderDeck.sln -c Debug` が通り、§6.2 の 1〜4、6、8 |
| 3 | マークの絵（§5.4）とテーマの確認 | §6.2 の 9、10 |
| 4 | 文書（§5.7） | 仕様 12.1・overview の更新が同じコミットに入る |

- コミット名（案）：`20261203_fix_onedrive_sync_state_marks`
- 見積り：段階 0 が 0.5 日、1〜4 で 1.5 日。

## 9. ADR

### ADR-1：OneDrive の同期状態をオーバーレイ以外から求める

- **状況**：FolderDeck は同期状態をアイコン オーバーレイ ハンドラーからだけ得ていた。cloud files API の同期ルート（OneDrive のファイル オンデマンド）では、Windows が状態を描き、同期アプリのハンドラーは何も返さない（§2.1 F5・F7）。
- **決定**：オーバーレイを先に問い合わせ、0 のときだけファイル属性と `System.StorageProviderState` から状態を求め、アプリが描くマークを出す。
- **検討した案**：

| 案 | 内容 | 採否と理由 |
|---|---|---|
| A | オーバーレイ → 属性 → `StorageProviderState`（本案） | 採用。Google Drive などの挙動を保ったまま OneDrive を直せる。値は Windows のプロパティで、同期アプリに依存しにくい |
| B | 属性だけ | 不採用。ファイルの「オンラインのみ」「常に保持」は分かるが、フォルダ・同期中・エラーが分からない |
| C | cloud files API（`CfGetPlaceholderStateFromAttributeInfo` など）を直接呼ぶ | 不採用（今は）。ハンドルを開く必要があり、属性以上の情報（同期中・エラー）は得られない |
| D | `System.StorageProviderUIStatus` を解釈し、同期アプリのアイコンを出す | 見送り。形式と手順を確認できていない。エクスプローラーに最も近いので、A のあとで再検討 |
| E | エクスプローラーのビュー（`IShellView`）に描かせる | 不採用。FolderDeck の独自の描画と両立しない |

- **結果**：OneDrive の状態が出る。マークの絵はエクスプローラーと違う。同期アプリ独自の状態は出ない。状態の値の対応は表で持ち、未対応の値はマークなしにする。

## 10. 実装結果

### 10.1 段階 0 の確認結果

| 項目 | 結果 | 確かめ方 |
|---|---|---|
| `PKEY_StorageProviderState` | `{E77E90DF-6271-4F5B-834F-2DD1F245DDA4}, 3`、VT_UI4 | `PSGetPropertyDescriptionByName` |
| 値の一覧 | 0 なし、1 オンライン時に使用可能、2 このデバイスで使用可能、3 このデバイスで常に使用可能、4・5・10 同期保留中、6 同期中、7 エラー、8 警告、9 除外（非同期） | プロパティの説明の `GetEnumTypeList`（Windows 自身の表示名） |
| 読み方 | `GPS_FASTPROPERTIESONLY` では取れない（E_FAIL / E_NOINTERFACE）。`GPS_EXTRINSICPROPERTIESONLY`（0x200）で取れる（1 件 70〜140 ms、初回 300〜500 ms） | 検証用スクリプト |
| ダウンロードしないこと（R4） | 読んだあともオンラインのみのファイルの属性（`0x401620`）が変わらない | 同上、属性を読み直し |

`System.StorageProviderUIStatus`（同じ fmtid、pid 2）は VT_STREAM。中身は今回も解釈していない（§3.2 のまま）。

### 10.2 提案との違い

| # | 提案（§4・§5） | 実装 | 理由 |
|---|---|---|---|
| D1 | 属性で決まるファイルは問い合わせない | 問い合わせる項目ではプロバイダーの値を先に使い、属性は読めないときの代わり（`CloudSyncRules.Resolve`） | 「常に保持」にした直後のダウンロード中など、属性だけでは同期中・エラーを取りこぼす |
| D2 | 属性に REPARSE_POINT もクラウドの属性もない項目は問い合わせない | それに加え、**親フォルダが同期ルートの下なら問い合わせる**（`IsUnderSyncRoot`、フォルダごとに 5 分キャッシュ） | Windows はエクスプローラー以外のプロセスにプレースホルダーを隠す（placeholder compatibility mode）。FolderDeck からはダウンロード済みのファイルが `0x20`（REPARSE_POINT なし）、オンラインのみが `0x400020` に見え、最初の実装ではダウンロード済みのファイルにマークが出なかった |
| D3 | `GetAsync(path, attributes, isDirectory, ct)` で一覧の属性を渡す | `GetAsync(path, ct)` のまま。ワーカーで `File.GetAttributes` を読み直す | §5.5 の推奨案。一覧の属性はダウンロードで更新されない |
| D4 | `SHCreateItemFromParsingName` → `IShellItem2.GetUInt32` | `SHGetPropertyStoreFromParsingName`（`GPS_EXTRINSICPROPERTIESONLY`）→ `IPropertyStore.GetValue` | NativeMethods に既にあり、フラグでファイルを開かないことを保証できる |
| D5 | Segoe Fluent Icons の字形 | ジオメトリで描く（`CloudStateIcons`） | フォントの有無（Windows 10）に左右されない。R8 は解消 |
| D6 | 状態の表に「同期中・エラー」は段階 0 のあと | `Syncing`（4・5・6・10）、`Warning`（8）、`Error`（7）まで対応 | 段階 0 で値が確定した |
| D7 | `NoteCloudFileWithoutOverlay` | `NoteCloudFileWithoutMark`：属性と cloud files の状態の値も書く。最初に問い合わせた 1 件の値と時間も INFO で書く | 未対応の値・遅さを `app.log` で見られるように |

### 10.3 変更したファイル

| ファイル | 内容 |
|---|---|
| `src/FolderDeck.Core/Listing/CloudSyncState.cs`（新規） | `CloudSyncState`、`CloudSyncRules` |
| `src/FolderDeck.App/Shell/CloudStateIcons.cs`（新規） | マークの絵 |
| `src/FolderDeck.App/Shell/ShellInterop.cs` | `GetStorageProviderState` |
| `src/FolderDeck.App/Shell/SyncOverlayCache.cs` | `SyncMark`、`Read`、`IsUnderSyncRoot`、`ImageOf` / `MarkOf` の引数、`Forget` で同期ルートのキャッシュも捨てる、記録 |
| `src/FolderDeck.App/ViewModels/CardViewModel.cs` | `_syncMark`、`SyncMark` → `SyncMarkImage` に改名 |
| `src/FolderDeck.App/Views/DetailsRowView.xaml.cs` | 「状態」列のバインド名 |
| `tests/FolderDeck.Core.Tests/CloudSyncRulesTests.cs`（新規） | §6.1 の 4 件（Theory 込みで 21 ケース） |
| `docs/specification.md` | 目次、§12.1 |
| `dev/docs/codebase_overview.md` | §2.1・§2.2 のファイルマップ、§5 の改修レシピ、§6 のテスト対応表、§7 の落とし穴と目次 |

### 10.4 検証

- 自動テスト：`dotnet test tests/FolderDeck.Core.Tests -c Debug --filter CloudSyncRules` → 21 件合格。
- ビルド：`dotnet build FolderDeck.sln -c Debug` → 警告・エラーなし。
- 手動確認（検証用のデータフォルダ、本番の設定のコピー）：

| §6.2 | 結果 |
|---|---|
| 1 オンラインのみ | 詳細表示のアイコン・「状態」列・カードの左下に青い雲 |
| 3 常に保持 | `wifi_reconn.bat`（PINNED）に緑の円のチェック |
| 使用可能 | ダウンロード済みの .xlsx・.txt・.log に緑の枠のチェック |
| フォルダ | 中にオンラインのみがあれば雲、全部ローカルならチェック、同期保留中（10）は青い円の矢印 |
| ショートカット | マークなし（今までどおり） |
| 2・4（ダウンロード・空き領域を増やす）、5（アップロード中）、7（Google Drive）、8（設定オフ）、9（ライト テーマ）、10（5,000 件超） | **未実施**。ファイルの状態を変える操作は利用者の OneDrive を変えるため行っていない。Google Drive はこの PC にない |

### 10.5 残存リスク

- 1 件 70〜140 ms の問い合わせが OneDrive 配下の表示中の項目ごとに増える（20 秒キャッシュ、ワーカー 2 本、BelowNormal）。60 件の画面で全部のマークが出るまで数秒かかる。体感での引っかかりは未確認（§6.2 の 10）。
- 初回の表示で 1 件だけマークが遅れる（自動更新の次の確認で出る）ことが 1 回あった。原因は未特定（問い合わせの時間切れの可能性）。
- 警告・エラーのマークは実物で確認していない（この PC で再現できない）。
- OneDrive のルート フォルダ自体（`OneDrive - Honda`）は、親（ユーザーのフォルダ）が同期ルートの外で、属性も隠れるため、マークが出ない場合がある。

### 10.6 調査中に見つけた別の不具合（本 SOW の対象外）

- 一覧のアイコン（`IconCache`）が、起動直後に拡張子ごとのアイコンを null で取ってしまい、そのセッションの間その拡張子のアイコンが出ないことがある。変更前のコードでも 6 回中 2 回再現（`.xlsx`、例外なし、`SHGetFileInfo` が失敗）。null を永久にキャッシュする `IconCache.Remember` が原因の一つ。
- 起動直後の作業セットが 1.5〜1.9 GB（managed 8 MB）。配布版の 0.8.8 でも同じ。他社の DLL（`DGAgent` など）の読み込みの影響か未調査。
