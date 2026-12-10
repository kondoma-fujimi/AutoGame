# Blazor

# 全体構成
CodeNavigation
│
├ Components
├ wwwroot
├ App.razor
├ Routes.razor
└ Program.cs

CodeNavigation.Client
│
├ Pages
├ wwwroot
└ Program.cs

# テンプレート解説
[CodeNavigation]
- Properties：起動設定
- wwwroot：静的ファイル(css,js,image,icon)
- Components：一番重要
    - Layout：画面の共通レイアウト
    - Pages：現在のページ群
    - _Imports.razor：共通using
    - App.razor：Blazorアプリの入口
    - Routes.razor：URLルーティング
- appsettings.json：設定ファイル
- Program.cs：アプリ起動
[CodeNavigation.Client]
ブラウザ内で実行されるコード
- Pages：
- Program.cs：ブラウザ起動用