using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FlexLab.Live.Hot
{
    /// Inspector in Play: fields added without recompiling show up in a separate "New in Play" block above the components.
    /// You can tweak them by hand like normal ones; after Play Unity compiles the code and they become normal fields.
    [InitializeOnLoad]
    static class HotInspector
    {
        static HotInspector()
        {
            Editor.finishedDefaultHeaderGUI += Draw;
            EditorApplication.update += () =>
            {
                // Values change in the game — keep repainting the Inspector while new fields are on screen.
                if (shown && EditorApplication.isPlaying && EditorApplication.timeSinceStartup - last > 0.2)
                { last = EditorApplication.timeSinceStartup; shown = false; foreach (var w in Resources.FindObjectsOfTypeAll(inspector ??= typeof(Editor).Assembly.GetType("UnityEditor.InspectorWindow"))) ((EditorWindow)w).Repaint(); }
            };
        }
        static bool shown; static double last; static Type inspector;

        static void Draw(Editor editor)
        {
            if (!HotReload.Active || !(editor.target is GameObject go) || editor.targets.Length != 1) return;
            foreach (var c in go.GetComponents<Component>())
            {
                if (!c) continue;
                var fields = HotFields.Of(c).ToList();
                if (fields.Count == 0) continue;
                shown = true;
                EditorGUILayout.Space(2);
                using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                {
                    GUILayout.Label($"New in Play · {c.GetType().Name}", EditorStyles.boldLabel);
                    foreach (var (name, type, value, set) in fields)
                    {
                        EditorGUI.BeginChangeCheck();
                        var v = Field(ObjectNames.NicifyVariableName(name), type, value);
                        if (EditorGUI.EndChangeCheck()) { set(v); HotKeep.FieldEdited(c, name); }
                    }
                }
            }
        }

        static object Field(string label, Type t, object v)
        {
            if (t == typeof(float)) return EditorGUILayout.FloatField(label, (float)v);
            if (t == typeof(int)) return EditorGUILayout.IntField(label, (int)v);
            if (t == typeof(bool)) return EditorGUILayout.Toggle(label, (bool)v);
            if (t == typeof(string)) return EditorGUILayout.TextField(label, (string)v ?? "");
            if (t == typeof(double)) return EditorGUILayout.DoubleField(label, (double)v);
            if (t == typeof(Vector2)) return EditorGUILayout.Vector2Field(label, (Vector2)v);
            if (t == typeof(Vector3)) return EditorGUILayout.Vector3Field(label, (Vector3)v);
            if (t == typeof(Color)) return EditorGUILayout.ColorField(label, (Color)v);
            if (t.IsEnum) return EditorGUILayout.EnumPopup(label, (Enum)(v ?? Activator.CreateInstance(t)));
            if (typeof(Object).IsAssignableFrom(t)) return EditorGUILayout.ObjectField(label, (Object)v, t, true);
            EditorGUILayout.LabelField(label, v == null ? "null" : v.ToString());
            return v;
        }
    }
}
