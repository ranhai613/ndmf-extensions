#if UNITY_EDITOR
using nadena.dev.ndmf.preview;
using nadena.dev.ndmf.runtime;
using UnityEditor;
using UnityEngine;
using static ranhai613.NDMFExtensions.RneEditorLanguage;

namespace ranhai613.NDMFExtensions
{
    [CustomEditor(typeof(RNESkinnedMeshConstraint), true)]
    [CanEditMultipleObjects]
    internal sealed class RNESkinnedMeshConstraintEditor : Editor
    {
        private double _nextSurfaceCheck;
        private bool _canResolveSurface;

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            AvatarRelativeReferenceEditor.Draw<SkinnedMeshRenderer>(EditorGUILayout.GetControlRect(),
                serializedObject.FindProperty(nameof(RNESkinnedMeshConstraint.SourceMesh)),
                serializedObject.FindProperty(nameof(RNESkinnedMeshConstraint.SourceMeshPath)),
                Label("Source Mesh", "追従先メッシュ", "The skinned mesh to follow.", "追従するスキンメッシュです。"));
            DrawEnum(serializedObject.FindProperty(nameof(RNESkinnedMeshConstraint.BindMethod)),
                Label("Bind Method", "バインド方法"),
                Label("Closest Face", "最も近い面"), Label("Closest Vertex", "最も近い頂点"));
            if (target is RNESkinnedMeshBlendshapeConstraint)
                EditorGUILayout.HelpBox(Text(
                    "Place this object under the bone it should follow. BlendShapes animate its local position and rotation.",
                    "追従させたいボーンの下にこのオブジェクトを配置してください。BlendShape に応じてローカル位置と回転が変わります。"),
                    MessageType.Info);
            else if (target is RNESkinnedMeshBoneConstraint)
                EditorGUILayout.HelpBox(Text(
                    "Follows the position and orientation of the surface deformed by bones. Binding and preview use the surface at zero BlendShape weights.",
                    "ボーンで変形した表面の位置と向きに追従します。バインドとプレビューは BlendShape ウェイトがすべて 0 の形状を基準にします。"),
                    MessageType.Info);
            else
                DrawEnum(serializedObject.FindProperty(nameof(RNESkinnedMeshConstraint.Mode)),
                    Label("Mode", "拘束モード",
                        "Surface Orientation follows the deformed triangle. Baked Blend Shape Rotation uses one Parent Constraint and approximates the rotation.",
                        "面の向きは変形後の三角形に追従します。ベイク済みブレンドシェイプ回転は 1 つの Parent Constraint で回転を近似します。"),
                    Label("Surface Orientation", "面の向き"), Label("Baked Blend Shape Rotation", "ベイク済みブレンドシェイプ回転"));
            AvatarRelativeReferenceEditor.Draw<Transform>(EditorGUILayout.GetControlRect(),
                serializedObject.FindProperty(nameof(RNESkinnedMeshConstraint.SampleTarget)),
                serializedObject.FindProperty(nameof(RNESkinnedMeshConstraint.SampleTargetPath)),
                Label("Sample Target", "サンプル位置",
                    "Position used to find the nearest point. Defaults to this object's transform.",
                    "最も近い点を探す基準位置です。未指定の場合は、このオブジェクトの位置を使います。"));
            serializedObject.ApplyModifiedProperties();

            if (targets.Length == 1) DrawBindingControls((RNESkinnedMeshConstraint)target);
            DrawSelector();
        }

        private static void DrawEnum(SerializedProperty property, GUIContent label, params GUIContent[] choices)
        {
            var rect = EditorGUILayout.GetControlRect();
            using (var scope = new EditorGUI.PropertyScope(rect, label, property))
            {
                var oldMixed = EditorGUI.showMixedValue;
                EditorGUI.showMixedValue = property.hasMultipleDifferentValues;
                EditorGUI.BeginChangeCheck();
                var selection = EditorGUI.Popup(rect, scope.content, property.enumValueIndex, choices);
                if (EditorGUI.EndChangeCheck()) property.enumValueIndex = selection;
                EditorGUI.showMixedValue = oldMixed;
            }
        }

        private void DrawBindingControls(RNESkinnedMeshConstraint component)
        {
            var root = RuntimeUtil.FindAvatarInParents(component.transform);
            var saved = component.BakedBinding;
            if (saved?.IsBaked == true)
            {
                var source = AvatarRelativeReference.Resolve(root, component.SourceMesh, component.SourceMeshPath);
                if (Event.current.type == EventType.Layout && EditorApplication.timeSinceStartup >= _nextSurfaceCheck)
                {
                    _nextSurfaceCheck = EditorApplication.timeSinceStartup + 0.25;
                    _canResolveSurface = SkinnedMeshSurfaceBinding.TryResolve(source != null ? source.sharedMesh : null,
                        saved, out _);
                }
                if (!_canResolveSurface)
                    EditorGUILayout.HelpBox(Text("The baked surface could not be identified. Re-bake the binding on a compatible avatar.",
                        "保存済みの取り付け面を特定できません。対応するアバターでバインドをやり直してください。"),
                        MessageType.Warning);
                else
                    EditorGUILayout.LabelField(Text("Binding", "バインド状態"), Text("Baked", "ベイク済み"));
            }

            using (new EditorGUI.DisabledScope(root == null || EditorApplication.isPlayingOrWillChangePlaymode))
            {
                if (GUILayout.Button(Text("Bake Binding", "バインドをベイク")))
                {
                    if (SkinnedMeshConstraintBuilder.TryBakeBinding(component, root, out var binding, out var failure))
                    {
                        SaveBinding(component, binding, root, Text("Bake Skinned Mesh Binding", "メッシュ拘束のバインドをベイク"));
                        _nextSurfaceCheck = 0;
                        SceneView.RepaintAll();
                    }
                    else
                        EditorUtility.DisplayDialog(Text("Bake Binding", "バインドをベイク"), failure, "OK");
                }
            }

            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
            {
                if (saved?.IsBaked == true && GUILayout.Button(Text("Clear Binding", "バインドを消去")))
                {
                    SaveBinding(component, null, null, Text("Clear Skinned Mesh Binding", "メッシュ拘束のバインドを消去"));
                    _nextSurfaceCheck = 0;
                    SceneView.RepaintAll();
                }
            }
        }

        internal static void SaveBinding(RNESkinnedMeshConstraint component, SkinnedMeshSurfaceBinding binding,
            Transform avatarRoot, string label)
        {
            Undo.RecordObject(component, label);
            component.BakedBinding = binding;
            if (avatarRoot != null)
            {
                // The Prefab asset cannot store scene object references outside its hierarchy.
                component.SourceMeshPath = AvatarRelativeReference.GetPath(avatarRoot, component.SourceMesh) ??
                    component.SourceMeshPath;
                component.SampleTargetPath = AvatarRelativeReference.GetPath(avatarRoot, component.SampleTarget) ??
                    component.SampleTargetPath;
            }
            EditorUtility.SetDirty(component);
            PrefabUtility.RecordPrefabInstancePropertyModifications(component);
            ChangeNotifier.NotifyObjectUpdate(component);
        }
    }
}
#endif
