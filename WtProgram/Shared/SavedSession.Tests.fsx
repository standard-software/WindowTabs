// The whole journey - a screen full of groups, the program's own save, real
// settings JSON, the program's own load, and back onto the screen - run
// without starting WindowTabs.
//
//   dotnet fsi WtProgram/Shared/SavedSession.Tests.fsx
//
// Load production restore decisions and verify ordering, identity and round trips.
//
// What is still not exercised here: the handful of lines in Program.fs that
// read a live window's rectangle and the global per-window maps, and that turn
// the record below into the closed-tab cache's own type. Everything that
// decides anything is on this side of that line.

#r "../../Newtonsoft.Json.dll"
#load "TabOrder.fs"
#load "SavedTabState.fs"
#load "AppPath.fs"
#load "StoreAppPolicy.fs"
#load "RestorePosition.fs"
#load "SavedSession.fs"
#load "ClosedTabClaim.fs"

open System
open Newtonsoft.Json.Linq
open Bemo
open Bemo.SavedTabState
open Bemo.SavedSession

let mutable failures = 0
let mutable checks = 0

let ok name = checks <- checks + 1; printfn "  ok   %s" name
let bad name detail =
    checks <- checks + 1
    failures <- failures + 1
    printfn "  FAIL %s\n       %s" name detail

let is name expected actual =
    if expected = actual then ok name
    else bad name (sprintf "expected %A\n       got      %A" expected actual)

let isTrue name actual = is name true actual

// ---------------------------------------------------------------- fixtures --

let hwnd (n: int) = IntPtr(n)

let editor = @"C:\Fixtures\editor.exe"
let terminal = @"C:\Fixtures\terminal.exe"
let browser = @"C:\Fixtures\browser.exe"

// A rectangle 100 wide and 100 high whose top left corner is where it is put,
// so its centre is 50 in from each corner.
let at (x: int) (y: int) = Some(x, y, 100, 100)

let tab (h: int) (exe: string) (title: string) =
    { ofHwnd (hwnd h) with exePath = Some(exe); windowTitle = Some(title) }

let liveWindow (h: int) (exe: string) (title: string) (rect: (int * int * int * int) option) =
    let w : LiveWindow = { handle = hwnd h; canRestoreClosedTab=true; canMatchByTitle=true; exePath = exe; title = title; center = centerOfRect rect; positionTrusted=true; scale=1.0; desktop=None }
    w

// The program's own save, driven from a description of a screen rather than
// from a desktop. `write` is the function saveTabGroupsToSettings calls, and
// the function passed to it is the only thing the desktop is needed for: what
// the program knows about one live window.
let saveScreen (groups: (SavedTab list * string option * string option * PendingTab list) list) =
    let byHandle =
        groups
        |> List.collect (fun (ts, _, _, _) -> ts)
        |> List.map (fun t -> t.hwnd, t)
        |> Map.ofList
    write
        (fun h -> byHandle.TryFind(h))
        (groups |> List.map (fun (ts, pos, margin, seeds) ->
            let g : GroupToSave =
                { stripOrder = ts |> List.map (fun t -> t.hwnd)
                  mirrorOrder = ts |> List.map (fun t -> t.hwnd)
                  seeds = seeds
                  centeredTabEdges = []
                  tabBarVisibility = None; toolbarPosition = None
                  tabPosition = pos
                  snapMargin = margin; lockPosition = None; desktop = None }
            g))

let group ts pos margin = (ts, pos, margin, [])
let asText (a: JArray) = a.ToString()
// The journey the settings file makes across a restart: written, serialized,
// parsed again by whatever reads settings.json, and taken apart by the load.
let loadText (s: string) = read (JArray.Parse(s))

let seedMaxAgeDays = 30.0
let closedTabMaxAgeDays = 8.0
let closedTabSaveLimit = 50

let now = DateTime(2000, 1, 1)
let daysAgo (d: float) = now.AddDays(-d)

let planOf (groups: SavedGroup list) (live: LiveWindow list) =
    plan now seedMaxAgeDays closedTabMaxAgeDays groups live

let titlesOf (tabs: SavedTab list) = tabs |> List.map (fun t -> t.windowTitle |> Option.defaultValue "?")

printfn "SavedSession checks"
printfn ""

// ---------------------------------------------------------------------------

printfn "1. A screen of two groups goes into the file and comes back out of it."
printfn "   Not a record and its JSON - the groups, their order, their settings"
printfn "   and every tab's state, through the program's own save and load."

let editorTabs = [
    { tab 0x101 editor "title-notes" with
        align = Some(AlignLeft); isPinned = true
        renamedTabName = Some("alias-notes"); rect = at 0 0 }
    { tab 0x102 editor "title-todo" with align = Some(AlignLeft); rect = at 200 0 }
    // No alignment of its own: it follows whichever side the group is set to.
    { tab 0x104 terminal "title-terminal-2" with rect = at 600 0 }
    { tab 0x105 browser "title-docs" with align = Some(AlignRight); isPinned = true; rect = at 800 0 }
    { tab 0x103 terminal "title-terminal-1" with
        align = Some(AlignRight); rect = at 400 0
        fillColor = Some("112233FF"); underlineColor = Some("445566CC")
        borderColor = Some("778899AA") } ]

let mailTabs = [
    { tab 0x201 browser "title-mail" with align = Some(AlignLeft) }
    { tab 0x202 browser "title-calendar" with align = Some(AlignLeft); renamedTabName = Some("alias-calendar") } ]

let screenText =
    asText (saveScreen [ group editorTabs (Some("TopLeft")) (Some(SnapTabMarginMode.windowTabs))
                         group mailTabs (Some("TopRight")) (Some(SnapTabMarginMode.none)) ])
let loaded = loadText screenText

is "both groups come back" 2 (List.length loaded)
is "the first group's tabs, in the order they are drawn in" editorTabs loaded.[0].windows
is "the second group's" mailTabs loaded.[1].windows
is "the first group's tab position" (Some("TopLeft")) loaded.[0].tabPosition
is "and its snap margin" (Some(SnapTabMarginMode.windowTabs)) loaded.[0].snapMargin
is "the second group's tab position" (Some("TopRight")) loaded.[1].tabPosition
is "and its snap margin" (Some(SnapTabMarginMode.none)) loaded.[1].snapMargin

printfn ""
printfn "2. Nothing is invented. A tab that had no alignment of its own has"
printfn "   none afterwards either: an absent alignment means \"whichever side"
printfn "   this group is set to\", and writing the side it happens to be drawn"
printfn "   on would nail it there and stop the group's tabPosition moving it."
is "the tab with no alignment still has none" None loaded.[0].windows.[2].align
isTrue "and the file holds no alignment key for it"
    (isNull ((JArray.Parse(screenText).[0].["windows"].[2] :?> JObject).Property("tabAlignment")))
is "nor is a pin invented" false loaded.[0].windows.[1].isPinned
is "nor a name" None loaded.[0].windows.[1].renamedTabName

printfn ""
printfn "3. The order the tabs are written in is the strip's, and the strip's"
printfn "   snapshot and the group's mirror of it are BOTH consulted: the"
printfn "   snapshot does not hold a window added moments ago, and the mirror"
printfn "   goes stale after a pin/unpin normalization."
is "the mirror's extra window is kept, at the end"
    [hwnd 1; hwnd 2; hwnd 3] (mergedOrder [hwnd 1; hwnd 2] [hwnd 2; hwnd 3])
is "and the snapshot decides the order of the ones both know"
    [hwnd 2; hwnd 1] (mergedOrder [hwnd 2; hwnd 1] [hwnd 1; hwnd 2])
is "no window is written twice" [hwnd 1; hwnd 2] (mergedOrder [hwnd 1; hwnd 2] [hwnd 1; hwnd 2])
let mixedOrder =
    let a, b, c = tab 1 editor "a", tab 2 editor "b", tab 3 editor "c"
    let byHandle = [a; b; c] |> List.map (fun t -> t.hwnd, t) |> Map.ofList
    let g : GroupToSave =
        { stripOrder = [hwnd 3; hwnd 1]; mirrorOrder = [hwnd 1; hwnd 2]
          seeds = []; centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None; lockPosition = None; desktop = None }
    (read (write (fun h -> byHandle.TryFind(h)) [g])).[0].windows
is "which is what the save writes" ["c"; "a"; "b"] (titlesOf mixedOrder)
let deadHandle =
    let g : GroupToSave =
        { stripOrder = [hwnd 1; hwnd 2]; mirrorOrder = []
          seeds = []; centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None; lockPosition = None; desktop = None }
    read (write (fun h -> if h = hwnd 1 then Some(tab 1 editor "a") else None) [g])
is "a handle that is no longer a window is left out" ["a"] (titlesOf deadHandle.[0].windows)

printfn ""
printfn "4. Windows that have not started yet. Their entries are held in"
printfn "   memory and written back at every save, at the index they held -"
printfn "   without that, the save that fires ten seconds after a reboot would"
printfn "   replace a group's record with whatever is running by then, which"
printfn "   is nothing."
let seedOf (rank: int) (t: SavedTab) =
    let p : PendingTab = { tab = { t with seedSince = Some(daysAgo 1.0) }; rank = rank; isRestoreSeed = true }
    p
let withSeeds =
    saveScreen [ (editorTabs |> List.filter (fun t -> t.hwnd = hwnd 0x101),
                  Some("TopLeft"), Some(SnapTabMarginMode.windowTabs),
                  [ seedOf 1 editorTabs.[1]; seedOf 3 editorTabs.[3] ]) ]
let seededBack = (loadText (asText withSeeds)).[0].windows
is "the group comes back with its waiting entries in place"
    ["title-notes"; "title-todo"; "title-docs"] (titlesOf seededBack)
is "and they keep the state they were saved with"
    (Some(AlignRight), true) (seededBack.[2].align, seededBack.[2].isPinned)
let pastTheEnd =
    let p : PendingTab = { tab = tab 0x999 browser "late"; rank = 9; isRestoreSeed = true }
    saveScreen [ ([editorTabs.[0]], None, None, [p]) ]
is "an entry whose index is past the end goes last"
    ["title-notes"; "late"] (titlesOf (loadText (asText pastTheEnd)).[0].windows)

printfn ""
printfn "5. How long an entry is kept. A window that has not started is waited"
printfn "   for a month; a tab the user closed is kept eight days, because"
printfn "   reopening it is a deliberate act and starting an application is not."
let aged (days: float) (isSeed: bool) =
    let p : PendingTab =
        { tab = { tab 0x900 browser "old" with
                    seedSince = Some(daysAgo days); closedByUser = not isSeed }
          rank = 0
          isRestoreSeed = isSeed }
    p
let survives (days: float) (isSeed: bool) =
    seedsToSave now seedMaxAgeDays closedTabMaxAgeDays closedTabSaveLimit [aged days isSeed]
    |> List.isEmpty |> not
is "a seed of 29 days is written back" true (survives 29.0 true)
is "a seed of 31 days is not" false (survives 31.0 true)
is "a closed tab of 7 days is written back" true (survives 7.0 false)
is "a closed tab of 9 days is not" false (survives 9.0 false)
let manyClosed =
    [ for i in 1 .. 60 ->
        let p : PendingTab =
            { tab = { tab (0x1000 + i) browser (sprintf "closed %d" i) with
                        seedSince = Some(daysAgo (float i / 24.0)); closedByUser = true }
              rank = i
              isRestoreSeed = false }
        p ]
let kept = seedsToSave now seedMaxAgeDays closedTabMaxAgeDays closedTabSaveLimit manyClosed
is "closed tabs are capped" closedTabSaveLimit (List.length kept)
is "and it is the newest that are kept, not the first in the list"
    ["closed 1"; "closed 2"] (titlesOf (kept |> List.truncate 2 |> List.map (fun p -> p.tab)))
let manySeeds =
    manyClosed
    |> List.map (fun p ->
        { p with
            isRestoreSeed = true
            tab = { p.tab with closedByUser = false } })
is "seeds are not capped with them" 60
    (List.length (seedsToSave now seedMaxAgeDays closedTabMaxAgeDays closedTabSaveLimit manySeeds))

printfn ""
printfn "6. A group with nothing left in it is not written at all: emptying a"
printfn "   group is the plainest way of saying it is finished with."
let emptyGroup =
    let g : GroupToSave =
        { stripOrder = [hwnd 1]; mirrorOrder = []; seeds = []
          centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = Some("TopLeft"); snapMargin = Some(SnapTabMarginMode.windowTabs); lockPosition = None; desktop = None }
    write (fun _ -> None) [g]
is "no group object is written" 0 emptyGroup.Count

printfn ""
printfn "7. Coming back after a Windows restart. Every handle in the file is"
printfn "   dead and every window on screen is new, so the entries are found"
printfn "   again by application and title."
let restartedLive = [
    liveWindow 0x501 editor "title-notes" (at 0 0)
    liveWindow 0x502 editor "title-todo" (at 200 0)
    liveWindow 0x503 terminal "title-terminal-1" (at 400 0)
    liveWindow 0x504 terminal "title-terminal-2" (at 600 0)
    liveWindow 0x505 browser "title-docs" (at 800 0) ]
let restarted = planOf (loadText screenText) restartedLive
let editorPlan = restarted.[0]
is "every tab of the group is matched" 5 (editorPlan.tabs |> List.filter (fun t -> t.outcome = Matched) |> List.length)
is "each to the window with its title"
    [Some(hwnd 0x501); Some(hwnd 0x502); Some(hwnd 0x504); Some(hwnd 0x505); Some(hwnd 0x503)]
    (editorPlan.tabs |> List.map (fun t -> t.live))
is "the name comes back with it" (Some("alias-notes")) editorPlan.tabs.[0].applied.renamedTabName
is "so does the pin" true editorPlan.tabs.[0].applied.isPinned
is "so does the alignment" (Some(AlignLeft)) editorPlan.tabs.[0].applied.align
is "and the colours" (Some("112233FF")) (editorPlan.tabs |> List.last).applied.fillColor
is "the group's settings survive" (Some("TopLeft"), Some(SnapTabMarginMode.windowTabs)) (editorPlan.tabPosition, editorPlan.snapMargin)
is "the saved order is carried forward in the old handles"
    (editorTabs |> List.map (fun t -> t.hwnd)) editorPlan.savedOrder
is "and the group is named by the first of them" (hwnd 0x101) editorPlan.token
let mailPlan = restarted.[1]
is "a group none of whose windows are up yet waits"
    [Waiting; Waiting] (mailPlan.tabs |> List.map (fun t -> t.outcome))
is "and its entries keep everything they were saved with"
    mailTabs (mailPlan.tabs |> List.map (fun t -> t.saved))

printfn ""
printfn "8. A WindowTabs restart inside one Windows session: the windows still"
printfn "   carry the handles they were saved with, so they are matched by"
printfn "   handle and are certainly themselves."
let sameSession =
    planOf (loadText screenText)
           (editorTabs |> List.map (fun t ->
                liveWindow (int (t.hwnd.ToInt64())) (t.exePath.Value) (t.windowTitle.Value) t.rect))
is "matched to themselves"
    (editorTabs |> List.map (fun t -> Some(t.hwnd)))
    (sameSession.[0].tabs |> List.map (fun t -> t.live))
is "and nothing is held back from them"
    (editorTabs |> List.map Some)
    (sameSession.[0].tabs |> List.map (fun t -> if t.stateIsCertain then Some(t.applied) else None))

printfn ""
printfn "9. A handle that Windows has handed to something else. An entry now"
printfn "   sits in the file for days, so the number in it can belong to an"
printfn "   unrelated window by the time it is read - it is trusted only while"
printfn "   the application still agrees."
let reused = planOf [ { windows = [ { tab 0x101 editor "title-notes" with rect = at 0 0 } ]
                        centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None; lockPosition = None; desktop = None } ]
                    [ liveWindow 0x101 browser "something else" (at 0 0) ]
is "the window is not taken" None reused.[0].tabs.[0].live
is "the entry waits for its own application instead" Waiting reused.[0].tabs.[0].outcome
// A tab the user closed is matched on its title and nothing else: its saved
// handle belongs to a window that no longer exists, and reserving it would let
// an unrelated window of the same application take the closed tab's name,
// colours and pin without its title ever being looked at.
let closedByUserEntry = { tab 0x101 editor "title-notes" with closedByUser = true }
let closedReuse = planOf [ { windows = [closedByUserEntry]; centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None; lockPosition = None; desktop = None } ]
                         [ liveWindow 0x101 editor "title-other" None ]
is "a closed tab does not claim a window by handle either" None closedReuse.[0].tabs.[0].live

printfn ""
printfn "10. Windows that cannot be told apart. Two of one application with"
printfn "    one title in one group: restore decisions use the available"
printfn "    identity, geometry and saved state."
printfn ""
printfn "    (a) They are put back where they were. The evidence is the saved"
printfn "        rectangle, and the arrangement that is nearest overall wins -"
printfn "        not each entry taking the nearest window in turn, which lets"
printfn "        the first entry take the only window that fitted the second."
let twinTabs = [
    { tab 0x301 terminal "title-terminal" with align = Some(AlignLeft); isPinned = true; rect = at 0 0 }
    { tab 0x302 terminal "title-terminal" with align = Some(AlignRight); rect = at 500 0 } ]
let twinsFile = [ { windows = twinTabs; centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None; lockPosition = None; desktop = None } ]
// Enumerated in the other order on purpose: the answer must come from the
// rectangles, not from the order Windows happened to list the windows in.
let twinsHome = planOf twinsFile [ liveWindow 0x402 terminal "title-terminal" (at 500 0)
                                   liveWindow 0x401 terminal "title-terminal" (at 0 0) ]
is "each entry gets the window standing where it stood"
    [Some(hwnd 0x401); Some(hwnd 0x402)] (twinsHome.[0].tabs |> List.map (fun t -> t.live))
is "so each window gets its own alignment and pin"
    [(Some(AlignLeft), true); (Some(AlignRight), false)]
    (twinsHome.[0].tabs |> List.map (fun t -> (t.applied.align, t.applied.isPinned)))
// Saved at 0 and at 50; the windows are at -1000 and at 60. Taking the
// nearest in turn hands the window at 60 to the entry saved at 0 - it is the
// nearer of the two to it - and leaves the entry saved at 50 with the window
// a thousand away. Taken as a whole the window at 60 goes to the entry saved
// at 50, ten away from where it was, which is plainly the right answer.
is "the arrangement is chosen as a whole, not one entry at a time"
    [Some(0); Some(1)]
    (assignTwins [Some(0.0, 0.0); Some(50.0, 0.0)] [Some(-1000.0, 0.0); Some(60.0, 0.0)])
printfn ""
printfn "    (b) When there is nothing to choose between them - no rectangles,"
printfn "        or two windows standing in the same place - the entries are"
printfn "        taken in saved order against the order the windows came in,"
printfn "        so the answer is at least the same every time."
let twinsNowhere () =
    planOf [ { windows = twinTabs |> List.map (fun t -> { t with rect = None })
               centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None; lockPosition = None; desktop = None } ]
           [ liveWindow 0x401 terminal "title-terminal" None
             liveWindow 0x402 terminal "title-terminal" None ]
is "saved order against arrival order"
    [Some(hwnd 0x401); Some(hwnd 0x402)] ((twinsNowhere ()).[0].tabs |> List.map (fun t -> t.live))
is "and it is the same answer the second time"
    ((twinsNowhere ()).[0].tabs |> List.map (fun t -> t.live))
    ((twinsNowhere ()).[0].tabs |> List.map (fun t -> t.live))
printfn ""
printfn "    (c) Whichever way round they end up, the GROUP gets back exactly"
printfn "        what it was saved with. No window is given two entries, no"
printfn "        entry is given to two windows, and no alignment or pin is"
printfn "        dropped on the way - the set is preserved even when the"
printfn "        individuals cannot be told apart."
let nowhere = (twinsNowhere ()).[0]
is "one entry each" 2 (nowhere.tabs |> List.choose (fun t -> t.live) |> List.distinct |> List.length)
is "the alignments the group gets back are the ones it was saved with"
    (twinTabs |> List.map (fun t -> t.align) |> List.sort)
    (nowhere.tabs |> List.map (fun t -> t.applied.align) |> List.sort)
is "and so are the pins"
    (twinTabs |> List.map (fun t -> t.isPinned) |> List.sort)
    (nowhere.tabs |> List.map (fun t -> t.applied.isPinned) |> List.sort)
is "and the places in the saved order are untouched"
    [0; 1] (nowhere.tabs |> List.map (fun t -> t.rank))
printfn ""
printfn "    (d) A name is different. Putting one twin's rename on the other"
printfn "        is a visible mistake and there is no argument that the set is"
printfn "        preserved, so it is applied only when the twins agree about"
printfn "        it - which is the ordinary case of two terminals renamed"
printfn "        alike - and otherwise held back."
let renamedTwins (a: string) (b: string) =
    planOf [ { windows = [ { tab 0x301 terminal "title-terminal" with renamedTabName = Some(a); rect = None }
                           { tab 0x302 terminal "title-terminal" with renamedTabName = Some(b); rect = None } ]
               centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None; lockPosition = None; desktop = None } ]
           [ liveWindow 0x401 terminal "title-terminal" None
             liveWindow 0x402 terminal "title-terminal" None ]
is "twins that agree keep the name"
    [Some("work"); Some("work")]
    ((renamedTwins "work" "work").[0].tabs |> List.map (fun t -> t.applied.renamedTabName))
is "twins that disagree are left unnamed"
    [None; None]
    ((renamedTwins "left" "right").[0].tabs |> List.map (fun t -> t.applied.renamedTabName))
is "but the names are still in the entries, so they are still in the file"
    [Some("left"); Some("right")]
    ((renamedTwins "left" "right").[0].tabs |> List.map (fun t -> t.saved.renamedTabName))
is "and the entries say so, for a claim that arrives later"
    [false; false] ((renamedTwins "left" "right").[0].tabs |> List.map (fun t -> t.stateIsCertain))
// The same question for twins whose windows are not up yet: it is settled now,
// while all of them are still there to be compared, and carried on the entry.
// Asking it at the claim instead would look at whichever twins had not been
// claimed yet, and the last one left would look unique when it is not.
let waitingTwins (a: string) (b: string) =
    planOf [ { windows = [ { tab 0x301 terminal "title-terminal" with renamedTabName = Some(a) }
                           { tab 0x302 terminal "title-terminal" with renamedTabName = Some(b) } ]
               centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None; lockPosition = None; desktop = None } ]
           []
is "waiting twins that agree may hand their name over when claimed"
    [true; true] ((waitingTwins "work" "work").[0].tabs |> List.map (fun t -> t.stateIsCertain))
is "waiting twins that disagree may not"
    [false; false] ((waitingTwins "left" "right").[0].tabs |> List.map (fun t -> t.stateIsCertain))
is "and both are still waiting, with their names intact"
    [(Waiting, Some("left")); (Waiting, Some("right"))]
    ((waitingTwins "left" "right").[0].tabs |> List.map (fun t -> (t.outcome, t.saved.renamedTabName)))
printfn ""
printfn "    (e) Cross-group identities use position, then saved order."
let crossGroup =
    planOf [ { windows = [tab 0x301 terminal "title-terminal"]; centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None; lockPosition = None; desktop = None }
             { windows = [tab 0x302 terminal "title-terminal"]; centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None; lockPosition = None; desktop = None } ]
           [ liveWindow 0x401 terminal "title-terminal" None ]
is "first saved group takes the first arrival"
    [Some(hwnd 0x401); None] (crossGroup |> List.map (fun g -> g.tabs.[0].live))
is "remaining record waits for the next arrival"
    [Matched; Waiting] (crossGroup |> List.map (fun g -> g.tabs.[0].outcome))

printfn ""
printfn "11. Loading a file and saving it again changes nothing. This is what"
printfn "    a group whose applications have not started does at every save"
printfn "    for as long as a month - a cycle that drifts loses the group one"
printfn "    field at a time, and that is exactly how the alignments were"
printfn "    being lost."
// The first cycle does add one thing, and it is not drift: an entry written by
// a window that was running has no record of when its wait began, so the load
// starts the clock now and the save writes that down.
let waitingWriteBack (groups: SavedGroup list) =
    let planned = planOf groups []
    write (fun _ -> None)
          (planned |> List.map (fun g ->
                let gs : GroupToSave =
                    { stripOrder = []; mirrorOrder = []
                      seeds = g.tabs
                              |> List.filter (fun t -> t.outcome = Waiting || t.outcome = Ambiguous)
                              |> List.map pendingOfPlanned
                      centeredTabEdges = g.centeredTabEdges; tabBarVisibility = g.tabBarVisibility; toolbarPosition = g.toolbarPosition; tabPosition = g.tabPosition
                      snapMargin = g.snapMargin; lockPosition = g.lockPosition; desktop = g.desktop }
                gs))
let cycle1 = asText (waitingWriteBack (loadText screenText))
let cycle2 = asText (waitingWriteBack (loadText cycle1))
let cycle3 = asText (waitingWriteBack (loadText cycle2))
// The one thing the first cycle adds, and nothing else. A key appearing here
// that nobody asked for would be the other way of losing a group: writing
// state that was never saved is as much a change to the file as dropping it.
let keysOf (s: string) =
    [ for g in JArray.Parse(s) do
        for w in g.["windows"] do
            for p in (w :?> JObject).Properties() -> p.Name ]
    |> List.distinct |> List.sort
is "the first cycle adds the moment the wait began, and nothing else"
    (("seedSince" :: keysOf screenText) |> List.distinct |> List.sort) (keysOf cycle1)
is "a second cycle changes nothing" cycle2 cycle3
is "and a third" cycle3 (asText (waitingWriteBack (loadText cycle3)))
let cycledEditor = (loadText cycle3).[0]
is "the tabs are all still there, in the saved order"
    (titlesOf editorTabs) (titlesOf cycledEditor.windows)
is "the alignments are all still there"
    (editorTabs |> List.map (fun t -> t.align)) (cycledEditor.windows |> List.map (fun t -> t.align))
is "the tab that had no alignment still has none"
    None cycledEditor.windows.[2].align
is "the pins are still there"
    (editorTabs |> List.map (fun t -> t.isPinned)) (cycledEditor.windows |> List.map (fun t -> t.isPinned))
is "the names are still there"
    (editorTabs |> List.map (fun t -> t.renamedTabName))
    (cycledEditor.windows |> List.map (fun t -> t.renamedTabName))
is "the colours are still there"
    (editorTabs |> List.map (fun t -> (t.fillColor, t.underlineColor, t.borderColor)))
    (cycledEditor.windows |> List.map (fun t -> (t.fillColor, t.underlineColor, t.borderColor)))
is "the rectangles are still there"
    (editorTabs |> List.map (fun t -> t.rect)) (cycledEditor.windows |> List.map (fun t -> t.rect))
is "and so are the group's own settings"
    (Some("TopLeft"), Some(SnapTabMarginMode.windowTabs)) (cycledEditor.tabPosition, cycledEditor.snapMargin)
// The twins' names are the case where the state cannot be applied. It must
// still not be thrown away: an entry nobody has claimed is the file's only
// copy of it.
let twinNamesFile =
    asText (saveScreen [ ([ { tab 0x301 terminal "title-terminal" with renamedTabName = Some("left") }
                            { tab 0x302 terminal "title-terminal" with renamedTabName = Some("right") } ],
                          None, None, []) ])
let twinNamesBack = (loadText (asText (waitingWriteBack (loadText twinNamesFile)))).[0].windows
is "a name that could not be applied is still written back"
    [Some("left"); Some("right")] (twinNamesBack |> List.map (fun t -> t.renamedTabName))

printfn ""
printfn "12. An entry that has waited too long leaves the file, and one that"
printfn "    has not stays in it."
let waitedFile (days: float) (byUser: bool) =
    [ { windows = [ { tab 0x301 terminal "title-terminal" with
                        seedSince = Some(daysAgo days); closedByUser = byUser } ]
        centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None; lockPosition = None; desktop = None } ]
is "a seed of 31 days is dropped" Expired ((planOf (waitedFile 31.0 false) []).[0].tabs.[0].outcome)
is "a seed of 29 days waits on" Waiting ((planOf (waitedFile 29.0 false) []).[0].tabs.[0].outcome)
is "a closed tab of 9 days is dropped" Expired ((planOf (waitedFile 9.0 true) []).[0].tabs.[0].outcome)
is "a closed tab of 7 days waits on" Waiting ((planOf (waitedFile 7.0 true) []).[0].tabs.[0].outcome)
is "and a dropped entry is not written back"
    0 (waitingWriteBack (waitedFile 31.0 false)).Count

printfn ""
printfn "13. The end of the journey: the tabs on the strip, in order."
printfn ""
printfn "    Everything above says the state survives the file. This says the"
printfn "    group LOOKS the way it was left, which is the thing the user"
printfn "    actually asked for. The saved file is the one written in check 1,"
printfn "    the windows come back as they do in check 7, and the order is"
printfn "    worked out by TabOrder - all three of the program's own."

// The strip draws its tabs in four bands and can only honour the saved order
// inside a band, so a tab's alignment and pin ARE its position. A tab with no
// alignment of its own follows the group's tabPosition, which is why turning
// that absence into an explicit side (check 2) would be a change of position
// and not a tidy-up.
let zoneOfTab (groupTabPosition: string option) (t: SavedTab) =
    let leftAligned =
        match t.align with
        | Some(AlignLeft) -> true
        | Some(AlignRight) -> false
        | None -> groupTabPosition <> Some("TopRight")
    TabOrder.zoneOf leftAligned t.isPinned

// The group as it fills up: each window arrives, and the whole group is put
// back into the saved order. Nothing is carried between arrivals, so the
// answer cannot depend on which application started first.
let stripAfter (g: PlannedGroup) (arrivals: (IntPtr * SavedTab) list) =
    let stateOf = arrivals |> List.map (fun (h, t) -> h, t) |> Map.ofList
    let oldHandleOf (h: IntPtr) =
        g.tabs |> List.tryPick (fun t -> if t.live = Some(h) then Some(t.saved.hwnd) else None)
    let mutable strip : IntPtr list = []
    for (h, _) in arrivals do
        strip <- strip @ [h]
        let placed =
            strip |> List.map (fun x -> TabOrder.placed x (zoneOfTab g.tabPosition stateOf.[x]))
        strip <- TabOrder.restoreOrder g.savedOrder oldHandleOf placed
    strip

// Every arrival order of the five, since an application that is not in
// Startup can come up half an hour after the rest.
let rec permutations = function
    | [] -> [[]]
    | xs -> xs |> List.collect (fun x -> permutations (xs |> List.filter ((<>) x)) |> List.map (fun r -> x :: r))

let restoredTabs =
    editorPlan.tabs |> List.map (fun t -> (t.live.Value, t.applied))
let expectedOrder = editorPlan.tabs |> List.map (fun t -> t.live.Value)
let allOrders =
    permutations restoredTabs |> List.map (fun order -> stripAfter editorPlan order) |> List.distinct
is "every one of the 120 arrival orders ends in the saved order"
    [expectedOrder] allOrders
is "which is the order the tabs were saved in"
    ["title-notes"; "title-todo"; "title-terminal-2"; "title-docs"; "title-terminal-1"]
    (expectedOrder |> List.map (fun h ->
        editorPlan.tabs |> List.pick (fun t -> if t.live = Some(h) then t.saved.windowTitle else None)))

// The half of the group that was not running when WindowTabs started. Its
// entries wait, and each window is placed as it arrives - including the one
// that arrives first and finds no group to join.
let partialLive = [ liveWindow 0x502 editor "title-todo" (at 200 0)
                    liveWindow 0x505 browser "title-docs" (at 800 0) ]
let partial = (planOf (loadText screenText) partialLive).[0]
is "the two that are up are matched" 2 (partial.tabs |> List.filter (fun t -> t.live.IsSome) |> List.length)
is "and the other three wait" 3 (partial.tabs |> List.filter (fun t -> t.outcome = Waiting || t.outcome = Ambiguous) |> List.length)
// The three that were waiting start later and claim their entries. A claimed
// entry hands over the state it was holding - all of it, since none of these
// identities is shared.
let lateArrivals =
    [ (hwnd 0x601, "title-notes"); (hwnd 0x603, "title-terminal-1"); (hwnd 0x604, "title-terminal-2") ]
    |> List.map (fun (h, title) ->
        (h, partial.tabs |> List.pick (fun t ->
                if t.saved.windowTitle = Some(title) then Some(t.saved) else None)))
let claimedFrom =
    (partial.tabs |> List.choose (fun t -> t.live |> Option.map (fun h -> (h, t.saved.hwnd))))
    @ (List.zip (lateArrivals |> List.map fst)
               (lateArrivals |> List.map (fun (_, t) -> t.hwnd)))
let lateStrip (order: (IntPtr * SavedTab) list) =
    let stateOf = order |> Map.ofList
    let oldHandleOf (h: IntPtr) = claimedFrom |> List.tryPick (fun (n, o) -> if n = h then Some(o) else None)
    let mutable strip : IntPtr list = []
    for (h, _) in order do
        strip <- strip @ [h]
        let placed = strip |> List.map (fun x -> TabOrder.placed x (zoneOfTab partial.tabPosition stateOf.[x]))
        strip <- TabOrder.restoreOrder partial.savedOrder oldHandleOf placed
    strip
let startingPoint = partial.tabs |> List.choose (fun t -> t.live |> Option.map (fun h -> (h, t.applied)))
let lateOrders =
    permutations lateArrivals
    |> List.map (fun late -> lateStrip (startingPoint @ late))
    |> List.distinct
is "however late the rest start, the group ends up in the saved order"
    [["title-notes"; "title-todo"; "title-terminal-2"; "title-docs"; "title-terminal-1"]]
    (lateOrders |> List.map (List.map (fun h ->
        let saved = claimedFrom |> List.pick (fun (n, o) -> if n = h then Some(o) else None)
        editorTabs |> List.pick (fun t -> if t.hwnd = saved then t.windowTitle else None))))

// Shared identity twins are distinct windows, each copied across desktops.
printfn "14. Shared windows retain one assignment per saved handle."
let sharedTab n = { tab n terminal "same" with onAllDesktops = true }
let sharedGroup desktop tabs : SavedGroup =
    { windows = tabs; centeredTabEdges = []; tabBarVisibility = None; toolbarPosition = None; tabPosition = None; snapMargin = None
      lockPosition = None; desktop = Some desktop }
let sharedA = sharedTab 1
let sharedB = sharedTab 2
let sharedGroups =
    [ sharedGroup "desktop-A" [sharedA; sharedB]
      sharedGroup "desktop-B" [sharedA; sharedB] ]
let sharedLive n = liveWindow n terminal "same" None
let handles (gs: PlannedGroup list) =
    gs |> List.map (fun g -> g.tabs |> List.map (fun t -> t.live |> Option.map (fun h -> h.ToInt64())))
let sharedPlan = planOf sharedGroups [sharedLive 101; sharedLive 102]
is "two shared twins get distinct candidates on both desktops"
    [[Some 101L; Some 102L]; [Some 101L; Some 102L]] (handles sharedPlan)
isTrue "all four records are matched" (sharedPlan |> List.forall (fun g -> g.tabs |> List.forall (fun t -> t.outcome = Matched)))
is "valid saved handles retain their own windows in the same session"
    [[Some 1L; Some 2L]; [Some 1L; Some 2L]]
    (handles (planOf sharedGroups [sharedLive 2; sharedLive 1]))
is "a reserved handle cannot be stolen by an identity twin"
    [[Some 1L; Some 102L]; [Some 1L; Some 102L]]
    (handles (planOf sharedGroups [sharedLive 102; sharedLive 1]))
let reversedCopies = [sharedGroups.Head; sharedGroup "desktop-B" [sharedB; sharedA]]
is "different desktop tab orders reuse the same window assignments"
    [[Some 101L; Some 102L]; [Some 102L; Some 101L]]
    (handles (planOf reversedCopies [sharedLive 101; sharedLive 102]))
is "same-session restoration also preserves different desktop orders"
    [[Some 1L; Some 2L]; [Some 2L; Some 1L]]
    (handles (planOf reversedCopies [sharedLive 2; sharedLive 1]))
let oneShared = planOf sharedGroups [sharedLive 101]
is "one candidate does not fill two saved windows"
    [[Some 101L; None]; [Some 101L; None]] (handles oneShared)
is "the missing twin waits on each desktop"
    [[Matched; Waiting]; [Matched; Waiting]]
    (oneShared |> List.map (fun g -> g.tabs |> List.map (fun t -> t.outcome)))
let noShared = planOf sharedGroups []
isTrue "no candidates leave all records waiting"
    (noShared |> List.forall (fun g -> g.tabs |> List.forall (fun t -> t.outcome = Waiting || t.outcome = Ambiguous)))

// Exercise the real pending-entry conversion and JSON round trip before a
// later planning pass. Live GUI/cache claim dispatch is outside this pure test.
let savedAfterWait (gs: PlannedGroup list) =
    let json = JArray()
    for g in gs do
        let liveTabs = g.tabs |> List.choose (fun t -> t.live |> Option.map (fun h -> { t.saved with hwnd = h }))
        let seeds = g.tabs |> List.filter (fun t -> t.outcome = Waiting || t.outcome = Ambiguous) |> List.map pendingOfPlanned
        groupToSavedJson liveTabs seeds g.tabPosition g.snapMargin g.lockPosition g.desktop
        |> Option.iter (fun o -> json.Add(o))
    loadText (asText json)
let waitingFile = savedAfterWait oneShared
is "waiting copies preserve the second window's saved handle"
    [[101L; 2L]; [101L; 2L]]
    (waitingFile |> List.map (fun g -> g.windows |> List.map (fun t -> t.hwnd.ToInt64())))
is "waiting copies retain their timestamp"
    [Some now; Some now]
    (waitingFile |> List.map (fun g -> g.windows.[1].seedSince))
is "a later candidate fills the waiting twin without stealing the restored twin"
    [[Some 101L; Some 102L]; [Some 101L; Some 102L]]
    (handles (planOf waitingFile [sharedLive 102; sharedLive 101]))
is "both twins arriving after an empty restore remain distinct"
    [[Some 101L; Some 102L]; [Some 101L; Some 102L]]
    (handles (planOf (savedAfterWait noShared) [sharedLive 101; sharedLive 102]))
let namedShared =
    sharedGroups |> List.map (fun g ->
        { g with windows = g.windows |> List.map (fun t ->
                { t with renamedTabName = Some(sprintf "window-%d" (t.hwnd.ToInt64())) }) })
let namedPlan = planOf namedShared [sharedLive 101; sharedLive 102]
isTrue "distinct saved handles do not make twin identities certain"
    (namedPlan |> List.forall (fun g -> g.tabs |> List.forall (fun t ->
        not t.stateIsCertain && t.applied.renamedTabName.IsNone && t.saved.renamedTabName.IsSome)))
is "one shared window still reuses one candidate across desktops"
    [[Some 101L]; [Some 101L]]
    (handles (planOf (sharedGroups |> List.map (fun g -> { g with windows = [sharedA] })) [sharedLive 101]))

printfn ""
// The startup planner uses exactly the same package identity as late claims.
do
    let oldPath = @"C:\Program Files\WindowsApps\Example.Terminal_2.3.4.0_x64__examplepub\app\terminal.exe"
    let newPath = @"C:\Program Files\WindowsApps\Example.Terminal_3.4.5.0_x64__examplepub\app\terminal.exe"
    let saved = { tab 901 oldPath "title-alpha" with isPinned = true; align = Some AlignRight }
    let groups = saveScreen [group [saved] (Some "TopRight") (Some SnapTabMarginMode.windowTabs)] |> read
    for handle in [901; 902] do
        let planned = planOf groups [liveWindow handle newPath "title-alpha" None]
        let restored = planned.Head.tabs.Head
        is "package upgrade matches both retained and changed handles" (Some(hwnd handle)) restored.live
        is "package upgrade keeps the pin" true restored.applied.isPinned
        is "package upgrade keeps the alignment" (Some AlignRight) restored.applied.align
        is "package upgrade keeps the original saved path" (Some oldPath) restored.saved.exePath
    let other = newPath.Replace("examplepub", "otherpub")
    is "startup rejects another publisher even with a reused handle" None
        (planOf groups [liveWindow 901 other "title-alpha" None]).Head.tabs.Head.live
    is "startup still requires the saved title" None
        (planOf groups [liveWindow 902 newPath "title-beta" None]).Head.tabs.Head.live
    let roundTrip = saveScreen [group [saved] None None] |> read
    is "JSON round trip never stores a normalized package pattern" (Some oldPath) roundTrip.Head.windows.Head.exePath
    // A normalized collision across groups must retain ambiguity protection.
    let twin = tab 903 newPath "title-alpha"
    let ambiguous = saveScreen [group [saved] None None; group [twin] None None] |> read
    is "cross-version twins claim in saved order without duplication" [Some(hwnd 904); None]
        (planOf ambiguous [liveWindow 904 newPath "title-alpha" None]
         |> List.map (fun g -> g.tabs.Head.live))

// Conflicting groups keep their original records without applying either.
do
    let exe = @"C:\Apps\Example\editor.exe"
    let a = { tab 701 exe "title-alpha" with isPinned = true; align = Some AlignRight }
    let b = { tab 702 exe "title-alpha" with renamedTabName = Some "alias-beta" }
    let original = saveScreen [group [a] (Some "TopRight") None; group [b] (Some "TopLeft") None] |> read
    let p = planOf original []
    is "both conflicting records are held" [Ambiguous; Ambiguous] (p |> List.map (fun g -> g.tabs.Head.outcome))
    is "neither conflicting record is applied" [None; None] (p |> List.map (fun g -> g.tabs.Head.live))
    let first = waitingWriteBack original |> asText
    let mutable text = first
    for _ in 1 .. 10 do
        text <- waitingWriteBack (loadText text) |> asText
        is "held records survive repeated save/load without drift" first text
        is "held records retain both groups" [1;1] ((loadText text) |> List.map (fun g -> g.windows.Length))
    let saved = loadText text
    is "hold preserves pin and alignment" (true, Some AlignRight)
        (saved.Head.windows.Head.isPinned, saved.Head.windows.Head.align)
    is "hold preserves the second group's custom name" (Some "alias-beta") saved.[1].windows.Head.renamedTabName
    is "hold starts the ordinary wait clock" [Some now; Some now]
        (saved |> List.map (fun g -> g.windows.Head.seedSince))
    is "a removed competing group releases the survivor at startup" (Some(hwnd 703))
        (planOf [saved.Head] [liveWindow 703 exe "title-alpha" None]).Head.tabs.Head.live
    let withAge days (g: SavedGroup) =
        {g with windows = g.windows |> List.map (fun t -> {t with seedSince=Some(daysAgo days)})}
    let timed = planOf [withAge 31.0 saved.Head; withAge 2.0 saved.[1]] [liveWindow 703 exe "title-alpha" None]
    is "expired conflict no longer blocks a surviving group" [Expired; Matched]
        (timed |> List.map (fun g -> g.tabs.Head.outcome))
    is "uncontested expired entries keep the existing live-match behavior" Matched
        (planOf [withAge 31.0 saved.Head] [liveWindow 703 exe "title-alpha" None]).Head.tabs.Head.outcome
    is "both held entries expire at the ordinary limit" [Expired;Expired]
        (planOf (saved |> List.map (withAge 31.0)) [] |> List.map (fun g -> g.tabs.Head.outcome))
    is "expired holds are absent from the next save" 0
        (waitingWriteBack (saved |> List.map (withAge 31.0))).Count
    let pending = p |> List.collect (fun g -> g.tabs |> List.map pendingOfPlanned)
    is "ordinary seed saving retains held entries even with zero closed-tab allowance" 2
        (seedsToSave now 30.0 8.0 0 pending).Length
    is "a unique entry still waits normally" Waiting (planOf [original.Head] []).Head.tabs.Head.outcome
    let missing = {original.Head with windows=[ofHwnd (hwnd 709)]}
    is "missing identity remains unusable" Unusable (planOf [missing] []).Head.tabs.Head.outcome

// Cross-group twins resolve by geometry without altering same-group twins.
do
    let exe = @"C:\Apps\Example\app.exe"
    let identity = exe,"title-1"
    let a = Guid("00000000-0000-0000-0000-000000000001")
    let b = Guid("00000000-0000-0000-0000-000000000002")
    let make n x desktop =
        let saved = {tab n exe "title-1" with rect=Some(x,0,100,100); renamedTabName=Some(sprintf "alias-%d" n)}
        let g = (saveScreen [group [saved] None None] |> read).Head
        {g with desktop=desktop |> Option.map string}
    let gs = [make 701 0 (Some a);make 702 500 (Some b);make 703 1000 None]
    let live n x desktop = {liveWindow n exe "title-1" (Some(x,0,100,100)) with desktop=desktop}
    let windows = [live 801 0 (Some a);live 802 500 (Some b);live 803 1000 None]
    let mapping plan = plan |> List.collect (fun g -> g.tabs |> List.choose (fun t -> t.live |> Option.map (fun h -> t.saved.hwnd,h))) |> Map.ofList
    let claimInOrder (groups: SavedGroup list) (arrivals: LiveWindow list) =
        let mutable pending = groups |> List.mapi (fun index g ->
            let t = g.windows.Head
            index, t, true, ({index=index;center=RestorePosition.center t.rect;desktop=RestorePosition.desktop g.desktop} : RestorePosition.Candidate))
        let mutable result = Map.empty
        for w in arrivals do
            let available = arrivals |> List.filter (fun x -> not (result |> Map.exists (fun _ h -> h=x.handle)))
                                     |> List.sortBy (fun x -> x.handle.ToInt64())
            let pairs = ClosedTabClaim.resolveMany
                            (available |> List.map (fun x -> ({center=x.center;scale=x.scale;desktop=x.desktop} : RestorePosition.Observation)))
                            (pending |> List.map (fun (_,_,_,c) -> c))
            match pairs |> List.tryFind (fun (_,pair) -> available.[pair.liveIndex].handle=w.handle) with
            | Some(index,_) ->
                let _,t,_,_ = pending |> List.find (fun (i,_,_,_) -> i=index)
                result <- result.Add(t.hwnd,w.handle)
                pending <- pending |> List.filter (fun (i,_,_,_) -> i<>index)
            | None -> ()
        result
    for count in [2;3] do
        let groups, arrivals = List.take count gs,List.take count windows
        let expected = List.zip groups arrivals |> List.map (fun (g,w) -> g.windows.Head.hwnd,w.handle) |> Map.ofList
        for order in [arrivals; List.rev arrivals; List.tail arrivals @ [arrivals.Head]] do
            let planned = planOf groups order
            is "startup nearest groups independent of arrival order" expected (mapping planned)
            is "early/late and startup use the same assignments" expected (claimInOrder groups order)
            isTrue "position matches retain per-entry names" (planned |> List.forall (fun g -> g.tabs.Head.applied.renamedTabName=g.tabs.Head.saved.renamedTabName))
    let near = [make 701 0 None;make 702 10 None]
    let outcomes groups ws = planOf groups ws |> List.map (fun g -> g.tabs.Head.outcome)
    is "nearby cross-group entries use order" [Matched;Waiting] (outcomes near [windows.Head])
    let missing = [gs.Head;{gs.[1] with windows=[{gs.[1].windows.Head with rect=None}]}]
    is "missing saved rectangle uses order" [Matched;Waiting] (outcomes missing [windows.Head])
    is "unreliable live rectangle uses order" [Matched;Waiting]
        (outcomes (List.take 2 gs) [{windows.Head with center=None}])
    is "minimized or moving observation orders cross-group twins" [Matched;Waiting]
        (outcomes (List.take 2 gs) [{windows.Head with positionTrusted=false}])
    let samePlace = [make 701 0 (Some a);make 702 0 (Some b)]
    let onB = live 804 0 (Some b)
    is "saved order breaks equal-position tie across desktops" (Map.ofList [hwnd 701,hwnd 804]) (mapping (planOf samePlace [onB]))
    is "desktop tie has the same claim result" (mapping (planOf samePlace [onB])) (claimInOrder samePlace [onB])
    is "after one claim the remaining group waits normally" [Matched;Waiting] (outcomes samePlace [onB])
    is "unknown desktop uses saved order" [Matched;Waiting] (outcomes samePlace [{onB with desktop=None}])
    is "unique missing-position identity still restores" [Matched]
        (outcomes [gs.Head] [{windows.Head with center=None}])
    let sameGroup = {gs.Head with windows=[gs.Head.windows.Head;gs.[1].windows.Head]}
    is "same-group twin assignment remains available" 2 ((planOf [sameGroup] (List.take 2 windows)).Head.tabs |> List.filter (fun t -> t.outcome=Matched) |> List.length)
    let identical = [make 701 0 None;make 702 0 None]
    let twins = [live 805 0 None;live 804 0 None]
    for order in [twins;List.rev twins] do
        let expected = Map.ofList [hwnd 701,hwnd 804;hwnd 702,hwnd 805]
        is "equal positions use live handle order at startup" expected (mapping (planOf identical order))
        is "equal positions agree across startup early and late" expected (claimInOrder identical order)
        is "one arrival consumes only one saved record" [Matched;Waiting] (outcomes identical [order.Head])
        let firstPass = planOf identical [order.Head]
        let pendingGroup = {identical.[1] with windows=[(pendingOfPlanned firstPass.[1].tabs.Head).tab]}
        is "later second arrival consumes the saved survivor" (Map.ofList [hwnd 702,order.[1].handle])
            (mapping (planOf [pendingGroup] [order.[1]]))
        is "more windows than records does not reuse an entry" 2
            ((mapping (planOf identical (order @ [live 806 0 None]))).Count)
    is "no arrivals preserve both pending entries" [Ambiguous;Ambiguous] (outcomes identical [])
    let unknown = {windows.Head with center=None;positionTrusted=false}
    is "startup reserves a clear positional pair before fallback"
        (Map.ofList [hwnd 701,windows.Head.handle;hwnd 702,hwnd 809])
        (mapping (planOf (List.take 2 gs) [{unknown with handle=hwnd 809};windows.Head]))
    is "one missing rectangle still yields two different startup entries" 2
        (mapping (planOf missing (List.take 2 windows))).Count
    is "one missing rectangle has the same early late result"
        (mapping (planOf missing (List.take 2 windows))) (claimInOrder missing (List.take 2 windows))
    is "minimized observations still consume distinct entries" 2
        (mapping (planOf identical (twins |> List.map (fun w -> {w with positionTrusted=false})))).Count
    let noRects = identical |> List.map (fun g -> {g with windows=[{g.windows.Head with rect=None}]})
    is "two missing rectangles still consume distinct entries" 2 (mapping (planOf noRects twins)).Count
    is "missing rectangle startup and claims agree" (mapping (planOf noRects twins)) (claimInOrder noRects twins)
    let mutable reasons = []
    SavedSession.planWithPositionTrace (fun _ _ _ d -> reasons <- d::reasons) now 30.0 8.0 (List.take 2 gs) [windows.Head] |> ignore
    isTrue "startup reports positional resolution without identity strings" (reasons |> List.exists (function RestorePosition.Selected(_,_,_,false) -> true | _ -> false))

// Symbolic restart fixtures: no desktop observations are used.
do
    let a = tab 901 "app.exe" "title-1"
    let b = tab 902 "other.exe" "title-2"
    let c = tab 903 "app.exe" "title-1"
    let make ts : SavedGroup =
        { windows=ts; centeredTabEdges=[]; tabBarVisibility=None; toolbarPosition = None; tabPosition=None; snapMargin=None; lockPosition=None; desktop=None }
    let groups = [make [a;b]; make [c]]
    let windows = [liveWindow 903 "app.exe" "title-1" None
                   liveWindow 902 "other.exe" "title-2" None
                   liveWindow 901 "app.exe" "title-1" None]
    let mapping gs ws = planOf gs ws |> List.collect (fun g -> g.tabs |> List.map (fun t -> t.live))
    is "restart handles win over cross-group identical titles"
        [Some(hwnd 901);Some(hwnd 902);Some(hwnd 903)] (mapping groups windows)
    is "handle identity survives a changed title"
        [Some(hwnd 901);Some(hwnd 902);Some(hwnd 903)]
        (mapping groups (windows |> List.map (fun w -> {w with title="title-3"})))
    is "unmatched record alone may use remaining title candidate"
        [Some(hwnd 901);Some(hwnd 902);Some(hwnd 904)]
        (mapping groups ({windows.Head with handle=hwnd 904} :: windows.Tail))
    is "different executable refuses reused handle" [None]
        (mapping [make [a]] [liveWindow 901 "other.exe" "title-1" None])
    let closed = {a with closedByUser=true; windowTitle=Some "title-4"}
    is "closed record cannot inherit an ordinary record reservation"
        [None;Some(hwnd 901)] (mapping [make [closed];make [a]] [windows.[2]])
    let collision = {a with exePath=Some "other.exe"; onAllDesktops=true}
    is "shared record cannot inherit a different executable reservation"
        [Some(hwnd 901);None] (mapping [make [a];make [collision]] [windows.[2]])
    is "missing handles retain cross-group ambiguity"
        [Ambiguous;Matched;Ambiguous]
        (planOf groups [windows.[1]] |> List.collect (fun g -> g.tabs |> List.map (fun t -> t.outcome)))

// Greedy centre matching consumes the closest pair across all arrivals first.
do
    let point x = Some(x,0.)
    let pairs saved live = RestorePosition.assign saved live
    let mapping saved live = pairs saved live |> List.map (fun p -> p.savedIndex,p.liveIndex)
    is "crossed positions" [(0,1);(1,0)] (mapping [point 0.;point 100.] [point 100.;point 0.])
    is "three records and two arrivals select closest pairs" [(2,0);(0,1)]
        (mapping [point 0.;point 100.;point 200.] [point 201.;point 2.])
    is "equal distances use saved then live order" [(0,0);(1,1)]
        (mapping [point 0.;point 0.] [point 1.;point 1.])
    is "missing saved geometry follows every known pair" [(1,0);(0,1)]
        (mapping [None;point 0.] [point 0.;point 50.])
    is "missing geometry still receives an available window" [(0,0)] (mapping [None] [point 0.])
    is "greedy differs from global sum minimization" [(1,0);(0,1)]
        (mapping [point 0.;point 10.] [point 9.;point 100.])
    is "pair diagnostics report distance and remaining candidates" [(Some 1.,3);(Some 2.,2)]
        (pairs [point 0.;point 100.;point 200.] [point 201.;point 2.] |> List.map (fun p -> p.distance,p.candidates))
    let make n rect : SavedGroup =
        { windows=[{tab n "app.exe" "title-1" with rect=Some rect}]
          centeredTabEdges=[]; tabBarVisibility=None; toolbarPosition = None; tabPosition=None; snapMargin=None; lockPosition=None; desktop=None }
    let groups = [make 901 (0,0,20,20);make 902 (0,0,200,20)]
    let arrivals = [liveWindow 904 "app.exe" "title-1" (Some(90,0,20,20))
                    liveWindow 903 "app.exe" "title-1" (Some(0,0,20,20))]
    let mutable traced = []
    let result = planWithPairTrace (fun h gi rank distance count -> traced <- traced @ [(h,gi,rank,distance,count)])
                                  (fun _ _ _ _ -> ()) now 30.0 8.0 groups arrivals
    is "rectangle centres distinguish records with identical top left corners"
        [Some(hwnd 903);Some(hwnd 904)] (result |> List.map (fun g -> g.tabs.Head.live))
    is "pair trace identifies each assignment once"
        [(hwnd 903,0,0,Some 0.,2);(hwnd 904,1,0,Some 0.,1)] traced
    for savedCount in 0..4 do
        for liveCount in 0..4 do
            let result = pairs (List.replicate savedCount (point 0.)) (List.replicate liveCount None)
            is "every available pair is consumed" (min savedCount liveCount) result.Length
            is "records are unique" result.Length (result |> List.map (fun p -> p.savedIndex) |> List.distinct |> List.length)
            is "windows are unique" result.Length (result |> List.map (fun p -> p.liveIndex) |> List.distinct |> List.length)

// Visibility survives both a live save and a second restart with only seeds.
for visibility in [None; Some false; Some true] do
    let savedTab = tab 950 "app.exe" "title-1"
    let g : GroupToSave =
        { stripOrder=[savedTab.hwnd]; mirrorOrder=[]; seeds=[]
          centeredTabEdges=[]; tabBarVisibility=visibility; toolbarPosition=None
          tabPosition=None; snapMargin=None; lockPosition=None; desktop=None }
    let saved = write (fun _ -> Some savedTab) [g]
    is "visibility key omitted only for inheritance" visibility.IsNone (isNull saved.[0].["showTabBar"])
    let loaded = saved |> string |> loadText
    is "visibility session round trip" visibility loaded.Head.tabBarVisibility
    is "visibility restore plan" visibility (planOf loaded []).Head.tabBarVisibility
    let waiting = waitingWriteBack loaded |> string |> loadText
    is "visibility waiting group second restart" visibility waiting.Head.tabBarVisibility
for json in ["[]"; "{}"; "{\"showTabBar\":null}"; "{\"showTabBar\":0}"; "{\"showTabBar\":\"false\"}"; "{\"showTabBar\":{}}"; "{\"showTabBar\":[]}"] do
    is "old and malformed visibility follows settings" None (groupTabBarVisibility (JToken.Parse json))
is "visibility key case insensitive" (Some false) (groupTabBarVisibility (JObject.Parse "{\"SHOWTABBAR\":false}"))

// Both live and waiting groups preserve explicit toolbar choices independently.
for position in None :: (toolButtonPositions |> List.map Some) do
    for visibility in [None; Some false; Some true] do
        let savedTab = tab 1 "app.exe" "title-1"
        let group : GroupToSave =
            { stripOrder=[savedTab.hwnd]; mirrorOrder=[]; seeds=[]
              centeredTabEdges=[]; tabBarVisibility=visibility; toolbarPosition=position
              tabPosition=None; snapMargin=None; lockPosition=None; desktop=None }
        let json = write (fun _ -> Some savedTab) [group]
        is "toolbar session key omitted only for inheritance" position.IsNone (isNull json.[0].["toolButtonsPosition"])
        let loaded = json |> string |> loadText
        is "toolbar session round trip" position loaded.Head.toolbarPosition
        is "toolbar restore plan" position (planOf loaded []).Head.toolbarPosition
        let waiting = waitingWriteBack loaded |> string |> loadText
        is "toolbar waiting second restart" position waiting.Head.toolbarPosition
        is "toolbar save preserves visibility" visibility waiting.Head.tabBarVisibility
for raw in ["null"; "true"; "12"; "{}"; "[]"; "\"unknown\""] do
    let json = JArray.Parse("""[{"windows":[{"hwnd":1}]}]""")
    json.[0].["toolButtonsPosition"] <- JToken.Parse raw
    is "session invalid toolbar inherits" None (read json).Head.toolbarPosition
is "session old toolbar inherits" None (read (JArray.Parse("""[{"windows":[{"hwnd":1}]}]"""))).Head.toolbarPosition

printfn ""
printfn "15. A group whose tabs were all closed by hand is written and read back"
printfn "    like any other waiting group, in its order, restart after restart."
let closedWhole =
    let entry i title : PendingTab =
        { tab = { tab (0xA00 + i) browser title with seedSince = Some(daysAgo 1.0); closedByUser = true }
          rank = i; isRestoreSeed = false }
    let g : GroupToSave =
        { stripOrder = []; mirrorOrder = []
          seeds = seedsToSave now seedMaxAgeDays closedTabMaxAgeDays closedTabSaveLimit
                      [entry 2 "title-c"; entry 0 "title-a"; entry 1 "title-b"]
          centeredTabEdges = []; tabBarVisibility = Some false; toolbarPosition = None
          tabPosition = Some "TopRight"; snapMargin = None; lockPosition = Some true; desktop = None }
    write (fun _ -> None) [g] |> asText
let closedBack = loadText closedWhole
is "the group is written" 1 closedBack.Length
is "in its order" ["title-a"; "title-b"; "title-c"] (titlesOf closedBack.[0].windows)
is "with its settings" (Some "TopRight", Some true, Some false)
    (closedBack.[0].tabPosition, closedBack.[0].lockPosition, closedBack.[0].tabBarVisibility)
let closedPlan = (planOf closedBack []).Head
is "all of it waits" [Waiting; Waiting; Waiting] (closedPlan.tabs |> List.map (fun t -> t.outcome))
is "still as closed tabs" [false; false; false] (closedPlan.tabs |> List.map (fun t -> (pendingOfPlanned t).isRestoreSeed))
is "a second restart finds the same group" (titlesOf closedBack.[0].windows)
    (titlesOf (loadText (asText (waitingWriteBack closedBack))).[0].windows)
let closedReopened =
    planOf closedBack [ for i, title in List.indexed ["title-c"; "title-a"; "title-b"] -> liveWindow (0xB00 + i) browser title (at (i*200) 0) ]
is "reopened meanwhile, each is matched to its place" [Some(hwnd 0xB01); Some(hwnd 0xB02); Some(hwnd 0xB00)]
    (closedReopened.Head.tabs |> List.map (fun t -> t.live))


let storeA = "aumid:app-1"
let storeB = "aumid:app-2"
let legacyHost = "ApplicationFrameHost.exe"
let storeGroups tabs = saveScreen [group tabs None None] |> asText |> loadText
let storeClosed h app = { tab h app "title-1" with closedByUser = true; seedSince = Some now }
let storeSaved = storeGroups [storeClosed 1 storeA; storeClosed 2 storeB]
is "store keys survive JSON" [Some storeA; Some storeB] (storeSaved.Head.windows |> List.map (fun t -> t.exePath))
isTrue "store identity keys differ" (identityKey storeA "title-1" <> identityKey storeB "title-1")
let storeWaiting = planOf storeSaved []
is "closed store records wait" [Waiting;Waiting] (storeWaiting.Head.tabs |> List.map (fun t -> t.outcome))
is "store pending records remain closed" [false;false] (storeWaiting.Head.tabs |> List.map (pendingOfPlanned >> fun p -> p.isRestoreSeed))
let storeAgain = waitingWriteBack storeSaved |> asText |> loadText
is "store keys survive waiting save" [Some storeA;Some storeB] (storeAgain.Head.windows |> List.map (fun t -> t.exePath))
let storeReturned = planOf storeAgain [liveWindow 12 storeB "title-1" None; liveWindow 11 storeA "title-1" None]
is "same title store apps return in saved order" [Some(hwnd 11);Some(hwnd 12)] (storeReturned.Head.tabs |> List.map (fun t -> t.live))
let legacySaved = storeGroups [tab 1 legacyHost "title-1"]
is "legacy host is read unchanged" (Some legacyHost) legacySaved.Head.windows.Head.exePath
is "legacy live handle returns despite changed title" (Some(hwnd 1))
    (planOf legacySaved [liveWindow 1 storeA "title-2" None]).Head.tabs.Head.live
is "legacy title fallback returns" (Some(hwnd 11))
    (planOf legacySaved [liveWindow 11 storeA "title-1" None]).Head.tabs.Head.live
let liveStoreSaved = storeGroups [tab 1 storeA "title-1"]
is "saved store trusts unresolved live handle" (Some(hwnd 1))
    (planOf liveStoreSaved [liveWindow 1 legacyHost "title-2" None]).Head.tabs.Head.live
is "different store on reused handle is rejected" None
    (planOf liveStoreSaved [liveWindow 1 storeB "title-1" None]).Head.tabs.Head.live
let unresolvedStore = planOf storeSaved [liveWindow 1 legacyHost "title-1" None]
is "closed store ignores unresolved reused handle" [None;None] (unresolvedStore.Head.tabs |> List.map (fun t -> t.live))
let waitingStoreIdentity = unresolvedStore.Head.tabs.Head |> pendingOfPlanned
is "unresolved wait preserves AUMID" (Some storeA) waitingStoreIdentity.tab.exePath
is "resolved late arrival can claim waiting record" [(storeA,"title-1")]
    (StoreAppPolicy.preferredRestoreMatches storeA "title-1" id
        [(waitingStoreIdentity.tab.exePath.Value,waitingStoreIdentity.tab.windowTitle.Value)])
let prioritySaved = storeGroups [storeClosed 1 legacyHost; storeClosed 2 storeA]
let priorityPlan = planOf prioritySaved [liveWindow 11 storeA "title-1" None]
is "exact store gets priority over earlier legacy record" [None;Some(hwnd 11)]
    (priorityPlan.Head.tabs |> List.map (fun t -> t.live))
let priorityBoth = planOf prioritySaved [liveWindow 11 storeA "title-1" None;liveWindow 12 storeB "title-1" None]
is "legacy takes only remaining arrival" [Some(hwnd 12);Some(hwnd 11)]
    (priorityBoth.Head.tabs |> List.map (fun t -> t.live))
let separatedStore = saveScreen [group [storeClosed 1 storeA] None None;group [storeClosed 2 storeB] None None] |> asText |> loadText
is "different store apps in different groups stay independent" [Some(hwnd 11);Some(hwnd 12)]
    (planOf separatedStore [liveWindow 12 storeB "title-1" None;liveWindow 11 storeA "title-1" None]
     |> List.map (fun g -> g.tabs.Head.live))

let legacyTwins =
    saveScreen [group [{ tab 1 legacyHost "title-1" with renamedTabName = Some "state-1" }] None None
                group [{ tab 2 legacyHost "title-1" with renamedTabName = Some "state-2" }] None None]
    |> asText |> loadText
let mixedLegacyPlan = planOf legacyTwins [liveWindow 11 legacyHost "title-1" None;liveWindow 12 storeA "title-1" None]
is "legacy exact and fallback retain their paired state" [Some "state-1";Some "state-2"]
    (mixedLegacyPlan |> List.map (fun g -> g.tabs.Head.applied.renamedTabName))


for app in [editor;storeA] do
    let saved = storeGroups [storeClosed 1 app]
    let visible = liveWindow 11 app "title-1" None
    let hidden = { visible with canRestoreClosedTab=false }
    let hiddenPlan = planOf saved [hidden]
    is "hidden closed match waits" Waiting hiddenPlan.Head.tabs.Head.outcome
    is "hidden closed match keeps its key" (Some app) (pendingOfPlanned hiddenPlan.Head.tabs.Head).tab.exePath
    is "hidden closed match stays closed" false (pendingOfPlanned hiddenPlan.Head.tabs.Head).isRestoreSeed
    is "visible closed match returns" (Some(hwnd 11)) (planOf saved [visible]).Head.tabs.Head.live
    is "hidden reused handle cannot take a closed record" None
        (planOf saved [{hidden with handle=hwnd 1}]).Head.tabs.Head.live
    let visiblePeer = {visible with handle=hwnd 12}
    is "hidden twin cannot steal visible match" (Some(hwnd 12))
        (planOf saved [hidden;visiblePeer]).Head.tabs.Head.live
    let alive = storeGroups [tab 1 app "title-1"]
    is "nonclosed hidden handle still returns" (Some(hwnd 1))
        (planOf alive [{hidden with handle=hwnd 1}]).Head.tabs.Head.live
    is "nonclosed hidden title still returns" (Some(hwnd 11)) (planOf alive [hidden]).Head.tabs.Head.live
    let mixed = storeGroups [storeClosed 1 app;tab 2 app "title-1"]
    is "mixed records use visible and hidden candidates separately" [Some(hwnd 12);Some(hwnd 11)]
        ((planOf mixed [hidden;visiblePeer]).Head.tabs |> List.map (fun t -> t.live))
for visible,cloak,away,expected in
    [true,Some 0,false,true; false,Some 0,false,false
     true,Some 1,false,false; true,Some 2,false,false
     true,Some 2,true,true; true,Some 3,true,false
     true,Some 4,true,false; false,Some 2,true,false;true,None,false,false] do
    is "closed candidate visibility policy" expected (closedCandidateVisible visible cloak away)
let hostWaiting = { liveWindow 11 legacyHost "title-1" None with canMatchByTitle=false }
is "unresolved host cannot consume legacy title during grace" [None;None]
    ((planOf prioritySaved [hostWaiting]).Head.tabs |> List.map (fun t -> t.live))
is "expired host grace permits legacy title" [Some(hwnd 11);None]
    ((planOf prioritySaved [{hostWaiting with canMatchByTitle=true}]).Head.tabs |> List.map (fun t -> t.live))
is "resolved key takes exact record after waiting" [None;Some(hwnd 11)]
    ((planOf prioritySaved [{hostWaiting with exePath=storeA;canMatchByTitle=true}]).Head.tabs |> List.map (fun t -> t.live))
is "host title grace does not block a live handle" (Some(hwnd 1))
    (planOf legacySaved [{hostWaiting with handle=hwnd 1}]).Head.tabs.Head.live

if failures = 0 then printfn "%d checks, all passed." checks
else printfn "%d checks, %d FAILED." checks failures
exit (if failures = 0 then 0 else 1)
