# Nowline

（旧名 TaskbarNowPlaying。ソースのフォルダ名は TaskbarNowPlaying のまま）

タスクバーに、今聞いている曲（アルバムアート・曲名・アーティスト）を表示する常駐アプリ。
対象アプリを絞れる（初期状態は Spotify のみ）。クリックすると歌詞パネルが開く。

## 使い方

- 起動：`%LocalAppData%\Programs\Nowline\Nowline.exe`（Windows 起動時に自動で起動する。.NET 10 デスクトップランタイムが必要で、このPCには入っている）
- 曲名表示にマウスを乗せる → 前の曲／再生・一時停止／次の曲 ボタンが出る
- 曲名表示の下の細い線がシークバー。乗せると太くなって時間が出る。クリック・ドラッグでその位置へ飛ぶ
- 曲名表示をクリック → 歌詞パネルを開閉（Ctrl+Alt+L でも開閉できる）
- 歌詞の行をクリック → その行から再生
- 歌詞パネル右上の − / ＋ → 歌詞のタイミングを 0.5 秒ずつ調整（曲ごとに保存）
- 曲名表示や歌詞パネルを右クリック → 曲名をコピー／別の歌詞を選ぶ（LRCLIB・NetEase の候補）／歌詞を取り直す／この曲は歌詞なしにする／設定
- タスクトレイのアイコンを左クリック → 設定、右クリック → 歌詞パネル表示 / 設定 / 終了
- スタートメニューの「Nowline」を開くと、動いているアプリの設定画面が出る
- 設定画面：表示（モニター・置く場所・ずらす量・最小／最大の幅・背景の濃さ）、歌詞（オンオフ・行数・文字の大きさ・ショートカット）、対象アプリ、一般（広告中は隠す・自動起動）。スライダーは動かすとその場で反映され、キャンセルで元に戻る
- YouTube などの動画タイトル（"歌手 - 曲名 (Official Video)" など）は、曲名と歌手名に直して表示・歌詞検索する
- Spotify の広告中は表示しない（設定で切り替え）
- アイコンを作り直すとき：`powershell -File TaskbarNowPlaying\tools\make-icon.ps1`（app.ico を書き出す）

## 表示・非表示のルール

| 状態 | 表示 |
|---|---|
| 再生中 | 表示 |
| 一時停止中 | 半透明で表示 |
| 対象アプリを閉じた | 消える |
| 表示先モニターで全画面アプリが前面にある／タスクバーが自動で隠れている | 消える（タスクバーと同じ） |

右端基準のときは時計・通知領域の左隣、左端基準のときはウィジェット（天気）の右隣を「端」とみなして、そこから「端からずらす」分だけ離して置く。

## ファイルの場所

- 設定：`%AppData%\Nowline\settings.json`
- 歌詞キャッシュ：`%AppData%\Nowline\lyrics\`
- ログ：`%AppData%\Nowline\log.txt`

## 動作確認用の起動オプション

- `--demo`：音を出さずに「Queen - Bohemian Rhapsody を再生中」として表示する（歌詞の同期表示の確認用）
- `--demo=アーティスト|曲名|秒数|開始位置`：好きな曲で同じことをする（例：`"--demo=alouji|Lv.2 vision (feat. AssToro)|163|30"`）
- `--settings`：起動と同時に設定画面を開く
- `--trace`：表示部分が受け取ったマウス関係のメッセージをログに書く

## インストール先

- 本体：`%LocalAppData%\Programs\Nowline\Nowline.exe`
- 自動起動：`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` の `Nowline`（設定画面のチェックでオン／オフ）
- 更新するときは、アプリを終了してから `dotnet publish ... -o "%LocalAppData%\Programs\Nowline"` で上書きする

## ビルド

```
cd TaskbarNowPlaying
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o ..\publish
```

## 構成

| ファイル | 役割 |
|---|---|
| `MediaService.cs` | Windows のメディアセッション（GSMTC）の監視、許可リストでの絞り込み、再生位置の推定、再生操作 |
| `TaskbarLocator.cs` | 表示先モニターのタスクバーの位置、全画面ウィンドウに隠されているかの判定 |
| `TaskbarInsets.cs` | タスクバー上の時計・通知領域・ウィジェットの位置（UI Automation、3秒ごと） |
| `NowPlayingWindow.xaml` | タスクバー上の表示部分 |
| `LyricsWindow.xaml` | 歌詞パネル |
| `LyricsService.cs` | 歌詞の取得（LRCLIB → なければ NetEase）と LRC の解析、キャッシュ |
| `NetEaseLyrics.cs` | NetEase（網易雲音楽）の検索と歌詞取得（非公式 API） |
| `SettingsWindow.xaml` | 設定画面 |
| `TrayIcon.cs` | タスクトレイのアイコンとメニュー |
| `App.xaml.cs` | 全体の制御（配置の更新 300ms ごと、歌詞の更新 50ms ごと＝歌詞パネル表示中のみ） |
