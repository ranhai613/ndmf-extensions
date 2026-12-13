# Ranhai's NDMF Extensions (RNE)

[English](README.md)

RNE は、VRChat アバター向けの BlendShape アニメーション同期と、スキンメッシュ表面への取り付け機能を提供するNDMF拡張です。

## コンポーネント

- **RNE Blendshape Animation Sync** は、指定した BlendShape のウェイトに応じて `SyncClip` の位置・回転・スケールやその他のプロパティを同期します。BlendShape の 0% がクリップの先頭、100% が末尾に対応します。編集モードでは Transform の追従のみプレビューできます。
- **RNE Skinned Mesh Constraint** は、オブジェクトをスキンメッシュの表面に追従させます。ボーンと BlendShape の両方に対応し、複数ボーンのウェイトを持つ頂点も使えます。追従させたい箇所が複数ボーンのウェイトを持ち、かつ Blendshape の変形にも対応したいときに使います。**Bake Binding** で配布用 Prefab に取り付け位置と姿勢を保存でき、必要な Constraint は NDMF のビルド時に生成されます。
- **RNE Skinned Mesh Blendshape Constraint** は、取り付け面の BlendShape にオブジェクトを追従させます。追従するボーンが１つだけで、 MA Bone Proxy などでボーン追従が足りていて、追加で Blendshape にも追従させたいときに使います。VRC Constraintを使用せず軽量です。**Bake Binding** で取り付け情報を保存できます。
- **RNE Skinned Mesh Bone Constraint** は、ボーンによる取り付け面の位置と向きの変化に追従します。バインドとプレビューには BlendShape の変位を含めず、複数ボーンのウェイトにも対応します。追従させたい箇所が複数ボーンのウェイトを持ち、 Blendshape の対応が必要ない時に使います。**Bake Binding** で取り付け情報を保存でき、必要な Constraint は NDMF のビルド時に生成されます。

## VRChat Creator Companion でインストール

1. [VPM リポジトリのページ](https://ranhai613.github.io/ndmf-extensions/) を開き、**Add to Creator Companion** を選びます。
2. Creator Companion でアバタープロジェクトの **Manage Project** を開き、**Ranhai's NDMF Extensions** をインストールします。
3. Unity の **Add Component → Ranhai's NDMF Extensions** からコンポーネントを追加します。

## リリース手順

GitHub の **Settings → Pages** で公開元に **GitHub Actions** を選びます。ワークフローが配布サイトを生成するため、`vpm-site` ブランチも GitHub に置きます。

[package.json](Packages/dev.ranhai613.ndmf-extensions/package.json) のバージョンを更新してから、デフォルトブランチの **Release and VPM listing** を **publish_release** をオンにして実行します。GitHub Release が作成され、VPM リストも更新されます。既存リリースの編集・削除後に VPM リストだけを更新するときは、**publish_release** をオフにして実行します。

[MIT ライセンス](LICENSE)
