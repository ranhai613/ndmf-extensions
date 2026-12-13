#if UNITY_EDITOR
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using static ranhai613.NDMFExtensions.RneEditorLanguage;

namespace ranhai613.NDMFExtensions
{
    [CustomEditor(typeof(RNEBlendshapeAnimationSync))]
    internal class RNEBlendshapeAnimationSyncEditor : Editor
    {
        private ReorderableList _bindingsList;
        private SerializedProperty _bindings;

        private void OnEnable()
        {
            _bindings = serializedObject.FindProperty(nameof(RNEBlendshapeAnimationSync.Bindings));

            _bindingsList = new ReorderableList(serializedObject, _bindings, true, true, true, true);
            _bindingsList.drawHeaderCallback = rect =>
            {
                EditorGUI.LabelField(rect, Text("Bindings", "バインド設定"));
            };
            _bindingsList.elementHeightCallback = _ => EditorGUIUtility.singleLineHeight * 3 + 10;
            _bindingsList.drawElementCallback = DrawBindingElement;
        }

        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            _bindingsList.DoLayoutList();
            serializedObject.ApplyModifiedProperties();
            DrawSelector();
        }

        private void DrawBindingElement(Rect rect, int index, bool isActive, bool isFocused)
        {
            var element = _bindings.GetArrayElementAtIndex(index);
            var referenceMesh = element.FindPropertyRelative(nameof(BlendShapeAnimationBinding.ReferenceMesh));
            var referenceMeshPath = element.FindPropertyRelative(nameof(BlendShapeAnimationBinding.ReferenceMeshPath));
            var blendshape = element.FindPropertyRelative(nameof(BlendShapeAnimationBinding.Blendshape));
            var syncClip = element.FindPropertyRelative(nameof(BlendShapeAnimationBinding.SyncClip));

            var lineHeight = EditorGUIUtility.singleLineHeight;
            var row1 = new Rect(rect.x, rect.y + 2, rect.width, lineHeight);
            var row2 = new Rect(rect.x, row1.yMax + 2, rect.width, lineHeight);
            var row3 = new Rect(rect.x, row2.yMax + 2, rect.width, lineHeight);

            var renderer = AvatarRelativeReferenceEditor.Draw<SkinnedMeshRenderer>(row1, referenceMesh, referenceMeshPath,
                Label("Reference Mesh", "参照メッシュ"));
            DrawBlendshapePopup(row2, renderer, blendshape);
            EditorGUI.PropertyField(row3, syncClip, Label("Sync Clip", "同期クリップ",
                "The clip start corresponds to 0% BlendShape weight, and the end to 100%.",
                "クリップの先頭がブレンドシェイプのウェイト 0%、末尾が 100% に対応します。"));
        }

        private static void DrawBlendshapePopup(Rect rect, SkinnedMeshRenderer renderer, SerializedProperty blendshape)
        {
            var mesh = renderer != null ? renderer.sharedMesh : null;
            var label = Label("Blendshape", "ブレンドシェイプ");

            if (mesh == null || mesh.blendShapeCount == 0)
            {
                EditorGUI.PropertyField(rect, blendshape, label);
                return;
            }

            var options = new GUIContent[mesh.blendShapeCount];
            var currentIndex = 0;
            for (var i = 0; i < mesh.blendShapeCount; i++)
            {
                var name = mesh.GetBlendShapeName(i);
                options[i] = new GUIContent(name);
                if (name == blendshape.stringValue) currentIndex = i;
            }

            var selectedIndex = EditorGUI.Popup(rect, label, currentIndex, options);
            if (selectedIndex >= 0 && selectedIndex < options.Length)
            {
                blendshape.stringValue = options[selectedIndex].text;
            }
        }
    }
}
#endif
