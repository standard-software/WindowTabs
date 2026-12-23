namespace Bemo
open System
open System.IO
open System.Threading

module SettingsTrace =
    let private gate = obj()
    let private write message =
#if DEBUG
        try
            let directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WindowTabs")
            Directory.CreateDirectory(directory).ignore
            let path = Path.Combine(directory, "settings_dialog_trace.log")
            if File.Exists(path) && FileInfo(path).Length > 256L * 1024L then
                File.WriteAllText(path, "")
            File.AppendAllText(path, sprintf "%s [t%d] %s%s" (DateTime.Now.ToString("HH:mm:ss.fff")) Thread.CurrentThread.ManagedThreadId message Environment.NewLine)
        with _ -> ()
#else
        ()
#endif

    let log message = lock gate (fun () -> write message)
