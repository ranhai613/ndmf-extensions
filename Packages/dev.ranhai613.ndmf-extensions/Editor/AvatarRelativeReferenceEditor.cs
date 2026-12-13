#if UNITY_EDITOR
using nadena.dev.ndmf.preview;
using nadena.dev.ndmf.runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace ranhai613.NDMFExtensions
{
    [InitializeOnLoad]
    internal static class AvatarRelativeReferenceEditor
    {
        private static GUIStyle _missingPathStyle;

        static AvatarRelativeReferenceEditor()
        {
            RNEBlendshapeAnimationSync.PreviewStateChanged += ChangeNotifier.NotifyObjectUpdate;
            RNESkinnedMeshConstraint.PreviewStateChanged += ChangeNotifier.NotifyObjectUpdate;
            EditorApplication.delayCall += UpdatePaths;
            EditorApplication.hierarchyChanged += UpdatePaths;
        }

        internal static T Draw<T>(Rect rect, SerializedProperty reference, SerializedProperty path, GUIContent label)
            where T : Component
        {
            var owner = (Component)reference.serializedObject.targetObject;
            var avatarRoot = RuntimeUtil.FindAvatarInParents(owner.transform);
            var value = AvatarRelativeReference.Resolve(avatarRoot, reference.objectReferenceValue as T, path.stringValue);
            var mixed = reference.hasMultipleDifferentValues || path.hasMultipleDifferentValues;
            var unresolved = !mixed && value == null && !string.IsNullOrEmpty(path.stringValue);
            var overrideProperty = path.prefabOverride && !reference.prefabOverride ? path : reference;
            using (var property = new EditorGUI.PropertyScope(rect, label, overrideProperty))
            {
                if (unresolved)
                {
                    if (DrawStoredPath(rect, property.content, path.stringValue, avatarRoot != null))
                    {
                        reference.objectReferenceValue = null;
                        path.stringValue = "";
                    }
                    return null;
                }

                var previousMixedValue = EditorGUI.showMixedValue;
                EditorGUI.showMixedValue = mixed;
                EditorGUI.BeginChangeCheck();
                var selected = (T)EditorGUI.ObjectField(rect, property.content, value, typeof(T),
                    !EditorUtility.IsPersistent(owner));
                var changed = EditorGUI.EndChangeCheck();
                EditorGUI.showMixedValue = previousMixedValue;
                if (!changed) return value;

                var selectedPath = AvatarRelativeReference.GetPath(avatarRoot, selected);
                if (selected != null)
                {
                    if (avatarRoot != null && selectedPath == null) return value;
                    foreach (Component target in reference.serializedObject.targetObjects)
                    {
                        if (target.gameObject.scene != selected.gameObject.scene ||
                            RuntimeUtil.FindAvatarInParents(target.transform) != avatarRoot)
                            return value;
                    }
                }

                reference.objectReferenceValue = selected;
                path.stringValue = selectedPath ?? "";
                return selected;
            }
        }

        private static bool DrawStoredPath(Rect rect, GUIContent label, string path, bool withinAvatar)
        {
            var content = new GUIContent(path, path);
            if (!withinAvatar)
            {
                EditorGUI.LabelField(rect, label, content);
                return false;
            }

            if (_missingPathStyle == null)
            {
                _missingPathStyle = new GUIStyle(EditorStyles.label);
                _missingPathStyle.normal.textColor = Color.red;
            }

            var clearButton = RneEditorLanguage.Label("×", "×", "Clear the stored avatar path",
                "保存したアバター相対パスを消去します。");
            var clearRect = rect;
            clearRect.xMin = rect.xMax - EditorStyles.miniButton.CalcSize(clearButton).x;
            rect.xMax = clearRect.xMin;
            EditorGUI.LabelField(rect, label, content, _missingPathStyle);
            return GUI.Button(clearRect, clearButton, EditorStyles.miniButton);
        }

        private static void UpdatePaths()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;

            foreach (var component in Resources.FindObjectsOfTypeAll<RNEBlendshapeAnimationSync>())
            {
                var avatarRoot = FindEditableAvatarRoot(component);
                if (avatarRoot == null) continue;

                using var serialized = new SerializedObject(component);
                var bindings = serialized.FindProperty(nameof(RNEBlendshapeAnimationSync.Bindings));
                for (var i = 0; i < bindings.arraySize; i++)
                {
                    var binding = bindings.GetArrayElementAtIndex(i);
                    UpdatePath<SkinnedMeshRenderer>(avatarRoot,
                        binding.FindPropertyRelative(nameof(BlendShapeAnimationBinding.ReferenceMesh)),
                        binding.FindPropertyRelative(nameof(BlendShapeAnimationBinding.ReferenceMeshPath)));
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }

            foreach (var component in Resources.FindObjectsOfTypeAll<RNESkinnedMeshConstraint>())
            {
                var avatarRoot = FindEditableAvatarRoot(component);
                if (avatarRoot == null) continue;

                using var serialized = new SerializedObject(component);
                UpdatePath<SkinnedMeshRenderer>(avatarRoot,
                    serialized.FindProperty(nameof(RNESkinnedMeshConstraint.SourceMesh)),
                    serialized.FindProperty(nameof(RNESkinnedMeshConstraint.SourceMeshPath)));
                UpdatePath<Transform>(avatarRoot,
                    serialized.FindProperty(nameof(RNESkinnedMeshConstraint.SampleTarget)),
                    serialized.FindProperty(nameof(RNESkinnedMeshConstraint.SampleTargetPath)));
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        private static Transform FindEditableAvatarRoot(Component component)
        {
            if (EditorUtility.IsPersistent(component)) return null;
            if (EditorSceneManager.IsPreviewScene(component.gameObject.scene) &&
                PrefabStageUtility.GetPrefabStage(component.gameObject) == null) return null;
            return RuntimeUtil.FindAvatarInParents(component.transform);
        }

        private static void UpdatePath<T>(Transform avatarRoot, SerializedProperty reference, SerializedProperty path)
            where T : Component
        {
            var directReference = reference.objectReferenceValue as T;
            if (directReference == null)
            {
                // Keep the resolved object so subsequent renames or moves can refresh its path.
                var resolved = AvatarRelativeReference.Resolve<T>(avatarRoot, null, path.stringValue);
                if (resolved != null) reference.objectReferenceValue = resolved;
                return;
            }

            var currentPath = AvatarRelativeReference.GetPath(avatarRoot, directReference);
            if (currentPath != null && currentPath != path.stringValue)
                path.stringValue = currentPath;
        }
    }
}
#endif
