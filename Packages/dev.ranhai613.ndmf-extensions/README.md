# Ranhai's NDMF Extensions (RNE)

## English

RNE provides NDMF extensions for VRChat avatars. It has been tested with Unity 2022.3.22f1, NDMF 1.15.1, and VRChat Avatars SDK 3.10.7. Modular Avatar is optional.

### Components

In Unity, open **Ranhai's NDMF Extensions** from the **Add Component** menu.

- **RNE Blendshape Animation Sync** syncs position, rotation, scale, and other properties in the `SyncClip` to the weight of a selected BlendShape. A weight of 0% plays the start of the clip, and 100% plays the end. Edit mode previews Transform changes only.
- **RNE Skinned Mesh Constraint** attaches an object to the surface of a skinned mesh. Use it when the attachment point is influenced by multiple bones and needs to follow BlendShape deformation as well. **Bake Binding** saves the attachment position and orientation in the Prefab for distribution. NDMF generates the required constraints at build time.
- **RNE Skinned Mesh Blendshape Constraint** makes an object follow BlendShape deformation at its attachment point. Use it when a single bone already drives the attachment, for example through MA Bone Proxy, and the object also needs to follow BlendShapes. This lightweight component animates the Transform directly, requiring no VRC Constraints. **Bake Binding** saves the attachment data.
- **RNE Skinned Mesh Bone Constraint** follows changes in the position and orientation of the attachment surface caused by bone movement. Use it for attachment points influenced by multiple bones when you only need to follow bone deformation. Binding and preview use the surface at zero BlendShape weights. **Bake Binding** saves the attachment data, and NDMF generates the required constraints at build time.

## 日本語

VRChat アバター向けの NDMF 拡張です。検証環境は Unity 2022.3.22f1、NDMF 1.15.1、VRChat Avatars SDK 3.10.7 です。Modular Avatar は任意です。

### コンポーネント

Unity の Add Component メニューから **Ranhai's NDMF Extensions** を開きます。


- **RNE Blendshape Animation Sync** は、指定した BlendShape のウェイトに応じて `SyncClip` の位置・回転・スケールやその他のプロパティを同期します。BlendShape の 0% がクリップの先頭、100% が末尾に対応します。編集モードでは Transform の追従のみプレビューできます。
- **RNE Skinned Mesh Constraint** は、オブジェクトをスキンメッシュの表面に追従させます。ボーンと BlendShape の両方に対応し、複数ボーンのウェイトを持つ頂点も使えます。追従させたい箇所が複数ボーンのウェイトを持ち、かつ Blendshape の変形にも対応したいときに使います。**Bake Binding** で配布用 Prefab に取り付け位置と姿勢を保存でき、必要な Constraint は NDMF のビルド時に生成されます。
- **RNE Skinned Mesh Blendshape Constraint** は、取り付け面の BlendShape にオブジェクトを追従させます。追従するボーンが１つだけで、 MA Bone Proxy などでボーン追従が足りていて、追加で Blendshape にも追従させたいときに使います。VRC Constraintを使用せず軽量です。** Bake Binding** で取り付け情報を保存できます。
- **RNE Skinned Mesh Bone Constraint** は、ボーンによる取り付け面の位置と向きの変化に追従します。バインドとプレビューには BlendShape の変位を含めず、複数ボーンのウェイトにも対応します。追従させたい箇所が複数ボーンのウェイトを持ち、 Blendshape の対応が必要ない時に使います。**Bake Binding** で取り付け情報を保存でき、必要な Constraint は NDMF のビルド時に生成されます。
