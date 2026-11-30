using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace UnityAnimationGraph.Editor {
    /// <summary>
    /// Schema の Target と Blackboard を一覧表示する Inspector
    /// </summary>
    [CustomEditor(typeof(AnimationGraphTargetSchema)), CanEditMultipleObjects]
    internal sealed class AnimationGraphTargetSchemaEditor : UnityEditor.Editor {
        /// <inheritdoc/>
        public override void OnInspectorGUI() {
            EditorGUILayout.LabelField("編集: AnimationGraph の Schema パネル", EditorStyles.miniLabel);
            foreach (var selected in targets) {
                var schema = (AnimationGraphTargetSchema)selected;
                if (targets.Length > 1) {
                    EditorGUILayout.LabelField(schema.name, EditorStyles.boldLabel);
                }

                EditorGUILayout.Space(4.0f);
                EditorGUILayout.LabelField($"Target ({schema.Definitions.Count})", EditorStyles.boldLabel);
                DrawRow("Key", "Component", "要素数", -1, true);
                for (var i = 0; i < schema.Definitions.Count; i++) {
                    var definition = schema.Definitions[i];
                    DrawRow(definition.Key, AnimationGraphTargetScriptUtility.GetComponentDisplayName(definition.MonoScriptGuid),
                        definition.Multiplicity == TargetMultiplicity.Collection ? "複数" : "単一", i, true);
                }

                if (schema.Definitions.Count == 0) {
                    EditorGUILayout.LabelField("定義なし", EditorStyles.miniLabel);
                }

                EditorGUILayout.Space(6.0f);
                EditorGUILayout.LabelField($"Blackboard ({schema.BlackboardDefinitions.Count})", EditorStyles.boldLabel);
                DrawRow("Key", "型", "初期値", -1, false);
                for (var i = 0; i < schema.BlackboardDefinitions.Count; i++) {
                    var definition = schema.BlackboardDefinitions[i];
                    DrawRow(definition.Key, definition.ValueType.ToString(), FormatDefaultValue(definition), i, false);
                }

                if (schema.BlackboardDefinitions.Count == 0) {
                    EditorGUILayout.LabelField("定義なし", EditorStyles.miniLabel);
                }
            }
        }

        private void DrawRow(string key, string type, string value, int index, bool isTarget) {
            var rect = EditorGUILayout.GetControlRect(false, EditorGUIUtility.singleLineHeight + 2.0f);
            if (index < 0 || index % 2 == 0) {
                EditorGUI.DrawRect(rect, new Color(0.5f, 0.5f, 0.5f, index < 0 ? 0.18f : 0.07f));
            }

            rect.xMin += 4.0f;
            rect.xMax -= 4.0f;
            var keyWidth = rect.width * 0.38f;
            var typeWidth = isTarget ? Mathf.Max(0.0f, rect.width - keyWidth - 38.0f) : rect.width * 0.22f;
            var keyRect = new Rect(rect.x, rect.y, keyWidth - 4.0f, rect.height);
            var typeRect = new Rect(rect.x + keyWidth, rect.y, typeWidth - 4.0f, rect.height);
            var valueRect = new Rect(typeRect.x + typeWidth, rect.y, rect.width - keyWidth - typeWidth, rect.height);
            var style = index < 0 ? EditorStyles.miniBoldLabel : EditorStyles.label;
            GUI.Label(keyRect, new GUIContent(string.IsNullOrEmpty(key) ? "(未設定)" : key, key), style);
            GUI.Label(typeRect, new GUIContent(type, type), style);
            // Keep every entry on one line; the tooltip contains the full value.
            GUI.Label(valueRect, new GUIContent(value.Replace("\r", "\\r").Replace("\n", "\\n"), value), style);
        }

        private string FormatDefaultValue(BlackboardDefinition definition) {
            return definition.ValueType switch {
                BlackboardValueType.Bool => definition.DefaultBoolValue ? "true" : "false",
                BlackboardValueType.Int => definition.DefaultIntValue.ToString(CultureInfo.InvariantCulture),
                BlackboardValueType.Float => definition.DefaultFloatValue.ToString("G5", CultureInfo.InvariantCulture),
                BlackboardValueType.String => "\"" + definition.DefaultStringValue + "\"",
                BlackboardValueType.Vector2 => definition.DefaultVector2Value.ToString("G5"),
                BlackboardValueType.Vector3 => definition.DefaultVector3Value.ToString("G5"),
                BlackboardValueType.Vector4 => definition.DefaultVector4Value.ToString("G5"),
                BlackboardValueType.Color => definition.DefaultColorValue.ToString("G5"),
                _ => "不明",
            };
        }
    }
}
