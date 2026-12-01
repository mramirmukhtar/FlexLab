using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace FlexLab.Live
{
    /// The `probe` tool: spatial questions answered by the physics scene (Edit mode or Play). Rays: what each one hits, how far
    /// the hit surface stays flat, floor below, room in front. Surfaces: walls or floors of at least a given size, checked clear
    /// by sampling, with what is in front of them. Triggers and bodies that move (Rigidbody, CharacterController) are skipped.
    static class AgentProbe
    {
        const QueryTriggerInteraction NoTriggers = QueryTriggerInteraction.Ignore;
        static string V(Vector3 v) => AgentText.V(v);
        static string F(float f) => f.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

        public static string Run(JObject a)
        {
            Physics.SyncTransforms();
            var sb = new StringBuilder();
            sb.AppendLine($"physics: {(EditorApplication.isPlaying ? "Play" : "edit mode")} · triggers ignored");
            if (a["rays"] is JArray rays && rays.Count > 0) { int i = 0; foreach (var r in rays.Take(20)) Ray(r as JObject ?? new JObject(), ++i, sb); }
            else if (a["surfaces"] is JObject s) Surfaces(s, sb);
            else return "give rays: [{from:[x,y,z], dir:[x,y,z], max:50}] or surfaces: {minW:1.2, minH:2, facing:\"wall\"|\"floor\"|\"any\", standable:true}";
            return AgentText.Cap(sb, "fewer rays, or a smaller limit");
        }

        static string Kind(Vector3 n) => n.y > 0.7f ? "floor" : n.y < -0.7f ? "ceiling" : Mathf.Abs(n.y) < 0.3f ? "wall" : $"slope {F(Vector3.Angle(n, Vector3.up))}°";

        static string Who(Collider c)
        {
            if (c == null) return "?";
            var moving = c.attachedRigidbody != null && !c.attachedRigidbody.isKinematic ? ", moving body" : "";
            // several colliders of one kind on an object: which one (its index among them)
            var same = c.GetComponents(c.GetType());
            var which = same.Length > 1 ? $" #{Array.IndexOf(same, c)}" : "";
            return $"{(global::Hot.PathOf(c.gameObject))} ({c.GetType().Name}{which}{moving})";
        }

        // ── rays ──

        static void Ray(JObject r, int i, StringBuilder sb)
        {
            var from = AgentText.Vec(r["from"]); var dir = AgentText.Vec(r["dir"]);
            if (from == null || dir == null || dir.Value.sqrMagnitude < 1e-8f) { sb.AppendLine($"ray {i}: needs from:[x,y,z] and dir:[x,y,z]"); return; }
            float max = (float?)r["max"] ?? 50f, below = (float?)r["below"] ?? 3f, front = (float?)r["front"] ?? 10f;
            var d = dir.Value.normalized;
            if (!Physics.Raycast(from.Value, d, out var hit, max, ~0, NoTriggers)) { sb.AppendLine($"ray {i}: from {V(from.Value)} dir {V(d)}: no hit within {F(max)} m"); return; }
            var n = hit.normal;
            sb.AppendLine($"ray {i}: hit {Who(hit.collider)} at {V(hit.point)} · normal {V(n)} ({Kind(n)}) · distance {F(hit.distance)}");
            var axes = Axes(n);
            sb.AppendLine("  flat from the hit (sampled every 0.1 m to 2 m, then 0.25 m, up to 20 m): " +
                          string.Join(", ", axes.Select(x => $"{x.name} {F(Flat(hit.point, n, x.dir, 20f))} m")));
            if (Kind(n) != "floor")
            {
                var start = hit.point + n * 0.3f;
                if (Physics.Raycast(start, Vector3.down, out var f, below + 0.3f, ~0, NoTriggers))
                    sb.AppendLine($"  floor below (0.3 m out from the surface): {F(hit.point.y - f.point.y)} m under the hit point, {Who(f.collider)}, {Kind(f.normal)}");
                else sb.AppendLine($"  floor below: none within {F(below)} m");
            }
            sb.AppendLine("  " + Front(hit.point, n, front));
        }

        static (string name, Vector3 dir)[] Axes(Vector3 n)
        {
            if (Mathf.Abs(n.y) > 0.7f)
            {
                var x = Vector3.ProjectOnPlane(Vector3.right, n).normalized; var z = Vector3.ProjectOnPlane(Vector3.forward, n).normalized;
                return new[] { ("+x", x), ("-x", -x), ("+z", z), ("-z", -z) };
            }
            // as seen by someone facing the surface
            var right = Vector3.Cross(Vector3.up, -n).normalized; var up = Vector3.ProjectOnPlane(Vector3.up, n).normalized;
            return new[] { ("left", -right), ("right", right), ("up", up), ("down", -up) };
        }

        /// The surface at p (normal n) is there and flat at this point: a short ray back onto it lands at the same plane and angle.
        static bool OnPlane(Vector3 q, Vector3 n)
        {
            var o = q + n * 0.2f;
            if (Physics.CheckSphere(o, 0.05f, ~0, NoTriggers)) return false;   // something in front of it (or the point is inside another body)
            return Physics.Raycast(o, -n, out var h, 0.3f, ~0, NoTriggers) && Mathf.Abs(h.distance - 0.2f) < 0.03f && Vector3.Angle(h.normal, n) < 5f;
        }

        static float Flat(Vector3 p, Vector3 n, Vector3 dir, float max)
        {
            float ok = 0f, t = 0.1f;
            while (t <= max)
            {
                if (!OnPlane(p + dir * t, n)) break;
                ok = t;
                t += t < 2f ? 0.1f : 0.25f;
            }
            return ok;
        }

        static string Front(Vector3 p, Vector3 n, float max)
        {
            var o = p + n * 0.25f;
            var what = n.y > 0.7f ? "free above" : "free in front";
            if (Physics.CheckSphere(o, 0.2f, ~0, NoTriggers)) return $"{what}: less than 0.45 m (something right there)";
            if (Physics.SphereCast(o, 0.2f, n, out var h, max, ~0, NoTriggers)) return $"{what} (a 0.4 m wide sweep): {F(h.distance + 0.45f)} m, until {Who(h.collider)}";
            return $"{what}: more than {F(max)} m";
        }

        // ── surface search ──

        sealed class Face
        {
            public Collider col; public Vector3 centre, n, u, v; public float w, h;   // u across (horizontal for walls), v up the wall
            public float dist;
        }

        static void Surfaces(JObject s, StringBuilder sb)
        {
            float minW = (float?)s["minW"] ?? 1f, minH = (float?)s["minH"] ?? 1f;
            var facing = ((string)s["facing"] ?? "any").ToLowerInvariant();
            bool standable = (bool?)s["standable"] ?? false;
            int limit = Mathf.Clamp((int?)s["limit"] ?? 12, 1, 40);
            float within = (float?)s["within"] ?? float.MaxValue;
            var near = AgentText.Vec(s["near"]);
            string nearWhat = "given point";
            if (near == null)
            {
                var cam = Camera.main;
                if (cam) { near = cam.transform.position; nearWhat = "main camera " + (global::Hot.PathOf(cam.gameObject)); }
                else if (SceneView.lastActiveSceneView != null) { near = SceneView.lastActiveSceneView.camera.transform.position; nearWhat = "Scene view camera"; }
                else { near = Vector3.zero; nearWhat = "origin"; }
            }

            var faces = new List<Face>();
            int colliders = 0, triggers = 0, moving = 0, terrains = 0, round = 0, tooBig = 0;
            long tris = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var c in Object.FindObjectsByType<Collider>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!c.enabled) continue;
                if (c.isTrigger) { triggers++; continue; }
                if (c.attachedRigidbody != null || c is CharacterController) { moving++; continue; }
                colliders++;
                switch (c)
                {
                    case BoxCollider b: BoxFaces(b, faces); break;
                    case MeshCollider m when m.sharedMesh != null:
                        if (tris > 2_000_000 || sw.ElapsedMilliseconds > 4000) { tooBig++; break; }
                        tris += MeshFaces(m, faces, minW * minH * 0.9f);
                        break;
                    case TerrainCollider: terrains++; break;
                    default: round++; break;
                }
            }
            bool Facing(Vector3 n) => facing switch { "wall" => Mathf.Abs(n.y) < 0.2f, "floor" => n.y > 0.8f, _ => n.y > -0.2f };
            var cands = faces.Where(f => Facing(f.n) && Fits(f.w, f.h, minW, minH, f.n)).ToList();
            foreach (var f in cands) f.dist = Vector3.Distance(near.Value, ClosestOnFace(f, near.Value));
            cands = cands.Where(f => f.dist <= within).OrderBy(f => f.dist).ToList();

            var found = new List<string>();
            var taken = new List<(Vector3 c, Vector3 n)>();
            int checkedN = 0;
            foreach (var f in cands)
            {
                if (found.Count >= limit || checkedN >= limit * 4 || sw.ElapsedMilliseconds > 8000) break;
                checkedN++;
                var clear = ClearRect(f, minW, minH, out float spacing, out float coverage);
                if (clear == null) continue;
                var (cu, cv, w, h) = clear.Value;
                var centre = f.centre + f.u * cu + f.v * cv;
                // the same spot again (a quad split in two triangles, two colliders back to back): once is enough
                if (taken.Any(x => Vector3.Distance(x.c, centre) < 0.5f && Vector3.Angle(x.n, f.n) < 10f)) continue;
                taken.Add((centre, f.n));
                bool wall = Mathf.Abs(f.n.y) < 0.3f;
                var notes = new List<string> { $"clear {F(w)}×{F(h)} m of the {F(f.w)}×{F(f.h)} m face ({Mathf.RoundToInt(coverage * 100)}% of it clear, sampled every {F(spacing)} m)" };
                bool ok = true;
                if (wall)
                {
                    var bottom = centre - f.v * (h / 2f);
                    var start = bottom + f.n * 0.5f + Vector3.up * 0.6f;
                    if (Physics.Raycast(start, Vector3.down, out var fl, 2.1f, ~0, NoTriggers) && fl.normal.y > 0.7f)
                        notes.Add($"floor in front: {F(bottom.y - fl.point.y)} m below its bottom edge ({Who(fl.collider)})");
                    else { notes.Add("floor in front: none within 1.5 m below its bottom edge"); ok = !standable; }
                }
                else if (f.n.y > 0.7f)
                {
                    bool slopeOk = Vector3.Angle(f.n, Vector3.up) <= 45f;
                    bool head = !Physics.Raycast(centre + f.n * 0.05f, Vector3.up, out var up, 1.9f, ~0, NoTriggers);
                    notes.Add((slopeOk ? "walkable" : "too steep") + (head ? ", headroom over 1.9 m" : $", headroom {F(up.distance)} m ({Who(up.collider)})"));
                    if (standable && (!slopeOk || !head)) ok = false;
                }
                if (!ok) continue;
                notes.Add(Front(centre, f.n, 10f));
                found.Add($"{found.Count + 1}. {Kind(f.n)} centre {V(centre)} normal {V(f.n)} — {Who(f.col)} · {F(f.dist)} m away\n   " + string.Join(" · ", notes));
            }
            sb.AppendLine($"surfaces at least {F(minW)}×{F(minH)} m, facing {facing}{(standable ? ", standable" : "")}: {found.Count} found, nearest first from {nearWhat} {V(near.Value)}");
            sb.AppendLine($"(searched {faces.Count} flat faces on {colliders} colliders; {cands.Count} big enough, {checkedN} checked by sampling; skipped {triggers} triggers, {moving} moving bodies"
                          + (terrains > 0 ? $", {terrains} terrains (ray-probe them)" : "") + (round > 0 ? $", {round} round colliders" : "") + (tooBig > 0 ? $", {tooBig} meshes over the time/size budget" : "") + ")");
            foreach (var l in found) sb.AppendLine(l);
            if (found.Count == 0 && cands.Count > 0) sb.AppendLine("faces that big exist, but none has that much clear, flat area" + (standable ? " with somewhere to stand" : ""));
        }

        static bool Fits(float w, float h, float minW, float minH, Vector3 n)
        {
            if (Mathf.Abs(n.y) < 0.3f) return w >= minW && h >= minH;
            return Mathf.Max(w, h) >= Mathf.Max(minW, minH) && Mathf.Min(w, h) >= Mathf.Min(minW, minH);   // a floor: either way round
        }

        static Vector3 ClosestOnFace(Face f, Vector3 p)
        {
            var d = p - f.centre;
            return f.centre + f.u * Mathf.Clamp(Vector3.Dot(d, f.u), -f.w / 2, f.w / 2) + f.v * Mathf.Clamp(Vector3.Dot(d, f.v), -f.h / 2, f.h / 2);
        }

        /// The surface's own axes: for a wall u is horizontal and v goes up; for a floor u, v follow world x and z.
        static (Vector3 u, Vector3 v) Basis(Vector3 n)
        {
            if (Mathf.Abs(n.y) > 0.7f) { var u = Vector3.ProjectOnPlane(Vector3.right, n).normalized; return (u, Vector3.Cross(n, u).normalized); }
            return (Vector3.Cross(Vector3.up, -n).normalized, Vector3.ProjectOnPlane(Vector3.up, n).normalized);
        }

        static void BoxFaces(BoxCollider b, List<Face> faces)
        {
            var t = b.transform;
            var axes = new[] { Vector3.right, Vector3.up, Vector3.forward };
            for (int k = 0; k < 3; k++)
                for (int sgn = -1; sgn <= 1; sgn += 2)
                {
                    var ax = axes[k] * sgn;
                    var centre = t.TransformPoint(b.center + Vector3.Scale(ax, b.size) * 0.5f);
                    var n = t.TransformDirection(ax);   // rotation only: faces of a box stay square to its axes
                    if (Vector3.Dot(t.TransformVector(ax), n) < 0) n = -n;   // mirrored by a negative scale
                    var e1 = t.TransformVector(Vector3.Scale(axes[(k + 1) % 3], b.size));
                    var e2 = t.TransformVector(Vector3.Scale(axes[(k + 2) % 3], b.size));
                    var (u, v) = Basis(n);
                    // the face's size along its own axes (exact for an unsheared box)
                    float w = Mathf.Abs(Vector3.Dot(e1, u)) + Mathf.Abs(Vector3.Dot(e2, u)), h = Mathf.Abs(Vector3.Dot(e1, v)) + Mathf.Abs(Vector3.Dot(e2, v));
                    faces.Add(new Face { col = b, centre = centre, n = n.normalized, u = u, v = v, w = w, h = h });
                }
        }

        /// Coplanar, connected triangles of a mesh collider as faces (their bounding rectangle in the plane); returns triangles read.
        static long MeshFaces(MeshCollider m, List<Face> faces, float minArea)
        {
            var mesh = m.sharedMesh;
            Vector3[] verts; int[] idx;
            try
            {
                using var data = Mesh.AcquireReadOnlyMeshData(mesh);
                var md = data[0];
                var vs = new Unity.Collections.NativeArray<Vector3>(md.vertexCount, Unity.Collections.Allocator.Temp);
                md.GetVertices(vs); verts = vs.ToArray(); vs.Dispose();
                var all = new List<int>();
                for (int s = 0; s < md.subMeshCount; s++)
                {
                    var desc = md.GetSubMesh(s);
                    if (desc.topology != MeshTopology.Triangles) continue;
                    var ia = new Unity.Collections.NativeArray<int>(desc.indexCount, Unity.Collections.Allocator.Temp);
                    md.GetIndices(ia, s); all.AddRange(ia); ia.Dispose();
                }
                idx = all.ToArray();
            }
            catch { return 0; }
            var M = m.transform.localToWorldMatrix;
            var w = new Vector3[verts.Length];
            for (int i = 0; i < verts.Length; i++) w[i] = M.MultiplyPoint3x4(verts[i]);
            // weld by position (UV seams split vertices) so connected triangles share ids
            var weld = new Dictionary<Vector3Int, int>();
            var id = new int[w.Length];
            for (int i = 0; i < w.Length; i++)
            {
                var key = Vector3Int.RoundToInt(w[i] * 500f);
                if (!weld.TryGetValue(key, out var k)) weld[key] = k = weld.Count;
                id[i] = k;
            }
            int triCount = idx.Length / 3;
            var groups = new Dictionary<(Vector3Int, int), List<int>>();
            var normals = new Vector3[triCount];
            for (int t = 0; t < triCount; t++)
            {
                var a = w[idx[t * 3]]; var b = w[idx[t * 3 + 1]]; var c = w[idx[t * 3 + 2]];
                var cr = Vector3.Cross(b - a, c - a);
                if (cr.sqrMagnitude < 1e-10f) continue;
                var n = cr.normalized; normals[t] = n;
                var key = (Vector3Int.RoundToInt(n * 40f), Mathf.RoundToInt(Vector3.Dot(n, a) * 20f));
                if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<int>();
                list.Add(t);
            }
            var parent = new int[weld.Count];
            int Find(int x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
            foreach (var g in groups.Values)
            {
                // area first: most groups are tiny
                float area = 0f;
                foreach (var t in g) area += Vector3.Cross(w[idx[t * 3 + 1]] - w[idx[t * 3]], w[idx[t * 3 + 2]] - w[idx[t * 3]]).magnitude / 2f;
                if (area < minArea) continue;
                foreach (var t in g) for (int j = 0; j < 3; j++) parent[id[idx[t * 3 + j]]] = id[idx[t * 3 + j]];
                foreach (var t in g) { int r0 = Find(id[idx[t * 3]]); for (int j = 1; j < 3; j++) { int r = Find(id[idx[t * 3 + j]]); if (r != r0) parent[r] = r0; } }
                foreach (var region in g.GroupBy(t => Find(id[idx[t * 3]])))
                {
                    var n = Vector3.zero; float ra = 0f;
                    foreach (var t in region) { var cr = Vector3.Cross(w[idx[t * 3 + 1]] - w[idx[t * 3]], w[idx[t * 3 + 2]] - w[idx[t * 3]]); n += cr; ra += cr.magnitude / 2f; }
                    if (ra < minArea) continue;
                    n.Normalize();
                    var (u, v) = Basis(n);
                    float u0 = float.MaxValue, u1 = float.MinValue, v0 = float.MaxValue, v1 = float.MinValue, d = 0f; int cnt = 0;
                    foreach (var t in region) for (int j = 0; j < 3; j++)
                    {
                        var p = w[idx[t * 3 + j]];
                        float pu = Vector3.Dot(p, u), pv = Vector3.Dot(p, v);
                        u0 = Mathf.Min(u0, pu); u1 = Mathf.Max(u1, pu); v0 = Mathf.Min(v0, pv); v1 = Mathf.Max(v1, pv); d += Vector3.Dot(p, n); cnt++;
                    }
                    d /= cnt;
                    var centre = u * ((u0 + u1) / 2f) + v * ((v0 + v1) / 2f) + n * d;
                    faces.Add(new Face { col = m, centre = centre, n = n, u = u, v = v, w = u1 - u0, h = v1 - v0 });
                }
            }
            return triCount;
        }

        /// The biggest clear, flat rectangle of at least minW × minH on the face, from a grid of probes: (centre offset u, v, width, height).
        static (float cu, float cv, float w, float h)? ClearRect(Face f, float minW, float minH, out float spacing, out float coverage)
        {
            spacing = Mathf.Max(0.2f, Mathf.Max(f.w, f.h) / 30f);
            int nu = Mathf.Max(1, Mathf.FloorToInt(f.w / spacing)), nv = Mathf.Max(1, Mathf.FloorToInt(f.h / spacing));
            float su = f.w / nu, sv = f.h / nv;
            var ok = new bool[nv, nu];
            int clear = 0;
            for (int y = 0; y < nv; y++)
                for (int x = 0; x < nu; x++)
                {
                    var q = f.centre + f.u * (-f.w / 2 + su * (x + 0.5f)) + f.v * (-f.h / 2 + sv * (y + 0.5f));
                    if (ok[y, x] = OnPlane(q, f.n)) clear++;
                }
            coverage = clear / (float)(nu * nv);
            bool wall = Mathf.Abs(f.n.y) < 0.3f;
            // largest all-clear rectangle that is big enough: histogram of clear runs per row
            var hist = new int[nu];
            float best = 0f; (float, float, float, float)? res = null;
            for (int y = 0; y < nv; y++)
            {
                for (int x = 0; x < nu; x++) hist[x] = ok[y, x] ? hist[x] + 1 : 0;
                for (int x = 0; x < nu; x++)
                {
                    if (hist[x] == 0) continue;
                    int hgt = int.MaxValue;
                    for (int x2 = x; x2 < nu && hist[x2] > 0; x2++)
                    {
                        hgt = Math.Min(hgt, hist[x2]);
                        float rw = (x2 - x + 1) * su, rh = hgt * sv;
                        bool fits = wall ? rw >= minW - 0.01f && rh >= minH - 0.01f : Fits(rw + 0.01f, rh + 0.01f, minW, minH, f.n);
                        if (!fits || rw * rh <= best) continue;
                        best = rw * rh;
                        float cu = -f.w / 2 + su * x + rw / 2, cv = -f.h / 2 + sv * (y - hgt + 1) + rh / 2;
                        res = (cu, cv, rw, rh);
                    }
                }
            }
            return res;
        }
    }
}
