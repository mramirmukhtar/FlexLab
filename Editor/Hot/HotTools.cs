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
        // the exact path ("Targets/Dummy[2]"); without numbers ("Targets/Dummy") — the first one there, like GameObject.Find
        return all.FirstOrDefault(g => PathOf(g) == path)
            ?? all.Where(g => System.Text.RegularExpressions.Regex.Replace(PathOf(g), @"\[\d+\]", "") == path).OrderBy(PathOf).FirstOrDefault();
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
            PendingShots.Add(path); Shots.Add(path);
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
        Shots.Add(path);
        return path;
    }

    /// A short "film" of the game as ONE image: `frames` camera shots over `seconds`, in a grid (left→right, top→bottom) — to see
    /// movement, a jump, an animation at a glance instead of many screenshots: yield return Hot.Film("jump", 2);
    /// The result gets a line "film jump: … → <path>" (open the .png). Camera only, no UI. In Play.
    /// A target seen from around it without moving the player: an object (its renderers and colliders), a point or bounds is framed
    /// from the front, the side and above, next to the game camera's view — one image (2×2) of this very moment; its path comes
    /// in the result as `shot:`. Hot.ShotOf(portal, "portal"); Hot.ShotOf(new Vector3(0, 1, 30), "spot", size: 6);
    public static string ShotOf(object target, string name = "view", float size = 0)
    {
        if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            return "screenshot unavailable: Unity is running without graphics (-nographics) — check with numbers instead (positions, values)";
        Bounds b;
        if (target is Bounds tb) b = tb;
        else if (target is Vector3 v) b = new Bounds(v, Vector3.one * (size > 0 ? size : 4));
        else
        {
            var go = target is Component c ? c.gameObject : target as GameObject;
            if (!go) return "ShotOf: no such object";
            var parts = go.GetComponentsInChildren<Renderer>().Where(r => r.enabled).Select(r => r.bounds)
                .Concat(go.GetComponentsInChildren<Collider>().Where(x => x.enabled).Select(x => x.bounds)).ToList();
            b = parts.Count > 0 ? parts[0] : new Bounds(go.transform.position, Vector3.one);
            foreach (var x in parts) b.Encapsulate(x);
            if (size > 0) b.size = Vector3.one * size;
        }
        var main = Camera.main ? Camera.main : Object.FindFirstObjectByType<Camera>();
        const int W = 640, Hh = 360;
        var sheet = new Texture2D(W * 2, Hh * 2, TextureFormat.RGB24, false);
        var rt = new RenderTexture(W, Hh, 24);
        var tmp = new GameObject("FlexLab ShotOf") { hideFlags = HideFlags.HideAndDontSave };
        var cam = tmp.AddComponent<Camera>();
        try
        {
            float radius = Mathf.Max(b.extents.magnitude, 0.5f);
            var fwd = main ? Vector3.ProjectOnPlane(main.transform.forward, Vector3.up).normalized : Vector3.forward;
            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
            // views: the game camera, then the target from the player's side, from its right, from above
            var views = new (Vector3 dir, Camera from)[] { (default, main), (-fwd + Vector3.up * 0.35f, null), (Vector3.Cross(Vector3.up, fwd) + Vector3.up * 0.35f, null), (Vector3.up + fwd * 0.05f, null) };
            for (int i = 0; i < 4; i++)
            {
                var c = views[i].from;
                if (c == null)
                {
                    if (main) cam.CopyFrom(main);
                    cam.fieldOfView = 50; cam.nearClipPlane = 0.05f; cam.farClipPlane = Mathf.Max(radius * 20, 200);
                    var dist = radius / Mathf.Sin(cam.fieldOfView * 0.5f * Mathf.Deg2Rad) * 1.15f;
                    cam.transform.position = b.center + views[i].dir.normalized * dist;
                    cam.transform.LookAt(b.center, i == 3 ? fwd : Vector3.up);
                    c = cam;
                }
                var prev = c.targetTexture; var prevAspect = c.aspect;
                c.targetTexture = rt; c.aspect = (float)W / Hh; c.Render(); c.targetTexture = prev; c.aspect = prevAspect; c.ResetAspect();
                var was = RenderTexture.active; RenderTexture.active = rt;
                sheet.ReadPixels(new Rect(0, 0, W, Hh), (i % 2) * W, (1 - i / 2) * Hh);
                RenderTexture.active = was;
            }
            sheet.Apply();
            var dir = Path.Combine("Library", "FlexLabLive", "shots"); Directory.CreateDirectory(dir);
            var path = Path.GetFullPath(Path.Combine(dir, name + ".png"));
            File.WriteAllBytes(path, sheet.EncodeToPNG());
            Shots.Add(path);
            return path;
        }
        finally { Object.DestroyImmediate(tmp); Object.DestroyImmediate(sheet); rt.Release(); Object.DestroyImmediate(rt); }
    }

    /// The game view framed on a target, without moving the player: Hot.Shot("door", door) = Hot.ShotOf(door, "door").
    public static string Shot(string name, GameObject target) => ShotOf(target, name);
    public static string Shot(string name, Component target) => ShotOf(target, name);
    public static string Shot(string name, Vector3 point, float size = 4) => ShotOf(point, name, size);

    // ── the game's UI (uGUI): what can be clicked and clicking it, without hunting for objects and screen points ──
    static System.Type UiType(string name) => System.AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("UnityEngine.UI." + name, false)).FirstOrDefault(t => t != null);
    static string UiLabel(Component c)
    {
        foreach (var t in c.GetComponentsInChildren<Component>(true))
            if (t && t.GetType().Name.Contains("Text") && t.GetType().GetProperty("text")?.GetValue(t) is string s && s.Trim().Length > 0) return s.Trim();
        return c.gameObject.name;
    }
    static List<Component> Clickable()
    {
        var sel = UiType("Selectable");
        if (sel == null) return new List<Component>();
        return Object.FindObjectsByType(sel, FindObjectsSortMode.None).Cast<Component>()
            .Where(c => c && c.gameObject.activeInHierarchy && (bool)(sel.GetProperty("interactable")?.GetValue(c) ?? true)).ToList();
    }

    /// The UI a player can click now: "Menu/Play — “Play” (Button) at (812, 430)" per line (screen pixels, from the bottom-left).
    public static string UI()
    {
        var lines = Clickable().Select(c =>
        {
            var rt = c.transform as RectTransform; var corners = new Vector3[4]; rt?.GetWorldCorners(corners);
            var canvas = c.GetComponentInParent<Canvas>(); var cam = canvas && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
            var centre = rt ? RectTransformUtility.WorldToScreenPoint(cam, (corners[0] + corners[2]) / 2) : Vector2.zero;
            return $"{PathOf(c.gameObject)} — “{UiLabel(c)}” ({c.GetType().Name}) at ({centre.x:0}, {centre.y:0})";
        }).ToList();
        return lines.Count == 0 ? "no clickable uGUI elements are shown now" : string.Join("\n", lines);
    }

    /// Click a button/toggle of the game's UI by its text or object name (the first that contains it): Hot.ClickUI("Play").
    /// Runs what a click does (Button.onClick, Toggle.isOn); returns what was clicked.
    public static string ClickUI(string labelOrName)
    {
        var c = Clickable().FirstOrDefault(x => UiLabel(x).IndexOf(labelOrName, System.StringComparison.OrdinalIgnoreCase) >= 0
                                             || x.gameObject.name.IndexOf(labelOrName, System.StringComparison.OrdinalIgnoreCase) >= 0);
        if (!c) return $"ClickUI: nothing clickable shows “{labelOrName}” — Hot.UI() lists what is there";
        var onClick = c.GetType().GetProperty("onClick")?.GetValue(c);
        if (onClick != null) { onClick.GetType().GetMethod("Invoke", System.Type.EmptyTypes)?.Invoke(onClick, null); return $"clicked {PathOf(c.gameObject)} (“{UiLabel(c)}”)"; }
        var isOn = c.GetType().GetProperty("isOn");
        if (isOn != null) { isOn.SetValue(c, !(bool)isOn.GetValue(c)); return $"toggled {PathOf(c.gameObject)} to {isOn.GetValue(c)}"; }
        return $"ClickUI: {PathOf(c.gameObject)} is a {c.GetType().Name} — set its value directly";
    }

    /// Project files that reference an asset (scenes, prefabs, materials…): before changing a shared material or setting in place.
    /// Hot.Users(r.sharedMaterial) → "Assets/Scenes/Town.unity, …" ("" when nothing else uses it).
    public static string Users(Object asset) => Users(UnityEditor.AssetDatabase.GetAssetPath(asset));
    public static string Users(string assetPath) => string.Join(", ", FlexLab.Live.AssetUsers.Of(assetPath));

    /// The colour the game camera shows at a world point right now (with its post-processing), e.g. to check a material or shader:
    /// Hot.ColorAt(floor.transform.position + new Vector3(0.5f, 0, 0.5f)). Values as on screen (0–1).
    public static Color ColorAt(Vector3 world, Camera cam = null)
    {
        cam = cam ? cam : Camera.main ? Camera.main : Object.FindFirstObjectByType<Camera>();
        if (!cam) return Color.clear;
        const int W = 256, Hh = 144;
        var rt = new RenderTexture(W, Hh, 24); var prev = cam.targetTexture; var was = RenderTexture.active;
        var tex = new Texture2D(1, 1, TextureFormat.RGB24, false);
        try
        {
            cam.targetTexture = rt; cam.Render();
            var v = cam.WorldToViewportPoint(world);
            if (v.z <= 0 || v.x < 0 || v.x > 1 || v.y < 0 || v.y > 1) { Say($"ColorAt {world}: not in the camera's view — aim the camera at it or use ColorAtScreen"); return Color.clear; }
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(Mathf.Clamp((int)(v.x * W), 0, W - 1), Mathf.Clamp((int)(v.y * Hh), 0, Hh - 1), 1, 1), 0, 0);
            return tex.GetPixel(0, 0);
        }
        finally { cam.targetTexture = prev; RenderTexture.active = was; rt.Release(); Object.DestroyImmediate(rt); Object.DestroyImmediate(tex); }
    }

    /// The colour at a point of the screen (0–1 from the bottom-left, 0.5/0.5 = centre), with what is there: for vignettes, UI, fog.
    public static Color ColorAtScreen(float x, float y, Camera cam = null)
    {
        cam = cam ? cam : Camera.main ? Camera.main : Object.FindFirstObjectByType<Camera>();
        if (!cam) return Color.clear;
        var ray = cam.ViewportPointToRay(new Vector3(x, y, 0));
        if (Physics.Raycast(ray, out var hit, cam.farClipPlane)) Say($"ColorAtScreen {x:0.##},{y:0.##}: {PathOf(hit.collider.gameObject)} at {hit.point}");
        return ColorAt(cam.ViewportToWorldPoint(new Vector3(x, y, cam.nearClipPlane + 0.01f)), cam);
    }

    /// A value over game time in one result line instead of a hand-written loop: yield return Hot.Trace(() => door.angle, 2);
    /// For a number it also reports min, max and — when it swings — the period (mean crossings), so no hand-made measuring.
    /// A position (a Vector3, or an object — its position) is read every frame: the line says where it went, its lowest y, top speed
    /// and every sudden jump (a teleport, a portal, a push out of a wall) with from, to and the speed before and after — no per-frame
    /// loop by hand. Samples in the line come every `every` s (0 — every frame).
    public static object Trace(System.Func<object> value, float seconds = 1, float every = 0.1f, string what = "trace")
    {
        float t0 = -1, next = 0; int frame = -1; var vals = new List<string>(); var nums = new List<(float t, double v)>(); var ps = new List<(float t, Vector3 p)>();
        return Until(() =>
        {
            if (Time.frameCount == frame) return false;   // one reading per game frame
            frame = Time.frameCount;
            if (t0 < 0) t0 = Time.time;
            float t = Time.time - t0;
            var v = value();
            if (v is Component c) v = c ? (object)c.transform.position : "destroyed";
            else if (v is GameObject g) v = g ? (object)g.transform.position : "destroyed";
            if (v is float || v is double || v is int) nums.Add((t, System.Convert.ToDouble(v)));
            else if (v is Vector3 p) ps.Add((t, p));
            if (t >= next) { vals.Add($"{t:0.0#}s {v}"); next += every; }
            if (t < seconds) return false;
            var line = what + ": " + string.Join(" | ", vals);
            if (nums.Count > 2)
            {
                double min = nums.Min(x => x.v), max = nums.Max(x => x.v), mid = (min + max) / 2;
                var ups = new List<float>();   // times the value rises through the middle
                for (int i = 1; i < nums.Count; i++) if (nums[i - 1].v < mid && nums[i].v >= mid) ups.Add(nums[i].t);
                var period = ups.Count >= 2 ? (ups[ups.Count - 1] - ups[0]) / (ups.Count - 1) : -1;
                line += $"\n{what}: min {min:0.###}, max {max:0.###}" + (period > 0 ? $", period {period:0.##} s" : ups.Count == 1 ? ", one swing seen — trace longer for the period" : ", no swing");
            }
            if (ps.Count > 2) line += "\n" + Moves(what, ps);
            Say(line); return true;
        }, seconds * 4 + 2, what);
    }

    // a path read per frame: a jump is a frame that moved > 0.5 m and over 3× faster than the frames around it
    static string Moves(string what, List<(float t, Vector3 p)> ps)
    {
        float Speed(int i) => i < 1 || i >= ps.Count || ps[i].t <= ps[i - 1].t ? 0 : (ps[i].p - ps[i - 1].p).magnitude / (ps[i].t - ps[i - 1].t);
        var jumps = new List<string>(); float top = 0, low = ps[0].p.y;
        for (int i = 1; i < ps.Count; i++)
        {
            low = Mathf.Min(low, ps[i].p.y);
            float d = (ps[i].p - ps[i - 1].p).magnitude, s = Speed(i), before = Speed(i - 1), after = Speed(i + 1);
            if (d > 0.5f && s > 3 * Mathf.Max(before, after, 1)) jumps.Add($"\n  jump at {ps[i].t:0.00}s: {ps[i - 1].p:F2} → {ps[i].p:F2} ({d:0.##} m in one frame), speed before {before:0.##} m/s, after {after:0.##} m/s");
            else top = Mathf.Max(top, s);
        }
        return $"{what}: {ps[0].p:F2} → {ps[ps.Count - 1].p:F2} over {ps.Count} frames, lowest y {low:0.##}, top speed {top:0.##} m/s; " +
               (jumps.Count == 0 ? "no sudden jumps" : $"{jumps.Count} sudden jump(s):" + string.Concat(jumps.Take(5)));
    }

    /// Several screenshots as one image (2 columns, in order), so they are opened at once. Null when it can't be made.
    internal static string Sheet(List<string> files)
    {
        var tiles = new List<Texture2D>();
        try
        {
            foreach (var f in files) { var t = new Texture2D(2, 2); if (t.LoadImage(File.ReadAllBytes(f))) tiles.Add(t); else Object.DestroyImmediate(t); }
            if (tiles.Count < 2) return null;
            int cols = 2, rows = (tiles.Count + 1) / 2, tw = 784, th = Mathf.RoundToInt(tw * tiles[0].height / (float)tiles[0].width), gap = 6;
            var sheet = new Texture2D(cols * tw + gap, rows * th + (rows - 1) * gap, TextureFormat.RGB24, false);
            sheet.SetPixels32(Enumerable.Repeat(new Color32(20, 20, 20, 255), sheet.width * sheet.height).ToArray());
            var rt = RenderTexture.GetTemporary(tw, th); var was = RenderTexture.active;
            for (int i = 0; i < tiles.Count; i++)
            {
                Graphics.Blit(tiles[i], rt); RenderTexture.active = rt;
                sheet.ReadPixels(new Rect(0, 0, tw, th), (i % cols) * (tw + gap), (rows - 1 - i / cols) * (th + gap));
            }
            RenderTexture.active = was; RenderTexture.ReleaseTemporary(rt); sheet.Apply();
            var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(files[0]), "sheet.png"));
            File.WriteAllBytes(path, sheet.EncodeToPNG()); Object.DestroyImmediate(sheet);
            return path;
        }
        catch { return null; }
        finally { foreach (var t in tiles) Object.DestroyImmediate(t); }
    }

    public static object Film(string name = "film", float seconds = 2, int frames = 9, Camera cam = null)
    {
        if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null) { Say("film unavailable: Unity is running without graphics — check with numbers"); return null; }
        if (!UnityEditor.EditorApplication.isPlaying) { Say("film: works in Play"); return null; }
        cam = cam ? cam : Camera.main ? Camera.main : Object.FindFirstObjectByType<Camera>();
        if (!cam) { Say("film: no camera"); return null; }
        return new FilmWait(name, seconds, Mathf.Clamp(frames, 2, 16), cam);
    }

    /// Stepped by the check runner like Until/Step (game frames, works without focus): a shot when due, the image at the end.
    internal sealed class FilmWait
    {
        const int W = 384, H = 216, Gap = 4;
        readonly string name, path; readonly float seconds; readonly int frames, cols, rows; readonly Camera cam;
        readonly Texture2D sheet; readonly RenderTexture rt; readonly double start, step; int taken;
        public FilmWait(string name, float seconds, int frames, Camera cam)
        {
            this.name = name; this.seconds = seconds; this.frames = frames; this.cam = cam;
            cols = Mathf.CeilToInt(Mathf.Sqrt(frames)); rows = Mathf.CeilToInt(frames / (float)cols);
            sheet = new Texture2D(cols * W + (cols - 1) * Gap, rows * H + (rows - 1) * Gap, TextureFormat.RGB24, false);
            sheet.SetPixels32(Enumerable.Repeat(new Color32(20, 20, 20, 255), sheet.width * sheet.height).ToArray());
            rt = new RenderTexture(W, H, 24);
            var dir = Path.Combine("Library", "FlexLabLive", "shots"); Directory.CreateDirectory(dir);
            path = Path.GetFullPath(Path.Combine(dir, name + ".png"));
            start = UnityEditor.EditorApplication.timeSinceStartup; step = seconds / (frames - 1);
        }
        /// True when finished.
        public bool Tick()
        {
            if (!cam || !UnityEditor.EditorApplication.isPlaying) return Finish();
            if (UnityEditor.EditorApplication.timeSinceStartup < start + taken * step) return false;
            var prev = cam.targetTexture; var prevActive = RenderTexture.active;
            cam.targetTexture = rt; cam.Render(); RenderTexture.active = rt;
            int c = taken % cols, r = taken / cols;
            sheet.ReadPixels(new Rect(0, 0, W, H), c * (W + Gap), (rows - 1 - r) * (H + Gap));   // textures grow upward: the first row on top
            cam.targetTexture = prev; RenderTexture.active = prevActive;
            return ++taken >= frames && Finish();
        }
        bool Finish()
        {
            if (taken > 0 && sheet) { sheet.Apply(); File.WriteAllBytes(path, sheet.EncodeToPNG()); Say($"film {name}: {taken} frames over {seconds:0.#} s, left→right, top→bottom → {path}"); }
            if (sheet) Object.DestroyImmediate(sheet);
            if (rt) { rt.Release(); Object.DestroyImmediate(rt); }
            return true;
        }
    }

    /// Keep what was made in the game after Play: an object (whole, with children and values) or an added component
    /// shows up in the scene after leaving Play. prefab: "Assets/…prefab" — add the components to this prefab instead
    /// (for spawned objects, e.g. the player). Changes made by hand in Play (Hierarchy/Inspector) stay anyway.
    /// An object that was already in the scene: its current values (position, material, component fields…) are put back after Play.
    /// In a FlexLab room: the teammate who holds this object right now (their edits only), or null — then it's free to change.
    public static string HeldBy(GameObject go) => FlexLab.Live.LiveSession.HeldByOther(go);

    /// Returns (and adds to the result) what will be written after Play; after Play the next result starts with what was saved.
    public static string Keep(Object obj, string prefab = null)
    {
        var receipt = FlexLab.Live.Hot.HotKeep.Keep(obj, prefab);
        if (prefab == null) FlexLab.Live.Hot.HotTweaks.KeepValues(obj);
        Say(receipt); return receipt;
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
        bool fired = false; System.Action f = null;
        f = () => { if (fired || UnityEditor.EditorApplication.timeSinceStartup < at && UnityEditor.EditorApplication.isPlaying) return; fired = true; OnTick(f, false); if (UnityEditor.EditorApplication.isPlaying) a(); };
        OnTick(f, true);
    }

    // ── a tick that runs in Play even when Unity isn't focused: the editor update stops then, game frames don't ──
    static event System.Action FrameTick;
    internal static void RaiseFrame() { try { FrameTick?.Invoke(); } catch (System.Exception e) { Debug.LogException(e); } }
    static readonly Dictionary<System.Action, UnityEditor.EditorApplication.CallbackFunction> ticks = new();
    static void OnTick(System.Action a, bool on)
    {
        if (on) { UnityEditor.EditorApplication.CallbackFunction c = () => a(); ticks[a] = c; UnityEditor.EditorApplication.update += c; FrameTick += a; }
        else { if (ticks.Remove(a, out var c)) UnityEditor.EditorApplication.update -= c; FrameTick -= a; }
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
    internal static readonly List<string> Shots = new();   // this check's screenshots: listed in its result

    /// Wait inside a check: yield return Hot.Seconds(2) (or just yield return 2f).
    public static float Seconds(float s) => s;

    /// Wait until the condition is true (no longer than timeout seconds): yield return Hot.Until(() => gun.Ammo < 30, 3);
    /// Afterwards Hot.Ok tells whether it came true. The result gets an "until: …" line.
    public static object Until(System.Func<bool> condition, float timeout = 5, string what = null) => new UntilWait { Cond = condition, Timeout = timeout, What = what };
    public static bool Ok { get; internal set; }

    /// Exactly n game frames, then the check goes on: yield return Hot.Step(5); the game keeps running (a paused game stays paused after them).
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

    // ── teleport for a test; put back when the check ends ──
    static readonly Dictionary<Transform, (Vector3 pos, Quaternion rot)> placed = new();
    static bool keepPlaces;
    internal static IEnumerable<Transform> Placed => placed.Keys;
    /// Teleport a player or body for a test: Hot.Place(player, new Vector3(0, 1, 5), lookAt: door.transform.position).
    /// A CharacterController is off during the move, a Rigidbody's velocity is zeroed; lookAt turns it (flat) to face that point and its
    /// cameras to look at it. When the check ends — even by throwing — all it placed goes back; Hot.KeepPlaces() leaves them there.
    public static void Place(Object target, Vector3 pos, Vector3? lookAt = null)
    {
        var go = target as GameObject ?? (target as Component)?.gameObject;
        if (!go) throw new System.ArgumentException("Hot.Place: no such object");
        Quaternion? rot = null;
        if (lookAt is Vector3 at && Vector3.ProjectOnPlane(at - pos, Vector3.up) is var flat && flat.sqrMagnitude > 1e-4f) rot = Quaternion.LookRotation(flat);
        var cams = lookAt.HasValue ? go.GetComponentsInChildren<Camera>() : new Camera[0];
        foreach (var t in cams.Select(c => c.transform).Prepend(go.transform)) placed.TryAdd(t, (t.position, t.rotation));
        Move(go.transform, pos, rot);
        foreach (var c in cams) c.transform.LookAt(lookAt.Value);
    }
    public static void KeepPlaces() => keepPlaces = true;
    static void Move(Transform t, Vector3 pos, Quaternion? rot)
    {
        var cc = t.GetComponent<CharacterController>(); bool on = cc && cc.enabled;
        if (on) cc.enabled = false;
        t.position = pos; if (rot.HasValue) t.rotation = rot.Value;
        if (t.TryGetComponent<Rigidbody>(out var rb))
        {
            rb.position = pos; if (rot.HasValue) rb.rotation = rot.Value;
            if (!rb.isKinematic) { rb.linearVelocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
        }
        if (on) cc.enabled = true;
        Physics.SyncTransforms();
    }
    /// When a check ends: what it placed goes back (unless Hot.KeepPlaces()); a line for the result.
    internal static string PutBack()
    {
        var names = new List<string>();
        foreach (var kv in placed) if (kv.Key) { if (!keepPlaces) Move(kv.Key, kv.Value.pos, kv.Value.rot); if (!placed.Keys.Any(o => o != kv.Key && o && kv.Key.IsChildOf(o))) names.Add(kv.Key.name); }
        bool kept = keepPlaces; placed.Clear(); keepPlaces = false;
        if (names.Count == 0) return "";
        return kept ? "left where Hot.Place put them (Hot.KeepPlaces): " + string.Join(", ", names)
                    : "put back where they were (Hot.Place; Hot.KeepPlaces() leaves them): " + string.Join(", ", names);
    }

    internal static readonly List<(string name, bool ok, string detail)> Checks = new();
    /// One requirement as a ✓/✗ row: Hot.Expect("door opens", door.angle > 80, $"angle {door.angle:0}"). The result starts with
    /// "Checks: 5/6 pass" and the rows, failed first. Returns ok.
    public static bool Expect(string name, bool ok, string detail = null) { Checks.Add((name, ok, detail)); return ok; }
    internal static string CheckRows()
    {
        if (Checks.Count == 0) return "";
        var sb = new System.Text.StringBuilder($"Checks: {Checks.Count(c => c.ok)}/{Checks.Count} pass\n");
        foreach (var c in Checks.OrderBy(c => c.ok)) sb.AppendLine($"  {(c.ok ? "✓" : "✗")} {c.name}{(string.IsNullOrEmpty(c.detail) ? "" : " — " + c.detail)}");
        return sb.ToString();
    }
}
