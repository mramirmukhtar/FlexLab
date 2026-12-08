using System.Collections.Generic;
using System.Linq;
using UnityEngine;

// The game's uGUI for checks: a screenshot with every clickable element numbered and outlined, and pointer gestures (click, long
// press, drag) sent through the scene's EventSystem the way a player's mouse or finger would — down, up, click, drag, drop.
// uGUI is found by reflection: a project without it gets a plain answer, not a compile error.
public static partial class Hot
{
    sealed class UiItem { public Component c; public Rect rect; public string label; }

    static UiItem Item(Component c)
    {
        var rt = c.transform as RectTransform;
        if (!rt) return null;
        var corners = new Vector3[4]; rt.GetWorldCorners(corners);
        var canvas = c.GetComponentInParent<Canvas>();
        var cam = canvas && canvas.renderMode != RenderMode.ScreenSpaceOverlay ? canvas.worldCamera : null;
        Vector2 a = RectTransformUtility.WorldToScreenPoint(cam, corners[0]), b = RectTransformUtility.WorldToScreenPoint(cam, corners[2]);
        return new UiItem { c = c, rect = Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y)), label = UiLabel(c) };
    }

    /// The game view as the player sees it, every clickable uGUI element outlined with its number, and the list: number, path, text,
    /// type and screen rect (pixels from the bottom-left). In Play: var s = Hot.UiShot(); (the image comes with the result).
    public static string UiShot(string name = "ui")
    {
        var items = Clickable().Select(Item).Where(i => i != null && i.rect.width > 0 && i.rect.Overlaps(new Rect(0, 0, Screen.width, Screen.height))).ToList();
        var lines = items.Select((i, n) => $"{n + 1}. {PathOf(i.c.gameObject)} — “{i.label}” ({i.c.GetType().Name}) rect x {i.rect.x:0}, y {i.rect.y:0}, {i.rect.width:0}×{i.rect.height:0}").ToList();
        var text = items.Count == 0 ? "no clickable uGUI elements are shown now" : string.Join("\n", lines);
        if (!Application.isPlaying) return text + "\n(no picture outside Play)";
        var image = UiType("Image"); var label = UiType("Text");
        GameObject marks = null;
        if (image != null && label != null && items.Count > 0)
        {
            marks = new GameObject("FlexLab UI marks") { hideFlags = HideFlags.HideAndDontSave };   // hidden: not in Hierarchy, not in the check's "world" lines
            var canvas = marks.AddComponent<Canvas>(); canvas.renderMode = RenderMode.ScreenSpaceOverlay; canvas.sortingOrder = 32767;
            var font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            var tint = new Color(1f, 0.2f, 0.75f, 1f);
            for (int n = 0; n < items.Count; n++)
            {
                var r = items[n].rect;
                // the outline: four thin bars
                foreach (var bar in new[] { new Rect(r.x, r.y, r.width, 2), new Rect(r.x, r.yMax - 2, r.width, 2), new Rect(r.x, r.y, 2, r.height), new Rect(r.xMax - 2, r.y, 2, r.height) })
                    Box(marks.transform, image, bar, tint);
                var tag = new Rect(r.x, r.yMax - 18, 14 + 8 * (n + 1).ToString().Length, 18);
                Box(marks.transform, image, tag, tint);
                var t = new GameObject("n", typeof(RectTransform)) { hideFlags = HideFlags.HideAndDontSave }; t.transform.SetParent(marks.transform, false); Place(t, tag);
                var txt = t.AddComponent(label);
                label.GetProperty("font").SetValue(txt, font); label.GetProperty("text").SetValue(txt, (n + 1).ToString());
                label.GetProperty("fontSize").SetValue(txt, 14); label.GetProperty("alignment").SetValue(txt, TextAnchor.MiddleCenter);
                label.GetProperty("color").SetValue(txt, Color.white); label.GetProperty("raycastTarget").SetValue(txt, false);
            }
        }
        var path = Shot(name);
        if (marks)
        {   // gone once the picture is written (the screenshot is taken at the end of this frame)
            var start = Time.realtimeSinceStartup; System.Action done = null;
            done = () => { if (System.IO.File.Exists(path) || Time.realtimeSinceStartup - start > 3 || !Application.isPlaying) { OnTick(done, false); if (marks) { if (Application.isPlaying) Object.Destroy(marks); else Object.DestroyImmediate(marks); } } };
            OnTick(done, true);
        }
        return text + "\nshot: " + path;
    }

    static void Box(Transform parent, System.Type image, Rect r, Color c)
    {
        var g = new GameObject("box", typeof(RectTransform)) { hideFlags = HideFlags.HideAndDontSave }; g.transform.SetParent(parent, false); Place(g, r);
        var img = g.AddComponent(image);
        image.GetProperty("color").SetValue(img, c); image.GetProperty("raycastTarget").SetValue(img, false);
    }

    static void Place(GameObject g, Rect r)
    {
        var rt = (RectTransform)g.transform;
        rt.anchorMin = rt.anchorMax = Vector2.zero; rt.pivot = Vector2.zero;
        rt.anchoredPosition = r.position; rt.sizeDelta = r.size;
    }

    // ── pointer gestures through the EventSystem ──
    static readonly System.Collections.Generic.Dictionary<string, System.Type> esTypes = new();
    static System.Type Es(string name)
    {
        if (esTypes.TryGetValue(name, out var t)) return t;
        return esTypes[name] = System.AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("UnityEngine.EventSystems." + name, false)).FirstOrDefault(x => x != null);
    }

    /// Click a UI element by its text, object name or Hierarchy path, through the EventSystem (pointer enter, down, up, click — what the
    /// element's own handlers and the project's IPointer… scripts see): yield return Hot.UiClick("Play");
    public static float UiClick(string element, float hold = 0.1f) => Gesture(element, hold, null);
    /// Press and hold (a long press: charge, context menu, hold-to-confirm): yield return Hot.UiLongPress("Fire", 1.5f);
    public static float UiLongPress(string element, float seconds = 1f) => Gesture(element, seconds, null);
    /// Drag an element by a screen offset in pixels: yield return Hot.UiDrag("Slider/Handle", new Vector2(200, 0));
    public static float UiDrag(string element, Vector2 by, float seconds = 0.5f) => Gesture(element, seconds, by);
    /// Drag an element onto another (a drop target: inventory slot, bin): yield return Hot.UiDrag("Items/Sword", "Slots/Hand");
    public static float UiDrag(string element, string onto, float seconds = 0.5f)
    {
        var to = Target(onto);
        return Gesture(element, seconds, to.rect.center - Target(element).rect.center);
    }

    static UiItem Target(string element)
    {
        var c = Clickable().FirstOrDefault(x => UiLabel(x).IndexOf(element, System.StringComparison.OrdinalIgnoreCase) >= 0
                                             || x.gameObject.name.IndexOf(element, System.StringComparison.OrdinalIgnoreCase) >= 0);
        if (!c && Find(element) is GameObject g && g.transform is RectTransform) c = g.transform;
        if (!c) throw new System.ArgumentException($"no UI element “{element}” is shown — Hot.UiShot() lists them");
        return Item(c);
    }

    static float Gesture(string element, float seconds, Vector2? by)
    {
        if (!Application.isPlaying) throw new System.InvalidOperationException("UI gestures need Play");
        var es = Es("EventSystem"); var current = es?.GetProperty("current")?.GetValue(null);
        if (current == null) throw new System.InvalidOperationException("the scene has no EventSystem — the game's UI can't get pointer events");
        var item = Target(element);
        var ped = System.Activator.CreateInstance(Es("PointerEventData"), current);
        void Set(string p, object v) => ped.GetType().GetProperty(p).SetValue(ped, v);
        object Get(string p) => ped.GetType().GetProperty(p).GetValue(ped);
        var at = item.rect.center;
        Set("position", at); Set("pressPosition", at); Set("delta", Vector2.zero);
        Set("eligibleForClick", true); Set("clickCount", 1); Set("useDragThreshold", false);
        // what the pointer lands on (raycast), as the EventSystem does: down goes to the topmost hit, so an element under a cover isn't pressed
        var hit = Raycast(current, ped) ?? item.c.gameObject;
        Set("pointerEnter", hit);
        Exec(hit, ped, "IPointerEnterHandler", "pointerEnterHandler");
        var pressed = Exec(hit, ped, "IPointerDownHandler", "pointerDownHandler") ?? Handler(hit, "IPointerClickHandler");
        Set("pointerPress", pressed); Set("rawPointerPress", hit);
        GameObject dragged = null;
        if (by is Vector2)
        {
            dragged = Handler(hit, "IDragHandler");
            if (dragged) { Exec(dragged, ped, "IInitializePotentialDragHandler", "initializePotentialDrag"); Exec(dragged, ped, "IBeginDragHandler", "beginDragHandler"); Set("pointerDrag", dragged); Set("dragging", true); }
        }
        var t0 = Time.realtimeSinceStartup; System.Action step = null;
        step = () =>
        {
            float k = seconds <= 0 ? 1 : Mathf.Clamp01((Time.realtimeSinceStartup - t0) / seconds);
            if (by is Vector2 d && dragged)
            {
                var now = at + d * k; Set("delta", now - (Vector2)Get("position")); Set("position", now);
                Exec(dragged, ped, "IDragHandler", "dragHandler");
            }
            if (k < 1 || !Application.isPlaying) { if (!Application.isPlaying) OnTick(step, false); return; }
            OnTick(step, false);
            Exec(pressed ?? hit, ped, "IPointerUpHandler", "pointerUpHandler");
            var over = Raycast(current, ped);
            if (dragged) { if (over) Exec(over, ped, "IDropHandler", "dropHandler"); Exec(dragged, ped, "IEndDragHandler", "endDragHandler"); Set("dragging", false); }
            else if (pressed && Handler(over ?? hit, "IPointerClickHandler") == pressed) Exec(pressed, ped, "IPointerClickHandler", "pointerClickHandler");
            Exec(hit, ped, "IPointerExitHandler", "pointerExitHandler");
        };
        OnTick(step, true);
        return seconds + 0.1f;
    }

    static GameObject Handler(GameObject g, string iface)
    {
        if (!g) return null;
        var m = Es("ExecuteEvents").GetMethod("GetEventHandler").MakeGenericMethod(Es(iface));
        return (GameObject)m.Invoke(null, new object[] { g });
    }

    static GameObject Exec(GameObject g, object ped, string iface, string handler)
    {
        if (!g) return null;
        var ee = Es("ExecuteEvents");
        var fn = ee.GetProperty(handler).GetValue(null);
        var m = ee.GetMethods().First(x => x.Name == "ExecuteHierarchy").MakeGenericMethod(Es(iface));
        return (GameObject)m.Invoke(null, new[] { g, ped, fn });
    }

    static GameObject Raycast(object eventSystem, object ped)
    {
        var resultT = Es("RaycastResult");
        var list = System.Activator.CreateInstance(typeof(List<>).MakeGenericType(resultT));
        eventSystem.GetType().GetMethod("RaycastAll").Invoke(eventSystem, new[] { ped, list });
        var e = ((System.Collections.IEnumerable)list).Cast<object>().FirstOrDefault();
        return e == null ? null : (GameObject)resultT.GetProperty("gameObject").GetValue(e);
    }
}

public static partial class Hot
{
    // ── a player's recorded input (FlexLab AI window → + → Record my input), played back ──
    static object Rec(string method, params object[] args)
    {
        var t = System.AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("FlexLab.Live.HotRecord", false)).FirstOrDefault(x => x != null);
        if (t == null) throw new System.InvalidOperationException("the project has no Input System (com.unity.inputsystem) — input can't be recorded or replayed");
        try { return t.GetMethods().First(m => m.Name == method && m.GetParameters().Length == args.Length).Invoke(null, args); }
        catch (System.Reflection.TargetInvocationException e) { throw e.InnerException ?? e; }
    }
    /// Play back the person's recorded input (keys, mouse) at speed 0.25–4: yield return Hot.Replay("input-153012", 2);
    /// Waits until it ends. Hot.Recordings() lists them.
    public static float Replay(string name, float speed = 1) { var s = (float)Rec("Replay", name, speed); Say($"replay {name} at {speed}x ({s:0.#} s of game time)"); return s; }
    public static string Recordings() => (string)Rec("List");
    /// Record the real keyboard and mouse yourself (the person plays meanwhile): Hot.RecordInput("jump-test"); … Hot.StopRecording() → its file.
    public static string RecordInput(string name = null) => (string)Rec("Record", name);
    public static string StopRecording() => (string)Rec("Stop") ?? "not recording";
    public static bool Recording() { try { return (bool)Rec("get_Recording"); } catch { return false; } }
}
