// Run with: dotnet fsi WtProgram/Shared/StoreAppPolicy.Tests.fsx
#load "AppPath.fs"
#load "StoreAppPolicy.fs"
#load "Regroup.fs"
#load "WindowTabPolicy.fs"
#load "RestorePosition.fs"
#load "ClosedTabClaim.fs"

open Bemo

let mutable passed = 0
let check name condition =
    if not condition then failwithf "FAIL: %s" name
    passed <- passed + 1

let host = @"C:\Fixtures\ApplicationFrameHost.exe"
let other = @"C:\Fixtures\AppA.exe"
let idA = "Vendor.AppA_xxxx!App"
let idB = "Vendor.AppB_xxxx!App"
let appA = StoreAppPolicy.key host (Some idA)
let appB = StoreAppPolicy.key host (Some idB)
check "host gets an opaque AUMID key" (appA = "aumid:" + idA)
check "applications are distinct" (not (AppPath.sameApp appA appB))
check "ordinary processes retain their path" (StoreAppPolicy.key other (Some idA) = other)
check "unknown identity retains host" (StoreAppPolicy.key host None = host)
check "empty identity retains host" (StoreAppPolicy.key host (Some " ") = host)
check "taskbar group identity is rejected" (StoreAppPolicy.key host (Some "WindowTabs.Group.Symbolic") = host)
check "host name is case insensitive" (StoreAppPolicy.key (host.ToUpperInvariant()) (Some idA) = appA)
check "no executable collision" (not (AppPath.sameApp appA host))
check "normalization keeps opaque identity" (AppPath.normalize appA = appA)
check "application ID case is preserved" (not (AppPath.sameApp appA ("aumid:" + idA.ToLowerInvariant())))
check "same package different application remains distinct"
    (not (AppPath.sameApp appA (StoreAppPolicy.key host (Some "Vendor.AppA_xxxx!Other"))))

let empty = StoreAppPolicy.marker :: StoreAppPolicy.settingKeys |> List.map (fun k -> k, []) |> Map.ofList
let legacy = empty |> Map.add "IncludedPaths" [host] |> Map.add "AutoGroupingPaths" [host] |> Map.add "Category3Paths" [host]
let inherited = StoreAppPolicy.inheritSettings host appA legacy
for name in ["IncludedPaths"; "AutoGroupingPaths"; "Category3Paths"] do
    check ("copies " + name) (AppPath.containsApp inherited.[name] appA)
    check ("keeps legacy " + name) (AppPath.containsApp inherited.[name] host)
check "records initialization" (AppPath.containsApp inherited.[StoreAppPolicy.marker] appA)
check "inheritance is idempotent" (StoreAppPolicy.inheritSettings host appA inherited = inherited)
let both = StoreAppPolicy.inheritSettings host appB inherited
check "second app inherits independently" (AppPath.containsApp both.["Category3Paths"] appB)
let edited = inherited |> Map.add "IncludedPaths" [host] |> Map.add "AutoGroupingPaths" [host] |> Map.add "Category3Paths" [host]
check "explicit off and category zero survive rediscovery" (StoreAppPolicy.inheritSettings host appA edited = edited)
let changedHost = edited |> Map.add "Category5Paths" [host]
check "later legacy edits do not change initialized app" (StoreAppPolicy.inheritSettings host appA changedHost = changedHost)
let off = empty |> Map.add "ExcludedPaths" [host] |> StoreAppPolicy.inheritSettings host appA
check "inherits exclusions for default-on mode" (AppPath.containsApp off.["ExcludedPaths"] appA)
let defaults = StoreAppPolicy.inheritSettings host appA empty
check "all-default app is still listed" (defaults.[StoreAppPolicy.marker] = [appA])
check "default membership is preserved" (StoreAppPolicy.settingKeys |> List.forall (fun k -> defaults.[k].IsEmpty))
let partial = legacy |> Map.add "ExcludedPaths" [appA] |> StoreAppPolicy.inheritSettings host appA
check "existing explicit values are not overwritten" (not (AppPath.containsApp partial.["IncludedPaths"] appA))
check "non-store key does not migrate" (StoreAppPolicy.inheritSettings host other legacy = legacy)
check "opaque identity is not a versioned executable" (not (AppPath.isVersioned appA))
let groups : Regroup.GroupView<int> list =
    [ { id = 1; procPaths = [appB]; categories = [0]; count = 1; rank = 0 }
      { id = 2; procPaths = [appA]; categories = [0]; count = 1; rank = 1 } ]
check "hosted applications do not auto-group together" (Regroup.chooseGroup None appA 0 groups = Some 2)
check "hosted applications can share an explicit category"
    (Regroup.chooseGroup None appA 3 [{ groups.[0] with categories = [3] }] = Some 1)

let lifetime : StoreAppPolicy.WindowIdentity = { pid = 101u; generation = 1 }
let resolved = StoreAppPolicy.rememberIdentity 0L lifetime (Some appA)
let missed = StoreAppPolicy.rememberIdentity 0L lifetime None
check "resolved identity survives beyond retry interval"
    (StoreAppPolicy.cachedIdentity 999999L lifetime (Some resolved) = Some resolved)
check "unresolved identity is throttled before deadline"
    (StoreAppPolicy.cachedIdentity (StoreAppPolicy.retryMilliseconds - 1L) lifetime (Some missed) = Some missed)
check "unresolved identity retries at deadline"
    (StoreAppPolicy.cachedIdentity StoreAppPolicy.retryMilliseconds lifetime (Some missed) = None)
check "a reused HWND in the same PID invalidates a successful identity"
    (StoreAppPolicy.cachedIdentity 1L { lifetime with generation = 2 } (Some resolved) = None)
check "a different PID invalidates a successful identity"
    (StoreAppPolicy.cachedIdentity 1L { lifetime with pid = 102u } (Some resolved) = None)
check "reuse invalidates even a throttled failure"
    (StoreAppPolicy.cachedIdentity 1L { lifetime with generation = 2 } (Some missed) = None)
check "forgetting a window forces a fresh lookup"
    (StoreAppPolicy.cachedIdentity 1L lifetime None = None)
let mutable nativeReads = 0
let mutable entry = None
let lookup now identity result =
    match StoreAppPolicy.cachedIdentity now identity entry with
    | Some cached -> cached.app
    | None ->
        nativeReads <- nativeReads + 1
        let cached = StoreAppPolicy.rememberIdentity now identity result
        entry <- Some cached
        cached.app
for now in 0L..1999L do lookup now lifetime None |> ignore
check "two thousand failed hot-path reads perform only one resolution" (nativeReads = 1)
lookup 2000L lifetime (Some appA) |> ignore
for now in 2001L..10000L do lookup now lifetime None |> ignore
check "temporary failures never replace a resolved app" (nativeReads = 2 && entry.Value.app = Some appA)
lookup 10001L { lifetime with generation = 2 } (Some appB) |> ignore
check "same-process HWND reuse actually performs a new resolution" (nativeReads = 3 && entry.Value.app = Some appB)

let discovered = [host, appA; host, appB; host, appA]
let attempted, batch = StoreAppPolicy.inheritBatch Set.empty discovered legacy
check "one batch includes both apps without duplicate attempts" (attempted.Count = 2)
check "one batch inherits both sets of values"
    (AppPath.containsApp batch.["Category3Paths"] appA && AppPath.containsApp batch.["Category3Paths"] appB)
let againAttempted, failedWrite = StoreAppPolicy.inheritBatch attempted discovered legacy
check "failed persistence does not trigger another inheritance attempt"
    (againAttempted = attempted && failedWrite = legacy)
check "failed persistence yields no new write candidates"
    (StoreAppPolicy.newInheritances attempted discovered = [])
let appC = StoreAppPolicy.key host (Some "Vendor.AppC_xxxx!App")
check "later discovery only attempts the newly found app"
    (StoreAppPolicy.newInheritances attempted (discovered @ [(host, appC)]) = [(host, appC)])
check "successful persistence does not overwrite a later explicit off"
    (snd (StoreAppPolicy.inheritBatch attempted discovered edited) = edited)
check "ordinary paths cannot enter inheritance attempts"
    (StoreAppPolicy.newInheritances Set.empty [(host, other)] = [])

let admission : StoreAppPolicy.HostTab = { identity = lifetime; settingsGeneration = 0L }
let admissions = Map.ofList [(1, admission); (2, admission)]
let remaining = StoreAppPolicy.retainMembers (Set.singleton 2) admissions
check "last group removal releases the exception" (not (remaining.ContainsKey 1))
check "membership in another group keeps the exception" (remaining.ContainsKey 2)
check "group exit releases all abandoned exceptions"
    ((StoreAppPolicy.retainMembers Set.empty admissions).IsEmpty)
check "late identification keeps an unchanged admission"
    (StoreAppPolicy.keepHostTab lifetime (Some appA) Map.empty (Some admission))
check "same-process handle reuse does not inherit an admission"
    (not (StoreAppPolicy.keepHostTab { lifetime with generation = 2 } (Some appA) Map.empty (Some admission)))
let generation, changes = StoreAppPolicy.recordAppChange 0L appA Map.empty
check "editing an unidentified app does not affect another app"
    (StoreAppPolicy.keepHostTab lifetime (Some appB) changes (Some admission))
check "an edit while unidentified expires retention when the app resolves"
    (not (StoreAppPolicy.keepHostTab lifetime (Some appA) changes (Some admission)))
check "an admission made after the edit is independent"
    (StoreAppPolicy.keepHostTab lifetime (Some appA) changes (Some { admission with settingsGeneration = generation }))
let _, changesAgain = StoreAppPolicy.recordAppChange generation appA changes
check "another explicit edit expires the newer admission"
    (not (StoreAppPolicy.keepHostTab lifetime (Some appA) changesAgain (Some { admission with settingsGeneration = generation })))
// An app-off window may still be effectively enabled by retention. Feed that
// actual state to the same exclusion function used by the window-row setter.
let retained = StoreAppPolicy.keepHostTab lifetime (Some appA) Map.empty (Some admission)
let exclusions = WindowTabPolicy.setEnabled 1 101 appA (false || retained) false Map.empty
check "explicit window off records an exclusion even when app Tabs is off"
    (WindowTabPolicy.isExcluded 1 101 exclusions)
check "an explicit exclusion takes priority over a retained tab"
    (not (not (WindowTabPolicy.isExcluded 1 101 exclusions) && retained))
// Admission is deferred only before ordinary grouping has chosen a home.
let defer app age intent = StoreAppPolicy.admissionRetryDelay app age intent
check "unidentified new frame is deferred" (defer host (Some 0L) false = Some 250)
check "several admission retries fit before the deadline"
    (StoreAppPolicy.admissionPollMilliseconds * 2L < StoreAppPolicy.admissionGraceMilliseconds)
check "unidentified frame is still deferred at the identity retry"
    (defer host (Some StoreAppPolicy.retryMilliseconds) false = Some 250)
check "last retry is bounded by the remaining grace"
    (defer host (Some (StoreAppPolicy.admissionGraceMilliseconds - 1L)) false = Some 1)
check "deadline admits with the existing host key"
    (defer host (Some StoreAppPolicy.admissionGraceMilliseconds) false = None)
check "older frame is never deferred" (defer host (Some 10000L) false = None)
check "unknown first-seen time is not a new frame" (defer host None false = None)
check "invalid negative age does not defer" (defer host (Some -1L) false = None)
check "resolved frame is admitted immediately" (defer appA (Some 0L) false = None)
check "ordinary application is admitted immediately" (defer other (Some 0L) false = None)
let intent placement moved = StoreAppPolicy.hasAdmissionIntent placement moved
let appearanceMode = ClosedTabClaim.restoreMode false false false
let fullMode = ClosedTabClaim.restoreMode true false false
let claimedEntry, claimedSet, remainingEntries =
    ClosedTabClaim.take 1 ((=) 1) Set.empty [1] |> Option.get
check "appearance claim is consumed without choosing placement"
    (claimedSet.Contains 1 && remainingEntries.IsEmpty && claimedEntry = 1 && appearanceMode = ClosedTabClaim.ColorsAndName)
check "appearance-only restoration keeps waiting for identity"
    (defer host (Some 250L) (intent false false) = Some 250)
check "appearance claim is not consumed twice"
    (ClosedTabClaim.take 1 ((=) 1) claimedSet [1] = None)
check "full-state reservation without a destination keeps waiting"
    (fullMode = ClosedTabClaim.FullState && defer host (Some 250L) (intent false false) = Some 250)
check "explicit placement bypasses waiting" (defer host (Some 0L) (intent true false) = None)
check "remembered move bypasses waiting" (defer host (Some 250L) (intent false true) = None)
// Only an active deferred admission gets faster negative-cache retries.
let waiting = { StoreAppPolicy.beginAdmission 0L false missed with admissionDeferred = true }
check "deferred lookup stays cached before the poll interval"
    (StoreAppPolicy.cachedIdentity 249L lifetime (Some waiting) = Some waiting)
check "deferred lookup retries at the poll interval"
    (StoreAppPolicy.cachedIdentity 250L lifetime (Some waiting) = None)
let secondMiss = StoreAppPolicy.rememberNextIdentity 250L lifetime None (Some waiting)
check "retry preserves first-candidate grace origin"
    (secondMiss.admissionStartedAt = Some 0L && StoreAppPolicy.admissionAge 500L secondMiss = Some 500L)
check "next deferred pass can retry again"
    (StoreAppPolicy.cachedIdentity 500L lifetime (Some secondMiss) = None)
check "nondeferred lookup keeps its two-second interval"
    (StoreAppPolicy.cachedIdentity 250L lifetime (Some missed) = Some missed)
let lastMiss = StoreAppPolicy.rememberNextIdentity 2750L lifetime None (Some waiting)
check "grace expiry restores the ordinary negative-cache interval"
    (StoreAppPolicy.cachedIdentity 3000L lifetime (Some lastMiss) = Some lastMiss)
check "ending admission restores the ordinary interval immediately"
    (StoreAppPolicy.cachedIdentity 500L lifetime (Some { secondMiss with admissionDeferred = false }) |> Option.isSome)
let found = StoreAppPolicy.rememberNextIdentity 500L lifetime (Some appA) (Some secondMiss)
check "positive identity remains cached during deferred admission"
    (StoreAppPolicy.cachedIdentity 1000L lifetime (Some found) = Some found)
check "in-flight lookup cannot reenter after the short interval"
    (StoreAppPolicy.cachedIdentity 1000L lifetime (Some { waiting with querying = true }) |> Option.isSome)
let hiddenProbe = StoreAppPolicy.rememberIdentity 0L lifetime None
let hiddenRetry = StoreAppPolicy.rememberNextIdentity 8000L lifetime None (Some hiddenProbe)
check "hidden identity queries never start admission grace"
    (hiddenRetry.admissionStartedAt.IsNone && StoreAppPolicy.admissionAge 10000L hiddenRetry = None)
let shownCandidate = StoreAppPolicy.beginAdmission 10000L false hiddenRetry
let shownWaiting = { shownCandidate with admissionDeferred = true }
check "first visible candidate gets a full grace after a long hidden interval"
    (defer host (StoreAppPolicy.admissionAge 10000L shownWaiting) false = Some 250)
check "repeated candidate passes preserve the first candidate time"
    ((StoreAppPolicy.beginAdmission 10500L false shownWaiting).admissionStartedAt = Some 10000L)
let shownMiss = StoreAppPolicy.rememberNextIdentity 10000L lifetime None (Some shownWaiting)
check "deferred retry is fast even when initial identity query was long ago"
    (StoreAppPolicy.cachedIdentity 10250L lifetime (Some shownMiss) = None)
let shownResolved = StoreAppPolicy.rememberNextIdentity 10250L lifetime (Some appA) (Some shownMiss)
check "identity resolved inside candidate grace admits immediately"
    (defer appA (StoreAppPolicy.admissionAge 10250L shownResolved) false = None &&
     shownResolved.admissionStartedAt = Some 10000L)
check "hidden time does not expire a candidate just before its deadline"
    (defer host (StoreAppPolicy.admissionAge 12999L shownMiss) false = Some 1)
check "candidate grace expires relative to the visible candidate pass"
    (defer host (StoreAppPolicy.admissionAge 13000L shownMiss) false = None)
let nearDeadlineMiss = StoreAppPolicy.rememberNextIdentity 12750L lifetime None (Some shownMiss)
check "candidate expiry restores the ordinary two-second cache interval"
    (StoreAppPolicy.cachedIdentity 13000L lifetime (Some nearDeadlineMiss) = Some nearDeadlineMiss)
let admittedShown = StoreAppPolicy.completeAdmission shownWaiting
check "admitted frame retains its original candidate time through hide and show"
    ((StoreAppPolicy.beginAdmission 20000L true admittedShown).admissionStartedAt = Some 10000L &&
     not admittedShown.admissionDeferred)
check "already grouped frame cannot start a first candidate grace"
    ((StoreAppPolicy.beginAdmission 10000L true hiddenRetry).admissionStartedAt.IsNone)
check "ungrouped frame without an earlier candidate may start admission"
    ((StoreAppPolicy.beginAdmission 10000L false (StoreAppPolicy.completeAdmission hiddenRetry)).admissionStartedAt = Some 10000L)
let moved = StoreAppPolicy.noteAdmissionMove waiting
let movedResolved = StoreAppPolicy.rememberNextIdentity 500L lifetime (Some appA) (Some moved)
check "move start is retained after lookup and resolution"
    (movedResolved.admissionMoveStarted && movedResolved.app = Some appA)
check "completed move stops the unresolved admission wait"
    (defer host (Some 500L) (intent false moved.admissionMoveStarted) = None)
check "movement restores normal lookup frequency"
    (StoreAppPolicy.cachedIdentity 500L lifetime (Some moved) = Some moved)
check "move outside deferred admission does not create a marker"
    (not (StoreAppPolicy.noteAdmissionMove missed).admissionMoveStarted)
let reused = StoreAppPolicy.rememberNextIdentity 750L { lifetime with generation = 2 } None (Some moved)
check "handle reuse clears admission movement and candidate age"
    (not reused.admissionMoveStarted && not reused.admissionDeferred && reused.admissionStartedAt.IsNone)
// The live scheduler uses this same deadline calculation with a single token.
let schedule = StoreAppPolicy.windowPassSchedule
let retryDue, firstDue = schedule 0L 250 true None None
check "first deferred pass reserves a shared deadline" (retryDue = Some 250L && firstDue = 250L)
let _, ordinaryEarly = schedule 10L 50 false retryDue (Some firstDue)
check "ordinary event can bring the pass forward" (ordinaryEarly = 60L)
let mutable eventDue = ordinaryEarly
for now in [40L; 80L; 120L; 160L; 200L; 240L; 249L] do
    let _, due = schedule now 50 false retryDue (Some eventDue)
    eventDue <- due
check "continuous events cannot push the pass past the retry deadline" (eventDue = 250L)
let earliest, combined = schedule 20L 100 true retryDue (Some firstDue)
check "multiple deferred frames share the earliest deadline" (earliest = Some 120L && combined = 120L)
check "a deferred request preserves an earlier pending pass"
    (snd (schedule 20L 250 true retryDue (Some 60L)) = 60L)
check "an overdue retry remains immediately runnable"
    (snd (schedule 300L 50 false retryDue None) = 250L)
check "without deferred frames ordinary trailing debounce is unchanged"
    (schedule 300L 50 false None (Some 320L) = (None, 350L))
check "a suspended pass can rearm the same shared deadline"
    (schedule 250L 250 true None None = (Some 500L, 500L))
// Two unresolved frames make no temporary host group. Once resolved, both
// use the ordinary category choice, including the synchronously added member.
let categoryHome : Regroup.GroupView<int> =
    { id = 1; procPaths = [appB]; categories = [3]; count = 1; rank = 1 }
check "both unidentified frames wait independently"
    (defer host (Some 0L) false = Some 250 && defer host (Some 500L) false = Some 250)
check "first resolved frame chooses the existing category"
    (defer appA (Some 2000L) false = None && Regroup.chooseGroup None appA 3 [categoryHome] = Some 1)
let joinedHome = { categoryHome with procPaths = [appB; appA]; categories = [3; 3]; count = 2 }
check "second resolved frame joins the same category"
    (defer appA (Some 2250L) false = None && Regroup.chooseGroup None appA 3 [joinedHome] = Some 1)
check "a still-unresolved sibling does not block a resolved frame"
    (defer host (Some 2250L) false = Some 250 && defer appA (Some 2250L) false = None)
// Check the interval passed to the actual timer, not only the logical deadline.
let overdue = snd (schedule 300L 50 false (Some 250L) None)
check "past deadline keeps its due time but produces a one-ms timer interval"
    (overdue = 250L && StoreAppPolicy.windowPassTimerDelay 300L overdue = 1)
check "deadline equal to now produces a one-ms timer interval"
    (StoreAppPolicy.windowPassTimerDelay 250L 250L = 1)
check "future deadline keeps its remaining timer interval"
    (StoreAppPolicy.windowPassTimerDelay 250L 500L = 250)
let mutable automaticCalls = 0
let automaticChoice () =
    automaticCalls <- automaticCalls + 1
    Some(Some 1, true)
let freshForMoved = StoreAppPolicy.chooseAdmissionGroup (fun () -> movedResolved.admissionMoveStarted) automaticChoice
check "resolved moved frame chooses a fresh group without auto grouping"
    (freshForMoved = Some(None, false) && automaticCalls = 0)
check "unresolved moved frame also chooses a fresh group"
    (StoreAppPolicy.chooseAdmissionGroup (fun () -> moved.admissionMoveStarted) automaticChoice = Some(None, false) && automaticCalls = 0)
let mutable moveDuringLookup = false
let interruptedChoice = StoreAppPolicy.chooseAdmissionGroup (fun () -> moveDuringLookup) (fun () ->
    moveDuringLookup <- true
    Some(Some 1, true))
check "move delivered during lookup overrides the selected existing group"
    (interruptedChoice = Some(None, false))
check "unmoved admission retains its ordinary destination"
    (StoreAppPolicy.chooseAdmissionGroup (fun () -> false) automaticChoice = Some(Some 1, true))
let completed = StoreAppPolicy.completeAdmission movedResolved
check "successful admission consumes movement and deferred state"
    (not completed.admissionMoveStarted && not completed.admissionDeferred && completed.app = Some appA)
check "consumed movement does not override a later grouping request"
    (StoreAppPolicy.chooseAdmissionGroup (fun () -> completed.admissionMoveStarted) automaticChoice = Some(Some 1, true))
// The same policy produces the decision and fixed diagnostic reason used live.
let decide app frame age placement moved reserved =
    StoreAppPolicy.admissionDecision app frame age placement moved reserved
check "pending full-state reservation defers with a reservation reason"
    (decide host true (Some 250L) false false true = (Some 250, "reservation"))
check "reservation still permits another deferred pass"
    (decide host true (Some 500L) false false true = (Some 250, "reservation"))
check "reservation does not prevent admission after identity resolves"
    (decide appA true (Some 500L) false false true = (None, "resolved"))
check "reservation does not extend the grace deadline"
    (decide host true (Some StoreAppPolicy.admissionGraceMilliseconds) false false true = (None, "grace-expired"))
check "movement overrides a resolved identity and reservation"
    (decide appA true (Some 500L) false true true = (None, "moved"))
check "explicit placement still admits an unresolved reserved frame"
    (decide host true (Some 500L) true false true = (None, "placement"))
check "non-frame admission is identified without deferral"
    (decide host false (Some 0L) false false false = (None, "not-frame"))
check "ordinary process is not a deferred frame"
    (decide other false None false false false = (None, "not-frame"))
check "unreserved unresolved frame keeps waiting"
    (decide host true (Some 0L) false false false = (Some 250, "unresolved"))
check "missing identity age admits with an explicit diagnostic"
    (decide host true None false false true = (None, "age-unknown"))
// Saved positions remain in the reservation; the original claim is already spent.
let fullEntry, fullClaimed, fullRemaining = ClosedTabClaim.take 2 ((=) (2, 7)) Set.empty [(2, 7)] |> Option.get
check "full-state entry is taken once before reservation retries"
    (fullEntry = (2, 7) && fullRemaining.IsEmpty &&
     ClosedTabClaim.take 2 (fun _ -> true) fullClaimed [(2, 7)] = None)
let replacement = StoreAppPolicy.rememberNextIdentity 20000L { lifetime with generation = 2 } None (Some admittedShown)
let replacementCandidate = StoreAppPolicy.beginAdmission 25000L false replacement
check "new generation gets a new full grace despite the old admission"
    (replacement.admissionStartedAt.IsNone && replacementCandidate.admissionStartedAt = Some 25000L &&
     defer host (StoreAppPolicy.admissionAge 25000L replacementCandidate) false = Some 250)
let otherProcess = StoreAppPolicy.rememberNextIdentity 20000L { lifetime with pid = 102u } None (Some admittedShown)
check "different process cannot inherit candidate time" otherProcess.admissionStartedAt.IsNone

// Restore compatibility never merges two resolved app identities.
check "same app title match" (StoreAppPolicy.restoreMatchRank appA appA = Some 0)
check "legacy host title fallback" (StoreAppPolicy.restoreMatchRank host appA = Some 1)
check "unresolved title waits" (StoreAppPolicy.restoreMatchRank appA host = None)
check "different apps never title match" (StoreAppPolicy.restoreMatchRank appA appB = None)
check "ordinary title match unchanged" (StoreAppPolicy.restoreMatchRank other other = Some 0)
check "legacy host handle matches" (StoreAppPolicy.restoreHandleMatches host appA)
check "unresolved handle matches" (StoreAppPolicy.restoreHandleMatches appA host)
check "different apps never handle match" (not (StoreAppPolicy.restoreHandleMatches appA appB))
check "ordinary handle cannot match a host" (not (StoreAppPolicy.restoreHandleMatches other host))
let choose app = StoreAppPolicy.preferredRestoreMatches app "title-1" id
check "exact record wins over earlier legacy record"
    (choose appA [(host,"title-1"); (appA,"title-1"); (appB,"title-1")] = [(appA,"title-1")])
check "legacy record remains usable" (choose appA [(host,"title-1")] = [(host,"title-1")])
check "title must agree" (choose appA [(host,"title-2"); (appA,"title-2")] = [])
check "unresolved arrival cannot take resolved record" (choose host [(appA,"title-1")] = [])
let resolvedApp = StoreAppPolicy.rememberApp host appA
check "identity resolves without title change" (choose resolvedApp [(appA,"title-1")] = [(appA,"title-1")])
check "resolved cache survives child removal" (StoreAppPolicy.rememberApp resolvedApp host = appA)
check "resolved cache survives missing path" (StoreAppPolicy.rememberApp resolvedApp "" = appA)
check "unresolved cache stays host" (StoreAppPolicy.rememberApp host host = host)
check "ordinary cache unchanged" (StoreAppPolicy.rememberApp other other = other)
check "identity keys preserve distinct apps"
    (not (ClosedTabClaim.sameIdentity (appA,"title-1") (appB,"title-1")))
check "legacy compatibility is not an ambiguity alias"
    (ClosedTabClaim.heldIndices [((host,"title-1"),1,true); ((appA,"title-1"),2,false)] = Set.empty)
check "different apps do not hold each other"
    (ClosedTabClaim.heldIndices [((appA,"title-1"),1,true); ((appB,"title-1"),2,false)] = Set.empty)
check "same app across groups stays held"
    (ClosedTabClaim.heldIndices [((appA,"title-1"),1,true); ((appA,"title-1"),2,false)] = Set.singleton 0)


check "unresolved title waits before admission" (not (StoreAppPolicy.restoreTitleReady host None))
check "unresolved title waits during grace" (not (StoreAppPolicy.restoreTitleReady host (Some 2999L)))
check "unresolved title resumes at grace end" (StoreAppPolicy.restoreTitleReady host (Some 3000L))
check "unresolved title remains available after grace" (StoreAppPolicy.restoreTitleReady host (Some 8000L))
check "resolved title does not wait" (StoreAppPolicy.restoreTitleReady appA (Some 0L))
check "ordinary title does not wait" (StoreAppPolicy.restoreTitleReady other None)

printfn "StoreAppPolicy: %d passed" passed
