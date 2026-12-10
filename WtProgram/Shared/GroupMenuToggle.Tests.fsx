#r "System.Drawing"
#load "AddTabButton.fs"
open Bemo

let check name expected actual =
    if expected <> actual then failwith name

let slots = [AddTabButton.GroupMenu; AddTabButton.AtStart; AddTabButton.AtEnd;
             AddTabButton.CloseAll true; AddTabButton.CloseAll false]
let opener = Some((1, 0), AddTabButton.GroupMenu)
let hits = None :: [for owner in [1; 2] do
                    for edge in [0 .. 3] do
                     for slot in slots do yield Some((owner, edge), slot)]
for opened in hits do
 for hit in hits do
    let expected = opened.IsSome && opened = hit && snd opened.Value = AddTabButton.GroupMenu
    check "only the same group-menu button consumes a dismiss press" expected
        (AddTabButton.consumesMenuDismissPress opened hit)

// Model the hook consuming the closing down before the strip can arm a click.
// A release anywhere, a missing down, and a later ordinary click must be safe.
for release in hits do
    check "the opener's down is consumed" true (AddTabButton.consumesMenuDismissPress opener opener)
    let state, click = AddTabButton.press false true release None
    check "unpaired release never opens" None click
    check "release leaves no pending press" None state
    let pressed, earlyClick = AddTabButton.press true false opener state
    check "next down does not open" None earlyClick
    let idle, nextClick = AddTabButton.press false true opener pressed
    check "next ordinary click opens" opener nextClick
    check "ordinary click leaves no pending press" None idle

// Esc, a selected item, and clicks elsewhere cannot leave a suppression marker:
// there is no retained toggle state; all nonmatching downs retain the old policy.
for hit in hits do
 if not (AddTabButton.consumesMenuDismissPress opener hit) then
    let pressed, _ = AddTabButton.press true false hit None
    let _, click = AddTabButton.press false true hit pressed
    check "other buttons retain their click" hit click
printfn "PASS: group-menu toggle identity and release sequences"
