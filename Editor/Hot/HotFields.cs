using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace FlexLab.Live.Hot
{
    /// Hot-edit adapter: an object that implements a new interface on behalf of an existing game object.
    public interface IHotAdapter { object Target { get; } }

    /// Storage for new fields added in Play: the object in memory doesn't change, the value is kept next to it.
    /// Hot-edited code accesses it on its own (the compiler rewrites `recoil` into a reference to this storage).
    public static class HotFields
    {
        public interface IBox { object Value { get; set; } Type Type { get; } }
        public sealed class Box<T> : IBox
        {
            public T V;
            public bool Fresh;
            public object Value { get => V; set => V = (T)value; }
            public Type Type => typeof(T);
        }
        /// Calls of hot-applied methods while a check runs ("Type.Method" → count): the check's `why:` block says which never ran.
        public static bool Counting;
        public static readonly Dictionary<string, int> Hits = new();
        public static void Hit(string key) { if (!Counting) return; lock (Hits) { Hits.TryGetValue(key, out var n); Hits[key] = n + 1; } }
        static ConditionalWeakTable<object, Dictionary<string, object>> table = new();
        static readonly Dictionary<(Type, string), object> statics = new();

        public static ref T Ref<T>(object owner, string name, Func<T> init)
        {
            var d = table.GetValue(owner, _ => new Dictionary<string, object>());
            if (!d.TryGetValue(name, out var b) || b is not Box<T>)
                d[name] = b = new Box<T> { V = init != null ? init() : default };
            return ref ((Box<T>)b).V;
        }

        public static ref T Static<T>(Type owner, string name, Func<T> init)
        {
            if (!statics.TryGetValue((owner, name), out var b) || b is not Box<T>)
                statics[(owner, name)] = b = new Box<T> { V = init != null ? init() : default };
            return ref ((Box<T>)b).V;
        }

        /// New instance field: its own "object → value" table (faster than a shared dictionary, no lookup by name).
        /// The same one for all versions of the class (by type, name and value type) — the value survives later edits.
        public sealed class Slot<T>
        {
            internal readonly ConditionalWeakTable<object, Box<T>> Values = new();
            internal string Name;
            /// The object's value cell; a new one has Fresh = true (its initial value comes from the field's code).
            public Box<T> Of(object owner)
            {
                if (Values.TryGetValue(owner, out var b)) return b;
                b = new Box<T> { Fresh = true };
                Values.Add(owner, b);
                return b;
            }
        }
        static readonly Dictionary<(Type, string, Type), object> slots = new();
        static readonly List<(string name, Type owner, Func<object, IBox> find, Func<object, IBox> make)> slotList = new();

        public static Slot<T> SlotOf<T>(Type owner, string name)
        {
            if (slots.TryGetValue((owner, name, typeof(T)), out var s)) return (Slot<T>)s;
            var slot = new Slot<T> { Name = name };
            slots[(owner, name, typeof(T))] = slot;
            slotList.Add((name, owner, o => slot.Values.TryGetValue(o, out var b) ? b : null, o => slot.Of(o)));
            return slot;
        }

        static bool Fresh(IBox b) => b.GetType().GetField("Fresh")?.GetValue(b) is true;
        static void Unfresh(IBox b) { var f = b.GetType().GetField("Fresh"); if (f != null) f.SetValue(b, false); }

        /// An object of the old type seen as the new type (same layout) — to call a new method or field.
        public static T As<T>(object o) => Cast<T>.F(o);

        static class Cast<T>
        {
            public static readonly Func<object, T> F = Make();
            static Func<object, T> Make()
            {
                var dm = new DynamicMethod("hot_as", typeof(T), new[] { typeof(object) }, typeof(HotFields).Module, true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ret);
                return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
            }
        }

        /// New fields of an object (for the Inspector): name, type, value; set — write it.
        public static IEnumerable<(string name, Type type, object value, Action<object> set)> Of(object owner, bool create = true)
        {
            if (owner == null) yield break;
            var seen = new HashSet<string>();
            foreach (var (name, type, find, make) in slotList.ToArray())
            {
                if (find(owner) is IBox sb)
                {
                    if (!create && Fresh(sb)) continue; // value not set yet, neither by code nor by a person
                    if (seen.Add(name)) yield return (name, sb.Type, sb.Value, v => { sb.Value = v; Unfresh(sb); });
                    continue;
                }
                // Game code hasn't touched the field yet — show it anyway and let it be set (otherwise a new field can't be tuned).
                if (!create || !type.IsInstanceOfType(owner) || !seen.Add(name)) continue;
                var nb = make(owner);
                yield return (name, nb.Type, nb.Value, v => { nb.Value = v; Unfresh(nb); });
            }
            if (!table.TryGetValue(owner, out var d)) yield break;
            foreach (var kv in d.ToArray())
                if (kv.Value is IBox b && seen.Add(kv.Key)) yield return (kv.Key, b.Type, b.Value, v => b.Value = v);
        }

        // ── new overrides via a dispatcher on the base method ──
        internal static readonly Dictionary<string, List<(Type type, Delegate call)>> overrides = new();
        internal static readonly HashSet<string> hooked = new();

        /// Dispatcher: does this object's class have a new override (the closest one in the inheritance chain).
        public static Delegate Override(object self, string key)
        {
            if (self == null || !overrides.TryGetValue(key, out var list)) return null;
            for (var t = self.GetType(); t != null; t = t.BaseType)
                foreach (var (type, call) in list) if (type == t) return call;
            return null;
        }
        public static bool Hooked(string key) => hooked.Contains(key);

        // base.X() from a new override: the base method runs its own body instead of going back into the override.
        [ThreadStatic] static List<(object, string)> inBase;
        public static bool InBase(object self, string key) => inBase != null && inBase.Exists(x => ReferenceEquals(x.Item1, self) && x.Item2 == key);
        public static void EnterBase(object self, string key) => (inBase ??= new List<(object, string)>()).Add((self, key));
        public static void ExitBase(object self, string key) { if (inBase != null && inBase.Count > 0) inBase.RemoveAt(inBase.Count - 1); }

        // ── new interface on a class whose objects are already in the game: an adapter implements the interface for the object ──
        internal static readonly Dictionary<(Type orig, string iface), Func<object, object>> adapters = new();
        static ConditionalWeakTable<object, Dictionary<string, object>> adapterCache = new();

        static object Adapter(object o, Type iface)
        {
            if (o == null || adapters.Count == 0) return null;
            if (o is IHotAdapter) return null;
            for (var t = o.GetType(); t != null; t = t.BaseType)
                if (adapters.TryGetValue((t, iface.FullName), out var make))
                {
                    var d = adapterCache.GetValue(o, _ => new Dictionary<string, object>());
                    if (!d.TryGetValue(iface.FullName, out var a) || !iface.IsInstanceOfType(a)) d[iface.FullName] = a = make(o);
                    return iface.IsInstanceOfType(a) ? a : null;
                }
            return null;
        }

        public static bool Is<I>(object o) => o is I || Adapter(o, typeof(I)) != null;
        public static I CastTo<I>(object o)
        {
            if (o == null) return default;
            if (o is I i) return i;
            var a = Adapter(o, typeof(I));
            if (a != null) return (I)a;
            throw new InvalidCastException($"{o.GetType().Name} → {typeof(I).Name}");
        }
        public static I AsIface<I>(object o) => o is I i ? i : Adapter(o, typeof(I)) is I a ? a : default;
        public static bool TryCast<I>(object o, out I v) { v = AsIface<I>(o); return v != null; }

        static UnityEngine.GameObject GO(object recv) => recv is UnityEngine.GameObject g ? g : recv is UnityEngine.Component c ? c.gameObject : null;
        static I First<I>(UnityEngine.Component[] all)
        {
            foreach (var c in all) if (c is I i) return i;
            foreach (var c in all) if (Adapter(c, typeof(I)) is I a) return a;
            return default;
        }
        static I[] All<I>(UnityEngine.Component[] all)
        {
            var list = new List<I>();
            foreach (var c in all) { if (c is I i) list.Add(i); else if (Adapter(c, typeof(I)) is I a) list.Add(a); }
            return list.ToArray();
        }
        public static I GetComponent<I>(object recv) { var g = GO(recv); return g ? First<I>(g.GetComponents<UnityEngine.Component>()) : default; }
        public static bool TryGetComponent<I>(object recv, out I v) { v = GetComponent<I>(recv); return v != null; }
        public static I[] GetComponents<I>(object recv) { var g = GO(recv); return g ? All<I>(g.GetComponents<UnityEngine.Component>()) : new I[0]; }
        public static I GetComponentInChildren<I>(object recv, bool inactive = false) { var g = GO(recv); return g ? First<I>(g.GetComponentsInChildren<UnityEngine.Component>(inactive)) : default; }
        public static I[] GetComponentsInChildren<I>(object recv, bool inactive = false) { var g = GO(recv); return g ? All<I>(g.GetComponentsInChildren<UnityEngine.Component>(inactive)) : new I[0]; }
        public static I GetComponentInParent<I>(object recv, bool inactive = false) { var g = GO(recv); return g ? First<I>(g.GetComponentsInParent<UnityEngine.Component>(inactive)) : default; }
        public static I[] GetComponentsInParent<I>(object recv, bool inactive = false) { var g = GO(recv); return g ? All<I>(g.GetComponentsInParent<UnityEngine.Component>(inactive)) : new I[0]; }

        // ── protection against infinite loops and infinite recursion in hot code (inserted by the compiler) ──
        /// A limit of one's own for the running check (0: 5 s in Play — a frozen game — and 20 s outside it, where heavy asset work in one loop is normal;
        /// under the 30 s after which a silent main thread ends the agent's call without this error).
        public static double LoopSeconds = 0;
        static bool inPlay;
        static double LoopLimit => LoopSeconds > 0 ? LoopSeconds : inPlay ? 5 : 20;
        /// The loop clock starts again, without a new game frame: a check's code is entered (its start, each time it goes on after a wait).
        /// Outside Play nothing else restarts it, so the check's own compile and its earlier steps would count as one loop.
        public static void LoopClock() { frameStart = System.Diagnostics.Stopwatch.GetTimestamp(); inPlay = UnityEngine.Application.isPlaying; }
        static long frameStart = System.Diagnostics.Stopwatch.GetTimestamp();
        [ThreadStatic] static int loopTick;
        [ThreadStatic] static int depth;
        /// On every loop iteration in hot code: longer than LoopSeconds in one frame — stop it (infinite loop?).
        public static void Loop()
        {
            if ((++loopTick & 1023) != 0) return;
            if ((System.Diagnostics.Stopwatch.GetTimestamp() - frameStart) > LoopLimit * System.Diagnostics.Stopwatch.Frequency)
            {
                frameStart = System.Diagnostics.Stopwatch.GetTimestamp();
                throw new InvalidOperationException($"FlexLab: loop ran longer than {LoopLimit:0} s without a break — stopped (infinite loop?). A long job on purpose: `yield return null;` inside the loop, or `FlexLab.Live.Hot.HotFields.LoopSeconds = 120;` at the top of the check (it lasts for that check)");
            }
        }
        public static void NewFrame() { LoopClock(); global::Hot.RaiseFrame(); }
        /// Enter/exit of a recursive method in hot code: deeper than 3000 — stop it (otherwise the stack overflows and Unity crashes).
        public static void Enter() { if (++depth > 3000) { depth = 0; throw new InvalidOperationException("FlexLab: recursion deeper than 3000 — stopped (infinite recursion?)"); } }
        public static void Exit() { if (depth > 0) depth--; }

        internal static void Clear() { table = new(); statics.Clear(); slots.Clear(); slotList.Clear(); overrides.Clear(); hooked.Clear(); adapters.Clear(); adapterCache = new(); }
    }
}
