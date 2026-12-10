namespace Bemo
open System
open System.Globalization

module AutoUpdate =
    let canStartUpdate dialogBusy updating = not dialogBusy && not updating
    let canRunAutomatic updating = not updating
    let dateKey (today: DateTime) = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
    let isDevelopment (version: string) =
        not (isNull version) && version.Contains("_next")
    let canCheck enabled deferredDate today version visible =
        enabled && not visible && not (isDevelopment version) && deferredDate <> dateKey today
    let shouldCheck enabled deferredDate today version visible roll =
        canCheck enabled deferredDate today version visible && roll = 0
    let shouldNotify isNewer enabled deferredDate today version visible latest =
        canCheck enabled deferredDate today version visible && isNewer version latest
