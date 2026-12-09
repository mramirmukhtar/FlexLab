// UI event relays for hot editing: one hidden component per EventSystems interface, so a class that gets IPointerClickHandler (and the
// like) during Play receives those events on objects already in the game. One interface per relay: a relay that took every event would
// catch drags and clicks meant for a parent (a ScrollRect). FlexLab compiles this file itself (a "~" folder is invisible to Unity).
using UnityEngine;
using UnityEngine.EventSystems;

namespace FlexLab.Live.HotRuntime
{
    [AddComponentMenu("")] public sealed class HotEvt_IPointerEnterHandler : MonoBehaviour, IPointerEnterHandler { public void OnPointerEnter(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnPointerEnter", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IPointerExitHandler : MonoBehaviour, IPointerExitHandler { public void OnPointerExit(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnPointerExit", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IPointerDownHandler : MonoBehaviour, IPointerDownHandler { public void OnPointerDown(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnPointerDown", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IPointerUpHandler : MonoBehaviour, IPointerUpHandler { public void OnPointerUp(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnPointerUp", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IPointerClickHandler : MonoBehaviour, IPointerClickHandler { public void OnPointerClick(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnPointerClick", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IPointerMoveHandler : MonoBehaviour, IPointerMoveHandler { public void OnPointerMove(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnPointerMove", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IInitializePotentialDragHandler : MonoBehaviour, IInitializePotentialDragHandler { public void OnInitializePotentialDrag(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnInitializePotentialDrag", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IBeginDragHandler : MonoBehaviour, IBeginDragHandler { public void OnBeginDrag(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnBeginDrag", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IDragHandler : MonoBehaviour, IDragHandler { public void OnDrag(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnDrag", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IEndDragHandler : MonoBehaviour, IEndDragHandler { public void OnEndDrag(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnEndDrag", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IDropHandler : MonoBehaviour, IDropHandler { public void OnDrop(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnDrop", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IScrollHandler : MonoBehaviour, IScrollHandler { public void OnScroll(PointerEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnScroll", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IUpdateSelectedHandler : MonoBehaviour, IUpdateSelectedHandler { public void OnUpdateSelected(BaseEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnUpdateSelected", e); }
    [AddComponentMenu("")] public sealed class HotEvt_ISelectHandler : MonoBehaviour, ISelectHandler { public void OnSelect(BaseEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnSelect", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IDeselectHandler : MonoBehaviour, IDeselectHandler { public void OnDeselect(BaseEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnDeselect", e); }
    [AddComponentMenu("")] public sealed class HotEvt_IMoveHandler : MonoBehaviour, IMoveHandler { public void OnMove(AxisEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnMove", e); }
    [AddComponentMenu("")] public sealed class HotEvt_ISubmitHandler : MonoBehaviour, ISubmitHandler { public void OnSubmit(BaseEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnSubmit", e); }
    [AddComponentMenu("")] public sealed class HotEvt_ICancelHandler : MonoBehaviour, ICancelHandler { public void OnCancel(BaseEventData e) => FlexLab.Live.Hot.HotReload.Send(this, "OnCancel", e); }
}
