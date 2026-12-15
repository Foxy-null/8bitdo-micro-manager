# Micro Manager

8BitDo Micro のキーボードモード（K）用にキーを割り当てる非公式の Windows アプリです。

## ダウンロードと起動

GitHub Releases から [MicroManager.exe（Windows x64）](https://github.com/Foxy-null/8bitdo-micro-manager/releases/latest/download/MicroManager.exe) をダウンロードし、ダブルクリックで起動します。

![Micro Manager のメイン画面。画像の A ボタンと、右側の割り当て欄の G が点灯している](docs/images/main.png)

## A ボタンに Ctrl＋Z を割り当てる

| 1. アプリ画面の A ボタンをクリック | 2. キーボードで <kbd>Ctrl</kbd> + <kbd>Z</kbd> を押して離す | 3. PC に保存 |
| :---: | :---: | :---: |
| ![A ボタンの位置](docs/images/button-a.png) | ![入力中の Ctrl と Z](docs/images/shortcut.png) | ![変更した A の割り当てと保存ボタン](docs/images/save.png) |

## プロファイルの取り込みと保存先

左上のメニューからキー割り当ての JSON ファイルをインポートすると、PC に新しいプロファイルとして自動保存されます。

| 左上のメニュー | 保存先　`%LOCALAPPDATA%\8bitdo-micro-manager` |
| :---: | :--- |
| <img src="docs/images/profiles.png" width="294" alt="プロファイルメニューの「インポート」と「ローカルフォルダーを閲覧」"> | プロファイル<br>`profiles\*.json`<br><br>テーマとプロファイルの選択・並び順<br>`settings.json`<br><br>本体の設定のバックアップ<br>`backups\micro-*.bin` |
