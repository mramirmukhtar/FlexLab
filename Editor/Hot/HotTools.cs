using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

/// Helper for agent checks (Library/FlexLabLive/run.cs): find objects, take a screenshot. Editor only.
public static class Hot
{
    /// First object of the type in the scene (inactive ones too).
    public static T Find<T>() where T : Object => Object.FindObjectsByType<T>(FindObjectsInactive.Include, FindObjectsSortMode.None).FirstOrDefault();
    /// Object by name or by its path in Hierarchy ("Level/Targets/Barrel"), inactive ones too. In Play it finds the live copy.
    public static GameObject Find(string name)
    {
        var all = Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None).Select(t => t.gameObject);
        if (!name.Contains('/')) return all.FirstOrDefault(g => g.name == name);
        var path = name.Trim('/');
        return all.FirstOrDefault(g => PathOf(g) == path);
    }
    /// Exact object by its id (the id of a selected/attached object, Edit mode).
    public static GameObject Obj(int id) => UnityEditor.EditorUtility.InstanceIDToObject(id) as GameObject;
    /// "Level/Targets/Barrel" — the object's path in Hierarchy; same-named neighbours get a number: "Barrel[2]" (the third Barrel there).
    public static string PathOf(GameObject g) { var p = Step(g.transform); for (var t = g.transform.parent; t != null; t = t.parent) p = Step(t) + "/" + p; return p; }
    static string Step(Transform t)
    {
        var sibs = t.parent != null ? Enumerable.Range(0, t.parent.childCount).Select(t.parent.GetChild)
                                    : t.gameObject.scene.IsValid() ? t.gameObject.scene.GetRootGameObjects().Select(r => r.transform) : Enumerable.Repeat(t, 1);
        var same = sibs.Where(s => s.name == t.name).ToList();
        return same.Count > 1 ? $"{t.name}[{same.IndexOf(t)}]" : t.name;
    }
    public static T[] All<T>() where T : Object => Object.FindObjectsByType<T>(FindObjectsInactive.Include, FindObjectsSortMode.None);

    /// Screenshot to Library/FlexLabLive/shots/name.png; returns the path. By default it is the whole Game view with UI (HUD, menus),
    /// as the player sees it; ui:false (or no editor window) — camera only, without Screen Space Overlay UI.
    public static string Shot(string name = "shot", bool ui = true, Camera cam = null, int width = 960, int height = 540)
    {
        var dir = Path.Combine("Library", "FlexLabLive", "shots");
        Directory.CreateDirectory(dir);
        var path = Path.GetFullPath(Path.Combine(dir, name + ".png"));
        // Unity without graphics (-nographics): rendering a camera crashes the editor — don't capture.
        if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            return "screenshot unavailable: Unity is running without graphics (-nographics) — check with numbers instead (positions, values)";
        if (ui && !Application.isBatchMode)
        {
            if (File.Exists(path)) File.Delete(path);
            ScreenCapture.CaptureScreenshot(path);   // written at the end of the frame — the check waits for the file
            PendingShots.Add(path);
            return path;
        }
        cam = cam ? cam : Camera.main ? Camera.main : Object.FindFirstObjectByType<Camera>();
        if (!cam) return "no camera";
        var rt = new RenderTexture(width, height, 24);
        var prev = cam.targetTexture; var prevActive = RenderTexture.active;
        cam.targetTexture = rt; cam.Render();
        RenderTexture.active = rt;
        var tex = new Texture2D(width, height, TextureFormat.RGB24, false);
        tex.ReadPixels(new Rect(0, 0, width, height), 0, 0); tex.Apply();
        cam.targetTexture = prev; RenderTexture.active = prevActive;
        File.WriteAllBytes(path, tex.EncodeToPNG());
        Object.DestroyImmediate(tex); rt.Release(); Object.DestroyImmediate(rt);
        return path;
    }

    /// Keep what was made in the game after Play: an object (whole, with children and values) or an added component
    /// shows up in the scene after leaving Play. prefab: "Assets/…prefab" — add the components to this prefab instead
    /// (for spawned objects, e.g. the player). Changes made by hand in Play (Hierarchy/Inspector) stay anyway.
    /// An object that was already in the scene: its current values (position, material, component fields…) are put back after Play.
    /// In a FlexLab room: the teammate who holds this object right now (their edits only), or null — then it's free to change.
    public static string HeldBy(GameObject go) => FlexLab.Live.LiveSession.HeldByOther(go);

    public static void Keep(Object obj, string prefab = null)
    {
        FlexLab.Live.Hot.HotKeep.Keep(obj, prefab);
        if (prefab == null) FlexLab.Live.Hot.HotTweaks.KeepValues(obj);
    }

    // ── game input (Input System): press a key, move the mouse — to test a mechanic like a player ──
    static System.Type input;
    static void In(string method, params object[] args)
    {
        input ??= System.AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("FlexLab.Live.HotInput", false)).FirstOrDefault(t => t != null);
        if (input == null) throw new System.InvalidOperationException("the project has no Input System (com.unity.inputsystem) — can't fake key presses; call the mechanic's method directly");
        try { input.GetMethod(method).Invoke(null, args); }
        catch (System.Reflection.TargetInvocationException e) { throw e.InnerException ?? e; }
    }
    static void After(float seconds, System.Action a)
    {
        var at = UnityEditor.EditorApplication.timeSinceStartup + seconds;
        UnityEditor.EditorApplication.CallbackFunction f = null;
        f = () => { if (UnityEditor.EditorApplication.timeSinceStartup < at && UnityEditor.EditorApplication.isPlaying) return; UnityEditor.EditorApplication.update -= f; if (UnityEditor.EditorApplication.isPlaying) a(); };
        UnityEditor.EditorApplication.update += f;
    }
    /// Press and release a key (hold for seconds): yield return Hot.Press("LeftShift"); — waits until it is released.
    /// Names as in the Input System: W, A, Space, LeftShift, E, G, Digit1, Escape, Tab…
    public static float Press(string key, float seconds = 0.1f) { In("Down", key); After(seconds, () => In("Up", key)); return seconds + 0.05f; }
    /// Hold a key down (until Hot.Release(key) or leaving Play): Hot.Hold("W"); yield return 1f; Hot.Release("W");
    public static void Hold(string key) => In("Down", key);
    public static void Release(string key) => In("Up", key);
    /// Move the mouse (turn the camera): Hot.Mouse(200, 0) — to the right.
    public static void Mouse(float dx, float dy) => In("Move", new Vector2(dx, dy));
    /// Cursor is "locked" as far as game code can tell (real locking doesn't work in batchmode or without focus): Hot.LockCursor(); …
    /// Hot.LockCursor(false) — undo it (also happens at the end of Play). The game can "release" it itself (Esc) — just like for a player.
    public static void LockCursor(bool locked = true) => FlexLab.Live.Hot.HotCursor.Lock(locked);
    /// Click (0 — left, 1 — right): yield return Hot.Click();
    public static float Click(int button = 0, float seconds = 0.1f) { In("Button", button, true); After(seconds, () => In("Button", button, false)); return seconds + 0.05f; }

    // ── new network objects in Play (FishNet) ──
    /// Turn an object into a network "prefab" for everyone in the room (the object becomes a template and leaves the scene):
    /// var door = new GameObject("NetDoor"); door.AddComponent<FishNet.Object.NetworkObject>(); door.AddComponent<NetDoor>(); Hot.NetPrefab(door);
    public static void NetPrefab(GameObject template, string name = null) => FlexLab.Live.NetPrefabs.Make(template, name);
    /// Host: spawn an instance of a network prefab — everyone sees it: var d = Hot.NetSpawn("NetDoor", new Vector3(0, 0, 5));
    public static GameObject NetSpawn(string name, Vector3 position, Quaternion? rotation = null) => FlexLab.Live.NetPrefabs.Spawn(name, position, rotation ?? Quaternion.identity);
    /// Wait until everyone in the room has registered the template (the class code must reach them too): yield return Hot.NetReady("NetDoor");
    public static object NetReady(string name, float timeout = 20) => Until(() => FlexLab.Live.NetPrefabs.Ready(name), timeout, "network template '" + name + "' on everyone");

    internal static readonly List<string> PendingShots = new();

    /// Wait inside a check: yield return Hot.Seconds(2) (or just yield return 2f).
    public static float Seconds(float s) => s;

    /// Wait until the condition is true (no longer than timeout seconds): yield return Hot.Until(() => gun.Ammo < 30, 3);
    /// Afterwards Hot.Ok tells whether it came true. The result gets an "until: …" line.
    public static object Until(System.Func<bool> condition, float timeout = 5, string what = null) => new UntilWait { Cond = condition, Timeout = timeout, What = what };
    public static bool Ok { get; internal set; }

    /// Pause the game and advance exactly n frames: yield return Hot.Step(5); stays paused (Hot.Resume() to continue).
    public static object Step(int frames = 1) => new StepWait { Frames = System.Math.Max(1, frames) };
    public static void Pause() => UnityEditor.EditorApplication.isPaused = true;
    public static void Resume() => UnityEditor.EditorApplication.isPaused = false;
    /// Game frame number (Time.frameCount).
    public static int Frame => Time.frameCount;

    internal sealed class UntilWait { public System.Func<bool> Cond; public float Timeout; public string What; }
    internal sealed class StepWait { public int Frames; }

    internal static readonly List<string> Out = new();
    /// Add a line to the check result (like Debug.Log, but not in the Unity log).
    public static void Say(object o) => Out.Add(o?.ToString() ?? "null");
}
