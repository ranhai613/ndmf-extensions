using System;
using System.Reflection;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace ranhai613.NDMFExtensions
{
    internal static class RneEditorLanguage
    {
        private const string PreferenceKey = "dev.ranhai613.ndmf-extensions.editorLanguage";
        private static readonly string[] Choices = { "English", "日本語" };
        private static SystemLanguage _language = LoadLanguage();

        internal static string Text(string english, string japanese) =>
            _language == SystemLanguage.Japanese ? japanese : english;

        internal static GUIContent Label(string english, string japanese, string englishTooltip = "",
            string japaneseTooltip = "") =>
            new GUIContent(Text(english, japanese), Text(englishTooltip, japaneseTooltip));

        internal static void DrawSelector()
        {
            EditorGUILayout.Space();
            var current = _language == SystemLanguage.Japanese ? 1 : 0;
            var selected = EditorGUILayout.Popup("Editor Language", current, Choices);
            if (selected != current)
                SetLanguage(selected == 1 ? SystemLanguage.Japanese : SystemLanguage.English);
        }

        private static void SetLanguage(SystemLanguage language)
        {
            _language = language;
            EditorPrefs.SetString(PreferenceKey, language == SystemLanguage.Japanese ? "ja" : "en");
            InternalEditorUtility.RepaintAllViews();
        }

        private static SystemLanguage LoadLanguage()
        {
            var saved = EditorPrefs.GetString(PreferenceKey, "");
            if (saved == "ja") return SystemLanguage.Japanese;
            if (saved == "en") return SystemLanguage.English;
            return DefaultLanguage(ReadUnityLanguage());
        }

        private static SystemLanguage DefaultLanguage(SystemLanguage unityLanguage) =>
            unityLanguage == SystemLanguage.Japanese ? SystemLanguage.Japanese : SystemLanguage.English;

        private static SystemLanguage ReadUnityLanguage()
        {
            // Unity 2022.3 does not expose the Editor UI language through a public API.
            const string typeName = "UnityEditor.LocalizationDatabase";
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var property = assembly.GetType(typeName)?.GetProperty("currentEditorLanguage", flags);
                if (property == null) continue;
                try
                {
                    if (property.GetValue(null) is SystemLanguage language) return language;
                }
                catch (TargetInvocationException)
                {
                    return SystemLanguage.Unknown;
                }
            }
            return SystemLanguage.Unknown;
        }
    }
}
