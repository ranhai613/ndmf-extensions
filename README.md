# Ranhai's NDMF Extensions (RNE)

[日本語](README.ja.md)

RNE is a NDMF extension that adds BlendShape animation sync and skinned mesh attachments to VRChat avatars.

## Components

- **RNE Blendshape Animation Sync** syncs position, rotation, scale, and other properties in the `SyncClip` to the weight of a selected BlendShape. A weight of 0% plays the start of the clip, and 100% plays the end. Edit mode previews Transform changes only.
- **RNE Skinned Mesh Constraint** attaches an object to the surface of a skinned mesh. Use it when the attachment point is influenced by multiple bones and needs to follow BlendShape deformation as well. **Bake Binding** saves the attachment position and orientation in the Prefab for distribution. NDMF generates the required constraints at build time.
- **RNE Skinned Mesh Blendshape Constraint** makes an object follow BlendShape deformation at its attachment point. Use it when a single bone already drives the attachment, for example through MA Bone Proxy, and the object also needs to follow BlendShapes. This lightweight component animates the Transform directly, requiring no VRC Constraints. **Bake Binding** saves the attachment data.
- **RNE Skinned Mesh Bone Constraint** follows changes in the position and orientation of the attachment surface caused by bone movement. Use it for attachment points influenced by multiple bones when you only need to follow bone deformation. Binding and preview use the surface at zero BlendShape weights. **Bake Binding** saves the attachment data, and NDMF generates the required constraints at build time.

## Install with VRChat Creator Companion

1. Open the [VPM repository page](https://ranhai613.github.io/ndmf-extensions/) and select **Add to Creator Companion**.
2. In Creator Companion, open **Manage Project** for your avatar project and install **Ranhai's NDMF Extensions**.
3. In Unity, find the components under **Add Component → Ranhai's NDMF Extensions**.

## Publish a release

Enable **GitHub Actions** as the source in **Settings → Pages**. Keep the `vpm-site` branch on GitHub so the workflow can build the listing from it.

Update the version in [package.json](Packages/dev.ranhai613.ndmf-extensions/package.json), then run **Release and VPM listing** from the default branch with **publish_release** enabled. The workflow creates a GitHub release and refreshes the VPM listing. Leave **publish_release** disabled to rebuild the listing after editing or removing a release.

[MIT License](LICENSE)
