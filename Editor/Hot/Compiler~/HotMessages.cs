// Unity message relay for hot editing. Unity won't attach components from editor assemblies to objects, so
// FlexLab compiles this file itself (a folder with "~" is invisible to Unity) into a regular assembly when first needed.
using UnityEngine;

namespace FlexLab.Live.HotRuntime
{
    /// Hidden relay: Unity doesn't know about messages (Start, OnTriggerEnter…) that appeared in a class during Play,
    /// so FlexLab attaches this component to such objects, and it forwards the messages to the new code. Not saved.
    [AddComponentMenu("")]
    public sealed class HotMessages : MonoBehaviour
    {
        void Start() => FlexLab.Live.Hot.HotReload.Send(this, "Start", null);
        void OnDisable() => FlexLab.Live.Hot.HotReload.Send(this, "OnDisable", null);
        void OnDestroy() => FlexLab.Live.Hot.HotReload.Send(this, "OnDestroy", null);
        void OnTriggerEnter(Collider c) => FlexLab.Live.Hot.HotReload.Send(this, "OnTriggerEnter", c);
        void OnTriggerStay(Collider c) => FlexLab.Live.Hot.HotReload.Send(this, "OnTriggerStay", c);
        void OnTriggerExit(Collider c) => FlexLab.Live.Hot.HotReload.Send(this, "OnTriggerExit", c);
        void OnCollisionEnter(Collision c) => FlexLab.Live.Hot.HotReload.Send(this, "OnCollisionEnter", c);
        void OnCollisionStay(Collision c) => FlexLab.Live.Hot.HotReload.Send(this, "OnCollisionStay", c);
        void OnCollisionExit(Collision c) => FlexLab.Live.Hot.HotReload.Send(this, "OnCollisionExit", c);
        void OnTriggerEnter2D(Collider2D c) => FlexLab.Live.Hot.HotReload.Send(this, "OnTriggerEnter2D", c);
        void OnTriggerStay2D(Collider2D c) => FlexLab.Live.Hot.HotReload.Send(this, "OnTriggerStay2D", c);
        void OnTriggerExit2D(Collider2D c) => FlexLab.Live.Hot.HotReload.Send(this, "OnTriggerExit2D", c);
        void OnCollisionEnter2D(Collision2D c) => FlexLab.Live.Hot.HotReload.Send(this, "OnCollisionEnter2D", c);
        void OnCollisionStay2D(Collision2D c) => FlexLab.Live.Hot.HotReload.Send(this, "OnCollisionStay2D", c);
        void OnCollisionExit2D(Collision2D c) => FlexLab.Live.Hot.HotReload.Send(this, "OnCollisionExit2D", c);
        void OnControllerColliderHit(ControllerColliderHit h) => FlexLab.Live.Hot.HotReload.Send(this, "OnControllerColliderHit", h);
        void OnParticleCollision(GameObject o) => FlexLab.Live.Hot.HotReload.Send(this, "OnParticleCollision", o);
        void OnJointBreak(float f) => FlexLab.Live.Hot.HotReload.Send(this, "OnJointBreak", f);
        void OnMouseDown() => FlexLab.Live.Hot.HotReload.Send(this, "OnMouseDown", null);
        void OnMouseUp() => FlexLab.Live.Hot.HotReload.Send(this, "OnMouseUp", null);
        void OnMouseUpAsButton() => FlexLab.Live.Hot.HotReload.Send(this, "OnMouseUpAsButton", null);
        void OnMouseEnter() => FlexLab.Live.Hot.HotReload.Send(this, "OnMouseEnter", null);
        void OnMouseExit() => FlexLab.Live.Hot.HotReload.Send(this, "OnMouseExit", null);
        void OnMouseOver() => FlexLab.Live.Hot.HotReload.Send(this, "OnMouseOver", null);
        void OnMouseDrag() => FlexLab.Live.Hot.HotReload.Send(this, "OnMouseDrag", null);
        void OnBecameVisible() => FlexLab.Live.Hot.HotReload.Send(this, "OnBecameVisible", null);
        void OnBecameInvisible() => FlexLab.Live.Hot.HotReload.Send(this, "OnBecameInvisible", null);
        void OnApplicationFocus(bool f) => FlexLab.Live.Hot.HotReload.Send(this, "OnApplicationFocus", f);
        void OnApplicationPause(bool p) => FlexLab.Live.Hot.HotReload.Send(this, "OnApplicationPause", p);
        void OnTransformParentChanged() => FlexLab.Live.Hot.HotReload.Send(this, "OnTransformParentChanged", null);
        void OnTransformChildrenChanged() => FlexLab.Live.Hot.HotReload.Send(this, "OnTransformChildrenChanged", null);
    }
}
