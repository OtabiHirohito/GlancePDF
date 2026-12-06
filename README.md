# GlancePDF

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
[![.NET](https://img.shields.io/badge/.NET-8.0-blue.svg)](https://dotnet.microsoft.com/download/dotnet/8.0)

**GlancePDF** は、Windowsエクスプローラーと連動して、表示中のフォルダー内にあるPDFファイルのサムネイルを一覧表示するデスクトップアプリです。

エクスプローラー標準の表示では確認しづらいPDFの内容を、高速かつクリアなサムネイルで素早く確認することができます。

![スクリーンショット](./screenshot1.png)

## 🚀 主な機能

* **エクスプローラー自動追跡**: アクティブなエクスプローラーのパスを自動で検出し、表示内容を同期します。
* **高速レンダリング**: PDFの1ページ目を高品質なサムネイルとして素早く生成します。
* **自動キャッシュ＆遅延読み込み**: 生成済みサムネイルはメモリ/ディスクにキャッシュされ、2回目以降は即座に表示されます。画面内のPDFから優先的に読み込むため、ページ数が多いPDFや大量のPDFがあるフォルダでも快適に操作できます。
* **サイズ調整**: スライダーを使用して、サムネイルの表示サイズを動的に変更可能です。
* **再帰検索（階層指定）**: 📂 **サブフォルダ内のPDFも取得可能**。ツールバーの「階層」設定（0〜5）で、探索する深さを自由に指定できます。
* **部分拡大機能**: 🔍ボタンでサムネイルの一部を2倍に拡大表示。さらにX/Yスライダーで拡大位置を自由に調整可能です。
* **リスト同期**: エクスプローラー内でのファイルの並び順や、ファイルの追加・削除をリアルタイムに反映します（※階層0設定時）。
* **シンプル設計**: PDFの確認に特化した直感的なUI。

## 📋 動作要件

* **OS**: Windows 10 / 11 (64bit)
* **ランタイム**: [.NET 8.0 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)

## 🛠 使い方

1. `GlancePDF.exe` を実行します。
2. Windowsエクスプローラーで、PDFファイルが含まれるフォルダーを開きます。
3. `GlancePDF` のウィンドウに、そのフォルダー内のPDFサムネイルが自動的に表示されます。
4. ウィンドウ右上のスライダーで、サムネイルの大きさを調整できます。
5. **拡大ボタンとX/Yスライダー**を使うことで、PDFの特定箇所（タイトル部分など）を強調して表示できます。
6. PDFサムネイルをクリックすると、既定のPDFビューアでファイルが開きます。

![スクリーンショット2](./screenshot2.png)

## 📦 インストール / 開発

 ### インストール方法

1. 以下のリンクから最新の `GlancePDF.zip` をダウンロードします。

   [GlancePDF.zip をダウンロード](https://github.com/OtabiHirohito/GlancePDF/releases)

2. ダウンロードしたZIPファイルを任意の場所に展開します。
3. 展開したフォルダー内の `GlancePDF.exe` を実行します。

 ### ビルド方法

1. [Visual Studio 2022](https://visualstudio.microsoft.com/ja/vs/) または [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) をインストールします。
2. リポジトリをクローンします。

   ```bash
   git clone https://github.com/OtabiHirohito/GlancePDF.git
   ```

3. ソリューションファイル `GlancePDF.sln` を開いてビルドするか、コマンドラインで以下を実行します。

   ```bash
   dotnet build
   ```


## 🤝 寄付について

   このソフトを気に入っていただけた場合は、よろしければ以下の寄付先への支援をご検討ください。
<sub>本ソフトおよび制作者はリンク先の組織とは一切関係がございません。</sub>

* [寄付先1](https://www.unicef.or.jp/webapp/controller/bokin/combine_input.php?tabid=0.4929368036814241&pagetype=combine_individual_input "UNICEF")
* [寄付先2](https://tokyocatguardian.org/donation/ "東京キャットガーディアン")

## 📄 ライセンス

  このプロジェクトは **MITライセンス** のもとで公開されています。詳細は [LICENSE.txt](LICENSE.txt) をご覧ください。

  ---

  Created by 大度寛仁 / X (Twitter): [@OtabiHirohito](https://x.com/OtabiHirohito)
