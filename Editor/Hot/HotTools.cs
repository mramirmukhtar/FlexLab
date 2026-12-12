using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

/// Helper for agent checks (Library/FlexLabLive/run.cs): find objects, take a screenshot. Editor only.
public static partial class Hot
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
    /// The names agents reach for first (seen in real sessions): Hot.Log is Say; Hot.Path(x) is read as PathOf(x) when a check is compiled.
    public static void Log(object o) => Say(o);
    public static string PathOf(Component c) => c ? PathOf(c.gameObject) : null;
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
        if (ui && !cam && !Application.isBatchMode)   // a camera named: that camera's view (no UI)
        {
            if (File.Exists(path)) File.Delete(path);
            ScreenCapture.CaptureScreenshot(path);   // written at the end of the frame — the check waits for the file
            PendingShots.Add(path); Shots.Add(path);
            return path;
        }
        bool named = cam;
        cam = cam ? cam : Camera.main ? Camera.main : Object.FindFirstObjectByType<Camera>();
        if (!cam) return "no camera";
        if (named) Say($"shot {name}: the view of camera {PathOf(cam.gameObject)} at {cam.transform.position}, looking {cam.transform.forward}");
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

    const float ShotFov = 50;
    /// Where a close camera stands for a target (an object, a point, bounds): its bounds, the direction from its centre to the camera
    /// (its open side) and how far. effect: the object's particles, trails and lines count too. Returns what is wrong, or null.
    static string Framed(object target, float size, bool effect, Camera main, out Bounds b, out GameObject tgo, out Vector3 from, out float away)
    {
        Physics.SyncTransforms();
        b = default; tgo = null; from = default; away = 0; framedEmpty = false; framedOpen = true; framedSight = null;
        if (target is Bounds tb) b = tb;
        else if (target is Vector3 v) b = new Bounds(v, Vector3.one * (size > 0 ? size : 4));
        else
        {
            tgo = target is Component c ? c.gameObject : target as GameObject;
            if (!tgo) return "no such object";
            // renderers only: on a moving body colliders lag the drawn meshes by a physics step
            bool Body(Renderer r) => r.enabled && r.gameObject.activeInHierarchy && !r.forceRenderingOff && r is not ParticleSystemRenderer && r is not TrailRenderer
                && r is not LineRenderer && r.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly && (!main || (main.cullingMask & (1 << r.gameObject.layer)) != 0);
            var parts = tgo.GetComponentsInChildren<Renderer>().Where(Body).Select(r => r.bounds).ToList();
            if (effect)
            {   // an effect is its trails and lines too, its live particles, and the room a burst flies out into (most of speed × lifetime:
                // the bounds of particles not yet born are empty, or left over from the last burst)
                parts.AddRange(tgo.GetComponentsInChildren<Renderer>().Where(r => r.enabled && r.gameObject.activeInHierarchy && (r is TrailRenderer || r is LineRenderer)
                    && r.bounds.size.sqrMagnitude > 1e-6f).Select(r => r.bounds));
                foreach (var ps in tgo.GetComponentsInChildren<ParticleSystem>())
                {
                    var m = ps.main; var pr = ps.GetComponent<ParticleSystemRenderer>();
                    if (ps.particleCount > 0 && pr && pr.enabled) parts.Add(pr.bounds);
                    float life = CurveMost(m.startLifetime), speed = Mathf.Abs(CurveMost(m.startSpeed)), fall = Mathf.Abs(CurveMost(m.gravityModifier)) * Physics.gravity.magnitude;
                    float reach = Mathf.Clamp((speed * life + 0.5f * fall * life * life) * 0.6f + CurveMost(m.startSize), 0.15f, 10);
                    parts.Add(new Bounds(ps.transform.position, Vector3.one * reach * 2 / Mathf.Sqrt(3)));   // a box whose corners are at that reach
                }
            }
            if (parts.Count == 0) parts = tgo.GetComponentsInChildren<Collider>().Where(x => x.enabled && !x.isTrigger).Select(x => x.bounds).ToList();
            if (parts.Count == 0) parts = tgo.GetComponentsInChildren<Renderer>().Where(r => r.enabled).Select(r => r.bounds).ToList();
            framedEmpty = parts.Count == 0;
            b = parts.Count > 0 ? parts[0] : new Bounds(tgo.transform.position, Vector3.one);
            foreach (var x in parts) b.Encapsulate(x);
            if (size > 0) b.size = Vector3.one * size;
        }
        float radius = Mathf.Max(b.extents.magnitude, 0.25f);
        float near = radius / Mathf.Sin(ShotFov * 0.5f * Mathf.Deg2Rad) * 1.15f;
        var centre = b.center;
        var sight = framedSight = new Sight(tgo, main);
        // how far a camera can stand from the target along dir before something is in the way (0: right at it); meshes without colliders count
        float Clear(Vector3 dir, float want)
        {
            float hit = sight.Hit(centre, centre + dir * want, radius * 0.3f, ~0, out _);
            return hit >= 0 ? hit * 0.9f : want;
        }
        // which sides are open: rays toward the centre; a side whose ray reaches the target (or the surface the target lies on) is open,
        // and a side that meets that surface right at the target is its front
        var dirs = new List<Vector3>();
        for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) for (int z = -1; z <= 1; z++) if (x != 0 || y != 0 || z != 0) dirs.Add(new Vector3(x, y, z).normalized);
        float R = near * 1.5f;
        var open = new List<(Vector3 d, bool front)>();
        foreach (var d in dirs)
        {
            float hit = sight.Hit(centre + d * R, centre - d * R, 0, ~0, out _);
            if (hit < 0 || hit >= R - radius * 0.6f) open.Add((d, hit >= 0 && hit <= R + radius * 0.6f));
        }
        framedOpen = open.Count > 0;
        var toCam = main ? (main.transform.position - centre).normalized : Vector3.back;
        var pool = open.Any(o => o.front) ? open.Where(o => o.front).Select(o => o.d).ToList() : open.Select(o => o.d).ToList();
        if (pool.Count == 0) pool = dirs;
        var face = pool.OrderByDescending(d => Vector3.Dot(d, toCam) + (Mathf.Abs(d.y) > 0.9f ? -0.3f : 0)).First();
        if (open.Any(o => o.front))
        {   // a thing on a surface: straight on is the surface's normal — the mean of the open front sides
            var n = open.Where(o => o.front).Aggregate(Vector3.zero, (a, o) => a + o.d);
            if (n.sqrMagnitude > 0.01f) face = n.normalized;
        }
        var side = (pool.Where(d => Vector3.Angle(d, face) >= 35 && Vector3.Angle(d, face) <= 70).OrderByDescending(d => Vector3.Dot(d, toCam)).FirstOrDefault());
        if (side == Vector3.zero) side = Vector3.Slerp(face, Vector3.Cross(face, Mathf.Abs(face.y) > 0.9f ? Vector3.forward : Vector3.up).normalized, 0.5f).normalized;
        from = (open.Any(o => o.front) ? face : side).normalized;   // on a surface: straight on from in front of it; a free thing: at an angle, to show its shape
        away = Clear(from, near * 1.3f);
        if (away < near)
        {   // it doesn't fit from there (a wall, a neighbour, a closed room): the side with room for it, else the side with the most room
            foreach (var dd in pool.OrderByDescending(x => Vector3.Dot(x, toCam) + (Mathf.Abs(x.y) > 0.9f ? -0.3f : 0)))
            {
                float a = Clear(dd, near * 1.3f);
                if (a > away) { from = dd; away = a; }
                if (a >= near) break;
            }
        }
        away = Mathf.Max(radius * 0.6f, away);
        return null;
    }
    // what Framed found besides the view: the target has no meshes or colliders (a 1 m box was framed), some side was open, what blocks sight
    static bool framedEmpty, framedOpen;
    static Sight framedSight;
    static void Aim(Camera cam, Camera main, Bounds b, Vector3 d, float away)
    {
        float radius = Mathf.Max(b.extents.magnitude, 0.25f);
        if (main) cam.CopyFrom(main);
        // closer than it fits at the usual angle (no room further away): a wider lens, up to 90°
        float fit = 2 * Mathf.Asin(Mathf.Min(1, radius * 1.15f / Mathf.Max(away, 0.01f))) * Mathf.Rad2Deg;
        cam.fieldOfView = Mathf.Clamp(fit, ShotFov, 90); cam.nearClipPlane = Mathf.Min(0.05f, radius * 0.1f); cam.farClipPlane = Mathf.Max(radius * 40, 200);
        cam.transform.position = b.center + d * away;
        cam.transform.LookAt(b.center, Mathf.Abs(d.y) > 0.9f ? (main ? main.transform.forward : Vector3.forward) : Vector3.up);
    }

    /// The thing itself, not the player's view: an object, a point or bounds, framed close from its open side without moving the player;
    /// one picture of this very moment, its path in the result as `shot:`. Nothing between the camera and it; a thing lying on a surface
    /// (a bullet hole, a sign, a decal) from in front of that surface — never from inside a wall or a hull. An object is framed by the
    /// meshes the game camera draws (not its particles, trails, lines, shadow-only parts; its colliders only when it has no mesh).
    /// The result line also says whether the game camera sees it (how much of the view, or what hides it). The player's view is
    /// Hot.Shot("name"). Two views of one thing = two calls (they come as one sheet).
    /// Hot.ShotOf(portal, "portal"); Hot.ShotOf(new Vector3(0, 1, 30), "spot", size: 6);
    public static string ShotOf(object target, string name = "view", float size = 0)
    {
        if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
            return "screenshot unavailable: Unity is running without graphics (-nographics) — check with numbers instead (positions, values)";
        // a camera of the agent's own (Hot.Shot("name", cam)): its view, not a picture of the camera object
        var asCam = target as Camera ?? (target is GameObject g0 && g0 ? g0.GetComponent<Camera>() : target is Component c0 && c0 ? c0.GetComponent<Camera>() : null);
        if (asCam && !asCam.GetComponentsInChildren<Renderer>().Any(r => r.enabled)) return Shot(name, false, asCam);
        var main = Camera.main ? Camera.main : Object.FindFirstObjectByType<Camera>();
        var err = Framed(target, size, false, main, out var b, out var tgo, out var d, out var away);
        if (err != null) return "ShotOf: " + err;
        float radius = Mathf.Max(b.extents.magnitude, 0.25f);
        var sight = framedSight; bool empty = framedEmpty, openSide = framedOpen;
        // does the game camera see it: how much of its view, or why not (words only: the picture is the thing itself)
        string seen = "no game camera";
        if (main)
        {
            var from = main.transform.position; var planes = GeometryUtility.CalculateFrustumPlanes(main);
            float x0 = 1, y0 = 1, x1 = 0, y1 = 0; bool front = false;
            for (int i = 0; i < 8; i++)
            {
                var p = main.WorldToViewportPoint(b.center + Vector3.Scale(b.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1)));
                if (p.z <= 0) continue;
                front = true; x0 = Mathf.Min(x0, p.x); y0 = Mathf.Min(y0, p.y); x1 = Mathf.Max(x1, p.x); y1 = Mathf.Max(y1, p.y);
            }
            float area = front ? Mathf.Max(0, Mathf.Clamp01(x1) - Mathf.Clamp01(x0)) * Mathf.Max(0, Mathf.Clamp01(y1) - Mathf.Clamp01(y0)) : 0;
            var to = b.center - from;
            float hd = sight.Hit(from, b.center, 0, main.cullingMask, out var by);
            bool hit = hd >= 0 && hd < to.magnitude - radius * 0.3f && !(tgo && tgo.transform.IsChildOf(by.transform));
            if (b.Contains(from)) seen = "the game camera is inside it";
            else if (!GeometryUtility.TestPlanesAABB(planes, b)) seen = "the game camera doesn't see it (out of its view)";
            else if (hit) seen = $"the game camera doesn't see it (behind {PathOf(by)}, {to.magnitude:0.#} m away)";
            else seen = $"the game camera sees it ({area * 100:0.#}% of view, {to.magnitude:0.#} m away)";
        }
        const int W = 960, Hh = 540;
        var pic = new Texture2D(W, Hh, TextureFormat.RGB24, false);
        var rt = new RenderTexture(W, Hh, 24);
        var tmp = new GameObject("FlexLab ShotOf") { hideFlags = HideFlags.HideAndDontSave };
        var cam = tmp.AddComponent<Camera>();
        try
        {
            Aim(cam, main, b, d, away);
            var c = cam;
            var prev = c.targetTexture; var prevAspect = c.aspect;
            c.targetTexture = rt; c.aspect = (float)W / Hh; c.Render(); c.targetTexture = prev; c.aspect = prevAspect; c.ResetAspect();
            var was = RenderTexture.active; RenderTexture.active = rt;
            pic.ReadPixels(new Rect(0, 0, W, Hh), 0, 0); pic.Apply();
            RenderTexture.active = was;
            var dir = Path.Combine("Library", "FlexLabLive", "shots"); Directory.CreateDirectory(dir);
            var path = Path.GetFullPath(Path.Combine(dir, name + ".png"));
            File.WriteAllBytes(path, pic.EncodeToPNG());
            Shots.Add(path);
            Say($"shot {name}: " + Judge(sight, cam, b, tgo, main, name, away, openSide, empty) + "; " + seen);
            return path;
        }
        finally { Object.DestroyImmediate(tmp); Object.DestroyImmediate(pic); rt.Release(); Object.DestroyImmediate(rt); }
    }

    /// Does the picture show its target: sight lines from the camera to its centre and to its biggest parts. The result line says so —
    /// "in clear view", "partly hidden … by X", or "BAD PICTURE" (hidden: not proof of the look).
    static string Judge(Sight sight, Camera cam, Bounds b, GameObject tgo, Camera main, string name, float away, bool openSide, bool empty)
    {
        float radius = Mathf.Max(b.extents.magnitude, 0.25f);
        var eye = cam.transform.position;
        var points = new List<Vector3> { b.center };
        if (tgo) points.AddRange(tgo.GetComponentsInChildren<Renderer>().Where(r => r.enabled && r.gameObject.activeInHierarchy && r is not ParticleSystemRenderer)
            .OrderByDescending(r => r.bounds.size.sqrMagnitude).Take(8).Select(r => r.bounds.center));
        else for (int i = 0; i < 8; i++) points.Add(b.center + Vector3.Scale(b.extents * 0.5f, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1)));
        int mask = main ? main.cullingMask : ~0, blocked = 0; bool centre = false;
        var blockers = new Dictionary<GameObject, int>();
        for (int i = 0; i < points.Count; i++)
        {
            float dist = Vector3.Distance(eye, points[i]);
            float hd = sight.Hit(eye, points[i], 0, mask, out var by);
            if (hd < 0 || hd >= dist - radius * 0.3f) continue;   // nothing, or the surface it lies on
            blocked++; if (i == 0) centre = true;
            if (by) blockers[by] = blockers.TryGetValue(by, out var n) ? n + 1 : 1;
        }
        string what = tgo ? PathOf(tgo) : "the spot", top = blockers.Count > 0 ? PathOf(blockers.OrderByDescending(x => x.Value).First().Key) : "something";
        string where = (openSide ? "framed from its open side" : "framed from the side with the most room (no open side: it is closed in)") + $", {away:0.#} m from its centre";
        string line = centre && blocked * 2 >= points.Count
            ? $"BAD PICTURE — {what} is hidden in it by {top} ({where}). Not proof of the look: put your own camera where a person would stand — Hot.Shot(\"{name}\", cam) — or hide the blocker"
            : blocked > 0 ? $"{where}; partly hidden: {blocked} of {points.Count} sight lines blocked by {top}"
            : $"{where}; {what} in clear view ({points.Count}/{points.Count} sight lines)";
        if (radius * 1.15f / Mathf.Max(away, 0.01f) > 0.71f) line += $"; shows only part of it: the view is {away:0.#} m from it and it is {radius:0.#} m round";
        if (tgo && !tgo.activeInHierarchy) line += "; it is inactive — not drawn, so the picture can't show it";
        else if (empty) line += "; it has no meshes or colliders — framed a 1 m box at its position";
        return line;
    }

    /// What stands between two points: colliders and the meshes the game camera draws (a mesh without a collider hides a view just as well).
    /// The target's own parts don't count. Not seen: skinned meshes (characters) and, in Play, meshes merged by static batching.
    sealed class Sight
    {
        static readonly System.Reflection.MethodInfo rayMesh = typeof(UnityEditor.HandleUtility).GetMethod("IntersectRayMesh", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        readonly List<(MeshRenderer r, Mesh m)> meshes = new();
        readonly GameObject own;
        public Sight(GameObject own, Camera main)
        {
            this.own = own;
            int mask = main ? main.cullingMask : ~0;
            if (rayMesh == null) return;
            foreach (var r in Object.FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            {
                if (!r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff || r.isPartOfStaticBatch
                    || r.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly || (mask & (1 << r.gameObject.layer)) == 0) continue;
                if (own && r.transform.IsChildOf(own.transform)) continue;
                var mf = r.GetComponent<MeshFilter>();
                if (mf && mf.sharedMesh) meshes.Add((r, mf.sharedMesh));
            }
        }
        /// Distance from a toward b to the first thing in the way further than skip, or -1; by: what it is.
        public float Hit(Vector3 a, Vector3 b, float skip, int mask, out GameObject by)
        {
            by = null;
            var d = b - a; float len = d.magnitude;
            if (len < 1e-4f) return -1;
            var ray = new Ray(a, d / len); float best = float.MaxValue;
            foreach (var h in Physics.RaycastAll(ray, len, mask, QueryTriggerInteraction.Ignore))
                if (h.distance > skip && h.distance < best && !(own && h.collider.transform.IsChildOf(own.transform))) { best = h.distance; by = h.collider.gameObject; }
            foreach (var (r, m) in meshes)
            {
                if ((mask & (1 << r.gameObject.layer)) == 0 || !r.bounds.IntersectRay(ray, out var e) || e > Mathf.Min(len, best)) continue;
                var args = new object[] { ray, m, r.transform.localToWorldMatrix, null };
                if (!(bool)rayMesh.Invoke(null, args)) continue;
                var h = (RaycastHit)args[3];
                if (h.distance > skip && h.distance <= len && h.distance < best) { best = h.distance; by = r.gameObject; }
            }
            return by ? best : -1;
        }
    }

    /// The game view framed on a target, without moving the player: Hot.Shot("door", door) = Hot.ShotOf(door, "door").
    /// Your own camera: Hot.Shot("aisle", cam) — that camera's view (a room, an aisle, several things together).
    public static string Shot(string name, Camera cam) => Shot(name, false, cam);
    public static string Shot(string name, GameObject target) => ShotOf(target, name);
    public static string Shot(string name, Component target) => ShotOf(target, name);
    public static string Shot(string name, Vector3 point, float size = 4) => ShotOf(point, name, size);

    /// What a camera sees, as text — usually instead of a screenshot (exact, ~10× cheaper): the objects on screen, biggest first, with
    /// where they are on it (pixels from the bottom-left), how much of the view they take, distance, what hides them, their material.
    /// Hot.Look() — the game camera; Hot.Look("scene") — the person's Scene view; Hot.Look(cam).
    public static string Look(string which = "game", int max = 30)
    {
        var sv = UnityEditor.SceneView.lastActiveSceneView;
        if (which == "scene" && sv && sv.camera) return Look(sv.camera, max, "the Scene view");
        var cam = Camera.main ? Camera.main : Object.FindFirstObjectByType<Camera>();
        return cam ? Look(cam, max) : sv && sv.camera ? Look(sv.camera, max, "the Scene view (no game camera)") : "Look: no camera";
    }
    public static string Look(Camera cam, int max = 30, string label = null)
    {
        if (!cam) return "Look: no camera";
        float W = cam.pixelWidth, H = cam.pixelHeight;
        if (W < 2 || H < 2) { W = 1920; H = 1080; }
        var planes = GeometryUtility.CalculateFrustumPlanes(cam);
        var from = cam.transform.position;
        Physics.SyncTransforms();
        var rows = new List<(float area, string line)>();
        foreach (var grp in Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None)
                     .Where(r => r.enabled && r.gameObject.activeInHierarchy && (cam.cullingMask & (1 << r.gameObject.layer)) != 0 && (r.hideFlags & HideFlags.HideInHierarchy) == 0
                                 && !(r is ParticleSystemRenderer) && GeometryUtility.TestPlanesAABB(planes, r.bounds))
                     .GroupBy(r => r.gameObject))
        {
            var b = grp.First().bounds; foreach (var r in grp) b.Encapsulate(r.bounds);
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue; bool front = false;
            for (int i = 0; i < 8; i++)
            {
                var c = b.center + Vector3.Scale(b.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                var p = cam.WorldToScreenPoint(c);
                if (p.z <= 0) { p = cam.WorldToScreenPoint(cam.transform.position + cam.transform.forward * cam.nearClipPlane + Vector3.ProjectOnPlane(c - from, cam.transform.forward)); }
                else front = true;
                x0 = Mathf.Min(x0, p.x); y0 = Mathf.Min(y0, p.y); x1 = Mathf.Max(x1, p.x); y1 = Mathf.Max(y1, p.y);
            }
            if (!front) continue;
            x0 = Mathf.Clamp(x0, 0, W); x1 = Mathf.Clamp(x1, 0, W); y0 = Mathf.Clamp(y0, 0, H); y1 = Mathf.Clamp(y1, 0, H);
            var area = (x1 - x0) * (y1 - y0) / (W * H);
            if (area < 0.0005f) continue;
            var go = grp.Key;
            string hidden = "";
            var to = b.center - from;
            if (Physics.Raycast(from, to.normalized, out var hit, to.magnitude * 0.98f, cam.cullingMask, QueryTriggerInteraction.Ignore)
                && !hit.transform.IsChildOf(go.transform) && !go.transform.IsChildOf(hit.transform))
                hidden = ", centre hidden behind " + PathOf(hit.collider.gameObject);
            var m = grp.First().sharedMaterial;
            var col = m && m.HasProperty("_BaseColor") ? m.GetColor("_BaseColor") : m && m.HasProperty("_Color") ? m.GetColor("_Color") : (Color?)null;
            rows.Add((area, $"{PathOf(go)} — screen ({x0:0},{y0:0})–({x1:0},{y1:0}), {area * 100:0.#}% of view, {to.magnitude:0.#} m{hidden}" +
                (m ? $", {m.name}{(col is Color cc ? " #" + ColorUtility.ToHtmlStringRGB(cc) : "")}" : "")));
        }
        var sb = new System.Text.StringBuilder($"{label ?? "camera " + PathOf(cam.gameObject)} at {from} looking {cam.transform.forward}, {W:0}×{H:0} px; {rows.Count} object(s) on screen, biggest first:\n");
        foreach (var r in rows.OrderByDescending(r => r.area).Take(max)) sb.Append("  " + r.line + "\n");
        if (rows.Count > max) sb.Append($"  … {rows.Count - max} smaller\n");
        return sb.ToString();
    }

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
    /// Color c = Hot.ColorAt(floor.transform.position + new Vector3(0.5f, 0, 0.5f)). Values as on screen (0–1); the line it says
    /// also has the material's own colour without post-processing.
    public static Color ColorAt(Vector3 world, Camera cam = null)
    {
        cam = cam ? cam : Camera.main ? Camera.main : Object.FindFirstObjectByType<Camera>();
        if (!cam) return Color.clear;
        const int W = 256, Hh = 144;
        var v = cam.WorldToViewportPoint(world);
        if (v.z <= 0 || v.x < 0 || v.x > 1 || v.y < 0 || v.y > 1) { Say($"ColorAt {world}: not in the camera's view — aim the camera at it or use ColorAtScreen"); return Color.clear; }
        var final = ReadAt(cam, v, W, Hh, true).Value;
        // the material's own output: the same view with the camera's post-processing (tonemapping, grading, bloom) off for this read
        var raw = ReadAt(cam, v, W, Hh, false);
        // how much one pixel covers there: the read's and the game view's
        float d = v.z, perPx = cam.orthographic ? 2 * cam.orthographicSize : 2 * d * Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
        string C(Color c) => $"({c.r:0.###}, {c.g:0.###}, {c.b:0.###}) = {Mathf.RoundToInt(c.r * 255)},{Mathf.RoundToInt(c.g * 255)},{Mathf.RoundToInt(c.b * 255)}";
        // the pixel-footprint explanation once per check result; later points only give their distance and the game view's pixel size
        bool first = !Out.Any(l => l.Contains("one pixel of this read"));
        Say($"ColorAt {world:F2}: on screen {C(final)}; material without post-processing {(raw.HasValue ? C(raw.Value) : "n/a (no URP camera data)")}; " +
            (first ? $"{d:0.#} m away: one pixel of this read ≈ {perPx / Hh:0.###} m, of the {cam.pixelWidth}×{cam.pixelHeight} game view ≈ {perPx / Mathf.Max(1, cam.pixelHeight):0.####} m (0.2 m ≈ {0.2f / (perPx / Mathf.Max(1, cam.pixelHeight)):0} px)"
                   : $"{d:0.#} m away, game-view pixel ≈ {perPx / Mathf.Max(1, cam.pixelHeight):0.####} m"));
        return final;
    }

    // one pixel of the camera's view at viewport point v; post:false turns the camera's post-processing off for this render (URP)
    static Color? ReadAt(Camera cam, Vector3 v, int W, int Hh, bool post)
    {
        var data = cam.GetComponent("UniversalAdditionalCameraData");
        var pp = data ? data.GetType().GetProperty("renderPostProcessing") : null;
        if (!post && pp == null) return null;
        bool wasPost = pp != null && (bool)pp.GetValue(data);
        var rt = new RenderTexture(W, Hh, 24); var prev = cam.targetTexture; var was = RenderTexture.active;
        var tex = new Texture2D(1, 1, TextureFormat.RGB24, false);
        try
        {
            if (!post) pp.SetValue(data, false);
            cam.targetTexture = rt; cam.Render();
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(Mathf.Clamp((int)(v.x * W), 0, W - 1), Mathf.Clamp((int)(v.y * Hh), 0, Hh - 1), 1, 1), 0, 0);
            return tex.GetPixel(0, 0);
        }
        finally { if (!post) pp.SetValue(data, wasPost); cam.targetTexture = prev; RenderTexture.active = was; rt.Release(); Object.DestroyImmediate(rt); Object.DestroyImmediate(tex); }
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
    /// loop by hand. Samples in the line come every `every` s (0 — every frame). It returns a wait for `yield return`, not a value:
    /// the numbers come in the result (and Hot.Traced).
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
            Traced.Clear();
            if (nums.Count > 2)
            {
                var st = Stats(what, nums);
                Traced.Add(st);
                line += $"\n{st}";
            }
            if (ps.Count > 2) line += "\n" + Moves(what, ps);
            Say(line); return true;
        }, seconds * 4 + 2, what, fast: false);
    }

    /// One traced number: Hot.Traced after a Trace, one per item, for Hot.Expect rows (period −1: no full swing seen).
    public sealed class TraceStat
    {
        public string name; public float min, max, period; internal int swings;
        public override string ToString() => $"{name}: min {min:0.###}, max {max:0.###}" +
            (period > 0 ? $", period {period:0.##} s" : swings == 1 ? ", one swing seen — trace longer for the period" : ", no swing");
    }
    /// The numbers of the last Trace in this check: min, max and period, one per traced item (in the items' order).
    public static readonly List<TraceStat> Traced = new();

    static TraceStat Stats(string name, List<(float t, double v)> nums)
    {
        double min = nums.Min(x => x.v), max = nums.Max(x => x.v), mid = (min + max) / 2;
        var ups = new List<float>();   // times the value rises through the middle
        for (int i = 1; i < nums.Count; i++) if (nums[i - 1].v < mid && nums[i].v >= mid) ups.Add(nums[i].t);
        var period = ups.Count >= 2 ? (ups[ups.Count - 1] - ups[0]) / (ups.Count - 1) : -1;
        return new TraceStat { name = name, min = (float)min, max = (float)max, period = period, swings = ups.Count };
    }

    /// Several objects at once, sampled in the same frames: yield return Hot.Trace(dummies, d => d.transform.eulerAngles.z, 3);
    /// One line per item (its name or index): min, max and period — no sampling loop by hand; the numbers also in Hot.Traced.
    /// An angle read from eulerAngles is unwrapped (359° next to 1° is a 2° step), so a swing through 0 is measured right.
    public static object Trace<T>(IEnumerable<T> items, System.Func<T, float> value, float seconds = 1, string what = "trace")
    {
        var list = items.ToList();
        var nums = list.Select(_ => new List<(float t, double v)>()).ToList();
        float t0 = -1; int frame = -1;
        string Name(T x, int i) => x is Component c && c ? c.name : x is GameObject g && g ? g.name : $"[{i}]";
        var names = list.Select(Name).ToList();
        // same-named items get their index
        for (int i = 0; i < names.Count; i++) if (names.Count(n => n == names[i]) > 1) names[i] += $"[{i}]";
        return Until(() =>
        {
            if (Time.frameCount == frame) return false;
            frame = Time.frameCount;
            if (t0 < 0) t0 = Time.time;
            float t = Time.time - t0;
            for (int i = 0; i < list.Count; i++)
            {
                double v;
                try { v = value(list[i]); } catch { continue; }   // a destroyed item: no more readings
                var n = nums[i];
                if (n.Count > 0 && v >= 0 && v <= 360 && n[n.Count - 1].v >= -360 && n[n.Count - 1].v <= 720)
                {   // an angle crossing 0/360 between two frames
                    var d = v - n[n.Count - 1].v;
                    if (d > 180) v -= 360 * System.Math.Round(d / 360); else if (d < -180) v += 360 * System.Math.Round(-d / 360);
                }
                n.Add((t, v));
            }
            if (t < seconds) return false;
            Traced.Clear();
            var sb = new System.Text.StringBuilder($"{what}: {list.Count} items over {seconds:0.##} s");
            for (int i = 0; i < list.Count; i++)
            {
                if (nums[i].Count < 3) { sb.Append($"\n  {names[i]}: no readings"); continue; }
                var st = Stats(names[i], nums[i]);
                Traced.Add(st);
                sb.Append("\n  " + st);
            }
            Say(sb.ToString()); return true;
        }, seconds * 4 + 2, what, fast: false);
    }

    static string Moves(string what, List<(float t, Vector3 p)> ps)
    {
        var (jumps, top, low) = PathFacts(ps);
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

    /// A short "film" of the game as ONE image: `frames` camera shots over `seconds`, in a grid (left→right, top→bottom) — to see
    /// movement, a jump, an animation at a glance instead of many screenshots: yield return Hot.Film("jump", 2);
    /// The result gets a line "film jump: … → <path>" (open the .png). Camera only, no UI. In Play.
    public static object Film(string name = "film", float seconds = 2, int frames = 9, Camera cam = null)
    {
        if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null) { Say("film unavailable: Unity is running without graphics — check with numbers"); return null; }
        if (!UnityEditor.EditorApplication.isPlaying) { Say("film: works in Play"); return null; }
        cam = cam ? cam : Camera.main ? Camera.main : Object.FindFirstObjectByType<Camera>();
        if (!cam) { Say("film: no camera"); return null; }
        return new FilmWait(name, seconds, Mathf.Clamp(frames, 2, 16), cam, null, default, default, 0, 1, false);
    }

    /// A film of one thing up close, for what lives a few frames (sparks, a muzzle or hit flash, a short particle burst): framed like
    /// Hot.Shot("name", target), but on its particles, trails and lines too and the room its particles fly out into; the camera keeps
    /// its place beside the target if it moves. Every game frame for `seconds` of game time (25 at most), or `frames` > 0 spread evenly
    /// over them. slow: 4 runs the game 4× slower while it films (4× the frames of the same moment; game time, not waits in real time).
    /// The result line gives each frame's time and how much of the picture changed since the frame before — when it starts, peaks and
    /// is gone; diff: true also writes name-diff.png, the same grid with only what changed (black = the same).
    /// Start the effect on the line before: fx.Play(); yield return Hot.Film("spark", fx, 0.2f);
    /// size: the side of the framed box in metres when the guess is too wide or too tight (the line says what it framed).
    /// Post-processing as on the game camera (URP); no UI.
    public static object Film(string name, GameObject target, float seconds = 0.5f, int frames = 0, float slow = 1, float size = 0, bool diff = false) => FilmOf(name, target, seconds, frames, slow, size, diff);
    public static object Film(string name, Component target, float seconds = 0.5f, int frames = 0, float slow = 1, float size = 0, bool diff = false) => FilmOf(name, target, seconds, frames, slow, size, diff);
    public static object Film(string name, Vector3 point, float seconds = 0.5f, int frames = 0, float slow = 1, float size = 4, bool diff = false) => FilmOf(name, point, seconds, frames, slow, size, diff);
    static object FilmOf(string name, object target, float seconds, int frames, float slow, float size, bool diff)
    {
        if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null) { Say("film unavailable: Unity is running without graphics — check with numbers"); return null; }
        if (!UnityEditor.EditorApplication.isPlaying) { Say("film: works in Play"); return null; }
        var main = Camera.main ? Camera.main : Object.FindFirstObjectByType<Camera>();
        var err = Framed(target, size, true, main, out var b, out var tgo, out var d, out var away);
        if (err != null) { Say("film: " + err); return null; }
        return new FilmWait(name, Mathf.Max(seconds, 0.01f), frames <= 0 ? 0 : Mathf.Clamp(frames, 2, FilmWait.Most), main, tgo ? tgo.transform : null, b, d, away, Mathf.Clamp(slow, 1, 20), diff);
    }

    /// Stepped by the check runner like Until/Step (game frames, works without focus): a shot when due, the image at the end.
    /// Whole view (the game camera, real time) or close (its own camera framed on a target, game time, every frame when frames is 0).
    // the most a curve gives (a constant, two constants, or a curve or two times their multiplier)
    static float CurveMost(ParticleSystem.MinMaxCurve c)
    {
        switch (c.mode)
        {
            case ParticleSystemCurveMode.Constant: return c.constant;
            case ParticleSystemCurveMode.TwoConstants: return Mathf.Max(Mathf.Abs(c.constantMin), Mathf.Abs(c.constantMax));
            default:
                float k = 0;
                foreach (var cv in new[] { c.curveMin, c.curveMax }) if (cv != null) foreach (var key in cv.keys) k = Mathf.Max(k, Mathf.Abs(key.value));
                return k * c.curveMultiplier;
        }
    }

    internal sealed class FilmWait
    {
        internal const int Most = 25; const int Gap = 4;
        readonly int W, H, frames; readonly string name, path; readonly float seconds, slow, side, away; readonly bool close, diff;
        readonly Camera main; readonly Transform follow; readonly Bounds box; readonly Vector3 dir;
        Camera cam; GameObject own; Vector3 offset; float wasScale = -1, ourScale = -1;
        Texture2D tile; RenderTexture rt; double start, startReal, step; bool begun, ended;
        readonly List<Color32[]> tiles = new(); readonly List<double> at = new(), real = new(); int lastFrame = -1;
        static readonly List<FilmWait> live = new();
        double Now => close ? Time.timeAsDouble : UnityEditor.EditorApplication.timeSinceStartup;
        // nothing is made or slowed until the check runner first steps it: a call without `yield return` leaves the game as it was
        public FilmWait(string name, float seconds, int frames, Camera main, Transform follow, Bounds b, Vector3 d, float away, float slow, bool diff)
        {
            this.name = name; this.seconds = seconds; this.frames = frames; this.slow = slow; this.diff = diff; this.follow = follow;
            this.main = main; box = b; dir = d; this.away = away;
            close = away > 0; (W, H) = close ? (480, 270) : (384, 216); side = Mathf.Max(b.size.x, b.size.y, b.size.z);
            var shots = Path.Combine("Library", "FlexLabLive", "shots"); Directory.CreateDirectory(shots);
            path = Path.GetFullPath(Path.Combine(shots, name + ".png"));
        }
        void Begin()
        {
            begun = true; cam = main;
            if (close)
            {
                own = new GameObject("FlexLab Film") { hideFlags = HideFlags.HideAndDontSave };
                cam = own.AddComponent<Camera>(); Aim(cam, main, box, dir, away); cam.enabled = false;   // drawn only here, never to the screen
                cam.aspect = W / (float)H;
                CopyLook(main, own);
                if (follow) offset = cam.transform.position - follow.position;
                if (slow > 1)
                {
                    wasScale = Time.timeScale; Time.timeScale = ourScale = wasScale / slow;
                    // kept over a script reload in Play: the film is gone after it, and the game must not stay slow
                    UnityEditor.SessionState.SetString(ScaleKey, wasScale.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "|" + ourScale.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            tile = new Texture2D(W, H, TextureFormat.RGB24, false);
            rt = new RenderTexture(W, H, 24);
            start = Now; startReal = UnityEditor.EditorApplication.timeSinceStartup; step = frames > 1 ? seconds / (frames - 1) : 0;
            live.Add(this);
        }
        // the game camera's look (URP): post-processing (a flash is often mostly bloom), its renderer, volumes, anti-aliasing
        static void CopyLook(Camera main, GameObject own)
        {
            var data = main ? main.GetComponent("UniversalAdditionalCameraData") : null;
            if (!data) return;
            var t = data.GetType(); Component mine;
            try { mine = own.GetComponent(t) ?? own.AddComponent(t); } catch { return; }
            foreach (var n in new[] { "renderPostProcessing", "antialiasing", "antialiasingQuality", "volumeLayerMask", "volumeTrigger", "renderShadows", "stopNaN", "dithering" })
                try { var p = t.GetProperty(n); if (p != null && p.CanWrite) p.SetValue(mine, p.GetValue(data)); } catch { }
            try { var f = t.GetField("m_RendererIndex", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance); if (f != null) t.GetMethod("SetRenderer")?.Invoke(mine, new object[] { f.GetValue(data) }); } catch { }
        }
        /// A film the check runner stopped waiting for (the check was stopped, timed out, or Play ended): put the game back.
        internal static void AbortAll() { foreach (var f in live.ToArray()) f.Finish(); }
        const string ScaleKey = "FlexLab.Hot.FilmScale";
        [UnityEditor.InitializeOnLoadMethod] static void OnPlayEnd()
        {
            UnityEditor.EditorApplication.playModeStateChanged += s => { if (s == UnityEditor.PlayModeStateChange.ExitingPlayMode) AbortAll(); };
            // scripts reloaded while a film had the game slowed: its speed goes back (only if it is still the speed the film set)
            var kept = UnityEditor.SessionState.GetString(ScaleKey, "").Split('|');
            UnityEditor.SessionState.EraseString(ScaleKey);
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (kept.Length == 2 && Application.isPlaying && float.TryParse(kept[0], System.Globalization.NumberStyles.Float, inv, out var was) && float.TryParse(kept[1], System.Globalization.NumberStyles.Float, inv, out var our)
                && Mathf.Approximately(Time.timeScale, our)) Time.timeScale = was;
        }
        /// True when finished.
        public bool Tick()
        {
            if (ended) return true;
            if (!begun) { if (!UnityEditor.EditorApplication.isPlaying) return Finish(); Begin(); }
            if (!cam || !UnityEditor.EditorApplication.isPlaying) return Finish();
            if (close && UnityEditor.EditorApplication.timeSinceStartup - startReal > seconds * slow + 5) return Finish();   // the game stands still
            if (close && Time.frameCount == lastFrame) return false;   // one shot a game frame
            if (frames > 0 && Now < start + tiles.Count * step) return false;
            lastFrame = Time.frameCount;
            if (close && follow) cam.transform.position = follow.position + offset;
            var prev = cam.targetTexture; var prevActive = RenderTexture.active;
            cam.targetTexture = rt; cam.Render(); RenderTexture.active = rt;
            tile.ReadPixels(new Rect(0, 0, W, H), 0, 0);
            cam.targetTexture = prev; RenderTexture.active = prevActive;
            tiles.Add(tile.GetPixels32()); at.Add(Now - start); real.Add(UnityEditor.EditorApplication.timeSinceStartup);
            return (frames > 0 ? tiles.Count >= frames : tiles.Count >= Most || Now - start >= seconds) && Finish();
        }
        // the frames as one grid, the first row on top (textures grow upward)
        void Write(string file, List<Color32[]> pics)
        {
            int cols = Mathf.CeilToInt(Mathf.Sqrt(pics.Count)), rows = Mathf.CeilToInt(pics.Count / (float)cols);
            var sheet = new Texture2D(cols * W + (cols - 1) * Gap, rows * H + (rows - 1) * Gap, TextureFormat.RGB24, false);
            sheet.SetPixels32(Enumerable.Repeat(new Color32(20, 20, 20, 255), sheet.width * sheet.height).ToArray());
            for (int i = 0; i < pics.Count; i++) sheet.SetPixels32((i % cols) * (W + Gap), (rows - 1 - i / cols) * (H + Gap), W, H, pics[i]);
            sheet.Apply(); File.WriteAllBytes(file, sheet.EncodeToPNG()); Object.DestroyImmediate(sheet);
        }
        bool Finish()
        {
            if (ended) return true;
            ended = true; live.Remove(this);
            // the game's own speed back — unless the game changed it meanwhile (a hit-stop, a pause menu): then it stays the game's
            if (ourScale >= 0 && Mathf.Approximately(Time.timeScale, ourScale)) Time.timeScale = wasScale;
            if (ourScale >= 0) UnityEditor.SessionState.EraseString(ScaleKey);
            if (own) Object.DestroyImmediate(own);
            int n = tiles.Count;
            if (n > 0 && !close) { Write(path, tiles); Say($"film {name}: {n} frames over {seconds:0.#} s, left→right, top→bottom → {path}"); }
            else if (n > 0)
            {
                // what changed since the frame before: the share of the picture, and (diff) the change itself, 4× brighter
                var marks = new List<string>(); var changes = new List<Color32[]>(); int last = 0;
                for (int i = 0; i < n; i++)
                {
                    var c = diff ? new Color32[W * H] : null; int moved = 0, all = W * H;
                    for (int k = 0; k < all; k++)
                    {
                        Color32 p = tiles[i][k], q = tiles[Mathf.Max(i - 1, 0)][k];
                        int r = Mathf.Abs(p.r - q.r), g = Mathf.Abs(p.g - q.g), bl = Mathf.Abs(p.b - q.b);
                        if (r > 16 || g > 16 || bl > 16) moved++;
                        if (c != null) c[k] = new Color32((byte)Mathf.Min(255, r * 4), (byte)Mathf.Min(255, g * 4), (byte)Mathf.Min(255, bl * 4), 255);
                    }
                    changes.Add(c); if (moved > 0) last = i;
                    marks.Add($"{i + 1} {at[i] * 1000:0}ms" + (i > 0 ? $" {moved * 100f / all:0.#}%" : ""));
                }
                // a stall between two frames (often an effect's first use: shaders, loading): what happened in it was never drawn.
                // Real time: game time can't show it (Unity caps a frame's game time, and more so when the game runs slower)
                int stall = frames > 0 ? 0 : Enumerable.Range(1, n - 1).FirstOrDefault(i => real[i] - real[i - 1] > 0.1);
                // the still frames after the last change say nothing new: one of them is kept
                int shown = Mathf.Min(n, last + 2); string more = shown < n ? $"; nothing changes after frame {shown}: the {n - shown} after it left out" : "";
                tiles.RemoveRange(shown, n - shown); changes.RemoveRange(shown, n - shown); marks.RemoveRange(shown, n - shown);
                Write(path, tiles);
                if (diff) { var dp = path.Substring(0, path.Length - 4) + "-diff.png"; Write(dp, changes); more += $"; only what changed, 4× brighter (black = the same) → {dp}"; }
                Say($"film {name}: {n} {(frames > 0 ? "frames" : "frames, every game frame")} over {at[n - 1]:0.###} s of game time" + (slow > 1 ? $" at 1/{slow:0.#} speed" : "") +
                    (frames <= 0 && at[n - 1] < seconds * 0.9f ? $" (stopped at {Most} frames of the {seconds:0.##} s asked: pass frames: to spread them, or fewer seconds)" : "") +
                    (stall > 0 ? $" (the game stalled {(real[stall] - real[stall - 1]) * 1000:0} ms before frame {stall + 1}: what happened in it was not drawn — film it once more)" : "") +
                    $", framed on a box {side:0.##} m wide (size: sets it), left→right, top→bottom → {path}{more}\n  frame, its time, picture changed since the frame before: " + string.Join(", ", marks));
            }
            tiles.Clear();
            if (tile) Object.DestroyImmediate(tile);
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
    internal static void RaiseFrame() { try { FrameTick?.Invoke(); } catch (System.Exception e) { FlexLab.Live.FlexLog.LogException(e); } }
    static readonly Dictionary<System.Action, UnityEditor.EditorApplication.CallbackFunction> ticks = new();
    static void OnTick(System.Action a, bool on)
    {
        if (on) { UnityEditor.EditorApplication.CallbackFunction c = () => a(); ticks[a] = c; UnityEditor.EditorApplication.update += c; FrameTick += a; }
        else { if (ticks.Remove(a, out var c)) UnityEditor.EditorApplication.update -= c; FrameTick -= a; }
    }
    /// Press and release a key (hold for seconds): yield return Hot.Press("LeftShift"); — waits until it is released.
    /// Names as in the Input System: W, A, Space, LeftShift, E, G, Digit1, Escape, Tab…
    public static float Press(string key, float seconds = 0.1f)
    {
        int b = MouseButton(key);
        if (b >= 0) return Click(b, seconds);
        Did("Press " + key); In("Down", key); World.simKeys.Add(key); After(seconds, () => In("Up", key)); return seconds + 0.05f;
    }
    // "LeftMouse", "RightMouse", "MiddleMouse" (or Mouse0/1/2) in Press/Hold/Release are mouse buttons
    static int MouseButton(string key)
    {
        var n = (key ?? "").Replace(" ", "").ToLowerInvariant();
        return n is "leftmouse" or "mouse0" or "mouseleft" ? 0 : n is "rightmouse" or "mouse1" or "mouseright" ? 1 : n is "middlemouse" or "mouse2" or "mousemiddle" ? 2 : -1;
    }
    /// Hold a key down (until Hot.Release(key) or leaving Play): Hot.Hold("W"); yield return 1f; Hot.Release("W");
    public static void Hold(string key)
    {
        int b = MouseButton(key); Did("Hold " + key);
        if (b >= 0) { In("Button", b, true); World.simKeys.Add(b == 0 ? "mouse left" : b == 1 ? "mouse right" : "mouse middle"); return; }
        In("Down", key); World.simKeys.Add(key);
    }
    public static void Release(string key) { Did("Release " + key); int b = MouseButton(key); if (b >= 0) In("Button", b, false); else In("Up", key); }
    /// Hold a gamepad stick (each axis -1..1) until set back to 0 or the check ends: Hot.Stick("left", 0, 1); yield return 1f; Hot.Stick("left", 0, 0);
    /// Pad buttons go through Press/Hold/Release: Hot.Press("PadA"), Hot.Hold("PadRT") (A/B/X/Y, LB/RB/LT/RT, Start, Select, Up/Down/Left/Right, L3/R3).
    public static void Stick(string side, float x, float y) { Did($"Stick {side} ({x:0.##}, {y:0.##})"); In("Stick", side, new Vector2(x, y)); if (x != 0 || y != 0) World.simKeys.Add((side ?? "").Trim().ToLowerInvariant().StartsWith("r") ? "pad right stick moved" : "pad left stick moved"); }
    /// Move the mouse (turn the camera): Hot.Mouse(200, 0) — to the right.
    public static void Mouse(float dx, float dy) { Did($"Mouse ({dx:0}, {dy:0})"); In("Move", new Vector2(dx, dy)); }
    /// Cursor is "locked" as far as game code can tell (real locking doesn't work in batchmode or without focus): Hot.LockCursor(); …
    /// Hot.LockCursor(false) — undo it (also happens at the end of Play). The game can "release" it itself (Esc) — just like for a player.
    public static void LockCursor(bool locked = true) => FlexLab.Live.Hot.HotCursor.Lock(locked);
    /// Click (0 — left, 1 — right): yield return Hot.Click();
    public static float Click(int button = 0, float seconds = 0.1f) { Did("Click " + (button == 0 ? "left" : button == 1 ? "right" : "middle")); In("Button", button, true); World.simKeys.Add(button == 0 ? "mouse left" : button == 1 ? "mouse right" : "mouse middle"); After(seconds, () => In("Button", button, false)); return seconds + 0.05f; }

    // ── new network objects in Play (FishNet) ──
    /// Turn an object into a network "prefab" for everyone in the room (the object becomes a template and leaves the scene):
    /// var door = new GameObject("NetDoor"); door.AddComponent<FishNet.Object.NetworkObject>(); door.AddComponent<NetDoor>(); Hot.NetPrefab(door);
    public static void NetPrefab(GameObject template, string name = null) => FlexLab.Live.NetPrefabs.Make(template, name);
    /// Host: spawn an instance of a network prefab — everyone sees it: var d = Hot.NetSpawn("NetDoor", new Vector3(0, 0, 5));
    public static GameObject NetSpawn(string name, Vector3 position, Quaternion? rotation = null) => FlexLab.Live.NetPrefabs.Spawn(name, position, rotation ?? Quaternion.identity);
    /// Wait until everyone in the room has registered the template (the class code must reach them too): yield return Hot.NetReady("NetDoor");
    public static object NetReady(string name, float timeout = 20) => Until(() => FlexLab.Live.NetPrefabs.Ready(name), timeout, "network template '" + name + "' on everyone", fast: false);

    internal static readonly List<string> PendingShots = new();
    internal static readonly List<string> Shots = new();   // this check's screenshots: listed in its result

    /// Wait inside a check: yield return Hot.Seconds(2) (or just yield return 2f).
    public static float Seconds(float s) => s;

    /// Wait until the condition is true (no longer than timeout seconds): yield return Hot.Until(() => gun.Ammo < 30, 3);
    /// Afterwards Hot.Ok tells whether it came true. The result gets an "until: …" line.
    /// A wait of 5 s or more runs stepped by itself when that is safe (the result says how, or why not); fast: false keeps it at 1x,
    /// fast: true also steps a wait over 1.5 s. The timeout counts game time; the condition is read every frame.
    public static object Until(System.Func<bool> condition, float timeout = 5, string what = null, bool? fast = null) => new UntilWait { Cond = condition, Timeout = timeout, What = what, Fast = fast };
    /// Wait seconds of game time: yield return Hot.Wait(20) — stepped like Hot.Until when safe, its last second at the editor's own pace.
    public static object Wait(float seconds, bool? fast = null) => new SecondsWait { Seconds = seconds, Fast = fast };
    public static bool Ok { get; internal set; }
    /// New errors and exceptions the game logged since this check began (errors already seen before it are not counted):
    /// Hot.Expect("no errors while it fires", Hot.Errors == 0, $"{Hot.Errors}").
    public static int Errors => FlexLab.Live.Hot.ConsoleWatch.DuringErrors;

    /// Exactly n game frames, then the check goes on: yield return Hot.Step(5); the game keeps running (a paused game stays paused after them).
    public static object Step(int frames = 1) => new StepWait { Frames = System.Math.Max(1, frames) };
    public static void Pause() { FlexLab.Live.Hot.HotReload.OwnPause = true; UnityEditor.EditorApplication.isPaused = true; }
    public static void Resume() => UnityEditor.EditorApplication.isPaused = false;
    /// Game frame number (Time.frameCount).
    public static int Frame => Time.frameCount;

    static float? timeWas, captureWas;
    /// Game time runs x times faster for this check — for long waits (a flight, a timer, a walk across the level); set back when the
    /// check ends. Not for checks of frame-by-frame input feel.
    public static void Fast(float x = 4) { if (NoFast) return; if (timeWas == null) timeWas = Time.timeScale; Time.timeScale = x; }
    internal static bool NoFast;   // FlexLab reruns a check that failed under Fast at normal speed
    /// Every frame advances exactly dt game seconds, however slow the editor is — repeatable traces and before/after compares; set back
    /// when the check ends.
    public static void Fixed(float dt = 1 / 60f) { if (captureWas == null) captureWas = Time.captureDeltaTime; Time.captureDeltaTime = dt; }
    /// The speed Hot.Fast set for this check, or null (the result says a check ran fast).
    internal static float? FastNow => timeWas != null ? Time.timeScale : null;
    internal static void ResetTime()
    {
        WaitFastOff();
        if (timeWas is float t) { if (Application.isPlaying) Time.timeScale = t; timeWas = null; }
        if (captureWas is float c) { Time.captureDeltaTime = c; captureWas = null; }
        MaxDt = 0;
    }

    internal sealed class UntilWait { public System.Func<bool> Cond; public float Timeout; public string What; public bool? Fast; public int Line = -1; public string Text; public ProbeLeaf[] Leaves; }
    internal sealed class SecondsWait { public float Seconds; public bool? Fast; }

    // ── stepped waits: a long wait runs faster only in a way the game can't tell from a 20 fps player's machine ──
    // Every frame of the wait advances exactly `step` of game time (Time.captureDeltaTime, at most 50 ms and three physics steps) and
    // frames run back to back; Time.timeScale is never written, physics keeps its fixed step. The result proves it: the physics steps
    // that ran against game time ÷ fixedDeltaTime, and the largest frame step seen.
    static float? captureWaitWas; static int vsyncWas, rateWas; static double fastGame0, fastReal0; static float scale0; static int fixed0;
    internal static double FastGame, FastReal; internal static float FastStep; internal static int FixedSteps, FixedExpected; internal static float MaxDt;
    internal static string FastBroke, FastDeclined, FastScaleNote;
    internal static bool WaitFasting => captureWaitWas != null;
    // per script type: null when it doesn't read real time, else what it reads (a file is read once per Play)
    static readonly Dictionary<System.Type, string> realReads = new();
    [UnityEditor.InitializeOnLoadMethod] static void ForgetReaders() => UnityEditor.EditorApplication.playModeStateChanged += st => { if (st == UnityEditor.PlayModeStateChange.EnteredPlayMode) realReads.Clear(); };
    /// Can a long wait run stepped now? null when it can, else why not (the result says it).
    static string FastGuard(out float step)
    {
        step = Mathf.Min(0.05f, Time.maximumDeltaTime, 3 * Time.fixedDeltaTime);
        if (NoFast) return "rerun at normal speed";
        if (timeWas != null || captureWas != null) return "Hot.Fast or Hot.Fixed sets time for this check";
        if (Time.captureDeltaTime != 0) return "the game sets Time.captureDeltaTime itself";
        if (Time.timeScale == 0) return "the game is paused (timeScale 0)";
        if (FlexLab.Live.AgentVideo.On) return "a video is being recorded";
        foreach (var n in new[] { "FishNet.Managing.NetworkManager, FishNet.Runtime", "Mirror.NetworkManager, Mirror", "Unity.Netcode.NetworkManager, Unity.Netcode.Runtime" })
            if (System.Type.GetType(n) is System.Type nt && Object.FindFirstObjectByType(nt)) return "the game is networked (" + nt.FullName + "): its ticks and other players run in real time";
        // a live project script that reads real time would see the wait go by faster
        if (RealTimeReader() is string reader) return reader;
        double frameMs = World.RecentFrameMs();
        if (frameMs > step * 1000 / 1.3) return $"the editor is too slow for a safe speed-up ({frameMs:0} ms a frame; a stepped frame may carry at most {step * 1000:0} ms of game time)";
        return null;
    }
    static string RealTimeReader()
    {
        // unscaledTime / unscaledDeltaTime are real time under captureDeltaTime too (measured: 1.7 s of them in 19 s of stepped game time)
        var rx = new System.Text.RegularExpressions.Regex(@"WaitForSecondsRealtime|realtimeSinceStartup|unscaledTime|unscaledDeltaTime|Task\.Delay|dspTime|Stopwatch|DateTime\.(Utc)?Now");
        var stamp = new System.Text.RegularExpressions.Regex(@"ToString\(|ToBinary\(|[Ss]eed|Debug\.Log|Log(Warning|Error)?\(");
        var types = new HashSet<System.Type>();
        foreach (var mb in Object.FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
            if (mb && mb.isActiveAndEnabled) types.Add(mb.GetType());
        foreach (var t in types)
        {
            if (!realReads.TryGetValue(t, out var hit))
            {
                hit = null;
                try
                {
                    var mb = (MonoBehaviour)Object.FindFirstObjectByType(t);
                    var ms = mb ? UnityEditor.MonoScript.FromMonoBehaviour(mb) : null;
                    var path = ms ? UnityEditor.AssetDatabase.GetAssetPath(ms) : null;
                    // a time stamp, a seed or a log line isn't timing
                    if (!string.IsNullOrEmpty(path) && path.StartsWith("Assets/"))
                        foreach (var line in File.ReadLines(path))
                            if (rx.Match(line) is var m && m.Success && !stamp.IsMatch(line) && !line.TrimStart().StartsWith("//"))
                            { hit = $"{System.IO.Path.GetFileName(path)} reads real time ({m.Value})"; break; }
                }
                catch { }
                realReads[t] = hit;
            }
            if (hit != null) return hit;
        }
        return null;
    }
    internal static bool WaitFastOn()
    {
        if (captureWaitWas != null || !Application.isPlaying || UnityEditor.EditorApplication.isPaused) return false;
        var why = FastGuard(out var step);
        if (why != null) { FastDeclined ??= why; return false; }
        captureWaitWas = Time.captureDeltaTime; vsyncWas = QualitySettings.vSyncCount; rateWas = Application.targetFrameRate;
        Time.captureDeltaTime = step; QualitySettings.vSyncCount = 0; Application.targetFrameRate = -1; FastStep = step;
        fastGame0 = Time.timeAsDouble; fastReal0 = UnityEditor.EditorApplication.timeSinceStartup; scale0 = Time.timeScale; fixed0 = FixedSteps;
        return true;
    }
    internal static void WaitFastOff()
    {
        if (!(captureWaitWas is float c)) return;
        Time.captureDeltaTime = c; QualitySettings.vSyncCount = vsyncWas; Application.targetFrameRate = rateWas; captureWaitWas = null;
        FastReal += UnityEditor.EditorApplication.timeSinceStartup - fastReal0;
        if (!Application.isPlaying) return;
        double game = Time.timeAsDouble - fastGame0; FastGame += game;
        int steps = FixedSteps - fixed0, expected = (int)System.Math.Round(game / Time.fixedDeltaTime); FixedExpected += expected;
        if (System.Math.Abs(steps - expected) > 1 && FastBroke == null) FastBroke = $"{steps} physics steps for {game:0.0} s of game time, {expected} expected";
        if (MaxDt > FastStep * Mathf.Max(Time.timeScale, scale0) + 1e-4f && FastBroke == null) FastBroke = $"a frame stepped {MaxDt * 1000:0} ms of game time (at most {FastStep * 1000:0} allowed)";
        if (Time.timeScale != scale0) FastScaleNote = $"the game changed Time.timeScale {scale0:0.##} → {Time.timeScale:0.##} during a wait (left as the game set it)";
    }
    internal static void ResetFast() { FastGame = FastReal = 0; FixedSteps = FixedExpected = 0; MaxDt = 0; FastBroke = FastDeclined = FastScaleNote = null; }
    /// The header's line about the waits: stepped (with its proof), declined (why), or nothing.
    internal static string FastHeader()
    {
        if (FastBroke != null) return $" — stepped wait broke its proof ({FastBroke})";
        if (FastReal > 0) return $" — long waits ran stepped: {FastStep * 1000:0} ms of game time per frame (a {1 / FastStep:0} fps player's frame), {FastGame:0.0} s of game time in {FastReal:0.0} s; {FixedSteps} physics steps of {Time.fixedDeltaTime:0.###} s, as at 1x"
                                + (FastScaleNote != null ? "; " + FastScaleNote : "");
        return FastDeclined != null ? $" — waits ran at 1x: {FastDeclined}" : "";
    }


    /// FlexLab wraps a check's Hot.Until(() => a && b, …) in this by itself: a wait that fails says what it read (not for hand use).
    public static object Probe(object wait, int line, string text, params ProbeLeaf[] leaves)
    {
        if (wait is UntilWait u) { u.Line = line; u.Text = text; u.Leaves = leaves; }
        return wait;
    }
    /// The check's source line at its last yield (set by FlexLab): a stuck check says where it stood.
    public static int Line;
    /// One part of a wait's condition, read every frame while it waits: its last value, whether it was ever true, how near it came.
    public sealed class ProbeLeaf
    {
        public readonly string Text, NotRead; readonly System.Func<bool> ok; readonly System.Func<object> l, r;
        public ProbeLeaf(string text, System.Func<bool> ok, System.Func<object> l, System.Func<object> r, string notRead) { Text = text; this.ok = ok; this.l = l; this.r = r; NotRead = notRead; }
        string last, lastR, nearL; bool ever, threw; float firstTrue = -1, lastTrue = -1, nearT; double gap = double.MaxValue; int reads;
        internal void Read(float t)
        {
            if (NotRead != null || ok == null) return;
            try
            {
                bool v = ok(); reads++;
                if (v) { ever = true; if (firstTrue < 0) firstTrue = t; lastTrue = t; }
                object lv = l != null ? l() : v, rv = r?.Invoke();
                last = Show(lv); lastR = r != null ? Show(rv) : null; threw = false;
                if (Gap(lv, rv) is double d && d < gap) { gap = d; nearL = last; nearT = t; }
            }
            catch { threw = true; }
        }
        static string Show(object o) => o == null ? "null" : o is float f ? f.ToString("0.###") : o is double d ? d.ToString("0.###") : o is Vector3 v ? v.ToString("F2")
            : o is Object uo ? (uo ? uo.name : "null (destroyed)") : o is bool b ? (b ? "true" : "false") : o.ToString();
        static double? Gap(object a, object b)
        {
            if (a is Vector3 va && b is Vector3 vb) return (va - vb).magnitude;
            try { if (a is System.IConvertible && b is System.IConvertible && !(a is string) && !(b is string) && !(a is bool) && !(a is System.Enum)) return System.Math.Abs(System.Convert.ToDouble(a) - System.Convert.ToDouble(b)); } catch { }
            return null;
        }
        internal string Line()
        {
            if (NotRead != null) return $"{Text} — not read ({NotRead})";
            if (reads == 0) return $"{Text} — " + (threw ? "reading it threw every frame" : "not read (no frame ran)");
            var s = $"{Text} — last {last}{(lastR != null ? " vs " + lastR : "")}{(threw ? " (then reading it threw)" : "")}, ";
            s += ever ? $"true {firstTrue:0.00}s" + (lastTrue > firstTrue ? $"–{lastTrue:0.00}s" : "") : "never true";
            if (!ever && gap < double.MaxValue && lastR != null) s += $", nearest {nearL} at {nearT:0.00}s";
            return s;
        }
    }

    // what the check did, on its clock (a teleport, a key, a wait that ended): the `why:` block shows the steps before a failure
    internal static readonly List<(float t, int f, string s)> Steps = new();
    internal static void Did(string s) { if (!World.On) return; Steps.Add((World.T, World.F, s)); if (Steps.Count > 60) Steps.RemoveAt(0); }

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
        Did($"Place {go.name} → {pos:F1}");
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

    // ── what the world did while a check ran, apart from the check's own lines: read every game frame ──
    internal static class World
    {
        sealed class O { public Transform t; public string name; public int parent; public Vector3 p, lp; public float speed, at; public bool body; }
        static readonly Dictionary<int, O> objs = new();
        static readonly Dictionary<int, (Vector3 from, Vector3 to, float before, float speed, float t, int f)> cands = new();
        static readonly Dictionary<string, (int n, float a, float b, int fa, int fb)> made = new(), gone = new();
        static readonly List<(float t, string line)> events = new();
        static readonly HashSet<int> fell = new();
        static readonly Dictionary<string, float> down = new();
        static readonly List<(float a, float b, string key)> presses = new();
        static bool on; static float t0, last, floor, mouseA = -1, mouseB; static int f0, lastFrame; static Vector2 mouseSum;
        static string sel, tool;

        static string Base(string n) => System.Text.RegularExpressions.Regex.Replace(n.Replace("(Clone)", "").Trim(), @"\s*\(\d+\)$", "");
        static bool Hidden(Transform t) => (t.gameObject.hideFlags & (HideFlags.HideInHierarchy | HideFlags.DontSave)) != 0;
        static string At(float t, int f) => $"{t:0.00}s f{f - f0}";
        /// The check's clock: seconds and frames from its start ("" outside Play) — rows, console lines, waits and hitches share it.
        internal static bool On => on;
        internal static float T => on ? Time.time - t0 : 0;
        internal static int F => on ? Time.frameCount - f0 : 0;
        internal static string Stamp() => on ? At(Time.time - t0, Time.frameCount) : "";
        // the checker's own time and garbage (FlexLab's per-frame reading, the check's lines): kept out of the frame numbers
        static long ownTicks, ownTotal, ownBytes;
        internal static void Own(long ticks, long bytes) { ownTicks += ticks; ownTotal += ticks; ownBytes += bytes; }
        /// The checker's own cost per game frame of this check, ms.
        /// The checker's time in a usual frame of the check (the median after its first three frames: those carry the setup, the
        /// check's own first lines and the first full scan).
        internal static double CheckerMs
        {
            get
            {
                var own = frames.Skip(3).Select(x => (double)x.own).ToList();
                if (own.Count >= 5) return Median(own);
                return on || f0 > 0 ? ownTotal * 1000.0 / System.Diagnostics.Stopwatch.Frequency / System.Math.Max(1, Time.frameCount - f0) : 0;
            }
        }
        internal static double CheckerTotalS => ownTotal / (double)System.Diagnostics.Stopwatch.Frequency;
        static string SelName() => (UnityEditor.Selection.activeObject ? UnityEditor.Selection.activeObject.name : "none") + "|" + UnityEditor.Tools.current;

        internal static float Floor()
        {
            float y = float.MaxValue;
            foreach (var c in Object.FindObjectsByType<Collider>(FindObjectsSortMode.None))
                if (c.enabled && !c.isTrigger && !c.attachedRigidbody && !(c is CharacterController)) y = Mathf.Min(y, c.bounds.min.y);
            return y;
        }

        internal static void Begin()
        {
            objs.Clear(); cands.Clear(); simKeys.Clear(); jumps.Clear(); made.Clear(); gone.Clear(); events.Clear(); fell.Clear(); down.Clear(); presses.Clear();
            media.Clear(); played.Clear(); track.Clear(); slipped.Clear(); ownTicks = ownTotal = ownBytes = 0; Cost(true);
            mouseSum = Vector2.zero; mouseA = -1;
            on = UnityEditor.EditorApplication.isPlaying;
            if (!on) return;
            t0 = last = Time.time; f0 = lastFrame = Time.frameCount; floor = Floor();
            var s = SelName().Split('|'); sel = s[0]; tool = s[1];
            Watch();
            nextFull = 0; Scan(false); Media(false);
            foreach (var w in watch) if (w.t) track.Add(w.t.GetInstanceID());
        }

        /// A game frame: what changed since the last reading is the game's doing.
        /// Real ms per frame lately (the checker's own time included: it is real time the editor spends).
        internal static double RecentFrameMs()
        {
            var last = frames.Skip(System.Math.Max(0, frames.Count - 15)).Where(x => !x.fast).Select(x => (double)x.ms).ToList();
            return last.Count >= 5 ? Median(last) + CheckerMs : Time.unscaledDeltaTime * 1000;
        }
        internal static void Frame() { if (WaitFasting) MaxDt = Mathf.Max(MaxDt, Time.deltaTime); if (!on || Time.frameCount == lastFrame) return; lastFrame = Time.frameCount; Scan(true); Media(true); Input(); Selection(); Cost(false); last = Time.time; }
        /// Right after the check's own lines ran: what they changed is taken as the new state, not logged.
        /// (A sound, animation or effect they started is logged all the same: a check calling gun.Fire() wants to know it made its sound.)
        internal static void Absorb() { if (!on) return; int n = objs.Count; Scan(false); Media(true); if (objs.Count > n) { Physics.SyncTransforms(); floor = Floor(); } }   // a floor the check just made counts

        // ── lag while the check ran: real time per game frame (the checker's own time left out), hitches with what explains them ──
        static readonly string[] RecNames = { "GC Allocated In Frame", "BehaviourUpdate", "FixedBehaviourUpdate", "LateBehaviourUpdate", "Physics.Simulate", "Physics.Processing", "Camera.Render", "GC.Collect" };
        static readonly Dictionary<string, Unity.Profiling.ProfilerRecorder> recs = new();
        static void StartRecs()
        {
            if (recs.Count > 0) { foreach (var r in recs.Values) if (r.Valid && !r.IsRunning) r.Start(); return; }
            try
            {
                var hs = new List<Unity.Profiling.LowLevel.Unsafe.ProfilerRecorderHandle>();
                Unity.Profiling.LowLevel.Unsafe.ProfilerRecorderHandle.GetAvailable(hs);
                foreach (var h in hs)
                {
                    var name = Unity.Profiling.LowLevel.Unsafe.ProfilerRecorderHandle.GetDescription(h).Name;
                    if (!RecNames.Contains(name) || recs.ContainsKey(name)) continue;
                    var r = new Unity.Profiling.ProfilerRecorder(h, 1, Unity.Profiling.ProfilerRecorderOptions.Default); r.Start(); recs[name] = r;
                }
            }
            catch { }
        }
        static double Rec(string name, double scale) => recs.TryGetValue(name, out var r) && r.Valid ? r.LastValue / scale : 0;
        sealed class Fr { public int f; public float t, ms, own; public bool fast; public double scripts, phys, render, gcms, gcb; public bool read; }
        static readonly List<Fr> frames = new();
        static Fr pend;
        static double lastReal; static int costFrame;
        static (double ms, double scripts, double gc, int hitches)? lastCost;
        static readonly Dictionary<int, List<string>> frameEvents = new();   // what was made, destroyed or started in a frame
        static void Note(int f, string s) { if (!on) return; if (!frameEvents.TryGetValue(f, out var l)) frameEvents[f] = l = new List<string>(); if (l.Count < 3) l.Add(s); }
        static void Cost(bool begin)
        {
            try
            {
                if (begin)
                {
                    StartRecs(); frames.Clear(); frameEvents.Clear(); pend = null;
                    lastReal = Time.realtimeSinceStartupAsDouble; costFrame = Time.frameCount;
                    return;
                }
                // real time per game frame since the last reading, minus what the checker itself spent in it
                double rn = Time.realtimeSinceStartupAsDouble; int fr = Time.frameCount - costFrame;
                if (fr <= 0) return;
                double ms = System.Math.Max(0, ((rn - lastReal) * 1000 - ownTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency) / fr);
                double ownMs = ownTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / fr;
                long ownB = ownBytes; ownTicks = 0; ownBytes = 0; lastReal = rn; costFrame = Time.frameCount;
                // the profiler's counters are the last finished frame's: they belong to the frame read before this one
                if (pend != null && fr == 1)
                {
                    pend.scripts = (Rec("BehaviourUpdate", 1e6) + Rec("FixedBehaviourUpdate", 1e6) + Rec("LateBehaviourUpdate", 1e6));
                    pend.phys = Rec("Physics.Simulate", 1e6) + Rec("Physics.Processing", 1e6); pend.render = Rec("Camera.Render", 1e6); pend.gcms = Rec("GC.Collect", 1e6);
                    pend.gcb = System.Math.Max(0, Rec("GC Allocated In Frame", 1) - ownB); pend.read = true;
                }
                if (Time.timeScale <= 0 || frames.Count >= 20000) { pend = null; return; }
                pend = new Fr { f = Time.frameCount - f0, t = Time.time - t0, ms = (float)ms, own = (float)ownMs, fast = WaitFasting };
                frames.Add(pend);
            }
            catch { }
        }
        static double Median(List<double> v) { if (v.Count == 0) return 0; v.Sort(); return v[v.Count / 2]; }
        static double Pct(List<double> sorted, double p) => sorted.Count == 0 ? 0 : sorted[System.Math.Min(sorted.Count - 1, (int)(sorted.Count * p))];
        static string Kb(double b) => b < 1024 ? $"{b:0} B" : b < 1024 * 1024 ? $"{b / 1024:0.#} KB" : $"{b / 1048576:0.#} MB";
        sealed class Hitch { public Fr fr; public string cause; public bool game; }
        // the 1x frames after the first three (a check's first frames load and compile), hitches and their causes
        static (List<Fr> real, double usual, double p95, double worst, List<Hitch> hitches, List<Fr> gcSpikes, double gcMean, double scripts) Lag()
        {
            var real = frames.Skip(3).Where(x => !x.fast).ToList();
            var ms = real.Select(x => (double)x.ms).ToList(); var sorted = ms.OrderBy(x => x).ToList();
            double usual = Median(new List<double>(ms)), p95 = Pct(sorted, 0.95), worst = sorted.Count > 0 ? sorted[sorted.Count - 1] : 0;
            var readF = real.Where(x => x.read).ToList();
            double gcMean = readF.Count > 0 ? readF.Average(x => x.gcb) : 0, scripts = readF.Count > 0 ? readF.Average(x => x.scripts) : 0;
            double physMean = readF.Count > 0 ? readF.Average(x => x.phys) : 0, renderMean = readF.Count > 0 ? readF.Average(x => x.render) : 0;
            var hitches = new List<Hitch>();
            foreach (var x in real.Where(x => x.ms > 2.5 * usual && x.ms > usual + 20))
            {
                double excess = x.ms - usual;
                var parts = new List<(string s, double v)> { ("scripts' Update", x.scripts - scripts), ("physics", x.phys - physMean), ("rendering", x.render - renderMean), ("GC.Collect", x.gcms) };
                double explained = parts.Sum(p => System.Math.Max(0, p.v));
                var named = parts.Where(p => p.v > 0.1 * excess && p.v > 2).Select(p => $"{p.s} {p.v + (p.s == "scripts' Update" ? scripts : p.s == "physics" ? physMean : p.s == "rendering" ? renderMean : 0):0} ms").ToList();
                if (x.gcb > 256 * 1024) named.Add("GC " + Kb(x.gcb));
                bool game = x.read && explained >= 0.3 * excess;
                hitches.Add(new Hitch { fr = x, game = game, cause = game ? string.Join(", ", named) : "editor or other (the game's scripts, physics and rendering don't explain it)" });
            }
            var spikes = readF.Where(x => x.gcb > 20 * System.Math.Max(gcMean, 1) && x.gcb > 256 * 1024).ToList();
            return (real, usual, p95, worst, hitches, spikes, gcMean, scripts);
        }
        static string RowAfter(float t)
        {
            for (int i = 0; i < Checks.Count && i < CheckAt.Count; i++) if (CheckAt[i].on && CheckAt[i].t >= t - 0.001f) return $"before row \"{Checks[i].name}\"";
            return Checks.Count > 0 ? "after the last row" : "";
        }
        static IEnumerable<string> LagLines()
        {
            var (real, usual, p95, worst, hitches, spikes, gcMean, scripts) = Lag();
            if (real.Count < 5) yield break;
            var game = hitches.Where(h => h.game).ToList(); int editor = hitches.Count - game.Count;
            var fast = frames.Where(x => x.fast).Select(x => (double)x.ms).ToList();
            yield return $"lag: {real.Count} frames at 1x — usual {usual:0.0} ms, p95 {p95:0.0}, worst {worst:0} · {game.Count} hitch{(game.Count == 1 ? "" : "es")}"
                + (spikes.Count > 0 ? $" · {spikes.Count} GC spike{(spikes.Count == 1 ? "" : "s")}" : "")
                + $" · GC {Kb(gcMean)}/frame" + (spikes.Count > 0 ? $", worst {Kb(spikes.Max(x => x.gcb))}" : "") + $" · scripts' Update {scripts:0.00} ms"
                + (editor > 0 ? $" ({editor} editor spike{(editor == 1 ? "" : "s")} left out)" : "")
                + (fast.Count > 0 ? $"; {fast.Count} stepped frames, usual {Median(fast):0.0} ms" : "");
            foreach (var h in hitches.OrderByDescending(h => h.game).ThenByDescending(h => h.fr.ms).Take(3))
            {
                var ev = frameEvents.TryGetValue(h.fr.f, out var l) ? "; same frame: " + string.Join(", ", l) : "";
                var row = RowAfter(h.fr.t);
                yield return $"  hitch {h.fr.t:0.00}s f{h.fr.f}: {h.fr.ms:0} ms ({h.fr.ms / System.Math.Max(usual, 0.1):0}× usual) — {h.cause}{ev}{(row.Length > 0 ? "; " + row : "")}";
            }
            foreach (var x in spikes.Take(2))
                yield return $"  GC spike {x.t:0.00}s f{x.f}: {Kb(x.gcb)} allocated in one frame ({x.gcb / System.Math.Max(gcMean, 1):0}× the usual)" + (frameEvents.TryGetValue(x.f, out var l2) ? "; same frame: " + string.Join(", ", l2) : "");
            if (lastCost is var (pms, psc, pg, ph))
            {
                var more = new List<string>();
                if (scripts > psc * 1.5 && scripts - psc > 0.3) more.Add($"scripts' Update {psc:0.00} → {scripts:0.00} ms");
                if (gcMean > pg * 2 && gcMean - pg > 1024) more.Add($"GC {Kb(pg)} → {Kb(gcMean)}/frame");
                if (game.Count > ph) more.Add($"hitches {ph} → {game.Count}");
                if (more.Count > 0) yield return $"  up since the previous check: {string.Join(", ", more)} (what you changed in between is the first suspect)";
            }
            lastCost = (usual, scripts, gcMean, game.Count);
            LastLag = new LagStat { frames = real.Count, hitches = game.Count, usual = (float)usual, p95 = (float)p95, worst = (float)worst, gc = (float)gcMean, gcWorst = spikes.Count > 0 ? (float)spikes.Max(x => x.gcb) : 0 };
        }
        /// The lag of the check that ended last (for a saved check's header).
        internal static LagStat LastLag;
        internal static LagStat LagNow()
        {
            var (real, usual, p95, worst, hitches, spikes, gcMean, _) = Lag();
            return new LagStat { frames = real.Count, hitches = hitches.Count(h => h.game), usual = (float)usual, p95 = (float)p95, worst = (float)worst, gc = (float)gcMean, gcWorst = spikes.Count > 0 ? (float)spikes.Max(x => x.gcb) : 0 };
        }
        /// Game-side hitches within a second of a moment, for the `why:` block (null when none).
        internal static string HitchesNear(float t)
        {
            var near = Lag().hitches.Where(h => h.game && System.Math.Abs(h.fr.t - t) <= 1).Take(2).Select(h => $"{h.fr.ms:0} ms at {h.fr.t:0.00}s ({h.cause})").ToList();
            return near.Count > 0 ? string.Join("; ", near) : null;
        }

        // ── sounds, animations and effects the game started: what a check otherwise can't hear or see as numbers ──
        static readonly Dictionary<int, string> played = new();   // per AudioSource / Animator / root ParticleSystem: what it was doing at the last reading
        static readonly Dictionary<string, (int n, float a, float b, int fa, int fb)> media = new();
        static void Media(bool log)
        {
            float now = Time.time - t0; int f = Time.frameCount;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            try
            {
                foreach (var a in auds)
                {
                    if (!a) continue;
                    // state "clip@time": a new clip, or the same clip back at its start, is a new sound; a one-shot has no clip of its own
                    int id = a.GetInstanceID(); played.TryGetValue(id, out var was);
                    if (!(a.isActiveAndEnabled && a.isPlaying)) { played[id] = null; continue; }
                    var clip = a.clip ? a.clip.name : "(a one-shot)";
                    played[id] = clip + "@" + a.time.ToString(inv);
                    int at = was?.LastIndexOf('@') ?? -1;
                    bool started = at < 0 || was.Substring(0, at) != clip || a.time + 0.05f < float.Parse(was.Substring(at + 1), inv);
                    if (log && started) Count(media, $"sound {clip} on {PathOf(a.gameObject)}{(a.spatialBlend > 0.5f ? "" : " (2D)")}", now, f);
                }
                foreach (var an in anims)
                {
                    if (!an || !an.isActiveAndEnabled || !an.runtimeAnimatorController) continue;
                    var clips = an.GetCurrentAnimatorClipInfo(0);
                    var top = clips.Length == 0 ? null : clips.OrderByDescending(c => c.weight).First().clip;
                    var name = top ? top.name : "(no clip)";
                    int id = an.GetInstanceID(); bool had = played.TryGetValue(id, out var was);
                    played[id] = name;
                    if (log && had && was != name) Count(media, $"animation {PathOf(an.gameObject)}: {was} → {name}", now, f);
                }
                foreach (var ps in parts)
                {
                    if (!ps) continue;
                    if (ps.transform.parent && ps.transform.parent.GetComponentInParent<ParticleSystem>()) continue;   // a sub-emitter goes with its root
                    int id = ps.GetInstanceID(); played.TryGetValue(id, out var was);
                    var state = ps.isEmitting ? "on" : "off"; played[id] = state;
                    if (log && state == "on" && was != "on") Count(media, $"particles {PathOf(ps.gameObject)} started", now, f);
                }
            }
            catch { }
        }

        // a big scene (over 3,000 transforms) is read in slices: every object every 0.25 s (it finds what was made, destroyed or moved),
        // and every frame only what is tracked — bodies, the watched player and camera, what moved lately (at most 2,000)
        static readonly HashSet<int> track = new();
        static readonly Dictionary<int, (Vector3 from, Vector3 to, float t, int f)> slipped = new();   // moved between two full readings while untracked
        static double nextFull; static bool big, wasBig;
        static AudioSource[] auds = new AudioSource[0]; static Animator[] anims = new Animator[0]; static ParticleSystem[] parts = new ParticleSystem[0];
        static void Scan(bool log)
        {
            double rnow = Time.realtimeSinceStartupAsDouble;
            bool full = !log || !big || rnow >= nextFull;
            if (full) Full(log, rnow); else Tracked();
        }
        static void Full(bool log, double rnow)
        {
            nextFull = rnow + 0.25;
            float now = Time.time; int f = Time.frameCount;
            var all = Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            big = all.Length > 3000; wasBig |= big;
            auds = Object.FindObjectsByType<AudioSource>(FindObjectsSortMode.None).Take(300).ToArray();
            anims = Object.FindObjectsByType<Animator>(FindObjectsSortMode.None).Take(300).ToArray();
            parts = Object.FindObjectsByType<ParticleSystem>(FindObjectsSortMode.None).Take(300).ToArray();
            var seen = new HashSet<int>(); var fresh = new List<O>(); var freshIds = new HashSet<int>(); var newCands = new List<int>();
            if (big) foreach (var id in slipped.Keys.ToList())
                {   // moved while untracked: still again now — it jumped somewhere within those 0.25 s
                    var sl = slipped[id]; slipped.Remove(id);
                    if (log && objs.TryGetValue(id, out var so) && so.t && (so.t.position - sl.to).magnitude < 0.05f)
                        jumps.Add((sl.t, sl.f, PathOf(so.t.gameObject), $"{sl.from:F1} → {sl.to:F1} ({(sl.to - sl.from).magnitude:0.#} m) within 0.25 s"));
                }
            foreach (var t in all)
            {
                if (Hidden(t)) continue;
                int id = t.GetInstanceID(); seen.Add(id);
                var p = t.position;
                if (!objs.TryGetValue(id, out var o))
                {
                    o = new O { t = t, name = t.name, parent = t.parent ? t.parent.GetInstanceID() : 0, p = p, lp = t.localPosition, at = now,
                                body = t.TryGetComponent<CharacterController>(out _) || t.TryGetComponent<Rigidbody>(out var rb) && !rb.isKinematic };
                    objs[id] = o; fresh.Add(o); freshIds.Add(id);
                    if (big && o.body && track.Count < 2000) track.Add(id);
                    continue;
                }
                if (big && log && !track.Contains(id))
                {   // untracked: compared with the previous full reading only
                    float d = (p - o.p).magnitude;
                    if (d > 0.01f && track.Count < 2000) { track.Add(id); if (d > 0.75f && !(t is RectTransform)) slipped[id] = (o.p, p, now - t0, f); }
                    o.p = p; o.lp = t.localPosition; o.at = now;
                    continue;
                }
                Read(o, t, log, now, f, newCands);
            }
            Parents(newCands);
            var lost = objs.Keys.Where(k => !seen.Contains(k)).ToList();
            var lostSet = new HashSet<int>(lost);
            foreach (var k in lost) { var o = objs[k]; objs.Remove(k); cands.Remove(k); track.Remove(k); if (log && !lostSet.Contains(o.parent)) Count(gone, Base(o.name), now - t0, f); }
            if (log) foreach (var o in fresh) if (!freshIds.Contains(o.parent)) Count(made, Base(o.name), now - t0, f);
            // what stood still since the last full reading leaves the per-frame set (bodies and the watched stay)
            if (big) track.RemoveWhere(id => !objs.TryGetValue(id, out var o) || !o.body && o.speed < 0.01f && !cands.ContainsKey(id) && !watch.Any(w => w.t && w.t.GetInstanceID() == id));
        }
        static void Tracked()
        {
            float now = Time.time; int f = Time.frameCount; var newCands = new List<int>();
            foreach (var id in track) if (objs.TryGetValue(id, out var o) && o.t) Read(o, o.t, true, now, f, newCands);
            Parents(newCands);
        }
        static void Read(O o, Transform t, bool log, float now, int f, List<int> newCands)
        {
            int id = t.GetInstanceID(); var p = t.position;
            float dt = Mathf.Max(now - o.at, 1e-4f);
            if (log && !(t is RectTransform))   // UI moves in pixels: no jumps there
            {
                // its own move: a child carried or swung by its parent (a turning player's gun) didn't move by itself
                var lp = t.localPosition;
                float d = t.parent ? t.parent.TransformVector(lp - o.lp).magnitude : (p - o.p).magnitude, sp = d / dt;
                if (cands.TryGetValue(id, out var c)) { cands.Remove(id); if (sp < c.speed / 3) Jumped(o, c, sp); }   // slow again after it: a jump
                else if (d > 0.5f && sp > 3 * Mathf.Max(o.speed, 1)) { cands[id] = (o.p, p, o.speed, sp, now - t0, f); newCands.Add(id); }
                o.speed = sp;
                if (o.body && p.y < floor - 2 && fell.Add(id))
                    events.Add((now - t0, $"{At(now - t0, f)} {PathOf(t.gameObject)} left every floor: y {p.y:0.#} (lowest floor y {floor:0.#})"));
            }
            o.p = p; o.lp = t.localPosition; o.at = now;
        }
        // a child that moved with its parent is not a jump of its own
        static void Parents(List<int> newCands)
        {
            foreach (var id in newCands) for (var a = objs[id].t.parent; a; a = a.parent) if (newCands.Contains(a.GetInstanceID())) { cands.Remove(id); break; }
        }

        static void Count(Dictionary<string, (int n, float a, float b, int fa, int fb)> d, string name, float t, int f)
        {
            d[name] = d.TryGetValue(name, out var v) ? (v.n + 1, v.a, t, v.fa, f) : (1, t, t, f, f);
            Note(f - f0, d == made ? "+" + name : d == gone ? "−" + name : name);
        }

        static readonly List<(float t, int f, string who, string what)> jumps = new();
        static void Jumped(O o, (Vector3 from, Vector3 to, float before, float speed, float t, int f) c, float after)
            => jumps.Add((c.t, c.f, o.t ? PathOf(o.t.gameObject) : o.name, $"{c.from:F1} → {c.to:F1} ({(c.to - c.from).magnitude:0.#} m in one frame), speed before {c.before:0.#} m/s, after {after:0.#} m/s"));

        // input the game saw (Input System): keys and mouse buttons held, mouse movement; * = sent by Hot.Press/Hold/Walk
        static System.Type kbT, mouseT; static System.Reflection.PropertyInfo pressedP, codeP;
        static void Input()
        {
            kbT ??= System.Type.GetType("UnityEngine.InputSystem.Keyboard, Unity.InputSystem");
            mouseT ??= System.Type.GetType("UnityEngine.InputSystem.Mouse, Unity.InputSystem");
            if (kbT == null) return;
            float now = Time.time - t0;
            var pressed = new HashSet<string>();
            try
            {
                var kb = kbT.GetProperty("current")?.GetValue(null);
                if (kb != null && kbT.GetProperty("allKeys").GetValue(kb) is System.Collections.IEnumerable keys)
                    foreach (var k in keys)
                    {
                        if (k == null) continue;
                        pressedP ??= k.GetType().GetProperty("isPressed"); codeP ??= k.GetType().GetProperty("keyCode");
                        if ((bool)pressedP.GetValue(k)) pressed.Add(codeP.GetValue(k).ToString());
                    }
                var m = mouseT?.GetProperty("current")?.GetValue(null);
                if (m != null)
                {
                    foreach (var (b, n) in new[] { ("leftButton", "mouse left"), ("rightButton", "mouse right"), ("middleButton", "mouse middle") })
                    { var c = mouseT.GetProperty(b).GetValue(m); if ((bool)c.GetType().GetProperty("isPressed").GetValue(c)) pressed.Add(n); }
                    var dc = mouseT.GetProperty("delta").GetValue(m);
                    var dv = (Vector2)dc.GetType().GetMethod("ReadValue", System.Type.EmptyTypes).Invoke(dc, null);
                    if (dv != Vector2.zero) { mouseSum += dv; if (mouseA < 0) mouseA = now; mouseB = now; }
                }
            }
            catch { return; }
            foreach (var k in pressed) if (!down.ContainsKey(k)) down[k] = now;
            foreach (var k in down.Keys.Where(k => !pressed.Contains(k)).ToList()) { presses.Add((down[k], now, k)); down.Remove(k); }
        }

        static void Selection()
        {
            var s = SelName().Split('|');
            float now = Time.time - t0;
            if (s[0] != sel) { events.Add((now, $"{At(now, Time.frameCount)} selection → {s[0]}")); sel = s[0]; }
            if (s[1] != tool) { events.Add((now, $"{At(now, Time.frameCount)} editor tool → {s[1]}")); tool = s[1]; }
        }

        /// The log for the result: about 10 lines, by time.
        static readonly HashSet<string> usual = new();   // objects that jumped in an earlier check of this Play
        internal static string End()
        {
            if (!on) return "";
            on = false; bool bigScene = wasBig; wasBig = false;
            int frames = Time.frameCount - f0;
            if (frames == 0) return "";
            float end = Time.time - t0;
            foreach (var kv in down) presses.Add((kv.Value, -1, kv.Key));   // held to the end
            var lines = new List<(float t, string s)>(events);
            string Span((int n, float a, float b, int fa, int fb) v) => v.n == 1 ? At(v.a, v.fa) : $"{v.a:0.00}–{v.b:0.00}s f{v.fa - f0}–{v.fb - f0}";
            int usualN = 0;
            foreach (var g in jumps.GroupBy(j => j.who))
            {
                if (usual.Contains(g.Key)) { usualN++; continue; }   // jumps every check (escalator steps, footstep sounds): said once
                usual.Add(g.Key);   // the same object jumping again and again (a sound source moved to each footstep): one line
                var js = g.ToList(); var l = js[js.Count - 1];
                lines.Add((js[0].t, js.Count == 1 ? $"{At(l.t, l.f)} {g.Key} jumped {l.what}"
                                                  : $"{js[0].t:0.00}–{l.t:0.00}s {g.Key} jumped {js.Count}×, the last at {At(l.t, l.f)}: {l.what}"));
            }
            string Late = bigScene ? "~" : "";   // read every 0.25 s on a big scene
            foreach (var kv in made) lines.Add((kv.Value.a, $"{Late}{Span(kv.Value)} +{kv.Value.n} {kv.Key}"));
            foreach (var kv in gone) lines.Add((kv.Value.a, $"{Late}{Span(kv.Value)} −{kv.Value.n} {kv.Key} (destroyed)"));
            foreach (var kv in media) lines.Add((kv.Value.a, $"{Span(kv.Value)} {kv.Key}{(kv.Value.n > 1 ? $" ×{kv.Value.n}" : "")}"));
            var sim = new HashSet<string>(HeldBySim());
            var ins = presses.OrderBy(p => p.a).Select(p => $"{p.key}{(sim.Contains(p.key) ? "*" : "")} {p.a:0.00}–{(p.b < 0 ? "end" : p.b.ToString("0.00") + "s")}").ToList();
            if (mouseA >= 0) ins.Add($"mouse moved Δ({mouseSum.x:0}, {mouseSum.y:0}) {mouseA:0.00}–{mouseB:0.00}s");
            if (ins.Count > 0) lines.Add((presses.Count > 0 ? presses.Min(p => p.a) : mouseA, "input the game got: " + string.Join(", ", ins.Take(8)) + (ins.Count > 8 ? $", +{ins.Count - 8} more" : "") + (sim.Count > 0 ? " (* also sent by FlexLab)" : "")));
            if (usualN > 0) lines.Add((0, $"{usualN} object{(usualN == 1 ? "" : "s")} jumped as in earlier checks (left out)"));
            var lag = LagLines().ToList();
            if (lines.Count == 0) return $"world during the check ({frames} frames): nothing made or destroyed, no jumps, no falls, no input, no sound, animation or particles started\n"
                                        + string.Concat(lag.Select(l => "  " + l + "\n"));
            var sorted = lines.OrderBy(l => l.t).Select(l => l.s).ToList();
            var sb = new System.Text.StringBuilder($"world during the check ({frames} frames; changes the check's own lines made are left out; s/f from its start):\n");
            foreach (var l in sorted.Take(10)) sb.AppendLine("  " + l);
            if (sorted.Count > 10) sb.AppendLine($"  +{sorted.Count - 10} more");
            foreach (var h in InputHints()) sb.AppendLine("  " + h);
            foreach (var l in lag) sb.AppendLine("  " + l);
            return sb.ToString();
        }

        // what came of the input FlexLab sent: the game's input actions bound to each key, and whether anything visibly reacted
        static readonly List<(Transform t, Vector3 p, Quaternion r)> watch = new();
        internal static IEnumerable<string> InputHints()
        {
            if (simKeys.Count == 0) yield break;
            var hi = System.AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("FlexLab.Live.HotInput", false)).FirstOrDefault(t => t != null);
            var names = simKeys.ToList(); var dev = HeldBySim().ToList();
            for (int i = 0; i < names.Count; i++)
            {
                string said = "";
                try { said = (string)hi?.GetMethod("ActionsFor")?.Invoke(null, new object[] { names[i] }) ?? ""; } catch { }
                var held = presses.Where(p => p.key == dev[i]).Sum(p => (p.b < 0 ? Time.time - t0 : p.b) - p.a);
                if (said.Length > 0) yield return $"sent {names[i]} (held {held:0.0} s in all): {said}";
            }
            bool moved = watch.Any(w => w.t && ((w.t.position - w.p).magnitude > 0.05f || Quaternion.Angle(w.t.rotation, w.r) > 1));
            if (!moved && made.Count == 0 && gone.Count == 0 && jumps.Count == 0)
                yield return $"nothing visible followed the input ({string.Join(", ", names)}): no player, body or camera moved or turned (> 5 cm / 1°), nothing was made or destroyed";
        }
        static void Watch()
        {
            watch.Clear();
            var ts = Object.FindObjectsByType<CharacterController>(FindObjectsSortMode.None).Select(c => c.transform)
                .Concat(Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None).Where(r => !r.isKinematic).Take(200).Select(r => r.transform));
            if (Camera.main) ts = ts.Append(Camera.main.transform);
            foreach (var t in ts.Distinct()) watch.Add((t, t.position, t.rotation));
            try { System.AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("FlexLab.Live.HotInput", false)).FirstOrDefault(t => t != null)?.GetMethod("ResetActions")?.Invoke(null, null); } catch { }
        }
        // keys FlexLab itself pressed during the check (they're released by now; the key names it used)
        internal static readonly HashSet<string> simKeys = new();
        static IEnumerable<string> HeldBySim() => simKeys.Select(k => { if (k.StartsWith("mouse ") || k.StartsWith("pad", System.StringComparison.OrdinalIgnoreCase)) return k; try { var t = System.Type.GetType("UnityEngine.InputSystem.Key, Unity.InputSystem"); return t != null ? System.Enum.Parse(t, k.Length == 1 && char.IsDigit(k[0]) ? "Digit" + k : k, true).ToString() : k; } catch { return k; } });
    }

    // ── savepoint: put the scene back to a saved moment (positions, parents, active flags, Rigidbody velocities, which objects exist,
    //    the runtime state of the game's own scripts) ──
    sealed class Saved { public string name; public Transform t, parent; public bool hadParent, active; public Vector3 lp, ls, v, av; public Quaternion lr; public Rigidbody rb; public List<Vals> vals; }
    // a script's runtime state: the simple fields the Inspector doesn't hold (health left, ammo, timers, flags, what it holds) and its enabled flag
    sealed class Vals { public MonoBehaviour mb; public bool enabled; public System.Reflection.FieldInfo[] fields; public object[] was; }
    static readonly Dictionary<System.Type, System.Reflection.FieldInfo[]> stateFields = new();
    static readonly List<MonoBehaviour> scriptsBuf = new();
    static bool GameCode(System.Type t)
    {
        if (t.Assembly.IsDynamic) return false;
        var a = t.Assembly.GetName().Name;
        if (a.StartsWith("FlexLabHot")) return true;   // code made or changed in this Play: the mechanic being tested
        return !(a.StartsWith("Unity") || a.StartsWith("FlexLab") || a.StartsWith("com.") || a.StartsWith("FishNet") || a.StartsWith("Mirror") || a.StartsWith("__")
                 || a.StartsWith("System") || a.StartsWith("Mono.") || a == "mscorlib" || a == "netstandard");
    }
    static System.Reflection.FieldInfo[] StateFields(System.Type type)
    {
        if (stateFields.TryGetValue(type, out var known)) return known;
        var list = new List<System.Reflection.FieldInfo>();
        const System.Reflection.BindingFlags own = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
        for (var ty = type; ty != null && ty != typeof(MonoBehaviour) && GameCode(ty); ty = ty.BaseType)
            foreach (var f in ty.GetFields(own))
            {
                if (f.IsLiteral || f.IsInitOnly) continue;
                // (what the Inspector holds goes back too — `public int hp` is where most games keep it — except a value the
                // person changed in the Inspector since the savepoint: that is theirs, see HotTweaks.Touched)
                var ft = f.FieldType;
                if (ft.IsPrimitive || ft.IsEnum || ft == typeof(string) || ft == typeof(Vector2) || ft == typeof(Vector3) || ft == typeof(Vector4) || ft == typeof(Quaternion)
                    || ft == typeof(Color) || ft == typeof(Vector2Int) || ft == typeof(Vector3Int) || typeof(Object).IsAssignableFrom(ft)) list.Add(f);
            }
        return stateFields[type] = list.ToArray();
    }
    static List<Saved> save; static HashSet<int> saveIds; static string saveAt;
    internal static bool HasSave => save != null;
    // objects made since the savepoint that a list of the game's own code still holds (a sound or effect pool filled on first use) stay:
    // destroyed, they would leave dead entries there and the game's next sound or effect would throw
    static readonly Dictionary<System.Type, System.Reflection.FieldInfo[]> listFields = new();
    static System.Reflection.FieldInfo[] staticLists;
    static bool HoldsObjects(System.Type ft)
    {
        if (ft == typeof(string)) return false;
        if (ft.IsArray) return typeof(Object).IsAssignableFrom(ft.GetElementType());
        return ft.IsGenericType && typeof(System.Collections.IEnumerable).IsAssignableFrom(ft) && ft.GetGenericArguments().Any(a => typeof(Object).IsAssignableFrom(a));
    }
    static System.Reflection.FieldInfo[] ListFields(System.Type type)
    {
        if (listFields.TryGetValue(type, out var known)) return known;
        var list = new List<System.Reflection.FieldInfo>();
        for (var ty = type; ty != null && ty != typeof(MonoBehaviour) && GameCode(ty); ty = ty.BaseType)
            foreach (var f in ty.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)) if (HoldsObjects(f.FieldType)) list.Add(f);
        return listFields[type] = list.ToArray();
    }
    static System.Reflection.FieldInfo[] StaticLists()
    {
        if (staticLists != null) return staticLists;
        var list = new List<System.Reflection.FieldInfo>();
        foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                if (asm.IsDynamic || !asm.Location.Replace('\\', '/').Contains("Library/ScriptAssemblies")) continue;
                foreach (var ty in asm.GetTypes())
                {
                    if (!GameCode(ty) || ty.IsGenericTypeDefinition) continue;
                    foreach (var f in ty.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)) if (!f.IsLiteral && HoldsObjects(f.FieldType)) list.Add(f);
                }
            }
            catch { }
        }
        return staticLists = list.ToArray();
    }
    static List<Transform> Pooled(List<Transform> made)
    {
        // only objects without the game's own scripts: a mine, an enemy or a pickup made by a check goes, whoever lists it
        var plain = made.Where(t => t && !t.GetComponentsInChildren<MonoBehaviour>(true).Any(m => m && GameCode(m.GetType()))).ToList();
        if (plain.Count == 0) return plain;
        var held = new HashSet<int>();
        void Note(object v)
        {
            if (!(v is Object o) || !o) return;
            var go = o as GameObject ?? (o as Component)?.gameObject;
            if (go) held.Add(go.GetInstanceID());
        }
        void Walk(object v)
        {
            int n = 0;
            if (v is System.Collections.IDictionary d) { foreach (System.Collections.DictionaryEntry e in d) { Note(e.Key); Note(e.Value); if (++n > 5000) break; } }
            else if (v is System.Collections.IEnumerable en) foreach (var x in en) { Note(x); if (++n > 5000) break; }
        }
        foreach (var f in StaticLists()) { try { Walk(f.GetValue(null)); } catch { } }
        foreach (var mb in Object.FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (!mb || !saveIds.Contains(mb.transform.GetInstanceID())) continue;   // held by something that was here at the savepoint
            foreach (var f in ListFields(mb.GetType())) { try { Walk(f.GetValue(mb)); } catch { } }
        }
        return plain.Where(t => t.GetComponentsInChildren<Transform>(true).Any(c => held.Contains(c.gameObject.GetInstanceID()))).ToList();
    }
    // a second savepoint beside Play's own: a fresh check in a Play another agent uses puts the game back afterwards as it was before
    internal static object SaveAside() { var keep = (save, saveIds, saveAt); SaveCore(); var aside = (save, saveIds, saveAt); (save, saveIds, saveAt) = keep; return aside; }
    internal static string RestoreAside(object aside)
    {
        var keep = (save, saveIds, saveAt);
        (save, saveIds, saveAt) = ((List<Saved>, HashSet<int>, string))aside;
        try { return RestoreCore(); } finally { (save, saveIds, saveAt) = keep; }
    }
    /// Save the scene's state now: every object's transform, parent and active flag, Rigidbody velocities, which objects exist, and the runtime
    /// state of the game's own scripts (their simple fields the Inspector doesn't hold: health left, ammo, timers, flags).
    /// Hot.Restore() (or run with fresh:true) puts that back and destroys objects made since. Kept until Play ends.
    public static string Save() { var r = SaveCore(); Say(r); return r; }
    static float saveScale = 1;
    internal static string SaveCore()
    {
        FlexLab.Live.Hot.HotTweaks.Touched.Clear(); saveScale = Time.timeScale;
        save = new List<Saved>(); saveIds = new HashSet<int>();
        foreach (var t in Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if ((t.gameObject.hideFlags & (HideFlags.HideInHierarchy | HideFlags.DontSave)) != 0) continue;
            var s = new Saved { name = t.name, t = t, parent = t.parent, hadParent = t.parent, active = t.gameObject.activeSelf, lp = t.localPosition, lr = t.localRotation, ls = t.localScale };
            if (t.TryGetComponent<Rigidbody>(out var rb) && !rb.isKinematic) { s.rb = rb; s.v = rb.linearVelocity; s.av = rb.angularVelocity; }
            t.GetComponents(scriptsBuf);
            foreach (var mb in scriptsBuf)
            {
                if (!mb || !GameCode(mb.GetType())) continue;
                var fs = StateFields(mb.GetType());
                var val = new Vals { mb = mb, enabled = mb.enabled, fields = fs, was = new object[fs.Length] };
                for (int i = 0; i < fs.Length; i++) val.was[i] = fs[i].GetValue(mb);
                (s.vals ??= new List<Vals>()).Add(val);
            }
            save.Add(s); saveIds.Add(t.GetInstanceID());
        }
        saveAt = $"{System.DateTime.Now:HH:mm:ss} (Play time {Time.time:0.0} s)";
        return $"savepoint {saveAt}: {save.Count} objects (transform, parent, active flag), {save.Count(s => s.rb)} Rigidbody velocities, the state of {save.Sum(s => s.vals?.Count ?? 0)} of the game's scripts";
    }
    /// Put the scene back to the last Hot.Save(): returns (and adds to the result) exactly what was put back and what was not.
    public static string Restore() { var r = RestoreCore(); Say(r); return r; }
    internal static string RestoreCore()
    {
        if (save == null) return "Hot.Restore: no savepoint in this Play (Hot.Save() takes one)";
        static string Names(IEnumerable<string> names) { var g = names.GroupBy(n => System.Text.RegularExpressions.Regex.Replace(n.Replace("(Clone)", "").Trim(), @"\s*\(\d+\)$", "")).Select(x => x.Count() > 1 ? $"{x.Key} ×{x.Count()}" : x.Key).ToList(); return string.Join(", ", g.Take(6)) + (g.Count > 6 ? $", +{g.Count - 6} more" : ""); }
        var newRoots = Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None)
            .Where(t => t && (t.gameObject.hideFlags & (HideFlags.HideInHierarchy | HideFlags.DontSave)) == 0 && !saveIds.Contains(t.GetInstanceID())
                        && (!t.parent || saveIds.Contains(t.parent.GetInstanceID()))).ToList();
        // made since in DontDestroyOnLoad: the game's own lazily made managers — destroying them would break the statics that hold them
        var ddol = newRoots.Where(t => t.gameObject.scene.name == "DontDestroyOnLoad").ToList();
        var pooled = Pooled(newRoots.Except(ddol).ToList());
        var pooledNames = pooled.Select(t => t.name).ToList();
        var destroyed = newRoots.Except(ddol).Except(pooled).Select(t => t.name).ToList();
        foreach (var t in newRoots.Except(ddol).Except(pooled)) if (t) Object.DestroyImmediate(t.gameObject);
        int moved = 0, vel = 0, act = 0, par = 0; var movedNames = new List<string>(); var movedSet = new HashSet<Transform>(); var missing = new List<string>();
        foreach (var s in save)
        {
            if (!s.t) continue;
            if (s.t.parent != s.parent && (!s.hadParent || s.parent)) { s.t.SetParent(s.parent, false); par++; }
            if (s.t.gameObject.activeSelf != s.active) { s.t.gameObject.SetActive(s.active); act++; }
        }
        foreach (var s in save)
        {
            if (!s.t) continue;
            var t = s.t;
            // UI (RectTransform) is laid out by the game: only its active flag and existence are put back
            if (!(t is RectTransform) && ((t.localPosition - s.lp).sqrMagnitude > 1e-6f || Quaternion.Angle(t.localRotation, s.lr) > 0.05f || (t.localScale - s.ls).sqrMagnitude > 1e-6f))
            {
                var cc = t.GetComponent<CharacterController>(); bool ccOn = cc && cc.enabled;
                if (ccOn) cc.enabled = false;
                t.localPosition = s.lp; t.localRotation = s.lr; t.localScale = s.ls;
                if (ccOn) cc.enabled = true;
                moved++;
                // named once per moved subtree (walking up, not a scan of every saved object per moved one: characters' bones made that seconds)
                bool under = false; for (var up = t.parent; up && !under; up = up.parent) under = movedSet.Contains(up);
                movedSet.Add(t); if (!under) movedNames.Add(t.name);
            }
            if (s.rb && !s.rb.isKinematic && (s.rb.linearVelocity != s.v || s.rb.angularVelocity != s.av))
            { s.rb.position = t.position; s.rb.rotation = t.rotation; s.rb.linearVelocity = s.v; s.rb.angularVelocity = s.av; vel++; }
        }
        foreach (var s in save) if (!s.t) missing.Add(s.name);
        int vals = 0; var valNames = new List<string>();
        foreach (var s in save)
        {
            if (s.vals == null) continue;
            foreach (var val in s.vals)
            {
                if (!val.mb) continue;
                for (int i = 0; i < val.fields.Length; i++)
                {
                    var was = val.was[i];
                    if (was is Object gone && !gone) continue;   // it pointed at an object destroyed since
                    var now = val.fields[i].GetValue(val.mb);
                    if (was is Object || now is Object ? ReferenceEquals(now, was) : Equals(now, was)) continue;
                    if (FlexLab.Live.Hot.HotTweaks.Touched.Contains((val.mb.GetInstanceID(), val.fields[i].Name))) continue;   // tuned by the person in the Inspector
                    val.fields[i].SetValue(val.mb, was); vals++;
                    var fn = val.fields[i].Name; if (fn.StartsWith("<") && fn.IndexOf('>') > 1) fn = fn.Substring(1, fn.IndexOf('>') - 1);
                    valNames.Add(val.mb.GetType().Name + "." + fn);
                }
                if (val.mb.enabled != val.enabled) { val.mb.enabled = val.enabled; vals++; valNames.Add(val.mb.GetType().Name + ".enabled"); }
            }
        }
        // a pause menu a check opened (timeScale 0) would freeze the next check's waits
        bool scaled = !Mathf.Approximately(Time.timeScale, saveScale); if (scaled) Time.timeScale = saveScale;
        Physics.SyncTransforms();
        placed.Clear();   // what Hot.Place moved is now at the savepoint's places
        var sb = new System.Text.StringBuilder($"restored the savepoint of {saveAt}: {moved} of {save.Count} transforms put back");
        if (movedNames.Count > 0) sb.Append($" ({Names(movedNames)})");
        sb.Append($", {vel} Rigidbody velocities, {act} active flags" + (par > 0 ? $", {par} parents" : ""));
        if (vals > 0) sb.Append($", {vals} values of the game's scripts ({Names(valNames)})");
        sb.Append(destroyed.Count > 0 ? $"; destroyed {destroyed.Count} objects made since ({Names(destroyed)})" : "; no objects made since");
        if (missing.Count > 0) sb.Append($"; {missing.Count} saved objects were destroyed since and are not brought back ({Names(missing)})");
        if (pooledNames.Count > 0) sb.Append($"; left {pooledNames.Count} objects made since that the game's own lists hold ({Names(pooledNames)})");
        if (ddol.Count > 0) sb.Append($"; left {ddol.Count} new DontDestroyOnLoad objects ({Names(ddol.Select(t => t.name))})");
        if (scaled) sb.Append($", Time.timeScale back to {saveScale:0.##}");
        sb.Append(". Not restored: static fields, running coroutines and Invokes, lists inside components, components added since, animator state, Time.time");
        return sb.ToString();
    }

    // ── values kept from one check to the next (until Play ends): Hot.Set("start", p.position); … later: Hot.Var<Vector3>("start") ──
    static readonly Dictionary<string, object> vars = new();
    internal static readonly List<string> VarsSet = new();
    /// A value an earlier check kept with Hot.Set (or `fallback`). Numbers convert (an int kept is read as a float).
    public static T Var<T>(string name, T fallback = default)
    {
        if (!vars.TryGetValue(name, out var v)) return fallback;
        if (v is T t) return t;
        try { return (T)System.Convert.ChangeType(v, typeof(T)); } catch { return fallback; }
    }
    /// Keep a value for the next checks of this Play: Hot.Set("hp0", player.hp). Returns the value.
    public static T Set<T>(string name, T value) { vars[name] = value; if (!VarsSet.Contains(name)) VarsSet.Add(name); return value; }
    public static bool Has(string name) => vars.ContainsKey(name);
    internal static string VarsLine()
    {
        if (VarsSet.Count == 0) return "";
        var l = "kept for the next checks (Hot.Var): " + string.Join(", ", VarsSet.Take(8).Select(n => { var v = vars.TryGetValue(n, out var x) ? x : null; var s = v is Object o && !o ? "destroyed" : v?.ToString() ?? "null"; return $"{n} = {(s.Length > 60 ? s.Substring(0, 60) + "…" : s)}"; }));
        VarsSet.Clear();
        return l;
    }

    [UnityEditor.InitializeOnLoadMethod]
    static void ClearOnPlayEnd() => UnityEditor.EditorApplication.playModeStateChanged += s =>
    {
        if (s != UnityEditor.PlayModeStateChange.ExitingPlayMode) return;
        vars.Clear(); VarsSet.Clear(); save = null; saveIds = null;
    };

    // ── motion probes: drive a player or throw a body and get one report of how it moved ──
    /// Walk the player like a person would: holds W/A/S/D (Input System; the cursor is locked for it) toward `toward` (a point) or along
    /// `dir`, turning it to face the way (its LookAt(Vector3) method, a yaw field, or `look`). If the keys move nothing in 0.4 s it moves
    /// it through its CharacterController/Rigidbody instead and says so. Stops at `seconds` (2; 10 with `until`), when `until` is true,
    /// or within 0.3 m of the point. yield return Hot.Walk(player, toward: door.transform.position, seconds: 3);
    public static object Walk(Object player, Vector3? toward = null, Vector3? dir = null, float seconds = 0, System.Func<bool> until = null, System.Action<Vector3> look = null)
    {
        var go = player as GameObject ?? (player as Component)?.gameObject;
        if (!go) { Say("walk: no such player"); return null; }
        if (seconds <= 0) seconds = until != null ? 10 : 2;
        Did($"Walk {go.name}" + (toward is Vector3 tw ? $" toward {tw:F1}" : dir is Vector3 dv ? $" {dv:F1}" : "") + $" ({seconds:0.#} s)");
        var tr = go.transform; var cc = go.GetComponent<CharacterController>(); var rb = go.GetComponent<Rigidbody>();
        var cam = go.GetComponentInChildren<Camera>();
        if (toward == null && dir == null) dir = tr.forward;
        string faceHow = "the given look delegate";
        var face = look ?? FindLook(go, out faceHow);
        input ??= System.AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("FlexLab.Live.HotInput", false)).FirstOrDefault(t => t != null);
        string drive = input != null ? "keys" : "move";
        var (speed, speedFrom) = SpeedOf(go);
        string driveNote = input != null ? "" : "the project has no Input System — ";
        var held = new HashSet<string>(); var used = new List<string>();
        float t0 = -1; int frame = -1; bool lockedByUs = false; var start = tr.position; var lastWant = Vector3.forward; var ccPending = Vector3.zero; float lastMoveT = -1, fall = 0;
        var ps = new List<(float t, Vector3 p)>();
        string head = $"walk {go.name} " + (toward.HasValue ? $"toward {toward.Value:F1}" : $"along {dir.Value:F2}");
        void Keys(HashSet<string> want)
        {
            foreach (var k in held.Where(k => !want.Contains(k)).ToList()) { In("Up", k); held.Remove(k); }
            foreach (var k in want.Where(k => !held.Contains(k))) { In("Down", k); held.Add(k); World.simKeys.Add(k); if (!used.Contains(k)) used.Add(k); }
        }
        string Finish(string why)
        {
            if (held.Count > 0) Keys(new HashSet<string>());
            var block = tr ? Ahead(tr, lastWant) : null;
            if (block != null && ps.Count > 1 && Vector3.ProjectOnPlane(ps[ps.Count - 1].p - ps[System.Math.Max(0, ps.Count - 10)].p, Vector3.up).magnitude < 0.05f) why += $"; in its way: {block}";
            string how = drive == "keys" ? $"by keys {string.Join("+", used)} (Input System{(lockedByUs ? "; the cursor is locked for it with Hot.LockCursor and stays so" : "")})"
                                         : $"{driveNote}by {(cc && cc.enabled ? "CharacterController.Move" : rb && !rb.isKinematic ? "Rigidbody velocity" : "moving its transform")} at {speed:0.##} m/s ({speedFrom})";
            return Probe(head + $": {how}; facing by {faceHow}", ps, tr, toward, why);
        }
        return EveryFrame(WalkFrame, seconds * 4 + 5, "walk " + go.name);
        bool WalkFrame()
        {
            if (!tr) { Say(head + ": the player was destroyed"); return true; }
            if (Time.frameCount == frame) return false;
            frame = Time.frameCount;
            if (t0 < 0)
            {
                t0 = Time.time;
                if (drive == "keys" && Cursor.lockState != CursorLockMode.Locked) { try { LockCursor(); lockedByUs = true; } catch { } }
            }
            float t = Time.time - t0; var pos = tr.position;
            ps.Add((t, pos));
            var want = toward.HasValue ? toward.Value - pos : dir.Value; want.y = 0;
            bool reached = toward.HasValue && want.magnitude < 0.3f, done = false; string why = null;
            if (reached) why = $"reached the point at {t:0.00} s";
            else if (t >= seconds) why = $"time up ({seconds:0.##} s)";
            else if (until != null) { try { if (until()) why = $"until came true at {t:0.00} s"; } catch (System.Exception e) { why = "until threw " + e.Message; } }
            done = why != null;
            if (done) { Say(Finish(why)); return true; }
            want.Normalize(); lastWant = want;
            var lookAt = pos + want * 10; lookAt.y = cam ? cam.transform.position.y : pos.y + 1.6f;
            try { face(lookAt); } catch (System.Exception e) { faceHow += $" (threw {e.GetType().Name}: {e.Message}; turning stopped)"; face = _ => { }; }
            if (drive == "keys")
            {
                var fwd = Vector3.ProjectOnPlane(cam ? cam.transform.forward : tr.forward, Vector3.up).normalized;
                if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.ProjectOnPlane(tr.forward, Vector3.up).normalized;
                var right = Vector3.Cross(Vector3.up, fwd);
                float f = Vector3.Dot(want, fwd), r = Vector3.Dot(want, right);
                var k = new HashSet<string>();
                if (f > 0.38f) k.Add("W"); if (f < -0.38f) k.Add("S"); if (r > 0.38f) k.Add("D"); if (r < -0.38f) k.Add("A");
                Keys(k);
                var gone = Vector3.ProjectOnPlane(pos - start, Vector3.up).magnitude;
                if (t > 0.4f && gone < 0.1f && Ahead(tr, want) == null)
                {   // the controller doesn't read these keys (or not now): its own move path
                    Keys(new HashSet<string>());
                    driveNote = $"keys {string.Join("+", used)} moved it {gone:0.00} m in {t:0.0} s (cursor {Cursor.lockState}), so from {t:0.0} s ";
                    drive = "move";
                }
            }
            else
            {
                var v = want * speed;
                float dtMove = lastMoveT < 0 ? Time.deltaTime : t - lastMoveT; lastMoveT = t;   // game time since the last step, however often this runs
                if (cc && cc.enabled)
                {   // a step shorter than its minMoveDistance is dropped (very high frame rates): send the walk in steps of 1 cm or more,
                    // with gravity of our own (SimpleMove reads Time.deltaTime, which isn't this step's time here)
                    fall = cc.isGrounded ? -2f : fall - 9.81f * dtMove;
                    ccPending += (v + Vector3.up * fall) * dtMove;
                    if (Vector3.ProjectOnPlane(ccPending, Vector3.up).magnitude >= Mathf.Max(0.01f, cc.minMoveDistance * 2)) { cc.Move(ccPending); ccPending = Vector3.zero; }
                }
                else if (rb && !rb.isKinematic) rb.linearVelocity = new Vector3(v.x, rb.linearVelocity.y, v.z);
                else tr.position += v * dtMove;
            }
            return false;
        }
    }

    /// Throw a Rigidbody: put it at `from` (put back when the check ends, like Hot.Place), give it `velocity`, and report its flight
    /// for `seconds`: path, distance, speeds, sudden jumps, lowest y, where and when it came to rest. yield return Hot.Launch(ball, p, v, 2);
    public static object Launch(Object body, Vector3 from, Vector3 velocity, float seconds = 2)
    {
        var go = body as GameObject ?? (body as Component)?.gameObject;
        var rb = go ? go.GetComponent<Rigidbody>() : null;
        if (!rb) { Say("launch: " + (go ? go.name + " has no Rigidbody" : "no such object")); return null; }
        Place(go, from); Did($"Launch {go.name} at {velocity:F1}");
        string note = rb.isKinematic ? " (the Rigidbody is kinematic: velocity doesn't move it)" : "";
        rb.linearVelocity = velocity; rb.WakeUp();
        var ps = new List<(float t, Vector3 p)>(); float t0 = -1; int frame = -1;
        return EveryFrame(() =>
        {
            if (!go) { Say($"launch: {body} was destroyed during the flight" + (ps.Count > 0 ? $" at {ps[ps.Count - 1].t:0.00} s, last at {ps[ps.Count - 1].p:F2}" : "")); return true; }
            if (Time.frameCount == frame) return false;
            frame = Time.frameCount;
            if (t0 < 0) t0 = Time.time;
            float t = Time.time - t0;
            ps.Add((t, go.transform.position));
            if (t < seconds) return false;
            // at rest: since when it stayed within 5 cm of where it ended (for at least 0.2 s)
            int rest = ps.Count - 1; var endP = ps[rest].p;
            while (rest > 0 && (ps[rest - 1].p - endP).magnitude < 0.05f) rest--;
            var restAt = ps[ps.Count - 1].t - ps[rest].t >= 0.2f ? $"; at rest from {ps[rest].t:0.00} s at {ps[rest].p:F2}" : "; still moving at the end";
            Say(Probe($"launch {go.name} from {from:F1} at {velocity:F1} ({velocity.magnitude:0.#} m/s){note}", ps, go.transform, null, $"time up ({seconds:0.##} s), velocity then {rb.linearVelocity:F1}{restAt}"));
            return true;
        }, seconds * 4 + 5, "launch " + go.name);
    }

    // a probe stepped at the start of every game frame (the check's own wait is polled from editor updates, which can skip frames)
    static object EveryFrame(System.Func<bool> frame, float timeout, string what)
    {
        bool finished = false; System.Action tick = null;
        tick = () => { if (!finished && frame()) finished = true; if (finished) FrameTick -= tick; };
        FrameTick += tick;
        return Until(() => { tick(); return finished; }, timeout, what, fast: false);
    }

    // the look setter of a controller: a LookAt-like method taking a point, else a yaw field, else the body's own rotation
    static System.Action<Vector3> FindLook(GameObject go, out string how)
    {
        var tr = go.transform;
        var comps = go.GetComponents<MonoBehaviour>().Concat(go.GetComponentsInChildren<MonoBehaviour>()).Where(c => c).Distinct().ToList();
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        foreach (var c in comps)
            foreach (var n in new[] { "LookAt", "LookAtPoint", "FaceTowards", "FaceTo", "Face", "SetLookTarget", "LookTowards" })
            {
                var m = c.GetType().GetMethod(n, F, null, new[] { typeof(Vector3) }, null);
                if (m == null) continue;
                how = $"{c.GetType().Name}.{n}(point)";
                return p => m.Invoke(c, new object[] { p });
            }
        foreach (var c in comps)
            foreach (var f in c.GetType().GetFields(F))
            {
                var n = f.Name.ToLowerInvariant().TrimStart('_').Replace("m_", "");
                if (f.FieldType != typeof(float) || !(n is "yaw" or "rotationy" or "targetyaw" or "cinemachinetargetyaw" or "camerayaw" or "yrotation" or "lookyaw")) continue;
                how = $"{c.GetType().Name}.{f.Name} (yaw field)";
                return p => { var d = p - tr.position; var yaw = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg; f.SetValue(c, yaw); tr.rotation = Quaternion.Euler(0, yaw, 0); };
            }
        how = "turning its transform (no LookAt method or yaw field found; pass look: to set it)";
        return p => { var d = Vector3.ProjectOnPlane(p - tr.position, Vector3.up); if (d.sqrMagnitude > 1e-4f) tr.rotation = Quaternion.LookRotation(d); };
    }

    // the nearest solid thing right in front of a body (within ~0.6 m of its side), at knee and chest height: "Bench, 0.38 m ahead"
    static string Ahead(Transform tr, Vector3 dir)
    {
        if (dir.sqrMagnitude < 1e-4f) return null;
        var own = tr.GetComponentsInChildren<Collider>();
        var b = own.Length > 0 ? own[0].bounds : new Bounds(tr.position + Vector3.up, Vector3.one * 0.5f);
        foreach (var c in own) b.Encapsulate(c.bounds);
        float radius = Mathf.Max(b.extents.x, b.extents.z), best = float.MaxValue; Collider hit = null;
        foreach (var h in new[] { 0.3f, 0.6f }.Select(k => b.min.y + b.size.y * k))
            foreach (var r in Physics.RaycastAll(new Vector3(b.center.x, h, b.center.z), dir.normalized, radius + 0.6f, ~0, QueryTriggerInteraction.Ignore))
                if (!own.Contains(r.collider) && r.distance < best) { best = r.distance; hit = r.collider; }
        return hit ? $"{PathOf(hit.gameObject)}, {Mathf.Max(0, best - radius):0.##} m ahead" : null;
    }

    static (float speed, string from) SpeedOf(GameObject go)
    {
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        foreach (var c in go.GetComponents<MonoBehaviour>().Where(c => c))
            foreach (var n in new[] { "walkSpeed", "moveSpeed", "MoveSpeed", "WalkSpeed", "speed", "Speed", "_moveSpeed", "m_WalkSpeed", "runSpeed" })
            {
                var f = c.GetType().GetField(n, F);
                if (f != null && f.FieldType == typeof(float) && (float)f.GetValue(c) > 0) return ((float)f.GetValue(c), $"{c.GetType().Name}.{n}");
                var p = c.GetType().GetProperty(n, F);
                if (p != null && p.PropertyType == typeof(float) && p.CanRead) try { var v = (float)p.GetValue(c); if (v > 0) return (v, $"{c.GetType().Name}.{n}"); } catch { }
            }
        return (4, "no speed field found, 4 m/s");
    }

    static bool Grounded(Transform tr)
    {
        if (tr.TryGetComponent<CharacterController>(out var cc) && cc.enabled) return cc.isGrounded;
        var cols = tr.GetComponentsInChildren<Collider>().Where(c => c.enabled && !c.isTrigger).ToList();
        var b = cols.Count > 0 ? cols[0].bounds : new Bounds(tr.position, Vector3.zero);
        foreach (var c in cols) b.Encapsulate(c.bounds);
        return Physics.RaycastAll(new Vector3(b.center.x, b.min.y + 0.05f, b.center.z), Vector3.down, 0.3f, ~0, QueryTriggerInteraction.Ignore).Any(h => !cols.Contains(h.collider));
    }

    // one report of a path read every frame: start → end, distance, speeds, jumps, stalls, facing, grounded, lowest y
    static string Probe(string head, List<(float t, Vector3 p)> ps, Transform tr, Vector3? target, string stopped)
    {
        if (ps.Count < 2) return head + ": no game frames ran";
        var (jumps, top, low) = PathFacts(ps);
        float len = 0; for (int i = 1; i < ps.Count; i++) len += (ps[i].p - ps[i - 1].p).magnitude;
        float T = Mathf.Max(ps[ps.Count - 1].t - ps[0].t, 1e-3f);
        var end = ps[ps.Count - 1].p;
        var sb = new System.Text.StringBuilder(head);
        sb.Append($"\n  path {ps[0].p:F2} → {end:F2} in {T:0.00} s / {ps.Count} frames: {len:0.##} m travelled ({(end - ps[0].p).magnitude:0.##} m straight), average {len / T:0.##} m/s, top {top:0.##} m/s, lowest y {low:0.##}");
        sb.Append(jumps.Count == 0 ? "\n  no sudden jumps" : $"\n  {jumps.Count} sudden jump(s):" + string.Concat(jumps.Take(5)));
        // the longest stretch it barely moved (blocked, stuck, landed)
        int bestA = -1, bestB = -1;
        for (int i = 1, a = -1; i < ps.Count; i++)
        {
            bool still = (ps[i].p - ps[i - 1].p).magnitude / Mathf.Max(ps[i].t - ps[i - 1].t, 1e-4f) < 0.1f;
            if (still && a < 0) a = i - 1;
            if ((!still || i == ps.Count - 1) && a >= 0) { int b = still ? i : i - 1; if (bestA < 0 || ps[b].t - ps[a].t > ps[bestB].t - ps[bestA].t) { bestA = a; bestB = b; } a = -1; }
        }
        if (bestA >= 0 && ps[bestB].t - ps[bestA].t >= 0.3f) sb.Append($"\n  no progress {ps[bestA].t:0.00}–{ps[bestB].t:0.00} s at {ps[bestA].p:F1}" + (bestB == ps.Count - 1 ? " (until the end)" : ""));
        if (tr)
        {
            var fwd = tr.forward; var cam = tr.GetComponentInChildren<Camera>();
            sb.Append($"\n  end: facing yaw {tr.eulerAngles.y:0}° (forward {fwd:F2}{(cam ? $", camera {cam.transform.forward:F2}" : "")})");
            if (target.HasValue)
            {
                var to = Vector3.ProjectOnPlane(target.Value - tr.position, Vector3.up);
                sb.Append($", {to.magnitude:0.##} m from the point" + (to.sqrMagnitude > 0.01f ? $", {Vector3.Angle(Vector3.ProjectOnPlane(fwd, Vector3.up), to):0}° off facing it" : ""));
            }
            sb.Append($", grounded {(Grounded(tr) ? "yes" : "no")}");
        }
        sb.Append($"; stopped: {stopped}");
        return sb.ToString();
    }

    // a path read per frame: a jump is a frame that moved > 0.5 m and over 3× faster than the frames around it
    static (List<string> jumps, float top, float low) PathFacts(List<(float t, Vector3 p)> ps)
    {
        float Speed(int i) => i < 1 || i >= ps.Count || ps[i].t <= ps[i - 1].t ? 0 : (ps[i].p - ps[i - 1].p).magnitude / (ps[i].t - ps[i - 1].t);
        var jumps = new List<string>(); float top = 0, low = ps[0].p.y; int lastJump = 0;
        for (int i = 1, j = 0; i < ps.Count; i++)
        {
            low = Mathf.Min(low, ps[i].p.y);
            float d = (ps[i].p - ps[i - 1].p).magnitude, s = Speed(i), before = Speed(i - 1), after = Speed(i + 1);
            if (d > 0.5f && s > 3 * Mathf.Max(before, after, 1)) { jumps.Add($"\n  jump at {ps[i].t:0.00}s: {ps[i - 1].p:F2} → {ps[i].p:F2} ({d:0.##} m in one frame), speed before {before:0.##} m/s, after {after:0.##} m/s"); lastJump = i; }
            // top speed over at least 0.1 s: per-frame speeds of a physics body step with the fixed update and read far too high
            while (j + 1 < i && ps[i].t - ps[j + 1].t >= 0.1f) j++;
            if (j >= lastJump && ps[i].t - ps[j].t >= 0.1f) top = Mathf.Max(top, (ps[i].p - ps[j].p).magnitude / (ps[i].t - ps[j].t));
        }
        return (jumps, top, low);
    }

    /// The lag of this check so far: 1x frames after its first three, hitches (game-side), usual/p95/worst frame ms, GC bytes per frame.
    /// Hot.Expect("spawning causes no hitch", Hot.Lag.hitches == 0, Hot.Lag.ToString());
    public static LagStat Lag => World.LagNow();
    public sealed class LagStat
    {
        public int frames, hitches; public float usual, p95, worst, gc, gcWorst;
        public override string ToString() => $"{frames} frames: usual {usual:0.0} ms, p95 {p95:0.0}, worst {worst:0}, {hitches} hitch{(hitches == 1 ? "" : "es")}, GC {gc / 1024:0.#} KB/frame" + (gcWorst > 0 ? $", worst {gcWorst / 1048576:0.##} MB" : "");
    }

    internal static readonly List<(string name, bool ok, string detail)> Checks = new();
    internal static readonly List<(float t, int f, bool on)> CheckAt = new();   // each row's moment on the check's clock
    internal static void ClearChecks() { Checks.Clear(); CheckAt.Clear(); Steps.Clear(); Line = 0; RequiresMet = 0; CurrentStage = null; }
    internal static int RequiresMet;
    /// A check starts in a saved state: yield return Hot.Stage("in-flight"); — FlexLab puts the stage's code (FlexLabChecks/stages/<name>.cs)
    /// in its place before the check compiles. Saved with run {stage:"in-flight", code}.
    public static object Stage(string name)
    {
        var have = FlexLab.Live.Hot.HotReload.StageList();
        throw new System.ArgumentException($"no stage \"{name}\" (FlexLabChecks/stages/{name}.cs) — " + (have.Count > 0 ? "saved: " + string.Join("; ", have) : "none saved yet") + $"; save one with run {{stage:\"{name}\", code}}; the name must be a literal in `yield return Hot.Stage(\"…\");`");
    }
    internal static string CurrentStage; static float stageT0;
    public static void StageBegin(string name) { CurrentStage = name; stageT0 = World.T; }
    public static void StageDone(string name) { Did("stage " + name); Out.Add($"stage {name}: {World.T - stageT0:0.0} s"); CurrentStage = null; }   // Hot.Require lines that held (a stage is saved only when one did)
    /// One requirement as a ✓/✗ row: Hot.Expect("door opens", door.angle > 80, $"angle {door.angle:0}"). The result starts with
    /// "Checks: 5/6 pass" and the rows, failed first. Returns ok.
    public static bool Expect(string name, bool ok, string detail = null) { Checks.Add((name, ok, detail)); CheckAt.Add((World.T, World.F, World.On)); return ok; }
    /// The check's own setup, before any Expect: Hot.Require("player sits in the seat", seat.Occupied, $"at {p.position}"). When it
    /// isn't met the check stops there and says SETUP — the game wasn't tested, so fix the test's setup, not the game's code.
    public static void Require(string name, bool ok, string detail = null) { if (!ok) throw new SetupNotMet(name + (string.IsNullOrEmpty(detail) ? "" : " — " + detail)); RequiresMet++; }
    /// A row the later rows depend on: Hot.Need("he called", phone.rang, $"rang {phone.count}"). When it fails the check ends there and
    /// the result lists the rows it didn't reach — no waiting out the rest of a check that can't pass.
    public static bool Need(string name, bool ok, string detail = null) { Expect(name, ok, detail); if (!ok) throw new NeedNotMet(name); return ok; }
    public sealed class NeedNotMet : System.Exception { public NeedNotMet(string m) : base(m) { } }
    public sealed class SetupNotMet : System.Exception { public SetupNotMet(string m) : base(m) { } }
    /// A stated number: passes within 2% of it (tolerance 0.05 = 5%); the row shows both. Hot.Expect("speed", rb.velocity.magnitude, 3)
    public static bool Expect(string name, double value, double expected, double tolerance = 0.02)
        => Expect(name, System.Math.Abs(value - expected) <= System.Math.Max(System.Math.Abs(expected) * tolerance, 1e-5), $"{value:0.###}, asked {expected:0.###} ±{tolerance * 100:0.##}%");
    internal static string CheckRows()
    {
        if (Checks.Count == 0) return "";
        var sb = new System.Text.StringBuilder($"Checks: {Checks.Count(c => c.ok)}/{Checks.Count} pass\n");
        foreach (var (c, i) in Checks.Select((c, i) => (c, i)).OrderBy(x => x.c.ok))
        {
            var at = i < CheckAt.Count && CheckAt[i].on ? $"  @{CheckAt[i].t:0.0}s f{CheckAt[i].f}" : "";
            sb.AppendLine($"  {(c.ok ? "✓" : "✗")} {c.name}{(string.IsNullOrEmpty(c.detail) ? "" : " — " + c.detail)}{at}");
        }
        return sb.ToString();
    }
}
