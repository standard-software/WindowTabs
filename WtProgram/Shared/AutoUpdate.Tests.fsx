// TestRuntime: Framework
#load "AutoUpdate.fs"
open System
open Bemo
let check name value = if not value then failwith name
let today = DateTime(2000, 1, 2)
let current = "ss_2000.01.01"
let due enabled date day version visible roll = AutoUpdate.shouldCheck enabled date day version visible roll
check "enabled by default at caller; selected hour" (due true "" today current false 0)
for roll in 1 .. 9 do check "nine hours out of ten do nothing" (not (due true "" today current false roll))
check "disabled" (not (due false "" today current false 0))
check "visible" (not (due true "" today current true 0))
check "development" (not (due true "" today (current + "_next1") false 0))
check "development suffix" (AutoUpdate.isDevelopment (current + "_next2_build1"))
check "release" (not (AutoUpdate.isDevelopment current))
let deferred = AutoUpdate.dateKey today
check "invariant date" (deferred = "2000-01-02")
check "same local date" (not (due true deferred (today.AddHours(23.9)) current false 0))
check "next local date" (due true deferred (today.AddDays(1.0)) current false 0)
check "past date" (due true "2000-01-01" today current false 0)
check "future date is not today" (due true "2000-01-03" today current false 0)
check "invalid date is not today" (due true "invalid" today current false 0)
let newer a b = a < b
check "newer release" (AutoUpdate.shouldNotify newer true "" today "1" false "2")
check "same release" (not (AutoUpdate.shouldNotify newer true "" today "1" false "1"))
check "older release" (not (AutoUpdate.shouldNotify newer true "" today "2" false "1"))
check "disabled during fetch" (not (AutoUpdate.shouldNotify newer false "" today "1" false "2"))
check "deferred during fetch" (not (AutoUpdate.shouldNotify newer true deferred today "1" false "2"))
check "notification appeared during fetch" (not (AutoUpdate.shouldNotify newer true "" today "1" true "2"))
check "dismissed without deferral can check again" (due true "" today current false 0)
check "dismissed without deferral can notify again" (AutoUpdate.shouldNotify newer true "" today "1" false "2")
check "idle update allowed" (AutoUpdate.canStartUpdate false false)
check "dialog blocks update" (not (AutoUpdate.canStartUpdate true false))
check "updating blocks second update" (not (AutoUpdate.canStartUpdate false true))
check "updating blocks automatic work" (not (AutoUpdate.canRunAutomatic true))
check "failure permits automatic retry" (AutoUpdate.canRunAutomatic false)
printfn "Auto-update policy: PASS"
