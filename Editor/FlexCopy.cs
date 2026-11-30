using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace FlexLab.Live
{
    /// Cmd/Ctrl+C on anything in Unity (objects in Hierarchy or Scene, assets in Project, the object shown in Inspector),
    /// then Cmd/Ctrl+V in FlexLab AI — and those things are in the message (as chips above the text, the agent gets
    /// what they are). Works while nothing else was copied in between; text copied later pastes as text.
    [InitializeOnLoad]
    public static class FlexCopy
    {
        static List<string> items = new();
        static string bufferAfter; static double at;

        static FlexCopy()
        {
            // Every key press in every Unity window passes through this (the shortcut system listens to it the same way).
            var f = typeof(EditorApplication).GetField("globalEventHandler", BindingFlags.Static | BindingFlags.NonPublic);
            if (f == null) return;
            var d = (EditorApplication.CallbackFunction)f.GetValue(null);
            d -= OnEvent; d += OnEvent;
            f.SetValue(null, d);
        }

        public static bool Hooked => typeof(EditorApplication).GetField("globalEventHandler", BindingFlags.Static | BindingFlags.NonPublic) is FieldInfo f
            && f.GetValue(null) is System.Delegate d && d.GetInvocationList().Any(x => x.Method.Name == nameof(OnEvent));

        static void OnEvent()
        {
            var e = Event.current; if (e == null) return;
            bool copy = (e.rawType == EventType.KeyDown && e.keyCode == KeyCode.C && (e.command || e.control) && !e.shift && !e.alt)
                     || (e.rawType == EventType.ExecuteCommand && e.commandName == "Copy");
            if (!copy || EditorGUIUtility.editingTextField) return;   // text in a field — that's just text
            // only where things are selected (copying in the Console etc. is just text)
            var w = EditorWindow.focusedWindow ? EditorWindow.focusedWindow.GetType().Name : "";
            if (w != "SceneHierarchyWindow" && w != "SceneView" && w != "ProjectBrowser" && w != "InspectorWindow") return;
            Remember();
        }

        /// Remember what is selected now as "copied for FlexLab AI".
        public static void Remember()
        {
            items = Selection.gameObjects.Where(g => g != null && g.scene.IsValid()).Select(g => LiveAgent.ObjectRef(g))
                .Concat(Selection.assetGUIDs.Select(AssetDatabase.GUIDToAssetPath).Where(p => p.Length > 0)).Distinct().ToList();
            at = EditorApplication.timeSinceStartup;
            bufferAfter = null;
            // Unity's own copy may change the system clipboard right after this — note it once that is done
            EditorApplication.delayCall += () => bufferAfter = EditorGUIUtility.systemCopyBuffer ?? "";
        }

        /// What Cmd+V in the chat should add: the things copied in Unity, if nothing else was copied since (and not too long ago).
        public static List<string> Pasted()
        {
            if (items.Count == 0 || EditorApplication.timeSinceStartup - at > 1800) return new List<string>();
            if (bufferAfter != null && (EditorGUIUtility.systemCopyBuffer ?? "") != bufferAfter) { items.Clear(); return new List<string>(); }
            return items.ToList();
        }
    }
}
