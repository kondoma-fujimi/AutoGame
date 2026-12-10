# CodeNavigation

## 目的

プロジェクトのソースと構造を見やすく表示し、初めて触れる人の理解や実装の把握を助ける。

## 技術構成

- 実装先: `AutoGame/CodeNavigation`
- .NET 10 の WPF デスクトップアプリと Blazor UI を組み合わせた構成。
- WPF の画面内に WebView2 を配置し、Blazor の画面を表示する。
- ASP.NET Core の Blazor ホストは WPF プロセス内で起動し、`127.0.0.1` の一時ポートだけで待ち受ける。
- 画面の操作は Blazor Interactive Server で処理する。WASM クライアントプロジェクトもソリューションに含むが、現在のメイン画面では使用していない。

## フォルダー構成

```text
AutoGame/CodeNavigation/
├── CodeNavigation.slnx                 ソリューション
├── CodeNavigation.Desktop/             WPF デスクトップシェル
│   ├── App.xaml                        WPF アプリケーション定義
│   ├── App.xaml.cs                     Blazor ホストの起動と終了
│   ├── MainWindow.xaml                 WPF ヘッダー、選択ボタン、WebView2
│   ├── MainWindow.xaml.cs              フォルダー選択、ドロップ、Blazor への通知
│   └── CodeNavigation.Desktop.csproj   WPF、WebView2、ホストへの参照
├── CodeNavigation/                     ASP.NET Core / Blazor ホストとメイン UI
│   ├── Program.cs                      Blazor サービス・ミドルウェア・ルート設定
│   ├── CodeNavigation.csproj           ホスト設定と Client への参照
│   ├── Components/
│   │   ├── App.razor                   HTML ドキュメントと JavaScript 読み込み
│   │   ├── Routes.razor                ページのルーティング
│   │   ├── _Imports.razor              Razor 共通 using
│   │   ├── Shared/
│   │   │   └── DiagramView.razor       関数フロー SVG 図とノード選択
│   │   ├── Layout/
│   │   │   └── MainLayout.razor        共通レイアウト
│   │   └── Pages/
│   │       └── Home.razor              3 ペイン UI、フォルダー走査、検索、コード表示
│   ├── Analysis/
│   │   └── ProjectAnalyzer.cs          対応ファイルの抽出、シンボル・参照・呼び出し解析
│   ├── Storage/
│   │   └── ProjectStore.cs             保存済みプロジェクトとファイル別メモの永続化
│   ├── Properties/
│   │   └── launchSettings.json         Web ホスト単体起動時の設定
│   ├── appsettings*.json               ASP.NET Core の設定
│   └── wwwroot/
│       ├── app.css                     メイン画面のスタイル
│       ├── codeNavigation.js           WPF と Blazor のメッセージ連携
│       └── lib/bootstrap/              Bootstrap の静的ファイル
└── CodeNavigation.Client/              Blazor WebAssembly クライアント
    ├── Program.cs                      WASM クライアントの起動処理
    ├── _Imports.razor                  Razor 共通 using
    ├── Pages/Counter.razor              テンプレート由来のサンプルページ
    ├── wwwroot/appsettings*.json        クライアント側の設定
    └── CodeNavigation.Client.csproj     WASM クライアント設定
```

上記は主要なファイルを示す。`Components/Pages/Error.razor`、`NotFound.razor`、`Weather.razor` や `Layout/NavMenu.razor` など、テンプレート由来のページ・コンポーネントも残っている。
`bin`、`obj`、`.vs` はビルド・IDE が生成するフォルダーで、ソース構成には含めない。

## 起動と画面表示の流れ

1. WPF の `App.OnStartup` が Blazor ホストを生成する。
2. ホストの待ち受け先を `http://127.0.0.1:0` に設定して起動する。ポート番号 `0` は空いているポートの自動割り当てを意味する。
3. ホストから実際の待ち受け URL を取得し、`MainWindow` に渡す。
4. `MainWindow` が WebView2 を初期化し、その URL を表示する。
5. ウィンドウ終了時に WPF アプリがホストを停止・破棄する。

Web ホストの構築処理は `Program.CreateWebApplication` に分離している。単体起動では `Program.Main` から同じホストを実行し、WPF 起動ではそのファクトリーを呼び出す。

## フォルダー選択とドロップの連携

- 「フォルダーを開く」ボタンは WPF のネイティブボタン。クリックすると `OpenFolderDialog` を表示する。
- 選択後、WPF がフォルダーパスを `ExecuteScriptAsync` で `wwwroot/codeNavigation.js` に渡し、JavaScript の `DotNetObjectReference` 経由で Blazor の画面へ通知する。
- Blazor の初期化前に届いた通知は、JavaScript 側でコールバック登録まで保留する。
- ドラッグ中のフォルダーは WPF ウィンドウの `PreviewDragOver` / `PreviewDrop` で受け取る。WebView2 自身の外部ドロップを無効にして、ウィンドウ側で処理する。
- ドロップ対象はアプリウィンドウ全体。1つのフォルダーを受け付け、ファイルや複数項目の場合は画面に案内を表示する。
- WebView2 と Blazor の連携スクリプトは `wwwroot/codeNavigation.js`。

## 画面構成

- 左: プロジェクトのファイル一覧と検索
- 中央: ソースコード、アーキテクチャ、機能一覧、関数一覧、起動フローの表示切り替え
- 右: 選択中のファイルや関数の詳細、ファイル別メモ、ソース／フロー図の切り替え
- 左ペインで現在のプロジェクトを保存し、保存済みプロジェクトを一覧から再度開ける。
- アーキテクチャ、機能一覧、関数一覧、起動フロー、ソースの各タブを実装。
- 既存の3ペイン構成を維持する。アーキテクチャ／機能一覧の図は、別途まとめる仕様資料を確認してから設計・実装する。
- 関数・呼び出し関係やフロー図の関数ノードからソース行へ移動し、選択行を強調表示する。
- ソースファイルを選択中は、右ペインのボタンでコード表示と関数呼び出しフロー図を切り替える。
- ファイル別メモと保存済みプロジェクトは `%LocalAppData%\AutoGame\CodeNavigation\projects.json` に保存する。メモはプロジェクトの絶対パスとファイルの相対パスで識別する。

## 現在の実装

### フォルダー走査

- 上部の「フォルダーを開く」ボタンから Windows のフォルダー選択ダイアログを開き、選択したフォルダーを読み込む。
- エクスプローラーからフォルダーをアプリウィンドウ内のどこにドロップしても読み込む。フォルダーを1つだけ受け付ける。
- WPF がフォルダーの選択・ドロップを処理し、ローカルの Blazor 画面へ選択パスを通知する。
- C / C++ / C#、JavaScript / TypeScript、Markdown、HTML、XML / XAML、JSON、CSS / SCSS、Python、Makefile (`Makefile` / `GNUmakefile` / `.mk`) を再帰的に列挙する。
- `.git`、`.vs`、`bin`、`obj`、`node_modules`、`packages` という名前のフォルダーと、再解析ポイントは走査しない。
- ファイル一覧の上限は 5,000 件。相対パス順に表示する。
- 解析対象は 1 ファイル 1 MB 以下、合計 64 MB 以下。上限を超えたファイルや読み取りエラーは注意事項として表示する。
- フォルダーのアクセス拒否やパス異常などは、画面上のステータスメッセージで通知する。

### ファイル表示

- ファイル名または相対パスの一部で、大文字・小文字を区別せずに絞り込む。
- 一覧でファイルを選ぶと内容を表示する。初回読み込み時は先頭のファイルを選択する。
- アーキテクチャ／機能一覧のファイル項目と関数フロー図のノードを選ぶと対応するソースを開く。関数ノードは宣言行へ移動する。
- 1 MB を超えるファイルは表示しない。
- 右ペインにはファイル名、相対パス、ファイルサイズ、拡張子とファイル別メモを表示する。メモは保存ボタンで明示的に保存され、ファイルを切り替える際にも未保存の内容を保存する。
- ファイルの読み取りに失敗した場合はエラーを画面に表示する。

### プロジェクト解析

- アーキテクチャ: 対象言語の内訳、フォルダー別ファイル数、ソース内の `using` / `import` / `#include` / HTML `src`・`href` を一覧表示する。図の形式は仕様資料を確認後に決定する。
- 機能一覧: C / C++ / C# / JS / TS の型・関数、Markdown / HTML の見出し、Makefile のターゲットを抽出し、選択すると該当ソースへ移動する。フォルダー間のやり取りを結ぶ図は仕様資料を確認後に設計する。
- 関数一覧: C 系言語と JS / TS の関数・メソッドを表示する。選択するとファイルと宣言行へ移動する。
- 呼び出し元・呼び出し先: 関数本体から識別子呼び出しを抽出し、解析対象内に同名定義があれば関係付ける。関係項目もクリックして移動できる。
- ファイル内の呼び出しフロー: 右ペインから切り替える。選択中ファイル内の関数と、直接呼び出す解析対象関数を図示する。関数ノードから宣言行へ移動できる。
- 起動フロー: `main`、`Main`、`OnStartup` など既知のエントリーポイントと、その関数から検出した呼び出し先を表示する。
- 保存済みプロジェクト: 「このプロジェクトを保存」で一覧に登録し、「保存済みプロジェクトを開く」で再解析する。保存先はユーザーごとの `%LocalAppData%\AutoGame\CodeNavigation\projects.json`。
- `ProjectAnalyzer` はパッケージ追加不要の字句・正規表現ベース解析。参照は文字列として抽出するが、参照先ファイルやフォルダー間の依存関係解決は未実装。アーキテクチャ／機能一覧の図は仕様資料を確認してから設計する。

### 主な実装ファイル

- `CodeNavigation.Desktop/App.xaml.cs`: ホストをループバックの一時ポートで起動し、終了時に停止する。
- `CodeNavigation.Desktop/MainWindow.xaml` / `.xaml.cs`: WebView2 を表示し、Windows のフォルダー選択とウィンドウ全体へのフォルダードロップを処理する。
- `CodeNavigation/Program.cs`: Blazor Interactive Server と WebAssembly のサービス、静的ファイル、ルートを設定する。
- `CodeNavigation/Components/Pages/Home.razor`: 画面、フォルダー列挙、検索、ソース表示、解析タブ、メモ／プロジェクト操作、シンボル間移動、WPF からの応答を実装する。
- `CodeNavigation/Components/Shared/DiagramView.razor`: 共通 SVG 図を描画し、図のノード選択をページに通知する。
- `CodeNavigation/Analysis/ProjectAnalyzer.cs`: 対応ファイルの読込、型・関数・見出し・Makefile ターゲット・参照抽出と、プロジェクト内の呼び出し関係を解析する。
- `CodeNavigation/Storage/ProjectStore.cs`: ユーザー領域の JSON に保存済みプロジェクトとファイル別メモを読み書きする。
- `CodeNavigation/wwwroot/codeNavigation.js`: フォルダー選択要求と WPF からの結果を中継する。
- `CodeNavigation/wwwroot/app.css`: 3 ペイン画面とレスポンシブレイアウトのスタイルを定義する。

## ビルドと起動

リポジトリルートで実行する。

```powershell
dotnet build AutoGame\CodeNavigation\CodeNavigation.slnx
dotnet run --project AutoGame\CodeNavigation\CodeNavigation.Desktop\CodeNavigation.Desktop.csproj
```

WPF プロジェクトは `Microsoft.Web.WebView2` を参照する。実行環境には WebView2 Runtime が必要。

## 今後の機能

- フォルダー階層を展開・折りたたみできるツリー表示
- 引数・戻り値・使用変数の構文解析と、より正確なオーバーロード解決
- ソースコードの編集
- draw.io XML の読み書きと、ソースとの不一致箇所の明示
