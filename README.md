# Micro Manager

8BitDo Micro のキーボードモード（K）用にキーを割り当てる非公式の Windows アプリです。

## ダウンロードと起動

GitHub Releases から [MicroManager.exe（Windows x64）](https://github.com/Foxy-null/8bitdo-micro-manager/releases/latest/download/MicroManager.exe) をダウンロードし、ダブルクリックで起動します。

![Micro Manager のメイン画面。画像の A ボタンと、右側の割り当て欄の G が点灯している](docs/images/main.png)

## Micro を接続する

キーの割り当てと PC への保存は、Micro の電源が切れていてもできます。本体に同期するには、下側面のスイッチを **K** に合わせ、❤ で電源を入れます。画面のランプが水色に点滅したら、本体の ❤ を押してください。設定の読み出しが終われば、この PC で入力できるようになる前でも「本体に同期」を使えます。

## この PC で入力する

Windows が自動で再接続すると、右上に **このPCで入力できます** と表示されます。画面の青いランプは、本体の設定だけを読み出せたときは 1 秒ごとに点灯と消灯を繰り返し、入力できるようになると点灯したままになります。

初めて使うときや、ほかの端末で使ったあとに接続が戻らないときは、次の手順で接続します。

1. 右上の **このPCで使う** を選びます。
2. 本体下側の丸いボタンを約 1 秒長押しし、青いランプが**速く点滅**したら指を離します。
3. 複数台見つかったら、使う Micro を選びます。初めての Micro はアプリが Windows に登録を依頼します。Windows の確認画面が出たら、機器名が `8BitDo Micro gamepad` であることを確認して許可してください。
4. 「このPCにつなぎ直しますか？」と表示された場合は、青いランプが速く点滅している間に **つなぎ直す** を選びます。通常の点滅のままなら「あとで」を選び、最初からやり直してください。

「つなぎ直す」を選ぶと、アプリがその Micro の[キーボード機能を一度オフにしてオンに戻します](https://learn.microsoft.com/ja-jp/windows/win32/api/bluetoothapis/nf-bluetoothapis-bluetoothsetservicestate)。接続に失敗すると、Windows から Micro の登録が消えることがあります。その場合は「登録し直す」を選び、同じ Micro をもう一度速い点滅にしてください。

「あとで」で案内を閉じても、編集内容は残り、本体への自動接続は続きます。本体への自動接続を一時停止するには、右上の接続メニューを開きます。

## A ボタンに Ctrl＋Z を割り当てる

| 1. アプリ画面の A ボタンをクリック | 2. キーボードで <kbd>Ctrl</kbd> + <kbd>Z</kbd> を押して離す | 3. PC に保存 |
| :---: | :---: | :---: |
| ![A ボタンの位置](docs/images/button-a.png) | ![入力中の Ctrl と Z](docs/images/shortcut.png) | ![変更した A の割り当てと保存ボタン](docs/images/save.png) |

## プロファイルの取り込みと保存先

左上のメニューからキー割り当ての JSON ファイルをインポートすると、PC に新しいプロファイルとして自動保存されます。

| 左上のメニュー | 保存先　`%LOCALAPPDATA%\8bitdo-micro-manager` |
| :---: | :--- |
| <img src="docs/images/profiles.png" width="294" alt="プロファイルメニューの「インポート」と「ローカルフォルダーを閲覧」"> | プロファイル<br>`profiles\*.json`<br><br>テーマとプロファイルの選択・並び順<br>`settings.json`<br><br>本体の設定のバックアップ<br>`backups\micro-*.bin` |
