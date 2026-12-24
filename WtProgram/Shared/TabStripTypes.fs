namespace Bemo
open System
open System.Drawing

type Tab = Tab of IntPtr

and TabInfo = {
    text: string
    iconSmall: Icon
    iconBig: Icon
    // Geometry is available without asking the application to paint a preview.
    previewSize: unit -> Sz
    preview: unit -> Img
    isRenamed: bool
}

and TabDragInfo = {
    tab: Tab
    tabOffset: Pt
    imageOffset: Pt
    // Source image geometry; None preserves the legacy top-edge drop path.
    previewWindowOffset: Pt option
    tabInfo: TabInfo
    // Multi-select drag continuation: source group hwnd + selection snapshot
    // (excluding the dragged tab) so the target group's dragEnter can move
    // the selected tabs across along with the dragged tab.
    // Drag-owned parking survives removal/destruction of the source group.
    parkWindow: IntPtr -> unit
    restoreParked: unit -> unit
    retainSource: unit -> IDisposable
    sourceGroupHwnd: IntPtr
    selectedHwnds: List<IntPtr>
    transferOrder: Tab list
    // Source display order within the pivot's pin/alignment/edge band only;
    // independent of transferOrder's activation policy and carried selection.
    sourceSelectionOrder: Tab list
    // Snap on drag-detach (Desktop.dragDrop): what the source group knew at
    // drag start. dragExit removes the tabs from the source before the drop,
    // and a source whose tabs all left may already be gone by then.
    //   sourceSnapTabMarginMode: the source group's per-group snap margin.
    //   sourceTabAligns: alignment of the dragged tab and each selected tab.
    // Immutable readers remain valid after the source group releases its cache.
    // Restore dimensions include the external frame before dragExit parks the window.
    sourceFrameMargins: Map<IntPtr, int -> int * int * int * int>
    sourceRestoreSize: Sz
    sourceSnapMonitor: IntPtr
    sourceSnapGeometry: SnapGeometry.DropSnapSource option
    sourceWindowGeometry: Map<IntPtr, TabEdges.DragWindowGeometry>
    sourceSnapTabMarginMode: string
    //   sourceLockWindowPosition: the source group's per-group lock. A tab
    //   dragged out keeps it, so a window that could not be moved does not
    //   suddenly become movable by being detached.
    sourceToolbarPosition: string option
    sourceTabBarVisibility: bool option
    sourceLockWindowPosition: bool
    sourceTabAligns: List<TabAlign>
    sourceCenteredTabEdges: Set<TabEdges.Edge>
    sourceTabEdges: Map<IntPtr, TabEdges.Edge>
    }

and TabStripPlacment = {
    showInside: bool
    bounds: Rect
    // DPI scale of the monitor this placement was computed for (1.0 = 100%).
    // It travels WITH the placement so the strip's own drawing constants use
    // the exact factor that produced `bounds`; deriving it a second time from
    // a different rectangle could disagree at a monitor boundary and leave the
    // box and its contents at different scales.
    scale: float
    }

and TabPart =
    | TabBackground
    | TabIcon
    | TabClose
    | TabPin

and TabDirection =
    | TabUp
    | TabDown

and TabAlign =
    | TopLeft
    | TopRight

and TabDock =
    | TabDockTop
    | TabDockBottom
    | TabDockLeft
    | TabDockRight

and TabAppearanceInfo = {
    tabHeight: int
    tabMaxWidth: int
    tabPinnedTabWidth: int
    tabPinnedTabWidthIcon: bool
    tabOverlap: int
    tabHeightOffset : int
    tabIndentFlipped : int
    tabIndentFlippedRight : int
    tabIndentNormal : int
    tabIndentNormalRight : int
    addTabButtonNormalTabColor : Color
    addTabButtonNormalTextColor : Color
    addTabButtonNormalBorderColor : Color
    addTabButtonMouseOverTabColor : Color
    addTabButtonMouseOverTextColor : Color
    addTabButtonMouseOverBorderColor : Color
    closeAllTabsButtonNormalTabColor : Color
    closeAllTabsButtonNormalTextColor : Color
    closeAllTabsButtonNormalBorderColor : Color
    closeAllTabsButtonMouseOverTabColor : Color
    closeAllTabsButtonMouseOverTextColor : Color
    closeAllTabsButtonMouseOverBorderColor : Color
    tabNormalTextColor : Color
    tabSelectedTextColor : Color
    tabMouseOverTextColor : Color
    tabActiveTextColor : Color
    tabFlashTextColor : Color
    // Empty means inherit the normal tab color without persisting a default.
    tabBarBackgroundColor: Color
    tabBarBorderColor: Color
    tabNormalTabColor: Color
    tabSelectedTabColor: Color
    tabMouseOverTabColor: Color
    tabActiveTabColor: Color
    tabFlashTabColor: Color
    tabNormalBorderColor: Color
    tabSelectedBorderColor: Color
    tabMouseOverBorderColor: Color
    tabActiveBorderColor: Color
    tabFlashBorderColor: Color
    // Outline of a tab: one of the English TabShape names ("S-curve" is the
    // original look). Always read through TabShape.normalize, so an unknown
    // value draws the original shape.
    tabShape: string
    } with

    member this.tabBarBackground = if this.tabBarBackgroundColor.IsEmpty then this.tabNormalTabColor else this.tabBarBackgroundColor
    member this.tabBarBorder = if this.tabBarBorderColor.IsEmpty then this.tabNormalBorderColor else this.tabBarBorderColor
