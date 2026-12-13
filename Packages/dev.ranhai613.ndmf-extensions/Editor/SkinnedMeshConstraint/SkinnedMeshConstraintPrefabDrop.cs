using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.runtime;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using static ranhai613.NDMFExtensions.RneEditorLanguage;

namespace ranhai613.NDMFExtensions
{
    [InitializeOnLoad]
    internal static class SkinnedMeshConstraintPrefabDrop
    {
        static SkinnedMeshConstraintPrefabDrop()
        {
            DragAndDrop.AddDropHandler(HandleProjectDrop);
        }

        private static DragAndDropVisualMode HandleProjectDrop(int targetId, string targetPath, bool perform)
        {
            if (!perform || EditorApplication.isPlayingOrWillChangePlaymode) return DragAndDropVisualMode.None;

            if (string.IsNullOrEmpty(targetPath) && targetId != 0)
                targetPath = AssetDatabase.GetAssetPath(targetId);
            if (!string.IsNullOrEmpty(targetPath) && !AssetDatabase.IsValidFolder(targetPath))
                return DragAndDropVisualMode.None;

            var constraints = FindUnbaked(DragAndDrop.objectReferences);
            if (constraints.Length == 0) return DragAndDropVisualMode.None;

            const string title = "RNE Skinned Mesh Constraint";
            var withoutBaking = Text("Create Without Baking", "ベイクせず作成");
            var cancel = Text("Cancel", "キャンセル");
            var decision = EditorUtility.DisplayDialogComplex(title,
                Text($"The objects being made into Prefabs contain {constraints.Length} unbaked Skinned Mesh Constraint(s). " +
                     "Bake their bindings using the current avatar poses before creating the Prefabs?\n\n" +
                     "This is especially useful when sharing a Prefab. Baking lets the Prefab appear where you intended " +
                     "on the recipient's avatar, even if their pose or BlendShape weights differ.",
                    $"Prefab 化するオブジェクトに未ベイクの Skinned Mesh Constraint が {constraints.Length} 個あります。" +
                    "現在のアバター姿勢でバインドをベイクしてから作成しますか？\n\n" +
                    "特に、Prefab を他の人と共有する場合、相手のアバターのポーズやブレンドシェイプの値が異なっていても、" +
                    "意図した位置に配置できます。"),
                Text("Bake and Create", "ベイクして作成"), cancel, withoutBaking);
            if (decision == 1) return DragAndDropVisualMode.Rejected;
            if (decision == 0 && !TryBakeBindings(constraints, out var failure))
            {
                return EditorUtility.DisplayDialog(title, failure + "\n\n" +
                    Text("Create without baking?", "ベイクせずに作成しますか？"),
                    withoutBaking, cancel) ? DragAndDropVisualMode.None : DragAndDropVisualMode.Rejected;
            }

            // Leave folder selection, Prefab variants, and asset creation to Unity's normal drop handler.
            return DragAndDropVisualMode.None;
        }

        internal static RNESkinnedMeshConstraint[] FindUnbaked(IEnumerable<Object> draggedObjects)
        {
            return draggedObjects.OfType<GameObject>()
                .Where(root => root != null && root.scene.isLoaded && !EditorUtility.IsPersistent(root))
                .SelectMany(root => root.GetComponentsInChildren<RNESkinnedMeshConstraint>(true))
                .Where(constraint => constraint.BakedBinding?.IsBaked != true)
                .Distinct()
                .ToArray();
        }

        internal static bool TryBakeBindings(IEnumerable<RNESkinnedMeshConstraint> constraints, out string failure)
        {
            var bindings = new List<(RNESkinnedMeshConstraint component, Transform avatarRoot, SkinnedMeshSurfaceBinding binding)>();
            foreach (var component in constraints)
            {
                var avatarRoot = RuntimeUtil.FindAvatarInParents(component.transform);
                if (avatarRoot == null)
                {
                    failure = Text($"'{component.name}' must be placed under an avatar before its binding can be baked.",
                        $"「{component.name}」のバインドをベイクするには、アバターの階層内に配置してください。");
                    return false;
                }
                if (!SkinnedMeshConstraintBuilder.TryBakeBinding(component, avatarRoot, out var binding, out var reason))
                {
                    failure = Text($"Could not bake '{component.name}'. {reason}",
                        $"「{component.name}」をベイクできませんでした。{reason}");
                    return false;
                }
                bindings.Add((component, avatarRoot, binding));
            }

            // Commit the group only after every binding has been resolved.
            foreach (var (component, avatarRoot, binding) in bindings)
                RNESkinnedMeshConstraintEditor.SaveBinding(component, binding, avatarRoot,
                    Text("Bake Skinned Mesh Bindings", "メッシュ拘束のバインドをベイク"));
            SceneView.RepaintAll();
            failure = null;
            return true;
        }
    }
}
