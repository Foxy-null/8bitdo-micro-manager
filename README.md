# Micro Manager

8BitDo Micro のキーボードモード（K）用にキーを割り当てる非公式の Windows アプリです。

## ダウンロードと起動

GitHub Releases から [MicroManager.exe（Windows x64）](https://github.com/Foxy-null/8bitdo-micro-manager/releases/latest/download/MicroManager.exe) をダウンロードし、ダブルクリックで起動します。

![Micro Manager のメイン画面。画像の A ボタンと、右側の割り当て欄の G が点灯している](docs/images/main.png)

## Micro を接続する

下側面のスイッチを **K** に合わせ、❤ で電源を入れます。アプリが設定用の `80EL` からキー割り当てを読み出します。画面のランプが水色に点滅したら、本体の ❤ を押してください。

文字の入力には、Windows に `8BitDo Micro gamepad` をキーボードとして登録します。設定の読み出しとキーボードの登録は、どちらが先でも構いません。

- **初めて登録する場合**は、下側面の丸いボタンを約 1 秒長押しし、ランプが速く点滅したら離します。アプリが 1 台だけ見つけると Windows に登録を依頼します。複数台ある場合は「キーボードを選ぶ」で使用する Micro を選びます。Windows の確認画面が出たら機器名を確認して許可してください。
- **すでに登録している場合**は、丸いボタンを押さずに Windows の再接続を待ちます。

キーボードが探索中に見えなくなった場合、アプリは設定用の通信を一時停止してもう一度探します。探索後は同じ Micro に自動で再接続します。

アプリの接続ランプは設定の読み出しが完了すると点灯します。文字キーを割り当てたボタンをメモ帳で押すと、キーボードの入力も確認できます。

## A ボタンに Ctrl＋Z を割り当てる

| 1. アプリ画面の A ボタンをクリック | 2. キーボードで <kbd>Ctrl</kbd> + <kbd>Z</kbd> を押して離す | 3. PC に保存 |
| :---: | :---: | :---: |
| ![A ボタンの位置](docs/images/button-a.png) | ![入力中の Ctrl と Z](docs/images/shortcut.png) | ![変更した A の割り当てと保存ボタン](docs/images/save.png) |

## プロファイルの取り込みと保存先

左上のメニューからキー割り当ての JSON ファイルをインポートすると、PC に新しいプロファイルとして自動保存されます。

| 左上のメニュー | 保存先　`%LOCALAPPDATA%\8bitdo-micro-manager` |
| :---: | :--- |
| <img src="docs/images/profiles.png" width="294" alt="プロファイルメニューの「インポート」と「ローカルフォルダーを閲覧」"> | プロファイル<br>`profiles\*.json`<br><br>テーマとプロファイルの選択・並び順<br>`settings.json`<br><br>本体の設定のバックアップ<br>`backups\micro-*.bin` |
