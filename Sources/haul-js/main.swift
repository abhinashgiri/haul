import Foundation
import JavaScriptCore

// Runs the script on standard input with macOS' own JavaScript engine and prints what it gives to console.log.
// Used for yt-dlp's YouTube solver (YtDlpPlugin), where it is about nine times faster than QuickJS. The script gets
// nothing but the language itself and console.log: no files, no network.

func fail(_ text: String) -> Never {
    FileHandle.standardError.write(Data((text + "\n").utf8))
    exit(1)
}

guard let script = String(data: FileHandle.standardInput.readDataToEndOfFile(), encoding: .utf8), !script.isEmpty else {
    fail("no script")
}

// The solver recurses deeply over YouTube's script; the main thread's 8 MB may not be enough.
let thread = Thread {
    guard let context = JSContext() else { fail("no JavaScript engine") }
    let log: @convention(block) (String) -> Void = { print($0) }
    let console = JSValue(newObjectIn: context)!
    console.setObject(log, forKeyedSubscript: "log" as NSString)
    context.setObject(console, forKeyedSubscript: "console" as NSString)
    context.evaluateScript(script)
    if let problem = context.exception { fail(problem.toString() ?? "error") }
    fflush(stdout)
    exit(0)
}
thread.stackSize = 64 << 20
thread.start()
while true { sleep(1000) }
