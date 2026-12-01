using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace FlexLab.Live
{
    /// `inspect {lights:true}`: what lights an object or a point — each light that reaches it (type, intensity, colour, range,
    /// distance, attenuation there, shadows, culling mask, what blocks it), the ambient and environment light, fog, and the
    /// post-processing that changes final colours (tonemapping, exposure, colour adjustments) from the Volumes that apply.
    static class AgentLights
    {
        static string F(float f) => AgentInspect.F(f);
        static string V(Vector3 v) => AgentText.V(v);
        static string C(Color c) => $"rgba({F(c.r)}, {F(c.g)}, {F(c.b)}, {F(c.a)})";

        public static string Run(GameObject go, Vector3? point)
        {
            var sb = new StringBuilder();
            Vector3 p; int layer = 0; Renderer r = null; uint renderingLayers = uint.MaxValue;
            var own = new HashSet<Collider>();
            if (go != null)
            {
                r = go.GetComponent<Renderer>();
                var rs = go.GetComponentsInChildren<Renderer>(false);
                if (r == null && rs.Length > 0) r = rs[0];
                if (rs.Length > 0) { var b = rs[0].bounds; foreach (var x in rs.Skip(1)) b.Encapsulate(x.bounds); p = point ?? b.center; }
                else p = point ?? go.transform.position;
                layer = (r != null ? r.gameObject : go).layer;
                if (r != null) renderingLayers = r.renderingLayerMask;
                foreach (var c in go.GetComponentsInChildren<Collider>()) own.Add(c);
                sb.AppendLine($"# light at {(global::Hot.PathOf(go))} — point {V(p)}{(point == null && rs.Length > 0 ? " (centre of its renderers)" : "")}, layer {LayerMask.LayerToName(layer)}");
                if (r != null)
                {
                    var lm = r.lightmapIndex >= 0 && r.lightmapIndex < 0xFFFE ? $"lightmapped (index {r.lightmapIndex})" : "not lightmapped";
                    sb.AppendLine($"renderer {r.GetType().Name} on {(global::Hot.PathOf(r.gameObject))}: receives shadows {r.receiveShadows}, casts {r.shadowCastingMode}, light probes {r.lightProbeUsage}, {lm}, rendering layers {r.renderingLayerMask}"
                                  + $" · material {(r.sharedMaterial ? r.sharedMaterial.name + " (" + (r.sharedMaterial.shader ? r.sharedMaterial.shader.name : "no shader") + ")" : "None")}");
                }
            }
            else { p = point.Value; sb.AppendLine($"# light at point {V(p)}"); }

            var rp = GraphicsSettings.currentRenderPipeline;
            bool urp = rp != null && rp.GetType().Name.Contains("Universal");
            if (urp)
            {
                var extra = new List<string>();
                foreach (var n in new[] { "maxAdditionalLightsCount", "additionalLightsRenderingMode", "supportsMainLightShadows", "supportsAdditionalLightShadows", "shadowDistance" })
                    if (AgentInspect.Get(rp, n) is object v) extra.Add($"{n} {AgentInspect.Plain(v)}");
                sb.AppendLine($"pipeline: URP {AgentText.Ref(rp)} · " + string.Join(" · ", extra));
            }
            else sb.AppendLine("pipeline: " + (rp == null ? "built-in" : rp.GetType().Name));

            var reach = new List<(float score, string line)>();
            var not = new List<string>();
            var sun = RenderSettings.sun;
            foreach (var l in Object.FindObjectsByType<Light>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                var name = $"{l.type} {(global::Hot.PathOf(l.gameObject))}";
                if (!l.isActiveAndEnabled) { not.Add(name + ": off"); continue; }
                if (l.intensity <= 0) { not.Add(name + ": intensity 0"); continue; }
                bool masked = (l.cullingMask & (1 << layer)) == 0;
                bool layersOff = (l.renderingLayerMask & renderingLayers) == 0;
                float dist = 0f, atten = 1f; string geo; Vector3 toLight;
                if (l.type == LightType.Directional) { toLight = -l.transform.forward; geo = $"direction {V(l.transform.forward)}"; }
                else
                {
                    var d = l.transform.position - p; dist = d.magnitude; toLight = dist > 1e-4f ? d / dist : Vector3.up;
                    if (l.type == LightType.Point || l.type == LightType.Spot)
                    {
                        if (dist > l.range) { not.Add($"{name}: out of range ({F(dist)} m, range {F(l.range)})"); continue; }
                        // URP's distance attenuation: 1/d² faded smoothly to 0 at the range
                        float d2 = Mathf.Max(dist * dist, 1e-4f), f = d2 / (l.range * l.range), smooth = Mathf.Clamp01(1 - f * f);
                        atten = urp ? (1f / d2) * smooth * smooth : Mathf.Clamp01(1f / (1f + 25f * f));
                        if (l.type == LightType.Spot)
                        {
                            float cosOuter = Mathf.Cos(l.spotAngle * 0.5f * Mathf.Deg2Rad), cosInner = Mathf.Cos(l.innerSpotAngle * 0.5f * Mathf.Deg2Rad);
                            float cos = Vector3.Dot(l.transform.forward, -toLight);
                            if (cos < cosOuter) { not.Add($"{name}: outside its cone ({F(Mathf.Acos(Mathf.Clamp(cos, -1, 1)) * Mathf.Rad2Deg)}° off axis, cone {F(l.spotAngle)}°)"); continue; }
                            float inv = 1f / Mathf.Max(cosInner - cosOuter, 0.001f), a = Mathf.Clamp01(cos * inv - cosOuter * inv);
                            atten *= a * a;
                        }
                        geo = $"at {V(l.transform.position)}, {F(dist)} m away, range {F(l.range)}" + (l.type == LightType.Spot ? $", cone {F(l.spotAngle)}° (inner {F(l.innerSpotAngle)}°)" : "");
                    }
                    else geo = $"area light at {V(l.transform.position)}, {F(dist)} m away (baked only)";
                }
                // what stands between (colliders, as a stand-in for shadow casters)
                string blocked = "";
                var hits = Physics.RaycastAll(p, toLight, l.type == LightType.Directional ? 1000f : dist, ~0, QueryTriggerInteraction.Ignore)
                    .Where(h => !own.Contains(h.collider) && h.distance > 0.02f).OrderBy(h => h.distance).ToList();
                if (hits.Count > 0) blocked = $" · blocked by {(global::Hot.PathOf(hits[0].collider.gameObject))} {F(hits[0].distance)} m from the point" + (l.shadows == LightShadows.None ? " (its shadows are off: light passes)" : " (in its shadow)");
                var bake = l.lightmapBakeType == LightmapBakeType.Baked ? " · Baked: reaches lit objects through lightmaps/probes only" : l.lightmapBakeType == LightmapBakeType.Mixed ? " · Mixed" : "";
                var line = $"- {name}{(l == sun ? " (the sun)" : "")}: intensity {F(l.intensity)}, colour {C(l.color)}{(l.useColorTemperature ? $" × {F(l.colorTemperature)} K" : "")}, {geo}"
                         + (l.type == LightType.Directional ? "" : $" · attenuation here {F(atten)} → {F(l.intensity * atten)}")
                         + $" · shadows {l.shadows}{(l.shadows != LightShadows.None ? $" (strength {F(l.shadowStrength)})" : "")}"
                         + (masked ? $" · its culling mask EXCLUDES layer {LayerMask.LayerToName(layer)}: it doesn't light this" : " · culling mask includes the layer")
                         + (layersOff ? " · rendering layers don't match the renderer's: it doesn't light this" : "") + bake + blocked + $" · render mode {l.renderMode}";
                reach.Add((masked || layersOff ? -1 : l.intensity * atten, line));
            }
            sb.AppendLine(reach.Count == 0 ? "lights that reach it: none" : $"lights that reach it ({reach.Count}, strongest first):");
            foreach (var x in reach.OrderByDescending(x => x.score)) sb.AppendLine(x.line);
            if (not.Count > 0) sb.AppendLine("not reaching it: " + string.Join("; ", not.Take(12)) + (not.Count > 12 ? $"; … {not.Count - 12} more" : ""));

            // ambient, environment, fog
            var amb = RenderSettings.ambientMode switch
            {
                AmbientMode.Flat => $"flat colour {C(RenderSettings.ambientLight)}",
                AmbientMode.Trilight => $"gradient sky {C(RenderSettings.ambientSkyColor)} / equator {C(RenderSettings.ambientEquatorColor)} / ground {C(RenderSettings.ambientGroundColor)}",
                _ => $"from the skybox, intensity {F(RenderSettings.ambientIntensity)}",
            };
            sb.AppendLine($"ambient: {amb}");
            sb.AppendLine($"environment: skybox {(RenderSettings.skybox ? AgentText.Ref(RenderSettings.skybox) : "None")} · reflections {RenderSettings.defaultReflectionMode}, intensity {F(RenderSettings.reflectionIntensity)}, bounces {RenderSettings.reflectionBounces}");
            sb.AppendLine(RenderSettings.fog ? $"fog: {RenderSettings.fogMode}, colour {C(RenderSettings.fogColor)}" + (RenderSettings.fogMode == FogMode.Linear ? $", {F(RenderSettings.fogStartDistance)}–{F(RenderSettings.fogEndDistance)} m" : $", density {F(RenderSettings.fogDensity)}") : "fog: off");

            // post-processing that changes final colours, as the main camera sees it
            var cam = Camera.main;
            if (cam != null)
            {
                var dataType = Type.GetType("UnityEngine.Rendering.Universal.UniversalAdditionalCameraData, Unity.RenderPipelines.Universal.Runtime");
                var data = dataType != null ? cam.GetComponent(dataType) : null;
                bool post = !(AgentInspect.Get(data, "renderPostProcessing") is bool pp) || pp;
                int mask = AgentInspect.Get(data, "volumeLayerMask") is LayerMask lm2 ? lm2.value : 1;
                var trig = AgentInspect.Get(data, "volumeTrigger") is Transform tr && tr ? tr : cam.transform;
                sb.AppendLine($"post-processing for the main camera {(global::Hot.PathOf(cam.gameObject))}: " + (post ? "on" : "OFF on this camera (volumes below don't apply)") + $", HDR {cam.allowHDR}");
                var vs = new StringBuilder();
                AgentInspect.Volumes(trig.position, mask, vs);
                sb.Append(vs.ToString().Replace("\n    ", "\n  ").Replace("    volumes", "  volumes"));
            }
            else
            {
                sb.AppendLine("post-processing: no main camera now (the game may spawn it in Play) — the Volumes at the point, on any layer:");
                var vs = new StringBuilder();
                AgentInspect.Volumes(p, ~0, vs);
                sb.Append(vs.ToString().Replace("\n    ", "\n  ").Replace("    volumes", "  volumes"));
            }
            var text = sb.ToString();
            if (urp && !text.Contains("Tonemapping:")) sb.AppendLine("tonemapping: no active Volume sets it (None: colours are not tonemapped)");
            if (urp && !text.Contains("postExposure")) sb.AppendLine("exposure: no active Volume sets postExposure (0)");
            sb.AppendLine("(attenuation: URP's 1/d² with a smooth fade to the range, and the spot cone; blocking: colliders on the way, as a stand-in for shadow casters)");
            return sb.ToString();
        }
    }
}
