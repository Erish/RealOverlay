# RealOverlay

SteamVR 空間内にグリーンバック（四角 / 円形）を配置する OpenVR オーバーレイです。
Virtual Desktop のパススルー（クロマキー）用に、指定したエリアだけを単色で覆います。

配置したグリーンバックは SteamVR の Standing 空間座標に固定されます。
HMD（カメラ）を回転・移動しても、置いた座標からは動きません（頭に追従しません）。

## 機能

- 形: 四角 / 円形（楕円）。円形は四隅が透明で、縁はクロマキーのにじみを避けるため硬い境界です
- 幅・高さ（m）、不透明度、色（緑 / 青 / マゼンタ / カスタム）を指定可能
- 「正面に配置」で HMD 正面の指定距離・左右上下オフセット位置に配置
  - 「垂直に立てる」ON（既定）: 頭の傾きによらず垂直な面として配置
  - OFF: 頭の向きそのままの面として配置
- 微調整: 空間座標 X/Y/Z と Yaw/Pitch/Roll を数値で直接編集（即時反映）
- SteamVR 内設定UI: グリーンバックの中に設定UIを表示し、コントローラーで指してトリガーで操作
  （表示切替・正面配置・形切替、幅/高さ/距離/不透明度スライダー、位置移動・Yaw/Pitch、色切替）。
  同じUIが SteamVR ダッシュボードにも表示され、ダッシュボードのレーザーでも操作可能
- 両グリップ同時押し（または `Ctrl+Alt+C`）でグリーンバック内の設定UIを表示/非表示。
  設定UI表示中はグリーンバックの周囲に枠線が出て、枠線をドラッグするとリサイズできる。
  上の枠の少し上にあるハンドルをドラッグすると位置移動でき、持ったままコントローラーを
  前に押すと奥へ、手前に引くと手前へ動く
- 描画は D3D11 共有テクスチャ（`SetOverlayTexture`）方式で、ホバーやスライダー値を
  リアルタイム更新してもチラつかない（D3D が使えない環境では SetOverlayRaw にフォールバック）
- ホットキー: `Ctrl+Alt+G` 表示/非表示、`Ctrl+Alt+R` 正面に再配置、`Ctrl+Alt+C` 設定UI
- 設定と配置座標は `%LocalAppData%\RealOverlay\settings.json` に保存され、次回起動時に復元

## 使い方

1. SteamVR を起動する
2. `RealOverlay.exe` を起動する（SteamVR に自動接続します）
3. 両グリップ同時押しでグリーンバック内に設定UIが出るので、コントローラーを向けて
   トリガーで形・サイズ・色・配置を調整する（枠線ドラッグでリサイズ、
   デスクトップ画面からでも設定可能）
4. Virtual Desktop 側でパススルーのクロマキー色をこの色（既定は緑 `#00FF00`）に合わせる

## ビルド

Windows で .NET 8 SDK が必要です。

```powershell
.\build.ps1
```

OpenVR SDK の C# バインディングと `openvr_api.dll` を
[ValveSoftware/openvr](https://github.com/ValveSoftware/openvr) から取得し、
自己完結型 win-x64 ビルドを `publish\` に出力します。
実行時は `RealOverlay.exe` と同じフォルダに `openvr_api.dll` が必要です。

## 備考

- オーバーレイは `SetOverlayTransformAbsolute`（TrackingUniverseStanding）で配置するため、
  SteamVR のルームセットアップ（Standing 原点）が基準になります。
  ルームセットアップをやり直すと座標の意味が変わるので、再配置してください。
- OpenVR SDK は Valve Corporation のライセンス（BSD 3-Clause）です。
  配布物には `OpenVR-LICENSE.txt` を同梱してください。
