namespace Bemo

open System
open System.Globalization
open System.Text.RegularExpressions

module UpdateVersion =
    let private parse (version: string) =
        if isNull version then None
        else
            let matched = Regex.Match(version, @"\Ass_(?:jp_)?([0-9]{4}\.[0-9]{2}\.[0-9]{2})(?:\.([0-9]+))?\z")
            if not matched.Success then None
            else
                let revisionText = if matched.Groups.[2].Success then matched.Groups.[2].Value else "0"
                match DateTime.TryParseExact(matched.Groups.[1].Value, "yyyy.MM.dd", CultureInfo.InvariantCulture, DateTimeStyles.None),
                      Int32.TryParse(revisionText, NumberStyles.None, CultureInfo.InvariantCulture) with
                | (true, date), (true, revision) -> Some(date, revision)
                | _ -> None

    // A development build (ss_YYYY.MM.DD[.N]_nextN..., or _buildN) contains every fix
    // released on its base date, so only a later date is newer for it.
    let private parseCurrent (version: string) =
        match parse version with
        | Some parsed -> Some parsed
        | None when not (isNull version) ->
            let matched = Regex.Match(version, @"\Ass_(?:jp_)?([0-9]{4}\.[0-9]{2}\.[0-9]{2})(?:\.[0-9]+)?_(?:next|build)")
            if not matched.Success then None
            else
                match DateTime.TryParseExact(matched.Groups.[1].Value, "yyyy.MM.dd", CultureInfo.InvariantCulture, DateTimeStyles.None) with
                | true, date -> Some(date, Int32.MaxValue)
                | _ -> None
        | None -> None

    // An omitted revision is zero; development and malformed tags are skipped.
    let isNewer currentVersion tag =
        match parseCurrent currentVersion, parse tag with
        | Some current, Some latest -> latest > current
        | _ -> false
